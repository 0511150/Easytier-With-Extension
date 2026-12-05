using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.PluginKit;
using ScreenShare.Media;
using ScreenShare.Platform;

namespace ScreenShare.Streaming;

/// <summary>连接共享端失败（不支持硬解、对方版本过旧、对方拒绝或网络不通），<see cref="Exception.Message"/> 为给用户看的中文说明。</summary>
public sealed class ScreenShareConnectException(string message) : Exception(message);

/// <summary>
/// 观看端（协议 v2，见 <see cref="ScreenShareProtocol"/>）：连接前确认本机能解码 H.265 / H.264，握手后接收视频（硬件解码优先，
/// H.264 可回退到软件解码；故障时重建最多 3 次，仍失败则断开）与 Opus 音频，转发远控键鼠，接收码率状态与远端光标并交给 <see cref="IVideoViewer"/> 呈现。
/// </summary>
public sealed class ScreenShareClient : IAsyncDisposable
{
    /// <summary>
    /// 向共享端要一张共享画面的缩略图（节点列表用，<see cref="ScreenShareProtocol.Types.Thumbnail"/>）：
    /// 连上后发一行请求、读一行回复即断开，不占观众名额。对方版本过旧、没有图或超时返回 null，不抛异常。
    /// </summary>
    /// <param name="viaGateway">为 true 时连的是对端的统一端口网关（<paramref name="port"/> 为网关端口），连上后先发前导 <see cref="ScreenShareProtocol.GatewayService"/>。</param>
    public static async Task<string?> FetchThumbnailAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default, bool viaGateway = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var tcp = new TcpClient();
            if (viaGateway)
            {
                tcp.Client = await PortGatewayClient.ConnectAsync(new IPEndPoint(IPAddress.Parse(host), port), ScreenShareProtocol.GatewayService, null, cts.Token);
            }
            else
            {
                await tcp.ConnectAsync(host, port, cts.Token);
            }
            var stream = tcp.GetStream();
            byte[] request = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ControlMsg { Type = ScreenShareProtocol.Types.Thumbnail }) + "\n");
            await stream.WriteAsync(request, cts.Token);
            var reader = new BoundedLineReader(stream, ScreenShareProtocol.MaxThumbnailMessageBytes);
            string? line = await reader.ReadLineAsync(cts.Token);
            if (string.IsNullOrEmpty(line)) return null;
            var msg = JsonSerializer.Deserialize<ControlMsg>(line);
            return msg?.Type == ScreenShareProtocol.Types.Thumbnail && msg.Image is { Length: > 0 } image ? image : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解码器收到关键帧之后，连续这么多帧送入仍没有画面输出，判定解码器故障。</summary>
    private const int MaxFramesWithoutOutput = 90;

    /// <summary>新解码器还没收到关键帧时，每丢弃这么多帧再请求一次关键帧（整帧丢失的关键帧不会触发缺片重传请求）。</summary>
    private const int KeyFrameRetryFrames = 30;

    /// <summary>新解码器等了这么多帧仍没收到完整的关键帧时，状态栏提示网络丢包（不算解码器故障、不断开）。</summary>
    private const int KeyFrameWaitHintFrames = 90;

    /// <summary>
    /// 媒体 UDP 接收缓冲：关键帧可达数百个分片、几乎同时到达，系统默认缓冲（Windows 约 64 KB）容易溢出丢片。
    /// Linux 上实际大小受 net.core.rmem_max 限制。
    /// </summary>
    private const int UdpReceiveBufferBytes = 4 * 1024 * 1024;

    /// <summary>解码器故障后最多重建的次数；第 4 次失败时断开。</summary>
    public const int MaxDecoderRebuilds = 3;

    /// <summary>重建后的解码器连续输出这么多帧，才算恢复正常（清零失败计数）。</summary>
    private const int FramesToConfirmDecoder = 30;

    private static readonly TimeSpan DecoderRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>第一帧出现之前请求关键帧的间隔。</summary>
    public TimeSpan FirstFrameKeyFrameInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>连上这么久仍没收到任何视频包时，状态行提示还没收到画面。</summary>
    public TimeSpan NoVideoHintAfter { get; set; } = TimeSpan.FromSeconds(5);

    private long _sessionStartTicks;
    private long _lastVideoPacketTicks;
    private volatile bool _noVideoHint;

    /// <summary>本次观看收到过、但因来源地址不是共享端而丢弃的媒体包："来源|共享端"（居中提示据此说明）。</summary>
    private volatile string? _foreignSource;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly IVideoViewer _viewer;
    private readonly IAudioPlayer _audioPlayer;
    private readonly SemaphoreSlim _tcpWriteLock = new(1, 1);
    private readonly object _sessionLock = new();
    private readonly object _decoderLock = new();

    private TcpClient? _tcp;
    private StreamWriter? _writer;
    private UdpClient? _udp;
    // 经统一端口网关接收媒体时的 UDP 频道（与 _udp 二选一）
    private GatewayUdpChannel? _udpChannel;
    private CancellationTokenSource? _cts;
    private int _session;
    private bool _sessionEnded = true;

    private IVideoDecoder? _decoder;
    private int _framesWithoutOutput;
    private int _decoderFailures;
    private int _framesSinceCreate;
    private long _decoderRetryAfter;
    // 解码器故障后重建时再请一次关键帧（故障时请求的关键帧可能在等待重建期间到达而被丢弃）
    private bool _keyFrameAfterRecreate;
    private bool _decodeFailed;
    private bool _decoding;
    // 最近一个解码器是软件解码（H.264 硬件解码不可用时的回退），状态行显示“H.264 软件解码”
    private bool _decoderSoftware;
    // 当前解码器是否已送入过完整的关键帧；之前的帧不送入、也不计“没有输出”（丢包导致的等待不是解码器故障）
    private bool _keyFrameFed;
    private int _framesWaitingForKeyFrame;
    private bool _waitingForKeyFrame;

    private string _displayLabel = string.Empty;
    private VideoCodec _streamCodec = VideoCodec.Hevc;
    private IReadOnlyList<VideoCodec> _decodable = [VideoCodec.Hevc];
    private VideoCodec _noticeCodec = VideoCodec.Hevc; // CodecNotice 所说的格式

    /// <summary>当前码流的格式。</summary>
    public VideoCodec StreamCodec => _streamCodec;

    /// <summary>
    /// 格式相关的提示（如“观看者 X 不支持 H.265 硬件解码，整场改用 H.264”或“已恢复 H.265”）；连接时与格式变化时更新，没有时为 null。
    /// </summary>
    public string? CodecNotice
    {
        get => _codecNotice;
        private set
        {
            _codecNotice = value;
            CodecNoticeSerial++;
        }
    }
    private string? _codecNotice;

    /// <summary>每次设置 <see cref="CodecNotice"/> 都加 1（插件据此判断是否有新的格式提示需要弹出通知）。</summary>
    public int CodecNoticeSerial { get; private set; }

    /// <summary><see cref="CodecNotice"/> 的一行精简版（顶栏通知用）：“对方使用 H.264”“已恢复 H.265”；没有提示时为 null。</summary>
    public string? CodecNoticeBrief => CodecNotice is null
        ? null
        : _noticeCodec == VideoCodecs.Preference[0]
            ? $"已恢复 {VideoCodecs.DisplayName(_noticeCodec)}"
            : $"对方使用 {VideoCodecs.DisplayName(_noticeCodec)}";

    /// <summary>
    /// 是否把 <see cref="CodecNotice"/> 作为第二行接在 <see cref="RemoteLabel"/> 后面（默认是；主程序支持顶栏通知时插件改为弹出通知并关闭它）。
    /// </summary>
    public bool CodecNoticeInLabel { get; set; } = true;
    private int _streamWidth = 1920;
    private int _streamHeight = 1080;
    private int _streamFps;

    public bool IsConnected => _tcp is not null && _tcp.Connected;
    public bool IsMuted { get; private set; }
    public bool IsControlling { get; private set; }
    public bool RemoteAllowsControl { get; private set; }

    /// <summary>共享端当前码率（welcome / bitrate_state），工具栏据此显示。</summary>
    public int BitrateMbps { get; private set; } = VideoBitrates.Default;

    public string RemoteLabel { get; private set; } = "未连接任何共享节点";

    /// <summary>
    /// 宿主支持画面区域居中提示（viewport_message）时为 true：还没出画面的原因不再接在 <see cref="RemoteLabel"/> 后面（太长会撑乱工具栏），
    /// 改由 <see cref="CenterMessage"/> 显示在画面中间。
    /// </summary>
    public bool HintsInViewport { get; set; }

    /// <summary>画面区域的居中提示（<see cref="HintsInViewport"/> 时）：出画面之前说明在等什么，出画面后为 null。</summary>
    public string? CenterMessage { get; private set; } = ScreenShareUi.ViewerConnectingMessage;

    /// <summary>
    /// 本机宿主的网关登记接口（<see cref="PluginHost"/>）。<see cref="ConnectAsync"/> 的 viaGateway 为 true 时必须有它：
    /// 经它打开接收媒体的 UDP 频道。本机宿主不支持网关时留 null，此时即使对端支持网关也走旧端口（TCP 与 UDP 都走旧方式，保持一致）。
    /// </summary>
    public IGatewayRegistrar? GatewayRegistrar { get; set; }

    public event Action? StateChanged;

    /// <summary>连接被对方关闭或因错误断开（参数为给用户看的原因）。调用 <see cref="DisconnectAsync"/> 主动断开时不触发。</summary>
    public event Action<string>? Disconnected;

    public ScreenShareClient(IVideoViewer viewer)
        : this(viewer, ScreenSharePlatform.Current.CreateAudioPlayer())
    {
    }

    public ScreenShareClient(IVideoViewer viewer, IAudioPlayer audioPlayer)
    {
        _viewer = viewer;
        _audioPlayer = audioPlayer;
        _viewer.MouseEvent += (x, y, flags, data) => _ = SendControlMsgAsync(new ControlMsg
        {
            Type = ScreenShareProtocol.Types.Mouse,
            X = x,
            Y = y,
            Flags = flags,
            MouseData = data
        });
        _viewer.KeyEvent += (scan, ext, up) => _ = SendControlMsgAsync(new ControlMsg
        {
            Type = ScreenShareProtocol.Types.Key,
            ScanCode = scan,
            Extended = ext,
            KeyUp = up
        });
        _viewer.ControlEscapePressed += () => _ = ToggleControlAsync(false);
    }

    /// <summary>
    /// 连接并握手。本机不能硬解 H.265、对方版本过旧、对方拒绝或网络不通时抛出 <see cref="ScreenShareConnectException"/>（消息为中文说明）。
    /// </summary>
    /// <param name="decodeCodecs">
    /// 本机能解码的格式（调用方刚检查过时传入）；为 null 时连接前逐个检查 <see cref="IVideoViewer.SupportsDecoding(VideoCodec)"/>。
    /// 一个都没有时不连接。
    /// </param>
    /// <param name="viaGateway">
    /// 对端支持统一端口网关且本机宿主也支持（<see cref="GatewayRegistrar"/> 已设置）时为 true：<paramref name="port"/> 是对端的网关端口，
    /// TCP 先发前导、媒体 UDP 走网关频道。其余情况（对端是旧版本，或本机宿主不支持网关）为 false，TCP 与 UDP 都走旧方式。
    /// </param>
    public async Task ConnectAsync(
        string targetVirtualIp,
        int port,
        string? localBindIp,
        string displayLabel,
        bool autoRequestControl = false,
        IReadOnlyList<VideoCodec>? decodeCodecs = null,
        bool viaGateway = false)
    {
        await DisconnectAsync();
        CenterMessage = ScreenShareUi.ViewerConnectingMessage;

        var decodable = decodeCodecs ?? ProbeDecodable(_viewer);
        if (decodable.Count == 0)
        {
            throw new ScreenShareConnectException(ScreenShareProtocol.NoDecoderMessage);
        }
        _decodable = decodable;

        var cts = new CancellationTokenSource();
        int session;
        lock (_sessionLock)
        {
            session = ++_session;
            _sessionEnded = false;
            _cts = cts;
        }
        var ct = cts.Token;

        ControlMsg welcome;
        VideoCodec welcomeCodec;
        BoundedLineReader reader;
        IPAddress sharerAddress;
        try
        {
            // 经网关：TCP 连对端 65000 并发前导，媒体 UDP 用本机网关频道接收（hello 带 udp_channel）；
            // 否则旧方式：TCP 连旧端口，媒体发往本机随机 UDP 端口（hello 带 udp_port）
            string? channelName = null;
            int localUdpPort = 0;
            if (viaGateway && GatewayRegistrar is { } registrar)
            {
                channelName = ScreenShareProtocol.ViewerChannelPrefix + "v" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
                _udpChannel = await GatewayUdpChannel.OpenAsync(registrar, channelName, UdpReceiveBufferBytes);
            }
            else
            {
                viaGateway = false;
                _udp = IPAddress.TryParse(localBindIp, out var bindIp)
                    ? new UdpClient(new IPEndPoint(bindIp, 0))
                    : new UdpClient(0);
                try
                {
                    _udp.Client.ReceiveBufferSize = UdpReceiveBufferBytes;
                }
                catch
                {
                    // 系统不允许这么大时保持默认
                }
                localUdpPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            }

            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshake.CancelAfter(HandshakeTimeout);
            if (viaGateway)
            {
                IPAddress.TryParse(localBindIp, out var bindIp);
                _tcp = new TcpClient { Client = await PortGatewayClient.ConnectAsync(
                    new IPEndPoint(IPAddress.Parse(targetVirtualIp), port), ScreenShareProtocol.GatewayService, bindIp, handshake.Token) };
            }
            else
            {
                _tcp = new TcpClient();
                await _tcp.ConnectAsync(targetVirtualIp, port, handshake.Token);
            }
            // 媒体 UDP 只接受来自共享端（TCP 对端）地址的包
            sharerAddress = NormalizeAddress(((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address);
            var stream = _tcp.GetStream();
            // 限制单行长度（cursor_shape 最大约 512 KB），对方发送超长行时断开而不是无限缓存
            reader = new BoundedLineReader(stream, ScreenShareProtocol.MaxSharerMessageBytes);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            // 本机在组网里的地址：TCP 经代理（KCP / QUIC）转发时共享端看到的来源不是本机，必须据此发送画面。
            // 宿主没给出地址时，用这条 TCP 连接的本机地址（系统按路由选的组网网卡地址）
            string? udpHost = ResolveUdpHost(localBindIp, ((IPEndPoint)_tcp.Client.LocalEndPoint!).Address);
            await SendControlMsgAsync(new ControlMsg
            {
                Type = ScreenShareProtocol.Types.Hello,
                ViewerName = Environment.MachineName,
                UdpPort = localUdpPort,
                UdpChannel = channelName,
                UdpHost = udpHost,
                Proto = ScreenShareProtocol.Version,
                Decoders = VideoCodecs.ToWireList(decodable)
            });

            var welcomeLine = await reader.ReadLineAsync(handshake.Token)
                ?? throw new ScreenShareConnectException("对方没有响应握手，请稍后重试。");
            welcome = ParseWelcome(welcomeLine);
            welcomeCodec = ResolveCodec(welcome.Codec, decodable);
            ShareLog.Write($"观看 {displayLabel}：{(viaGateway ? "经统一端口网关 " : "旧端口 ")}TCP {targetVirtualIp}:{port}（对端 {sharerAddress}），" +
                           $"{(viaGateway ? $"媒体经网关 UDP 频道 {channelName}" : $"本机 UDP {localBindIp}:{localUdpPort}")}（告知对方 {udpHost ?? "无"}），" +
                           $"可解码 [{string.Join(",", decodable.Select(VideoCodecs.WireName))}]，对方 {VideoCodecs.WireName(welcomeCodec)} {welcome.Width}x{welcome.Height}@{welcome.Fps}");
        }
        catch (Exception ex)
        {
            await DisconnectAsync();
            throw ex as ScreenShareConnectException ?? new ScreenShareConnectException(ScreenShareProtocol.ConnectFailedMessage);
        }

        _displayLabel = displayLabel;
        lock (_decoderLock)
        {
            _decoding = false;
            _decodeFailed = false;
            _decoderFailures = 0;
            _waitingForKeyFrame = false;
            _streamCodec = welcomeCodec;
        }
        _noticeCodec = welcomeCodec;
        CodecNotice = welcomeCodec == VideoCodecs.Preference[0]
            ? null
            : welcome.CodecNote ?? $"对方使用 {VideoCodecs.DisplayName(welcomeCodec)}（同码率下画质略低）。";
        ApplyStreamConfig(welcome.Width, welcome.Height, welcome.Fps);
        BitrateMbps = welcome.BitrateMbps is { } mbps && VideoBitrates.IsValid(mbps) ? mbps : VideoBitrates.Default;
        IsMuted = false;
        _audioPlayer.Muted = false;
        RemoteAllowsControl = welcome.AllowControl;
        IsControlling = false;
        _viewer.ControlEnabled = false;
        SafeViewer(() => _viewer.UpdateCursor(null));
        StateChanged?.Invoke();

        Volatile.Write(ref _sessionStartTicks, Stopwatch.GetTimestamp());
        Volatile.Write(ref _lastVideoPacketTicks, 0);
        _foreignSource = null;
        _noVideoHint = false;
        _ = Task.Run(() => TcpReadLoopAsync(reader, session, ct));
        _ = Task.Run(() => UdpReceiveLoopAsync(session, sharerAddress, ct));
        _ = Task.Run(() => FirstFrameWatchdogAsync(session, ct));

        if (autoRequestControl && RemoteAllowsControl)
        {
            await ToggleControlAsync(true);
        }
    }

    /// <summary>本机能解码的格式（硬件或 H.264 软件，按优先顺序）；检查出错按不支持。</summary>
    public static IReadOnlyList<VideoCodec> ProbeDecodable(IVideoViewer viewer)
    {
        var list = new List<VideoCodec>();
        foreach (var codec in VideoCodecs.Preference)
        {
            try
            {
                if (viewer.SupportsDecoding(codec)) list.Add(codec);
            }
            catch
            {
            }
        }
        return list;
    }

    /// <summary>welcome / video_config 的 codec 转格式；不认识或本机不能硬解时抛出 <see cref="ScreenShareConnectException"/>。</summary>
    internal static VideoCodec ResolveCodec(string? wire, IReadOnlyList<VideoCodec> decodable)
    {
        if (!VideoCodecs.TryParseWire(wire, out var codec))
        {
            throw new ScreenShareConnectException($"对方使用了本机不认识的视频格式（{wire}），请升级屏幕共享插件。");
        }
        if (!decodable.Contains(codec))
        {
            throw new ScreenShareConnectException(ScreenShareProtocol.SharerCodecUnsupportedMessage(codec));
        }
        return codec;
    }

    /// <summary>
    /// 检查握手响应：error 消息给出对方的说明；不带 proto ≥ 2 的 welcome 是旧版共享端。不合格时抛出 <see cref="ScreenShareConnectException"/>。
    /// </summary>
    internal static ControlMsg ParseWelcome(string line)
    {
        ControlMsg? msg;
        try
        {
            msg = JsonSerializer.Deserialize<ControlMsg>(line);
        }
        catch (JsonException)
        {
            msg = null;
        }
        if (msg is null)
        {
            throw new ScreenShareConnectException("对方的握手响应无效。");
        }
        if (msg.Type == ScreenShareProtocol.Types.Error)
        {
            throw new ScreenShareConnectException(string.IsNullOrWhiteSpace(msg.Message) ? "对方拒绝了连接。" : msg.Message!);
        }
        if (msg.Type != ScreenShareProtocol.Types.Welcome)
        {
            throw new ScreenShareConnectException("对方的握手响应无效。");
        }
        if (msg.Proto is not >= ScreenShareProtocol.Version)
        {
            throw new ScreenShareConnectException(ScreenShareProtocol.SharerTooOldMessage);
        }
        return msg;
    }

    public async Task ToggleMuteAsync()
    {
        IsMuted = !IsMuted;
        _audioPlayer.Muted = IsMuted;
        await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Mute, Muted = IsMuted });
        StateChanged?.Invoke();
    }

    /// <summary>请共享端改码率（2/4/8/12/16/20 Mbps，其他值忽略）。不乐观改值：等共享端广播 bitrate_state 后才更新 <see cref="BitrateMbps"/>。</summary>
    public async Task SetBitrateAsync(int mbps)
    {
        if (!VideoBitrates.IsValid(mbps)) return;
        await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.SetBitrate, BitrateMbps = mbps });
    }

    public async Task ToggleControlAsync(bool? forceState = null)
    {
        bool want = forceState ?? !IsControlling;
        if (want && !RemoteAllowsControl)
        {
            IsControlling = false;
            _viewer.ControlEnabled = false;
            StateChanged?.Invoke();
            return;
        }
        if (want)
        {
            await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.AcquireControl });
        }
        else
        {
            IsControlling = false;
            _viewer.ControlEnabled = false;
            await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.ReleaseControl });
            StateChanged?.Invoke();
        }
    }

    private async Task TcpReadLoopAsync(BoundedLineReader reader, int session, CancellationToken ct)
    {
        string reason = ScreenShareProtocol.RemoteClosedMessage;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                ControlMsg? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<ControlMsg>(line);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (msg is null) continue;

                switch (msg.Type)
                {
                    case ScreenShareProtocol.Types.ControlPolicy:
                        RemoteAllowsControl = msg.AllowControl;
                        if (!RemoteAllowsControl)
                        {
                            IsControlling = false;
                            _viewer.ControlEnabled = false;
                        }
                        StateChanged?.Invoke();
                        break;
                    case ScreenShareProtocol.Types.ControlResult:
                        IsControlling = msg.Granted && RemoteAllowsControl;
                        _viewer.ControlEnabled = IsControlling;
                        StateChanged?.Invoke();
                        break;
                    case ScreenShareProtocol.Types.VideoConfig when msg.Width >= 64 && msg.Height >= 64:
                        if (msg.Codec is not null)
                        {
                            VideoCodec codec;
                            try
                            {
                                codec = ResolveCodec(msg.Codec, _decodable);
                            }
                            catch (ScreenShareConnectException ex)
                            {
                                reason = ex.Message;
                                return;
                            }
                            // 格式变了：换解码器（新格式的帧可能先于这条消息到达，解码时已按包类型换过），并提示原因。
                            // 共享端只在换格式时带 codec_note；提示跟随消息而不是跟随“本端是否刚换了解码器”
                            SwitchStreamCodec(codec);
                            if (msg.CodecNote is { Length: > 0 } note)
                            {
                                CodecNotice = note;
                                _noticeCodec = codec;
                            }
                            else if (codec != _noticeCodec)
                            {
                                CodecNotice = codec == VideoCodecs.Preference[0]
                                    ? VideoCodecNegotiation.RestoredNote(codec)
                                    : $"对方已改用 {VideoCodecs.DisplayName(codec)}（同码率下画质略低）。";
                                _noticeCodec = codec;
                            }
                        }
                        ApplyStreamConfig(msg.Width, msg.Height, msg.Fps);
                        StateChanged?.Invoke();
                        break;
                    case ScreenShareProtocol.Types.BitrateState when msg.BitrateMbps is { } mbps && VideoBitrates.IsValid(mbps):
                        BitrateMbps = mbps;
                        StateChanged?.Invoke();
                        break;
                    case ScreenShareProtocol.Types.CursorShape:
                    {
                        var shape = CursorShapeCodec.Decode(msg.ShapeId ?? 0, msg.Width, msg.Height, msg.HotspotX ?? -1, msg.HotspotY ?? -1, msg.Png);
                        if (shape is not null)
                        {
                            SafeViewer(() => _viewer.SetCursorShape(shape));
                        }
                        break;
                    }
                    case ScreenShareProtocol.Types.Cursor when double.IsFinite(msg.X) && double.IsFinite(msg.Y):
                    {
                        var state = new RemoteCursorState(msg.Visible ?? true, msg.X, msg.Y, Math.Max(0, msg.ShapeId ?? 0));
                        SafeViewer(() => _viewer.UpdateCursor(state));
                        break;
                    }
                    case ScreenShareProtocol.Types.Error:
                        reason = string.IsNullOrWhiteSpace(msg.Message) ? ScreenShareProtocol.RemoteClosedMessage : msg.Message!;
                        return;
                }
            }
        }
        catch
        {
        }
        finally
        {
            await EndSessionAsync(session, reason);
        }
    }

    private static IPAddress NormalizeAddress(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    /// <summary>
    /// 握手里告诉共享端的本机地址：优先用宿主给的组网地址（原样），没有时用 TCP 连接的本机地址（回环不算）；都没有时为 null。
    /// </summary>
    public static string? ResolveUdpHost(string? localBindIp, IPAddress? tcpLocalAddress)
    {
        if (IPAddress.TryParse(localBindIp, out var bound) && !bound.Equals(IPAddress.Any) && !bound.Equals(IPAddress.IPv6Any)) return NormalizeAddress(bound).ToString();
        if (tcpLocalAddress is not null && IsUsable(NormalizeAddress(tcpLocalAddress))) return NormalizeAddress(tcpLocalAddress).ToString();
        return null;

        static bool IsUsable(IPAddress ip) =>
            !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any) && !IPAddress.IsLoopback(ip);
    }

    /// <summary>UDP 包是否来自共享端：来源 IP 必须与 TCP 对端一致（其他节点伪造的包会冻结画面或向解码器注入码流）。</summary>
    public static bool IsFromSharer(IPEndPoint? source, IPAddress sharerAddress) =>
        source is not null && NormalizeAddress(source.Address).Equals(NormalizeAddress(sharerAddress));

    private static async ValueTask<(byte[] Buffer, IPEndPoint RemoteEndPoint)> ReceiveGatewayAsync(GatewayUdpChannel channel, CancellationToken ct)
    {
        var d = await channel.ReceiveAsync(ct);
        return (d.Buffer, d.RemoteEndPoint);
    }

    private static async ValueTask<(byte[] Buffer, IPEndPoint RemoteEndPoint)> ReceiveLegacyAsync(UdpClient udp, CancellationToken ct)
    {
        var r = await udp.ReceiveAsync(ct);
        return (r.Buffer, r.RemoteEndPoint);
    }

    private async Task UdpReceiveLoopAsync(int session, IPAddress sharerAddress, CancellationToken ct)
    {
        var udp = _udp;
        var channel = _udpChannel;
        if (udp is null && channel is null) return;

        uint currentFrameId = 0;
        bool loggedForeign = false;
        VideoCodec frameCodec = VideoCodec.Hevc;
        int expectedSlices = 0;
        byte[]?[]? slices = null;
        int receivedCount = 0;
        DateTime lastPli = DateTime.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = channel is not null
                    ? await ReceiveGatewayAsync(channel, ct)
                    : await ReceiveLegacyAsync(udp!, ct);
                if (!IsFromSharer(res.RemoteEndPoint, sharerAddress))
                {
                    if (!loggedForeign)
                    {
                        loggedForeign = true;
                        _foreignSource = $"{NormalizeAddress(res.RemoteEndPoint.Address)}|{NormalizeAddress(sharerAddress)}";
                        ShareLog.Write($"忽略来自 {res.RemoteEndPoint} 的媒体包（只接受对端 {sharerAddress}）");
                        if (_noVideoHint)
                        {
                            UpdateRemoteLabel();
                            StateChanged?.Invoke();
                        }
                    }
                    continue;
                }
                var buf = res.Buffer;
                if (buf.Length < 15 || buf[0] != 0x45 || buf[1] != 0x54) continue;

                if (buf[2] == VideoCodecs.AudioPacketType && buf.Length > 15)
                {
                    var opus = new byte[buf.Length - 15];
                    Buffer.BlockCopy(buf, 15, opus, 0, opus.Length);
                    _audioPlayer.PlayOpusPacket(opus);
                    continue;
                }

                // 视频包：0x03 H.265 / 0x04 H.264；本机不能硬解的格式与其他类型忽略
                if (!VideoCodecs.TryFromPacketType(buf[2], out var packetCodec) || buf.Length <= 19) continue;
                if (Interlocked.Exchange(ref _lastVideoPacketTicks, Stopwatch.GetTimestamp()) == 0)
                {
                    ShareLog.Write($"收到第一个视频包：{VideoCodecs.WireName(packetCodec)} 来自 {res.RemoteEndPoint}");
                }
                if (!_decodable.Contains(packetCodec)) continue;

                uint frameId = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(3, 4));
                ushort sliceIdx = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(7, 2));
                ushort sliceCnt = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(9, 2));
                long ptsUs = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(11, 8));

                if (sliceCnt == 0 || sliceIdx >= sliceCnt) continue;

                if (frameId > currentFrameId)
                {
                    if (slices is not null && receivedCount < expectedSlices &&
                        (DateTime.UtcNow - lastPli).TotalMilliseconds > 250)
                    {
                        lastPli = DateTime.UtcNow;
                        _ = SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Pli });
                    }
                    currentFrameId = frameId;
                    frameCodec = packetCodec;
                    expectedSlices = sliceCnt;
                    slices = new byte[]?[sliceCnt];
                    receivedCount = 0;
                }
                else if (frameId < currentFrameId || slices is null)
                {
                    continue;
                }

                if (sliceIdx >= slices.Length || slices[sliceIdx] is not null) continue;

                var payload = new byte[buf.Length - 19];
                Buffer.BlockCopy(buf, 19, payload, 0, payload.Length);
                slices[sliceIdx] = payload;
                receivedCount++;

                if (receivedCount == expectedSlices)
                {
                    int total = 0;
                    for (int i = 0; i < expectedSlices; i++) total += slices[i]!.Length;
                    var frameData = new byte[total];
                    int pos = 0;
                    for (int i = 0; i < expectedSlices; i++)
                    {
                        Buffer.BlockCopy(slices[i]!, 0, frameData, pos, slices[i]!.Length);
                        pos += slices[i]!.Length;
                    }
                    slices = null;
                    DecodeAndPresent(frameData, ptsUs * 10, session, frameCodec);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private void ApplyStreamConfig(int width, int height, int fps)
    {
        lock (_decoderLock)
        {
            if (width >= 64 && height >= 64 && (width != _streamWidth || height != _streamHeight))
            {
                // 尺寸变了：下一帧按新尺寸重建解码器（不算故障）
                _decoder?.Dispose();
                _decoder = null;
            }
            if (width >= 64) _streamWidth = width;
            if (height >= 64) _streamHeight = height;
            if (fps > 0) _streamFps = fps;
        }
        UpdateRemoteLabel();
    }

    private void UpdateRemoteLabel()
    {
        string suffix = _decoding ? $" · {VideoCodecs.DecoderDescriptionOf(_streamCodec, _decoderSoftware)}" : string.Empty;
        if (HintsInViewport)
        {
            // 出画面之前的提示放到画面中间；出画面后丢包等关键帧的短提示仍接在状态后面
            CenterMessage = _decoding ? null
                : _noVideoHint ? (_foreignSource is { } foreign ? ScreenShareProtocol.ForeignSourceMessage(foreign.Split('|')[0], foreign.Split('|')[1]) : ScreenShareProtocol.NoVideoYetCenterMessage)
                : _waitingForKeyFrame ? ScreenShareProtocol.WaitingForKeyFrameHint
                : ScreenShareProtocol.WaitingForVideoMessage;
            if (_decoding && _waitingForKeyFrame) suffix += $" · {ScreenShareProtocol.WaitingForKeyFrameHint}";
        }
        else if (_waitingForKeyFrame) suffix += $" · {ScreenShareProtocol.WaitingForKeyFrameHint}";
        else if (_noVideoHint && !_decoding) suffix += $" · {ScreenShareProtocol.NoVideoYetHint}";
        RemoteLabel = $"正在观看: {_displayLabel} ({_streamWidth}x{_streamHeight}@{_streamFps}fps{suffix})" +
                      (!CodecNoticeInLabel || string.IsNullOrWhiteSpace(CodecNotice) ? string.Empty : "\n" + CodecNotice);
    }

    /// <summary>
    /// 解码一帧。解码器创建失败、进程故障（IsFaulted）或送入关键帧后连续 <see cref="MaxFramesWithoutOutput"/> 帧没有输出都算一次失败：
    /// 稍后重建并请求关键帧；连续失败超过 <see cref="MaxDecoderRebuilds"/> 次时断开（没有软件解码回退）。
    /// 新解码器要从关键帧开始解码：收到完整的关键帧之前的帧不送入、不算失败（丢包严重时关键帧可能迟迟收不全，这不是解码器故障），
    /// 期间定期重新请求关键帧，等得久了在状态栏提示网络丢包。显卡不支持当前码流（如分辨率超出硬解上限）时直接断开并说明原因。
    /// </summary>
    private void DecodeAndPresent(byte[] annexB, long ptsHns, int session, VideoCodec codec)
    {
        bool needKeyFrame = false;
        bool labelChanged = false;
        bool fatal = false;
        string? fatalMessage = null;
        lock (_decoderLock)
        {
            if (_decodeFailed) return;

            // 共享端换了格式：以帧的包类型为准换解码器（video_config 可能晚于新格式的第一帧到达）
            if (codec != _streamCodec)
            {
                SwitchStreamCodecLocked(codec);
                labelChanged = true;
            }

            if (_decoder is { IsFaulted: true })
            {
                _decoder.Dispose();
                _decoder = null;
                fatal = RegisterDecoderFailureLocked();
                needKeyFrame = true;
            }

            if (!fatal && _decoder is null && Stopwatch.GetTimestamp() >= _decoderRetryAfter)
            {
                _decoder = CreateDecoder(out string? unsupported);
                if (_decoder is not null && _decoder.IsSoftware != _decoderSoftware)
                {
                    _decoderSoftware = _decoder.IsSoftware;
                    labelChanged = true;
                }
                _framesWithoutOutput = 0;
                _framesSinceCreate = 0;
                _keyFrameFed = false;
                _framesWaitingForKeyFrame = 0;
                if (_decoder is null)
                {
                    ShareLog.Write($"创建 {VideoCodecs.WireName(_streamCodec)} 解码器失败 {_streamWidth}x{_streamHeight}：{unsupported ?? "解码器不可用"}");
                    if (unsupported is not null)
                    {
                        // 显卡不支持这路码流（如分辨率超出硬解上限）：重建也没用，直接断开并说明原因
                        fatal = true;
                        fatalMessage = unsupported;
                    }
                    else
                    {
                        fatal = RegisterDecoderFailureLocked();
                    }
                }
                else if (_keyFrameAfterRecreate)
                {
                    _keyFrameAfterRecreate = false;
                    needKeyFrame = true;
                }
            }

            if (!fatal && _decoder is not null)
            {
                bool keyFrame = VideoCodecs.ContainsKeyFrame(codec, annexB);
                if (!_keyFrameFed && !keyFrame)
                {
                    // 还没收到完整的关键帧：这一帧解不出画面，丢弃（不算解码器故障），定期再请求关键帧
                    _framesWaitingForKeyFrame++;
                    if (_framesWaitingForKeyFrame % KeyFrameRetryFrames == 0) needKeyFrame = true;
                    if (_framesWaitingForKeyFrame >= KeyFrameWaitHintFrames && !_waitingForKeyFrame)
                    {
                        _waitingForKeyFrame = true;
                        labelChanged = true;
                    }
                }
                else
                {
                    _keyFrameFed = true;
                    int presented;
                    try
                    {
                        presented = _decoder.Decode(annexB, ptsHns);
                    }
                    catch
                    {
                        presented = 0;
                    }

                    if (presented > 0)
                    {
                        _framesWithoutOutput = 0;
                        _framesSinceCreate += presented;
                        if (_framesSinceCreate >= FramesToConfirmDecoder) _decoderFailures = 0;
                        if (!_decoding || _waitingForKeyFrame)
                        {
                            if (!_decoding) ShareLog.Write($"开始出画面：{VideoCodecs.DecoderDescriptionOf(codec, _decoder.IsSoftware)}");
                            _decoding = true;
                            _waitingForKeyFrame = false;
                            labelChanged = true;
                        }
                    }
                    else if (++_framesWithoutOutput > MaxFramesWithoutOutput)
                    {
                        _decoder.Dispose();
                        _decoder = null;
                        fatal = RegisterDecoderFailureLocked();
                        needKeyFrame = true;
                    }
                }
            }

            if (fatal)
            {
                _decodeFailed = true;
                _decoder?.Dispose();
                _decoder = null;
            }
        }

        if (fatal)
        {
            string reason = fatalMessage ?? ScreenShareProtocol.DecodeFailedMessageFor(codec, _decoderSoftware);
            _ = Task.Run(() => EndSessionAsync(session, reason));
            return;
        }
        if (needKeyFrame)
        {
            _ = SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Pli });
        }
        if (labelChanged)
        {
            UpdateRemoteLabel();
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 第一帧出现之前：每秒请求一次关键帧（画面静止时共享端不出新帧，丢了一个关键帧分片就会一直等下去）；
    /// 连上 <see cref="NoVideoHintAfter"/> 仍没收到任何视频包时在状态行说明，出画面后停止。
    /// </summary>
    private async Task FirstFrameWatchdogAsync(int session, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FirstFrameKeyFrameInterval, ct);
                if (session != Volatile.Read(ref _session)) return;
                bool decoding, failed;
                lock (_decoderLock)
                {
                    decoding = _decoding;
                    failed = _decodeFailed;
                }
                if (failed) return;
                if (decoding)
                {
                    if (_noVideoHint)
                    {
                        _noVideoHint = false;
                        UpdateRemoteLabel();
                        StateChanged?.Invoke();
                    }
                    continue;
                }

                await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Pli });
                var elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref _sessionStartTicks));
                bool hint = Volatile.Read(ref _lastVideoPacketTicks) == 0 && elapsed >= NoVideoHintAfter;
                if (hint != _noVideoHint)
                {
                    _noVideoHint = hint;
                    UpdateRemoteLabel();
                    StateChanged?.Invoke();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    /// <summary>切换码流格式；格式确实变了时返回 true。</summary>
    private bool SwitchStreamCodec(VideoCodec codec)
    {
        bool changed;
        lock (_decoderLock)
        {
            changed = codec != _streamCodec;
            if (changed) SwitchStreamCodecLocked(codec);
        }
        if (changed) UpdateRemoteLabel();
        return changed;
    }

    /// <summary>（持有 _decoderLock）换格式：丢弃旧解码器，下一帧按新格式重建并从关键帧开始（不算解码器故障）。</summary>
    private void SwitchStreamCodecLocked(VideoCodec codec)
    {
        _streamCodec = codec;
        _decoder?.Dispose();
        _decoder = null;
        _decoderFailures = 0;
        _decoderRetryAfter = 0;
        _keyFrameAfterRecreate = true;
        _decoding = false;
    }

    /// <summary>记一次解码器失败，安排稍后重建；超过重建次数时返回 true（应断开）。</summary>
    private bool RegisterDecoderFailureLocked()
    {
        _decoderFailures++;
        _decoderRetryAfter = Stopwatch.GetTimestamp() + (long)(DecoderRetryDelay.TotalSeconds * Stopwatch.Frequency);
        _keyFrameAfterRecreate = true;
        return _decoderFailures > MaxDecoderRebuilds;
    }

    /// <param name="unsupported">显卡明确不支持这路码流时的说明（<see cref="VideoDecoderUnsupportedException"/>），否则为 null。</param>
    private IVideoDecoder? CreateDecoder(out string? unsupported)
    {
        unsupported = null;
        int w = Math.Max(64, _streamWidth);
        int h = Math.Max(64, _streamHeight);
        try
        {
            return _viewer.CreateDecoder(_streamCodec, w, h);
        }
        catch (VideoDecoderUnsupportedException ex)
        {
            unsupported = string.IsNullOrWhiteSpace(ex.Message) ? ScreenShareProtocol.HardwareDecodeFailedMessageFor(_streamCodec) : ex.Message;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static void SafeViewer(Action action)
    {
        try
        {
            action();
        }
        catch
        {
        }
    }

    private async Task SendControlMsgAsync(ControlMsg msg)
    {
        var writer = _writer;
        if (writer is null) return;
        await _tcpWriteLock.WaitAsync();
        try
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(msg));
        }
        catch
        {
        }
        finally
        {
            _tcpWriteLock.Release();
        }
    }

    /// <summary>对方关闭或出错：断开并通知界面（同一次连接只通知一次；主动断开后不再通知）。</summary>
    private async Task EndSessionAsync(int session, string reason)
    {
        lock (_sessionLock)
        {
            if (session != _session || _sessionEnded) return;
            _sessionEnded = true;
        }
        ShareLog.Write($"观看断开：{reason}");
        await DisconnectCoreAsync();
        Disconnected?.Invoke(reason);
    }

    /// <summary>主动断开（不触发 <see cref="Disconnected"/>）。</summary>
    public async Task DisconnectAsync()
    {
        lock (_sessionLock)
        {
            _sessionEnded = true;
        }
        await DisconnectCoreAsync();
    }

    private Task DisconnectCoreAsync()
    {
        CancellationTokenSource? cts;
        lock (_sessionLock)
        {
            cts = _cts;
            _cts = null;
        }
        try { cts?.Cancel(); } catch { }
        IsControlling = false;
        _viewer.ControlEnabled = false;
        try { _udp?.Dispose(); } catch { }
        try { _udpChannel?.Dispose(); } catch { }
        _udpChannel = null;
        try { _tcp?.Dispose(); } catch { }
        _udp = null;
        _tcp = null;
        _writer = null;
        lock (_decoderLock)
        {
            _decoder?.Dispose();
            _decoder = null;
            _framesWithoutOutput = 0;
            _framesSinceCreate = 0;
            _decoderFailures = 0;
            _decoderRetryAfter = 0;
            _keyFrameAfterRecreate = false;
            _decoding = false;
            _keyFrameFed = false;
            _framesWaitingForKeyFrame = 0;
            _waitingForKeyFrame = false;
        }
        SafeViewer(_viewer.ResetCursor);
        RemoteLabel = "未连接任何共享节点";
        cts?.Dispose();
        StateChanged?.Invoke();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _audioPlayer.Dispose();
        _tcpWriteLock.Dispose();
    }
}
