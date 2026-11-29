// ============================================================================================
// macOS 远控输入换算（纯函数，Windows 上也能单元测试）：
//   - MacKeyMap        PC/AT Set-1 扫描码（extended = E0 前缀）→ macOS 虚拟键码（kVK_*，HIToolbox Events.h）。
//                      按 Windows 约定：NumLock 为 0x45 + E0（→ 小键盘 Clear）、Pause 为 0x45（不带 E0，macOS 没有对应键）。
//                      Ctrl / Alt / Win → Control / Option / Command；Insert → Help；日文键盘的 変換 / かな → かな、無変換 / 英数 → 英数。
//   - MacEventTypes    CGEventType / CGEventField / CGEventFlags / CGMouseButton 常量。
//   - MacMouseEvents   鼠标键 → 事件类型与按钮号；按住按键时的拖动事件。
//   - MacScrollMath    滚轮：协议 120 = 一格（向上 / 向右为正）→ macOS 行数（第二轴向左为正，取反）。
//   - MacFraction      小数增量累积（高精度滚轮）。
//   - MacClickCounter  连击计数（kCGMouseEventClickState），macOS 程序靠它识别双击。
//   - MacModifierFlags 按住的修饰键 → 事件标志；方向键 / 功能键 / 小键盘键自带的标志。
// ============================================================================================

namespace ScreenShare.Platform.MacOS;

/// <summary>PC/AT Set-1 扫描码 → macOS 虚拟键码（kVK_*）。</summary>
public static class MacKeyMap
{
    // kVK_* 常量（HIToolbox/Events.h）
    public const int Return = 0x24;
    public const int Tab = 0x30;
    public const int Space = 0x31;
    public const int Delete = 0x33;
    public const int Escape = 0x35;
    public const int RightCommand = 0x36;
    public const int Command = 0x37;
    public const int Shift = 0x38;
    public const int CapsLock = 0x39;
    public const int Option = 0x3A;
    public const int Control = 0x3B;
    public const int RightShift = 0x3C;
    public const int RightOption = 0x3D;
    public const int RightControl = 0x3E;
    public const int KeypadClear = 0x47;
    public const int KeypadEnter = 0x4C;
    public const int Help = 0x72;
    public const int ForwardDelete = 0x75;
    public const int LeftArrow = 0x7B;
    public const int RightArrow = 0x7C;
    public const int DownArrow = 0x7D;
    public const int UpArrow = 0x7E;
    public const int IsoSection = 0x0A;
    public const int JisYen = 0x5D;
    public const int JisUnderscore = 0x5E;
    public const int JisKeypadComma = 0x5F;
    public const int JisEisu = 0x66;
    public const int JisKana = 0x68;
    public const int ContextualMenu = 0x6E;

