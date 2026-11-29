// =====================================================================================
// macOS 键鼠注入（被控方，CGEventPost）。
//   - 事件源：CGEventSourceCreate(kCGEventSourceStateHIDSystemState)，用户数据设为 0x4D534852（"MSHR"），每个事件也写入
//     kCGEventSourceUserData，本机 MacInputCapture 据此忽略；本机事件抑制间隔设为 0（默认 0.25 秒，会让本机鼠标在被控时
//     “动不了”，无法动一下收回控制权）。事件 CGEventPost(kCGHIDEventTap)，用完 CFRelease。
//   - IsAvailable：“辅助功能”权限（AXIsProcessTrusted，缓存 2 秒；未授权时系统会丢弃注入的事件）。
//   - 移动：全局点坐标；有鼠标键按下时发对应的拖动事件，并填写相对位移（部分程序读取它）。
//   - 鼠标键：1 左、2 右、3 中（其他键 2）、4 / 5 侧键（其他键 3 / 4），在最近一次注入的位置按下 / 松开；
//     按 Windows 规则（500 毫秒内、位置变化小于 4 点）累计 kCGMouseEventClickState，双击、三击才能生效（MacClickTracker）。
//   - 滚轮：CGEventCreateScrollWheelEvent2，以“行”为单位（程序按自己的行高滚动，与本机鼠标滚轮一致），一格 = 3 行，
//     不足一行的高精度增量累积到下次（MacScroll / FractionAccumulator）；协议向上 / 向右为正，macOS 第二轴向左为正，取反。
//   - 键盘：KeyCodes.ToMacKeyCode（扫描码 → kVK）→ CGEventCreateKeyboardEvent；没有对应键的忽略。
//     自行维护按下的键：修饰键（左右 Shift / Control / Option / Command）的标志写到之后的每个键盘与鼠标事件上，
//     否则 Command+C、Shift+点击等组合在部分程序中无效；同一个键再次按下时标记为自动重复。
//     CapsLock：发出按键事件，并在之后事件的标志上切换大写锁定（与本机实际状态异或），使对方的 CapsLock 在本机生效。
//   - 原语会被多个线程并发调用：全部在一个锁内进行（只做事件创建与投递，很快），保证事件顺序。
//   - 非 macOS（只在单元测试中构造）不调用任何系统框架，IsAvailable 为 false。
// =====================================================================================

using System.Runtime.Versioning;

namespace MouseShare.Platform.MacOS;

/// <summary>macOS 键鼠注入（CGEventPost）。</summary>
public sealed class MacInputInjector : InjectorBase, IDisposable
{
    private const long TrustCacheMs = 2000;

    private readonly object _lock = new();
    private readonly HashSet<int> _keysDown = [];
    private readonly MacClickTracker _clicks = new();
    private readonly FractionAccumulator _wheelV = new();
    private readonly FractionAccumulator _wheelH = new();

    private IntPtr _source;
    private bool _disposed;
    private bool _capsToggled;
    private int _buttons; // 按下的鼠标键（1 << button）
    private double _x, _y;
    private bool _hasPosition;

    private long _trustCheckedAt;
    private bool _trustChecked;
    private volatile bool _trusted;

