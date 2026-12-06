using ScreenShare.Media;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Linux;

/// <summary>H.265 / H.264 硬件编码 / 解码不可用的原因：<see cref="DriverRelated"/> 为 true 表示与显卡驱动有关（页面顶部给出驱动安装提示）。</summary>
public readonly record struct LinuxHardwareCodecProblem(string Reason, bool DriverRelated);

/// <summary>
/// Linux 专有的界面提示文字（缺少依赖、X11 / Wayland 限制、H.265 / H.264 硬件编解码与显卡驱动）。通用文字（ffmpeg、PulseAudio）见 <see cref="UnixDependencyHints"/>。
/// </summary>
public static class LinuxHints
{
    public static string XorgSessionAdvice => Tr(
        "建议注销后在登录界面选择 Xorg（X11）会话。",
        "Log out and choose an Xorg (X11) session on the login screen.");

    /// <summary>Wayland 会话：顶部提示的完整说明。</summary>
    public static string WaylandLimited => Tr(
        "当前为 Wayland 会话：ffmpeg 的 x11grab 只能看到 XWayland 兼容层中的窗口，XTest 也无法控制原生 Wayland 程序，" +
        "因此无法共享屏幕 / 程序窗口，也无法被远控（观看他人共享不受影响）。" + XorgSessionAdvice,
        "This is a Wayland session: ffmpeg's x11grab can only see windows in the XWayland compatibility layer, and XTest can't control native Wayland apps, " +
        "so you can't share your screen or app windows or be controlled remotely (watching others' shares still works). " + XorgSessionAdvice);

    /// <summary>Wayland 会话：各开关旁的简短说明。</summary>
    public static string WaylandShort => Tr(
        "Wayland 会话下无法采集屏幕与模拟键鼠，" + XorgSessionAdvice,
        "Screen capture and keyboard/mouse simulation aren't available in a Wayland session. " + XorgSessionAdvice);

    public static PlatformNotice WaylandNotice => new(NoticeSeverity.Warning, UnixDependencyHints.WaylandTitle, WaylandLimited);

    public static string X11LibrariesTitle => Tr("缺少 X11 运行库", "X11 libraries missing");

    public static string X11LibrariesMissing => Tr(
        "未找到 X11 运行库（libX11），无法共享屏幕与被远控。Ubuntu / Debian：sudo apt install libx11-6 libxrandr2 libxtst6；" +
        "Fedora：sudo dnf install libX11 libXrandr libXtst",
        "The X11 libraries (libX11) were not found, so you can't share your screen or be controlled remotely. Ubuntu / Debian: sudo apt install libx11-6 libxrandr2 libxtst6; " +
        "Fedora: sudo dnf install libX11 libXrandr libXtst");

    public static string X11UnavailableTitle => Tr("无法连接 X11 显示服务器", "Can't connect to the X11 display server");

    /// <summary>无法连接 X 服务器（未在图形桌面中运行、DISPLAY 为空或无权访问）。</summary>
    public static string X11Unavailable(string? display) => string.IsNullOrWhiteSpace(display)
        ? Tr("未检测到图形桌面（DISPLAY 环境变量为空），无法共享屏幕与被远控。请在桌面会话中运行 EasyTier with Extension。",
             "No graphical desktop was detected (the DISPLAY environment variable is empty), so you can't share your screen or be controlled remotely. Run EasyTier with Extension in a desktop session.")
        : Tr($"无法连接 X11 显示服务器（DISPLAY={display}），无法共享屏幕与被远控。请在桌面会话中运行 EasyTier with Extension。",
             $"Can't connect to the X11 display server (DISPLAY={display}), so you can't share your screen or be controlled remotely. Run EasyTier with Extension in a desktop session.");

    public static string X11GrabMissingTitle => Tr("ffmpeg 不支持屏幕采集", "ffmpeg doesn't support screen capture");

    public static string X11GrabMissing => Tr(
        "当前 ffmpeg 不支持 x11grab 屏幕采集（编译时未启用 libxcb），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。",
        "This ffmpeg doesn't support x11grab screen capture (built without libxcb). Use the ffmpeg from your distribution's repositories (" + UnixDependencyHints.LinuxFfmpegInstall + ").");

    public static string XTestMissing => Tr(
        "X 服务器未启用 XTest 扩展或缺少 libXtst（Ubuntu / Debian：sudo apt install libxtst6；Fedora：sudo dnf install libXtst），无法被远控。",
        "The X server has no XTest extension enabled or libXtst is missing (Ubuntu / Debian: sudo apt install libxtst6; Fedora: sudo dnf install libXtst), so you can't be controlled remotely.");

