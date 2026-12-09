using System.Runtime.InteropServices;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// Windows 远控注入：SendInput，鼠标按虚拟桌面绝对坐标（与 1.2.0 一致），键盘按扫描码。
/// 采集源区域取自 <see cref="WindowsCaptureGeometry.TryGetSourceBounds"/>（光标采样用同一来源，坐标系一致）；
/// 插件进程为 Per-Monitor V2 DPI 感知，显示器、窗口与虚拟桌面的尺寸都是物理像素，缩放的显示器上也不会错位。
/// </summary>
public sealed class WindowsRemoteInputInjector : IRemoteInputInjector
{
    private readonly object _windowInputLock = new();
    private IntPtr _pressedWindow;
    private uint _pressedButtons;

    public void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData) =>
        InjectMouse(target, sourceX, sourceY, flags, mouseData, 0, 0);

    public void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData, int frameWidth, int frameHeight)
    {
        if (target.IsWindow)
        {
            lock (_windowInputLock)
                InjectWindowMouse(target, sourceX, sourceY, flags, mouseData, frameWidth, frameHeight);
            return;
        }

        int absX;
        int absY;
        uint extraFlags = RemoteMouseFlags.Absolute;

        if (WindowsCaptureGeometry.TryGetSourceBounds(target, out var bounds))
        {
            (absX, absY) = WindowsCaptureGeometry.ToVirtualDeskAbsolute(sourceX, sourceY, bounds, WindowsCaptureGeometry.GetVirtualScreen());
            extraFlags |= RemoteMouseFlags.VirtualDesk;
        }
        else
        {
            // 显示器几何不可用时沿用全屏模式的主屏换算
            absX = (int)Math.Clamp(sourceX * 65535.0, 0, 65535);
            absY = (int)Math.Clamp(sourceY * 65535.0, 0, 65535);
        }

        SendMouse(absX, absY, flags | extraFlags, mouseData);
    }

    private void InjectWindowMouse(VideoCaptureTarget target, double x, double y, uint flags, int data, int frameWidth, int frameHeight)
    {
        var window = new IntPtr(target.WindowId);
        uint downButtons = ButtonMask(flags, data);
        uint upButtons = ButtonMask(flags >> 1, data); // Each MOUSEEVENTF_*UP bit follows its DOWN bit.
        uint alreadyPressed = _pressedWindow == window ? _pressedButtons : 0;
        if ((upButtons & ~(downButtons | alreadyPressed)) != 0) return;
        if (!WindowsCaptureGeometry.TryGetSourceBounds(target, out var bounds, frameWidth, frameHeight) ||
            !TryMapWindowPoint(x, y, bounds, WindowsCaptureGeometry.GetVirtualScreen(), out var point, out var absolute) ||
            !CanRouteToWindow(window, point.X, point.Y))
        {
            // A drag can resize or cover the target before button-up. Windows routes
            // that release to the capture owner, even when the pointer is outside it.
            const uint ups = RemoteMouseFlags.LeftUp | RemoteMouseFlags.RightUp | RemoteMouseFlags.MiddleUp | RemoteMouseFlags.XUp;
            var release = flags & ups;
            if (release != 0 && (flags & ~(ups | RemoteMouseFlags.Move)) == 0 &&
                window != IntPtr.Zero && GetForegroundGui(out var gui) && gui.Capture != IntPtr.Zero &&
                GetAncestor(gui.Capture, GA_ROOT) == window && SendMouse(0, 0, release, data))
            {
                _pressedButtons &= ~upButtons;
            }
            return;
        }

        // Button and wheel messages may arrive without a preceding move.
        if (!SendMouse(absolute.X, absolute.Y, flags | RemoteMouseFlags.Absolute | RemoteMouseFlags.VirtualDesk | RemoteMouseFlags.Move, data)) return;
        _pressedWindow = window;
        _pressedButtons = (alreadyPressed | downButtons) & ~upButtons;
    }

    private static uint ButtonMask(uint flags, int data)
    {
        uint buttons = flags & (RemoteMouseFlags.LeftDown | RemoteMouseFlags.RightDown | RemoteMouseFlags.MiddleDown);
        if ((flags & RemoteMouseFlags.XDown) != 0)
            buttons |= data == RemoteMouseFlags.XButton2 ? 0x200u : RemoteMouseFlags.XDown;
        return buttons;
    }

    private static bool SendMouse(int absX, int absY, uint flags, int mouseData)
    {
        var input = new INPUT
        {
            type = 0, // INPUT_MOUSE
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    mouseData = (uint)mouseData,
                    dwFlags = flags
                }
            }
        };
        return SendInput(1, [input], Marshal.SizeOf<INPUT>()) == 1;
    }

    internal static bool TryMapWindowPoint(double x, double y, ScreenRect window, ScreenRect desktop,
        out (int X, int Y) point, out (int X, int Y) absolute)
    {
        point = absolute = default;
        if (!(x >= 0 && x <= 1 && y >= 0 && y <= 1) ||
            window.Width <= 0 || window.Height <= 0 || desktop.Width <= 0 || desktop.Height <= 0) return false;

        point = (window.Left + Math.Min((int)(x * window.Width), window.Width - 1),
                 window.Top + Math.Min((int)(y * window.Height), window.Height - 1));
        int dx = point.X - desktop.Left, dy = point.Y - desktop.Top;
        if (dx < 0 || dy < 0 || dx >= desktop.Width || dy >= desktop.Height) return false;

        // SendInput maps 65536 bins to the desktop. Aim at the pixel centre so rounding
        // cannot move a validated edge pixel into the neighbouring window.
        absolute = ((int)((dx + 0.5) * 65536 / desktop.Width), (int)((dy + 0.5) * 65536 / desktop.Height));
        return true;
    }

    private static bool CanRouteToWindow(IntPtr window, int x, int y)
    {
        if (IsIconic(window) || !GetClipCursor(out var clip) ||
            x < clip.Left || x >= clip.Right || y < clip.Top || y >= clip.Bottom) return false;
        if (GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), GA_ROOT) != window) return false;
        // A different foreground window can own mouse capture even when it isn't under the cursor.
        return GetForegroundGui(out var gui) &&
            (gui.Capture == IntPtr.Zero || GetAncestor(gui.Capture, GA_ROOT) == window);
    }

    private const uint GA_ROOT = 2;

    private static bool GetForegroundGui(out GUITHREADINFO gui)
    {
        gui = new GUITHREADINFO { Size = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(0, ref gui);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct GUITHREADINFO
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public RECT CaretRect;
    }
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT clip);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);

    public void InjectKey(ushort scanCode, bool extended, bool keyUp)
    {
        uint flags = 0x0008; // KEYEVENTF_SCANCODE
        if (extended) flags |= 0x0001;
        if (keyUp) flags |= 0x0002;
        var input = new INPUT
        {
            type = 1, // INPUT_KEYBOARD
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wScan = scanCode,
                    dwFlags = flags
                }
            }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
}
