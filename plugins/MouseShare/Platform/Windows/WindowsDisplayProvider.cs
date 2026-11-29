using System.Runtime.InteropServices;
using MouseShare.Engine;

namespace MouseShare.Platform.Windows;

/// <summary>
/// Windows 显示器枚举（物理像素坐标，需进程为 Per-Monitor V2 DPI 感知，见 <see cref="WindowsPlatform"/>）。
/// 缩放为有效 DPI / 96；id 为设备名（<c>\\.\DISPLAY1</c>），取不到时按枚举序号生成 <c>M1</c>…（与 1.0 版一致）。
/// 不触发 <see cref="DisplaysChanged"/>：插件每 2 秒轮询一次。
/// </summary>
public sealed class WindowsDisplayProvider : IDisplayProvider
{
    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var list = new List<DisplayInfo>();
        try
        {
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Win32.RECT _, IntPtr _) =>
            {
                var info = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>(), szDevice = string.Empty };
                if (!Win32.GetMonitorInfo(hMon, ref info)) return true;

                double scale = 1;
                if (Win32.GetDpiForMonitor(hMon, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                {
                    scale = dpiX / 96.0;
                }

                var r = info.rcMonitor;
                string id = string.IsNullOrEmpty(info.szDevice) ? $"M{list.Count + 1}" : info.szDevice;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                list.Add(new DisplayInfo(id, info.szDevice ?? string.Empty, new PixelRect(r.Left, r.Top, w, h), w, h,
                    Math.Round(scale, 2), (info.dwFlags & Win32.MONITORINFOF_PRIMARY) != 0));
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // 枚举失败时返回已拿到的部分
        }
        return list;
    }

    public event Action? DisplaysChanged
    {
        add { }
        remove { }
    }
}
