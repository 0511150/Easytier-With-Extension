// ============================================================================================
// macOS 远控注入（CoreGraphics CGEventPost）：
//   - 事件源：CGEventSourceCreate(kCGEventSourceStateHIDSystemState)，本机事件抑制间隔设为 0
//     （默认 0.25 秒，会让本机键鼠在每次注入后短暂失灵；Windows 的 SendInput 没有这种抑制）。
//     事件 CGEventPost(kCGHIDEventTap) 后 CFRelease。
//   - 鼠标：RemoteInputDecoder.DecodeMouse 拆成动作。Move 把归一化坐标换算到目标显示器 CGDisplayBounds（全局“点”，不是像素）上；
//     有鼠标键按下时发对应的拖动事件，并填写相对位移。左 / 右为专用事件，中键与侧键为 Other 事件（按钮号 2 / 3 / 4）。
//     按键在最近一次注入的位置按下 / 松开（还没注入过移动时取当前光标位置），并按 500 毫秒 / 4 点累计
//     kCGMouseEventClickState，双击、三击才能生效。滚轮用 CGEventCreateScrollWheelEvent2（非变参版本），
//     以“行”为单位，一格 = 3 行，不足一行的高精度增量累积到下次；水平滚轮为第二轴（向左为正，取反）。
//   - 键盘：MacKeyMap（扫描码 → kVK）→ CGEventCreateKeyboardEvent；没有对应键的忽略。自行维护按下的键：
//     修饰键（Ctrl / Alt / Win → Control / Option / Command）的标志写到之后的每个键盘与鼠标事件上，
//     否则 Command+C、Shift+点击等组合在部分程序中无效；同一个键再次按下时标记为自动重复。
//     CapsLock：发出按键事件，并在之后事件的标志上切换大写锁定（与本机实际状态异或）。
//   - 未授予“辅助功能”权限（AXIsProcessTrusted，结果缓存 2 秒）时系统会丢弃注入的事件：直接不注入。
//   - 程序窗口共享首版不支持：窗口目标的鼠标事件忽略。
//   - 在多个观众的读线程上调用：全部在一个锁内进行（只做事件创建与投递，很快），保证事件顺序；不抛异常。
//   - 非 macOS（Windows 上的单元测试会直接构造并调用）为空操作，不加载任何系统框架。
// ============================================================================================

using System.Runtime.Versioning;

namespace ScreenShare.Platform.MacOS;

/// <summary>macOS（CGEventPost）键鼠注入。</summary>
public sealed class MacRemoteInputInjector : IRemoteInputInjector
{
    private const long TrustCacheMs = 2000;
    private const long DisplayCacheMs = 1000;

    private readonly object _lock = new();
    private readonly HashSet<int> _keysDown = [];
    private readonly MacClickCounter _clicks = new();
    private readonly MacFraction _wheelV = new();
    private readonly MacFraction _wheelH = new();

    private IntPtr _source;
    private bool _capsToggled;
    private int _buttons; // 按下的鼠标键位图（MacMouseEvents.ButtonBit）
    private double _x, _y;
    private bool _hasPosition;

    private long _trustCheckedAt;
    private bool _trustChecked;
    private bool _trusted;

    private long _displayResolvedAt;
    private long _displayKeyId;
    private string? _displayKeyDevice;
    private MacDisplayInfo? _display;

