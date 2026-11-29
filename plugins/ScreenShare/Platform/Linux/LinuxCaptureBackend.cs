// ============================================================================================
// Linux（X11）采集后端：ffmpeg x11grab 抓取根窗口上的区域。
//   - 屏幕：XRandR 显示器几何（target.MonitorId 失效时按 MonitorDevice 重新匹配，再不行用主屏），
//     -f x11grab -framerate F -draw_mouse 0 -video_size WxH -i $DISPLAY+X,Y。画面不含光标，光标由 LinuxCursorSource 单独采样。
//   - 程序窗口：抓取窗口（含标题栏）所在的区域；窗口不可见时换成同尺寸的黑色占位画面，移动后按新位置重启。
//     不用 -window_id 的原因见 LinuxCapturePlan.cs 顶部说明。
//   - Wayland / 无 DISPLAY / ffmpeg 没有 x11grab：返回中文原因（界面直接显示）。
//   - 所有 Xlib 调用都在 X11Worker.Capture 的专用线程与连接上执行并带超时，X 服务器无响应时不会卡住采集循环。
//   - H.265 硬件编码器由 LinuxMediaDevices 在后台实测后给出（VAAPI → NVENC → QSV）；都不可用时
//     DescribeMissingHardwareEncoder 补充原因（ffmpeg 没有编译硬件编码器、找不到渲染节点、驱动不可用）。
// 约束：所有方法不抛异常；Windows 上（单元测试）构造与调用都安全，只返回“不支持”。
// ============================================================================================

using System.Runtime.Versioning;
using ScreenShare.Media;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.Linux;

/// <summary>Linux（X11）ffmpeg 采集参数。</summary>
public sealed class LinuxCaptureBackend : IFfmpegCaptureBackend
{
    /// <summary>开始采集时查询 X 服务器的超时。</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(2);

    /// <summary>采集循环里轮询（窗口是否关闭、目标几何）的超时：X 服务器无响应时维持现状。</summary>
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(300);

    private readonly LinuxCaptureState _state;

    public LinuxCaptureBackend()
        : this(new LinuxCaptureState())
    {
    }

    public LinuxCaptureBackend(LinuxCaptureState state)
    {
        _state = state;
    }

    /// <summary>与远控注入共享的采集状态。</summary>
    public LinuxCaptureState State => _state;

    public FfmpegCaptureInputResult CreateCaptureInput(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg)
    {
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                return FfmpegCaptureInputResult.Failure(LinuxHints.NotLinux);
            }
            if (LinuxSession.Current == LinuxDisplayServer.Wayland)
            {
                return FfmpegCaptureInputResult.Failure(LinuxHints.WaylandShort);
            }
            if (LinuxSession.DisplayVariable is not { } display)
            {
                return FfmpegCaptureInputResult.Failure(LinuxHints.X11Unavailable(null));
            }
            if (!ffmpeg.HasInputDevice("x11grab"))
            {
                return FfmpegCaptureInputResult.Failure(LinuxHints.X11GrabMissing);
            }

