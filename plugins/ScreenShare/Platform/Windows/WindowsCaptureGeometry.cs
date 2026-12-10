using System.Runtime.InteropServices;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// 采集源（显示器 / 窗口）在屏幕上的位置（<see cref="ScreenRect"/>，虚拟桌面坐标，物理像素：插件进程为 Per-Monitor V2 DPI 感知，见 <see cref="WindowsDpiAwareness"/>）。
/// 远控注入（<see cref="WindowsRemoteInputInjector"/>）与光标采样（<see cref="WindowsCursorSource"/>）都从这里取区域，
/// 二者的 0–1 坐标因此是同一个坐标系：光标采样是注入换算的逆运算。
/// </summary>
public static class WindowsCaptureGeometry
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;

    /// <summary>
    /// 采集源区域：程序窗口取 DWM 扩展边框（与 WGC 采集到的画面一致）；显示器取显示器矩形，
    /// 显示器句柄失效时与采集端一样退回主显示器。窗口已关闭时返回 false。
    /// </summary>
    public static bool TryGetSourceBounds(VideoCaptureTarget target, out ScreenRect bounds, int frameWidth = 0, int frameHeight = 0)
    {
        bounds = default;
        int left, top, width, height;
        if (target.IsWindow)
        {
            if (!WindowEnumerator.TryGetWindowCaptureBounds(new IntPtr(target.WindowId), out left, out top, out width, out height, frameWidth, frameHeight)) return false;
        }
        else if (!WindowEnumerator.TryGetMonitorBounds(new IntPtr(target.MonitorId), out left, out top, out width, out height) &&
                 !WindowEnumerator.TryGetMonitorBounds(MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY), out left, out top, out width, out height))
        {
            return false;
        }
        bounds = new ScreenRect(left, top, Math.Max(1, width), Math.Max(1, height));
        return true;
    }

    /// <summary>整个虚拟桌面（所有显示器的外接矩形）。</summary>
    public static ScreenRect GetVirtualScreen() => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN),
        Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
        Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN)));

    /// <summary>纯函数：屏幕坐标 → 相对采集源区域的 0–1 坐标（区域外的点超出 0–1，不截断）。</summary>
    public static (double X, double Y) ToSourceCoordinates(int screenX, int screenY, ScreenRect bounds) =>
        ((screenX - bounds.Left) / (double)Math.Max(1, bounds.Width), (screenY - bounds.Top) / (double)Math.Max(1, bounds.Height));

    /// <summary>纯函数：相对采集源区域的 0–1 坐标 → 屏幕坐标（<see cref="ToSourceCoordinates"/> 的逆运算）。</summary>
    public static (double X, double Y) ToScreenCoordinates(double sourceX, double sourceY, ScreenRect bounds) =>
        (bounds.Left + sourceX * bounds.Width, bounds.Top + sourceY * bounds.Height);

    /// <summary>
    /// 纯函数：相对采集源区域的 0–1 坐标 → SendInput 的 MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK 坐标（0–65535 覆盖整个虚拟桌面）。
    /// </summary>
    public static (int X, int Y) ToVirtualDeskAbsolute(double sourceX, double sourceY, ScreenRect bounds, ScreenRect virtualScreen)
    {
        var (screenX, screenY) = ToScreenCoordinates(sourceX, sourceY, bounds);
        int absX = (int)Math.Clamp((screenX - virtualScreen.Left) / Math.Max(1, virtualScreen.Width) * 65535.0, 0, 65535);
        int absY = (int)Math.Clamp((screenY - virtualScreen.Top) / Math.Max(1, virtualScreen.Height) * 65535.0, 0, 65535);
        return (absX, absY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
