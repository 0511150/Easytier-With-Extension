using ScreenShare.Media;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.Linux;

/// <summary>X11 连接检测结果。</summary>
public enum LinuxX11Status
{
    /// <summary>没有检测（不是 Linux、Wayland 会话或没有 DISPLAY）。</summary>
    NotChecked,

    /// <summary>找不到 libX11。</summary>
    LibraryMissing,

    /// <summary>无法连接 X 服务器（或服务器无响应）。</summary>
    ConnectFailed,

    /// <summary>已连接。</summary>
    Connected
}

/// <summary>后台硬件实测（<see cref="LinuxMediaDevices.StartHardwareProbe"/>）的状态。</summary>
public enum LinuxProbeState
{
    /// <summary>还在测（或没有测）：暂按 ffmpeg 编译进来的候选判断，开始共享 / 观看时再以实测为准。</summary>
    Pending,

    /// <summary>实测确认可用。</summary>
    Succeeded,

    /// <summary>实测全部失败（或没有可测的候选）。</summary>
    Failed
}

/// <summary>能力判断所需的全部探测结果（由 <see cref="LinuxScreenSharePlatform.GetCapabilities"/> 收集）。</summary>
public sealed record LinuxCapabilityInputs
{
    public bool IsLinux { get; init; } = true;

    public bool FfmpegFound { get; init; }

    /// <summary>ffmpeg 有 x11grab 输入设备。</summary>
    public bool HasX11Grab { get; init; }

    /// <summary>ffmpeg 编译了 hevc_vaapi（Intel / AMD）。</summary>
    public bool HasHevcVaapiEncoder { get; init; }

    /// <summary>ffmpeg 编译了 hevc_nvenc（NVIDIA）。</summary>
    public bool HasHevcNvencEncoder { get; init; }

    /// <summary>ffmpeg 编译了 hevc_qsv（Intel Quick Sync）。</summary>
    public bool HasHevcQsvEncoder { get; init; }

    /// <summary>ffmpeg 有 hevc 解码器（硬件解码同样经由它）。</summary>
    public bool HasHevcDecoder { get; init; }

    /// <summary>ffmpeg 编译了 h264_vaapi（Intel / AMD）。</summary>
    public bool HasH264VaapiEncoder { get; init; }

    /// <summary>ffmpeg 编译了 h264_nvenc（NVIDIA）。</summary>
    public bool HasH264NvencEncoder { get; init; }

    /// <summary>ffmpeg 编译了 h264_qsv（Intel Quick Sync）。</summary>
    public bool HasH264QsvEncoder { get; init; }

    /// <summary>ffmpeg 有 h264 解码器（硬件解码同样经由它；没有硬件解码时用它软件解码）。</summary>
    public bool HasH264Decoder { get; init; }

    /// <summary>ffmpeg 编译了 H.264 软件编码器（libx264 或 libopenh264），没有 H.264 硬件编码器时用它。</summary>
    public bool HasSoftwareH264Encoder { get; init; }

    /// <summary>ffmpeg 支持 VAAPI 硬件加速（-hwaccel vaapi）。</summary>
    public bool HasVaapiHwAccel { get; init; }

    /// <summary>ffmpeg 支持 CUDA 硬件加速（-hwaccel cuda，NVDEC）。</summary>
    public bool HasCudaHwAccel { get; init; }

    /// <summary>/dev/dri/renderD* 渲染节点数量（VAAPI 需要）。</summary>
    public int RenderNodeCount { get; init; }

    /// <summary>H.265 硬件编码器实测状态。</summary>
    public LinuxProbeState EncoderProbe { get; init; }

    /// <summary>H.265 硬件解码实测状态（强制硬件帧，软件回退不算）。</summary>
    public LinuxProbeState DecoderProbe { get; init; }

    /// <summary>H.264 硬件编码器实测状态。</summary>
    public LinuxProbeState H264EncoderProbe { get; init; }