            var plan = PlanCapture(target, fps, ffmpeg, display);
            if (plan.HasInput)
            {
                _state.SetActive(new LinuxActiveCapture(target, plan.Region, plan.SourceWidth, plan.SourceHeight));
            }
            return plan.ToResult();
        }
        catch
        {
            return FfmpegCaptureInputResult.Failure(LinuxHints.DisplayNotResponding);
        }
    }

    public ScreenRect? GetTargetBounds(VideoCaptureTarget target)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !LinuxSession.CanUseX11)
            {
                return null;
            }
            return QueryReportedBounds(target);
        }
        catch
        {
            // 意外错误时维持现状（返回 null 会被当作窗口已关闭）
            return _state.ActiveFor(target)?.Region ?? new ScreenRect(0, 0, 0, 0);
        }
    }

    public bool IsTargetClosed(VideoCaptureTarget target)
    {
        if (!target.IsWindow) return false;
        if (target.WindowId <= 0) return true;
        try
        {
            return OperatingSystem.IsLinux() && LinuxSession.CanUseX11 && IsWindowGone(target.WindowId);
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => GetHardwareEncoders(ffmpeg, VideoCodec.Hevc);

    public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg, VideoCodec codec)
    {
        try
        {
            return OperatingSystem.IsLinux() ? LinuxMediaDevices.GetHardwareEncoders(ffmpeg, codec) : [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>所有 H.265 硬件编码器都不可用时补充的原因（接在“本机没有可用的 H.265 硬件编码器…”之后）。</summary>
    public string? DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg) => DescribeMissingHardwareEncoder(ffmpeg, VideoCodec.Hevc);

    /// <summary>指定格式的硬件编码器都不可用时补充的原因。</summary>
    public string? DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg, VideoCodec codec)
    {
        try
        {
            return OperatingSystem.IsLinux() ? LinuxMediaDevices.DescribeMissingHardwareEncoder(ffmpeg, codec) : null;
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("linux")]
    private LinuxCapturePlan PlanCapture(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg, string display)
    {
        if (target.IsWindow)
        {
            if (target.WindowId <= 0) return LinuxCapturePlan.Closed;
            var window = (nuint)target.WindowId;
            if (!X11Worker.Capture.TryInvoke(c => X11Desktop.QueryWindow(c, window), StartTimeout, out var state))
            {
                return LinuxCapturePlan.Fail(ConnectionFailure(display));
            }
            (int, int)? previous = _state.ActiveFor(target) is { } active ? (active.SourceWidth, active.SourceHeight) : null;
            return LinuxCapturePlanner.PlanWindow(state, previous, display, fps, ffmpeg.HasInputDevice("lavfi"));
        }

        if (!X11Worker.Capture.TryInvoke(X11Desktop.QueryScreens, StartTimeout, out var screens))
        {
            return LinuxCapturePlan.Fail(ConnectionFailure(display));
        }
        return LinuxCapturePlanner.PlanScreen(screens.Monitors, target.MonitorId, target.MonitorDevice, screens.RootWidth, screens.RootHeight, display, fps);
    }

    /// <summary>
    /// 报告给 FfmpegVideoStreamer 的目标矩形（它只在尺寸变化时重启采集，规则见 <see cref="LinuxGeometry.ReportedBounds"/>）：
    /// 窗口已关闭返回 null；X 服务器暂时无响应时维持当前采集区域，既不重启也不判定为关闭。
    /// </summary>
    [SupportedOSPlatform("linux")]
    private ScreenRect? QueryReportedBounds(VideoCaptureTarget target)
    {
        var capturing = _state.ActiveFor(target)?.Region;
        var unchanged = capturing ?? new ScreenRect(0, 0, 0, 0);

        if (target.IsWindow)
        {
            if (target.WindowId <= 0) return null;
            var window = (nuint)target.WindowId;
            if (!X11Worker.Capture.TryInvoke(c => X11Desktop.QueryWindow(c, window), PollTimeout, out var state))
            {
                return unchanged;
            }
            if (!state.Exists) return null;
            return LinuxGeometry.ReportedBounds(capturing, state.IsCapturable ? state.Region : null, _state.Pointer.IsPointerHeld);
        }

        if (!X11Worker.Capture.TryInvoke(X11Desktop.QueryScreens, PollTimeout, out var screens))
        {
            return unchanged;
        }
        var region = LinuxCapturePlanner.MonitorRegion(screens.Monitors, target.MonitorId, target.MonitorDevice, screens.RootWidth, screens.RootHeight);
        return LinuxGeometry.ReportedBounds(capturing, region, holdPosition: false);
    }

    /// <summary>窗口确实已销毁（查询成功且窗口不存在）；X 服务器无响应时不算关闭。</summary>
    [SupportedOSPlatform("linux")]
    private static bool IsWindowGone(long windowId)
    {
        var window = (nuint)windowId;
        return X11Worker.Capture.TryInvoke(c => X11Desktop.WindowExists(c, window), PollTimeout, out bool exists) && !exists;
    }

    [SupportedOSPlatform("linux")]
    private static string ConnectionFailure(string display) =>
        X11Native.EnsureLoaded() ? LinuxHints.X11Unavailable(display) : LinuxHints.X11LibrariesMissing;
}
