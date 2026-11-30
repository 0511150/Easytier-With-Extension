using ScreenShare.Media;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;

namespace ScreenShare.Platform.MacOS;

/// <summary>
/// macOS 专有的界面提示文字（屏幕录制权限、avfoundation、VideoToolbox H.265 / H.264 硬件编解码等）。
/// 通用文字（ffmpeg、辅助功能权限、系统声音）见 <see cref="UnixDependencyHints"/>。
/// </summary>
public static class MacHints
{
    /// <summary>首版只支持共享整块屏幕（界面只显示“屏幕”页签）。</summary>
    public const string WindowShareUnsupported = "macOS 版暂不支持共享单个程序窗口，请改为共享整个屏幕。";

    public const string AvFoundationMissingTitle = "ffmpeg 不支持屏幕采集";

    public const string AvFoundationMissing =
        "当前 ffmpeg 不含 avfoundation 采集设备，无法共享屏幕。请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 安装完整版本，安装后重新进入本页面。";

    // ---------------- 屏幕录制权限 ----------------

    /// <summary>系统设置里的权限名称（macOS 15 起改名为“屏幕与系统录音”）。</summary>
    public const string ScreenRecordingPermissionName = "屏幕录制（macOS 15 起为“屏幕与系统录音”）";

    public const string ScreenRecordingTitle = "需要屏幕录制权限";

    /// <summary>未授予屏幕录制权限：avfoundation 只能采到桌面背景，因此不允许共享。</summary>
    public const string ScreenRecordingPermission =
        "共享屏幕需要" + ScreenRecordingPermissionName + "权限：请在 系统设置 → 隐私与安全性 → " + ScreenRecordingPermissionName +
        " 中允许 EasyTier with Extension，然后重新打开程序。" + UnixDependencyHints.MacReAddAfterUpdate;

    public static PlatformNotice ScreenRecordingNotice { get; } = new(NoticeSeverity.Warning, ScreenRecordingTitle, ScreenRecordingPermission);

    // ---------------- H.265 / H.264 硬件编码（共享）与硬件解码（观看；H.265 优先，H.264 备用） ----------------

    public const string FfmpegNoAnyHardwareEncoderTitle = "ffmpeg 缺少 H.265 / H.264 硬件编码器";

    /// <summary>ffmpeg 既没有 hevc_videotoolbox 也没有 h264_videotoolbox。</summary>
    public const string FfmpegNoAnyHardwareEncoder =
        "当前 ffmpeg 没有 VideoToolbox H.265 / H.264 硬件编码器（hevc_videotoolbox / h264_videotoolbox），请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。";

    /// <summary>ffmpeg 没有编译 h264_videotoolbox。</summary>
    public const string FfmpegNoH264HardwareEncoder =
        "当前 ffmpeg 没有 VideoToolbox H.264 硬件编码器（h264_videotoolbox），请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。";

    /// <summary>ffmpeg 有 h264_videotoolbox，但试编码失败（不允许退回软件编码）。</summary>
    public const string HardwareEncodeUnsupportedH264 =
        "VideoToolbox 无法进行 H.264 硬件编码（试编码失败）。";

    /// <summary>ffmpeg 没有 h264 解码器。</summary>
    public const string FfmpegNoH264Decoder =
        "当前 ffmpeg 缺少 H.264（h264）解码器，请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。";

    /// <summary>VTIsHardwareDecodeSupported(avc1) 为假。</summary>
    public const string HardwareDecodeUnsupportedH264 =
        "本机的 VideoToolbox 不支持 H.264 硬件解码。";

    /// <summary>无法查询系统能否硬解 H.264，且不是 Apple 芯片。</summary>
    public const string HardwareDecodeUnknownH264 =
        "无法确认本机能否硬件解码 H.264（无法查询 VideoToolbox）。";

    /// <summary>系统声称支持，但用样本强制硬件帧试解码 H.264 失败。</summary>
    public const string HardwareDecodeProbeFailedH264 =
        "VideoToolbox 试解码 H.264 失败（强制硬件帧），本机暂时无法硬件解码 H.264。";

    public const string FfmpegNoHardwareEncoderTitle = "ffmpeg 缺少 H.265 硬件编码器";

