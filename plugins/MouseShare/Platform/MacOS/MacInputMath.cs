// =====================================================================================
// macOS 键鼠换算的纯函数（与系统无关，Windows 上也能单元测试）：
//   - MacEvents      CoreGraphics 事件类型、字段编号、标志位常量与事件监听掩码；
//   - MacMouse       鼠标键 ↔ 协议键号、拖动事件类型、事件位置 → 输入坐标；
//   - MacScroll      滚轮：macOS 行 / 点 ↔ 协议值（120 = 一格，向上 / 向右为正）；
//   - FractionAccumulator  小数增量累积为整数输出（相对位移、高精度滚轮）；
//   - MacClickTracker      注入时按 Windows 规则累计连击次数（kCGMouseEventClickState）；
//   - MacModifiers   修饰键：flagsChanged 判断按下 / 松开、注入时生成事件标志。
// 常量取自 CGEventTypes.h / IOLLEvent.h（NX_DEVICE* 设备相关标志位）。
// =====================================================================================

namespace MouseShare.Platform.MacOS;

/// <summary>CoreGraphics 事件常量。</summary>
public static class MacEvents
{
    // ---- CGEventType ----
    public const uint LeftMouseDown = 1;
    public const uint LeftMouseUp = 2;
    public const uint RightMouseDown = 3;
    public const uint RightMouseUp = 4;
    public const uint MouseMoved = 5;
    public const uint LeftMouseDragged = 6;
    public const uint RightMouseDragged = 7;
    public const uint KeyDown = 10;
    public const uint KeyUp = 11;
    public const uint FlagsChanged = 12;
    public const uint ScrollWheel = 22;
    public const uint OtherMouseDown = 25;
    public const uint OtherMouseUp = 26;
    public const uint OtherMouseDragged = 27;
    public const uint TapDisabledByTimeout = 0xFFFFFFFE;
    public const uint TapDisabledByUserInput = 0xFFFFFFFF;

    // ---- 触控板手势（NSEventType；只为在远程模式下吞掉，避免本机缩放 / 旋转 / 轻扫）----
    public const uint Rotate = 18;
    public const uint BeginGesture = 19;
    public const uint EndGesture = 20;
    public const uint Gesture = 29;
    public const uint Magnify = 30;
    public const uint Swipe = 31;
    public const uint SmartMagnify = 32;

    // ---- CGEventField ----
    public const uint FieldClickState = 1;
    public const uint FieldButtonNumber = 3;
    public const uint FieldDeltaX = 4;
    public const uint FieldDeltaY = 5;
    public const uint FieldAutorepeat = 8;
    public const uint FieldKeycode = 9;
    public const uint FieldScrollDeltaAxis1 = 11;
    public const uint FieldScrollDeltaAxis2 = 12;
    public const uint FieldSourceUserData = 42;
    public const uint FieldScrollIsContinuous = 88;
    public const uint FieldScrollPointDeltaAxis1 = 96;
    public const uint FieldScrollPointDeltaAxis2 = 97;

    // ---- CGEventFlags（与设备无关）----
    public const ulong FlagAlphaShift = 0x00010000;
    public const ulong FlagShift = 0x00020000;
    public const ulong FlagControl = 0x00040000;
    public const ulong FlagAlternate = 0x00080000;
    public const ulong FlagCommand = 0x00100000;
    public const ulong FlagNumericPad = 0x00200000;
    public const ulong FlagSecondaryFn = 0x00800000;
    public const ulong FlagNonCoalesced = 0x00000100;

    // ---- 设备相关标志位（IOLLEvent.h NX_DEVICE*，区分左右）----
    public const ulong DeviceLeftControl = 0x00000001;
    public const ulong DeviceLeftShift = 0x00000002;
    public const ulong DeviceRightShift = 0x00000004;
    public const ulong DeviceLeftCommand = 0x00000008;
    public const ulong DeviceRightCommand = 0x00000010;
    public const ulong DeviceLeftAlternate = 0x00000020;
    public const ulong DeviceRightAlternate = 0x00000040;
    public const ulong DeviceRightControl = 0x00002000;

    // ---- CGMouseButton ----
    public const uint ButtonLeft = 0;
    public const uint ButtonRight = 1;
    public const uint ButtonCenter = 2;

