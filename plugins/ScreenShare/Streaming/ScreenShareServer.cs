using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.PluginKit;
using ScreenShare.Media;
using ScreenShare.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Streaming;

public static class ResolutionPresets
{
    public const string Aspect169 = "16:9";
    public const string Aspect1610 = "16:10";

    /// <summary>预设：常见 16:9 / 16:10 分辨率，标签只写尺寸和通俗叫法（不写 WUXGA 之类的英文缩写）。</summary>
    private static readonly (string Key, int W, int H, string Aspect, string Label)[] Presets =
    [
        ("3840x2160", 3840, 2160, Aspect169, "3840×2160（4K）"),
        ("2560x1440", 2560, 1440, Aspect169, "2560×1440（2K）"),
        ("1920x1080", 1920, 1080, Aspect169, "1920×1080（1080p）"),
        ("1600x900", 1600, 900, Aspect169, "1600×900（900p）"),
        ("1366x768", 1366, 768, Aspect169, "1366×768"),
        ("1280x720", 1280, 720, Aspect169, "1280×720（720p）"),
        ("3840x2400", 3840, 2400, Aspect1610, "3840×2400（4K+）"),
        ("3200x2000", 3200, 2000, Aspect1610, "3200×2000（3.2K）"),
        ("2880x1800", 2880, 1800, Aspect1610, "2880×1800（2.8K）"),
        ("2560x1600", 2560, 1600, Aspect1610, "2560×1600（2.5K）"),
        ("2240x1400", 2240, 1400, Aspect1610, "2240×1400（2.2K）"),
        ("1920x1200", 1920, 1200, Aspect1610, "1920×1200"),
        ("1680x1050", 1680, 1050, Aspect1610, "1680×1050"),
        ("1440x900", 1440, 900, Aspect1610, "1440×900"),
        ("1280x800", 1280, 800, Aspect1610, "1280×800")
    ];

    /// <summary>全部可识别的取值（含 original），用于校验保存的设置。</summary>
    public static IReadOnlyList<(string Key, string Label)> All =>
        [("original", Tr("原始分辨率", "Original resolution")), .. Presets.Select(p => (p.Key, $"{p.Aspect} · {Loc(p.Label)}"))];

    /// <summary>预设标签的英文写法：全角括号换成半角。</summary>
    private static string Loc(string label) => Tr(label, label.Replace("（", " (").Replace("）", ")"));

    /// <summary>屏幕宽高比：16:9 / 16:10，其他比例返回空字符串。</summary>
    public static string AspectOf(int w, int h)
    {
        if (w <= 0 || h <= 0) return string.Empty;
        double r = (double)w / h;
        if (Math.Abs(r - 16.0 / 9) < 0.02) return Aspect169;
        if (Math.Abs(r - 1.6) < 0.02) return Aspect1610;
        return string.Empty;
    }

    /// <summary>
    /// 某块屏幕可选的分辨率：原始分辨率（带实际尺寸）+ 与屏幕同比例、且比屏幕小的预设（放大没有意义）。
    /// 屏幕不是 16:9 / 16:10 时两种比例都列出并标明比例。尺寸未知（≤ 0）时不按大小筛选。
    /// </summary>
    public static IReadOnlyList<(string Key, string Label)> For(int srcW, int srcH)
    {
        string aspect = AspectOf(srcW, srcH);
        bool known = srcW > 0 && srcH > 0;
        var list = new List<(string Key, string Label)>
        {
            ("original", known ? Tr($"原始分辨率（{srcW}×{srcH}）", $"Original resolution ({srcW}×{srcH})") : Tr("原始分辨率", "Original resolution"))
        };
        foreach (var p in Presets)
        {
            if (aspect.Length > 0 && p.Aspect != aspect) continue;
            if (known && (p.W >= srcW || p.H >= srcH)) continue;
            list.Add((p.Key, aspect.Length > 0 ? Loc(p.Label) : $"{p.Aspect} · {Loc(p.Label)}"));
        }
        return list;
    }

    /// <summary>保存的分辨率不在这块屏幕的选项里（换了屏幕）时回到原始分辨率。</summary>
    public static string FitTo(string? resolution, int srcW, int srcH)
    {
        var norm = Normalize(resolution);
        return For(srcW, srcH).Any(o => o.Key == norm) ? norm : "original";
    }

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "original";
        var v = value.Trim();
        if (string.Equals(v, "1080p", StringComparison.OrdinalIgnoreCase)) return "1920x1080";
        if (string.Equals(v, "720p", StringComparison.OrdinalIgnoreCase)) return "1280x720";
        foreach (var (key, _) in All)
        {
            if (string.Equals(key, v, StringComparison.OrdinalIgnoreCase)) return key;
        }
        return "original";
    }

    public static (int w, int h) ResolveTargetSize(int srcW, int srcH, string resolution, bool isWindowCapture)
    {
        srcW = Math.Max(64, srcW & ~1);
        srcH = Math.Max(64, srcH & ~1);

        var norm = Normalize(resolution);
        if (isWindowCapture || norm == "original")
        {
            const int maxW = 3840;
            const int maxH = 2400;
            if (srcW > maxW || srcH > maxH)
            {
                double scale = Math.Min((double)maxW / srcW, (double)maxH / srcH);
                int w = Math.Max(64, (int)Math.Round(srcW * scale) & ~1);
                int h = Math.Max(64, (int)Math.Round(srcH * scale) & ~1);
                return (w, h);
            }
            return (srcW, srcH);
        }

        var parts = norm.Split('x');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int presetW) &&
            int.TryParse(parts[1], out int presetH) &&
            presetW >= 64 && presetH >= 64)
        {
            return (presetW & ~1, presetH & ~1);
        }

        return (srcW, srcH);
    }
}

/// <summary>
/// 插件设置（插件数据目录下的 settings.json；除直播缓存外都是共享端设置）。码率不在这里：每次开始共享从 8 Mbps 起，由观看端在工具栏选择；
/// 旧版配置里的 bitrate_mbps 在读取时被忽略。
/// </summary>
public sealed class ShareSettings
{
    [JsonPropertyName("capture_source")]
    public string CaptureSource { get; set; } = "window"; // "window" | "fullscreen"

    [JsonPropertyName("capture_api")]
    public string CaptureApi { get; set; } = "wgc"; // "wgc" | "dxgi"（仅 Windows）

    [JsonPropertyName("last_window_title")]
    public string LastWindowTitle { get; set; } = string.Empty;

    /// <summary>所选窗口的平台标识（Windows HWND / X11 XID / macOS CGWindowID），不保存（每次启动按标题重新匹配）。</summary>
    [JsonIgnore]
    public long TargetWindowId { get; set; }

    [JsonPropertyName("target_monitor_device")]
    public string TargetMonitorDevice { get; set; } = string.Empty;

    /// <summary>所选显示器的平台标识（Windows HMONITOR 等），不保存（每次启动按设备名重新匹配）。</summary>
    [JsonIgnore]
    public long TargetMonitorId { get; set; }

    [JsonPropertyName("resolution")]
    public string Resolution { get; set; } = "original";

    /// <summary>默认帧率：每次启动插件、每次停止共享后都回到 30fps（不持久化上次选择）。</summary>
    public const int DefaultFps = 30;

    [JsonIgnore]
    public int Fps { get; set; } = DefaultFps;

    [JsonPropertyName("share_audio")]
    public bool ShareAudio { get; set; } = true;

    /// <summary>共享屏幕时不录制声音的程序（进程名，不含 .exe，小写），如语音软件。共享窗口时只录该窗口的程序，不看这个列表。</summary>
    [JsonPropertyName("excluded_audio_apps")]
    public List<string> ExcludedAudioApps { get; set; } = [];

    /// <summary>当前设置对应的声音采集范围。</summary>
    public AudioCaptureScope ToAudioScope() =>
        string.Equals(CaptureSource, "window", StringComparison.OrdinalIgnoreCase)
            ? new AudioCaptureScope(TargetWindowId, [])
            : new AudioCaptureScope(0, [.. ExcludedAudioApps]);

    /// <summary>允许远控：默认关闭且不保存（旧设置文件里的值被忽略），每次启动插件、每次停止共享后都回到关闭。</summary>
    [JsonIgnore]
    public bool AllowRemoteControl { get; set; } = false;

    [JsonPropertyName("target_network")]
    public string TargetNetworkId { get; set; } = "__all__";

    /// <summary>观看端直播缓存（秒，1/2/3/5）：画面和声音推迟这么久按共享端节奏播放，抹平网络抖动。</summary>
    [JsonPropertyName("playout_buffer_seconds")]
    public int PlayoutBufferSeconds
    {
        get => _playoutBufferSeconds;
        set => _playoutBufferSeconds = global::ScreenShare.Streaming.PlayoutBufferSeconds.Normalize(value);
    }
    private int _playoutBufferSeconds = global::ScreenShare.Streaming.PlayoutBufferSeconds.Default;

    /// <summary>观看端选择的码率（Mbps，0 为自动，2.0.27 起）：连上后请共享端改为该码率；没有时沿用共享端当前码率。</summary>
    [JsonPropertyName("viewer_bitrate")]
    public int? ViewerBitrate { get; set; }

    /// <summary>2.0.26 及更早保存的码率（0 表示没有选过）。新版本同时写入上限，退回旧版本时仍能沿用。</summary>
    [JsonPropertyName("viewer_bitrate_mbps")]
    public int ViewerBitrateMbps { get; set; }

    /// <summary>连上后要请共享端改用的码率；没有选过时为 -1。</summary>
    [JsonIgnore]
    public int PreferredViewerBitrate =>
        ViewerBitrate is { } v && global::ScreenShare.Platform.VideoBitrates.IsValidSelection(v) ? v
        : global::ScreenShare.Platform.VideoBitrates.IsValid(ViewerBitrateMbps) ? ViewerBitrateMbps : -1;

    /// <summary>观看端关闭了声音：下次观看沿用。</summary>
    [JsonPropertyName("viewer_muted")]
    public bool ViewerMuted { get; set; }

    /// <summary>直播缓存是否已按 2.0.18 的默认值（1 秒）迁移过；旧设置文件没有这一项（读出为 false）。</summary>
    [JsonPropertyName("playout_buffer_v2")]
    public bool PlayoutBufferMigrated { get; set; }

    /// <summary>2.0.18 起默认缓存由 2 秒改为 1 秒：旧设置一律改为 1 秒（只做一次，之后用户的选择照常保存）。返回是否做了迁移。</summary>
    public bool MigratePlayoutBuffer()
    {
        if (PlayoutBufferMigrated) return false;
        PlayoutBufferSeconds = global::ScreenShare.Streaming.PlayoutBufferSeconds.Default;
        PlayoutBufferMigrated = true;
        return true;
    }