    private static readonly Dictionary<int, int> Normal = new()
    {
        [0x01] = Escape,
        [0x02] = 0x12, // 1
        [0x03] = 0x13, // 2
        [0x04] = 0x14, // 3
        [0x05] = 0x15, // 4
        [0x06] = 0x17, // 5
        [0x07] = 0x16, // 6
        [0x08] = 0x1A, // 7
        [0x09] = 0x1C, // 8
        [0x0A] = 0x19, // 9
        [0x0B] = 0x1D, // 0
        [0x0C] = 0x1B, // -
        [0x0D] = 0x18, // =
        [0x0E] = Delete, // Backspace
        [0x0F] = Tab,
        [0x10] = 0x0C, // Q
        [0x11] = 0x0D, // W
        [0x12] = 0x0E, // E
        [0x13] = 0x0F, // R
        [0x14] = 0x11, // T
        [0x15] = 0x10, // Y
        [0x16] = 0x20, // U
        [0x17] = 0x22, // I
        [0x18] = 0x1F, // O
        [0x19] = 0x23, // P
        [0x1A] = 0x21, // [
        [0x1B] = 0x1E, // ]
        [0x1C] = Return,
        [0x1D] = Control, // 左 Ctrl
        [0x1E] = 0x00, // A
        [0x1F] = 0x01, // S
        [0x20] = 0x02, // D
        [0x21] = 0x03, // F
        [0x22] = 0x05, // G
        [0x23] = 0x04, // H
        [0x24] = 0x26, // J
        [0x25] = 0x28, // K
        [0x26] = 0x25, // L
        [0x27] = 0x29, // ;
        [0x28] = 0x27, // '
        [0x29] = 0x32, // `
        [0x2A] = Shift, // 左 Shift
        [0x2B] = 0x2A, // \
        [0x2C] = 0x06, // Z
        [0x2D] = 0x07, // X
        [0x2E] = 0x08, // C
        [0x2F] = 0x09, // V
        [0x30] = 0x0B, // B
        [0x31] = 0x2D, // N
        [0x32] = 0x2E, // M
        [0x33] = 0x2B, // ,
        [0x34] = 0x2F, // .
        [0x35] = 0x2C, // /
        [0x36] = RightShift,
        [0x37] = 0x43, // 小键盘 *
        [0x38] = Option, // 左 Alt
        [0x39] = Space,
        [0x3A] = CapsLock,
        [0x3B] = 0x7A, // F1
        [0x3C] = 0x78, // F2
        [0x3D] = 0x63, // F3
        [0x3E] = 0x76, // F4
        [0x3F] = 0x60, // F5
        [0x40] = 0x61, // F6
        [0x41] = 0x62, // F7
        [0x42] = 0x64, // F8
        [0x43] = 0x65, // F9
        [0x44] = 0x6D, // F10
        // 0x45 Pause（Windows 约定，不带 E0）、0x46 ScrollLock：macOS 没有对应键
        [0x47] = 0x59, // 小键盘 7
        [0x48] = 0x5B, // 小键盘 8
        [0x49] = 0x5C, // 小键盘 9
        [0x4A] = 0x4E, // 小键盘 -
        [0x4B] = 0x56, // 小键盘 4
        [0x4C] = 0x57, // 小键盘 5
        [0x4D] = 0x58, // 小键盘 6
        [0x4E] = 0x45, // 小键盘 +
        [0x4F] = 0x53, // 小键盘 1
        [0x50] = 0x54, // 小键盘 2
        [0x51] = 0x55, // 小键盘 3
        [0x52] = 0x52, // 小键盘 0
        [0x53] = 0x41, // 小键盘 .
        // 0x54 SysRq（Alt+PrintScreen）：没有对应键
        [0x56] = IsoSection, // ISO 键盘左 Shift 旁的 \ 键
        [0x57] = 0x67, // F11
        [0x58] = 0x6F, // F12
        [0x59] = 0x51, // 小键盘 =
        [0x64] = 0x69, // F13
        [0x65] = 0x6B, // F14
        [0x66] = 0x71, // F15
        [0x67] = 0x6A, // F16
        [0x68] = 0x40, // F17
        [0x69] = 0x4F, // F18
        [0x6A] = 0x50, // F19
        [0x6B] = 0x5A, // F20
        // 0x6C~0x6E、0x76 F21~F24：没有对应键
        [0x70] = JisKana,        // カタカナ / ひらがな
        [0x71] = JisEisu,        // Lang2（英数 / 韩文 Hanja）
        [0x72] = JisKana,        // Lang1（かな / 韩文 한/영）
        [0x73] = JisUnderscore,  // IntlRo（ろ / _）
        [0x79] = JisKana,        // 変換
        [0x7B] = JisEisu,        // 無変換
        [0x7D] = JisYen,         // IntlYen（¥）
        [0x7E] = JisKeypadComma  // 小键盘 ,
    };