    /// <summary>本插件注入事件的签名（"MSHR"），写在 kCGEventSourceUserData；与 Windows 版 dwExtraInfo 签名相同。</summary>
    public const long InjectedSignature = 0x4D534852;

    /// <summary>CGEventMaskBit。</summary>
    public static ulong Mask(uint type) => type < 64 ? 1UL << (int)type : 0;

    /// <summary>事件监听关心的事件：鼠标移动 / 拖动 / 各按键 / 滚轮 / 键盘 / 修饰键，以及触控板手势（远程模式下吞掉）。</summary>
    public static ulong ListenMask { get; } =
        Mask(LeftMouseDown) | Mask(LeftMouseUp) | Mask(RightMouseDown) | Mask(RightMouseUp) |
        Mask(MouseMoved) | Mask(LeftMouseDragged) | Mask(RightMouseDragged) |
        Mask(KeyDown) | Mask(KeyUp) | Mask(FlagsChanged) | Mask(ScrollWheel) |
        Mask(OtherMouseDown) | Mask(OtherMouseUp) | Mask(OtherMouseDragged) |
        Mask(Rotate) | Mask(BeginGesture) | Mask(EndGesture) | Mask(Gesture) | Mask(Magnify) | Mask(Swipe) | Mask(SmartMagnify);

    /// <summary>移动或拖动。</summary>
    public static bool IsPointerMove(uint type) => type is MouseMoved or LeftMouseDragged or RightMouseDragged or OtherMouseDragged;

    /// <summary>键盘按下 / 松开 / 修饰键变化。</summary>
    public static bool IsKeyboard(uint type) => type is KeyDown or KeyUp or FlagsChanged;
}

/// <summary>鼠标键与坐标换算。</summary>
public static class MacMouse
{
    /// <summary>
    /// 捕获：鼠标键事件 → 协议键号（1 左、2 右、3 中、4 侧键 1、5 侧键 2；0 表示不是鼠标键事件或没有对应键）。
    /// 其他键按 kCGMouseEventButtonNumber：2 → 中键、3 → 侧键 1、4 → 侧键 2。
    /// </summary>
    public static int ButtonFromEvent(uint type, long buttonNumber, out bool down)
    {
        down = type is MacEvents.LeftMouseDown or MacEvents.RightMouseDown or MacEvents.OtherMouseDown;
        return type switch
        {
            MacEvents.LeftMouseDown or MacEvents.LeftMouseUp => 1,
            MacEvents.RightMouseDown or MacEvents.RightMouseUp => 2,
            MacEvents.OtherMouseDown or MacEvents.OtherMouseUp => buttonNumber switch
            {
                2 => 3,
                3 => 4,
                4 => 5,
                _ => 0
            },
            _ => 0
        };
    }

    /// <summary>注入：协议键号 → 事件类型与 CGMouseButton（键号无效时类型为 0）。</summary>
    public static (uint Type, uint Button) ButtonEvent(int button, bool down) => button switch
    {
        1 => (down ? MacEvents.LeftMouseDown : MacEvents.LeftMouseUp, MacEvents.ButtonLeft),
        2 => (down ? MacEvents.RightMouseDown : MacEvents.RightMouseUp, MacEvents.ButtonRight),
        3 => (down ? MacEvents.OtherMouseDown : MacEvents.OtherMouseUp, MacEvents.ButtonCenter),
        4 => (down ? MacEvents.OtherMouseDown : MacEvents.OtherMouseUp, 3u),
        5 => (down ? MacEvents.OtherMouseDown : MacEvents.OtherMouseUp, 4u),
        _ => (0u, 0u)
    };

    /// <summary>
    /// 注入移动：有鼠标键按下时发对应的拖动事件（左键优先，其次右键、其他键），否则为普通移动。
    /// <paramref name="pressedMask"/> 为按下的协议键号位图（1 &lt;&lt; button）。
    /// </summary>
    public static (uint Type, uint Button) MoveEvent(int pressedMask)
    {
        if ((pressedMask & (1 << 1)) != 0) return (MacEvents.LeftMouseDragged, MacEvents.ButtonLeft);
        if ((pressedMask & (1 << 2)) != 0) return (MacEvents.RightMouseDragged, MacEvents.ButtonRight);
        for (int b = 3; b <= 5; b++)
        {
            if ((pressedMask & (1 << b)) != 0) return (MacEvents.OtherMouseDragged, (uint)(b - 1));
        }
        return (MacEvents.MouseMoved, MacEvents.ButtonLeft);
    }

