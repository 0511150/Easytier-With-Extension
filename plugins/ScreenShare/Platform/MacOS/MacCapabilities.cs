// ============================================================================================
// macOS 能力描述：探测结果（MacCapabilityInputs，由 MacScreenSharePlatform 收集）→ ScreenShareCapabilities（纯函数，便于测试）。
//   - 共享屏幕：需要 ffmpeg（含 avfoundation）、H.265 / H.264 硬件编码（hevc_videotoolbox / h264_videotoolbox，-allow_sw 0，后台试编码确认，H.265 优先）、
//     CoreGraphics、至少一块显示器、屏幕录制（macOS 15 起为“屏幕与系统录音”）权限。H.264 硬件编码不可用时回退到 libx264 / libopenh264 软件编码。
//   - 程序窗口：首版不支持（界面只显示“屏幕”页签）。
//   - 系统声音：macOS 没有系统回环采集，只有装了 BlackHole 等虚拟声卡时才可用。
//   - 被远控：需要能共享屏幕，且已授予“辅助功能”权限。
//   - 观看：只用 H.265 硬件解码——ffmpeg 有 hevc 解码器与 VideoToolbox 硬件加速、VTIsHardwareDecodeSupported('hvc1') 为真
//     （无法查询时只认 Apple 芯片），且强制硬件帧的试解码没有失败。不需要任何权限。H.264 硬件解码不可用时回退到 ffmpeg 软件解码。
//   - 后台实测（试编码 / 试解码）还没结束时暂按静态条件判断，开始共享 / 观看时再以实测为准。
// 顶部提示（Notices）按“ffmpeg → ffmpeg 组件 / 系统框架 → 屏幕录制 → 辅助功能”的顺序列出需要用户处理的问题；
// 本机硬件不支持 H.265 编解码时不另加提示（设置页“本机能力”已分别说明能否共享 / 观看）。
// ============================================================================================

using ScreenShare.Media;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.MacOS;

/// <summary>后台硬件实测（<see cref="MacMediaDevices.StartHardwareProbe"/>）的状态。</summary>
public enum MacProbeState
{
    /// <summary>还在测（或没有测）：暂按静态条件判断。</summary>
    Pending,

    /// <summary>实测确认可用。</summary>
    Succeeded,

    /// <summary>实测失败（或静态条件已不满足）。</summary>
    Failed
}

/// <summary>能力探测的原始结果。</summary>
public sealed record MacCapabilityInputs
{
    public bool IsMacOS { get; init; }

    /// <summary>Apple 芯片（arm64 进程）。</summary>
    public bool IsArm64 { get; init; }

    public bool FfmpegFound { get; init; }

    /// <summary>ffmpeg 带 avfoundation 输入设备。</summary>
    public bool HasAvFoundation { get; init; }

    /// <summary>ffmpeg 编译了 hevc_videotoolbox（VideoToolbox H.265 硬件编码器）。</summary>
    public bool HasHevcVideoToolboxEncoder { get; init; }

    /// <summary>ffmpeg 有 hevc 解码器（VideoToolbox 硬件解码同样经由它）。</summary>
    public bool HasHevcDecoder { get; init; }

    /// <summary>ffmpeg 支持 VideoToolbox 硬件加速（-hwaccel videotoolbox）。</summary>
    public bool HasVideoToolboxHwAccel { get; init; }

    /// <summary>VTIsHardwareDecodeSupported('hvc1')；null 为无法查询。</summary>
    public bool? HevcHardwareDecode { get; init; }

    /// <summary>ffmpeg 编译了 h264_videotoolbox（VideoToolbox H.264 硬件编码器）。</summary>
    public bool HasH264VideoToolboxEncoder { get; init; }

    /// <summary>ffmpeg 有 h264 解码器（VideoToolbox 硬件解码同样经由它）。</summary>
    public bool HasH264Decoder { get; init; }

    /// <summary>VTIsHardwareDecodeSupported(avc1)；null 为无法查询。</summary>
    public bool? H264HardwareDecode { get; init; }

    /// <summary>H.264 硬件试编码的状态。</summary>
    public MacProbeState H264EncoderProbe { get; init; }

    /// <summary>H.264 强制硬件帧试解码的状态。</summary>
    public MacProbeState H264DecoderProbe { get; init; }

    /// <summary>H.265 硬件试编码的状态。</summary>
    public MacProbeState EncoderProbe { get; init; }

    /// <summary>H.265 强制硬件帧试解码的状态。</summary>
    public MacProbeState DecoderProbe { get; init; }

    /// <summary>CoreGraphics 等系统框架可用。</summary>
    public bool NativeAvailable { get; init; }

    public string? NativeError { get; init; }

    /// <summary>可共享的显示器数（不含镜像屏）。</summary>
    public int DisplayCount { get; init; }

    /// <summary>屏幕录制（macOS 15 起为“屏幕与系统录音”）权限；null 为无法判断（按已授权处理）。</summary>
    public bool? ScreenRecording { get; init; }