    public static string PulseInputMissing => Tr(
        "当前 ffmpeg 不支持 PulseAudio 采集（缺少 pulse 输入设备），无法共享声音。",
        "This ffmpeg doesn't support PulseAudio capture (no pulse input device), so sound can't be shared.");

    // ---------------- H.265 / H.264 编解码（硬件优先，H.265 优先、H.264 备用；H.264 硬件不可用时回退到软件编解码） ----------------

    /// <summary>ffmpeg 没有编译任何 H.265 硬件编码器。</summary>
    public static string FfmpegNoHardwareEncoder => Tr(
        "当前 ffmpeg 没有编译 H.265 硬件编码器（hevc_vaapi / hevc_nvenc / hevc_qsv），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。",
        "This ffmpeg was built without an H.265 hardware encoder (hevc_vaapi / hevc_nvenc / hevc_qsv). Use the ffmpeg from your distribution's repositories (" + UnixDependencyHints.LinuxFfmpegInstall + ").");

    /// <summary>ffmpeg 没有任何 H.265 / H.264 硬件编码器。</summary>
    public static string FfmpegNoAnyHardwareEncoder => Tr(
        "当前 ffmpeg 没有编译 H.265 / H.264 硬件编码器（hevc_vaapi / hevc_nvenc / hevc_qsv / h264_vaapi / h264_nvenc / h264_qsv），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。",
        "This ffmpeg was built without an H.265 / H.264 hardware encoder (hevc_vaapi / hevc_nvenc / hevc_qsv / h264_vaapi / h264_nvenc / h264_qsv). Use the ffmpeg from your distribution's repositories (" + UnixDependencyHints.LinuxFfmpegInstall + ").");

    /// <summary>ffmpeg 没有 H.264 硬件编码器。</summary>
    public static string FfmpegNoH264HardwareEncoder => Tr(
        "当前 ffmpeg 没有编译 H.264 硬件编码器（h264_vaapi / h264_nvenc / h264_qsv），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。",
        "This ffmpeg was built without an H.264 hardware encoder (h264_vaapi / h264_nvenc / h264_qsv). Use the ffmpeg from your distribution's repositories (" + UnixDependencyHints.LinuxFfmpegInstall + ").");

    /// <summary>ffmpeg 没有 H.264 解码器。</summary>
    public static string FfmpegNoH264Decoder => Tr(
        "当前 ffmpeg 缺少 H.264（h264）解码器，请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。",
        "This ffmpeg has no H.264 (h264) decoder. Use the ffmpeg from your distribution's repositories (" + UnixDependencyHints.LinuxFfmpegInstall + ").");

    /// <summary>ffmpeg 没有 H.265 解码器。</summary>
    public static string FfmpegNoHevcDecoder => Tr(
        "当前 ffmpeg 缺少 H.265（hevc）解码器，请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。",
        "This ffmpeg has no H.265 (hevc) decoder. Use the ffmpeg from your distribution's repositories (" + UnixDependencyHints.LinuxFfmpegInstall + ").");

    /// <summary>ffmpeg 既不支持 VAAPI 也不支持 CUDA 硬件解码。</summary>
    public static string FfmpegNoHardwareDecode => Tr(
        "当前 ffmpeg 不支持 VAAPI / CUDA 硬件解码，请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。",
        "This ffmpeg doesn't support VAAPI / CUDA hardware decoding. Use the ffmpeg from your distribution's repositories (" + UnixDependencyHints.LinuxFfmpegInstall + ").");

    /// <summary>只能走 VAAPI，但 /dev/dri 下没有渲染节点。</summary>
    public static string NoRenderNode => Tr(
        "未找到显卡渲染节点（/dev/dri/renderD*），请先安装显卡驱动。",
        "No GPU render node (/dev/dri/renderD*) was found. Install the graphics driver first.");

    /// <summary>候选都试过仍不可用时的常见原因。</summary>
    public static string DriverProblemCauses => Tr(
        "可能未安装显卡的视频加速驱动、显卡不支持该视频格式，或当前用户无权访问 /dev/dri/renderD*（需加入 render / video 用户组后重新登录）。",
        "The GPU's video acceleration driver may not be installed, the GPU may not support this video format, or the current user may not have access to /dev/dri/renderD* (add yourself to the render / video group, then log in again).");

    public static string HardwareDriverTitle => Tr("需要显卡视频加速驱动", "GPU video acceleration driver needed");

