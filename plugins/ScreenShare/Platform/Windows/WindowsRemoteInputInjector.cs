using System.Runtime.InteropServices;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// Windows 远控注入：SendInput，鼠标按虚拟桌面绝对坐标（与 1.2.0 一致），键盘按扫描码。
/// 采集源区域取自 <see cref="WindowsCaptureGeometry.TryGetSourceBounds"/>（光标采样用同一来源，坐标系一致）；
/// 插件进程为 Per-Monitor V2 DPI 感知，显示器、窗口与虚拟桌面的尺寸都是物理像素，缩放的显示器上也不会错位。
/// </summary>
public sealed class WindowsRemoteInputInjector : IRemoteInputInjector
{
    public void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData)
    {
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
            // 取不到区域（窗口刚关闭）：按主显示器换算
            absX = (int)Math.Clamp(sourceX * 65535.0, 0, 65535);
            absY = (int)Math.Clamp(sourceY * 65535.0, 0, 65535);
        }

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
                    dwFlags = flags | extraFlags
                }
            }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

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
