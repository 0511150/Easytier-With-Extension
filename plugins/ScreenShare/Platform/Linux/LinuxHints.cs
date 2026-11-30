using ScreenShare.Media;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;

namespace ScreenShare.Platform.Linux;

/// <summary>H.265 / H.264 硬件编码 / 解码不可用的原因：<see cref="DriverRelated"/> 为 true 表示与显卡驱动有关（页面顶部给出驱动安装提示）。</summary>
public readonly record struct LinuxHardwareCodecProblem(string Reason, bool DriverRelated);

/// <summary>
/// Linux 专有的界面提示文字（缺少依赖、X11 / Wayland 限制、H.265 / H.264 硬件编解码与显卡驱动）。通用文字（ffmpeg、PulseAudio）见 <see cref="UnixDependencyHints"/>。
/// </summary>
public static class LinuxHints
{
    public const string XorgSessionAdvice = "建议注销后在登录界面选择 Xorg（X11）会话。";

    /// <summary>Wayland 会话：顶部提示的完整说明。</summary>
    public const string WaylandLimited =
        "当前为 Wayland 会话：ffmpeg 的 x11grab 只能看到 XWayland 兼容层中的窗口，XTest 也无法控制原生 Wayland 程序，" +
        "因此无法共享屏幕 / 程序窗口，也无法被远控（观看他人共享不受影响）。" + XorgSessionAdvice;

    /// <summary>Wayland 会话：各开关旁的简短说明。</summary>
    public const string WaylandShort = "Wayland 会话下无法采集屏幕与模拟键鼠，" + XorgSessionAdvice;

    public static PlatformNotice WaylandNotice { get; } = new(NoticeSeverity.Warning, UnixDependencyHints.WaylandTitle, WaylandLimited);

    public const string X11LibrariesTitle = "缺少 X11 运行库";

    public const string X11LibrariesMissing =
        "未找到 X11 运行库（libX11），无法共享屏幕与被远控。Ubuntu / Debian：sudo apt install libx11-6 libxrandr2 libxtst6；" +
        "Fedora：sudo dnf install libX11 libXrandr libXtst";

    public const string X11UnavailableTitle = "无法连接 X11 显示服务器";

    /// <summary>无法连接 X 服务器（未在图形桌面中运行、DISPLAY 为空或无权访问）。</summary>
    public static string X11Unavailable(string? display) => string.IsNullOrWhiteSpace(display)
        ? "未检测到图形桌面（DISPLAY 环境变量为空），无法共享屏幕与被远控。请在桌面会话中运行 EasyTier with Extension。"
        : $"无法连接 X11 显示服务器（DISPLAY={display}），无法共享屏幕与被远控。请在桌面会话中运行 EasyTier with Extension。";

    public const string X11GrabMissingTitle = "ffmpeg 不支持屏幕采集";

    public const string X11GrabMissing =
        "当前 ffmpeg 不支持 x11grab 屏幕采集（编译时未启用 libxcb），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。";

    public const string XTestMissing =
        "X 服务器未启用 XTest 扩展或缺少 libXtst（Ubuntu / Debian：sudo apt install libxtst6；Fedora：sudo dnf install libXtst），无法被远控。";

    public const string PulseInputMissing = "当前 ffmpeg 不支持 PulseAudio 采集（缺少 pulse 输入设备），无法共享声音。";

    // ---------------- H.265 / H.264 编解码（硬件优先，H.265 优先、H.264 备用；H.264 硬件不可用时回退到软件编解码） ----------------

    /// <summary>ffmpeg 没有编译任何 H.265 硬件编码器。</summary>
    public const string FfmpegNoHardwareEncoder =
        "当前 ffmpeg 没有编译 H.265 硬件编码器（hevc_vaapi / hevc_nvenc / hevc_qsv），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。";

    /// <summary>ffmpeg 没有任何 H.265 / H.264 硬件编码器。</summary>
    public const string FfmpegNoAnyHardwareEncoder =
        "当前 ffmpeg 没有编译 H.265 / H.264 硬件编码器（hevc_vaapi / hevc_nvenc / hevc_qsv / h264_vaapi / h264_nvenc / h264_qsv），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。";

    /// <summary>ffmpeg 没有 H.264 硬件编码器。</summary>
    public const string FfmpegNoH264HardwareEncoder =
        "当前 ffmpeg 没有编译 H.264 硬件编码器（h264_vaapi / h264_nvenc / h264_qsv），请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。";

    /// <summary>ffmpeg 没有 H.264 解码器。</summary>
    public const string FfmpegNoH264Decoder =
        "当前 ffmpeg 缺少 H.264（h264）解码器，请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。";

    /// <summary>ffmpeg 没有 H.265 解码器。</summary>
    public const string FfmpegNoHevcDecoder =
        "当前 ffmpeg 缺少 H.265（hevc）解码器，请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。";

    /// <summary>ffmpeg 既不支持 VAAPI 也不支持 CUDA 硬件解码。</summary>
    public const string FfmpegNoHardwareDecode =
        "当前 ffmpeg 不支持 VAAPI / CUDA 硬件解码，请改用发行版软件源中的 ffmpeg（" + UnixDependencyHints.LinuxFfmpegInstall + "）。";

