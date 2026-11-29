using System.Runtime.InteropServices;

namespace MouseShare.Platform.Windows;

/// <summary>
/// Windows 键鼠注入（SendInput）。所有注入事件带 <see cref="Signature"/>，本机钩子据此忽略自己注入的输入。
/// 按下状态由 <see cref="InjectorBase"/> 记录。
/// </summary>
public sealed class WindowsInputInjector : InjectorBase
{
    public static readonly IntPtr Signature = new(0x4D534852); // "MSHR"

    private static readonly int InputSize = Marshal.SizeOf<Win32.INPUT>();

    protected override void InjectMove(int x, int y)
    {
        int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int vw = Math.Max(Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN), 1);
        int vh = Math.Max(Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN), 1);
        // 归一化到像素中心，避免取整误差落到相邻像素
        int nx = (int)Math.Clamp((x - vx + 0.5) * 65536.0 / vw, 0, 65535);
        int ny = (int)Math.Clamp((y - vy + 0.5) * 65536.0 / vh, 0, 65535);
        SendMouse(nx, ny, 0, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK);
    }

    protected override void InjectButton(int button, bool down)
    {
        uint flags;
        uint data = 0;
        switch (button)
        {
            case 1: flags = down ? Win32.MOUSEEVENTF_LEFTDOWN : Win32.MOUSEEVENTF_LEFTUP; break;
            case 2: flags = down ? Win32.MOUSEEVENTF_RIGHTDOWN : Win32.MOUSEEVENTF_RIGHTUP; break;
            case 3: flags = down ? Win32.MOUSEEVENTF_MIDDLEDOWN : Win32.MOUSEEVENTF_MIDDLEUP; break;
            case 4 or 5:
                flags = down ? Win32.MOUSEEVENTF_XDOWN : Win32.MOUSEEVENTF_XUP;
                data = (uint)(button - 3); // XBUTTON1 = 1, XBUTTON2 = 2
                break;
            default: return;
        }
        SendMouse(0, 0, data, flags);
    }

    protected override void InjectWheel(int delta, bool horizontal) =>
        SendMouse(0, 0, unchecked((uint)delta), horizontal ? Win32.MOUSEEVENTF_HWHEEL : Win32.MOUSEEVENTF_WHEEL);

    /// <summary>
    /// 有扫描码的键按扫描码注入（由被控方自己的键盘布局翻译，等同在被控方接了一块键盘）；
    /// Pause 的扫描码与 NumLock 相同，只能按虚拟键码注入。
    /// </summary>
    protected override void InjectKey(KeyStroke key, bool down)
    {
        uint flags = 0;
        if (key.Scan != 0 && key.Vk != Win32.VK_PAUSE) flags |= Win32.KEYEVENTF_SCANCODE;
        if (key.Extended) flags |= Win32.KEYEVENTF_EXTENDEDKEY;
        if (!down) flags |= Win32.KEYEVENTF_KEYUP;
        var input = new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            u = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT { wVk = key.Vk, wScan = key.Scan, dwFlags = flags, dwExtraInfo = Signature }
            }
        };
        Win32.SendInput(1, [input], InputSize);
    }

    private static void SendMouse(int dx, int dy, uint data, uint flags)
    {
        var input = new Win32.INPUT
        {
            type = Win32.INPUT_MOUSE,
            u = new Win32.InputUnion
            {
                mi = new Win32.MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags, dwExtraInfo = Signature }
            }
        };
        Win32.SendInput(1, [input], InputSize);
    }
}