    /// <summary>显卡视频加速驱动的安装方法（页面顶部提示）。</summary>
    public static string HardwareDriverAdvice => Tr(
        "屏幕共享优先使用显卡的 H.265 / H.264 硬件编解码（没有时 H.264 改用 CPU 软件编解码，占用较高）。Intel 显卡：sudo apt install intel-media-va-driver libva2（较老的显卡用 i965-va-driver）；" +
        "AMD 显卡：sudo apt install mesa-va-drivers；NVIDIA 显卡：安装官方专有驱动，并使用带 NVENC / CUDA 支持的 ffmpeg。" +
        "Fedora 需从 RPM Fusion 安装 intel-media-driver 或 mesa-va-drivers-freeworld。可用 vainfo 查看显卡是否支持 HEVC / H.264。安装后重新进入本页面。",
        "Screen Share prefers the GPU's H.265 / H.264 hardware encoding and decoding (without it, H.264 falls back to CPU software encoding and decoding, which uses more CPU). Intel GPU: sudo apt install intel-media-va-driver libva2 (use i965-va-driver for older GPUs); " +
        "AMD GPU: sudo apt install mesa-va-drivers; NVIDIA GPU: install the official proprietary driver and use an ffmpeg with NVENC / CUDA support. " +
        "On Fedora, install intel-media-driver or mesa-va-drivers-freeworld from RPM Fusion. Run vainfo to check whether your GPU supports HEVC / H.264. After installing, reopen this page.");

    public static PlatformNotice HardwareDriverNotice => new(NoticeSeverity.Warning, HardwareDriverTitle, HardwareDriverAdvice);

    /// <summary>
    /// 没有可用 H.265 硬件编码器的原因（纯函数）：ffmpeg 没有编译硬件编码器 → 换 ffmpeg；只有 VAAPI 却没有渲染节点 → 装驱动；
    /// 其余（候选都试过仍失败）→ 列出试过的方式与常见原因。
    /// </summary>
    /// <param name="hasVaapi">ffmpeg 有 hevc_vaapi。</param>
    /// <param name="hasNvenc">ffmpeg 有 hevc_nvenc。</param>
    /// <param name="hasQsv">ffmpeg 有 hevc_qsv。</param>
    /// <param name="renderNodes">/dev/dri/renderD* 的数量。</param>
    public static LinuxHardwareCodecProblem HardwareEncoderProblem(bool hasVaapi, bool hasNvenc, bool hasQsv, int renderNodes, VideoCodec codec = VideoCodec.Hevc)
    {
        if (!hasVaapi && !hasNvenc && !hasQsv)
        {
            return new LinuxHardwareCodecProblem(codec == VideoCodec.H264 ? FfmpegNoH264HardwareEncoder : FfmpegNoHardwareEncoder, DriverRelated: false);
        }
        var tried = new List<string>(3);
        if (hasVaapi && renderNodes > 0) tried.Add("VAAPI");
        if (hasNvenc) tried.Add("NVENC");
        if (hasQsv) tried.Add("QSV");
        if (tried.Count == 0)
        {
            return new LinuxHardwareCodecProblem(NoRenderNode, DriverRelated: true);
        }
        return new LinuxHardwareCodecProblem(
            Tr($"已尝试 {string.Join(" / ", tried)} 硬件编码，均无法进行 {VideoCodecs.DisplayName(codec)} 编码：{DriverProblemCauses}",
               $"Tried {string.Join(" / ", tried)} hardware encoding, but none could encode {VideoCodecs.DisplayName(codec)}: {DriverProblemCauses}"),
            DriverRelated: true);
    }

    /// <summary>
    /// 不能 H.265 硬件解码的原因（纯函数）：ffmpeg 缺少 hevc 解码器或 VAAPI / CUDA 硬件加速 → 换 ffmpeg；
    /// 只有 VAAPI 却没有渲染节点 → 装驱动；其余（候选都试过仍失败）→ 列出试过的方式与常见原因。
    /// </summary>
    public static LinuxHardwareCodecProblem HardwareDecoderProblem(bool hasHevcDecoder, bool hasVaapi, bool hasCuda, int renderNodes, VideoCodec codec = VideoCodec.Hevc)
    {
        if (!hasHevcDecoder)
        {
            return new LinuxHardwareCodecProblem(codec == VideoCodec.H264 ? FfmpegNoH264Decoder : FfmpegNoHevcDecoder, DriverRelated: false);
        }
        if (!hasVaapi && !hasCuda)
        {
            return new LinuxHardwareCodecProblem(FfmpegNoHardwareDecode, DriverRelated: false);
        }
        var tried = new List<string>(2);
        if (hasVaapi && renderNodes > 0) tried.Add("VAAPI");
        if (hasCuda) tried.Add("CUDA");
        if (tried.Count == 0)
        {
            return new LinuxHardwareCodecProblem(NoRenderNode, DriverRelated: true);
        }
        return new LinuxHardwareCodecProblem(
            Tr($"已尝试 {string.Join(" / ", tried)} 硬件解码，均无法解码 {VideoCodecs.DisplayName(codec)}：{DriverProblemCauses}",
               $"Tried {string.Join(" / ", tried)} hardware decoding, but none could decode {VideoCodecs.DisplayName(codec)}: {DriverProblemCauses}"),
            DriverRelated: true);
    }