    public void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData)
    {
        if (!OperatingSystem.IsMacOS() || target is null || target.IsWindow) return;
        try
        {
            lock (_lock) MouseCore(target, sourceX, sourceY, flags, mouseData);
        }
        catch
        {
        }
    }

    public void InjectKey(ushort scanCode, bool extended, bool keyUp)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            lock (_lock) KeyCore(scanCode, extended, keyUp);
        }
        catch
        {
        }
    }

    // ---------------- 实现（锁内） ----------------

    [SupportedOSPlatform("macos")]
    private bool Ready()
    {
        if (!MacNative.IsAvailable || !IsTrusted()) return false;
        if (_source != IntPtr.Zero) return true;
        var source = MacNative.CGEventSourceCreate(MacNative.SourceStateHidSystem);
        if (source == IntPtr.Zero) return false; // 下次再试
        MacNative.CGEventSourceSetLocalEventsSuppressionInterval(source, 0);
        _source = source;
        return true;
    }

    [SupportedOSPlatform("macos")]
    private bool IsTrusted()
    {
        long now = Environment.TickCount64;
        if (!_trustChecked || now - _trustCheckedAt >= TrustCacheMs)
        {
            // 无法判断（null）时照常注入：系统若不允许会自行丢弃
            _trusted = MacNative.IsProcessTrusted() != false;
            _trustCheckedAt = now;
            _trustChecked = true;
        }
        return _trusted;
    }

    [SupportedOSPlatform("macos")]
    private void MouseCore(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData)
    {
        var actions = RemoteInputDecoder.DecodeMouse(flags, mouseData);
        if (actions.Count == 0 || !Ready()) return;
        foreach (var action in actions)
        {
            switch (action.Kind)
            {
                case RemoteMouseActionKind.Move:
                    if (ResolveDisplay(target) is { } display)
                    {
                        var (x, y) = MacDisplays.ToGlobalPoint(display.X, display.Y, display.Width, display.Height, sourceX, sourceY);
                        PostMove(x, y);
                    }
                    break;
                case RemoteMouseActionKind.ButtonDown:
                case RemoteMouseActionKind.ButtonUp:
                    PostButton(action.Button, action.Kind == RemoteMouseActionKind.ButtonDown);
                    break;
                case RemoteMouseActionKind.Wheel:
                    PostWheel(action.WheelDelta, horizontal: false);
                    break;
                case RemoteMouseActionKind.HorizontalWheel:
                    PostWheel(action.WheelDelta, horizontal: true);
                    break;
            }
        }
    }

    /// <summary>目标显示器（按 ID，再按设备名；结果缓存 1 秒，显示器排列变化后很快跟上）。</summary>
    [SupportedOSPlatform("macos")]
    private MacDisplayInfo? ResolveDisplay(VideoCaptureTarget target)
    {
        long now = Environment.TickCount64;
        if (_display is not null && _displayKeyId == target.MonitorId && _displayKeyDevice == target.MonitorDevice
            && now - _displayResolvedAt < DisplayCacheMs)
        {
            return _display;
        }
        _display = MacDisplays.Resolve(MacDisplays.Enumerate(), target.MonitorId, target.MonitorDevice);
        _displayKeyId = target.MonitorId;
        _displayKeyDevice = target.MonitorDevice;
        _displayResolvedAt = now;
        return _display;
    }

    [SupportedOSPlatform("macos")]
    private void PostMove(double x, double y)
    {
        var (type, button) = MacMouseEvents.MoveEvent(_buttons);
        var ev = MacNative.CGEventCreateMouseEvent(_source, type, new CGPoint(x, y), button);
        if (ev == IntPtr.Zero) return;
        try
        {
            if (_hasPosition)
            {
                MacNative.CGEventSetIntegerValueField(ev, MacEventTypes.FieldDeltaX, (long)Math.Round(x - _x));
                MacNative.CGEventSetIntegerValueField(ev, MacEventTypes.FieldDeltaY, (long)Math.Round(y - _y));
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
    private void PostButton(RemoteMouseButton button, bool down)
    {
        if (!_hasPosition)
        {
            var current = MacNative.CurrentCursorLocation();
            _x = current.X;
            _y = current.Y;
            _hasPosition = true;
        }
        int clicks = down ? _clicks.Down(button, _x, _y, Environment.TickCount64) : _clicks.Up(button);
        int bit = MacMouseEvents.ButtonBit(button);
        _buttons = down ? _buttons | bit : _buttons & ~bit;

        var (type, cgButton) = MacMouseEvents.ButtonEvent(button, down);
        var ev = MacNative.CGEventCreateMouseEvent(_source, type, new CGPoint(_x, _y), cgButton);
        if (ev == IntPtr.Zero) return;
        try
        {
            MacNative.CGEventSetIntegerValueField(ev, MacEventTypes.FieldClickState, clicks);
            if (cgButton >= MacEventTypes.ButtonCenter)
            {
                MacNative.CGEventSetIntegerValueField(ev, MacEventTypes.FieldButtonNumber, cgButton);
            }
            Post(ev, CurrentFlags());
        }
        finally
        {
            MacNative.CFRelease(ev);
        }
    }

    [SupportedOSPlatform("macos")]
    private void PostWheel(int delta, bool horizontal)
    {
        int lines = (horizontal ? _wheelH : _wheelV).Add(MacScrollMath.ToLines(delta, horizontal));
        if (lines == 0) return;
        var ev = MacNative.CGEventCreateScrollWheelEvent2(_source, MacEventTypes.ScrollUnitLine, 2, horizontal ? 0 : lines, horizontal ? lines : 0, 0);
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
    private void KeyCore(ushort scanCode, bool extended, bool keyUp)
    {
        if (MacKeyMap.ToMacKeyCode(scanCode, extended) is not { } code) return;
        if (!Ready()) return;

        bool down = !keyUp;
        bool repeat = down && _keysDown.Contains(code);
        if (down) _keysDown.Add(code);
        else _keysDown.Remove(code);
        if (code == MacKeyMap.CapsLock && down && !repeat) _capsToggled = !_capsToggled;

        var ev = MacNative.CGEventCreateKeyboardEvent(_source, (ushort)code, (byte)(down ? 1 : 0));
        if (ev == IntPtr.Zero) return;
        try
        {
            if (repeat) MacNative.CGEventSetIntegerValueField(ev, MacEventTypes.FieldAutorepeat, 1);
            Post(ev, CurrentFlags() | MacModifierFlags.KeyFlags(code));
        }
        finally
        {
            MacNative.CFRelease(ev);
        }
    }

    /// <summary>注入事件的标志：按下的修饰键 + 大写锁定（本机实际状态与远端切换次数的异或）。</summary>
    [SupportedOSPlatform("macos")]
    private ulong CurrentFlags()
    {
        bool systemCaps = (MacNative.CGEventSourceFlagsState(MacNative.SourceStateHidSystem) & MacEventTypes.FlagAlphaShift) != 0;
        return MacModifierFlags.FlagsFor(_keysDown, systemCaps ^ _capsToggled);
    }

    [SupportedOSPlatform("macos")]
    private static void Post(IntPtr ev, ulong flags)
    {
        MacNative.CGEventSetFlags(ev, flags);
        MacNative.CGEventPost(MacNative.HidEventTap, ev);
    }
}
