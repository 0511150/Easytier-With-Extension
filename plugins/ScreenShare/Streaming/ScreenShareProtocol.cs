using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Streaming;

/// <summary>
/// 屏幕共享网络协议 v2（TCP 按行 JSON，UDP 视频 / 音频分片；新版本之间走统一端口 65000，与旧版本之间走 TCP 39600 + 观众的 UDP 端口），三平台一致：
/// <list type="bullet">
///   <item>观→共 <c>hello { viewer_name, udp_port, proto = 2, decoders }</c>；共享端收到不带 proto ≥ 2 的 hello 时先回 <c>error</c> 再断开。
///   decoders（2.0.1 起）为观看端能解码的格式（"hevc" / "h264"；2.0.3 起 H.264 含软件解码），缺失时按只能解 H.265。</item>
///   <item>共→观 <c>welcome { session_id, width, height, fps, codec, codec_note, allow_control, controller_busy, proto = 2, bitrate_mbps }</c>；
///   观看端收到不带 proto ≥ 2 的 welcome 时断开并提示。codec 为整场当前的格式，codec_note 为改用 H.264 等的原因（给用户看）。</item>
///   <item>格式协商：共享端只有一路编码，整场使用同一格式——按 H.265、H.264 的顺序取共享端能编码、且全部观众都能解码的第一个
///   （H.265 只用硬件；H.264 硬件优先，2.0.3 起可回退到软件编解码，线路上不区分）；
///   观众进出或编码器无法启动时重新选择，变化时重建编码器并向全部观众广播带 codec / codec_note 的 video_config。
///   新观众与在场观众没有共同格式时，共享端回 error 拒绝这位新观众。</item>
///   <item>共→观 <c>error { message }</c>：拒绝连接或致命错误，随后断开。</item>
///   <item>观→共 <c>set_bitrate { bitrate_mbps }</c>（2.0.25 及更早为 2/4/8/12/16/20；2.0.26 起两端都新时为 1~100 的整数，旧版一端按不超过它的旧档位收发）；
///   共→观 <c>bitrate_state { bitrate_mbps }</c> 广播给全部观众。</item>
///   <item>共→观 <c>cursor_shape { shape_id, width, height, hotspot_x, hotspot_y, png }</c>（每个形状对每位观众只发一次；
///   位图为编码画面像素：共享端已按“采集源 → 编码画面”的比例缩放，观看端再按“显示宽度 / 编码宽度”缩放）与
///   <c>cursor { x, y, visible, shape_id }</c>（相对编码画面含黑边，仅在变化时发送，最多 60 次/秒）。</item>
///   <item>其余 <c>pli</c>、<c>mute</c>、<c>acquire_control</c>、<c>release_control</c>、<c>mouse</c>、<c>key</c>、<c>video_config</c>、
///   <c>control_policy</c>、<c>control_result</c> 与 1.x 相同（video_config 另带 codec / codec_note）。</item>
/// </list>
/// UDP 视频包类型 0x03（H.265）或 0x04（H.264），头 19 字节：魔数 'E''T'、类型、frameId(u32)、sliceIdx(u16)、sliceCnt(u16)、ptsUs(i64)，均为小端。
/// <para>
/// 抗丢包（2.0.25 起，按 hello / welcome 的 <c>features</c> 协商，旧版本两端各自忽略不认识的字段与包类型）：
/// 观众 hello 带 <c>features</c>（见 <see cref="Features"/>），共享端 welcome 回它支持的那部分。
/// <c>fec</c>：共享端在数据片后发校验包 0x05（见 <see cref="VideoFec"/>）；
/// <c>rx_stats</c>：观众每秒发 <c>rx_stats { expected, lost, fec, lost_frames, rtt_ms }</c>（上一秒的增量），共享端据此定每位观众的校验比例并自动调码率（见 <see cref="BitrateAdapter"/>），
/// welcome / bitrate_state 另带 <c>effective_mbps</c>（实际编码码率，低于观众选的 bitrate_mbps 表示已自动降低）；
/// <c>audio_red</c>：音频改发 0x06 包，头与 0x02 相同（15 字节），之后是 u16 上一包长度、上一包 Opus、本包 Opus，单个音频包丢失时用下一包里的副本补上。
/// </para>
/// </summary>
public static class ScreenShareProtocol
{
    /// <summary>本版本的协议号（hello / welcome 的 proto）。</summary>
    public const int Version = 2;

