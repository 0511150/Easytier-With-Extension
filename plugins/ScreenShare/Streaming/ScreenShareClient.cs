using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EasyTierExt.PluginKit;
using ScreenShare.Media;
using ScreenShare.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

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

    private static string InvalidHandshakeMessage => Tr("对方的握手响应无效。", "The other device sent an invalid handshake response.");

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
            ? Tr($"已恢复 {VideoCodecs.DisplayName(_noticeCodec)}", $"Back to {VideoCodecs.DisplayName(_noticeCodec)}")
            : Tr($"对方使用 {VideoCodecs.DisplayName(_noticeCodec)}", $"The other device uses {VideoCodecs.DisplayName(_noticeCodec)}");

    /// <summary>
    /// 是否把 <see cref="CodecNotice"/> 作为第二行接在 <see cref="RemoteLabel"/> 后面（默认是；主程序支持顶栏通知时插件改为弹出通知并关闭它）。
    /// </summary>
    public bool CodecNoticeInLabel { get; set; } = true;
    private int _streamWidth = 1920;
    private int _streamHeight = 1080;
    private bool _hasStreamDimensions;

    internal (int Width, int Height)? StreamDimensions
    {
        get
        {
            lock (_decoderLock)
            {
                return _hasStreamDimensions ? (_streamWidth, _streamHeight) : null;
            }
        }
    }
    private int _streamFps;

    public bool IsConnected => _tcp is not null && _tcp.Connected;
    public bool IsMuted { get; private set; }

    /// <summary>连上时是否关闭声音（观看端保存的选择）。</summary>
    public bool StartMuted { get; set; }

    /// <summary>当前观看网络是否已开启主程序 EasyTier 底层 UDP FEC：为 true 时不请求应用层视频 FEC 与音频冗余，避免双重 FEC 嵌套。</summary>
    public bool UnderlayFecEnabled { get; set; }

    /// <summary>连上后请共享端改用的码率（观看端保存的选择，0 为自动）；-1 或其他无效值表示沿用共享端当前码率。</summary>
    public int PreferredBitrateMbps { get; set; } = -1;
    public bool IsControlling
    {
        get => _isControlling;
        private set
        {
            _isControlling = value;
            ApplyBufferDelay();
        }
    }
    private bool _isControlling;

    /// <summary>
    /// 直播缓存时长（秒，1/2/3/5，其他正数按默认；0 为不缓存）：收到的画面和声音推迟这么久按发送端节奏播放，抹平网络抖动。
    /// 远控时不缓存（操作要即时看到）。
    /// </summary>
    public int BufferSeconds
    {
        get => _bufferSeconds;
        set
        {
            _bufferSeconds = value <= 0 ? 0 : PlayoutBufferSeconds.Normalize(value);
            ApplyBufferDelay();
        }
    }
    private int _bufferSeconds = PlayoutBufferSeconds.Default;

    /// <summary>当前生效的缓存时长（远控时为 0）。</summary>
    public TimeSpan EffectiveBufferDelay => _isControlling ? TimeSpan.Zero : TimeSpan.FromSeconds(_bufferSeconds);

    private readonly PlayoutClock _playoutClock = new();
    private readonly PlayoutBuffer<BufferedFrame> _videoBuffer;
    // null 表示缺失一包音频，交出时调用 IAudioPlayer.PlayPacketLoss 做 Opus 丢包隐藏（PLC）
    private readonly PlayoutBuffer<byte[]?> _audioBuffer;
    private long _keyFrameQueuedTicks;

    private readonly record struct BufferedFrame(byte[] AnnexB, long PtsHns, int Session, VideoCodec Codec);
    public bool RemoteAllowsControl { get; private set; }

    /// <summary>共享端插件版本号（welcome 的 plugin_version；旧版共享端未携带时为 null）。</summary>
    public string? SharerVersion { get; private set; }

    /// <summary>观众选的码率（welcome / bitrate_state 的 bitrate_mbps），工具栏据此显示。</summary>
    public int BitrateMbps { get; private set; } = VideoBitrates.Auto;

    /// <summary>共享端实际编码码率（effective_mbps；旧共享端不带时等于 <see cref="BitrateMbps"/>）。</summary>
    public int EffectiveBitrateMbps { get; private set; } = VideoBitrates.AutoStart;

    /// <summary>共享端也支持、本次启用的抗丢包功能（welcome 的 features）。</summary>
    private volatile bool _sendRxStats;

    /// <summary>共享端是 2.0.25 及更新的版本（welcome 带 features）：接受任意 1~100 的码率；旧版只接受 2/4/8/12/16/20。</summary>
    private volatile bool _sharerModern;

    /// <summary>共享端认识“自动”码率（2.0.27 起）。</summary>
    private volatile bool _sharerAuto;

    public string RemoteLabel { get; private set; } = NotConnectedLabel;

    private static string NotConnectedLabel => Tr("未连接任何共享节点", "Not connected to any sharing peer");

    /// <summary>
    /// 宿主支持画面区域居中提示（viewport_message）时为 true：还没出画面的原因不再接在 <see cref="RemoteLabel"/> 后面（太长会撑乱工具栏），
    /// <summary>
    /// 本机宿主的网关登记接口（<see cref="EasyTierExt.PluginKit.PluginHost"/>）。<see cref="ConnectAsync"/> 的 viaGateway 为 true 时必须有它：
    /// 经它打开接收媒体的 UDP 频道。本机宿主不支持网关时留 null，此时即使对端支持网关也走旧端口（TCP 与 UDP 都走旧方式，保持一致）。
    /// </summary>
    public IGatewayRegistrar? GatewayRegistrar { get; set; }

    /// 改由 <see cref="CenterMessage"/> 显示在画面中间。
    /// </summary>
    public bool HintsInViewport { get; set; }

    /// <summary>画面区域的居中提示（<see cref="HintsInViewport"/> 时）：出画面之前说明在等什么，出画面后为 null。</summary>
    public string? CenterMessage { get; private set; } = ScreenShareUi.ViewerConnectingMessage;

    public event Action? StateChanged;

    /// <summary>共享端同意远控（从未远控变为远控中）。</summary>
    public event Action? ControlStarted;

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
        _videoBuffer = new PlayoutBuffer<BufferedFrame>(f =>
        {
            if (f.Session == Volatile.Read(ref _session)) DecodeAndPresent(f.AnnexB, f.PtsHns, f.Session, f.Codec);
        }, "ScreenShare video buffer", sharedClock: _playoutClock);
        _audioBuffer = new PlayoutBuffer<byte[]?>(opus =>
        {
            if (opus is null) _audioPlayer.PlayPacketLoss();
            else _audioPlayer.PlayOpusPacket(opus);
        }, "ScreenShare audio buffer", sharedClock: _playoutClock) { MaxLatenessUs = 2 * OpusFrameUs };
        ApplyBufferDelay();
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
            // 关掉 Nagle：nack / pli 等小消息立即发出，不等对方的延迟确认（否则每次重传请求可能多等约 200ms）
            if (viaGateway)
            {
                IPAddress.TryParse(localBindIp, out var gwBindIp);
                _tcp = new TcpClient { Client = await PortGatewayClient.ConnectAsync(
                    new IPEndPoint(IPAddress.Parse(targetVirtualIp), port), ScreenShareProtocol.GatewayService, gwBindIp, handshake.Token) };
            }
            else
            {
                _tcp = new TcpClient { NoDelay = true };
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
            List<string> helloFeatures = UnderlayFecEnabled
                ? [.. ScreenShareProtocol.Features.All.Where(f => f is not (ScreenShareProtocol.Features.Fec or ScreenShareProtocol.Features.AudioRed))]
                : [.. ScreenShareProtocol.Features.All];
            await SendControlMsgAsync(new ControlMsg
            {
                Type = ScreenShareProtocol.Types.Hello,
                ViewerName = Environment.MachineName,
                UdpPort = localUdpPort,
                UdpChannel = channelName,
                UdpHost = udpHost,
                Proto = ScreenShareProtocol.Version,
                Decoders = VideoCodecs.ToWireList(decodable),
                Features = helloFeatures
            });

            var welcomeLine = await reader.ReadLineAsync(handshake.Token)
                ?? throw new ScreenShareConnectException(Tr("对方没有响应握手，请稍后重试。", "The other device didn't respond to the handshake. Try again later."));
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
            : welcome.CodecNote ?? Tr($"对方使用 {VideoCodecs.DisplayName(welcomeCodec)}（同码率下画质略低）。",
                $"The other device uses {VideoCodecs.DisplayName(welcomeCodec)} (slightly lower quality at the same bitrate).");
        ApplyStreamConfig(welcome.Width, welcome.Height, welcome.Fps);
        SharerVersion = string.IsNullOrWhiteSpace(welcome.PluginVersion) ? null : welcome.PluginVersion.Trim();
        BitrateMbps = welcome.BitrateMbps is { } mbps && VideoBitrates.IsValidSelection(mbps) ? mbps : VideoBitrates.Auto;
        EffectiveBitrateMbps = welcome.EffectiveMbps is { } eff && VideoBitrates.IsValid(eff) ? eff : VideoBitrates.CapOf(BitrateMbps);
        var features = ScreenShareProtocol.Features.Supported(welcome.Features);
        _sendRxStats = features.Contains(ScreenShareProtocol.Features.RxStats);
        _sharerModern = features.Count > 0;
        _sharerAuto = features.Contains(ScreenShareProtocol.Features.BitrateAuto);
        ShareLog.Write($"抗丢包：共享端启用 [{string.Join(",", features)}]");
        IsMuted = StartMuted;
        _audioPlayer.Muted = IsMuted;
        RemoteAllowsControl = welcome.AllowControl;
        IsControlling = false;
        _viewer.ControlEnabled = false;
        SafeViewer(() => _viewer.UpdateCursor(null));
        StateChanged?.Invoke();

        Volatile.Write(ref _sessionStartTicks, Stopwatch.GetTimestamp());
        Volatile.Write(ref _lastVideoPacketTicks, 0);
        Volatile.Write(ref _keyFrameQueuedTicks, 0);
        _playoutClock.Reset();
        _videoBuffer.Clear();
        _audioBuffer.Clear();
        _foreignSource = null;
        _noVideoHint = false;
        _ = Task.Run(() => TcpReadLoopAsync(reader, session, ct));
        _skipUntilKeyFrame = false;
        var assembler = new FrameAssembler();
        _ = Task.Run(() => UdpReceiveLoopAsync(session, sharerAddress, assembler, ct));
        _ = Task.Run(() => RecoveryLoopAsync(session, assembler, ct));
        _ = Task.Run(() => FirstFrameWatchdogAsync(session, ct));

        // 沿用观看端上次的选择：关闭声音、码率
        if (IsMuted) await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Mute, Muted = true });
        if (VideoBitrates.IsValidSelection(PreferredBitrateMbps) && PreferredBitrateMbps != BitrateMbps) await SetBitrateAsync(PreferredBitrateMbps);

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
            throw new ScreenShareConnectException(Tr($"对方使用了本机不认识的视频格式（{wire}），请升级屏幕共享插件。",
                $"The other device uses a video format this device doesn't recognize ({wire}). Update the Screen Share plugin."));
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
            throw new ScreenShareConnectException(InvalidHandshakeMessage);
        }
        if (msg.Type == ScreenShareProtocol.Types.Error)
        {
            throw new ScreenShareConnectException(string.IsNullOrWhiteSpace(msg.Message) ? Tr("对方拒绝了连接。", "The other device refused the connection.") : msg.Message!);
        }
        if (msg.Type != ScreenShareProtocol.Types.Welcome)
        {
            throw new ScreenShareConnectException(InvalidHandshakeMessage);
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

    /// <summary>
    /// 请共享端改码率（0 为自动，1~99 为上限，其他值忽略）。不认识自动的共享端改发上限 99，旧版共享端改发不超过所选的旧档位。
    /// 不乐观改值：等共享端广播 bitrate_state 后才更新 <see cref="BitrateMbps"/>。
    /// </summary>
    public async Task SetBitrateAsync(int mbps)
    {
        if (!VideoBitrates.IsValidSelection(mbps)) return;
        await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.SetBitrate, BitrateMbps = WireBitrate(mbps, _sharerModern, _sharerAuto) });
    }

    /// <summary>set_bitrate 里发给共享端的值（见 <see cref="SetBitrateAsync"/>）。</summary>
    public static int WireBitrate(int selection, bool sharerModern, bool sharerAuto) =>
        sharerAuto ? selection
        : sharerModern ? VideoBitrates.CapOf(selection)
        : VideoBitrates.ToLegacy(VideoBitrates.CapOf(selection));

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
                        ApplyControlResult(msg.Granted);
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
                                    : Tr($"对方已改用 {VideoCodecs.DisplayName(codec)}（同码率下画质略低）。",
                                        $"The other device switched to {VideoCodecs.DisplayName(codec)} (slightly lower quality at the same bitrate).");
                                _noticeCodec = codec;
                            }
                        }
                        ApplyStreamConfig(msg.Width, msg.Height, msg.Fps);
                        StateChanged?.Invoke();
                        break;
                    case ScreenShareProtocol.Types.BitrateState when msg.BitrateMbps is { } mbps && VideoBitrates.IsValidSelection(mbps):
                        BitrateMbps = mbps;
                        EffectiveBitrateMbps = msg.EffectiveMbps is { } eff && VideoBitrates.IsValid(eff) ? eff : VideoBitrates.CapOf(mbps);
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
            if (!ct.IsCancellationRequested) ShareLog.Write("观看连接被对方关闭（TCP 收到结束）");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 记下真实原因（弱网下多为连接被重置 / 超时），便于区分对方停止共享与网络中断
            ShareLog.Write($"观看连接中断：{ex.GetType().Name} {ex.Message}");
        }
        catch
        {
        }
        finally
        {
            await EndSessionAsync(session, reason);
        }
    }

    /// <summary>共享端对远控请求的答复：从未远控变为远控中时触发 <see cref="ControlStarted"/>。</summary>
    internal void ApplyControlResult(bool granted)
    {
        bool wasControlling = IsControlling;
        IsControlling = granted && RemoteAllowsControl;
        _viewer.ControlEnabled = IsControlling;
        if (IsControlling && !wasControlling) ControlStarted?.Invoke();
        StateChanged?.Invoke();
    }

    private void ApplyBufferDelay()
    {
        // 构造函数初始化缓存之前不处理
        if (_videoBuffer is null || _audioBuffer is null) return;
        var delay = EffectiveBufferDelay;
        _videoBuffer.Delay = delay;
        _audioBuffer.Delay = delay > _audioPlayer.StartupDelay ? delay - _audioPlayer.StartupDelay : TimeSpan.Zero;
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

    /// <summary>远控时判丢帧前最多等待的时长（不缓存，等太久画面会卡）。</summary>
    private const long ControllingGiveUpUs = 200_000;

    /// <summary>不远控时判丢帧前最少等待的时长；有直播缓存时按缓存时长等（见 <see cref="ViewingGiveUpUsFor"/>）。</summary>
    private const long ViewingGiveUpUs = 600_000;

    /// <summary>
    /// 不远控时判丢帧前最多等待的时长：直播缓存减去留给解码与显示的余量（250ms），至少 <see cref="ViewingGiveUpUs"/>。
    /// 缓存 1 秒时等 750ms、2 秒时等 1.75 秒：缓存时间都用来等重传，而不是早早判丢后跳到下一个关键帧（画面卡住）。
    /// </summary>
    public static long ViewingGiveUpUsFor(TimeSpan bufferDelay) =>
        Math.Max(ViewingGiveUpUs, (long)bufferDelay.TotalMicroseconds - 250_000);

    /// <summary>丢帧后到下一个关键帧之前跳过的帧数（诊断用）。</summary>
    private long _skippedAfterLoss;
    private bool _skipUntilKeyFrame;
    private long _lastLossPliTicks;

    /// <summary>
    /// 每 10ms：按需请求重传缺的分片（nack），并交出超时判丢的帧（之后的帧才能按顺序继续）。
    /// </summary>
    private async Task RecoveryLoopAsync(int session, FrameAssembler assembler, CancellationToken ct)
    {
        long lastLog = Stopwatch.GetTimestamp();
        long lastStats = Stopwatch.GetTimestamp();
        long sentExpected = 0, sentLost = 0, sentFec = 0, sentLostFrames = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(10, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            List<(uint FrameId, int[]? Slices)> nacks;
            lock (assembler)
            {
                assembler.GiveUpUs = _isControlling ? ControllingGiveUpUs : ViewingGiveUpUsFor(EffectiveBufferDelay);
                nacks = assembler.CollectNacks();
                DrainAssembledLocked(assembler, session);
            }
            foreach (var (frameId, slices) in nacks)
            {
                _ = SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Nack, FrameId = frameId, Slices = slices });
            }
            if (_sendRxStats && Stopwatch.GetElapsedTime(lastStats) >= ScreenShareProtocol.RxStatsInterval)
            {
                // 每秒回报上一秒的接收统计（增量），共享端据此调校验比例与码率
                lastStats = Stopwatch.GetTimestamp();
                ControlMsg stats;
                lock (assembler)
                {
                    stats = new ControlMsg
                    {
                        Type = ScreenShareProtocol.Types.RxStats,
                        Expected = assembler.ExpectedSlices - sentExpected,
                        Lost = assembler.LostSlices - sentLost,
                        FecRecovered = assembler.FecRecoveredSlices - sentFec,
                        LostFrames = assembler.LostFrames - sentLostFrames,
                        RttMs = assembler.SmoothedRttUs / 1000,
                        QueueDelayMs = Math.Round(assembler.QueueDelayMs, 1)
                    };
                    sentExpected = assembler.ExpectedSlices;
                    sentLost = assembler.LostSlices;
                    sentFec = assembler.FecRecoveredSlices;
                    sentLostFrames = assembler.LostFrames;
                }
                _ = SendControlMsgAsync(stats);
            }
            if (Stopwatch.GetElapsedTime(lastLog) > TimeSpan.FromSeconds(10))
            {
                lastLog = Stopwatch.GetTimestamp();
                long nacked, lost, rttMs, fec, expected, lostSlices;
                lock (assembler)
                {
                    nacked = assembler.NackedSlices;
                    lost = assembler.LostFrames;
                    rttMs = assembler.SmoothedRttUs / 1000;
                    fec = assembler.FecRecoveredSlices;
                    expected = assembler.ExpectedSlices;
                    lostSlices = assembler.LostSlices;
                }
                if (nacked > 0 || lost > 0 || fec > 0)
                {
                    ShareLog.Write($"观看端恢复：首次丢失 {lostSlices}/{expected} 个分片，校验包还原 {fec}，累计请求重传 {nacked} 个分片，丢帧 {lost}，" +
                                   $"丢帧后跳过 {Interlocked.Read(ref _skippedAfterLoss)} 帧，重传往返约 {rttMs}ms");
                }
            }
        }
    }

    /// <summary>
    /// 交出已按顺序拼好的帧（持有 assembler 锁）。丢帧之后的非关键帧缺参考帧、解出来会花屏：跳过直到下一个关键帧，并请求关键帧（节流 300ms）。
    /// </summary>
    private void DrainAssembledLocked(FrameAssembler assembler, int session)
    {
        while (assembler.TryTake(out var frame))
        {
            if (frame.Lost)
            {
                _skipUntilKeyFrame = true;
                RequestKeyFrameAfterLoss();
                continue;
            }
            bool key = VideoCodecs.ContainsKeyFrame(frame.Codec, frame.Data!);
            if (_skipUntilKeyFrame)
            {
                if (!key)
                {
                    Interlocked.Increment(ref _skippedAfterLoss);
                    RequestKeyFrameAfterLoss();
                    continue;
                }
                _skipUntilKeyFrame = false;
            }
            if (key) Volatile.Write(ref _keyFrameQueuedTicks, Stopwatch.GetTimestamp());
            _videoBuffer.Enqueue(new BufferedFrame(frame.Data!, frame.PtsUs * 10, session, frame.Codec), frame.PtsUs);
        }
    }

    private void RequestKeyFrameAfterLoss()
    {
        long now = Stopwatch.GetTimestamp();
        if (now - _lastLossPliTicks < Stopwatch.Frequency * 300 / 1000) return;
        _lastLossPliTicks = now;
        _ = SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Pli });
    }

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

    private async Task UdpReceiveLoopAsync(int session, IPAddress sharerAddress, FrameAssembler assembler, CancellationToken ct)
    {
        var udp = _udp;
        var channel = _udpChannel;
        if (udp is null && channel is null) return;

        bool loggedForeign = false;
        // 音频冗余包（0x06）的上一个序号：只差一包时用本包里的副本补上
        uint lastAudioSeq = 0;
        bool hasAudioSeq = false;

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
                    uint seq = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(3, 4));
                    long ts = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(7, 8));
                    if (hasAudioSeq)
                    {
                        int delta = unchecked((int)(seq - lastAudioSeq));
                        if (delta <= 0) continue;
                        if (delta is >= 2 and <= MaxAudioPlcFrames + 1)
                        {
                            for (int k = delta - 1; k >= 1; k--) _audioBuffer.Enqueue(null, ts - k * OpusFrameUs);
                        }
                    }
                    hasAudioSeq = true;
                    lastAudioSeq = seq;
                    var opus = new byte[buf.Length - 15];
                    Buffer.BlockCopy(buf, 15, opus, 0, opus.Length);
                    _audioBuffer.Enqueue(opus, ts);
                    continue;
                }

                if (buf[2] == VideoCodecs.AudioRedPacketType)
                {
                    if (ParseRedAudio(buf) is not { } red) continue;
                    if (hasAudioSeq)
                    {
                        int delta = unchecked((int)(red.Seq - lastAudioSeq));
                        if (delta <= 0) continue; // 重复或迟到（已越过）
                        if (delta >= 2)
                        {
                            bool hasPrev = red.Previous is not null;
                            int unrecovered = delta - (hasPrev ? 2 : 1);
                            int plcCount = unrecovered is > 0 and <= MaxAudioPlcFrames ? unrecovered : 0;
                            int prevOffset = hasPrev ? 1 : 0;
                            for (int k = plcCount; k >= 1; k--)
                            {
                                _audioBuffer.Enqueue(null, red.TimestampUs - (k + prevOffset) * OpusFrameUs);
                            }
                            if (hasPrev)
                            {
                                _audioBuffer.Enqueue(red.Previous!, red.TimestampUs - OpusFrameUs);
                            }
                        }
                    }
                    hasAudioSeq = true;
                    lastAudioSeq = red.Seq;
                    _audioBuffer.Enqueue(red.Current, red.TimestampUs);
                    continue;
                }

                if (buf[2] == VideoFec.PacketType)
                {
                    // 校验包：缺的分片不多于校验包数时直接还原
                    if (!VideoFec.TryParse(buf, out var fec) || !VideoCodecs.TryFromPacketType(fec.DataType, out var fecCodec) || !_decodable.Contains(fecCodec)) continue;
                    var symbol = buf.AsSpan(VideoFec.HeaderSize).ToArray();
                    lock (assembler)
                    {
                        assembler.AddParity(fec, symbol, fecCodec);
                        DrainAssembledLocked(assembler, session);
                    }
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

                var payload = new byte[buf.Length - 19];
                Buffer.BlockCopy(buf, 19, payload, 0, payload.Length);
                // 多帧同时重组、容忍乱序，按帧号顺序交出；缺分片由 RecoveryLoopAsync 请求重传
                lock (assembler)
                {
                    assembler.Add(frameId, sliceIdx, sliceCnt, ptsUs, packetCodec, payload);
                    DrainAssembledLocked(assembler, session);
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

    /// <summary>一个 Opus 包的时长（20ms）。</summary>
    private const long OpusFrameUs = 20_000;

    /// <summary>连续丢包时最多用 Opus PLC 补这么多帧（60ms）；更长的断流说明静音或重连，不乱补。</summary>
    private const int MaxAudioPlcFrames = 3;

    /// <summary>音频冗余包（0x06）：序号、时间戳、上一包（没有时为 null）、本包；格式不对时返回 null。</summary>
    internal static (uint Seq, long TimestampUs, byte[]? Previous, byte[] Current)? ParseRedAudio(byte[] buf)
    {
        if (buf.Length < 15 + 2 + 1 || buf[0] != 0x45 || buf[1] != 0x54 || buf[2] != VideoCodecs.AudioRedPacketType) return null;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(3, 4));
        long ts = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(7, 8));
        int prevLen = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(15, 2));
        int curStart = 17 + prevLen;
        if (curStart >= buf.Length) return null;
        byte[]? prev = prevLen > 0 ? buf.AsSpan(17, prevLen).ToArray() : null;
        return (seq, ts, prev, buf.AsSpan(curStart).ToArray());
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
            if (width >= 64 && height >= 64) _hasStreamDimensions = true;
            if (fps > 0) _streamFps = fps;
        }
        UpdateRemoteLabel();
    }

    /// <summary>顶栏小标签：观看对象、分辨率@帧率（丢包等关键帧时加一个警告标签）。</summary>
    public IReadOnlyList<ScreenShareUi.Chip> TitleStatusChips
    {
        get
        {
            if (string.IsNullOrEmpty(_displayLabel)) return [new ScreenShareUi.Chip(Tr("正在连接...", "Connecting..."))];
            var chips = new List<ScreenShareUi.Chip>
            {
                new(_displayLabel, Tr("正在观看", "Watching"), EasyTierExt.Contracts.Models.UiIconNames.Monitor),
                SharerVersion is { Length: > 0 } ver
                    ? new($"v{ver}", Tr($"对端屏幕共享插件版本：v{ver}", $"Peer Screen Share version: v{ver}"))
                    : new(Tr("旧版", "Legacy"), Tr("对端屏幕共享插件版本低于 3.0.5，建议更新", "Peer Screen Share version is older than 3.0.5; update recommended"), null, "warning"),
                new($"{_streamWidth}x{_streamHeight}" + (_streamFps > 0 ? $"@{_streamFps}" : string.Empty), Tr("分辨率与帧率", "Resolution and frame rate"))
            };
            if (_decoding && _waitingForKeyFrame)
            {
                chips.Add(new ScreenShareUi.Chip(Tr("丢包", "Packet loss"), ScreenShareProtocol.WaitingForKeyFrameHint, EasyTierExt.Contracts.Models.UiIconNames.Warning, "warning"));
            }
            if (ScreenShareUi.AutoBitrateChip(BitrateMbps, EffectiveBitrateMbps) is { } auto) chips.Add(auto);
            return chips;
        }
    }

    /// <summary>顶栏的解码方式标签（如“H.265 硬解”，软件解码为黄色）；还没出画面时为空。</summary>
    public IReadOnlyList<ScreenShareUi.Chip> TitleCodecChips => _decoding
        ? [new ScreenShareUi.Chip($"{VideoCodecs.DisplayName(_streamCodec)} {(_decoderSoftware ? Tr("软解", "SW") : Tr("硬解", "HW"))}",
            VideoCodecs.DecoderDescriptionOf(_streamCodec, _decoderSoftware), null, _decoderSoftware ? "warning" : null)]
        : [];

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
        RemoteLabel = Tr($"正在观看: {_displayLabel} ({_streamWidth}x{_streamHeight}@{_streamFps}fps{suffix})",
                          $"Watching: {_displayLabel} ({_streamWidth}x{_streamHeight}@{_streamFps}fps{suffix})") +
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

                // 关键帧已收全、正在直播缓存里排队：不再请求（否则缓存期间每秒多一个关键帧）
                long queued = Volatile.Read(ref _keyFrameQueuedTicks);
                bool keyFrameBuffered = queued != 0 && Stopwatch.GetElapsedTime(queued) < EffectiveBufferDelay + FirstFrameKeyFrameInterval;
                if (!keyFrameBuffered) await SendControlMsgAsync(new ControlMsg { Type = ScreenShareProtocol.Types.Pli });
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
        _playoutClock.Reset();
        _videoBuffer.Clear();
        _audioBuffer.Clear();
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
            _hasStreamDimensions = false;
        }
        SafeViewer(_viewer.ResetCursor);
        RemoteLabel = NotConnectedLabel;
        cts?.Dispose();
        StateChanged?.Invoke();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _videoBuffer.Dispose();
        _audioBuffer.Dispose();
        _audioPlayer.Dispose();
        _tcpWriteLock.Dispose();
    }
}