    public override bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return false;
            try
            {
                if (!MacNative.IsAvailable || !IsTrusted()) return false;
                lock (_lock) return !_disposed && EnsureSource() != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }
    }

    protected override void InjectMove(int x, int y)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            lock (_lock) MoveCore(x, y);
        }
        catch
        {
        }
    }

    protected override void InjectButton(int button, bool down)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            lock (_lock) ButtonCore(button, down);
        }
        catch
        {
        }
    }

    protected override void InjectWheel(int delta, bool horizontal)
    {
        if (!OperatingSystem.IsMacOS() || delta == 0) return;
        try
        {
            lock (_lock) WheelCore(delta, horizontal);
        }
        catch
        {
        }
    }

    protected override void InjectKey(KeyStroke key, bool down)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            lock (_lock) KeyCore(key, down);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_source != IntPtr.Zero && OperatingSystem.IsMacOS()) MacNative.CFRelease(_source);
            }
            catch
            {
            }
            _source = IntPtr.Zero;
        }
    }

    // ---------------- 实现（锁内） ----------------

    [SupportedOSPlatform("macos")]
    private bool IsTrusted()
    {
        long now = Environment.TickCount64;
        if (!Volatile.Read(ref _trustChecked) || now - Interlocked.Read(ref _trustCheckedAt) >= TrustCacheMs)
        {
            _trusted = MacNative.AXIsProcessTrusted() != 0;
            Interlocked.Exchange(ref _trustCheckedAt, now);
            Volatile.Write(ref _trustChecked, true);
        }
        return _trusted;
    }

    [SupportedOSPlatform("macos")]
    private IntPtr EnsureSource()
    {
        if (_disposed) return IntPtr.Zero;
        if (_source != IntPtr.Zero) return _source;
        if (!MacNative.IsAvailable) return IntPtr.Zero;
        var source = MacNative.CGEventSourceCreate(MacNative.SourceStateHidSystem);
        if (source == IntPtr.Zero) return IntPtr.Zero; // 下次再试
        MacNative.CGEventSourceSetUserData(source, MacEvents.InjectedSignature);
        MacNative.CGEventSourceSetLocalEventsSuppressionInterval(source, 0);
        _source = source;
        return source;
    }

    [SupportedOSPlatform("macos")]
    private void MoveCore(int x, int y)
    {
        var source = EnsureSource();
        if (source == IntPtr.Zero) return;
        var (type, button) = MacMouse.MoveEvent(_buttons);
        var ev = MacNative.CGEventCreateMouseEvent(source, type, new CGPoint(x, y), button);
        if (ev == IntPtr.Zero) return;
        try
        {
            if (_hasPosition)
            {
                MacNative.CGEventSetIntegerValueField(ev, MacEvents.FieldDeltaX, (long)Math.Round(x - _x));
                MacNative.CGEventSetIntegerValueField(ev, MacEvents.FieldDeltaY, (long)Math.Round(y - _y));
            }
            Post(ev, CurrentFlags());
        }
        finally
        {
            MacNative.CFRelease(ev);
        }
        _x = x;
        _y = y;
        _hasPosition = true;
    }

    [SupportedOSPlatform("macos")]
    private void ButtonCore(int button, bool down)
    {
        var (type, cgButton) = MacMouse.ButtonEvent(button, down);
        if (type == 0) return;
        var source = EnsureSource();
        if (source == IntPtr.Zero) return;

        var position = _hasPosition ? new CGPoint(_x, _y) : CurrentLocation();
        int clicks = down ? _clicks.Down(button, position.X, position.Y, Environment.TickCount64) : _clicks.Up(button);
        if (down) _buttons |= 1 << button;
        else _buttons &= ~(1 << button);

        var ev = MacNative.CGEventCreateMouseEvent(source, type, position, cgButton);
        if (ev == IntPtr.Zero) return;
        try
        {
            MacNative.CGEventSetIntegerValueField(ev, MacEvents.FieldClickState, clicks);
            if (button >= 3) MacNative.CGEventSetIntegerValueField(ev, MacEvents.FieldButtonNumber, cgButton);
            Post(ev, CurrentFlags());
        }
        finally
        {
            MacNative.CFRelease(ev);
        }
    }

    [SupportedOSPlatform("macos")]
    private void WheelCore(int delta, bool horizontal)
    {
        int lines = (horizontal ? _wheelH : _wheelV).Add(MacScroll.ToLines(delta, horizontal));
        if (lines == 0) return;
        var source = EnsureSource();
        if (source == IntPtr.Zero) return;
        var ev = MacNative.CGEventCreateScrollWheelEvent2(source, MacNative.ScrollUnitLine, 2, horizontal ? 0 : lines, horizontal ? lines : 0, 0);
        if (ev == IntPtr.Zero) return;
        try
        {
            Post(ev, CurrentFlags());
        }
        finally
        {
            MacNative.CFRelease(ev);
        }
    }

    [SupportedOSPlatform("macos")]
    private void KeyCore(KeyStroke key, bool down)
    {
        if (KeyCodes.ToMacKeyCode(key) is not { } code) return;
        var source = EnsureSource();
        if (source == IntPtr.Zero) return;

        bool repeat = down && _keysDown.Contains(code);
        if (down) _keysDown.Add(code);
        else _keysDown.Remove(code);
        if (code == MacModifiers.KeyCapsLock && down && !repeat) _capsToggled = !_capsToggled;

        var ev = MacNative.CGEventCreateKeyboardEvent(source, (ushort)code, (byte)(down ? 1 : 0));
        if (ev == IntPtr.Zero) return;
        try
        {
            if (repeat) MacNative.CGEventSetIntegerValueField(ev, MacEvents.FieldAutorepeat, 1);
            Post(ev, CurrentFlags() | MacModifiers.KeyFlags(code));
        }
        finally
        {
            MacNative.CFRelease(ev);
        }
    }

    /// <summary>注入事件的标志：按下的修饰键 + 大写锁定（本机实际状态与对方切换次数的异或）。</summary>
    [SupportedOSPlatform("macos")]
    private ulong CurrentFlags()
    {
        bool systemCaps = (MacNative.CGEventSourceFlagsState(MacNative.SourceStateHidSystem) & MacEvents.FlagAlphaShift) != 0;
        return MacModifiers.FlagsFor(_keysDown, systemCaps ^ _capsToggled);
    }

    [SupportedOSPlatform("macos")]
    private static void Post(IntPtr ev, ulong flags)
    {
        MacNative.CGEventSetIntegerValueField(ev, MacEvents.FieldSourceUserData, MacEvents.InjectedSignature);
        MacNative.CGEventSetFlags(ev, flags);
        MacNative.CGEventPost(MacNative.HidEventTap, ev);
    }

    [SupportedOSPlatform("macos")]
    private static CGPoint CurrentLocation()
    {
        var ev = MacNative.CGEventCreate(IntPtr.Zero);
        if (ev == IntPtr.Zero) return default;
        try
        {
            return MacNative.CGEventGetLocation(ev);
        }
        finally
        {
            MacNative.CFRelease(ev);
        }
    }
}
