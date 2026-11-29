using Avalonia.Input;
using EasyTierExt.Contracts.Ipc;

namespace EasyTierExt.App.Native;

/// <summary>
/// 物理按键（与键盘布局无关的键位）→ PC/AT Set-1 扫描码。
/// 取值与 Windows 键盘消息 lParam / SendInput 的 wScan 一致：E0 前缀键 extended = true；
/// 按 Windows 约定 NumLock 为 0x45 + extended、Pause 为 0x45（不带 extended），与 Windows 版 viewport 发出的按键完全相同。
/// </summary>
public static class ScanCodeMap
{
    private const int Ext = 0xE000;

    private static readonly Dictionary<PhysicalKey, int> Map = new()
    {
        // 主键区：数字行
        [PhysicalKey.Escape] = 0x01,
        [PhysicalKey.Digit1] = 0x02,
        [PhysicalKey.Digit2] = 0x03,
        [PhysicalKey.Digit3] = 0x04,
        [PhysicalKey.Digit4] = 0x05,
        [PhysicalKey.Digit5] = 0x06,
        [PhysicalKey.Digit6] = 0x07,
        [PhysicalKey.Digit7] = 0x08,
        [PhysicalKey.Digit8] = 0x09,
        [PhysicalKey.Digit9] = 0x0A,
        [PhysicalKey.Digit0] = 0x0B,
        [PhysicalKey.Minus] = 0x0C,
        [PhysicalKey.Equal] = 0x0D,
        [PhysicalKey.Backspace] = 0x0E,
        [PhysicalKey.Tab] = 0x0F,

        // 字母
        [PhysicalKey.Q] = 0x10,
        [PhysicalKey.W] = 0x11,
        [PhysicalKey.E] = 0x12,
        [PhysicalKey.R] = 0x13,
        [PhysicalKey.T] = 0x14,
        [PhysicalKey.Y] = 0x15,
        [PhysicalKey.U] = 0x16,
        [PhysicalKey.I] = 0x17,
        [PhysicalKey.O] = 0x18,
        [PhysicalKey.P] = 0x19,
        [PhysicalKey.BracketLeft] = 0x1A,
        [PhysicalKey.BracketRight] = 0x1B,
        [PhysicalKey.Enter] = 0x1C,
        [PhysicalKey.ControlLeft] = 0x1D,
        [PhysicalKey.A] = 0x1E,
        [PhysicalKey.S] = 0x1F,
        [PhysicalKey.D] = 0x20,
        [PhysicalKey.F] = 0x21,
        [PhysicalKey.G] = 0x22,
        [PhysicalKey.H] = 0x23,
        [PhysicalKey.J] = 0x24,
        [PhysicalKey.K] = 0x25,
        [PhysicalKey.L] = 0x26,
        [PhysicalKey.Semicolon] = 0x27,
        [PhysicalKey.Quote] = 0x28,
        [PhysicalKey.Backquote] = 0x29,
        [PhysicalKey.ShiftLeft] = 0x2A,
        [PhysicalKey.Backslash] = 0x2B,
        [PhysicalKey.Z] = 0x2C,
        [PhysicalKey.X] = 0x2D,
        [PhysicalKey.C] = 0x2E,
        [PhysicalKey.V] = 0x2F,
        [PhysicalKey.B] = 0x30,
        [PhysicalKey.N] = 0x31,
        [PhysicalKey.M] = 0x32,
        [PhysicalKey.Comma] = 0x33,
        [PhysicalKey.Period] = 0x34,
        [PhysicalKey.Slash] = 0x35,
        [PhysicalKey.ShiftRight] = 0x36,
        [PhysicalKey.NumPadMultiply] = 0x37,
        [PhysicalKey.AltLeft] = 0x38,
        [PhysicalKey.Space] = 0x39,
        [PhysicalKey.CapsLock] = 0x3A,

        // 功能键
        [PhysicalKey.F1] = 0x3B,
        [PhysicalKey.F2] = 0x3C,
        [PhysicalKey.F3] = 0x3D,
        [PhysicalKey.F4] = 0x3E,
        [PhysicalKey.F5] = 0x3F,
        [PhysicalKey.F6] = 0x40,
        [PhysicalKey.F7] = 0x41,
        [PhysicalKey.F8] = 0x42,
        [PhysicalKey.F9] = 0x43,
        [PhysicalKey.F10] = 0x44,
        [PhysicalKey.F11] = 0x57,
        [PhysicalKey.F12] = 0x58,
        [PhysicalKey.F13] = 0x64,
        [PhysicalKey.F14] = 0x65,
        [PhysicalKey.F15] = 0x66,
        [PhysicalKey.F16] = 0x67,
        [PhysicalKey.F17] = 0x68,
        [PhysicalKey.F18] = 0x69,
        [PhysicalKey.F19] = 0x6A,
        [PhysicalKey.F20] = 0x6B,
        [PhysicalKey.F21] = 0x6C,
        [PhysicalKey.F22] = 0x6D,
        [PhysicalKey.F23] = 0x6E,
        [PhysicalKey.F24] = 0x76,

        // 锁定键与 Pause
        [PhysicalKey.NumLock] = Ext | 0x45,
        [PhysicalKey.ScrollLock] = 0x46,
        [PhysicalKey.Pause] = 0x45,
        [PhysicalKey.PrintScreen] = Ext | 0x37,

        // 小键盘
        [PhysicalKey.NumPad7] = 0x47,
        [PhysicalKey.NumPad8] = 0x48,
        [PhysicalKey.NumPad9] = 0x49,
        [PhysicalKey.NumPadSubtract] = 0x4A,
        [PhysicalKey.NumPad4] = 0x4B,
        [PhysicalKey.NumPad5] = 0x4C,
        [PhysicalKey.NumPad6] = 0x4D,
        [PhysicalKey.NumPadAdd] = 0x4E,
        [PhysicalKey.NumPad1] = 0x4F,
        [PhysicalKey.NumPad2] = 0x50,
        [PhysicalKey.NumPad3] = 0x51,
        [PhysicalKey.NumPad0] = 0x52,
        [PhysicalKey.NumPadDecimal] = 0x53,
        [PhysicalKey.NumPadEqual] = 0x59,
        [PhysicalKey.NumPadComma] = 0x7E,
        [PhysicalKey.NumPadEnter] = Ext | 0x1C,
        [PhysicalKey.NumPadDivide] = Ext | 0x35,

        // 国际布局附加键
        [PhysicalKey.IntlBackslash] = 0x56,
        [PhysicalKey.KanaMode] = 0x70,
        [PhysicalKey.Lang2] = 0x71,
        [PhysicalKey.Lang1] = 0x72,
        [PhysicalKey.IntlRo] = 0x73,
        [PhysicalKey.Convert] = 0x79,
        [PhysicalKey.NonConvert] = 0x7B,
        [PhysicalKey.IntlYen] = 0x7D,

        // 右侧修饰键与 Win / 菜单键
        [PhysicalKey.ControlRight] = Ext | 0x1D,
        [PhysicalKey.AltRight] = Ext | 0x38,
        [PhysicalKey.MetaLeft] = Ext | 0x5B,
        [PhysicalKey.MetaRight] = Ext | 0x5C,
        [PhysicalKey.ContextMenu] = Ext | 0x5D,

        // 编辑区与方向键
        [PhysicalKey.Home] = Ext | 0x47,
        [PhysicalKey.ArrowUp] = Ext | 0x48,
        [PhysicalKey.PageUp] = Ext | 0x49,
        [PhysicalKey.ArrowLeft] = Ext | 0x4B,
        [PhysicalKey.ArrowRight] = Ext | 0x4D,
        [PhysicalKey.End] = Ext | 0x4F,
        [PhysicalKey.ArrowDown] = Ext | 0x50,
        [PhysicalKey.PageDown] = Ext | 0x51,
        [PhysicalKey.Insert] = Ext | 0x52,
        [PhysicalKey.Delete] = Ext | 0x53,

        // 电源与多媒体键
        [PhysicalKey.Power] = Ext | 0x5E,
        [PhysicalKey.Sleep] = Ext | 0x5F,
        [PhysicalKey.WakeUp] = Ext | 0x63,
        [PhysicalKey.MediaTrackPrevious] = Ext | 0x10,
        [PhysicalKey.MediaTrackNext] = Ext | 0x19,
        [PhysicalKey.AudioVolumeMute] = Ext | 0x20,
        [PhysicalKey.LaunchApp2] = Ext | 0x21,
        [PhysicalKey.MediaPlayPause] = Ext | 0x22,
        [PhysicalKey.MediaStop] = Ext | 0x24,
        [PhysicalKey.AudioVolumeDown] = Ext | 0x2E,
        [PhysicalKey.AudioVolumeUp] = Ext | 0x30,
        [PhysicalKey.BrowserHome] = Ext | 0x32,
        [PhysicalKey.BrowserSearch] = Ext | 0x65,
        [PhysicalKey.BrowserFavorites] = Ext | 0x66,
        [PhysicalKey.BrowserRefresh] = Ext | 0x67,
        [PhysicalKey.BrowserStop] = Ext | 0x68,
        [PhysicalKey.BrowserForward] = Ext | 0x69,
        [PhysicalKey.BrowserBack] = Ext | 0x6A,
        [PhysicalKey.LaunchApp1] = Ext | 0x6B,
        [PhysicalKey.LaunchMail] = Ext | 0x6C,
        [PhysicalKey.MediaSelect] = Ext | 0x6D,
    };