    /// <summary>统一端口网关（65000）上的服务名 / TCP 前导：共享端登记它接收观众的控制连接，并用它登记发送媒体的 UDP 频道。</summary>
    public const string GatewayService = "screen-share";

    /// <summary>观看端 UDP 频道名的前缀（<c>screen-share.v</c> + 8 位随机小写十六进制）；共享端只向这类频道名发送媒体。</summary>
    public const string ViewerChannelPrefix = "screen-share.";

    /// <summary>hello 的 udp_channel 是否合法：合法的网关频道名且以 <see cref="ViewerChannelPrefix"/> 开头（防止观众把媒体引向别的插件的频道）。</summary>
    public static bool IsValidViewerChannel(string? channel) =>
        EasyTierExt.Contracts.Ipc.PortGatewayProtocol.IsValidServiceName(channel) &&
        channel!.StartsWith(ViewerChannelPrefix, StringComparison.Ordinal) && channel.Length > ViewerChannelPrefix.Length;

    /// <summary>共享端拒绝旧版观众时发出的 error（按共享端的语言发出）。</summary>
    public static string ViewerTooOldMessage => Tr(ViewerTooOldMessageZh, ViewerTooOldMessageEn);
    private const string ViewerTooOldMessageZh = "对方的屏幕共享插件版本过旧，请升级到 2.0 或更高版本。";
    private const string ViewerTooOldMessageEn = "The other device's Screen Share plugin is too old. Update it to 2.0 or later.";

    /// <summary>观看端连上旧版共享端时的提示。常量同时用作识别原因的键，显示前经 <see cref="Localize"/> 换成当前语言。</summary>
    public const string SharerTooOldMessage = "对方的屏幕共享插件版本过旧（需要 2.0 或更高版本）。";

    /// <summary>本机 H.265 与 H.264 都不能解码（H.265 / H.264 硬件解码与 H.264 软件解码都不可用）时的提示（连接前检查，不连接）。</summary>
    public static string NoDecoderMessage => Tr("本机不支持 H.265 / H.264 解码（硬件与软件均不可用），无法观看。",
        "This device can't decode H.265 / H.264 (neither hardware nor software decoding is available), so you can't watch.");

    /// <summary>观看中硬件解码器反复故障、重建 3 次仍失败时的提示（H.265）。常量同时用作识别原因的键，显示前经 <see cref="Localize"/> 换成当前语言。</summary>
    public const string HardwareDecodeFailedMessage = "H.265 硬件解码失败，已断开。";

    /// <summary>观看中硬件解码器反复故障时的提示。</summary>
    public static string HardwareDecodeFailedMessageFor(Media.VideoCodec codec) =>
        Tr($"{Media.VideoCodecs.DisplayName(codec)} 硬件解码失败，已断开。", $"{Media.VideoCodecs.DisplayName(codec)} hardware decoding failed. Disconnected.");

    /// <summary>观看中解码器反复故障时的提示：软件解码器为“H.264 软件解码失败，已断开。”。</summary>
    public static string DecodeFailedMessageFor(Media.VideoCodec codec, bool software) =>
        software
            ? Tr($"{Media.VideoCodecs.DisplayName(codec)} 软件解码失败，已断开。", $"{Media.VideoCodecs.DisplayName(codec)} software decoding failed. Disconnected.")
            : HardwareDecodeFailedMessageFor(codec);

    /// <summary>对方发送的格式本机不能解码（如 2.0.0 共享端只发 H.265，而本机只能解 H.264）。</summary>
    public static string SharerCodecUnsupportedMessage(Media.VideoCodec codec)
    {
        string name = Media.VideoCodecs.DisplayName(codec);
        bool software = codec == Media.VideoCodecs.SoftwareCodec;
        bool hevc = codec == Media.VideoCodec.Hevc;
        return Tr(
            $"对方使用 {name}，本机不支持 {name} " + (software ? "解码" : "硬件解码") + "，无法观看。" +
            (hevc ? "对方升级屏幕共享插件到 2.0.1 或更高版本后可改用 H.264。" : string.Empty),
            $"The other device uses {name}, but this device doesn't support {name} " + (software ? "decoding" : "hardware decoding") + ", so you can't watch." +
            (hevc ? " After the other device updates Screen Share to 2.0.1 or later, it can switch to H.264." : string.Empty));
    }

