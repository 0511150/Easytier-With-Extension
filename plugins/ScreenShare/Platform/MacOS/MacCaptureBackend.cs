// ============================================================================================
// macOS 采集后端（ffmpeg avfoundation）：
//   - 屏幕：-f avfoundation -capture_cursor 0 -pixel_format nv12 -framerate N -i "<设备>:none"（MacAvFoundation，画面不含光标，
//     光标由 MacCursorSource 单独采样）。设备序号每次开始采集时重新列举（插拔摄像头会改变屏幕的序号），列举失败时用设备名
//     “Capture screen N”；N 为目标显示器在 CGGetActiveDisplayList 中的位置。SourceWidth / SourceHeight 为该屏当前显示模式的
//     像素尺寸（Retina 为点数 × 2），与 avfoundation 输出的画面一致。
//   - 程序窗口：首版不支持（界面只提供“屏幕”），返回中文原因。
//   - 未授予屏幕录制（macOS 15 起为“屏幕与系统录音”）权限：返回 MacHints.ScreenRecordingPermission
//     （并在本进程第一次遇到时请求授权，弹出系统授权框）。
//   - 编码只用 H.265 硬件：hevc_videotoolbox（-realtime 1、-allow_sw 0 禁止退回软件编码，B 帧由 FfmpegArgs.BuildEncode 统一关闭）。
//     后台试编码（MacMediaDevices）失败时不给编码器，FfmpegVideoStreamer 随即以“本机没有可用的 H.265 硬件编码器…”加原因结束共享。
//   - avfoundation 只在画面变化时出帧（静止画面可以长时间没有新帧），所以 StallTimeout 设为不限，
//     编码器故障只靠进程退出与启动超时判断，避免把正常的静止画面误判为“编码器卡死”；新观众 / pli 需要关键帧而画面静止时，
//     由 FfmpegVideoStreamer 在 1 秒内没有新帧后重启编码子进程产生 IDR。
// 所有方法不抛异常；GetTargetBounds / IsTargetClosed 只调用 CoreGraphics（微秒级），CreateCaptureInput 会运行一次
// ffmpeg 列举设备（通常 0.2~0.5 秒，最多 3 秒）。
// ============================================================================================

using ScreenShare.Media;
using ScreenShare.Platform.Unix;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.MacOS;

/// <summary>macOS ffmpeg（avfoundation）采集参数。</summary>
public sealed class MacCaptureBackend : IFfmpegCaptureBackend
{
    /// <summary>静止画面不出帧：不按“多久没有新帧”判定编码器卡死。</summary>
    public static readonly TimeSpan ScreenStallTimeout = TimeSpan.MaxValue;

    public FfmpegCaptureInputResult CreateCaptureInput(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg)
    {
        try
        {
            if (target.IsWindow) return FfmpegCaptureInputResult.Failure(MacHints.WindowShareUnsupported);
            if (!OperatingSystem.IsMacOS()) return FfmpegCaptureInputResult.Failure(MacHints.NotMacOS);
            if (!MacNative.IsAvailable) return FfmpegCaptureInputResult.Failure(MacHints.FrameworkUnavailable(MacNative.LoadError));
            if (MacPermissions.HasScreenRecordingAccess() == false)
            {
                MacPermissions.RequestScreenRecordingAccessOnce();
                return FfmpegCaptureInputResult.Failure(MacHints.ScreenRecordingPermission);
            }
            if (ffmpeg is null || !ffmpeg.HasInputDevice(MacAvFoundation.FormatName))
            {
                return FfmpegCaptureInputResult.Failure(MacHints.AvFoundationMissing);
            }

            var displays = MacDisplays.Enumerate();
            if (displays.Count == 0) return FfmpegCaptureInputResult.Failure(MacHints.NoMonitor);
            var display = MacDisplays.Resolve(displays, target.MonitorId, target.MonitorDevice);
            if (display is null) return FfmpegCaptureInputResult.Failure(MacHints.MonitorDisconnected);

            var devices = MacAvFoundationDevices.Query(ffmpeg.Path, TimeSpan.Zero);
            return FfmpegCaptureInputResult.Success(BuildInput(display, devices, fps));
        }
        catch (Exception ex)
        {
            return FfmpegCaptureInputResult.Failure(Tr($"无法开始采集：{ex.Message}", $"Can't start capture: {ex.Message}"));
        }
    }

    /// <summary>
    /// 采集输入（纯函数）：设备列表里有该屏时用序号，否则用设备名；源尺寸为显示模式像素尺寸，不需要前置滤镜。
    /// </summary>
    public static FfmpegCaptureInput BuildInput(MacDisplayInfo display, AvFoundationDeviceList? devices, int fps)
    {
        var rect = MacDisplays.PixelBounds(display);
        string spec = MacAvFoundation.ScreenDeviceSpec(devices, display.ScreenIndex);
        return new FfmpegCaptureInput(
            MacAvFoundation.BuildScreenCaptureInput(spec, fps),
            Math.Max(2, rect.Width),
            Math.Max(2, rect.Height),
            InputFilter: null,
            StallTimeout: ScreenStallTimeout);
    }

    public ScreenRect? GetTargetBounds(VideoCaptureTarget target)
    {
        try
        {
            if (target.IsWindow) return null;
            var display = MacDisplays.Resolve(MacDisplays.Enumerate(), target.MonitorId, target.MonitorDevice);
            return display is null ? null : MacDisplays.PixelBounds(display);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只支持屏幕采集，屏幕不会“关闭”（显示器断开时 CreateCaptureInput 会给出原因）。</summary>
    public bool IsTargetClosed(VideoCaptureTarget target) => false;

    /// <summary>H.265 硬件编码器：hevc_videotoolbox（后台试编码失败时为空，见 <see cref="MacMediaDevices.GetHardwareEncoders"/>）。</summary>
    public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => MacMediaDevices.GetHardwareEncoders(ffmpeg);

    /// <summary>指定格式的硬件编码器：hevc_videotoolbox / h264_videotoolbox。</summary>
    public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg, VideoCodec codec) => MacMediaDevices.GetHardwareEncoders(ffmpeg, codec);

    /// <summary>没有可用编码器时的原因：ffmpeg 没有 hevc_videotoolbox → 重装 ffmpeg；否则本机不支持 H.265 硬件编码。</summary>
    public string? DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg) => DescribeMissingHardwareEncoder(ffmpeg, VideoCodec.Hevc);

    /// <summary>指定格式没有可用编码器时的原因。</summary>
    public string? DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg, VideoCodec codec)
    {
        try
        {
            return MacMediaDevices.DescribeMissingHardwareEncoder(ffmpeg, codec);
        }
        catch
        {
            return null;
        }
    }
}
