using ScreenShare.Media;

namespace ScreenShare.Platform;

/// <summary>界面提示的级别（对应声明式 UI alert 的 severity）。</summary>
public static class NoticeSeverity
{
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Error = "error";
}

/// <summary>插件页面顶部显示的一条平台提示（缺少依赖、权限或显示服务器限制）。</summary>
public sealed record PlatformNotice(string Severity, string Title, string Message);

/// <summary>
/// 当前平台的屏幕共享能力。各项为 false 时界面禁用对应选项，并把对应的 *Hint 显示为说明文字；
/// <see cref="Notices"/> 显示在页面顶部（如“未找到 ffmpeg”附安装命令）。
/// </summary>
public sealed record ScreenShareCapabilities
{
    /// <summary>能共享整块屏幕（“屏幕”页签）。</summary>
    public bool CanShareScreen { get; init; }

    /// <summary>能共享单个程序窗口（“程序”页签）。</summary>
    public bool CanShareWindow { get; init; }

    /// <summary>能采集并共享系统声音（“共享声音”开关）。</summary>
    public bool CanShareAudio { get; init; }

    /// <summary>能被远控（键鼠注入，“允许远控”开关）。</summary>
    public bool CanBeControlled { get; init; }

    /// <summary>能观看其他节点的共享（解码与呈现）。</summary>
    public bool CanView { get; init; }

    public string? ScreenShareHint { get; init; }

    public string? WindowShareHint { get; init; }

    public string? AudioHint { get; init; }

    public string? RemoteControlHint { get; init; }

    public string? ViewHint { get; init; }

    public IReadOnlyList<PlatformNotice> Notices { get; init; } = [];

    /// <summary>
    /// 本机能编码的格式（硬件或软件，按 <see cref="VideoCodecs.Preference"/> 排序）。共享端据此与观众协商：先 H.265，不行再 H.264。
    /// <see cref="CanShare"/> 为 true 时至少有一项。默认只有 H.265（未实现 H.264 的平台）。
    /// </summary>
    public IReadOnlyList<VideoCodec> EncodeCodecs { get; init; } = [VideoCodec.Hevc];

    /// <summary>本机能解码的格式（硬件或软件，排序同上），随 hello 的 decoders 字段告诉共享端。<see cref="CanView"/> 为 true 时至少有一项。</summary>
    public IReadOnlyList<VideoCodec> DecodeCodecs { get; init; } = [VideoCodec.Hevc];

    /// <summary><see cref="EncodeCodecs"/> 中只能软件编码的格式（没有可用的硬件编码器；只可能是 H.264）。</summary>
    public IReadOnlyList<VideoCodec> SoftwareEncodeCodecs { get; init; } = [];

    /// <summary><see cref="DecodeCodecs"/> 中只能软件解码的格式（没有可用的硬件解码；只可能是 H.264）。</summary>
    public IReadOnlyList<VideoCodec> SoftwareDecodeCodecs { get; init; } = [];

    /// <summary>至少能共享屏幕或窗口之一。</summary>
    public bool CanShare => CanShareScreen || CanShareWindow;

    /// <summary>全部可用（Windows）。</summary>
    public static ScreenShareCapabilities Full { get; } = new()
    {
        CanShareScreen = true,
        CanShareWindow = true,
        CanShareAudio = true,
        CanBeControlled = true,
        CanView = true
    };

    /// <summary>全部不可用，各项说明与顶部提示都为 <paramref name="message"/>。</summary>
    public static ScreenShareCapabilities Unsupported(string title, string message) => new()
    {
        ScreenShareHint = message,
        WindowShareHint = message,
        AudioHint = message,
        RemoteControlHint = message,
        ViewHint = message,
        Notices = [new PlatformNotice(NoticeSeverity.Warning, title, message)],
        EncodeCodecs = [],
        DecodeCodecs = []
    };

    public bool Equals(ScreenShareCapabilities? other) =>
        other is not null &&
        CanShareScreen == other.CanShareScreen &&
        CanShareWindow == other.CanShareWindow &&
        CanShareAudio == other.CanShareAudio &&
        CanBeControlled == other.CanBeControlled &&
        CanView == other.CanView &&
        ScreenShareHint == other.ScreenShareHint &&
        WindowShareHint == other.WindowShareHint &&
        AudioHint == other.AudioHint &&
        RemoteControlHint == other.RemoteControlHint &&
        ViewHint == other.ViewHint &&
        Notices.SequenceEqual(other.Notices) &&
        EncodeCodecs.SequenceEqual(other.EncodeCodecs) &&
        DecodeCodecs.SequenceEqual(other.DecodeCodecs) &&
        SoftwareEncodeCodecs.SequenceEqual(other.SoftwareEncodeCodecs) &&
        SoftwareDecodeCodecs.SequenceEqual(other.SoftwareDecodeCodecs);

    public override int GetHashCode() =>
        HashCode.Combine(CanShareScreen, CanShareWindow, CanShareAudio, CanBeControlled, CanView, Notices.Count);
}
