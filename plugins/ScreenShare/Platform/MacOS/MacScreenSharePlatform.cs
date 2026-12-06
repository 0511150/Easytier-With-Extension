// ============================================================================================
// macOS 平台实现：avfoundation 采集（画面不含光标）、ffmpeg H.265 / H.264 硬件编解码（VideoToolbox，基类 FfmpegScreenSharePlatform）、
// CGEventPost 注入、光标采样（MacCursorSource：CGEvent 位置 + NSCursor 形状）、shared_memory 观看。
//   - GetCapabilities（后台线程）：Toolchain.Refresh() → 后台硬件实测（MacMediaDevices，按 ffmpeg 缓存，重新实测失败的一项）
//     → 收集探测结果（MacCapabilityInputs）→ MacCapabilities.Build（纯函数）。分别判断：
//       · 能否共享：ffmpeg（avfoundation）、H.265 硬件编码（hevc_videotoolbox，-allow_sw 0，试编码确认）、CoreGraphics、显示器、
//         屏幕录制（macOS 15 起为“屏幕与系统录音”）权限；
//       · 能否观看：H.265 硬件解码（ffmpeg 的 videotoolbox 与 hevc 解码器、VTIsHardwareDecodeSupported('hvc1')、
//         强制硬件帧试解码），不需要任何权限；
//       · 程序窗口：首版不支持（界面只提供“屏幕”）；
//       · 系统声音：macOS 没有系统回环，只有装了 BlackHole 等虚拟声卡时才可用（否则提示安装）；
//       · 被远控：能共享屏幕且有“辅助功能”权限。
//     能力检测最多等待 CapabilityProbeWait；实测还没结束时暂按静态条件判断，开始共享 / 观看时再以实测为准。
//     未授予屏幕录制权限时，从第二次探测起（插件启动时探测一次，之后每次进入页面探测）调用一次
//     CGRequestScreenCaptureAccess：弹出系统授权框并把程序加入系统设置的列表，避免一启动程序就弹框。
//   - 声音采集：MacMediaDevices（BlackHole 等回环设备的 avfoundation 输入）；
//     声音播放：ffmpeg -f audiotoolbox，失败时回退 ffplay -nodisp（MacOpusAudioPlayer 在候选命令间切换）。
// 约束：
//   - 本文件在 net10.0 与 net10.0-windows 两个目标都会编译；构造函数不调用任何系统框架（测试会在 Windows 上直接构造）。
//     调用 macOS 专属 API 的代码标 [SupportedOSPlatform("macos")] 并只在 OperatingSystem.IsMacOS() 下调用。
//   - GUI 程序不继承 shell PATH：ffmpeg 已由 FfmpegLocator 额外查找 /opt/homebrew/bin 与 /usr/local/bin。
//   - 所有方法不得抛异常；界面文字用中文。
// ============================================================================================

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ScreenShare.Media;
using ScreenShare.Platform.Unix;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.MacOS;

/// <summary>macOS 屏幕共享：avfoundation 采集、ffmpeg（VideoToolbox）H.265 / H.264 硬件编解码、CGEventPost 注入、光标采样、shared_memory 观看。</summary>
public sealed class MacScreenSharePlatform : FfmpegScreenSharePlatform
{
    /// <summary>能力检测等待硬件实测结果的上限（从开始检测算起；实测通常一两秒内完成）。</summary>
    public static readonly TimeSpan CapabilityProbeWait = TimeSpan.FromSeconds(4);

    private int _probeCount;

    public MacScreenSharePlatform()
        : this(FfmpegToolchain.Shared)
    {
    }

    public MacScreenSharePlatform(FfmpegToolchain toolchain)
        : base(toolchain)
    {
        Sources = new MacScreenSourceProvider(toolchain);
        InputInjector = new MacRemoteInputInjector();
        CaptureBackend = new MacCaptureBackend();
        CursorSource = new MacCursorSource();
    }

    public override string DisplayName => "macOS";

    public override IScreenSourceProvider Sources { get; }

    public override IRemoteInputInjector InputInjector { get; }

    /// <summary>光标采样：位置按采集显示器换算（与远控注入同一坐标系），形状取自 NSCursor.currentSystemCursor。</summary>
    public override ICursorSource CursorSource { get; }

    protected override IFfmpegCaptureBackend CaptureBackend { get; }

    public override ScreenShareCapabilities GetCapabilities()
    {
        try
        {
            long started = Stopwatch.GetTimestamp();
            bool pageOpened = Interlocked.Increment(ref _probeCount) >= 2;
            var ffmpeg = Toolchain.Refresh();
            var inputs = CollectInputs(ffmpeg);
            if (OperatingSystem.IsMacOS())
            {
                inputs = CollectMacInputs(inputs, ffmpeg, started);
                if (pageOpened && inputs.ScreenRecording == false)
                {
                    MacPermissions.RequestScreenRecordingAccessOnce();
                }
            }
            return MacCapabilities.Build(inputs);
        }
        catch (Exception ex)
        {
            return ScreenShareCapabilities.Unsupported(Tr("屏幕共享不可用", "Screen Share unavailable"), Tr($"检测系统能力失败：{ex.Message}", $"Failed to detect system capabilities: {ex.Message}"));
        }
    }