    /// <summary>观看中迟迟收不全关键帧（丢包严重）时状态栏的提示（不断开，收到关键帧后恢复）。</summary>
    public static string WaitingForKeyFrameHint => Tr("网络丢包较多，正在等待关键帧", "Heavy packet loss, waiting for a key frame");
    /// <summary>连上后一直没收到任何视频包时的状态提示。</summary>
    public static string NoVideoYetHint => Tr("还没收到对方的画面：对方屏幕可能已锁定、关闭或休眠，或网络拦截了 UDP",
        "No video from the other device yet: its screen may be locked, off or asleep, or the network may be blocking UDP");

    /// <summary>画面中间的提示（宿主支持 viewport_message）：已连上、还没出画面。</summary>
    public static string WaitingForVideoMessage => Tr("已连接，正在等待画面…", "Connected, waiting for video…");

    /// <summary>画面中间的提示：连上后一直没收到任何视频包。</summary>
    public static string NoVideoYetCenterMessage => Tr("还没收到对方的画面\n对方屏幕可能已锁定、关闭或休眠，或网络拦截了 UDP",
        "No video from the other device yet\nIts screen may be locked, off or asleep, or the network may be blocking UDP");

    /// <summary>画面中间的提示：收到了媒体包，但来源地址不是共享端（组网转发改了来源地址），已按安全规则丢弃。</summary>
    public static string ForeignSourceMessage(string source, string sharer) =>
        Tr($"收到了画面数据，但来自 {source}，不是对方的地址 {sharer}\n地址校验没通过，画面已丢弃",
            $"Video data arrived from {source}, not from the other device's address {sharer}\nThe address check failed, so the video was dropped");

    /// <summary>远端关闭连接（停止共享、退出或网络中断）时的提示。常量同时用作识别原因的键，显示前经 <see cref="Localize"/> 换成当前语言。</summary>
    public const string RemoteClosedMessage = "与对方的连接已断开（对方可能已停止共享）。";

    /// <summary>共享端停止共享时发给观众的 error（插件 2.0.20 起，按共享端的语言发出）：观看端直接退出，不重连。</summary>
    public static string SharerStoppedMessage => Tr("对方已停止共享。", "The other device stopped sharing.");

    /// <summary>连不上对方时的提示。常量同时用作识别原因的键，显示前经 <see cref="Localize"/> 换成当前语言。</summary>
    public const string ConnectFailedMessage = "无法连接到对方的屏幕共享，请确认对方仍在共享且网络畅通后重试。";

    /// <summary>
    /// 显示用：上面用作键的常量（中文）换成当前语言的文字；其他消息原样返回（已是当前语言，或来自对方）。
    /// </summary>
    public static string Localize(string message) => !IsEnglish ? message : message switch
    {
        SharerTooOldMessage => "The other device's Screen Share plugin is too old (2.0 or later is required).",
        HardwareDecodeFailedMessage => "H.265 hardware decoding failed. Disconnected.",
        RemoteClosedMessage => "The connection to the other device was closed (it may have stopped sharing).",
        ConnectFailedMessage => "Can't connect to the other device's Screen Share. Make sure it's still sharing and the network is working, then try again.",
        ViewerTooOldMessageZh => ViewerTooOldMessageEn,
        _ => message
    };

    /// <summary>对方发来的“插件过旧”拒绝原因（任一语言）。</summary>
    internal static bool IsViewerTooOld(string message) => message is ViewerTooOldMessageZh or ViewerTooOldMessageEn;

    /// <summary>光标消息的最高频率（次/秒）。</summary>
    public const int MaxCursorRate = 60;

    /// <summary>cursor_shape 宽高上限。</summary>
    public const int MaxCursorShapeSize = 256;

    /// <summary>cursor_shape 的 png（base64）长度上限。</summary>
    public const int MaxCursorPngBase64Length = 512 * 1024;

    /// <summary>共享端读取观众消息（hello、mouse、key 等）的单行上限，超过即断开。</summary>
    public const int MaxViewerMessageBytes = 64 * 1024;

    /// <summary>观看端读取共享端消息的单行上限（cursor_shape 的 png 最多 512 KB base64），超过即断开。</summary>
    public const int MaxSharerMessageBytes = 1024 * 1024;

