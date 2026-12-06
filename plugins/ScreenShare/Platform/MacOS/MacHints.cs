using ScreenShare.Media;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.MacOS;

/// <summary>
/// macOS 专有的界面提示文字（屏幕录制权限、avfoundation、VideoToolbox H.265 / H.264 硬件编解码等）。
/// 通用文字（ffmpeg、辅助功能权限、系统声音）见 <see cref="UnixDependencyHints"/>。
/// </summary>
public static class MacHints
{
    /// <summary>首版只支持共享整块屏幕（界面只显示“屏幕”页签）。</summary>
    public static string WindowShareUnsupported => Tr(
        "macOS 版暂不支持共享单个程序窗口，请改为共享整个屏幕。",
        "The macOS version can't share a single app window yet. Share the whole screen instead.");

    public static string AvFoundationMissingTitle => Tr("ffmpeg 不支持屏幕采集", "ffmpeg doesn't support screen capture");

    public static string AvFoundationMissing => Tr(
        "当前 ffmpeg 不含 avfoundation 采集设备，无法共享屏幕。请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 安装完整版本，安装后重新进入本页面。",
        "This ffmpeg has no avfoundation capture device, so the screen can't be shared. Run " + UnixDependencyHints.MacFfmpegInstall + " in Terminal to install the full version, then reopen this page.");

    // ---------------- 屏幕录制权限 ----------------

    /// <summary>系统设置里的权限名称（macOS 15 起改名为“屏幕与系统录音”）。</summary>
    public static string ScreenRecordingPermissionName => Tr(
        "屏幕录制（macOS 15 起为“屏幕与系统录音”）",
        "Screen Recording (called \"Screen & System Audio Recording\" since macOS 15)");

    public static string ScreenRecordingTitle => Tr("需要屏幕录制权限", "Screen Recording permission needed");

    /// <summary>未授予屏幕录制权限：avfoundation 只能采到桌面背景，因此不允许共享。</summary>
    public static string ScreenRecordingPermission => Tr(
        "共享屏幕需要" + ScreenRecordingPermissionName + "权限：请在 系统设置 → 隐私与安全性 → " + ScreenRecordingPermissionName +
        " 中允许 EasyTier with Extension，然后重新打开程序。",
        "Sharing the screen needs the " + ScreenRecordingPermissionName + " permission: open System Settings > Privacy & Security > " + ScreenRecordingPermissionName +
        " and allow EasyTier with Extension, then reopen the app. ") + UnixDependencyHints.MacReAddAfterUpdate;

    public static PlatformNotice ScreenRecordingNotice => new(NoticeSeverity.Warning, ScreenRecordingTitle, ScreenRecordingPermission);

    // ---------------- H.265 / H.264 硬件编码（共享）与硬件解码（观看；H.265 优先，H.264 备用） ----------------

    public static string FfmpegNoAnyHardwareEncoderTitle => Tr("ffmpeg 缺少 H.265 / H.264 硬件编码器", "ffmpeg has no H.265 / H.264 hardware encoder");

    /// <summary>ffmpeg 既没有 hevc_videotoolbox 也没有 h264_videotoolbox。</summary>
    public static string FfmpegNoAnyHardwareEncoder => Tr(
        "当前 ffmpeg 没有 VideoToolbox H.265 / H.264 硬件编码器（hevc_videotoolbox / h264_videotoolbox），请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。",
        "This ffmpeg has no VideoToolbox H.265 / H.264 hardware encoder (hevc_videotoolbox / h264_videotoolbox). Run " + UnixDependencyHints.MacFfmpegInstall + " in Terminal to reinstall it.");

    /// <summary>ffmpeg 没有编译 h264_videotoolbox。</summary>
    public static string FfmpegNoH264HardwareEncoder => Tr(
        "当前 ffmpeg 没有 VideoToolbox H.264 硬件编码器（h264_videotoolbox），请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。",
        "This ffmpeg has no VideoToolbox H.264 hardware encoder (h264_videotoolbox). Run " + UnixDependencyHints.MacFfmpegInstall + " in Terminal to reinstall it.");

    /// <summary>ffmpeg 有 h264_videotoolbox，但试编码失败（不允许退回软件编码）。</summary>
    public static string HardwareEncodeUnsupportedH264 => Tr(
        "VideoToolbox 无法进行 H.264 硬件编码（试编码失败）。",
        "VideoToolbox can't do H.264 hardware encoding (the test encode failed).");