    /// <summary>H.264 硬件解码实测状态（强制硬件帧，软件回退不算）。</summary>
    public LinuxProbeState H264DecoderProbe { get; init; }

    public LinuxDisplayServer Session { get; init; }

    /// <summary>DISPLAY 环境变量。</summary>
    public string? Display { get; init; }

    public LinuxX11Status X11 { get; init; }

    /// <summary>X 服务器启用了 XTEST 扩展且 libXtst 可用。</summary>
    public bool HasXTest { get; init; }

    /// <summary>ffmpeg 有 pulse 输入设备。</summary>
    public bool HasPulseInput { get; init; }

    /// <summary>有 PulseAudio / PipeWire（pipewire-pulse）服务。</summary>
    public bool PulseServerAvailable { get; init; }

    /// <summary>ffmpeg 编译进来、且有设备可用的 H.265 硬件编码器候选（VAAPI 需要渲染节点）。</summary>
    public bool HasHardwareEncoderCandidates =>
        (HasHevcVaapiEncoder && RenderNodeCount > 0) || HasHevcNvencEncoder || HasHevcQsvEncoder;

    /// <summary>ffmpeg 具备 H.265 硬件解码的候选（hevc 解码器 + 有渲染节点的 VAAPI 或 CUDA）。</summary>
    public bool HasHardwareDecoderCandidates =>
        HasHevcDecoder && ((HasVaapiHwAccel && RenderNodeCount > 0) || HasCudaHwAccel);

    /// <summary>ffmpeg 编译进来、且有设备可用的 H.264 硬件编码器候选（VAAPI 需要渲染节点）。</summary>
    public bool HasH264HardwareEncoderCandidates =>
        (HasH264VaapiEncoder && RenderNodeCount > 0) || HasH264NvencEncoder || HasH264QsvEncoder;

    /// <summary>ffmpeg 具备 H.264 硬件解码的候选（h264 解码器 + 有渲染节点的 VAAPI 或 CUDA）。</summary>
    public bool HasH264HardwareDecoderCandidates =>
        HasH264Decoder && ((HasVaapiHwAccel && RenderNodeCount > 0) || HasCudaHwAccel);

    /// <summary>能用 H.264 硬件编码：规则同 <see cref="CanEncodeHevcHardware"/>。</summary>
    public bool CanEncodeH264Hardware => H264EncoderProbe switch
    {
        LinuxProbeState.Succeeded => true,
        LinuxProbeState.Failed => false,
        _ => HasH264HardwareEncoderCandidates
    };

    /// <summary>能用 H.264 硬件解码：规则同 <see cref="CanDecodeHevcHardware"/>。</summary>
    public bool CanDecodeH264Hardware => H264DecoderProbe switch
    {
        LinuxProbeState.Succeeded => true,
        LinuxProbeState.Failed => false,
        _ => HasH264HardwareDecoderCandidates
    };

    /// <summary>能用 H.265 硬件编码：以实测为准，实测还没结束时按候选判断（开始共享时会逐个试用并给出原因）。</summary>
    public bool CanEncodeHevcHardware => EncoderProbe switch
    {
        LinuxProbeState.Succeeded => true,
        LinuxProbeState.Failed => false,
        _ => HasHardwareEncoderCandidates
    };

    /// <summary>能用 H.265 硬件解码：以实测为准，实测还没结束时按候选判断（观看前会再等待实测结果）。</summary>
    public bool CanDecodeHevcHardware => DecoderProbe switch
    {
        LinuxProbeState.Succeeded => true,
        LinuxProbeState.Failed => false,
        _ => HasHardwareDecoderCandidates
    };

    /// <summary>不能硬件编码时的原因。</summary>
    public LinuxHardwareCodecProblem EncoderProblem =>
        LinuxHints.HardwareEncoderProblem(HasHevcVaapiEncoder, HasHevcNvencEncoder, HasHevcQsvEncoder, RenderNodeCount);

