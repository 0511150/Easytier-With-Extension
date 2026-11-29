using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EasyTierExt.App.Native;

/// <summary>viewport HWND 模式所需的 Win32 API（仅在 Windows 上调用）。</summary>
[SupportedOSPlatform("windows")]
internal static class Win32Interop
{
    public const int WS_CHILD = 0x40000000;
    public const int WS_CLIPSIBLINGS = 0x04000000;
    public const int WS_CLIPCHILDREN = 0x02000000;
    public const int WS_EX_NOPARENTNOTIFY = 0x00000004;

    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_ASYNCWINDOWPOS = 0x4000;
    public const int SW_HIDE = 0;
    public const int SW_SHOW = 5;

    /// <summary>在 <paramref name="parentHwnd"/> 下创建 1×1 的隐藏 "STATIC" 子窗口，作为插件原生窗口的挂载容器。</summary>
    public static IntPtr CreateViewportChildWindow(IntPtr parentHwnd)
    {
        if (parentHwnd == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        return CreateWindowExW(
            WS_EX_NOPARENTNOTIFY,
            "STATIC",
            "",
            WS_CHILD | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
            0, 0, 1, 1,
            parentHwnd,
            IntPtr.Zero,
            GetModuleHandleW(null),
            IntPtr.Zero);
    }

    /// <summary>移动并显示子窗口（坐标为父窗口客户区物理像素）。</summary>
    public static void PlaceAndShow(IntPtr hwnd, int x, int y, int width, int height)
    {
        SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        ShowWindowAsync(hwnd, SW_SHOW);
    }

    public static void Hide(IntPtr hwnd) => ShowWindowAsync(hwnd, SW_HIDE);

    public static void Destroy(IntPtr hwnd) => DestroyWindow(hwnd);

    /// <summary>
    /// 把槽位子窗口（及插件挂在其下的跨进程窗口）挂到另一个顶层窗口下（弹出到独立窗口 / 收回到主窗口）。
    /// 子窗口保持 WS_CHILD 样式；挂接后坐标相对新父窗口的客户区。成功返回 true。
    /// </summary>
    public static bool Reparent(IntPtr hwnd, IntPtr newParent)
    {
        if (hwnd == IntPtr.Zero || newParent == IntPtr.Zero || !IsWindow(hwnd) || !IsWindow(newParent))
        {
            return false;
        }
        return SetParent(hwnd, newParent) != IntPtr.Zero;
    }

    /// <summary>句柄是否仍指向存在的窗口。</summary>
    public static bool Exists(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
