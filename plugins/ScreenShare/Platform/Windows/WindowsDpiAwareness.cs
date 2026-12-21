using System.Reflection;
using System.Runtime.InteropServices;
using EasyTierExt.Contracts.Models;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// 插件进程的 DPI 感知。ScreenShare.exe 没有带 dpiAwareness 的应用清单，默认是“DPI 无感知”：在缩放的显示器上
/// GetCursorInfo / GetMonitorInfo / GetSystemMetrics / GetWindowRect 返回按缩放虚拟化的逻辑坐标，而 DWM 扩展边框、WGC 画面
/// 与宿主传来的 viewport 尺寸都是物理像素，光标位置、远控注入与渲染子窗口大小会错位。
/// 因此插件启动时（<see cref="WindowsScreenSharePlatform"/> 构造，早于创建任何窗口）切到 Per-Monitor V2，与主程序（app.manifest PerMonitorV2）一致：
/// <list type="bullet">
///   <item>光标采样（GetCursorInfo）与显示器 / 窗口区域都是物理像素，光标位置换算准确；</item>
///   <item>远控注入的虚拟桌面换算（GetSystemMetrics）与 DWM 窗口边框同为物理像素，缩放显示器上共享程序窗口时远控不再偏移；</item>
///   <item>观看端 D3D11 子窗口与宿主的 STATIC 容器同为 Per-Monitor V2，宿主给的物理像素尺寸原样用于 SetWindowPos 与交换链，不会被系统再缩放；</item>
///   <item>缩略图（PrintWindow / 屏幕 DC）按物理像素截取，高 DPI 下更清晰。</item>
/// </list>
/// </summary>
public static class WindowsDpiAwareness
{
    /// <summary>DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2（windef.h：((DPI_AWARENESS_CONTEXT)-4)）。</summary>
    public static readonly IntPtr PerMonitorAwareV2 = new(-4);

    private const int PROCESS_PER_MONITOR_DPI_AWARE = 2;

    /// <summary>当前进程是否就是屏幕共享插件（入口程序集为 ScreenShare，或由主程序通过 <c>--run-plugin</c> 加载本程序集）。测试宿主等其他进程里不修改进程级的 DPI 设置。</summary>
    public static bool IsPluginProcess()
    {
        var self = typeof(WindowsDpiAwareness).Assembly;
        if (Assembly.GetEntryAssembly() is { } entry && entry == self)
        {
            return true;
        }
        var hostedDll = Environment.GetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar);
        if (string.IsNullOrWhiteSpace(hostedDll))
        {
            return false;
        }
        try
        {
            if (!string.IsNullOrEmpty(self.Location) &&
                string.Equals(Path.GetFullPath(hostedDll), Path.GetFullPath(self.Location), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return string.Equals(Path.GetFileNameWithoutExtension(hostedDll), self.GetName().Name, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>当前线程（启动时即进程）是否为 Per-Monitor V2。系统不支持该查询（Windows 10 1607 之前）时返回 false。</summary>
    public static bool IsPerMonitorV2()
    {
        try
        {
            return AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), PerMonitorAwareV2);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// 把进程设为 Per-Monitor V2（Windows 10 1703+）；更早的系统退回 Per-Monitor（shcore SetProcessDpiAwareness）。
    /// 已经由清单或之前的调用设定时不再修改。返回进程最终是否为 Per-Monitor（V2 或 V1）感知。不抛异常。
    /// </summary>
    public static bool EnsurePerMonitorV2()
    {
        try
        {
            if (IsPerMonitorV2()) return true;
            if (SetProcessDpiAwarenessContext(PerMonitorAwareV2)) return true;
            // ERROR_ACCESS_DENIED：已被设定过（清单或更早的调用），以实际状态为准
            return IsPerMonitorV2();
        }
        catch (EntryPointNotFoundException)
        {
            try
            {
                return SetProcessDpiAwareness(PROCESS_PER_MONITOR_DPI_AWARE) == 0;
            }
            catch
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr dpiContextA, IntPtr dpiContextB);

    [DllImport("shcore.dll")]
    private static extern int SetProcessDpiAwareness(int value);
}
