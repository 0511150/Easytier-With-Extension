// ============================================================================================
// Linux 采集计划（纯函数）与采集端 / 远控端共享的状态。
//
// 为什么程序窗口按“屏幕区域”采集，而不用 x11grab 的 -window_id：
//   x11grab 的 window_id 模式在窗口最小化、切到其他工作区（窗口被取消映射），或没有合成器时窗口部分移出屏幕，
//   都会让 ffmpeg 读帧失败并退出；FfmpegVideoStreamer 会把这种退出当成编码器故障，把当前编码器记为失败并换下一个，
//   最小化几次之后就没有编码器可用、共享被迫结束。因此改为抓取窗口在根窗口上的区域（含标题栏，与 Windows 版的
//   DWMWA_EXTENDED_FRAME_BOUNDS 一致）：
//     - 窗口不可见（最小化、在其他工作区、完全移出屏幕）时换成同尺寸的黑色占位画面，恢复后再切回区域采集；
//     - 窗口移动后通过 GetTargetBounds 报告 0×0 促使管线按新位置重启（远端按住鼠标拖动时暂缓，松开后再跟随）。
//   代价是盖在窗口上面的其他窗口也会被采集到，能力描述里以提示说明。
// ============================================================================================

using ScreenShare.Platform.Unix;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Linux;

/// <summary>当前正在采集的内容：采集目标、根窗口上的区域（物理像素）与是否为黑色占位画面。</summary>
/// <param name="Target">FfmpegVideoStreamer 传入的采集目标（远控注入按同一目标查找区域）。</param>
/// <param name="Region">x11grab 抓取的根窗口区域；占位画面时为 0×0。</param>
/// <param name="SourceWidth">送入编码器的画面宽（区域宽或占位画面宽）。</param>
/// <param name="SourceHeight">送入编码器的画面高。</param>
public sealed record LinuxActiveCapture(VideoCaptureTarget Target, ScreenRect Region, int SourceWidth, int SourceHeight)
{
    /// <summary>窗口暂时不可见，正在输出黑色占位画面。</summary>
    public bool IsPlaceholder => Region.Width <= 0 || Region.Height <= 0;
}

/// <summary>
/// 采集后端与远控注入共享的状态（线程安全）：当前采集的区域（远控坐标按它换算，保证与观众看到的画面一致）
/// 与远端是否按住鼠标键（拖动中暂缓“跟随窗口位置”的重启）。
/// </summary>
public sealed class LinuxCaptureState
{
    private readonly object _lock = new();
    private LinuxActiveCapture? _active;

    /// <summary>远端鼠标键状态。</summary>
    public LinuxRemoteInputState Pointer { get; } = new();

    /// <summary>当前采集；还没有开始采集时为 null。</summary>
    public LinuxActiveCapture? Active
    {
        get
        {
            lock (_lock)
            {
                return _active;
            }
        }
    }

    public void SetActive(LinuxActiveCapture capture)
    {
        lock (_lock)
        {
            _active = capture;
        }
    }

    /// <summary>与 <paramref name="target"/> 对应的当前采集；目标不同（如切换了共享对象）时为 null。</summary>
    public LinuxActiveCapture? ActiveFor(VideoCaptureTarget target)
    {
        var active = Active;
        return active is not null && active.Target == target ? active : null;
    }
}

public enum LinuxCapturePlanKind
{
    /// <summary>x11grab 抓取根窗口上的一块区域（显示器或窗口所在位置）。</summary>
    Region,

    /// <summary>窗口暂时不可见：黑色占位画面。</summary>
    Placeholder,

    /// <summary>窗口已关闭。</summary>
    Closed,

    /// <summary>无法采集，<see cref="LinuxCapturePlan.Error"/> 为原因。</summary>
    Failure
}

/// <summary>一次采集的计划：ffmpeg 输入参数、抓取区域与送入编码器的画面尺寸。</summary>
public sealed record LinuxCapturePlan(
    LinuxCapturePlanKind Kind,
    IReadOnlyList<string> InputArgs,
    ScreenRect Region,
    int SourceWidth,
    int SourceHeight,
    string? Error = null)
{
    public static LinuxCapturePlan Closed { get; } = new(LinuxCapturePlanKind.Closed, [], default, 0, 0);

    public static LinuxCapturePlan Fail(string error) => new(LinuxCapturePlanKind.Failure, [], default, 0, 0, error);

    /// <summary>有画面输出（区域或占位画面）。</summary>
    public bool HasInput => Kind is LinuxCapturePlanKind.Region or LinuxCapturePlanKind.Placeholder;

    /// <summary>转换为采集后端的返回值。</summary>
    public FfmpegCaptureInputResult ToResult() => Kind switch
    {
        LinuxCapturePlanKind.Region or LinuxCapturePlanKind.Placeholder =>
            FfmpegCaptureInputResult.Success(new FfmpegCaptureInput(InputArgs, SourceWidth, SourceHeight)),
        LinuxCapturePlanKind.Closed => FfmpegCaptureInputResult.Closed,
        _ => FfmpegCaptureInputResult.Failure(Error ?? Tr("无法开始采集。", "Can't start capture."))
    };
}