    /// <summary>
    /// 事件位置（全局点，可能带小数）→ 输入坐标整数：向下取整（1511.6 属于第 1511 列，-0.5 属于左侧显示器的 -1 列），
    /// 与显示器矩形的包含判断一致。
    /// </summary>
    public static int ToInputCoordinate(double value)
    {
        if (!double.IsFinite(value)) return 0;
        return (int)Math.Clamp(Math.Floor(value), int.MinValue, int.MaxValue);
    }

    /// <summary>
    /// 远程模式：事件位置（全局点）是否已离开停放点 (<paramref name="parkX"/>, <paramref name="parkY"/>)，按 <see cref="ToInputCoordinate"/>
    /// 取整后比较。关联断开生效时事件位置恒为停放点（返回 false）；不生效时光标随鼠标移动（返回 true，需要放回）。
    /// </summary>
    public static bool IsAwayFromPark(double x, double y, int parkX, int parkY) =>
        ToInputCoordinate(x) != parkX || ToInputCoordinate(y) != parkY;
}

/// <summary>
/// 滚轮换算。协议：120 = 一格，垂直向上（远离用户）为正，水平向右为正。
/// macOS：第一轴（垂直）正值为向上滚动；第二轴（水平）正值为向左滚动，与协议相反。
/// 事件监听看到的数值已按“自然滚动”设置处理过，原样换算即可保证对方的滚动方向与本机一致。
/// </summary>
public static class MacScroll
{
    /// <summary>注入：协议一格 = 3 行（与 Windows 默认“一次滚动 3 行”相当；macOS 一行明显比 Windows 一格小）。</summary>
    public const double LinesPerNotch = 3;

    /// <summary>捕获：分段滚轮（普通鼠标）一行 = 协议一格。</summary>
    public const int UnitsPerLine = 120;

    /// <summary>捕获：连续滚动（触控板、妙控鼠标）1 点 = 2 个协议单位（约 60 点为一格，接近 Windows 一格的滚动距离）。</summary>
    public const double UnitsPerPoint = 2;

    /// <summary>
    /// 捕获：一个轴的滚动量 → 协议值（未取整，由 <see cref="FractionAccumulator"/> 累积）。
    /// 连续滚动按点数换算；分段滚轮按行数，行数为 0 时退回点数。
    /// </summary>
    public static double ToProtocol(bool continuous, long lines, double points, bool horizontal)
    {
        if (!double.IsFinite(points)) points = 0;
        double value = continuous || lines == 0 ? points * UnitsPerPoint : lines * (double)UnitsPerLine;
        return horizontal ? -value : value;
    }

    /// <summary>注入：协议值 → 行数（未取整，由 <see cref="FractionAccumulator"/> 累积）；水平轴取反。</summary>
    public static double ToLines(int delta, bool horizontal)
    {
        double lines = delta * LinesPerNotch / 120.0;
        return horizontal ? -lines : lines;
    }
}

/// <summary>
/// 把小数增量累积成整数输出，余数留到下次；方向反转时丢弃余数（避免反向时先抵消旧余数造成迟滞）。
/// 不是线程安全的：每个使用者在自己的线程 / 锁内调用。
/// </summary>
public sealed class FractionAccumulator
{
    private double _rest;

    /// <summary>当前余数（测试用）。</summary>
    public double Rest => _rest;

    /// <summary>累加 <paramref name="value"/>，返回可以输出的整数部分。</summary>
    public int Add(double value)
    {
        if (!double.IsFinite(value) || value == 0) return 0;
        if (_rest != 0 && Math.Sign(_rest) != Math.Sign(value)) _rest = 0;
        double total = _rest + value;
        double whole = Math.Clamp(Math.Truncate(total), -1_000_000_000, 1_000_000_000);
        _rest = total - whole;
        if (Math.Abs(_rest) >= 1) _rest = 0;
        return (int)whole;
    }

    public void Reset() => _rest = 0;
}

/// <summary>
/// 注入鼠标键时的连击计数（kCGMouseEventClickState）：同一个键在 500 毫秒内、位置变化小于 4 点再次按下时次数加一，
/// 否则从 1 开始；松开事件使用对应按下时的次数。macOS 程序靠这个字段识别双击、三击。
/// 不是线程安全的：在注入器的锁内调用。
/// </summary>
public sealed class MacClickTracker
{
    public const long IntervalMs = 500;
    public const double MaxDistance = 4;