    private static readonly Dictionary<int, int> Extended = new()
    {
        [0x1C] = KeypadEnter,
        [0x1D] = RightControl,
        [0x35] = 0x4B, // 小键盘 /
        [0x36] = RightShift, // 部分系统右 Shift 带 E0
        [0x38] = RightOption, // 右 Alt（AltGr）
        [0x45] = KeypadClear, // NumLock（Windows 约定带 E0）→ Mac 键盘同位置的 Clear
        [0x47] = 0x73, // Home
        [0x48] = UpArrow,
        [0x49] = 0x74, // PageUp
        [0x4B] = LeftArrow,
        [0x4D] = RightArrow,
        [0x4F] = 0x77, // End
        [0x50] = DownArrow,
        [0x51] = 0x79, // PageDown
        [0x52] = Help, // Insert（Mac 扩展键盘同位置为 Help）
        [0x53] = ForwardDelete, // Delete
        [0x5B] = Command, // 左 Win
        [0x5C] = RightCommand, // 右 Win
        [0x5D] = ContextualMenu, // 菜单键
        [0x20] = 0x4A, // 静音
        [0x2E] = 0x49, // 音量 -
        [0x30] = 0x48  // 音量 +
        // E0 37 PrintScreen、E0 46 Ctrl+Break、E0 2A（PrintScreen 前缀的假 Shift）：没有对应键
    };

    /// <summary>扫描码 → kVK；没有对应键时返回 null（忽略该按键）。</summary>
    public static int? ToMacKeyCode(ushort scanCode, bool extended) =>
        (extended ? Extended : Normal).TryGetValue(scanCode, out int code) ? code : null;

    /// <summary>映射表中的全部条目（测试用）：(扫描码, 是否 E0, kVK)。</summary>
    public static IEnumerable<(ushort Scan, bool Extended, int MacKeyCode)> Entries =>
        Normal.Select(p => ((ushort)p.Key, false, p.Value)).Concat(Extended.Select(p => ((ushort)p.Key, true, p.Value)));
}

/// <summary>CoreGraphics 事件常量（CGEventTypes.h）。</summary>
public static class MacEventTypes
{
    // CGEventType
    public const uint LeftMouseDown = 1;
    public const uint LeftMouseUp = 2;
    public const uint RightMouseDown = 3;
    public const uint RightMouseUp = 4;
    public const uint MouseMoved = 5;
    public const uint LeftMouseDragged = 6;
    public const uint RightMouseDragged = 7;
    public const uint OtherMouseDown = 25;
    public const uint OtherMouseUp = 26;
    public const uint OtherMouseDragged = 27;

    // CGEventField
    public const uint FieldClickState = 1;
    public const uint FieldButtonNumber = 3;
    public const uint FieldDeltaX = 4;
    public const uint FieldDeltaY = 5;
    public const uint FieldAutorepeat = 8;

    // CGMouseButton
    public const uint ButtonLeft = 0;
    public const uint ButtonRight = 1;
    public const uint ButtonCenter = 2;

    // CGScrollEventUnit
    public const uint ScrollUnitPixel = 0;
    public const uint ScrollUnitLine = 1;

    // CGEventFlags（与设备无关）
    public const ulong FlagAlphaShift = 0x00010000;
    public const ulong FlagShift = 0x00020000;
    public const ulong FlagControl = 0x00040000;
    public const ulong FlagAlternate = 0x00080000;
    public const ulong FlagCommand = 0x00100000;
    public const ulong FlagNumericPad = 0x00200000;
    public const ulong FlagSecondaryFn = 0x00800000;
    public const ulong FlagNonCoalesced = 0x00000100;

    // 设备相关标志位（IOLLEvent.h NX_DEVICE*，区分左右）
    public const ulong DeviceLeftControl = 0x00000001;
    public const ulong DeviceLeftShift = 0x00000002;
    public const ulong DeviceRightShift = 0x00000004;
    public const ulong DeviceLeftCommand = 0x00000008;
    public const ulong DeviceRightCommand = 0x00000010;
    public const ulong DeviceLeftAlternate = 0x00000020;
    public const ulong DeviceRightAlternate = 0x00000040;
    public const ulong DeviceRightControl = 0x00002000;
}