    /// <summary>“辅助功能”权限；null 为无法判断（按已授权处理）。</summary>
    public bool? Accessibility { get; init; }

    /// <summary>系统声音回环设备名（BlackHole 等），没有时为 null。</summary>
    public string? LoopbackAudioDevice { get; init; }

    /// <summary>能用 H.265 硬件编码：ffmpeg 有 hevc_videotoolbox，且试编码没有失败（还在测时按可用判断）。</summary>
    public bool CanEncodeHevcHardware => HasHevcVideoToolboxEncoder && EncoderProbe != MacProbeState.Failed;

    /// <summary>不能 H.265 硬件解码的原因；能解码（或试解码还在进行而静态条件都满足）时为 null。</summary>
    public string? DecoderProblem => MacHints.HardwareDecoderProblem(
        HasHevcDecoder, HasVideoToolboxHwAccel, HevcHardwareDecode, IsArm64, DecoderProbe == MacProbeState.Failed);

    /// <summary>能用 H.265 硬件解码。</summary>
    public bool CanDecodeHevcHardware => DecoderProblem is null;

    /// <summary>能用 H.264 硬件编码：ffmpeg 有 h264_videotoolbox，且试编码没有失败（还在测时按可用判断）。</summary>
    public bool CanEncodeH264Hardware => HasH264VideoToolboxEncoder && H264EncoderProbe != MacProbeState.Failed;

    /// <summary>不能 H.264 硬件解码的原因；能解码时为 null。</summary>
    public string? H264DecoderProblem => MacHints.HardwareDecoderProblem(
        HasH264Decoder, HasVideoToolboxHwAccel, H264HardwareDecode, IsArm64, H264DecoderProbe == MacProbeState.Failed, VideoCodec.H264);

    /// <summary>能用 H.264 硬件解码。</summary>
    public bool CanDecodeH264Hardware => H264DecoderProblem is null;

    /// <summary>ffmpeg 编译了 H.264 软件编码器（libx264 或 libopenh264），没有 H.264 硬件编码器时用它。</summary>
    public bool HasSoftwareH264Encoder { get; init; }

    /// <summary>H.264 只能软件编码：硬件编码不可用，但 ffmpeg 有 libx264 / libopenh264。</summary>
    public bool EncodesH264InSoftware => !CanEncodeH264Hardware && HasSoftwareH264Encoder;

    /// <summary>H.264 只能软件解码：硬件解码不可用，但 ffmpeg 有 h264 解码器。</summary>
    public bool DecodesH264InSoftware => !CanDecodeH264Hardware && HasH264Decoder;

    /// <summary>本机能编码的格式（硬件，或 H.264 的软件回退；按 <see cref="VideoCodecs.Preference"/> 排序）。</summary>
    public IReadOnlyList<VideoCodec> EncodeCodecs =>
        [.. VideoCodecs.Preference.Where(c => c == VideoCodec.H264 ? CanEncodeH264Hardware || HasSoftwareH264Encoder : CanEncodeHevcHardware)];

    /// <summary>本机能解码的格式（硬件，或 H.264 的软件回退；按 <see cref="VideoCodecs.Preference"/> 排序）。</summary>
    public IReadOnlyList<VideoCodec> DecodeCodecs =>
        [.. VideoCodecs.Preference.Where(c => c == VideoCodec.H264 ? CanDecodeH264Hardware || HasH264Decoder : CanDecodeHevcHardware)];
}