    /// <summary>ffmpeg 没有 h264 解码器。</summary>
    public static string FfmpegNoH264Decoder => Tr(
        "当前 ffmpeg 缺少 H.264（h264）解码器，请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。",
        "This ffmpeg has no H.264 (h264) decoder. Run " + UnixDependencyHints.MacFfmpegInstall + " in Terminal to reinstall it.");

    /// <summary>VTIsHardwareDecodeSupported(avc1) 为假。</summary>
    public static string HardwareDecodeUnsupportedH264 => Tr(
        "本机的 VideoToolbox 不支持 H.264 硬件解码。",
        "VideoToolbox on this device doesn't support H.264 hardware decoding.");

    /// <summary>无法查询系统能否硬解 H.264，且不是 Apple 芯片。</summary>
    public static string HardwareDecodeUnknownH264 => Tr(
        "无法确认本机能否硬件解码 H.264（无法查询 VideoToolbox）。",
        "Can't tell whether this device can hardware-decode H.264 (VideoToolbox can't be queried).");

    /// <summary>系统声称支持，但用样本强制硬件帧试解码 H.264 失败。</summary>
    public static string HardwareDecodeProbeFailedH264 => Tr(
        "VideoToolbox 试解码 H.264 失败（强制硬件帧），本机暂时无法硬件解码 H.264。",
        "VideoToolbox failed a test decode of H.264 (forced hardware frames), so this device can't hardware-decode H.264 for now.");

    public static string FfmpegNoHardwareEncoderTitle => Tr("ffmpeg 缺少 H.265 硬件编码器", "ffmpeg has no H.265 hardware encoder");

    /// <summary>ffmpeg 没有编译 hevc_videotoolbox。</summary>
    public static string FfmpegNoHardwareEncoder => Tr(
        "当前 ffmpeg 没有 VideoToolbox H.265 硬件编码器（hevc_videotoolbox），请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。",
        "This ffmpeg has no VideoToolbox H.265 hardware encoder (hevc_videotoolbox). Run " + UnixDependencyHints.MacFfmpegInstall + " in Terminal to reinstall it.");

    /// <summary>ffmpeg 有 hevc_videotoolbox，但试编码失败（不允许退回软件编码）。</summary>
    public static string HardwareEncodeUnsupported => Tr(
        "VideoToolbox 无法进行 H.265 硬件编码（试编码失败）：需要 Apple 芯片的 Mac，或支持 H.265 硬件编码的较新款 Intel Mac。",
        "VideoToolbox can't do H.265 hardware encoding (the test encode failed): you need a Mac with Apple silicon, or a newer Intel Mac that supports H.265 hardware encoding.");

    public static string FfmpegNoHardwareDecodeTitle => Tr("ffmpeg 缺少 H.265 硬件解码支持", "ffmpeg has no H.265 hardware decoding support");

    /// <summary>ffmpeg 没有 hevc 解码器（VideoToolbox 硬件解码同样经由它）。</summary>
    public static string FfmpegNoHevcDecoder => Tr(
        "当前 ffmpeg 缺少 H.265（hevc）解码器，请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。",
        "This ffmpeg has no H.265 (hevc) decoder. Run " + UnixDependencyHints.MacFfmpegInstall + " in Terminal to reinstall it.");

    /// <summary>ffmpeg 没有编译 VideoToolbox 硬件加速（-hwaccel videotoolbox）。</summary>
    public static string FfmpegNoVideoToolbox => Tr(
        "当前 ffmpeg 不支持 VideoToolbox 硬件加速，请在终端执行 " + UnixDependencyHints.MacFfmpegInstall + " 重新安装。",
        "This ffmpeg doesn't support VideoToolbox hardware acceleration. Run " + UnixDependencyHints.MacFfmpegInstall + " in Terminal to reinstall it.");

    /// <summary>VTIsHardwareDecodeSupported('hvc1') 为假。</summary>
    public static string HardwareDecodeUnsupported => Tr(
        "本机的 VideoToolbox 不支持 H.265 硬件解码（需要 Apple 芯片的 Mac，或支持 H.265 硬件解码的较新款 Intel Mac）。",
        "VideoToolbox on this device doesn't support H.265 hardware decoding (you need a Mac with Apple silicon, or a newer Intel Mac that supports H.265 hardware decoding).");