/// <summary>鼠标键与事件类型。</summary>
public static class MacMouseEvents
{
    /// <summary>
    /// 远控鼠标键 → (事件类型, CGMouseButton)：左 / 右为专用事件，中键与侧键为 Other 事件，按钮号 2 / 3 / 4（中 / 后退 / 前进）。
    /// </summary>
    public static (uint Type, uint Button) ButtonEvent(RemoteMouseButton button, bool down) => button switch
    {
        RemoteMouseButton.Left => (down ? MacEventTypes.LeftMouseDown : MacEventTypes.LeftMouseUp, MacEventTypes.ButtonLeft),
        RemoteMouseButton.Right => (down ? MacEventTypes.RightMouseDown : MacEventTypes.RightMouseUp, MacEventTypes.ButtonRight),
        RemoteMouseButton.Middle => (down ? MacEventTypes.OtherMouseDown : MacEventTypes.OtherMouseUp, MacEventTypes.ButtonCenter),
        RemoteMouseButton.X1 => (down ? MacEventTypes.OtherMouseDown : MacEventTypes.OtherMouseUp, 3u),
        _ => (down ? MacEventTypes.OtherMouseDown : MacEventTypes.OtherMouseUp, 4u)
    };

    /// <summary>按钮在按下位图中的位。</summary>
    public static int ButtonBit(RemoteMouseButton button) => 1 << (int)button;

    /// <summary>
    /// 移动事件：有鼠标键按下时发对应的拖动事件（左键优先，其次右键、中键、侧键），否则为普通移动。
    /// <paramref name="pressedMask"/> 为按下按钮的位图（<see cref="ButtonBit"/>）。
    /// </summary>
    public static (uint Type, uint Button) MoveEvent(int pressedMask)
    {
        if ((pressedMask & ButtonBit(RemoteMouseButton.Left)) != 0) return (MacEventTypes.LeftMouseDragged, MacEventTypes.ButtonLeft);
        if ((pressedMask & ButtonBit(RemoteMouseButton.Right)) != 0) return (MacEventTypes.RightMouseDragged, MacEventTypes.ButtonRight);
        foreach (var other in new[] { RemoteMouseButton.Middle, RemoteMouseButton.X1, RemoteMouseButton.X2 })
        {
            if ((pressedMask & ButtonBit(other)) != 0) return (MacEventTypes.OtherMouseDragged, ButtonEvent(other, true).Button);
        }
        return (MacEventTypes.MouseMoved, MacEventTypes.ButtonLeft);
    }
}

/// <summary>
/// 滚轮换算。协议：120 = 一格，垂直向上（远离用户）为正，水平向右为正。
/// macOS（CGEventCreateScrollWheelEvent2，以“行”为单位）：第一轴（垂直）正值为向上滚动，第二轴（水平）正值为向左滚动，与协议相反。
/// </summary>
public static class MacScrollMath
{
    /// <summary>协议一格 = 3 行（与 Windows 默认“一次滚动 3 行”相当）。</summary>
    public const double LinesPerNotch = 3;

    /// <summary>协议值 → 行数（未取整，由 <see cref="MacFraction"/> 累积）；水平轴取反。</summary>
    public static double ToLines(int delta, bool horizontal)
    {
        double lines = delta * LinesPerNotch / RemoteMouseFlags.WheelDelta;
        return horizontal ? -lines : lines;
    }
}

/// <summary>
/// 把小数增量累积成整数输出，余数留到下次；方向反转时丢弃余数。不是线程安全的：在注入器的锁内使用。
/// </summary>
public sealed class MacFraction
{
    private double _rest;

    public double Rest => _rest;

    /// <summary>累加 <paramref name="value"/>，返回可以输出的整数部分。</summary>
    public int Add(double value)
    {
        if (!double.IsFinite(value) || value == 0) return 0;
        if (_rest != 0 && Math.Sign(_rest) != Math.Sign(value)) _rest = 0;
        double total = _rest + value;
        double whole = Math.Clamp(Math.Truncate(total), -1_000_000, 1_000_000);
        _rest = total - whole;
        if (Math.Abs(_rest) >= 1) _rest = 0;
        return (int)whole;
    }
}

/// <summary>
/// 连击计数（kCGMouseEventClickState）：同一个键在 500 毫秒内、位置变化小于 4 点再次按下时次数加一，否则从 1 开始；
/// 松开使用对应按下的次数。不是线程安全的：在注入器的锁内使用。
/// </summary>
public sealed class MacClickCounter
{
    public const long IntervalMs = 500;
    public const double MaxDistance = 4;