    private bool _has;
    private int _button;
    private long _time;
    private double _x, _y;
    private int _count;

    /// <summary>按下：返回本次的连击次数。</summary>
    public int Down(int button, double x, double y, long nowMs)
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
    public int Up(int button) => _has && button == _button ? _count : 1;
}

/// <summary>修饰键（kVK）与事件标志。</summary>
public static class MacModifiers
{
    public const int KeyRightCommand = 0x36;
    public const int KeyCommand = 0x37;
    public const int KeyShift = 0x38;
    public const int KeyCapsLock = 0x39;
    public const int KeyOption = 0x3A;
    public const int KeyControl = 0x3B;
    public const int KeyRightShift = 0x3C;
    public const int KeyRightOption = 0x3D;
    public const int KeyRightControl = 0x3E;
    public const int KeyFunction = 0x3F;

    /// <summary>
    /// 按住生效的修饰键（左右 Shift / Control / Option / Command）的标志位：
    /// <paramref name="general"/> 为与设备无关的类标志，<paramref name="device"/> 为本侧设备位，<paramref name="bothSides"/> 为左右两侧设备位。
    /// CapsLock（锁定键）与 Fn 不在其中。
    /// </summary>
    public static bool TryGetMasks(int keyCode, out ulong general, out ulong device, out ulong bothSides)
    {
        (general, device, bothSides) = keyCode switch
        {
            KeyShift => (MacEvents.FlagShift, MacEvents.DeviceLeftShift, MacEvents.DeviceLeftShift | MacEvents.DeviceRightShift),
            KeyRightShift => (MacEvents.FlagShift, MacEvents.DeviceRightShift, MacEvents.DeviceLeftShift | MacEvents.DeviceRightShift),
            KeyControl => (MacEvents.FlagControl, MacEvents.DeviceLeftControl, MacEvents.DeviceLeftControl | MacEvents.DeviceRightControl),
            KeyRightControl => (MacEvents.FlagControl, MacEvents.DeviceRightControl, MacEvents.DeviceLeftControl | MacEvents.DeviceRightControl),
            KeyOption => (MacEvents.FlagAlternate, MacEvents.DeviceLeftAlternate, MacEvents.DeviceLeftAlternate | MacEvents.DeviceRightAlternate),
            KeyRightOption => (MacEvents.FlagAlternate, MacEvents.DeviceRightAlternate, MacEvents.DeviceLeftAlternate | MacEvents.DeviceRightAlternate),
            KeyCommand => (MacEvents.FlagCommand, MacEvents.DeviceLeftCommand, MacEvents.DeviceLeftCommand | MacEvents.DeviceRightCommand),
            KeyRightCommand => (MacEvents.FlagCommand, MacEvents.DeviceRightCommand, MacEvents.DeviceLeftCommand | MacEvents.DeviceRightCommand),
            _ => (0UL, 0UL, 0UL)
        };
        return general != 0;
    }

    /// <summary>是否为按住生效的修饰键。</summary>
    public static bool IsHeldModifier(int keyCode) => TryGetMasks(keyCode, out _, out _, out _);

    /// <summary>
    /// flagsChanged 事件：判断 <paramref name="keyCode"/> 对应的修饰键现在是否按下。
    /// 类标志已清除 → 松开；事件带左右设备位 → 按本侧设备位；都没有（部分合成事件）→ 与之前的状态相反。
    /// </summary>
    public static bool IsPressed(int keyCode, ulong flags, bool wasDown)
    {
        if (!TryGetMasks(keyCode, out var general, out var device, out var bothSides)) return !wasDown;
        if ((flags & general) == 0) return false;
        if ((flags & bothSides) != 0) return (flags & device) != 0;
        return !wasDown;
    }

    /// <summary>注入：按下的键（只看其中的修饰键）与 CapsLock 状态 → 事件标志（含左右设备位）。</summary>
    public static ulong FlagsFor(IEnumerable<int> pressedKeyCodes, bool capsLock)
    {
        ulong flags = MacEvents.FlagNonCoalesced;
        foreach (var code in pressedKeyCodes)
        {
            if (TryGetMasks(code, out var general, out var device, out _)) flags |= general | device;
        }
        if (capsLock) flags |= MacEvents.FlagAlphaShift;
        return flags;
    }