    /// <summary>不能硬件解码时的原因。</summary>
    public LinuxHardwareCodecProblem DecoderProblem =>
        LinuxHints.HardwareDecoderProblem(HasHevcDecoder, HasVaapiHwAccel, HasCudaHwAccel, RenderNodeCount);

    /// <summary>不能 H.264 硬件编码时的原因。</summary>
    public LinuxHardwareCodecProblem H264EncoderProblem =>
        LinuxHints.HardwareEncoderProblem(HasH264VaapiEncoder, HasH264NvencEncoder, HasH264QsvEncoder, RenderNodeCount, VideoCodec.H264);

    /// <summary>不能 H.264 硬件解码时的原因。</summary>
    public LinuxHardwareCodecProblem H264DecoderProblem =>
        LinuxHints.HardwareDecoderProblem(HasH264Decoder, HasVaapiHwAccel, HasCudaHwAccel, RenderNodeCount, VideoCodec.H264);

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

    /// <summary>H.265 与 H.264 都不能硬件编码时的合并原因：优先与驱动有关的原因（H.265 在前），ffmpeg 两种编码器都没有时换 ffmpeg。</summary>
    public LinuxHardwareCodecProblem AnyEncoderProblem =>
        EncoderProblem.DriverRelated ? EncoderProblem
        : H264EncoderProblem.DriverRelated ? H264EncoderProblem
        : new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoAnyHardwareEncoder, DriverRelated: false);

    /// <summary>H.265 与 H.264 都不能硬件解码时的合并原因：优先与驱动有关的原因（H.265 在前），否则取 H.265 的。</summary>
    public LinuxHardwareCodecProblem AnyDecoderProblem =>
        DecoderProblem.DriverRelated ? DecoderProblem
        : H264DecoderProblem.DriverRelated ? H264DecoderProblem
        : DecoderProblem;
}

