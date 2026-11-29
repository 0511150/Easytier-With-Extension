using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;

namespace ScreenShare.Platform.MacOS;

/// <summary>
/// macOS 专有的界面提示文字（屏幕录制权限、avfoundation、VideoToolbox H.265 硬件编解码等）。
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

    // ---------------- H.265 硬件编码（共享）与硬件解码（观看） ----------------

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
    public static string HardwareEncoderProblem(bool hasVideoToolboxEncoder) =>
        hasVideoToolboxEncoder ? HardwareEncodeUnsupported : FfmpegNoHardwareEncoder;

    /// <summary>
    /// 不能观看的原因（接在 <see cref="ScreenShareProtocol.NoHardwareDecoderMessage"/> 之后，纯函数），按用户最需要先处理的顺序：
    /// ffmpeg 缺 hevc 解码器 → ffmpeg 缺 VideoToolbox → 系统不支持 H.265 硬解 → 无法查询且不是 Apple 芯片 → 试解码失败。都满足时返回 null。
    /// </summary>
    /// <param name="hevcHardware">VTIsHardwareDecodeSupported('hvc1')；null 为无法查询。</param>
    /// <param name="probeFailed">强制硬件帧的试解码已完成且失败。</param>
    public static string? HardwareDecoderProblem(bool hasHevcDecoder, bool hasVideoToolboxHwAccel, bool? hevcHardware, bool isArm64, bool probeFailed)
    {
        if (!hasHevcDecoder) return FfmpegNoHevcDecoder;
        if (!hasVideoToolboxHwAccel) return FfmpegNoVideoToolbox;
        if (hevcHardware == false) return HardwareDecodeUnsupported;
        if (hevcHardware is null && !isArm64) return HardwareDecodeUnknown;
        if (probeFailed) return HardwareDecodeProbeFailed;
        return null;
    }

    /// <summary>不能共享的完整说明：“本机没有可用的 H.265 硬件编码器，无法共享屏幕（仍可观看）。”+ 原因。</summary>
    public static string EncoderMissing(string reason) => VideoEncoderPolicy.NoHardwareEncoderMessage + reason;

    /// <summary>不能观看的完整说明：“本机不支持 H.265 硬件解码，无法观看。”+ 原因。</summary>
    public static string DecoderMissing(string reason) => ScreenShareProtocol.NoHardwareDecoderMessage + reason;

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