    /// <summary>共享端等待观众 hello 的时间，超时即断开。</summary>
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);

    /// <summary>共享端同时保持的 TCP 连接上限（观众与尚未握手的连接合计），超出的新连接直接关闭。</summary>
    public const int MaxConcurrentConnections = 64;

    /// <summary>同一来源 IP 尚未发 hello 的连接上限，超出的新连接直接关闭。</summary>
    public const int MaxPendingConnectionsPerIp = 4;

    /// <summary>hello / welcome 的 <c>features</c> 取值（2.0.25 起）。</summary>
    public static class Features
    {
        /// <summary>视频前向纠错（校验包 0x05）。</summary>
        public const string Fec = "fec";

        /// <summary>观众每秒回报接收统计（rx_stats），共享端据此调校验比例与码率。</summary>
        public const string RxStats = "rx_stats";

        /// <summary>音频冗余（0x06：每包带上一包的副本）。</summary>
        public const string AudioRed = "audio_red";

        /// <summary>码率可选“自动”（2.0.27 起）：bitrate_mbps 为 0 表示自动。对方不支持时观众发 99（2.0.25/2.0.26）或旧档位，共享端发上限 99。</summary>
        public const string BitrateAuto = "bitrate_auto";

        /// <summary>本版本支持的全部。</summary>
        public static IReadOnlyList<string> All { get; } = [Fec, RxStats, AudioRed, BitrateAuto];

        /// <summary>对方列表里本版本也支持的那部分（去重，忽略不认识的）。</summary>
        public static List<string> Supported(IEnumerable<string>? remote) =>
            remote is null ? [] : [.. All.Where(f => remote.Contains(f, StringComparer.Ordinal))];
    }

    /// <summary>rx_stats 的发送间隔。</summary>
    public static readonly TimeSpan RxStatsInterval = TimeSpan.FromSeconds(1);

    public static class Types
    {
        public const string Hello = "hello";
        public const string Welcome = "welcome";
        public const string Error = "error";
        public const string Pli = "pli";

        /// <summary>观看端请求重传（插件 2.0.16 起）：<c>{ type: "nack", frame_id, slices? }</c>，slices 缺省为整帧。旧共享端忽略。</summary>
        public const string Nack = "nack";
        public const string Mute = "mute";
        public const string AcquireControl = "acquire_control";
        public const string ReleaseControl = "release_control";
        public const string Mouse = "mouse";
        public const string Key = "key";
        public const string VideoConfig = "video_config";
        public const string ControlPolicy = "control_policy";
        public const string ControlResult = "control_result";
        public const string SetBitrate = "set_bitrate";
        public const string BitrateState = "bitrate_state";
        public const string CursorShape = "cursor_shape";
        public const string Cursor = "cursor";

        /// <summary>观看端列表的缩略图（2.0.5 起）：连上后第一行发 <c>{ type: "thumbnail" }</c>，共享端回一行 <c>{ type: "thumbnail", image? }</c> 后断开。</summary>
        public const string Thumbnail = "thumbnail";

        /// <summary>观众每秒的接收统计（2.0.25 起，双方都支持 <see cref="Features.RxStats"/> 时才发）。</summary>
        public const string RxStats = "rx_stats";
    }

    /// <summary>缩略图回复的最大长度（base64 JPEG）。</summary>
    public const int MaxThumbnailMessageBytes = 512 * 1024;
}