    public static int NormalizeFps(int fps) => fps is 15 or 30 or 60 ? fps : 30;

    /// <summary>当前设置对应的采集目标。</summary>
    public VideoCaptureTarget ToCaptureTarget() => new(
        string.Equals(CaptureSource, "window", StringComparison.OrdinalIgnoreCase) ? "window" : "fullscreen",
        TargetWindowId,
        TargetMonitorId,
        TargetMonitorDevice ?? string.Empty,
        CaptureApi ?? "wgc");
}

/// <summary>
/// 共享端服务（协议 v2，见 <see cref="ScreenShareProtocol"/>）：在各虚拟网 IP 上监听 TCP 39600，接受观众、转发 H.265 视频 / Opus 音频，
/// 处理远控权限、观看端的码率调整，并以最高 60 Hz 向观众发送光标位置与形状（使用主控端鼠标）。
/// </summary>
public sealed class ScreenShareServer : IAsyncDisposable, IVideoStreamHost
{
    public const int ControlPort = 39600;
    public const int MediaUdpPort = 39601;

    /// <summary>
    /// 媒体 UDP 发往哪里：通常是 TCP 来源地址。TCP 经组网代理（KCP / QUIC 代理）转发时来源可能是本机自己的地址，
    /// 画面会发回本机、观众一直黑屏：此时改用观众在 hello 里报的地址（须是有效的单播地址）。来源是外部地址时不采用观众报的地址。
    /// </summary>
    public static IPAddress ResolveViewerMediaAddress(IPAddress tcpRemote, string? reportedHost, Func<IPAddress, bool> isLocal,
        Func<IPAddress, bool>? isOnLocalSubnet = null)
    {
        var remote = NormalizeAddress(tcpRemote);
        if (!IPAddress.TryParse(reportedHost, out var reported)) return remote;
        reported = NormalizeAddress(reported);
        if (reported.Equals(remote) || IPAddress.IsLoopback(reported) || reported.Equals(IPAddress.Any) || reported.Equals(IPAddress.IPv6Any) ||
            reported.Equals(IPAddress.Broadcast) || IsMulticast(reported) || isLocal(reported))
        {
            return remote;
        }
        // 来源是本机地址（代理转发），或观众报的地址在本机所在的网段里（组网虚拟网段）：按观众报的地址发送。
        // 其他情况照旧按来源发送，观众不能把画面引到本机网络以外的第三方
        return isLocal(remote) || (isOnLocalSubnet?.Invoke(reported) ?? false) ? reported : remote;
    }