    /// <summary>只能走 VAAPI，但 /dev/dri 下没有渲染节点。</summary>
    public const string NoRenderNode =
        "未找到显卡渲染节点（/dev/dri/renderD*），请先安装显卡驱动。";

    /// <summary>候选都试过仍不可用时的常见原因。</summary>
    public const string DriverProblemCauses =
        "可能未安装显卡的视频加速驱动、显卡不支持该视频格式，或当前用户无权访问 /dev/dri/renderD*（需加入 render / video 用户组后重新登录）。";

    public const string HardwareDriverTitle = "需要显卡视频加速驱动";

    /// <summary>显卡视频加速驱动的安装方法（页面顶部提示）。</summary>
    public const string HardwareDriverAdvice =
        "屏幕共享优先使用显卡的 H.265 / H.264 硬件编解码（没有时 H.264 改用 CPU 软件编解码，占用较高）。Intel 显卡：sudo apt install intel-media-va-driver libva2（较老的显卡用 i965-va-driver）；" +
        "AMD 显卡：sudo apt install mesa-va-drivers；NVIDIA 显卡：安装官方专有驱动，并使用带 NVENC / CUDA 支持的 ffmpeg。" +
        "Fedora 需从 RPM Fusion 安装 intel-media-driver 或 mesa-va-drivers-freeworld。可用 vainfo 查看显卡是否支持 HEVC / H.264。安装后重新进入本页面。";

    public static PlatformNotice HardwareDriverNotice { get; } = new(NoticeSeverity.Warning, HardwareDriverTitle, HardwareDriverAdvice);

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
        return new LinuxHardwareCodecProblem($"已尝试 {string.Join(" / ", tried)} 硬件编码，均无法进行 {VideoCodecs.DisplayName(codec)} 编码：{DriverProblemCauses}", DriverRelated: true);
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
        return new LinuxHardwareCodecProblem($"已尝试 {string.Join(" / ", tried)} 硬件解码，均无法解码 {VideoCodecs.DisplayName(codec)}：{DriverProblemCauses}", DriverRelated: true);
    }

    /// <summary>不能共享的完整说明：“本机没有可用的 H.265 硬件编码器，无法共享屏幕（仍可观看）。”+ 原因。</summary>
    public static string EncoderMissing(LinuxHardwareCodecProblem problem) => VideoEncoderPolicy.NoHardwareEncoderMessage + problem.Reason;

    /// <summary>
    /// H.265 / H.264 都不能硬件编码、也没有 H.264 软件编码器时的完整说明：<see cref="VideoEncoderPolicy.NoAnyEncoderMessage"/> + 原因
    /// + “安装带 libx264 的 ffmpeg 后可改用 H.264 软件编码。”。
    /// </summary>
    public static string EncoderMissingAny(LinuxHardwareCodecProblem problem) =>
        VideoEncoderPolicy.NoAnyEncoderMessage + problem.Reason + UnixDependencyHints.SoftwareEncoderHint;

    /// <summary>本机只能硬件编码 H.264：共享时自动改用 H.264（文字见 <see cref="UnixDependencyHints.H264ShareInfo"/>）。</summary>
    public static PlatformNotice H264ShareNotice => UnixDependencyHints.H264ShareNotice;

    /// <summary>本机只能硬件解码 H.264：观看时请共享端改用 H.264（文字见 <see cref="UnixDependencyHints.H264ViewInfo"/>）。</summary>
    public static PlatformNotice H264ViewNotice => UnixDependencyHints.H264ViewNotice;

    /// <summary>本机只能用 H.264 软件编码共享（文字见 <see cref="UnixDependencyHints.SoftwareShareInfo"/>）。</summary>
    public static PlatformNotice SoftwareShareNotice => UnixDependencyHints.SoftwareShareNotice;

    /// <summary>本机只能用 H.264 软件解码观看（文字见 <see cref="UnixDependencyHints.SoftwareViewInfo"/>）。</summary>
    public static PlatformNotice SoftwareViewNotice => UnixDependencyHints.SoftwareViewNotice;

    /// <summary>不能观看（硬件解码与 H.264 软件解码都不可用）的完整说明：<see cref="ScreenShareProtocol.NoDecoderMessage"/> + 原因。</summary>
    public static string DecoderMissing(LinuxHardwareCodecProblem problem) => ScreenShareProtocol.NoDecoderMessage + problem.Reason;

    public const string WindowHidden = "共享的窗口当前不可见（已最小化或在其他工作区），请先还原窗口。";

    public const string DisplayNotResponding = "X11 显示服务器无响应，无法开始采集。";

    public const string NoMonitor = "未找到可共享的显示器。";

    public const string NotLinux = "当前系统不是 Linux，无法使用 Linux 屏幕采集。";

    public const string WindowRegionCaptureTitle = "共享程序窗口的方式";

    /// <summary>X11 上程序窗口按它在屏幕上的区域采集（Windows 版只采集该窗口自身的内容）。</summary>
    public const string WindowRegionCapture =
        "Linux 上共享程序窗口时按窗口在屏幕上的位置采集：盖在它上面的其他窗口和弹出菜单也会被观众看到；" +
        "窗口最小化或切到其他工作区时观众看到黑屏，移动窗口后画面约 1 秒内跟上新位置。";

    public static PlatformNotice WindowRegionCaptureNotice { get; } = new(NoticeSeverity.Info, WindowRegionCaptureTitle, WindowRegionCapture);
}