/// <summary>TCP 39600 上的一行控制消息：所有字段平铺，按 <see cref="Type"/> 取用；新增的可选字段为 null 时不序列化。</summary>
internal sealed class ControlMsg
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("viewer_name")] public string? ViewerName { get; set; }
    [JsonPropertyName("udp_port")] public int UdpPort { get; set; }
    /// <summary>
    /// hello：观众接收媒体 UDP 的地址（其虚拟 IP，2.0.6 起）。TCP 经组网代理（KCP / QUIC 代理）转发时共享端看到的来源可能是本机地址，
    /// 此时改发到这个地址；来源是外部地址时仍按来源发送（不让观众把画面引到第三方）。
    /// </summary>
    [JsonPropertyName("udp_host")] public string? UdpHost { get; set; }
    /// <summary>
    /// hello：观众经统一端口网关接收媒体的 UDP 频道名（null 时不序列化）。有它且共享端也在网关上时，媒体经网关发往观众的 65000 端口的这个频道，
    /// <see cref="UdpPort"/> 不再使用（观众填 0）；否则按旧方式发往 <see cref="UdpPort"/>。
    /// </summary>
    [JsonPropertyName("udp_channel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UdpChannel { get; set; }
    [JsonPropertyName("session_id")] public string? SessionId { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("fps")] public int Fps { get; set; }
    [JsonPropertyName("allow_control")] public bool AllowControl { get; set; }
    [JsonPropertyName("controller_busy")] public bool ControllerBusy { get; set; }
    [JsonPropertyName("granted")] public bool Granted { get; set; }
    [JsonPropertyName("muted")] public bool Muted { get; set; }
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }
    [JsonPropertyName("flags")] public uint Flags { get; set; }
    [JsonPropertyName("mouse_data")] public int MouseData { get; set; }
    [JsonPropertyName("scan_code")] public ushort ScanCode { get; set; }
    [JsonPropertyName("extended")] public bool Extended { get; set; }
    [JsonPropertyName("key_up")] public bool KeyUp { get; set; }

    /// <summary>welcome / video_config：整场当前的格式（"hevc" / "h264"）。</summary>
    [JsonPropertyName("codec"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Codec { get; set; }

    /// <summary>welcome / video_config：选用当前格式的原因（如“观看者 X 不支持 H.265 硬件解码，整场改用 H.264”），没有时为 null。</summary>
    [JsonPropertyName("codec_note"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CodecNote { get; set; }

    /// <summary>hello：观看端能解码的格式（2.0.1 起；缺失表示只能解 H.265）。</summary>
    [JsonPropertyName("decoders"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Decoders { get; set; }

    /// <summary>hello / welcome：协议版本（2.0 起为 2；旧版不带）。</summary>
    [JsonPropertyName("proto"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Proto { get; set; }

    /// <summary>welcome：共享端插件版本号（如 "3.0.5"），供观看端在画面左上角显示对端版本。</summary>
    [JsonPropertyName("plugin_version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PluginVersion { get; set; }

    /// <summary>error：给用户看的说明。</summary>
    [JsonPropertyName("message"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }

    /// <summary>welcome / set_bitrate / bitrate_state：码率（Mbps）。</summary>
    [JsonPropertyName("bitrate_mbps"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BitrateMbps { get; set; }

    /// <summary>cursor / cursor_shape：形状编号（0 = 观看端本机默认箭头）。</summary>
    [JsonPropertyName("shape_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ShapeId { get; set; }

    [JsonPropertyName("hotspot_x"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HotspotX { get; set; }

    [JsonPropertyName("hotspot_y"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HotspotY { get; set; }

    /// <summary>cursor_shape：RGBA PNG 的 base64。</summary>
    [JsonPropertyName("png"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Png { get; set; }

    /// <summary>cursor：远端光标是否可见。</summary>
    [JsonPropertyName("visible"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Visible { get; set; }

    /// <summary>nack：要重传的帧号。</summary>
    [JsonPropertyName("frame_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? FrameId { get; set; }

    /// <summary>nack：缺的分片序号；null 表示整帧。</summary>
    [JsonPropertyName("slices"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? Slices { get; set; }

    /// <summary>thumbnail：共享画面的缩略图（JPEG / PNG base64），拿不到时为 null。</summary>
    [JsonPropertyName("image"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Image { get; set; }

    /// <summary>hello：观众支持的抗丢包功能；welcome：共享端也支持、本次启用的那部分（2.0.25 起，见 <see cref="ScreenShareProtocol.Features"/>）。</summary>
    [JsonPropertyName("features"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Features { get; set; }

    /// <summary>welcome / bitrate_state：实际编码码率（Mbps，自动码率可能低于 <see cref="BitrateMbps"/>）。</summary>
    [JsonPropertyName("effective_mbps"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EffectiveMbps { get; set; }

    /// <summary>rx_stats：区间内交出的帧应有的分片数。</summary>
    [JsonPropertyName("expected"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Expected { get; set; }

    /// <summary>rx_stats：区间内第一次传输没收到的分片数（含靠校验包还原的）。</summary>
    [JsonPropertyName("lost"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Lost { get; set; }

    /// <summary>rx_stats：区间内靠校验包还原的分片数。</summary>
    [JsonPropertyName("fec"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FecRecovered { get; set; }

    /// <summary>rx_stats：区间内丢的帧数（重传、纠错后仍不完整）。</summary>
    [JsonPropertyName("lost_frames"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LostFrames { get; set; }

    /// <summary>rx_stats：平滑后的重传往返时间（毫秒，0 = 还没测到）。</summary>
    [JsonPropertyName("rtt_ms"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RttMs { get; set; }

    /// <summary>rx_stats：相对最小基准的单向排队延迟（毫秒，Copa 风格拥塞信号；0 = 尚未测到或无明显排队）。</summary>
    [JsonPropertyName("queue_delay_ms"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? QueueDelayMs { get; set; }
}