    /// <summary>地址是否落在本机某块网卡的 IPv4 网段内（如组网的 10.10.10.0/24）。</summary>
    public static bool IsOnLocalSubnet(IPAddress ip)
    {
        ip = NormalizeAddress(ip);
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        try
        {
            byte[] target = ip.GetAddressBytes();
            foreach (var addr in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                         .SelectMany(n => n.GetIPProperties().UnicastAddresses))
            {
                if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || IPAddress.IsLoopback(addr.Address)) continue;
                byte[] mask = addr.IPv4Mask.GetAddressBytes();
                byte[] own = addr.Address.GetAddressBytes();
                if (mask.All(b => b == 0)) continue;
                bool same = true;
                for (int i = 0; i < 4 && same; i++) same = (own[i] & mask[i]) == (target[i] & mask[i]);
                if (same) return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static bool IsMulticast(IPAddress ip) =>
        ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? (ip.GetAddressBytes()[0] & 0xF0) == 0xE0 : ip.IsIPv6Multicast;

    /// <summary>是否是本机的地址（回环或本机任一网卡的地址）。</summary>
    public static bool IsLocalAddress(IPAddress ip)
    {
        ip = NormalizeAddress(ip);
        if (IPAddress.IsLoopback(ip)) return true;
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(a => NormalizeAddress(a.Address).Equals(ip));
        }
        catch
        {
            return false;
        }
    }
    private const int MaxSlicePayload = 1160;
    private static readonly StreamGeometry DefaultGeometry = new(1920, 1080, 1920, 1080);

    private readonly ShareSettings _settings;
    private readonly IScreenSharePlatform _platform;
    private readonly int _controlPort;
    private readonly ConcurrentDictionary<string, TcpListener> _listeners = new();
    private readonly ConcurrentDictionary<string, ViewerSession> _viewers = new();
    private readonly UdpClient _udpSender = new();
    // 统一端口网关（见 StartGatewayAsync）：控制连接经 65000 接入，媒体经网关 UDP 频道发出；为 null 表示没有走网关（宿主不支持或登记失败）
    private GatewayTcpListener? _gatewayTcp;
    private GatewayUdpChannel? _gatewayUdp;
    private CancellationTokenSource? _gatewayCts;
    private readonly MediaPacer _pacer;
    // 关键帧请求节流：多位观众同时丢包 / 重复请求时不连续产生关键帧（关键帧大，连发会让链路更堵）
    private long _lastPliTicks;
    private static readonly long PliMinIntervalTicks = Stopwatch.Frequency * 300 / 1000;
    private readonly object _controlLock = new();
    private static readonly string PluginVersionText = FormatPluginVersion(typeof(ScreenShareServer).Assembly.GetName().Version);

    private static string FormatPluginVersion(Version? v) =>
        v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    private readonly object _bitrateLock = new();
    private readonly ConcurrentDictionary<IPAddress, int> _pendingPerIp = new();
    private int _connectionCount;

    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private Thread? _cursorThread;
    private AutoResetEvent? _cursorWake;
    private ISystemAudioCapturer? _audioCapturer;
    private volatile IVideoStreamer? _streamer;
    private CaptureHost? _captureHost;
    private VideoStreamOptions? _sessionVideoOptions;
    private string? _controllerSessionId;
    private ControlLease? _controlLease;
    private Task _noticeClosed = Task.CompletedTask;
    private uint _frameCounter;
    private uint _audioSeq;
    // 实际编码码率（编码器与限速用）；_selectedMbps 为观众选的码率（自动码率的上限）。两者与 _adapter 都在 _bitrateLock 内修改
    private int _bitrateMbps = VideoBitrates.AutoStart;
    private int _selectedMbps = VideoBitrates.Auto;
    private BitrateAdapter _adapter = new(VideoBitrates.Auto);
    private int _bitrateChanged;
    // 音频冗余与平滑时间戳（只在音频回调线程上读写）
    private byte[]? _prevOpus;
    private long _lastAudioPtsUs;
    private bool _hasLastAudioPts;
    // 每次 Start 加一：光标线程只给同一次共享的观众发送（shape_id 只在一次共享内唯一）
    private int _generation;

    // 整场视频格式（见 VideoCodecNegotiation）：观众进出、编码器无法启动时在锁内重新选择并重建采集管线
    private readonly object _codecLock = new();
    private readonly HashSet<VideoCodec> _failedCodecs = [];
    private VideoCodec _sessionCodec = VideoCodec.Hevc;
    private string? _codecNote;
    private CancellationTokenSource? _captureCts;

    /// <summary>本机能编码的格式（硬件或软件，按优先顺序；由界面按本机能力设置，默认只有 H.265）。下次 <see cref="Start"/> 起生效。</summary>
    public IReadOnlyList<VideoCodec> EncodeCodecs { get; set; } = [VideoCodec.Hevc];

    /// <summary><see cref="EncodeCodecs"/> 中只能软件编码的格式（格式说明里注明“软件编码”）。</summary>
    public IReadOnlyList<VideoCodec> SoftwareEncodeCodecs { get; set; } = [];

    /// <summary>整场当前的视频格式。</summary>
    public VideoCodec SessionCodec
    {
        get { lock (_codecLock) return _sessionCodec; }
    }

    /// <summary>整场不是 H.265 时的原因（给用户看），是 H.265 时为 null。</summary>
    public string? CodecNote
    {
        get { lock (_codecLock) return _codecNote; }
    }

    /// <summary>整场格式变化（改用 H.264 或恢复 H.265）时触发，参数为给用户看的说明。</summary>
    public event Action<string>? CodecChanged;

    public int ActiveViewerCount => _viewers.Count;

    /// <summary>
    /// 观看端列表请求缩略图时调用（<see cref="ScreenShareProtocol.Types.Thumbnail"/>），返回共享画面缩略图的 base64；
    /// 为 null 或返回 null 时回复不带图片。结果缓存 <see cref="ThumbnailCacheTime"/>，多个观看端同时刷新不会反复截图。
    /// </summary>
    public Func<Task<string?>>? ThumbnailProvider { get; set; }

    /// <summary>缩略图缓存时间。</summary>
    public static readonly TimeSpan ThumbnailCacheTime = TimeSpan.FromSeconds(4);

    private readonly SemaphoreSlim _thumbnailGate = new(1, 1);
    private string? _thumbnailCache;
    private DateTime _thumbnailAt = DateTime.MinValue;

    private async Task<string?> GetThumbnailAsync()
    {
        if (ThumbnailProvider is not { } provider) return null;
        await _thumbnailGate.WaitAsync();
        try
        {
            if (DateTime.UtcNow - _thumbnailAt < ThumbnailCacheTime) return _thumbnailCache;
            string? image = null;
            try
            {
                image = await provider().WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
            _thumbnailCache = image is { Length: > 0 and < ScreenShareProtocol.MaxThumbnailMessageBytes - 256 } ? image : null;
            _thumbnailAt = DateTime.UtcNow;
            return _thumbnailCache;
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    /// <summary>当前编码器，如“H.265 硬件编码”；还没开始编码时为 null。</summary>
    public string? EncoderDescription => _streamer?.CurrentEncoder?.Description;

    /// <summary>当前编码器（尺寸）；还没开始编码时为 null。</summary>
    public VideoEncoderInfo? CurrentEncoder => _streamer?.CurrentEncoder;

    /// <summary>实际编码码率（Mbps）：观众选的码率，网络拥塞时自动降低（见 <see cref="BitrateAdapter"/>）。</summary>
    public int BitrateMbps => Volatile.Read(ref _bitrateMbps);

    /// <summary>观众选的码率（Mbps，自动码率的上限）：每次开始共享为默认值，观看端用 set_bitrate 调整。</summary>
    public int SelectedBitrateMbps => Volatile.Read(ref _selectedMbps);

    public bool IsRunning => _cts is not null && !_cts.IsCancellationRequested;

    /// <summary>自动码率用的单调时钟（微秒），测试用；默认 Stopwatch。下次 <see cref="Start"/> 起生效。</summary>
    internal Func<long>? AdapterClock { get; init; }

    /// <summary>
    /// 判断某观众地址所在网络是否已开启主程序 EasyTier 底层 UDP FEC：
    /// 为 true 时对该观众跳过应用层视频 FEC（0x05）与音频冗余（0x06），保证主程序 FEC 优先、避免双重 FEC 嵌套。
    /// </summary>
    public Func<IPAddress, bool>? IsUnderlayFecEnabled { get; set; }

    /// <summary>等待观众 hello 的时间（默认 <see cref="ScreenShareProtocol.HelloTimeout"/>；测试可调短）。</summary>
    public TimeSpan HelloTimeout { get; init; } = ScreenShareProtocol.HelloTimeout;

    /// <summary>实际监听的 TCP 端口（构造时端口为 0 时由系统分配，测试用）；没有在监听时为 null。</summary>
    public int? BoundControlPort => _listeners.Values.Select(l => (l.LocalEndpoint as IPEndPoint)?.Port).FirstOrDefault(p => p is > 0);

    public event Action? StateChanged;
    public event Action? CaptureTargetClosed;

    /// <summary>平台无法采集 / 编码（参数为界面提示文字），共享已自动停止。</summary>
    public event Action<string>? CaptureUnavailable;

    public ScreenShareServer(ShareSettings settings)
        : this(settings, ScreenSharePlatform.Current)
    {
    }

    public ScreenShareServer(ShareSettings settings, IScreenSharePlatform platform)
        : this(settings, platform, ControlPort)
    {
    }

    /// <param name="controlPort">TCP 监听端口；0 表示由系统分配（测试用，见 <see cref="BoundControlPort"/>）。</param>
    public ScreenShareServer(ShareSettings settings, IScreenSharePlatform platform, int controlPort)
    {
        _settings = settings;
        _platform = platform;
        _controlPort = controlPort;
        _pacer = new MediaPacer(SendMediaPacket);
    }

    /// <summary>是否已在统一端口网关上接收控制连接。</summary>
    public bool GatewayTcpActive => _gatewayTcp is not null;

    /// <summary>是否已打开网关 UDP 频道（观众的 hello 带合法 udp_channel 时经它发送媒体）。</summary>
    public bool GatewayUdpActive => _gatewayUdp is not null;

    /// <summary>
    /// 在统一端口网关上登记 <see cref="ScreenShareProtocol.GatewayService"/>：接收经 65000 接入的控制连接（与旧端口走同一套握手），
    /// 并打开同名 UDP 频道用来发送媒体。整个插件生命周期只需调用一次（早于 <c>RegisterDiscoveryAsync</c>），
    /// 之后 <see cref="Start"/> / <see cref="Stop"/> 不影响它；没有共享时进来的连接直接关闭。登记失败只记日志，仍用旧端口。
    /// </summary>
    public async Task StartGatewayAsync(IGatewayRegistrar registrar)
    {
        if (_gatewayTcp is not null) return;
        GatewayTcpListener? tcp = null;
        try
        {
            tcp = await GatewayTcpListener.StartAsync(registrar, ScreenShareProtocol.GatewayService);
            _gatewayUdp = await GatewayUdpChannel.OpenAsync(registrar, ScreenShareProtocol.GatewayService);
            _gatewayCts = new CancellationTokenSource();
            _gatewayTcp = tcp;
            var cts = _gatewayCts;
            _ = Task.Run(() => GatewayAcceptLoopAsync(tcp, cts.Token));
            ShareLog.Write($"统一端口网关：已登记 {ScreenShareProtocol.GatewayService}（TCP 控制 + UDP 媒体，端口 {_gatewayUdp.GatewayPort}）；旧端口 {(PortGatewayProtocol.LegacyPortsEnabled ? "保留" : "关闭")}");
        }
        catch (Exception ex)
        {
            ShareLog.Write($"统一端口网关登记失败，沿用旧端口：{ex.Message}");
            _gatewayUdp?.Dispose();
            _gatewayUdp = null;
            if (tcp is not null) await tcp.DisposeAsync();
        }
    }

    private async Task GatewayAcceptLoopAsync(GatewayTcpListener listener, CancellationToken gatewayCt)
    {
        while (!gatewayCt.IsCancellationRequested)
        {
            GatewayTcpAccepted accepted;
            try
            {
                accepted = await listener.AcceptAsync(gatewayCt);
            }
            catch
            {
                break;
            }
            // 只在共享期间接受观众：没有共享时与旧端口没有监听一样，直接关闭
            CancellationToken ct;
            try
            {
                var cts = _cts;
                if (cts is null) { accepted.Client.Dispose(); continue; }
                ct = cts.Token;
            }
            catch (ObjectDisposedException)
            {
                accepted.Client.Dispose();
                continue;
            }
            BeginViewer(accepted.Client, accepted.RemoteEndPoint, accepted.LocalEndPoint, Volatile.Read(ref _generation), ct, keepAlive: false);
        }
    }

    public void Start(IEnumerable<string> bindVirtualIps)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        int generation = Interlocked.Increment(ref _generation);
        lock (_bitrateLock)
        {
            _bitrateMbps = VideoBitrates.AutoStart;
            _selectedMbps = VideoBitrates.Auto;
            _adapter = new BitrateAdapter(VideoBitrates.Auto, AdapterClock);
            Interlocked.Exchange(ref _bitrateChanged, 0);
        }

        // 旧端口（39600）只在过渡期保留，或宿主不支持网关 / 网关登记失败时才监听
        bool legacyListen = _gatewayTcp is null || PortGatewayProtocol.LegacyPortsEnabled;
        foreach (var ipStr in legacyListen ? bindVirtualIps.Distinct(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            if (!IPAddress.TryParse(ipStr, out var ip)) continue;
            try
            {
                var listener = new TcpListener(ip, _controlPort);
                listener.Start();
                if (_listeners.TryAdd(ipStr, listener))
                {
                    _ = Task.Run(() => AcceptLoopAsync(listener, generation, ct));
                }
                else
                {
                    listener.Stop();
                }
            }
            catch
            {
            }
        }

        lock (_codecLock)
        {
            _failedCodecs.Clear();
            var encodable = AvailableEncodersLocked();
            _sessionCodec = VideoCodecNegotiation.Choose(encodable, []) ?? VideoCodec.Hevc;
            _codecNote = VideoCodecNegotiation.Note(_sessionCodec, encodable, [], softwareEncodable: SoftwareEncodeCodecs);
            _sessionVideoOptions = new VideoStreamOptions(_settings.ToCaptureTarget(), _settings.Resolution, _settings.Fps, _sessionCodec);
            StartCaptureLocked(ct);
        }

        var wake = new AutoResetEvent(false);
        _cursorWake = wake;
        _cursorThread = new Thread(() => CursorLoop(wake, generation, ct)) { IsBackground = true, Name = "屏幕共享 · 光标采样" };
        _cursorThread.Start();

        UpdateAudio();
        StateChanged?.Invoke();
    }

    private readonly object _audioLock = new();
    private string? _audioScopeKey;

    /// <summary>
    /// 按 <see cref="ShareSettings.ShareAudio"/> 启停声音采集（共享中切换“声音”时调用，不重开共享、观众不断开）；
    /// 采集范围（所选窗口、不录制的程序，见 <see cref="ShareSettings.ToAudioScope"/>）变了时换一个采集器。
    /// 关闭后观众只是收不到音频包；重新打开时音频序号继续递增。
    /// </summary>
    public void UpdateAudio()
    {
        var stale = new List<ISystemAudioCapturer>();
        lock (_audioLock)
        {
            bool want = _settings.ShareAudio && IsRunning;
            var scope = _settings.ToAudioScope();
            if (want && _audioCapturer is not null && scope.Key != _audioScopeKey)
            {
                if (_audioCapturer is not null) stale.Add(_audioCapturer);
                _audioCapturer = null;
            }
            if (want && _audioCapturer is null)
            {
                try
                {
                    _audioScopeKey = scope.Key;
                    _audioCapturer = _platform.CreateAudioCapturer(scope, OnOpusAudioPacket);
                    _audioCapturer?.Start();
                }
                catch
                {
                    if (_audioCapturer is not null) stale.Add(_audioCapturer);
                    _audioCapturer = null;
                }
            }
            else if (!want && _audioCapturer is not null)
            {
                if (_audioCapturer is not null) stale.Add(_audioCapturer);
                _audioCapturer = null;
            }
        }
        foreach (var old in stale)
        {
            try { old.Dispose(); } catch { }
        }
    }

    public Task UpdateControlPolicyAsync() => BroadcastControlPolicyAsync();

    private async Task BroadcastControlPolicyAsync(string? revokedSessionId = null)
    {
        lock (_controlLock)
        {
            if (!_settings.AllowRemoteControl)
            {
                revokedSessionId ??= _controllerSessionId;
                ClearControlLocked();
            }
        }

        await Task.WhenAll(_viewers.Values.Select(async session =>
        {
            try
            {
                Task send;
                lock (_controlLock)
                {
                    // Enqueue policy and revocation together before any future grant.
                    var currentPolicy = new ControlMsg
                    {
                        Type = ScreenShareProtocol.Types.ControlPolicy,
                        AllowControl = _settings.AllowRemoteControl
                    };
                    send = session.Id == revokedSessionId && _controllerSessionId != session.Id
                        ? session.SendManyAsync([currentPolicy, new ControlMsg { Type = ScreenShareProtocol.Types.ControlResult, Granted = false }])
                        : session.SendAsync(currentPolicy);
                }
                await send;
            }
            catch
            {
            }
        }));
    }

    private async Task GrantControlAsync(ViewerSession viewer, CancellationToken ct)
    {
        ControlLease? lease = null;
        lock (_controlLock)
        {
            if (!ct.IsCancellationRequested && _settings.AllowRemoteControl &&
                _controlLease is null && Volatile.Read(ref _captureHost) is { IsRunning: true } capture)
            {
                lease = new ControlLease(viewer);
                _controlLease = lease;
                try
                {
                    var current = lease;
                    lease.Notice = _platform.CreateRemoteControlNotice(capture.Target, () => CancelControlLocally(current));
                }
                catch
                {
                    ClearControlLocked();
                    lease = null;
                }
            }
        }

        bool ready = lease is not null;
        if (lease?.Notice is { } notice)
        {
            try { ready = await notice.Ready.WaitAsync(TimeSpan.FromSeconds(3), ct); }
            catch { ready = false; }
        }

        Task response;
        lock (_controlLock)
        {
            if (lease is not null && ReferenceEquals(lease, _controlLease))
            {
                if (ready && !lease.CancelledLocally && !ct.IsCancellationRequested && _settings.AllowRemoteControl)
                {
                    viewer.LastWindowMousePosition = null;
                    _controllerSessionId = viewer.Id;
                }
                else
                {
                    ClearControlLocked();
                }
            }
            response = viewer.SendAsync(new ControlMsg
            {
                Type = ScreenShareProtocol.Types.ControlResult,
                Granted = _controllerSessionId == viewer.Id && _controlLease is { CancelledLocally: false }
            });
        }
        await response;
    }

    // The low-level Windows hook must return promptly. Mark the lease revoked
    // before scheduling cleanup so no new input can enter the platform injector.
    private void CancelControlLocally(ControlLease lease)
    {
        lease.CancelledLocally = true;
        _ = Task.Run(async () =>
        {
            lock (_controlLock)
            {
                if (lease.Viewer.Generation != Volatile.Read(ref _generation)) return;
                if (ReferenceEquals(lease, _controlLease)) ClearControlLocked();
                if (_settings.AllowRemoteControl) return;
            }
            var notification = BroadcastControlPolicyAsync(lease.Viewer.Id);
            StateChanged?.Invoke();
            await notification;
        });
    }

    private void ClearControlLocked()
    {
        var lease = _controlLease;
        if (lease is { CancelledLocally: true }) _settings.AllowRemoteControl = false;
        _controllerSessionId = null;
        _controlLease = null;
        if (lease?.Notice is { } notice)
        {
            _noticeClosed = notice.Closed;
            try { notice.Dispose(); } catch { }
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        lock (_controlLock) ClearControlLocked();
        Volatile.Write(ref _captureHost, null);
        try { _cursorWake?.Set(); } catch { }
        ISystemAudioCapturer? audio;
        lock (_audioLock)
        {
            audio = _audioCapturer;
            _audioCapturer = null;
        }
        try { audio?.Dispose(); } catch { }

        foreach (var l in _listeners.Values)
        {
            try { l.Stop(); } catch { }
        }
        _listeners.Clear();

        // 先告诉观众“已停止共享”（最多等 300ms），观看端据此直接退出，而不是当作网络中断去重连
        var bye = new ControlMsg { Type = ScreenShareProtocol.Types.Error, Message = ScreenShareProtocol.SharerStoppedMessage };
        try { Task.WaitAll([.. _viewers.Values.Where(v => v.Welcomed).Select(v => v.SendAsync(bye))], 300); } catch { }
        foreach (var v in _viewers.Values)
        {
            v.Dispose();
        }
        _viewers.Clear();
        _cts?.Dispose();
        _cts = null;
        StateChanged?.Invoke();
    }

    /// <summary>
    /// 登记一条新连接：连接总数不超过 <see cref="ScreenShareProtocol.MaxConcurrentConnections"/>，
    /// 同一 IP 尚未发 hello 的连接不超过 <see cref="ScreenShareProtocol.MaxPendingConnectionsPerIp"/>，否则返回 false（调用方关闭连接）。
    /// </summary>
    private bool TryReserveConnection(IPAddress ip)
    {
        if (Interlocked.Increment(ref _connectionCount) > ScreenShareProtocol.MaxConcurrentConnections)
        {
            Interlocked.Decrement(ref _connectionCount);
            return false;
        }
        if (_pendingPerIp.AddOrUpdate(ip, 1, static (_, n) => n + 1) > ScreenShareProtocol.MaxPendingConnectionsPerIp)
        {
            ReleasePending(ip);
            Interlocked.Decrement(ref _connectionCount);
            return false;
        }
        return true;
    }

    private void ReleasePending(IPAddress ip)
    {
        while (_pendingPerIp.TryGetValue(ip, out int n))
        {
            if (n <= 1
                ? _pendingPerIp.TryRemove(new KeyValuePair<IPAddress, int>(ip, n))
                : _pendingPerIp.TryUpdate(ip, n - 1, n))
            {
                return;
            }
        }
    }

    /// <summary>当前保持的 TCP 连接数（含尚未握手的连接）。</summary>
    public int ConnectionCount => Volatile.Read(ref _connectionCount);

    private static IPAddress NormalizeAddress(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    /// <summary>TCP keepalive：对方断网后约一分钟内发现死连接并释放名额。</summary>
    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch
        {
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, int generation, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tcp = await listener.AcceptTcpClientAsync(ct);
                if (tcp.Client.RemoteEndPoint is not IPEndPoint remote)
                {
                    tcp.Dispose();
                    continue;
                }
                BeginViewer(tcp, remote, null, generation, ct, keepAlive: true);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    /// <summary>
    /// 接入一条控制连接（旧端口与网关共用）：登记连接名额后在后台走握手。<paramref name="remote"/> 是对端的虚拟网地址
    /// （经网关接入时取自网关头，不是回环连接的地址）；<paramref name="local"/> 仅网关接入时有值（只用于日志）。
    /// </summary>
    private void BeginViewer(TcpClient tcp, IPEndPoint remote, IPEndPoint? local, int generation, CancellationToken ct, bool keepAlive)
    {
        var ip = NormalizeAddress(remote.Address);
        if (!TryReserveConnection(ip))
        {
            // 连接数超限：直接关闭，不读取任何数据
            tcp.Dispose();
            return;
        }
        if (keepAlive) EnableKeepAlive(tcp.Client);
        // 关掉 Nagle：光标、码率等小消息立即发出
        tcp.NoDelay = true;
        _ = Task.Run(async () =>
        {
            int pendingReleased = 0;
            void ReleasePendingOnce()
            {
                if (Interlocked.Exchange(ref pendingReleased, 1) == 0) ReleasePending(ip);
            }
            try
            {
                await HandleViewerAsync(tcp, remote, local, generation, ReleasePendingOnce, ct);
            }
            finally
            {
                ReleasePendingOnce();
                Interlocked.Decrement(ref _connectionCount);
            }
        });
    }

    /// <param name="helloReceived">读到（或放弃等待）hello 后调用：该连接不再计入同一 IP 的未握手连接数。</param>
    private async Task HandleViewerAsync(TcpClient tcp, IPEndPoint remote, IPEndPoint? local, int generation, Action helloReceived, CancellationToken ct)
    {
        var remoteIp = remote.Address;
        var sessionId = Guid.NewGuid().ToString("N")[..8];
        var stream = tcp.GetStream();
        // 按行读取且限制单行长度：对方持续发送不含换行的数据时断开，而不是无限缓存
        var reader = new BoundedLineReader(stream, ScreenShareProtocol.MaxViewerMessageBytes);
        var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        bool registered = false;

        try
        {
            string? helloLine;
            using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // 连上后迟迟不发 hello 的连接按超时断开
                helloCts.CancelAfter(HelloTimeout);
                helloLine = await reader.ReadLineAsync(helloCts.Token);
            }
            helloReceived();
            var hello = TryParse(helloLine);
            if (hello?.Type == ScreenShareProtocol.Types.Thumbnail)
            {
                // 观看端列表的缩略图：回一行后断开，不计入观众
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ControlMsg
                {
                    Type = ScreenShareProtocol.Types.Thumbnail,
                    Image = await GetThumbnailAsync()
                }));
                return;
            }
            if (hello is null || hello.Type != ScreenShareProtocol.Types.Hello) return;
            if (hello.Proto is not >= ScreenShareProtocol.Version)
            {
                // 旧版观众（1.x）：说明原因后断开
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ControlMsg
                {
                    Type = ScreenShareProtocol.Types.Error,
                    Message = ScreenShareProtocol.ViewerTooOldMessage
                }));
                return;
            }

            var decoders = VideoCodecs.ParseWireList(hello.Decoders);
            string viewerName = string.IsNullOrWhiteSpace(hello.ViewerName) ? remoteIp.ToString() : hello.ViewerName.Trim();
            var mediaIp = ResolveViewerMediaAddress(remoteIp, hello.UdpHost, IsLocalAddress, IsOnLocalSubnet);
            // 媒体路径：观众给了合法的 udp_channel 且本机也开着网关频道时经网关（观众的 65000 端口的该频道），否则旧方式发往观众的 UDP 端口
            var channel = _gatewayUdp;
            string? viewerChannel = channel is not null && ScreenShareProtocol.IsValidViewerChannel(hello.UdpChannel) ? hello.UdpChannel : null;
            int viewerUdpPort = viewerChannel is not null
                ? (channel!.GatewayPort > 0 ? channel.GatewayPort : PortGatewayProtocol.Port)
                : hello.UdpPort > 0 ? hello.UdpPort : MediaUdpPort;
            bool underlayFec = IsUnderlayFecEnabled?.Invoke(mediaIp) == true;
            var features = ScreenShareProtocol.Features.Supported(hello.Features);
            if (underlayFec)
            {
                features.Remove(ScreenShareProtocol.Features.Fec);
                features.Remove(ScreenShareProtocol.Features.AudioRed);
                ShareLog.Write($"观众 {viewerName}（{mediaIp}）所在网络已开启主程序 UDP FEC，跳过应用层视频 FEC 与音频冗余（避免嵌套）");
            }
            var session = new ViewerSession(sessionId, generation, tcp, writer, new IPEndPoint(mediaIp, viewerUdpPort), viewerName, decoders,
                _udpSender, viewerChannel is null ? null : channel, viewerChannel)
            {
                Modern = features.Count > 0,
                RxStats = features.Contains(ScreenShareProtocol.Features.RxStats),
                AudioRed = features.Contains(ScreenShareProtocol.Features.AudioRed),
                BitrateAuto = features.Contains(ScreenShareProtocol.Features.BitrateAuto)
            };

            // 选择整场格式：新观众与在场观众、共享端没有共同格式时拒绝新观众；格式变了就重建编码器并通知在场观众
            string? reject = null;
            VideoCodec welcomeCodec;
            string? welcomeNote;
            lock (_codecLock)
            {
                var encodable = AvailableEncodersLocked();
                var target = VideoCodecNegotiation.Choose(encodable, [.. _viewers.Values.Select(v => v.Decoders), decoders]);
                if (target is not { } chosen)
                {
                    reject = VideoCodecNegotiation.RejectMessage(encodable, decoders, _viewers.IsEmpty ? null : _sessionCodec);
                }
                else
                {
                    _viewers[sessionId] = session;
                    _pacer.AddViewer(sessionId, session.UdpEndPoint);
                    _pacer.SetViewerFec(sessionId, features.Contains(ScreenShareProtocol.Features.Fec));
                    registered = true;
                    if (chosen != _sessionCodec) SwitchCodecLocked(chosen, encodable, encoderFailed: false);
                }
                welcomeCodec = _sessionCodec;
                welcomeNote = _codecNote;
            }
            string viaText = local is null ? "旧端口" : $"网关 {remote}→{local}";
            string mediaText = viewerChannel is not null ? $"网关 UDP 频道 {viewerChannel}（{mediaIp}:{viewerUdpPort}）"
                : hello.UdpChannel is not null ? $"旧 UDP {mediaIp}:{viewerUdpPort}（对方要求频道 {hello.UdpChannel}，但{(channel is null ? "本机没有网关 UDP" : "频道名无效")}）"
                : $"旧 UDP {mediaIp}:{viewerUdpPort}";
            ShareLog.Write($"观众接入：{viewerName} TCP 经{viaText} 来源 {remoteIp} 报告地址 {hello.UdpHost ?? "-"} → 画面发往 {mediaText}，" +
                           $"解码 [{string.Join(",", decoders.Select(VideoCodecs.WireName))}] → {(reject is null ? VideoCodecs.WireName(welcomeCodec) : "拒绝：" + reject)}，" +
                           $"抗丢包 [{string.Join(",", features)}]");
            if (reject is not null)
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ControlMsg { Type = ScreenShareProtocol.Types.Error, Message = reject }));
                return;
            }
            StateChanged?.Invoke();

            int welcomeBitrate, welcomeSelected;
            lock (_bitrateLock)
            {
                welcomeBitrate = _bitrateMbps;
                welcomeSelected = _selectedMbps;
            }
            var streamer = _streamer;
            var enc = streamer?.CurrentEncoder;
            await session.SendAsync(new ControlMsg
            {
                Type = ScreenShareProtocol.Types.Welcome,
                SessionId = sessionId,
                Width = enc?.Width ?? 1920,
                Height = enc?.Height ?? 1080,
                Fps = EncoderFps(enc),
                Codec = VideoCodecs.WireName(welcomeCodec),
                CodecNote = welcomeNote,
                AllowControl = _settings.AllowRemoteControl,
                ControllerBusy = _controllerSessionId is not null,
                Proto = ScreenShareProtocol.Version,
                PluginVersion = PluginVersionText,
                BitrateMbps = SelectionFor(session, welcomeSelected),
                EffectiveMbps = welcomeBitrate,
                Features = features.Count > 0 ? features : null
            });

            // welcome 之前编码器若已换了尺寸（广播时跳过了未握手的观众），补发一次 video_config
            session.Welcomed = true;
            var current = _streamer?.CurrentEncoder;
            if (current is { } now && (enc is not { } sent || sent.Width != now.Width || sent.Height != now.Height))
            {
                await session.SendAsync(VideoConfigMessage(now.Width, now.Height, EncoderFps(now), note: null));
            }
            // 同理补发码率：握手期间有人改了码率时广播跳过了这位观众。在码率锁内比较并排队，
            // 与 bitrate_state 广播的先后一致（之后的广播都会包含这位观众）
            lock (_bitrateLock)
            {
                if (_bitrateMbps != welcomeBitrate || _selectedMbps != welcomeSelected)
                {
                    _ = SendQuietlyAsync(session, BitrateStateMessage(session, _selectedMbps, _bitrateMbps));
                }
            }
            // 光标线程立即给新观众补发当前光标
            session.RequestCursorResync();
            try { _cursorWake?.Set(); } catch { }
            streamer?.RequestKeyFrame();

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                var msg = TryParse(line);
                if (msg is null) continue;

                switch (msg.Type)
                {
                    case ScreenShareProtocol.Types.Pli:
                    {
                        long pliNow = Stopwatch.GetTimestamp();
                        long last = Interlocked.Read(ref _lastPliTicks);
                        if (pliNow - last >= PliMinIntervalTicks && Interlocked.CompareExchange(ref _lastPliTicks, pliNow, last) == last)
                        {
                            _streamer?.RequestKeyFrame();
                        }
                        break;
                    }
                    case ScreenShareProtocol.Types.Nack when msg.FrameId is { } nackFrame:
                        _pacer.Resend(sessionId, nackFrame, msg.Slices);
                        break;
                    case ScreenShareProtocol.Types.Mute:
                        session.AudioMuted = msg.Muted;
                        break;
                    case ScreenShareProtocol.Types.SetBitrate:
                        HandleSetBitrate(session, msg.BitrateMbps);
                        break;
                    case ScreenShareProtocol.Types.RxStats when session.RxStats:
                        HandleRxStats(sessionId, msg);
                        break;
                    case ScreenShareProtocol.Types.AcquireControl:
                        await GrantControlAsync(session, ct);
                        break;
                    case ScreenShareProtocol.Types.ReleaseControl:
                        lock (_controlLock)
                        {
                            if (_controlLease?.Viewer.Id == sessionId) ClearControlLocked();
                        }
                        break;
                    case ScreenShareProtocol.Types.Mouse:
                        lock (_controlLock)
                        {
                            if (_settings.AllowRemoteControl && _controllerSessionId == sessionId &&
                                _controlLease is { CancelledLocally: false })
                                InjectMouse(session, msg.X, msg.Y, msg.Flags, msg.MouseData);
                        }
                        break;
                    case ScreenShareProtocol.Types.Key:
                        lock (_controlLock)
                        {
                            if (_settings.AllowRemoteControl && _controllerSessionId == sessionId &&
                                _controlLease is { CancelledLocally: false })
                            {
                                try { _platform.InputInjector.InjectKey(msg.ScanCode, msg.Extended, msg.KeyUp); } catch { }
                            }
                        }
                        break;
                    // 旧版的 codecs 等未知消息忽略
                }
            }
        }
        catch
        {
        }
        finally
        {
            lock (_controlLock)
            {
                if (_controlLease?.Viewer.Id == sessionId) ClearControlLocked();
            }
            if (registered)
            {
                _viewers.TryRemove(sessionId, out _);
                _pacer.RemoveViewer(sessionId);
                bool restored;
                lock (_bitrateLock)
                {
                    restored = _adapter.Remove(sessionId) && ApplyAdaptedBitrateLocked("最后一位回报统计的观众离开");
                }
                if (restored) StateChanged?.Invoke();
                // 不能解首选格式的观众离开后，若剩下的观众都能解，恢复首选格式
                lock (_codecLock)
                {
                    if (_cts is { IsCancellationRequested: false })
                    {
                        var encodable = AvailableEncodersLocked();
                        if (VideoCodecNegotiation.Choose(encodable, [.. _viewers.Values.Select(v => v.Decoders)]) is { } better &&
                            better != _sessionCodec && IsPreferred(better, _sessionCodec))
                        {
                            SwitchCodecLocked(better, encodable, encoderFailed: false);
                        }
                    }
                }
            }
            tcp.Dispose();
            if (registered)
            {
                StateChanged?.Invoke();
            }
        }
    }

    private static ControlMsg? TryParse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            return JsonSerializer.Deserialize<ControlMsg>(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// set_bitrate：接受 0（自动）与 1~100（超过 99 的按 99），其他值忽略；变化后广播 bitrate_state（含发起者），同值时只回给发起者。
    /// 发送都不等待（卡住的观众不能阻塞发起者的读循环和它之后的远控输入）；在码率锁内排队，各观众收到的顺序与码率变化的顺序一致。
    /// </summary>
    private void HandleSetBitrate(ViewerSession requester, int? requested)
    {
        if (requested is not { } raw || !VideoBitrates.IsValidSelection(raw)) return;
        int mbps = raw == VideoBitrates.Auto ? raw : VideoBitrates.CapOf(raw);
        bool changed;
        lock (_bitrateLock)
        {
            // 观众选码率：上限与实际都改为所选（自动降低过的也恢复，之后按网络重新调整）；选自动时实际从起步值开始
            _adapter.SetCap(mbps);
            int effective = _adapter.Effective;
            bool effectiveChanged = _bitrateMbps != effective;
            changed = effectiveChanged || _selectedMbps != mbps;
            Volatile.Write(ref _selectedMbps, mbps);
            if (effectiveChanged)
            {
                Volatile.Write(ref _bitrateMbps, effective);
                Interlocked.Exchange(ref _bitrateChanged, 1);
            }
            if (changed)
            {
                BroadcastBitrateStateLocked();
            }
            else
            {
                _ = SendQuietlyAsync(requester, BitrateStateMessage(requester, mbps, effective));
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    /// <summary>观众的接收统计：更新它的校验比例，并按全部观众的情况自动调码率。</summary>
    private void HandleRxStats(string sessionId, ControlMsg msg)
    {
        long expected = msg.Expected ?? 0, lost = msg.Lost ?? 0, lostFrames = msg.LostFrames ?? 0;
        if (expected < 0 || lost < 0 || lostFrames < 0) return;
        bool changed;
        lock (_bitrateLock)
        {
            double backlogMs = _pacer.QueuedMs(sessionId);
            double queueDelayMs = msg.QueueDelayMs ?? 0;
            _adapter.Report(sessionId, expected, lost, lostFrames, backlogMs, msg.FecRecovered ?? 0, queueDelayMs);
            _pacer.SetViewerLoss(sessionId, _adapter.LossOf(sessionId), _adapter.SamplesOf(sessionId));
            changed = _adapter.Evaluate() &&
                      ApplyAdaptedBitrateLocked($"观众 {sessionId} 丢包 {_adapter.LossOf(sessionId):P1}、积压 {backlogMs:F0}ms、排队 {queueDelayMs:F0}ms");
        }
        if (changed) StateChanged?.Invoke();
    }

    /// <summary>把自动码率的结果用到编码器并广播（持有 <see cref="_bitrateLock"/> 时调用）；实际码率没变时返回 false。</summary>
    private bool ApplyAdaptedBitrateLocked(string reason)
    {
        int target = _adapter.Effective;
        if (target == _bitrateMbps || !VideoBitrates.IsValid(target)) return false;
        ShareLog.Write($"自动码率：{_bitrateMbps} → {target} Mbps（上限 {_selectedMbps}；{reason}）");
        Volatile.Write(ref _bitrateMbps, target);
        Interlocked.Exchange(ref _bitrateChanged, 1);
        BroadcastBitrateStateLocked();
        return true;
    }

    /// <summary>向全部已握手的观众广播当前码率（持有 <see cref="_bitrateLock"/> 时调用，发送不等待）。</summary>
    private void BroadcastBitrateStateLocked()
    {
        foreach (var session in _viewers.Values)
        {
            if (!session.Welcomed) continue;
            _ = SendQuietlyAsync(session, BitrateStateMessage(session, _selectedMbps, _bitrateMbps));
        }
    }

    /// <summary>
    /// bitrate_state：bitrate_mbps 为观众选的码率，effective_mbps 为实际编码码率。
    /// 旧版观众（不声明 features）只认 2/4/8/12/16/20，发给它最接近的旧档位（只影响它的显示）。
    /// </summary>
    private static ControlMsg BitrateStateMessage(ViewerSession session, int selectedMbps, int effectiveMbps) =>
        new()
        {
            Type = ScreenShareProtocol.Types.BitrateState,
            BitrateMbps = SelectionFor(session, selectedMbps),
            EffectiveMbps = effectiveMbps
        };

    /// <summary>发给这位观众的“所选码率”：不认识自动的观众收到上限 99（2.0.25/2.0.26）或旧档位（更早）。</summary>
    private static int SelectionFor(ViewerSession session, int selectedMbps) =>
        session.BitrateAuto ? selectedMbps
        : session.Modern ? VideoBitrates.CapOf(selectedMbps)
        : VideoBitrates.ToLegacy(VideoBitrates.CapOf(selectedMbps));

    // ---------------- 整场格式 ----------------

    private List<VideoCodec> AvailableEncodersLocked() => [.. EncodeCodecs.Where(c => !_failedCodecs.Contains(c))];

    private static bool IsPreferred(VideoCodec a, VideoCodec b)
    {
        var order = VideoCodecs.Preference;
        int ia = -1, ib = -1;
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i] == a) ia = i;
            if (order[i] == b) ib = i;
        }
        return ia >= 0 && (ib < 0 || ia < ib);
    }

    /// <summary>（持有 _codecLock）用当前整场格式重建采集管线；旧管线取消后发出的帧被丢弃。</summary>
    private void StartCaptureLocked(CancellationToken serverCt)
    {
        if (_sessionVideoOptions is not { } initial) return;
        _captureCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        _captureCts = cts;
        var options = initial with { Codec = _sessionCodec };
        var token = cts.Token;
        var capture = new CaptureHost(this, options, token);
        Volatile.Write(ref _captureHost, capture);
        _captureTask = Task.Run(() => CaptureLoopAsync(options, capture, token));
    }

    /// <summary>（持有 _codecLock）切换整场格式：重建编码器、向已握手的观众广播带 codec / codec_note 的 video_config，并通知界面。</summary>
    private void SwitchCodecLocked(VideoCodec codec, IReadOnlyCollection<VideoCodec> encodable, bool encoderFailed)
    {
        var previous = _sessionCodec;
        _sessionCodec = codec;
        _codecNote = VideoCodecNegotiation.Note(
            codec, encodable, [.. _viewers.Values.Select(v => new VideoCodecNegotiation.Viewer(v.Name, v.Decoders))], encoderFailed, SoftwareEncodeCodecs);
        string note = _codecNote ?? VideoCodecNegotiation.RestoredNote(codec);
        if (_cts is { IsCancellationRequested: false } serverCts)
        {
            StartCaptureLocked(serverCts.Token);
        }
        var size = _streamer?.CurrentEncoder;
        var msg = VideoConfigMessage(size?.Width ?? 1920, size?.Height ?? 1080, _settings.Fps, note);
        foreach (var session in _viewers.Values)
        {
            if (session.Welcomed) _ = SendQuietlyAsync(session, msg);
        }
        if (previous != codec)
        {
            _ = Task.Run(() =>
            {
                CodecChanged?.Invoke(note);
                StateChanged?.Invoke();
            });
        }
    }

    /// <summary>当前格式的编码器无法启动：换下一个全部观众都能解的格式重来；没有可换的格式时返回 false。</summary>
    private bool TrySwitchAfterEncoderFailure(VideoCodec failed)
    {
        lock (_codecLock)
        {
            if (_cts is not { IsCancellationRequested: false } || _sessionCodec != failed) return false;
            _failedCodecs.Add(failed);
            var encodable = AvailableEncodersLocked();
            if (VideoCodecNegotiation.Choose(encodable, [.. _viewers.Values.Select(v => v.Decoders)]) is not { } next) return false;
            SwitchCodecLocked(next, encodable, encoderFailed: true);
            return true;
        }
    }

    private async Task CaptureLoopAsync(VideoStreamOptions options, CaptureHost capture, CancellationToken ct)
    {
        VideoStreamResult result = VideoStreamResult.Stopped;
        IVideoStreamer? streamer = null;
        try
        {
            streamer = _platform.CreateVideoStreamer(options);
            _streamer = streamer;
            result = await streamer.RunAsync(capture, ct);
        }
        catch
        {
            result = options.Target.IsWindow ? VideoStreamResult.TargetClosed : VideoStreamResult.Stopped;
        }
        finally
        {
            Interlocked.CompareExchange(ref _captureHost, null, capture);
            if (ReferenceEquals(_streamer, streamer)) _streamer = null;
            try { streamer?.Dispose(); } catch { }
        }

        if (ct.IsCancellationRequested) return;
        switch (result.Reason)
        {
            case VideoStreamEndReason.TargetClosed:
                _ = Task.Run(() =>
                {
                    Stop();
                    CaptureTargetClosed?.Invoke();
                });
                break;
            case VideoStreamEndReason.Unavailable:
                // 例如本机 H.265 编码器无法启动：全部观众都能解 H.264 时改用 H.264 继续共享
                if (TrySwitchAfterEncoderFailure(options.Codec)) break;
                string message = string.IsNullOrWhiteSpace(result.Message) ? Tr("当前系统无法开始屏幕采集。", "Screen capture can't start on this system.") : result.Message;
                _ = Task.Run(() =>
                {
                    Stop();
                    CaptureUnavailable?.Invoke(message);
                });
                break;
        }
    }

    // ---------------- 光标（使用主控端鼠标） ----------------

    /// <summary>
    /// 光标线程：有已握手的观众时以最高 60 Hz 采样，换算到编码画面后按观众只在变化时发送 cursor（新形状先发 cursor_shape，每位观众每个形状只发一次）。
    /// 每位观众同时最多有一批光标消息在发送，慢的观众直接跳过中间状态，只收到最新状态。
    /// </summary>
    private void CursorLoop(AutoResetEvent wake, int generation, CancellationToken ct)
    {
        var registry = new CursorShapeRegistry();
        CursorWireState? current = null;
        long interval = Stopwatch.Frequency / ScreenShareProtocol.MaxCursorRate;
        long next = Stopwatch.GetTimestamp();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!HasWelcomedViewers(generation) || _platform.CursorSource is NullCursorSource)
                {
                    // 没有观众，或平台取不到光标（观众按“光标未知”处理）：不采样
                    wake.WaitOne(100);
                    next = Stopwatch.GetTimestamp();
                    continue;
                }

                long now = Stopwatch.GetTimestamp();
                if (now < next)
                {
                    int waitMs = (int)((next - now) * 1000 / Stopwatch.Frequency);
                    wake.WaitOne(Math.Max(1, waitMs));
                    continue;
                }
                next = now - next > interval ? now + interval : next + interval;

                current = SampleCursor(registry, current) ?? current;
                if (current is { } state)
                {
                    PushCursor(state, registry, generation);
                }
            }
        }
        catch
        {
            // 光标只是辅助信息：出错时停止光标转发，不影响视频
        }
        finally
        {
            wake.Dispose();
        }
    }

    private bool HasWelcomedViewers(int generation)
    {
        foreach (var session in _viewers.Values)
        {
            if (session.Welcomed && session.Generation == generation) return true;
        }
        return false;
    }

    /// <summary>采样一次；平台取不到光标或还没有编码几何时返回 null（保持上次的状态，不发新消息）。</summary>
    private CursorWireState? SampleCursor(CursorShapeRegistry registry, CursorWireState? previous)
    {
        var capture = Volatile.Read(ref _captureHost);
        if (capture?.Geometry is not { } geometry) return null;
        var source = _platform.CursorSource;
        CursorSample? sample;
        try
        {
            sample = source.Sample(capture.Target, geometry.SourceWidth, geometry.SourceHeight);
        }
        catch
        {
            sample = null;
        }
        if (sample is not { } s) return null;

        // 形状随画面一起缩放（采集源像素 → 编码画面像素），观看端看到的光标相对画面内容的大小与共享端屏幕上一致
        double shapeScale = CursorGeometry.ShapeScale(geometry.SourceWidth, geometry.SourceHeight, geometry.OutputWidth, geometry.OutputHeight);
        long shapeId = registry.Resolve(s.ShapeKey, key =>
        {
            try
            {
                return source.GetShape(key);
            }
            catch
            {
                return null;
            }
        }, shapeScale);
        return CursorStateBuilder.Build(s, shapeId, previous, geometry.SourceWidth, geometry.SourceHeight, geometry.OutputWidth, geometry.OutputHeight);
    }

    private void PushCursor(CursorWireState state, CursorShapeRegistry registry, int generation)
    {
        foreach (var session in _viewers.Values)
        {
            if (!session.Welcomed || session.Generation != generation || !session.NeedsCursor(state)) continue;
            if (!session.TryBeginCursorSend()) continue;

            var batch = new List<ControlMsg>(2);
            long shapeId = state.ShapeId;
            if (shapeId > 0 && !session.HasSentShape(shapeId))
            {
                if (registry.Get(shapeId) is { } shape)
                {
                    batch.Add(new ControlMsg
                    {
                        Type = ScreenShareProtocol.Types.CursorShape,
                        ShapeId = shape.ShapeId,
                        Width = shape.Width,
                        Height = shape.Height,
                        HotspotX = shape.HotspotX,
                        HotspotY = shape.HotspotY,
                        Png = shape.PngBase64
                    });
                    session.MarkShapeSent(shapeId);
                }
                else
                {
                    shapeId = 0;
                }
            }
            batch.Add(new ControlMsg
            {
                Type = ScreenShareProtocol.Types.Cursor,
                X = state.X,
                Y = state.Y,
                Visible = state.Visible,
                ShapeId = shapeId
            });
            session.MarkCursorSent(state);
            _ = SendCursorBatchAsync(session, batch);
        }
    }

    private static async Task SendCursorBatchAsync(ViewerSession session, List<ControlMsg> batch)
    {
        try
        {
            await session.SendManyAsync(batch);
        }
        catch
        {
        }
        finally
        {
            session.EndCursorSend();
        }
    }

    // ---------------- IVideoStreamHost ----------------

    bool IVideoStreamHost.HasViewers => !_viewers.IsEmpty;

    int IVideoStreamHost.BitrateMbps => BitrateMbps;

    bool IVideoStreamHost.ConsumeBitrateChanged() => Interlocked.Exchange(ref _bitrateChanged, 0) == 1;

    void IVideoStreamHost.ReportEffectiveBitrate(int requestedMbps, int effectiveMbps) => ApplyEffectiveBitrate(requestedMbps, effectiveMbps);

    /// <summary>
    /// 编码器没能换到 <paramref name="requestedMbps"/>、仍按 <paramref name="effectiveMbps"/> 编码：当前码率改回实际值并广播，
    /// 显示与实际一致。处理期间又有新的码率请求（当前值已不是 <paramref name="requestedMbps"/> 或还有未处理的变化）时不改。
    /// </summary>
    private void ApplyEffectiveBitrate(int requestedMbps, int effectiveMbps)
    {
        if (requestedMbps == effectiveMbps || !VideoBitrates.IsValid(effectiveMbps)) return;
        bool reverted = false;
        lock (_bitrateLock)
        {
            if (_bitrateMbps == requestedMbps && Volatile.Read(ref _bitrateChanged) == 0)
            {
                Volatile.Write(ref _bitrateMbps, effectiveMbps);
                if (_selectedMbps == requestedMbps && _selectedMbps != VideoBitrates.Auto)
                {
                    // 观众选的码率没能生效：所选也改回实际值（与 2.0.24 一致，显示与实际相符）
                    Volatile.Write(ref _selectedMbps, effectiveMbps);
                    _adapter.SetCap(effectiveMbps);
                }
                BroadcastBitrateStateLocked();
                reverted = true;
            }
        }
        if (reverted) StateChanged?.Invoke();
    }

    void IVideoStreamHost.OnEncodedFrame(byte[] annexB, long ptsUs) => FanoutVideoFrame(annexB, ptsUs, SessionCodec);

    void IVideoStreamHost.BroadcastVideoConfig(int width, int height, int fps) => BroadcastVideoConfig(width, height, fps);

    void IVideoStreamHost.UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight) =>
        Volatile.Read(ref _captureHost)?.UpdateGeometry(sourceWidth, sourceHeight, outputWidth, outputHeight);

    void IVideoStreamHost.NotifyStateChanged() => StateChanged?.Invoke();

    /// <summary>编码器的实际帧率（软件编码限 30fps）；还没有编码器或未给出时为共享设置的帧率。</summary>
    private int EncoderFps(VideoEncoderInfo? encoder) => encoder is { Fps: > 0 } e ? e.Fps : _settings.Fps;

    /// <param name="note">格式刚变化时的说明；只是尺寸变化时为 null（观看端只在格式变化时提示）。</param>
    private ControlMsg VideoConfigMessage(int width, int height, int fps, string? note) => new()
    {
        Type = ScreenShareProtocol.Types.VideoConfig,
        Width = width,
        Height = height,
        Fps = fps,
        Codec = VideoCodecs.WireName(SessionCodec),
        CodecNote = note
    };

    private void BroadcastVideoConfig(int width, int height, int fps)
    {
        var msg = VideoConfigMessage(width, height, fps, note: null);
        foreach (var session in _viewers.Values)
        {
            // 尚未收到 welcome 的观众由握手流程补发，避免 video_config 抢在 welcome 之前
            if (!session.Welcomed) continue;
            _ = SendQuietlyAsync(session, msg);
        }
    }

    private static async Task SendQuietlyAsync(ViewerSession session, ControlMsg msg)
    {
        try
        {
            await session.SendAsync(msg);
        }
        catch
        {
        }
    }

    private long _statFrames;
    private long _statBytes;
    private long _statSendErrors;
    private long _statSince = Environment.TickCount64;

    /// <summary>诊断日志：有观众时每 10 秒记一次发出的帧数、字节数与发送失败次数。</summary>
    private void LogSendStats(int bytes, VideoCodec codec)
    {
        Interlocked.Increment(ref _statFrames);
        Interlocked.Add(ref _statBytes, bytes);
        long now = Environment.TickCount64;
        long since = Interlocked.Read(ref _statSince);
        if (now - since < 10_000 || Interlocked.CompareExchange(ref _statSince, now, since) != since) return;
        long frames = Interlocked.Exchange(ref _statFrames, 0);
        long total = Interlocked.Exchange(ref _statBytes, 0);
        long errors = Interlocked.Exchange(ref _statSendErrors, 0);
        string targets = string.Join(", ", _viewers.Values.Select(v => v.UdpEndPoint.ToString()));
        ShareLog.Write($"已发送 {frames} 帧 {total / 1024} KB（{VideoCodecs.WireName(codec)}，{(now - since) / 1000} 秒）→ {targets}；发送失败 {errors} 次；" +
                       $"码率 {BitrateMbps}/{SelectedBitrateMbps} Mbps，限速 {_pacer.PacingMbps:F0} Mbps，累计重传 {_pacer.Retransmitted}、校验包 {_pacer.ParitySent}、积压丢弃 {_pacer.Dropped}");
    }

    private void FanoutVideoFrame(byte[] annexB, long ptsUs, VideoCodec codec)
    {
        LogSendStats(annexB.Length, codec);
        uint frameId = Interlocked.Increment(ref _frameCounter);
        var packets = BuildVideoPackets(annexB, ptsUs, codec, frameId);
        if (packets.Length == 0) return;
        // 经限速队列发出（平滑关键帧突发），并留存供 nack 重传；支持纠错的观众另收校验包（关键帧总有）
        _pacer.BitrateMbps = BitrateMbps;
        _pacer.SendFrame(frameId, packets, VideoCodecs.ContainsKeyFrame(codec, annexB));
    }

    /// <summary>一帧切成 UDP 分片：头 19 字节（'E' 'T'、包类型、帧号、分片序号、分片数、时间戳）+ 最多 <see cref="MaxSlicePayload"/> 字节数据。</summary>
    internal static byte[][] BuildVideoPackets(byte[] annexB, long ptsUs, VideoCodec codec, uint frameId)
    {
        int sliceCount = (annexB.Length + MaxSlicePayload - 1) / MaxSlicePayload;
        if (sliceCount <= 0 || sliceCount > ushort.MaxValue) return [];
        var packets = new byte[sliceCount][];
        for (int i = 0; i < sliceCount; i++)
        {
            int offset = i * MaxSlicePayload;
            int len = Math.Min(MaxSlicePayload, annexB.Length - offset);
            var packet = new byte[19 + len];
            packet[0] = 0x45; // 'E'
            packet[1] = 0x54; // 'T'
            packet[2] = VideoCodecs.PacketType(codec);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(3, 4), frameId);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7, 2), (ushort)i);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9, 2), (ushort)sliceCount);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(11, 8), ptsUs);
            Buffer.BlockCopy(annexB, offset, packet, 19, len);
            packets[i] = packet;
        }
        return packets;
    }

    private void SendMediaPacket(byte[] packet, string viewerId, IPEndPoint to)
    {
        try
        {
            if (_viewers.TryGetValue(viewerId, out var viewer)) viewer.SendMedia(packet);
            else _udpSender.Send(packet, packet.Length, to);
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _statSendErrors) == 1) ShareLog.Write($"媒体 UDP 发送失败 → {to}：{ex.Message}");
        }
    }

    /// <summary>一个 Opus 音频包的时长（20 ms，微秒）。</summary>
    internal const long AudioFrameUs = 20_000;

    /// <summary>
    /// 计算下一包音频的高精度单调时间戳（微秒）：
    /// 连续流严格按 20 ms 步进，消除系统时钟粗糙度与 WASAPI 批量回调引起的锯齿；
    /// 静音停顿超过 100 ms 或漂移超过 40 ms 时重新对齐到真实单调时钟，保持音画同步。
    /// </summary>
    internal static long NextAudioTimestampUs(long nowUs, ref long lastPtsUs, ref bool hasLast)
    {
        if (!hasLast)
        {
            hasLast = true;
            lastPtsUs = nowUs;
            return nowUs;
        }
        long next = lastPtsUs + AudioFrameUs;
        long drift = nowUs - next;
        if (drift > 100_000 || drift < -100_000)
        {
            // 静音停顿后恢复或系统大幅卡顿：直接对齐当前时钟
            lastPtsUs = nowUs;
            return nowUs;
        }
        if (drift > 40_000 || drift < -40_000)
        {
            // 声卡晶振漂移超出 40 ms：平滑向真实时钟靠拢一半，既不跳变也不累积漂移
            next += drift / 2;
        }
        lastPtsUs = next;
        return next;
    }

    private void OnOpusAudioPacket(byte[] opus)
    {
        if (!_settings.ShareAudio || _viewers.IsEmpty || opus.Length == 0 || opus.Length > ushort.MaxValue)
        {
            _prevOpus = null;
            _hasLastAudioPts = false;
            return;
        }
        uint seq = Interlocked.Increment(ref _audioSeq);
        long nowUs = Stopwatch.GetElapsedTime(0).Ticks / 10;
        long timestampUs = NextAudioTimestampUs(nowUs, ref _lastAudioPtsUs, ref _hasLastAudioPts);
        var prev = _prevOpus;
        _prevOpus = opus;
        byte[]? plain = null, red = null;

        foreach (var v in _viewers.Values)
        {
            if (v.AudioMuted) continue;
            var packet = v.AudioRed
                ? red ??= BuildAudioPacket(VideoCodecs.AudioRedPacketType, seq, timestampUs, opus, prev)
                : plain ??= BuildAudioPacket(VideoCodecs.AudioPacketType, seq, timestampUs, opus, null);
            try { v.SendMedia(packet); } catch { }
        }
    }

    /// <summary>
    /// 音频包：15 字节头（'E' 'T'、类型、序号、时间戳）+ Opus。冗余包（0x06）在 Opus 前加 u16 上一包长度与上一包 Opus（没有时长度为 0）。
    /// </summary>
    internal static byte[] BuildAudioPacket(byte type, uint seq, long timestampUs, byte[] opus, byte[]? prev)
    {
        bool red = type == VideoCodecs.AudioRedPacketType;
        int prevLen = red && prev is { Length: > 0 and <= ushort.MaxValue } ? prev.Length : 0;
        var packet = new byte[15 + (red ? 2 + prevLen : 0) + opus.Length];
        packet[0] = 0x45;
        packet[1] = 0x54;
        packet[2] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(3, 4), seq);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(7, 8), timestampUs);
        int pos = 15;
        if (red)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(pos, 2), (ushort)prevLen);
            pos += 2;
            if (prevLen > 0) Buffer.BlockCopy(prev!, 0, packet, pos, prevLen);
            pos += prevLen;
        }
        Buffer.BlockCopy(opus, 0, packet, pos, opus.Length);
        return packet;
    }

    /// <summary>
    /// 观看端坐标（相对编码画面，含黑边）→ 采集源内的归一化坐标（扣除 <see cref="ColorConvert.ComputeLetterboxFit"/> 的黑边），
    /// 再交给平台注入。
    /// </summary>
    private void InjectMouse(ViewerSession session, double normX, double normY, uint flags, int mouseData)
    {
        var capture = Volatile.Read(ref _captureHost);
        if (capture is null || !capture.IsRunning) return;
        var target = capture.Target;
        var geometry = capture.Geometry;
        var g = geometry ?? DefaultGeometry;
        double srcNormX, srcNormY;
        if (target.IsWindow)
        {
            if (geometry is null) return;
            if (TryMapViewerToWindow(normX, normY, geometry, out srcNormX, out srcNormY))
            {
                session.LastWindowMousePosition = (capture, srcNormX, srcNormY);
            }
            else
            {
                // 拖出画面后只转发抬键，沿用同一条采集管线上最近的有效位置。
                const uint upFlags = RemoteMouseFlags.LeftUp | RemoteMouseFlags.RightUp |
                    RemoteMouseFlags.MiddleUp | RemoteMouseFlags.XUp;
                if (!double.IsFinite(normX) || !double.IsFinite(normY) || (flags & upFlags) == 0 ||
                    (flags & ~(upFlags | RemoteMouseFlags.Move)) != 0 ||
                    session.LastWindowMousePosition is not { } last || last.Capture != capture)
                {
                    return;
                }
                flags &= upFlags;
                (srcNormX, srcNormY) = (last.X, last.Y);
            }
        }
        else
        {
            (srcNormX, srcNormY) = MapViewerToSource(normX, normY, g.SourceWidth, g.SourceHeight, g.OutputWidth, g.OutputHeight);
        }
        try
        {
            if (ReferenceEquals(capture, Volatile.Read(ref _captureHost)) && capture.IsRunning)
                _platform.InputInjector.InjectMouse(target, srcNormX, srcNormY, flags, mouseData, g.SourceWidth, g.SourceHeight);
        }
        catch
        {
        }
    }

    private static bool TryMapViewerToWindow(double normX, double normY, StreamGeometry geometry, out double x, out double y)
    {
        var (padX, padY, fitW, fitH) = ColorConvert.ComputeLetterboxFit(
            geometry.SourceWidth, geometry.SourceHeight, geometry.OutputWidth, geometry.OutputHeight);
        x = (normX * geometry.OutputWidth - padX) / fitW;
        y = (normY * geometry.OutputHeight - padY) / fitH;
        return x is >= 0 and < 1 && y is >= 0 and < 1;
    }

    /// <summary>纯函数：编码画面上的归一化坐标 → 采集源上的归一化坐标（0~1）。逆运算见 <see cref="CursorGeometry.MapSourceToViewer"/>。</summary>
    public static (double X, double Y) MapViewerToSource(double normX, double normY, int srcW, int srcH, int dstW, int dstH)
    {
        var (padX, padY, fitW, fitH) = ColorConvert.ComputeLetterboxFit(srcW, srcH, dstW, dstH);
        double dstPxX = Math.Clamp(normX, 0, 1) * dstW;
        double dstPxY = Math.Clamp(normY, 0, 1) * dstH;
        double srcNormX = Math.Clamp((dstPxX - padX) / Math.Max(1, fitW), 0.0, 1.0);
        double srcNormY = Math.Clamp((dstPxY - padY) / Math.Max(1, fitH), 0.0, 1.0);
        return (srcNormX, srcNormY);
    }

    public async ValueTask DisposeAsync()
    {
        var cursorThread = _cursorThread;
        Stop();
        try { await _noticeClosed.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        try { _gatewayCts?.Cancel(); } catch { }
        var gatewayTcp = _gatewayTcp;
        _gatewayTcp = null;
        if (gatewayTcp is not null) await gatewayTcp.DisposeAsync();
        _gatewayUdp?.Dispose();
        _gatewayUdp = null;
        _pacer.Dispose();
        _udpSender.Dispose();
        if (_captureTask is not null)
        {
            try { await _captureTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
        cursorThread?.Join(TimeSpan.FromSeconds(1));
    }

    /// <summary>采集源尺寸与编码输出尺寸（远控与光标坐标换算用）。</summary>
    private sealed class ControlLease(ViewerSession viewer)
    {
        public ViewerSession Viewer { get; } = viewer;
        public IRemoteControlNotice? Notice { get; set; }
        public volatile bool CancelledLocally;
    }

    private sealed record StreamGeometry(int SourceWidth, int SourceHeight, int OutputWidth, int OutputHeight);

    /// <summary>
    /// 一条采集管线看到的服务端：帧按这条管线的格式打 UDP 包类型；管线被取消（换格式、停止共享）后发出的帧与 video_config 一律丢弃，
    /// 新旧编码器交接时观众不会收到格式与包类型不符的帧。
    /// </summary>
    private sealed class CaptureHost(ScreenShareServer server, VideoStreamOptions options, CancellationToken ct) : IVideoStreamHost
    {
        private volatile StreamGeometry? _pendingGeometry;
        private volatile StreamGeometry? _encodedGeometry;

        private IVideoStreamHost Server => server;

        public VideoCaptureTarget Target => options.Target;

        public bool IsRunning => !ct.IsCancellationRequested;

        public StreamGeometry? Geometry => Target.IsWindow ? _encodedGeometry : _pendingGeometry;

        public bool HasViewers => Server.HasViewers;

        public int BitrateMbps => Server.BitrateMbps;

        public bool ConsumeBitrateChanged() => Server.ConsumeBitrateChanged();

        public void ReportEffectiveBitrate(int requestedMbps, int effectiveMbps)
        {
            if (!ct.IsCancellationRequested) Server.ReportEffectiveBitrate(requestedMbps, effectiveMbps);
        }

        public void OnEncodedFrame(byte[] annexB, long ptsUs)
        {
            if (!IsRunning) return;
            _encodedGeometry = _pendingGeometry;
            server.FanoutVideoFrame(annexB, ptsUs, options.Codec);
        }

        public void BroadcastVideoConfig(int width, int height, int fps)
        {
            if (!ct.IsCancellationRequested) server.BroadcastVideoConfig(width, height, fps);
        }

        public void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight)
        {
            if (IsRunning)
                _pendingGeometry = new StreamGeometry(Math.Max(1, sourceWidth), Math.Max(1, sourceHeight), Math.Max(1, outputWidth), Math.Max(1, outputHeight));
        }

        public void NotifyStateChanged() => Server.NotifyStateChanged();
    }

    private sealed class ViewerSession(
        string id, int generation, TcpClient tcp, StreamWriter writer, IPEndPoint udpEndPoint, string name, IReadOnlyList<VideoCodec> decoders,
        UdpClient legacyUdp, GatewayUdpChannel? gatewayChannel, string? gatewayChannelName) : IDisposable
    {
        /// <summary>
        /// 向这位观众发一个媒体包（视频分片 / 音频共用）：有网关频道时经网关发往 <see cref="UdpEndPoint"/>（观众地址 + 网关端口）的观众频道，
        /// 否则用旧的无绑定 UDP 发往观众的 UDP 端口。发送失败抛出异常，由调用方统计。
        /// </summary>
        public void SendMedia(ReadOnlySpan<byte> packet)
        {
            if (gatewayChannel is not null) gatewayChannel.Send(packet, UdpEndPoint, gatewayChannelName!);
            else legacyUdp.Send(packet, UdpEndPoint);
        }

        /// <summary>观众名（hello 的 viewer_name），用于格式切换的提示。</summary>
        public string Name { get; } = name;

        /// <summary>观众是 2.0.25 及更新的版本（hello 带 features）：接受任意 1~100 的码率。</summary>
        public bool Modern { get; init; }

        /// <summary>观众会回报接收统计（rx_stats）。</summary>
        public bool RxStats { get; init; }

        /// <summary>观众接收音频冗余包（0x06）。</summary>
        public bool AudioRed { get; init; }

        /// <summary>观众认识“自动”码率（bitrate_mbps 为 0，2.0.27 起）。</summary>
        public bool BitrateAuto { get; init; }

        /// <summary>观众能解码的格式（hello 的 decoders，硬件或软件）。</summary>
        public IReadOnlyList<VideoCodec> Decoders { get; } = decoders;

        /// <summary>每位观众记住的已发形状数上限；超过时清空（之后的形状重新发送，观看端按 id 覆盖）。</summary>
        private const int MaxTrackedShapes = 1024;

        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly HashSet<long> _sentShapes = [];
        private volatile bool _welcomed;
        private volatile bool _cursorResync;
        private int _cursorSending;
        private CursorWireState? _lastCursor;

        public string Id { get; } = id;

        /// <summary>所属的那次共享（Start 的序号）。</summary>
        public int Generation { get; } = generation;

        public (CaptureHost Capture, double X, double Y)? LastWindowMousePosition { get; set; }

        public IPEndPoint UdpEndPoint { get; } = udpEndPoint;
        public bool AudioMuted { get; set; }

        /// <summary>已发送 welcome；此后才接收 video_config、bitrate_state 与光标消息。</summary>
        public bool Welcomed
        {
            get => _welcomed;
            set => _welcomed = value;
        }

        // 以下光标状态只在光标线程上读写（RequestCursorResync 除外）

        public void RequestCursorResync() => _cursorResync = true;

        public bool NeedsCursor(CursorWireState state) => _cursorResync || _lastCursor != state;

        public bool HasSentShape(long shapeId) => _sentShapes.Contains(shapeId);

        public void MarkShapeSent(long shapeId)
        {
            if (_sentShapes.Count >= MaxTrackedShapes) _sentShapes.Clear();
            _sentShapes.Add(shapeId);
        }

        public void MarkCursorSent(CursorWireState state)
        {
            _lastCursor = state;
            _cursorResync = false;
        }

        public bool TryBeginCursorSend() => Interlocked.CompareExchange(ref _cursorSending, 1, 0) == 0;

        public void EndCursorSend() => Volatile.Write(ref _cursorSending, 0);

        public async Task SendAsync(ControlMsg msg)
        {
            await _lock.WaitAsync();
            try
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(msg));
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>连续写入多条消息，中间不插入其他消息（cursor_shape 必须紧挨在用到它的 cursor 之前）。</summary>
        public async Task SendManyAsync(IReadOnlyList<ControlMsg> messages)
        {
            await _lock.WaitAsync();
            try
            {
                foreach (var msg in messages)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(msg));
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        public void Dispose()
        {
            tcp.Dispose();
            _lock.Dispose();
        }
    }
}