    /// <summary>已映射的物理按键数量（供测试检查覆盖范围）。</summary>
    public static int Count => Map.Count;

    /// <summary>查询物理按键的 Set-1 扫描码；未知按键返回 false。</summary>
    public static bool TryGetScanCode(PhysicalKey key, out int scanCode, out bool extended)
    {
        if (Map.TryGetValue(key, out int value))
        {
            scanCode = value & 0xFF;
            extended = (value & Ext) == Ext;
            return true;
        }
        scanCode = 0;
        extended = false;
        return false;
    }

    /// <summary>Avalonia 修饰键状态 → viewport 修饰键位（Meta 对应 Windows 键 / macOS Command）。</summary>
    public static ViewportModifiers ToViewportModifiers(KeyModifiers modifiers)
    {
        var result = ViewportModifiers.None;
        if ((modifiers & KeyModifiers.Shift) != 0)
        {
            result |= ViewportModifiers.Shift;
        }
        if ((modifiers & KeyModifiers.Control) != 0)
        {
            result |= ViewportModifiers.Control;
        }
        if ((modifiers & KeyModifiers.Alt) != 0)
        {
            result |= ViewportModifiers.Alt;
        }
        if ((modifiers & KeyModifiers.Meta) != 0)
        {
            result |= ViewportModifiers.Meta;
        }
        return result;
    }