    private bool _has;
    private RemoteMouseButton _button;
    private long _time;
    private double _x, _y;
    private int _count;

    /// <summary>按下：返回本次的连击次数。</summary>
    public int Down(RemoteMouseButton button, double x, double y, long nowMs)
    {
        bool chained = _has && button == _button && nowMs - _time >= 0 && nowMs - _time <= IntervalMs
                       && Math.Abs(x - _x) < MaxDistance && Math.Abs(y - _y) < MaxDistance;
        _count = chained ? _count + 1 : 1;
        _has = true;
        _button = button;
        _time = nowMs;
        _x = x;
        _y = y;
        return _count;
    }

    /// <summary>松开：返回对应按下的连击次数。</summary>
    public int Up(RemoteMouseButton button) => _has && button == _button ? _count : 1;
}

/// <summary>修饰键与事件标志。</summary>
public static class MacModifierFlags
{
    /// <summary>按住生效的修饰键（左右 Shift / Control / Option / Command）的标志：类标志 + 本侧设备位。CapsLock 不在其中。</summary>
    public static ulong HeldFlags(int keyCode) => keyCode switch
    {
        MacKeyMap.Shift => MacEventTypes.FlagShift | MacEventTypes.DeviceLeftShift,
        MacKeyMap.RightShift => MacEventTypes.FlagShift | MacEventTypes.DeviceRightShift,
        MacKeyMap.Control => MacEventTypes.FlagControl | MacEventTypes.DeviceLeftControl,
        MacKeyMap.RightControl => MacEventTypes.FlagControl | MacEventTypes.DeviceRightControl,
        MacKeyMap.Option => MacEventTypes.FlagAlternate | MacEventTypes.DeviceLeftAlternate,
        MacKeyMap.RightOption => MacEventTypes.FlagAlternate | MacEventTypes.DeviceRightAlternate,
        MacKeyMap.Command => MacEventTypes.FlagCommand | MacEventTypes.DeviceLeftCommand,
        MacKeyMap.RightCommand => MacEventTypes.FlagCommand | MacEventTypes.DeviceRightCommand,
        _ => 0
    };

    /// <summary>按下的键（只看其中的修饰键）与大写锁定状态 → 注入事件的标志。</summary>
    public static ulong FlagsFor(IEnumerable<int> pressedKeyCodes, bool capsLock)
    {
        ulong flags = MacEventTypes.FlagNonCoalesced;
        foreach (var code in pressedKeyCodes)
        {
            flags |= HeldFlags(code);
        }
        if (capsLock) flags |= MacEventTypes.FlagAlphaShift;
        return flags;
    }

    /// <summary>
    /// 键本身附带的标志（与真实键盘一致）：方向键带 NumericPad + Fn；F1~F20 与 Help / Home / End / PageUp / PageDown / 向前删除带 Fn；
    /// 小键盘键带 NumericPad。部分程序（终端、Java 程序）依赖这些标志识别按键。
    /// </summary>
    public static ulong KeyFlags(int keyCode) => keyCode switch
    {
        >= 0x7B and <= 0x7E => MacEventTypes.FlagNumericPad | MacEventTypes.FlagSecondaryFn,
        0x7A or 0x78 or 0x63 or 0x76 or 0x60 or 0x61 or 0x62 or 0x64 or 0x65 or 0x6D or 0x67 or 0x6F
            or 0x69 or 0x6B or 0x71 or 0x6A or 0x40 or 0x4F or 0x50 or 0x5A
            or 0x72 or 0x73 or 0x74 or 0x75 or 0x77 or 0x79 => MacEventTypes.FlagSecondaryFn,
        0x41 or 0x43 or 0x45 or 0x47 or 0x4B or 0x4C or 0x4E or 0x51 or 0x5F
            or (>= 0x52 and <= 0x59) or 0x5B or 0x5C => MacEventTypes.FlagNumericPad,
        _ => 0
    };
}