    /// <summary>
    /// 键本身附带的标志（与真实键盘一致）：方向键带 NumericPad + Fn；F1~F20 与 Help / Home / End / PageUp / PageDown / 向前删除带 Fn；
    /// 小键盘键带 NumericPad。部分程序（如 Java 程序、终端）依赖这些标志识别按键。
    /// </summary>
    public static ulong KeyFlags(int keyCode) => keyCode switch
    {
        >= 0x7B and <= 0x7E => MacEvents.FlagNumericPad | MacEvents.FlagSecondaryFn,
        0x7A or 0x78 or 0x63 or 0x76 or 0x60 or 0x61 or 0x62 or 0x64 or 0x65 or 0x6D or 0x67 or 0x6F
            or 0x69 or 0x6B or 0x71 or 0x6A or 0x40 or 0x4F or 0x50 or 0x5A
            or 0x72 or 0x73 or 0x74 or 0x75 or 0x77 or 0x79 => MacEvents.FlagSecondaryFn,
        0x41 or 0x43 or 0x45 or 0x47 or 0x4B or 0x4C or 0x4E or 0x51 or 0x5F
            or (>= 0x52 and <= 0x59) or 0x5B or 0x5C => MacEvents.FlagNumericPad,
        _ => 0
    };
}

/// <summary>
/// 捕获端的修饰键状态：macOS 的修饰键不产生 keyDown / keyUp，只产生 flagsChanged（带键码与变化后的标志），
/// 这里把它还原成协议里的按下 / 松开（与 Windows 低级键盘钩子一致）。
/// <list type="bullet">
/// <item>左右 Shift / Control / Option / Command：按 <see cref="MacModifiers.IsPressed"/> 判断；</item>
/// <item>CapsLock：每次切换只有一个 flagsChanged，上报一次按下 + 松开（对方按一次 CapsLock）；</item>
/// <item>Fn 等协议中没有的键忽略；</item>
/// <item>按事件标志核对其他已记录为按下的修饰键（监听被系统临时停用时可能漏掉松开），已松开的补报松开，避免对方卡键。</item>
/// </list>
/// 不是线程安全的：只在输入线程上使用。
/// </summary>
public sealed class MacModifierTracker
{
    private readonly HashSet<int> _down = [];

    /// <summary>当前记录为按下的修饰键（kVK）。</summary>
    public IReadOnlyCollection<int> Down => _down;

    /// <summary>处理一个 flagsChanged 事件，返回要上报的按键变化（按顺序）。</summary>
    public List<(KeyStroke Key, bool Down)> OnFlagsChanged(int keyCode, ulong flags)
    {
        var changes = Reconcile(flags, except: keyCode);
        if (keyCode == MacModifiers.KeyCapsLock)
        {
            if (KeyCodes.FromMacKeyCode(keyCode) is { } caps)
            {
                changes.Add((caps, true));
                changes.Add((caps, false));
            }
            return changes;
        }
        if (!MacModifiers.IsHeldModifier(keyCode)) return changes;

        bool wasDown = _down.Contains(keyCode);
        bool down = MacModifiers.IsPressed(keyCode, flags, wasDown);
        if (down == wasDown) return changes;
        if (down) _down.Add(keyCode);
        else _down.Remove(keyCode);
        if (KeyCodes.FromMacKeyCode(keyCode) is { } key) changes.Add((key, down));
        return changes;
    }

    /// <summary>
    /// 按事件标志核对已记录为按下的修饰键，返回需要补报的松开。类标志已清除，或事件带左右设备位而本侧设备位已清除时视为已松开；
    /// 事件不带设备位（部分合成事件）时无法区分左右，保持原状。
    /// </summary>
    public List<(KeyStroke Key, bool Down)> Reconcile(ulong flags, int except = -1)
    {
        var changes = new List<(KeyStroke, bool)>();
        if (_down.Count == 0) return changes;
        foreach (var code in _down.ToArray())
        {
            if (code == except || !MacModifiers.TryGetMasks(code, out var general, out var device, out var bothSides)) continue;
            bool released = (flags & general) == 0 || ((flags & bothSides) != 0 && (flags & device) == 0);
            if (!released) continue;
            _down.Remove(code);
            if (KeyCodes.FromMacKeyCode(code) is { } key) changes.Add((key, false));
        }
        return changes;
    }

    public void Reset() => _down.Clear();
}