    /// <summary>与系统无关的探测结果（ffmpeg 组件）。非 macOS（测试）只填这些项，硬件实测按失败处理，不调用任何系统框架。</summary>
    private static MacCapabilityInputs CollectInputs(FfmpegInfo? ffmpeg) => new()
    {
        IsMacOS = OperatingSystem.IsMacOS(),
        IsArm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64,
        FfmpegFound = ffmpeg is not null,
        HasAvFoundation = ffmpeg?.HasInputDevice(MacAvFoundation.FormatName) == true,
        HasHevcVideoToolboxEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.VideoToolbox.Name) == true,
        HasHevcDecoder = ffmpeg?.HasDecoder("hevc") == true,
        HasH264VideoToolboxEncoder = ffmpeg?.HasEncoder(FfmpegEncoderProfiles.H264VideoToolbox.Name) == true,
        HasH264Decoder = ffmpeg?.HasDecoder("h264") == true,
        HasSoftwareH264Encoder = ffmpeg is not null && FfmpegEncoderProfiles.SoftwareH264Available(ffmpeg).Count > 0,
        HasVideoToolboxHwAccel = ffmpeg?.HasHwAccel("videotoolbox") == true,
        EncoderProbe = MacProbeState.Failed,
        DecoderProbe = MacProbeState.Failed,
        H264EncoderProbe = MacProbeState.Failed,
        H264DecoderProbe = MacProbeState.Failed
    };

    /// <summary>macOS 上的探测：系统框架、显示器、权限、回环声卡与后台硬件实测（会运行 ffmpeg，耗时数百毫秒到数秒）。</summary>
    [SupportedOSPlatform("macos")]
    private static MacCapabilityInputs CollectMacInputs(MacCapabilityInputs inputs, FfmpegInfo? ffmpeg, long started)
    {
        // 先在后台开始硬件实测（按 ffmpeg 缓存，失败的一项重新测），与下面的检测同时进行
        var probe = ffmpeg is not null ? MacMediaDevices.StartHardwareProbe(ffmpeg, retryFailed: true) : null;

        bool native = MacNative.IsAvailable;
        inputs = inputs with
        {
            NativeAvailable = native,
            NativeError = native ? null : MacNative.LoadError,
            DisplayCount = native ? MacDisplays.ToMonitorList(MacDisplays.Enumerate()).Count : 0,
            ScreenRecording = MacPermissions.HasScreenRecordingAccess(),
            Accessibility = MacPermissions.HasAccessibilityAccess(),
            HevcHardwareDecode = MacMediaDevices.HevcHardwareDecodeSupported,
            H264HardwareDecode = MacMediaDevices.H264HardwareDecodeSupported,
            // 每次探测都重新列举，用户装好 BlackHole 后重新进入页面即可生效
            LoopbackAudioDevice = ffmpeg is null ? null : MacMediaDevices.FindLoopbackAudioDevice(ffmpeg, TimeSpan.Zero)?.Name
        };

        if (probe is null) return inputs;
        probe.Wait(CapabilityProbeWait - Stopwatch.GetElapsedTime(started));
        return inputs with
        {
            EncoderProbe = probe.EncoderState,
            DecoderProbe = probe.DecoderState,
            H264EncoderProbe = probe.EncoderStateOf(VideoCodec.H264),
            H264DecoderProbe = probe.DecoderStateOf(VideoCodec.H264)
        };
    }

    /// <summary>ffmpeg audiotoolbox → ffplay 依次尝试；都没有时不播放。</summary>
    public override IAudioPlayer CreateAudioPlayer()
    {
        try
        {
            var ffmpeg = Toolchain.Get();
            if (ffmpeg is null) return new NullAudioPlayer();
            var commands = MacMediaDevices.BuildPlaybackCommands(ffmpeg, MacMediaDevices.FindFfplay(ffmpeg.Path));
            return commands.Count > 0 ? new MacOpusAudioPlayer(commands) : new NullAudioPlayer();
        }
        catch
        {
            return new NullAudioPlayer();
        }
    }

    protected override IReadOnlyList<string>? GetAudioCaptureInputArgs(FfmpegInfo ffmpeg) => MacMediaDevices.GetAudioCaptureInputArgs(ffmpeg);

    protected override IReadOnlyList<string>? GetAudioPlaybackOutputArgs(FfmpegInfo ffmpeg) => MacMediaDevices.GetAudioPlaybackOutputArgs(ffmpeg);

    /// <summary>
    /// H.265 硬件解码方式（VideoToolbox，强制硬件帧，实测确认）；不能硬解时返回 <see cref="FfmpegDecoderOptions.None"/>，
    /// 观看端随即提示“本机不支持 H.265 硬件解码，无法观看。”。
    /// </summary>
    protected override FfmpegDecoderOptions GetDecoderOptions(FfmpegInfo ffmpeg) => MacMediaDevices.GetDecoderOptions(ffmpeg);
}