    /// <summary>无法查询系统能否硬解（极旧的系统或框架不可用），且不是 Apple 芯片。</summary>
    public static string HardwareDecodeUnknown => Tr(
        "无法确认本机能否硬件解码 H.265（无法查询 VideoToolbox），较老的 Intel Mac 通常不支持。",
        "Can't tell whether this device can hardware-decode H.265 (VideoToolbox can't be queried). Older Intel Macs usually can't.");

    /// <summary>系统声称支持，但用内置样本强制硬件帧试解码失败。</summary>
    public static string HardwareDecodeProbeFailed => Tr(
        "VideoToolbox 试解码 H.265 失败（强制硬件帧），本机暂时无法硬件解码 H.265。",
        "VideoToolbox failed a test decode of H.265 (forced hardware frames), so this device can't hardware-decode H.265 for now.");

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
    public static string EncoderMissing(string reason) => VideoEncoderPolicy.NoHardwareEncoderMessage + Tr("", " ") + reason;

    /// <summary>
    /// H.265 / H.264 都不能硬件编码、也没有 H.264 软件编码器时的完整说明：<see cref="VideoEncoderPolicy.NoAnyEncoderMessage"/> + 原因
    /// + “安装带 libx264 的 ffmpeg 后可改用 H.264 软件编码。”。
    /// </summary>
    public static string EncoderMissingAny(string reason) => VideoEncoderPolicy.NoAnyEncoderMessage + Tr("", " ") + reason + UnixDependencyHints.SoftwareEncoderHint;

    /// <summary>本机只能硬件编码 H.264：共享时自动改用 H.264。</summary>
    public static PlatformNotice H264ShareNotice => UnixDependencyHints.H264ShareNotice;

    /// <summary>本机只能硬件解码 H.264：观看时请共享端改用 H.264。</summary>
    public static PlatformNotice H264ViewNotice => UnixDependencyHints.H264ViewNotice;

    /// <summary>本机只能用 H.264 软件编码共享（libx264 / libopenh264）。</summary>
    public static PlatformNotice SoftwareShareNotice => UnixDependencyHints.SoftwareShareNotice;

    /// <summary>本机只能用 H.264 软件解码观看。</summary>
    public static PlatformNotice SoftwareViewNotice => UnixDependencyHints.SoftwareViewNotice;

    /// <summary>不能观看（硬件解码与 H.264 软件解码都不可用）的完整说明：<see cref="ScreenShareProtocol.NoDecoderMessage"/> + 原因。</summary>
    public static string DecoderMissing(string reason) => ScreenShareProtocol.NoDecoderMessage + Tr("", " ") + reason;

    // ---------------- 其他 ----------------

    public static string FrameworkUnavailableTitle => Tr("无法加载系统框架", "Can't load system frameworks");

    /// <summary>CoreGraphics 等系统框架无法加载（极旧的系统或受限环境）。</summary>
    public static string FrameworkUnavailable(string? detail) => Tr(
        $"无法加载 macOS 系统框架（{(string.IsNullOrWhiteSpace(detail) ? "CoreGraphics" : detail)}），无法共享屏幕与被远控。",
        $"Can't load the macOS system frameworks ({(string.IsNullOrWhiteSpace(detail) ? "CoreGraphics" : detail)}), so you can't share your screen or be controlled remotely.");

    public static string NoMonitor => Tr("未找到可共享的显示器。", "No display to share was found.");

    public static string MonitorDisconnected => Tr(
        "所选显示器已断开，请重新选择要共享的屏幕。",
        "The selected display was disconnected. Choose a screen to share again.");

    public static string NotMacOS => Tr("当前系统不是 macOS，无法使用 macOS 屏幕采集。", "This system isn't macOS, so macOS screen capture isn't available.");

    /// <summary>非 macOS 上没有 VideoToolbox（只在单元测试中出现）。</summary>
    public static string NotMacOSView => Tr("当前系统不是 macOS，无法使用 VideoToolbox 硬件解码。", "This system isn't macOS, so VideoToolbox hardware decoding isn't available.");

    /// <summary>声音只在共享屏幕时随画面一起发送。</summary>
    public static string AudioNeedsScreenShare => Tr("需要先能共享屏幕，才能共享系统声音。", "Screen sharing must be available before system audio can be shared.");

    /// <summary>远控只作用于正在共享的屏幕。</summary>
    public static string ControlNeedsScreenShare => Tr("需要先能共享屏幕，才能被远控。", "Screen sharing must be available before you can be controlled remotely.");
}
