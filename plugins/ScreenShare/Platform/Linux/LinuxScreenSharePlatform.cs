// ============================================================================================
// Linux 平台实现：x11grab 采集（LinuxCaptureBackend，画面不含光标）、ffmpeg H.265 硬件编解码（基类 FfmpegScreenSharePlatform）、
// XTest 注入、XFixes 光标采样（LinuxCursorSource）、PulseAudio / PipeWire 声音（LinuxMediaDevices）、shared_memory 观看。
//   - GetCapabilities：ffmpeg、会话类型（Wayland 降级：不能共享与被远控，观看不受影响）、libX11 / X 服务器连接、XTEST、
//     PulseAudio 逐项检测，并分别判断能否共享（H.265 硬件编码：VAAPI / NVENC / QSV）与能否观看（H.265 硬件解码：VAAPI / CUDA），
//     规则见 LinuxCapabilities.Build（纯函数）。
//     硬件编解码在后台实测（按 ffmpeg 缓存，解码与编码并行，每次检测能力时重新实测失败的一项）；能力检测最多等待 CapabilityProbeWait，
//     还没测完时暂按 ffmpeg 编译进来的候选判断，开始共享 / 观看时再以实测为准，下次进入页面时按实测结果刷新。
//   - 构造函数不调用任何 X11 / 系统库（单元测试会在 Windows 上直接构造本类）。
// 约束：调用 Linux 专属 API 的代码标 [SupportedOSPlatform("linux")] 并只在 OperatingSystem.IsLinux() 下调用；所有方法不抛异常。
// ============================================================================================

using System.Diagnostics;
using System.Runtime.Versioning;
using ScreenShare.Media;
using ScreenShare.Platform.Unix;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Linux;

/// <summary>Linux（X11）屏幕共享：x11grab 采集、ffmpeg H.265 / H.264 硬件编解码、XTest 注入、XFixes 光标、PulseAudio / PipeWire 声音、shared_memory 观看。</summary>
public sealed class LinuxScreenSharePlatform : FfmpegScreenSharePlatform
{
    /// <summary>检测 X 服务器连接的超时。</summary>
    private static readonly TimeSpan X11ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>能力检测等待硬件实测结果的上限（从开始检测算起；实测通常一两秒内完成）。</summary>
    public static readonly TimeSpan CapabilityProbeWait = TimeSpan.FromSeconds(4);

    public LinuxScreenSharePlatform()
        : this(FfmpegToolchain.Shared)
    {
    }

    public LinuxScreenSharePlatform(FfmpegToolchain toolchain)
        : base(toolchain)
    {
        var state = new LinuxCaptureState();
        Sources = new LinuxScreenSourceProvider(toolchain);
        InputInjector = new LinuxRemoteInputInjector(state);
        CaptureBackend = new LinuxCaptureBackend(state);
        CursorSource = new LinuxCursorSource(state);
    }

    public override string DisplayName => "Linux";

    public override IScreenSourceProvider Sources { get; }

    public override IRemoteInputInjector InputInjector { get; }

    /// <summary>XFixes 光标采样：坐标与远控注入同样按当前采集区域换算；Wayland 或 X 服务器没有 XFixes 时取不到（返回 null）。</summary>
    public override ICursorSource CursorSource { get; }

    protected override IFfmpegCaptureBackend CaptureBackend { get; }

    public override ScreenShareCapabilities GetCapabilities()
    {
        try
        {
            return LinuxCapabilities.Build(CollectInputs());
        }
        catch (Exception ex)
        {
            return ScreenShareCapabilities.Unsupported(Tr("屏幕共享不可用", "Screen Share unavailable"), Tr($"检测系统能力失败：{ex.Message}", $"Failed to detect system capabilities: {ex.Message}"));
        }
    }

    protected override IReadOnlyList<string>? GetAudioCaptureInputArgs(FfmpegInfo ffmpeg) =>
        OperatingSystem.IsLinux() ? LinuxMediaDevices.GetAudioCaptureInputArgs(ffmpeg) : null;

    protected override IReadOnlyList<string>? GetAudioPlaybackOutputArgs(FfmpegInfo ffmpeg) =>
        OperatingSystem.IsLinux() ? LinuxMediaDevices.GetAudioPlaybackOutputArgs(ffmpeg) : null;

    /// <summary>
    /// H.265 / H.264 硬件解码方式（实测确认的 VAAPI 渲染节点或 CUDA，强制硬件帧）；实测失败（或超时）返回 <see cref="FfmpegDecoderOptions.None"/>（观看端再为 H.264 补上软件解码），
    /// H.264 也不能软件解码时观看端提示无法观看。
    /// </summary>
    protected override FfmpegDecoderOptions GetDecoderOptions(FfmpegInfo ffmpeg) =>
        OperatingSystem.IsLinux() ? LinuxMediaDevices.GetDecoderOptions(ffmpeg) : FfmpegDecoderOptions.None;