    /// <summary>不能共享的完整说明：“本机没有可用的 H.265 硬件编码器，无法共享屏幕（仍可观看）。”+ 原因。</summary>
    public static string EncoderMissing(LinuxHardwareCodecProblem problem) => VideoEncoderPolicy.NoHardwareEncoderMessage + Tr("", " ") + problem.Reason;

    /// <summary>
    /// H.265 / H.264 都不能硬件编码、也没有 H.264 软件编码器时的完整说明：<see cref="VideoEncoderPolicy.NoAnyEncoderMessage"/> + 原因
    /// + “安装带 libx264 的 ffmpeg 后可改用 H.264 软件编码。”。
    /// </summary>
    public static string EncoderMissingAny(LinuxHardwareCodecProblem problem) =>
        VideoEncoderPolicy.NoAnyEncoderMessage + Tr("", " ") + problem.Reason + UnixDependencyHints.SoftwareEncoderHint;

    /// <summary>本机只能硬件编码 H.264：共享时自动改用 H.264（文字见 <see cref="UnixDependencyHints.H264ShareInfo"/>）。</summary>
    public static PlatformNotice H264ShareNotice => UnixDependencyHints.H264ShareNotice;

    /// <summary>本机只能硬件解码 H.264：观看时请共享端改用 H.264（文字见 <see cref="UnixDependencyHints.H264ViewInfo"/>）。</summary>
    public static PlatformNotice H264ViewNotice => UnixDependencyHints.H264ViewNotice;

    /// <summary>本机只能用 H.264 软件编码共享（文字见 <see cref="UnixDependencyHints.SoftwareShareInfo"/>）。</summary>
    public static PlatformNotice SoftwareShareNotice => UnixDependencyHints.SoftwareShareNotice;

    /// <summary>本机只能用 H.264 软件解码观看（文字见 <see cref="UnixDependencyHints.SoftwareViewInfo"/>）。</summary>
    public static PlatformNotice SoftwareViewNotice => UnixDependencyHints.SoftwareViewNotice;

    /// <summary>不能观看（硬件解码与 H.264 软件解码都不可用）的完整说明：<see cref="ScreenShareProtocol.NoDecoderMessage"/> + 原因。</summary>
    public static string DecoderMissing(LinuxHardwareCodecProblem problem) => ScreenShareProtocol.NoDecoderMessage + Tr("", " ") + problem.Reason;

    public static string WindowHidden => Tr(
        "共享的窗口当前不可见（已最小化或在其他工作区），请先还原窗口。",
        "The shared window isn't visible (minimized or on another workspace). Restore the window first.");

    public static string DisplayNotResponding => Tr("X11 显示服务器无响应，无法开始采集。", "The X11 display server isn't responding, so capture can't start.");

    public static string NoMonitor => Tr("未找到可共享的显示器。", "No display to share was found.");

    public static string NotLinux => Tr("当前系统不是 Linux，无法使用 Linux 屏幕采集。", "This system isn't Linux, so Linux screen capture isn't available.");

    public static string WindowRegionCaptureTitle => Tr("共享程序窗口的方式", "How app windows are shared");

    /// <summary>X11 上程序窗口按它在屏幕上的区域采集（Windows 版只采集该窗口自身的内容）。</summary>
    public static string WindowRegionCapture => Tr(
        "Linux 上共享程序窗口时按窗口在屏幕上的位置采集：盖在它上面的其他窗口和弹出菜单也会被观众看到；" +
        "窗口最小化或切到其他工作区时观众看到黑屏，移动窗口后画面约 1 秒内跟上新位置。",
        "On Linux, sharing an app window captures the area of the screen where the window is: other windows and pop-up menus on top of it are visible to viewers too. " +
        "Viewers see a black screen while the window is minimized or on another workspace, and the picture follows the window to its new position within about 1 second after you move it.");

    public static PlatformNotice WindowRegionCaptureNotice => new(NoticeSeverity.Info, WindowRegionCaptureTitle, WindowRegionCapture);
}