/// <summary>由探测结果得出 Linux 的屏幕共享能力、各项说明与页面顶部提示（纯函数）。</summary>
public static class LinuxCapabilities
{
    public static ScreenShareCapabilities Build(LinuxCapabilityInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var notices = new List<PlatformNotice>();
        string? shareBlock = null;

        void AddNotice(PlatformNotice notice)
        {
            if (!notices.Contains(notice)) notices.Add(notice);
        }

        void Block(string reason, PlatformNotice? notice)
        {
            shareBlock ??= reason;
            if (notice is not null) AddNotice(notice);
        }

        // 共享（采集 + H.265 / H.264 硬件编码）的前提，按用户最需要先处理的顺序
        if (!inputs.FfmpegFound)
        {
            Block(UnixDependencyHints.FfmpegMissing(isMacOS: false), UnixDependencyHints.FfmpegMissingNotice(isMacOS: false));
        }
        if (!inputs.IsLinux)
        {
            Block(LinuxHints.NotLinux, null);
        }
        else if (inputs.Session == LinuxDisplayServer.Wayland)
        {
            Block(LinuxHints.WaylandShort, LinuxHints.WaylandNotice);
        }
        else if (string.IsNullOrWhiteSpace(inputs.Display))
        {
            string message = LinuxHints.X11Unavailable(null);
            Block(message, new PlatformNotice(NoticeSeverity.Warning, LinuxHints.X11UnavailableTitle, message));
        }
        else if (inputs.X11 == LinuxX11Status.LibraryMissing)
        {
            Block(LinuxHints.X11LibrariesMissing, new PlatformNotice(NoticeSeverity.Warning, LinuxHints.X11LibrariesTitle, LinuxHints.X11LibrariesMissing));
        }
        else if (inputs.X11 == LinuxX11Status.ConnectFailed)
        {
            string message = LinuxHints.X11Unavailable(inputs.Display);
            Block(message, new PlatformNotice(NoticeSeverity.Warning, LinuxHints.X11UnavailableTitle, message));
        }
        if (inputs.FfmpegFound && !inputs.HasX11Grab)
        {
            Block(LinuxHints.X11GrabMissing, new PlatformNotice(NoticeSeverity.Warning, LinuxHints.X11GrabMissingTitle, LinuxHints.X11GrabMissing));
        }
        var encodeCodecs = inputs.EncodeCodecs;
        var decodeCodecs = inputs.DecodeCodecs;
        if (inputs.FfmpegFound && inputs.IsLinux && encodeCodecs.Count == 0)
        {
            // 只有硬件编码是唯一障碍时才提示装驱动（Wayland 等情况下装了驱动也不能共享）
            var problem = inputs.AnyEncoderProblem;
            bool onlyBlocker = shareBlock is null;
            Block(LinuxHints.EncoderMissingAny(problem), null);
            if (onlyBlocker && problem.DriverRelated) AddNotice(LinuxHints.HardwareDriverNotice);
        }

        bool canShare = shareBlock is null;

        // 被远控：能共享，且 X 服务器有 XTEST
        string? controlHint = !canShare ? shareBlock : !inputs.HasXTest ? LinuxHints.XTestMissing : null;

        // 系统声音：能共享，且有 PulseAudio / PipeWire 监听源
        string? audioHint = !canShare
            ? shareBlock
            : !inputs.HasPulseInput
                ? LinuxHints.PulseInputMissing
                : !inputs.PulseServerAvailable
                    ? UnixDependencyHints.LinuxSystemAudioUnavailable
                    : null;

        // 观看：只需要 ffmpeg 的 H.265 / H.264 硬件解码（Wayland 下同样可以观看）
        string? viewHint = null;
        if (!inputs.FfmpegFound)
        {
            viewHint = UnixDependencyHints.FfmpegMissing(isMacOS: false);
        }
        else if (!inputs.IsLinux)
        {
            viewHint = LinuxHints.NotLinux;
        }
        else if (decodeCodecs.Count == 0)
        {
            var problem = inputs.AnyDecoderProblem;
            viewHint = LinuxHints.DecoderMissing(problem);
            if (problem.DriverRelated) AddNotice(LinuxHints.HardwareDriverNotice);
        }

        // 只有 H.264 可用时说明会改用 H.264（画质略低于 H.265）；只能软件编解码时说明 CPU 占用较高
        if (canShare && inputs.FfmpegFound && inputs.IsLinux && encodeCodecs is [VideoCodec.H264])
        {
            AddNotice(inputs.EncodesH264InSoftware ? LinuxHints.SoftwareShareNotice : LinuxHints.H264ShareNotice);
        }
        if (viewHint is null && inputs.FfmpegFound && inputs.IsLinux && decodeCodecs is [VideoCodec.H264])
        {
            AddNotice(inputs.DecodesH264InSoftware ? LinuxHints.SoftwareViewNotice : LinuxHints.H264ViewNotice);
        }

        if (canShare)
        {
            notices.Add(LinuxHints.WindowRegionCaptureNotice);
        }

        return new ScreenShareCapabilities
        {
            CanShareScreen = canShare,
            CanShareWindow = canShare,
            CanShareAudio = audioHint is null,
            CanBeControlled = controlHint is null,
            CanView = viewHint is null,
            ScreenShareHint = shareBlock,
            WindowShareHint = shareBlock,
            AudioHint = audioHint,
            RemoteControlHint = controlHint,
            ViewHint = viewHint,
            Notices = notices,
            EncodeCodecs = canShare ? encodeCodecs : [],
            DecodeCodecs = viewHint is null ? decodeCodecs : [],
            SoftwareEncodeCodecs = canShare && inputs.EncodesH264InSoftware ? [VideoCodec.H264] : [],
            SoftwareDecodeCodecs = viewHint is null && inputs.DecodesH264InSoftware ? [VideoCodec.H264] : []
        };
    }
}