    /// <summary>物理按键本身对应的修饰键位（非修饰键返回 None）。</summary>
    public static ViewportModifiers GetModifierFlag(PhysicalKey key) => key switch
    {
        PhysicalKey.ShiftLeft or PhysicalKey.ShiftRight => ViewportModifiers.Shift,
        PhysicalKey.ControlLeft or PhysicalKey.ControlRight => ViewportModifiers.Control,
        PhysicalKey.AltLeft or PhysicalKey.AltRight => ViewportModifiers.Alt,
        PhysicalKey.MetaLeft or PhysicalKey.MetaRight => ViewportModifiers.Meta,
        _ => ViewportModifiers.None
    };

    /// <summary>
    /// 计算按键事件应携带的修饰键：各平台报告修饰键自身按下 / 抬起时的状态不一致，
    /// 这里统一为“按下修饰键时已包含它、抬起时已去掉它”。
    /// </summary>
    public static ViewportModifiers ResolveKeyModifiers(KeyModifiers current, PhysicalKey key, bool keyDown)
    {
        var modifiers = ToViewportModifiers(current);
        var own = GetModifierFlag(key);
        if (own == ViewportModifiers.None)
        {
            return modifiers;
        }
        return keyDown ? modifiers | own : modifiers & ~own;
    }
}
