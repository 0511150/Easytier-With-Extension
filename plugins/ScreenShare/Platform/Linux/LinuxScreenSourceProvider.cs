// ============================================================================================
// Linux（X11）选源：libX11 + libXrandr（P/Invoke，见 X11Native），所有调用在 X11Worker.Sources 的专用线程与连接上执行。
//   - 窗口：根窗口 _NET_CLIENT_LIST_STACKING / _NET_CLIENT_LIST 中可见、未最小化、不是 Dock / 桌面 / 菜单等辅助窗口的窗口，
//     标题取 _NET_WM_NAME（UTF8_STRING）或 WM_NAME，进程名取 /proc/<_NET_WM_PID>/comm；本进程与主程序（EasyTierClient）的窗口排在最后。
//   - 显示器：XRRGetMonitors（RandR 1.5）→ 输出 / CRTC（RandR 1.2）→ 整个根窗口；标识为输出名哈希（跨次启动不变）。
//   - 缩略图：XGetImage（ZPixmap）读取显示器或窗口所在区域，直接缩成 288×162（等比、居中、填黑）后编码为 PNG base64；
//     窗口的屏幕位置由 XGetWindowAttributes + XTranslateCoordinates 求得，失败（如窗口不可见）时没有缩略图。
//     显示器截图失败时退回 ffmpeg x11grab 抓一帧。
//   - Wayland 会话 / 无 DISPLAY / 缺少 libX11：列表为空、缩略图为 null（能力描述里已说明原因）。
// 约束：所有方法不抛异常，可在任意线程调用；Windows 上（单元测试）只返回空结果。
// ============================================================================================

using System.Runtime.Versioning;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.Linux;

/// <summary>Linux（X11）窗口 / 显示器枚举与缩略图。</summary>
public sealed class LinuxScreenSourceProvider : IScreenSourceProvider
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ThumbnailTimeout = TimeSpan.FromSeconds(5);

    private readonly FfmpegToolchain _toolchain;

    public LinuxScreenSourceProvider(FfmpegToolchain toolchain)
    {
        _toolchain = toolchain;
    }

    /// <summary>显示器截图失败时借助 ffmpeg（x11grab 单帧）生成缩略图。</summary>
    public FfmpegToolchain Toolchain => _toolchain;

    public IReadOnlyList<CapturableWindowInfo> GetWindows()
    {
        try
        {
            return OperatingSystem.IsLinux() && LinuxSession.CanUseX11 ? QueryWindows() : [];
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<CapturableMonitorInfo> GetMonitors()
    {
        try
        {
            return OperatingSystem.IsLinux() && LinuxSession.CanUseX11 ? QueryMonitors() : [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>窗口仍然存在（与 Windows 版 IsWindow 一致；最小化的窗口也算存在，共享时显示黑色占位画面）。</summary>
    public bool IsValidWindow(long windowId)
    {
        if (windowId <= 0) return false;
        try
        {
            return OperatingSystem.IsLinux() && LinuxSession.CanUseX11 && WindowExists(windowId);
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> CaptureWindowThumbnailAsync(long windowId, int width, int height)
    {
        if (windowId <= 0 || width <= 0 || height <= 0) return null;
        try
        {
            if (!OperatingSystem.IsLinux() || !LinuxSession.CanUseX11)
            {
                return null;
            }
            var bgra = await CaptureWindowAsync(windowId, width, height).ConfigureAwait(false);
            return bgra is null ? null : PngEncoder.EncodeBgraToBase64(bgra, width, height, width * 4);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> CaptureMonitorThumbnailAsync(CapturableMonitorInfo monitor, int width, int height)
    {
        if (monitor is null || width <= 0 || height <= 0 || monitor.Width <= 0 || monitor.Height <= 0) return null;
        try
        {
            if (!OperatingSystem.IsLinux() || !LinuxSession.CanUseX11)
            {
                return null;
            }
            var region = LinuxGeometry.ToRect(monitor);
            var bgra = await CaptureRegionAsync(region, width, height).ConfigureAwait(false);
            if (bgra is not null)
            {
                return PngEncoder.EncodeBgraToBase64(bgra, width, height, width * 4);
            }

            // XGetImage 失败（如超大屏幕、服务器限制）时用 ffmpeg 抓一帧
            var ffmpeg = _toolchain.Get();
            if (ffmpeg is null || !ffmpeg.HasInputDevice("x11grab") || LinuxSession.DisplayVariable is not { } display)
            {
                return null;
            }
            return await FfmpegSnapshot.CaptureThumbnailAsync(ffmpeg.Path, X11GrabArgs.Snapshot(display, region), width, height, ThumbnailTimeout)
                .ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("linux")]
    private static IReadOnlyList<CapturableWindowInfo> QueryWindows()
    {
        int selfPid = Environment.ProcessId;
        return X11Worker.Sources.TryInvoke(c => X11Desktop.GetWindows(c, selfPid), QueryTimeout, out var windows) ? windows : [];
    }

    [SupportedOSPlatform("linux")]
    private static IReadOnlyList<CapturableMonitorInfo> QueryMonitors() =>
        X11Worker.Sources.TryInvoke(X11Desktop.GetMonitors, QueryTimeout, out var monitors) ? monitors : [];

    [SupportedOSPlatform("linux")]
    private static bool WindowExists(long windowId)
    {
        var window = (nuint)windowId;
        return X11Worker.Sources.TryInvoke(c => X11Desktop.WindowExists(c, window), QueryTimeout, out bool exists) && exists;
    }

    /// <summary>窗口当前可见区域的缩略图：窗口不可见、完全在屏幕外或截图失败时为 null。</summary>
    [SupportedOSPlatform("linux")]
    private static Task<byte[]?> CaptureWindowAsync(long windowId, int width, int height)
    {
        var window = (nuint)windowId;
        return InvokeWithTimeoutAsync(c =>
        {
            var state = X11Desktop.QueryWindow(c, window);
            return state.IsCapturable && state.Region is { } region ? X11Desktop.CaptureThumbnail(c, region, width, height) : null;
        });
    }

    [SupportedOSPlatform("linux")]
    private static Task<byte[]?> CaptureRegionAsync(ScreenRect region, int width, int height) =>
        InvokeWithTimeoutAsync(c => X11Desktop.CaptureThumbnail(c, region, width, height));

    /// <summary>在选源线程上执行，超时（X 服务器无响应）或失败时返回 null。</summary>
    [SupportedOSPlatform("linux")]
    private static async Task<byte[]?> InvokeWithTimeoutAsync(Func<X11Connection, byte[]?> func)
    {
        var task = X11Worker.Sources.InvokeAsync(func);
        var finished = await Task.WhenAny(task, Task.Delay(ThumbnailTimeout)).ConfigureAwait(false);
        if (finished != task) return null;
        var (ok, value) = await task.ConfigureAwait(false);
        return ok ? value : null;
    }
}