    /// <summary>ffmpeg 没有编译 hevc_videotoolbox。</summary>
    public const string FfmpegNoHardwareEncoder =
        "当前 ffmpeg 没有 VideoToolbox H.265 硬件编码器（hevc_videotoolbox），请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。";

    /// <summary>ffmpeg 有 hevc_videotoolbox，但试编码失败（不允许退回软件编码）。</summary>
    public const string HardwareEncodeUnsupported =
        "VideoToolbox 无法进行 H.265 硬件编码（试编码失败）：需要 Apple 芯片的 Mac，或支持 H.265 硬件编码的较新款 Intel Mac。";

    public const string FfmpegNoHardwareDecodeTitle = "ffmpeg 缺少 H.265 硬件解码支持";

    /// <summary>ffmpeg 没有 hevc 解码器（VideoToolbox 硬件解码同样经由它）。</summary>
    public const string FfmpegNoHevcDecoder =
        "当前 ffmpeg 缺少 H.265（hevc）解码器，请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。";

    /// <summary>ffmpeg 没有编译 VideoToolbox 硬件加速（-hwaccel videotoolbox）。</summary>
    public const string FfmpegNoVideoToolbox =
        "当前 ffmpeg 不支持 VideoToolbox 硬件加速，请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。";

    /// <summary>VTIsHardwareDecodeSupported('hvc1') 为假。</summary>
    public const string HardwareDecodeUnsupported =
        "本机的 VideoToolbox 不支持 H.265 硬件解码（需要 Apple 芯片的 Mac，或支持 H.265 硬件解码的较新款 Intel Mac）。";

    /// <summary>无法查询系统能否硬解（极旧的系统或框架不可用），且不是 Apple 芯片。</summary>
    public const string HardwareDecodeUnknown =
        "无法确认本机能否硬件解码 H.265（无法查询 VideoToolbox），较老的 Intel Mac 通常不支持。";

    /// <summary>系统声称支持，但用内置样本强制硬件帧试解码失败。</summary>
    public const string HardwareDecodeProbeFailed =
        "VideoToolbox 试解码 H.265 失败（强制硬件帧），本机暂时无法硬件解码 H.265。";

    /// <summary>不能共享的原因（接在 <see cref="VideoEncoderPolicy.NoHardwareEncoderMessage"/> 之后，纯函数）。</summary>
    /// <param name="hasVideoToolboxEncoder">ffmpeg 有 hevc_videotoolbox。</param>
    public static string HardwareEncoderProblem(bool hasVideoToolboxEncoder, VideoCodec codec = VideoCodec.Hevc) => codec == VideoCodec.H264
        ? (hasVideoToolboxEncoder ? HardwareEncodeUnsupportedH264 : FfmpegNoH264HardwareEncoder)
        : (hasVideoToolboxEncoder ? HardwareEncodeUnsupported : FfmpegNoHardwareEncoder);

    /// <summary>
    /// H.265 与 H.264 都不能硬件编码时的合并原因（纯函数）：两种编码器 ffmpeg 都没有 → <see cref="FfmpegNoAnyHardwareEncoder"/>；
    /// 有 hevc_videotoolbox（试编码失败）→ H.265 的原因；只有 h264_videotoolbox（试编码失败）→ H.264 的原因。
    /// </summary>
    public static string AnyEncoderProblem(bool hasHevcEncoder, bool hasH264Encoder) =>
        !hasHevcEncoder && !hasH264Encoder ? FfmpegNoAnyHardwareEncoder
        : hasHevcEncoder ? HardwareEncodeUnsupported
        : HardwareEncodeUnsupportedH264;