    /// <summary>收集能力判断所需的探测结果（会运行 ffmpeg / pactl、连接 X 服务器、等待硬件实测，耗时数百毫秒到数秒）。</summary>
    private LinuxCapabilityInputs CollectInputs()
    {
        long started = Stopwatch.GetTimestamp();
        var ffmpeg = Toolchain.Refresh();
        var inputs = new LinuxCapabilityInputs
        {
            IsLinux = OperatingSystem.IsLinux(),
            FfmpegFound = ffmpeg is not null,
            HasX11Grab = ffmpeg?.HasInputDevice("x11grab") == true,
            HasHevcVaapiEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.Vaapi().Name) == true,
            HasHevcNvencEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.Nvenc.Name) == true,
            HasHevcQsvEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.Qsv.Name) == true,
            HasHevcDecoder = ffmpeg?.HasDecoder("hevc") == true,
            HasH264VaapiEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.H264Vaapi().Name) == true,
            HasH264NvencEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.H264Nvenc.Name) == true,
            HasH264QsvEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.H264Qsv.Name) == true,
            HasH264Decoder = ffmpeg?.HasDecoder("h264") == true,
            HasSoftwareH264Encoder = ffmpeg is not null && FfmpegEncoderProfiles.SoftwareH264Available(ffmpeg).Count > 0,
            HasVaapiHwAccel = ffmpeg?.HasHwAccel("vaapi") == true,
            HasCudaHwAccel = ffmpeg?.HasHwAccel("cuda") == true,
            HasPulseInput = ffmpeg?.HasInputDevice("pulse") == true,
            // 非 Linux（单元测试）不实测
            EncoderProbe = LinuxProbeState.Failed,
            DecoderProbe = LinuxProbeState.Failed,
            H264EncoderProbe = LinuxProbeState.Failed,
            H264DecoderProbe = LinuxProbeState.Failed,
            Session = LinuxSession.Current,
            Display = LinuxSession.DisplayVariable
        };
        return OperatingSystem.IsLinux() ? CollectLinuxInputs(inputs, ffmpeg, started) : inputs;
    }

    [SupportedOSPlatform("linux")]
    private static LinuxCapabilityInputs CollectLinuxInputs(LinuxCapabilityInputs inputs, FfmpegInfo? ffmpeg, long started)
    {
        // 先在后台开始硬件实测（按 ffmpeg 缓存，失败的一项重新测），与下面的 X11 / PulseAudio 检测同时进行
        var probe = ffmpeg is not null ? LinuxMediaDevices.StartHardwareProbe(ffmpeg, retryFailed: true) : null;
        int renderNodes = LinuxMediaDevices.FindRenderNodes().Count;

        var x11 = LinuxX11Status.NotChecked;
        bool hasXTest = false;
        if (LinuxSession.IsX11Usable(inputs.Session, inputs.Display))
        {
            if (!X11Native.EnsureLoaded())
            {
                x11 = LinuxX11Status.LibraryMissing;
            }
            else if (X11Worker.Sources.TryInvoke(c => c.HasXTest, X11ProbeTimeout, out bool xtest))
            {
                x11 = LinuxX11Status.Connected;
                hasXTest = xtest;
            }
            else
            {
                x11 = LinuxX11Status.ConnectFailed;
            }
        }

        bool pulseServer = inputs.HasPulseInput && LinuxMediaDevices.IsPulseServerAvailable();

        var encoderProbe = LinuxProbeState.Failed;
        var decoderProbe = LinuxProbeState.Failed;
        var h264EncoderProbe = LinuxProbeState.Failed;
        var h264DecoderProbe = LinuxProbeState.Failed;
        if (probe is not null)
        {
            probe.Wait(CapabilityProbeWait - Stopwatch.GetElapsedTime(started));
            encoderProbe = probe.EncoderState;
            decoderProbe = probe.DecoderState;
            h264EncoderProbe = probe.EncoderStateOf(VideoCodec.H264);
            h264DecoderProbe = probe.DecoderStateOf(VideoCodec.H264);
        }

        return inputs with
        {
            RenderNodeCount = renderNodes,
            EncoderProbe = encoderProbe,
            DecoderProbe = decoderProbe,
            H264EncoderProbe = h264EncoderProbe,
            H264DecoderProbe = h264DecoderProbe,
            X11 = x11,
            HasXTest = hasXTest,
            PulseServerAvailable = pulseServer
        };
    }
}