/// <summary>由显示器 / 窗口的当前状态生成采集计划（纯函数，任何系统上都能测试）。</summary>
public static class LinuxCapturePlanner
{
    /// <summary>没有任何尺寸信息时占位画面的尺寸。</summary>
    public const int DefaultPlaceholderWidth = 1280;
    public const int DefaultPlaceholderHeight = 720;

    /// <summary>
    /// 屏幕：按标识 → 设备名 → 主屏的顺序找到显示器（<see cref="LinuxGeometry.ResolveMonitor"/>），抓取它在根窗口上的区域：
    /// <c>-f x11grab -framerate F -draw_mouse 0 -video_size WxH -i DISPLAY+X,Y</c>（画面不含光标）。
    /// </summary>
    public static LinuxCapturePlan PlanScreen(
        IReadOnlyList<CapturableMonitorInfo> monitors, long monitorId, string? monitorDevice, int rootWidth, int rootHeight, string display, int fps)
    {
        if (MonitorRegion(monitors, monitorId, monitorDevice, rootWidth, rootHeight) is not { } region)
        {
            return LinuxCapturePlan.Fail(LinuxHints.NoMonitor);
        }
        return new LinuxCapturePlan(LinuxCapturePlanKind.Region, X11GrabArgs.Region(display, region, fps), region, region.Width, region.Height);
    }

    /// <summary>采集目标对应的显示器在根窗口上的区域（裁到根窗口内）；找不到时为 null。</summary>
    public static ScreenRect? MonitorRegion(IReadOnlyList<CapturableMonitorInfo> monitors, long monitorId, string? monitorDevice, int rootWidth, int rootHeight)
    {
        var monitor = LinuxGeometry.ResolveMonitor(monitors, monitorId, monitorDevice);
        if (monitor is null) return null;
        var rect = LinuxGeometry.ToRect(monitor);
        // 根窗口尺寸未知（0）时不裁剪
        return rootWidth > 0 && rootHeight > 0 ? LinuxGeometry.ClipToRoot(rect, rootWidth, rootHeight) : rect is { Width: > 0, Height: > 0 } ? rect : null;
    }

    /// <summary>
    /// 程序窗口：已关闭 → <see cref="LinuxCapturePlanKind.Closed"/>；可见 → 抓取窗口区域；
    /// 暂时不可见 → 黑色占位画面，尺寸沿用上次采集的画面尺寸（避免观众端来回切换分辨率），没有时用窗口矩形尺寸。
    /// ffmpeg 没有 lavfi（无法生成占位画面）时只能报告窗口不可见。
    /// </summary>
    /// <param name="previousSize">同一窗口上次送入编码器的画面尺寸；没有时为 null。</param>
    public static LinuxCapturePlan PlanWindow(LinuxWindowState state, (int Width, int Height)? previousSize, string display, int fps, bool hasLavfi)
    {
        if (!state.Exists) return LinuxCapturePlan.Closed;
        if (state.IsCapturable && state.Region is { } region)
        {
            return new LinuxCapturePlan(LinuxCapturePlanKind.Region, X11GrabArgs.Region(display, region, fps), region, region.Width, region.Height);
        }

        if (!hasLavfi) return LinuxCapturePlan.Fail(LinuxHints.WindowHidden);
        var (width, height) = PlaceholderSize(state, previousSize);
        return new LinuxCapturePlan(LinuxCapturePlanKind.Placeholder, X11GrabArgs.Placeholder(width, height, fps), default, width, height);
    }

    /// <summary>占位画面尺寸：上次画面 → 窗口矩形（含边框）→ 客户区 → 1280×720。</summary>
    public static (int Width, int Height) PlaceholderSize(LinuxWindowState state, (int Width, int Height)? previousSize)
    {
        if (previousSize is { Width: >= 2, Height: >= 2 } previous) return previous;
        if (state.Frame is { Width: >= 2, Height: >= 2 } frame) return (frame.Width, frame.Height);
        if (state.Client is { Width: >= 2, Height: >= 2 } client) return (client.Width, client.Height);
        return (DefaultPlaceholderWidth, DefaultPlaceholderHeight);
    }
}
