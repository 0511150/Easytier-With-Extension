namespace ScreenShare.Platform.Unix;

/// <summary>Linux / macOS 上缺少依赖、权限或受显示服务器限制时的界面提示文字（两个平台实现共用）。</summary>
public static class UnixDependencyHints
{
    public const string FfmpegMissingTitle = "未找到 ffmpeg";

    public const string LinuxFfmpegInstall = "Ubuntu / Debian：sudo apt install ffmpeg；Fedora：sudo dnf install ffmpeg";

    public const string MacFfmpegInstall = "brew install ffmpeg";

    /// <summary>缺少 ffmpeg：屏幕采集、编解码与声音都依赖它。</summary>
    public static string FfmpegMissing(bool isMacOS) => isMacOS
        ? $"屏幕共享与观看需要系统安装的 ffmpeg。请在终端执行 {MacFfmpegInstall}（需先安装 Homebrew），安装后重新进入本页面。"
        : $"屏幕共享与观看需要系统安装的 ffmpeg。请先安装（{LinuxFfmpegInstall}），安装后重新进入本页面。";

    public static PlatformNotice FfmpegMissingNotice(bool isMacOS) =>
        new(NoticeSeverity.Warning, FfmpegMissingTitle, FfmpegMissing(isMacOS));

    public const string WaylandTitle = "Wayland 会话限制";

    /// <summary>Wayland 不允许普通程序直接采集全局屏幕或模拟键鼠。</summary>
    public const string WaylandLimited =
        "当前为 Wayland 会话，系统不允许普通程序直接采集屏幕或模拟键盘鼠标，因此无法共享屏幕和被远控（观看他人共享不受影响）。" +
        "如需共享，请注销后在登录界面选择 “Xorg” / “X11” 会话。";

    public static PlatformNotice WaylandNotice { get; } = new(NoticeSeverity.Warning, WaylandTitle, WaylandLimited);

    // macOS 屏幕录制（macOS 15 起为“屏幕与系统录音”）权限的提示见 MacOS/MacHints.ScreenRecordingPermission

    /// <summary>
    /// 本程序只有 ad-hoc 签名，系统按程序文件的指纹记录隐私授权：更新客户端后旧授权失效，但系统设置里的开关仍显示为打开。
    /// </summary>
    public const string MacReAddAfterUpdate =
        "如果列表里已经显示允许（例如刚更新过客户端），旧授权可能已失效：请选中 EasyTier with Extension 点“−”移除，再重新添加并允许。";

    public const string MacAccessibilityTitle = "需要辅助功能权限";

    public const string MacAccessibilityPermission =
        "被远控需要“辅助功能”权限：请打开 系统设置 → 隐私与安全性 → 辅助功能，允许 EasyTier with Extension，然后重新打开程序。" +
        MacReAddAfterUpdate;

    public static PlatformNotice MacAccessibilityNotice { get; } = new(NoticeSeverity.Info, MacAccessibilityTitle, MacAccessibilityPermission);

    /// <summary>macOS 没有内置的系统声音回环设备。</summary>
    public const string MacSystemAudioUnavailable =
        "macOS 不提供系统声音采集，需要先安装 BlackHole 等虚拟声卡并把系统输出设为它，才能共享声音。";

    /// <summary>Linux 上找不到 PulseAudio / PipeWire 的监听源。</summary>
    public const string LinuxSystemAudioUnavailable =
        "未找到可用的系统声音监听源（需要 PulseAudio 或 PipeWire 的 pipewire-pulse），暂时无法共享声音。";

    public const string H264ShareTitle = "将使用 H.264 共享";

    /// <summary>本机只能硬件编码 H.264（Linux / macOS 共用）：共享时自动改用 H.264。</summary>
    public const string H264ShareInfo =
        "将使用 H.264 共享：本机没有可用的 H.265 硬件编码器，同码率下画质略低。";

    public static PlatformNotice H264ShareNotice { get; } = new(NoticeSeverity.Info, H264ShareTitle, H264ShareInfo);

    public const string H264ViewTitle = "将使用 H.264 观看";

    /// <summary>本机只能硬件解码 H.264（Linux / macOS 共用）：观看时请共享端改用 H.264。</summary>
    public const string H264ViewInfo =
        "将使用 H.264 观看：本机没有可用的 H.265 硬件解码，同码率下画质略低。";

    public static PlatformNotice H264ViewNotice { get; } = new(NoticeSeverity.Info, H264ViewTitle, H264ViewInfo);

    /// <summary>没有 H.264 软件编码器时补充在编码器缺失说明之后（Linux / macOS 共用）。</summary>
    public const string SoftwareEncoderHint = "安装带 libx264 的 ffmpeg 后可改用 H.264 软件编码。";

    public const string SoftwareShareTitle = "将使用 H.264 软件编码共享";

    /// <summary>没有可用的硬件编码器、只能用 libx264 / libopenh264 共享（Linux / macOS 共用）。</summary>
    public const string SoftwareShareInfo =
        "本机没有可用的 H.265 / H.264 硬件编码器，共享时使用 H.264 软件编码（CPU 占用较高）。";

    public static PlatformNotice SoftwareShareNotice { get; } = new(NoticeSeverity.Info, SoftwareShareTitle, SoftwareShareInfo);

    public const string SoftwareViewTitle = "将使用 H.264 软件解码观看";

    /// <summary>没有可用的硬件解码、只能用 ffmpeg 软件解码 H.264 观看（Linux / macOS 共用）。</summary>
    public const string SoftwareViewInfo =
        "本机不支持 H.265 / H.264 硬件解码，观看时使用 H.264 软件解码（CPU 占用较高）。";

    public static PlatformNotice SoftwareViewNotice { get; } = new(NoticeSeverity.Info, SoftwareViewTitle, SoftwareViewInfo);

    /// <summary>平台实现尚未完成时的统一提示。</summary>
    public static string NotImplemented(string platformName) => $"{platformName} 版屏幕共享正在适配中，暂不支持。";
}