    /// <summary>
    /// 不能观看的原因（接在 <see cref="ScreenShareProtocol.NoDecoderMessage"/> 之后，纯函数），按用户最需要先处理的顺序：
    /// ffmpeg 缺 hevc 解码器 → ffmpeg 缺 VideoToolbox → 系统不支持 H.265 硬解 → 无法查询且不是 Apple 芯片 → 试解码失败。都满足时返回 null。
    /// </summary>
    /// <param name="hevcHardware">VTIsHardwareDecodeSupported(codec 对应的类型 hvc1 / avc1)；null 为无法查询。</param>
    /// <param name="probeFailed">强制硬件帧的试解码已完成且失败。</param>
    public static string? HardwareDecoderProblem(bool hasHevcDecoder, bool hasVideoToolboxHwAccel, bool? hevcHardware, bool isArm64, bool probeFailed, VideoCodec codec = VideoCodec.Hevc)
    {
        bool h264 = codec == VideoCodec.H264;
        if (!hasHevcDecoder) return h264 ? FfmpegNoH264Decoder : FfmpegNoHevcDecoder;
        if (!hasVideoToolboxHwAccel) return FfmpegNoVideoToolbox;
        if (hevcHardware == false) return h264 ? HardwareDecodeUnsupportedH264 : HardwareDecodeUnsupported;
        if (hevcHardware is null && !isArm64) return h264 ? HardwareDecodeUnknownH264 : HardwareDecodeUnknown;
        if (probeFailed) return h264 ? HardwareDecodeProbeFailedH264 : HardwareDecodeProbeFailed;
        return null;
    }

    /// <summary>不能共享的完整说明：“本机没有可用的 H.265 硬件编码器，无法共享屏幕（仍可观看）。”+ 原因。</summary>
    public static string EncoderMissing(string reason) => VideoEncoderPolicy.NoHardwareEncoderMessage + reason;

    /// <summary>
    /// H.265 / H.264 都不能硬件编码、也没有 H.264 软件编码器时的完整说明：<see cref="VideoEncoderPolicy.NoAnyEncoderMessage"/> + 原因
    /// + “安装带 libx264 的 ffmpeg 后可改用 H.264 软件编码。”。
    /// </summary>
    public static string EncoderMissingAny(string reason) => VideoEncoderPolicy.NoAnyEncoderMessage + reason + UnixDependencyHints.SoftwareEncoderHint;

    /// <summary>本机只能硬件编码 H.264：共享时自动改用 H.264。</summary>
    public static PlatformNotice H264ShareNotice => UnixDependencyHints.H264ShareNotice;

    /// <summary>本机只能硬件解码 H.264：观看时请共享端改用 H.264。</summary>
    public static PlatformNotice H264ViewNotice => UnixDependencyHints.H264ViewNotice;

    /// <summary>本机只能用 H.264 软件编码共享（libx264 / libopenh264）。</summary>
    public static PlatformNotice SoftwareShareNotice => UnixDependencyHints.SoftwareShareNotice;

    /// <summary>本机只能用 H.264 软件解码观看。</summary>
    public static PlatformNotice SoftwareViewNotice => UnixDependencyHints.SoftwareViewNotice;

    /// <summary>不能观看（硬件解码与 H.264 软件解码都不可用）的完整说明：<see cref="ScreenShareProtocol.NoDecoderMessage"/> + 原因。</summary>
    public static string DecoderMissing(string reason) => ScreenShareProtocol.NoDecoderMessage + reason;

    // ---------------- 其他 ----------------

    public const string FrameworkUnavailableTitle = "无法加载系统框架";

    /// <summary>CoreGraphics 等系统框架无法加载（极旧的系统或受限环境）。</summary>
    public static string FrameworkUnavailable(string? detail) =>
        $"无法加载 macOS 系统框架（{(string.IsNullOrWhiteSpace(detail) ? "CoreGraphics" : detail)}），无法共享屏幕与被远控。";

    public const string NoMonitor = "未找到可共享的显示器。";

    public const string MonitorDisconnected = "所选显示器已断开，请重新选择要共享的屏幕。";

    public const string NotMacOS = "当前系统不是 macOS，无法使用 macOS 屏幕采集。";

    /// <summary>非 macOS 上没有 VideoToolbox（只在单元测试中出现）。</summary>
    public const string NotMacOSView = "当前系统不是 macOS，无法使用 VideoToolbox 硬件解码。";

    /// <summary>声音只在共享屏幕时随画面一起发送。</summary>
    public const string AudioNeedsScreenShare = "需要先能共享屏幕，才能共享系统声音。";

    /// <summary>远控只作用于正在共享的屏幕。</summary>
    public const string ControlNeedsScreenShare = "需要先能共享屏幕，才能被远控。";
}