/// <summary>macOS 能力描述（纯函数）。</summary>
public static class MacCapabilities
{
    public static ScreenShareCapabilities Build(MacCapabilityInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var notices = new List<PlatformNotice>();
        string ffmpegMissing = UnixDependencyHints.FfmpegMissing(isMacOS: true);

        void AddNotice(PlatformNotice notice)
        {
            if (!notices.Contains(notice)) notices.Add(notice);
        }

        if (!inputs.FfmpegFound)
        {
            AddNotice(UnixDependencyHints.FfmpegMissingNotice(isMacOS: true));
        }

        var encodeCodecs = inputs.EncodeCodecs;
        var decodeCodecs = inputs.DecodeCodecs;

        // 共享屏幕的前提：依次检查，第一个不满足的作为说明文字
        string? screenBlock = null;
        if (!inputs.FfmpegFound)
        {
            screenBlock = ffmpegMissing;
        }
        else if (!inputs.IsMacOS)
        {
            screenBlock = MacHints.NotMacOS;
        }
        else if (!inputs.HasAvFoundation)
        {
            screenBlock = MacHints.AvFoundationMissing;
            AddNotice(new PlatformNotice(NoticeSeverity.Warning, MacHints.AvFoundationMissingTitle, MacHints.AvFoundationMissing));
        }
        else if (encodeCodecs.Count == 0)
        {
            screenBlock = MacHints.EncoderMissingAny(MacHints.AnyEncoderProblem(inputs.HasHevcVideoToolboxEncoder, inputs.HasH264VideoToolboxEncoder));
            if (!inputs.HasHevcVideoToolboxEncoder && !inputs.HasH264VideoToolboxEncoder)
            {
                // 换装完整的 ffmpeg 即可解决：顶部提示安装方法；本机硬件不支持则只在“本机能力”里说明
                AddNotice(new PlatformNotice(NoticeSeverity.Warning, MacHints.FfmpegNoAnyHardwareEncoderTitle, MacHints.FfmpegNoAnyHardwareEncoder));
            }
        }

        if (inputs.IsMacOS && !inputs.NativeAvailable)
        {
            string message = MacHints.FrameworkUnavailable(inputs.NativeError);
            screenBlock ??= message;
            AddNotice(new PlatformNotice(NoticeSeverity.Warning, MacHints.FrameworkUnavailableTitle, message));
        }

        if (inputs.IsMacOS && inputs.ScreenRecording == false)
        {
            screenBlock ??= MacHints.ScreenRecordingPermission;
            AddNotice(MacHints.ScreenRecordingNotice);
        }

        if (screenBlock is null && inputs.DisplayCount <= 0)
        {
            screenBlock = MacHints.NoMonitor;
        }

        bool canShareScreen = screenBlock is null;

        // 被远控
        bool accessibilityMissing = inputs.IsMacOS && inputs.NativeAvailable && inputs.Accessibility == false;
        if (accessibilityMissing)
        {
            AddNotice(UnixDependencyHints.MacAccessibilityNotice);
        }
        string? controlHint = !inputs.FfmpegFound ? ffmpegMissing
            : !canShareScreen ? MacHints.ControlNeedsScreenShare
            : accessibilityMissing ? UnixDependencyHints.MacAccessibilityPermission
            : null;

        // 系统声音
        bool hasLoopback = !string.IsNullOrWhiteSpace(inputs.LoopbackAudioDevice);
        string? audioHint = !inputs.FfmpegFound ? ffmpegMissing
            : !canShareScreen ? MacHints.AudioNeedsScreenShare
            : !hasLoopback ? UnixDependencyHints.MacSystemAudioUnavailable
            : null;

        // 观看：只用 H.265 硬件解码（不需要任何权限）
        string? viewHint = null;
        if (!inputs.FfmpegFound)
        {
            viewHint = ffmpegMissing;
        }
        else if (!inputs.IsMacOS)
        {
            viewHint = MacHints.NotMacOSView;
        }
        else if (decodeCodecs.Count == 0)
        {
            // 合并原因：优先 H.265 的；ffmpeg 只缺 hevc 解码器而有 h264 解码器时说明 H.264 的
            string problem = (!inputs.HasHevcDecoder && inputs.HasH264Decoder ? inputs.H264DecoderProblem : inputs.DecoderProblem)
                ?? inputs.DecoderProblem ?? inputs.H264DecoderProblem ?? MacHints.HardwareDecodeProbeFailed;
            viewHint = MacHints.DecoderMissing(problem);
            if ((!inputs.HasHevcDecoder && !inputs.HasH264Decoder) || !inputs.HasVideoToolboxHwAccel)
            {
                AddNotice(new PlatformNotice(NoticeSeverity.Warning, MacHints.FfmpegNoHardwareDecodeTitle, problem));
            }
        }

        // 只有 H.264 可用时说明会改用 H.264（画质略低于 H.265）；只能软件编解码时说明 CPU 占用较高
        if (canShareScreen && inputs.IsMacOS && encodeCodecs is [VideoCodec.H264])
        {
            AddNotice(inputs.EncodesH264InSoftware ? MacHints.SoftwareShareNotice : MacHints.H264ShareNotice);
        }
        if (viewHint is null && inputs.IsMacOS && decodeCodecs is [VideoCodec.H264])
        {
            AddNotice(inputs.DecodesH264InSoftware ? MacHints.SoftwareViewNotice : MacHints.H264ViewNotice);
        }

        return new ScreenShareCapabilities
        {
            CanShareScreen = canShareScreen,
            CanShareWindow = false,
            CanShareAudio = canShareScreen && hasLoopback,
            CanBeControlled = canShareScreen && controlHint is null,
            CanView = viewHint is null,
            ScreenShareHint = screenBlock,
            WindowShareHint = inputs.FfmpegFound ? MacHints.WindowShareUnsupported : ffmpegMissing,
            AudioHint = audioHint,
            RemoteControlHint = controlHint,
            ViewHint = viewHint,
            Notices = notices,
            EncodeCodecs = canShareScreen ? encodeCodecs : [],
            DecodeCodecs = viewHint is null ? decodeCodecs : [],
            SoftwareEncodeCodecs = canShareScreen && inputs.EncodesH264InSoftware ? [VideoCodec.H264] : [],
            SoftwareDecodeCodecs = viewHint is null && inputs.DecodesH264InSoftware ? [VideoCodec.H264] : []
        };
    }
}
