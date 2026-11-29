using MouseShare.Engine;
using MouseShare.Platform;
using MouseShare.Platform.MacOS;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>共享鼠标 macOS 实现的纯逻辑：kVK ↔ 扫描码、修饰键、鼠标键、滚轮、连击、坐标换算、识别脚本、能力判断，以及非 macOS 上的降级。</summary>
public class MouseShareMacTests
{
    // ---------------- 键码 ----------------

    /// <summary>Apple 键盘（ANSI / ISO / JIS）上全部 kVK 与协议键的对应（Events.h）。</summary>
    private static readonly Dictionary<int, string> MacKeys = new()
    {
        [0x00] = "KeyA", [0x01] = "KeyS", [0x02] = "KeyD", [0x03] = "KeyF", [0x04] = "KeyH", [0x05] = "KeyG",
        [0x06] = "KeyZ", [0x07] = "KeyX", [0x08] = "KeyC", [0x09] = "KeyV", [0x0A] = "IntlBackslash", [0x0B] = "KeyB",
        [0x0C] = "KeyQ", [0x0D] = "KeyW", [0x0E] = "KeyE", [0x0F] = "KeyR", [0x10] = "KeyY", [0x11] = "KeyT",
        [0x12] = "Digit1", [0x13] = "Digit2", [0x14] = "Digit3", [0x15] = "Digit4", [0x16] = "Digit6", [0x17] = "Digit5",
        [0x18] = "Equal", [0x19] = "Digit9", [0x1A] = "Digit7", [0x1B] = "Minus", [0x1C] = "Digit8", [0x1D] = "Digit0",
        [0x1E] = "BracketRight", [0x1F] = "KeyO", [0x20] = "KeyU", [0x21] = "BracketLeft", [0x22] = "KeyI", [0x23] = "KeyP",
        [0x24] = "Enter", [0x25] = "KeyL", [0x26] = "KeyJ", [0x27] = "Quote", [0x28] = "KeyK", [0x29] = "Semicolon",
        [0x2A] = "Backslash", [0x2B] = "Comma", [0x2C] = "Slash", [0x2D] = "KeyN", [0x2E] = "KeyM", [0x2F] = "Period",
        [0x30] = "Tab", [0x31] = "Space", [0x32] = "Backquote", [0x33] = "Backspace", [0x35] = "Escape",
        [0x36] = "MetaRight", [0x37] = "MetaLeft", [0x38] = "ShiftLeft", [0x39] = "CapsLock", [0x3A] = "AltLeft",
        [0x3B] = "ControlLeft", [0x3C] = "ShiftRight", [0x3D] = "AltRight", [0x3E] = "ControlRight",
        [0x40] = "F17", [0x41] = "NumpadDecimal", [0x43] = "NumpadMultiply", [0x45] = "NumpadAdd", [0x47] = "NumLock",
        [0x48] = "AudioVolumeUp", [0x49] = "AudioVolumeDown", [0x4A] = "AudioVolumeMute", [0x4B] = "NumpadDivide",
        [0x4C] = "NumpadEnter", [0x4E] = "NumpadSubtract", [0x4F] = "F18", [0x50] = "F19", [0x51] = "NumpadEqual",
        [0x52] = "Numpad0", [0x53] = "Numpad1", [0x54] = "Numpad2", [0x55] = "Numpad3", [0x56] = "Numpad4",
        [0x57] = "Numpad5", [0x58] = "Numpad6", [0x59] = "Numpad7", [0x5A] = "F20", [0x5B] = "Numpad8", [0x5C] = "Numpad9",
        [0x5D] = "IntlYen", [0x5E] = "IntlRo", [0x5F] = "NumpadComma",
        [0x60] = "F5", [0x61] = "F6", [0x62] = "F7", [0x63] = "F3", [0x64] = "F8", [0x65] = "F9", [0x66] = "Lang2",
        [0x67] = "F11", [0x68] = "Lang1", [0x69] = "F13", [0x6A] = "F16", [0x6B] = "F14", [0x6D] = "F10",
        [0x6E] = "ContextMenu", [0x6F] = "F12", [0x71] = "F15", [0x72] = "Insert", [0x73] = "Home", [0x74] = "PageUp",
        [0x75] = "Delete", [0x76] = "F4", [0x77] = "End", [0x78] = "F2", [0x79] = "PageDown", [0x7A] = "F1",
        [0x7B] = "ArrowLeft", [0x7C] = "ArrowRight", [0x7D] = "ArrowDown", [0x7E] = "ArrowUp"
    };

    [Fact]
    public void KeyCodes_EveryMacKey_MapsToProtocolAndBack()
    {
        for (int code = 0; code <= 0x7F; code++)
        {
            var stroke = KeyCodes.FromMacKeyCode(code);
            if (MacKeys.TryGetValue(code, out var name))
            {
                var def = KeyCodes.ByKeyName(name);
                Assert.NotNull(def);
                Assert.Equal(def!.Stroke, stroke);
                Assert.Equal(code, KeyCodes.ToMacKeyCode(def.Stroke));
            }
            else
            {
                // Fn（0x3F）与 Events.h 中未定义的键码没有对应键
                Assert.Null(stroke);
            }
        }
    }

    [Fact]
    public void KeyCodes_WindowsStrokes_ToMacKeyCodes()
    {
        // Windows 低级键盘钩子上报的形式（虚拟键码 + 扫描码 + 扩展标志）
        Assert.Equal(0x3B, KeyCodes.ToMacKeyCode(new KeyStroke(0xA2, 0x1D, false)));  // 左 Ctrl → Control
        Assert.Equal(0x3E, KeyCodes.ToMacKeyCode(new KeyStroke(0xA3, 0x1D, true)));   // 右 Ctrl
        Assert.Equal(0x08, KeyCodes.ToMacKeyCode(new KeyStroke(0x43, 0x2E, false)));  // C
        Assert.Equal(0x37, KeyCodes.ToMacKeyCode(new KeyStroke(0x5B, 0x5B, true)));   // 左 Win → Command
        Assert.Equal(0x36, KeyCodes.ToMacKeyCode(new KeyStroke(0x5C, 0x5C, true)));   // 右 Win → 右 Command
        Assert.Equal(0x3D, KeyCodes.ToMacKeyCode(new KeyStroke(0xA5, 0x38, true)));   // 右 Alt → 右 Option
        Assert.Equal(0x4C, KeyCodes.ToMacKeyCode(new KeyStroke(0x0D, 0x1C, true)));   // 小键盘回车
        Assert.Equal(0x24, KeyCodes.ToMacKeyCode(new KeyStroke(0x0D, 0x1C, false)));  // 主键盘回车
        Assert.Equal(0x75, KeyCodes.ToMacKeyCode(new KeyStroke(0x2E, 0x53, true)));   // Delete → 向前删除
        Assert.Equal(0x41, KeyCodes.ToMacKeyCode(new KeyStroke(0x6E, 0x53, false)));  // 小键盘 .
        Assert.Equal(0x47, KeyCodes.ToMacKeyCode(new KeyStroke(KeyCodes.VkNumLock, 0x45, true))); // NumLock → Clear
        Assert.Equal(0x38, KeyCodes.ToMacKeyCode(new KeyStroke(0x10, 0, false)));     // 只有虚拟键码的 Shift
        Assert.Equal(0x3C, KeyCodes.ToMacKeyCode(new KeyStroke(0xA1, 0x36, true)));   // 带扩展标志的右 Shift
        Assert.Null(KeyCodes.ToMacKeyCode(new KeyStroke(KeyCodes.VkPause, 0x45, false))); // Pause
        Assert.Null(KeyCodes.ToMacKeyCode(new KeyStroke(0x91, 0x46, false)));        // ScrollLock
        Assert.Null(KeyCodes.ToMacKeyCode(new KeyStroke(0xE7, 0, false)));           // VK_PACKET

        // macOS 捕获 → 协议：与 Windows 钩子一致
        Assert.Equal(new KeyStroke(0x5B, 0x5B, true), KeyCodes.FromMacKeyCode(0x37));
        Assert.Equal(new KeyStroke(0xA4, 0x38, false), KeyCodes.FromMacKeyCode(0x3A));
        Assert.Equal(new KeyStroke(0x14, 0x3A, false), KeyCodes.FromMacKeyCode(0x39));
        Assert.Equal(new KeyStroke(0x26, 0x48, true), KeyCodes.FromMacKeyCode(0x7E));
    }

    // ---------------- 修饰键 ----------------

    [Fact]
    public void Modifiers_IsPressed_UsesDeviceBitsOrToggles()
    {
        const ulong shiftL = MacEvents.FlagShift | MacEvents.DeviceLeftShift;
        const ulong shiftBoth = MacEvents.FlagShift | MacEvents.DeviceLeftShift | MacEvents.DeviceRightShift;
        Assert.True(MacModifiers.IsPressed(MacModifiers.KeyShift, shiftL, wasDown: false));
        Assert.False(MacModifiers.IsPressed(MacModifiers.KeyRightShift, shiftL, wasDown: false));
        Assert.True(MacModifiers.IsPressed(MacModifiers.KeyRightShift, shiftBoth, wasDown: false));
        Assert.False(MacModifiers.IsPressed(MacModifiers.KeyShift, MacEvents.FlagShift | MacEvents.DeviceRightShift, wasDown: true));
        Assert.False(MacModifiers.IsPressed(MacModifiers.KeyShift, 0, wasDown: true));

        // 合成事件没有设备位：与之前的状态相反
        Assert.True(MacModifiers.IsPressed(MacModifiers.KeyCommand, MacEvents.FlagCommand, wasDown: false));
        Assert.False(MacModifiers.IsPressed(MacModifiers.KeyRightCommand, MacEvents.FlagCommand, wasDown: true));

        Assert.True(MacModifiers.IsHeldModifier(MacModifiers.KeyRightControl));
        Assert.False(MacModifiers.IsHeldModifier(MacModifiers.KeyCapsLock));
        Assert.False(MacModifiers.IsHeldModifier(MacModifiers.KeyFunction));
        Assert.False(MacModifiers.IsHeldModifier(0x00));
    }

    [Fact]
    public void Modifiers_FlagsForInjection()
    {
        Assert.Equal(MacEvents.FlagNonCoalesced, MacModifiers.FlagsFor([], capsLock: false));
        var flags = MacModifiers.FlagsFor([MacModifiers.KeyCommand, 0x08, MacModifiers.KeyRightOption], capsLock: true);
        Assert.Equal(MacEvents.FlagNonCoalesced | MacEvents.FlagCommand | MacEvents.DeviceLeftCommand |
                     MacEvents.FlagAlternate | MacEvents.DeviceRightAlternate | MacEvents.FlagAlphaShift, flags);
        Assert.Equal(MacEvents.FlagNonCoalesced | MacEvents.FlagControl | MacEvents.DeviceRightControl,
            MacModifiers.FlagsFor([MacModifiers.KeyRightControl], capsLock: false));

        Assert.Equal(MacEvents.FlagNumericPad | MacEvents.FlagSecondaryFn, MacModifiers.KeyFlags(0x7E)); // ↑
        Assert.Equal(MacEvents.FlagSecondaryFn, MacModifiers.KeyFlags(0x7A));  // F1
        Assert.Equal(MacEvents.FlagSecondaryFn, MacModifiers.KeyFlags(0x75));  // 向前删除
        Assert.Equal(MacEvents.FlagNumericPad, MacModifiers.KeyFlags(0x52));   // 小键盘 0
        Assert.Equal(MacEvents.FlagNumericPad, MacModifiers.KeyFlags(0x4C));   // 小键盘回车
        Assert.Equal(0UL, MacModifiers.KeyFlags(0x00));                        // A
        Assert.Equal(0UL, MacModifiers.KeyFlags(0x24));                        // 回车
    }

    [Fact]
    public void ModifierTracker_RestoresPressAndRelease()
    {
        var t = new MacModifierTracker();
        var shiftL = KeyCodes.FromMacKeyCode(MacModifiers.KeyShift)!.Value;
        var shiftR = KeyCodes.FromMacKeyCode(MacModifiers.KeyRightShift)!.Value;
        var caps = KeyCodes.FromMacKeyCode(MacModifiers.KeyCapsLock)!.Value;
        var cmd = KeyCodes.FromMacKeyCode(MacModifiers.KeyCommand)!.Value;

        Assert.Equal([(shiftL, true)], t.OnFlagsChanged(MacModifiers.KeyShift, MacEvents.FlagShift | MacEvents.DeviceLeftShift));
        Assert.Equal([(shiftR, true)], t.OnFlagsChanged(MacModifiers.KeyRightShift,
            MacEvents.FlagShift | MacEvents.DeviceLeftShift | MacEvents.DeviceRightShift));
        // 重复的标志事件（状态未变）不上报
        Assert.Empty(t.OnFlagsChanged(MacModifiers.KeyRightShift, MacEvents.FlagShift | MacEvents.DeviceLeftShift | MacEvents.DeviceRightShift));
        Assert.Equal([(shiftL, false)], t.OnFlagsChanged(MacModifiers.KeyShift, MacEvents.FlagShift | MacEvents.DeviceRightShift));
        Assert.Equal([(shiftR, false)], t.OnFlagsChanged(MacModifiers.KeyRightShift, 0));
        Assert.Empty(t.Down);

        // CapsLock：每次切换上报一次按下 + 松开；Fn 忽略
        Assert.Equal([(caps, true), (caps, false)], t.OnFlagsChanged(MacModifiers.KeyCapsLock, MacEvents.FlagAlphaShift));
        Assert.Equal([(caps, true), (caps, false)], t.OnFlagsChanged(MacModifiers.KeyCapsLock, 0));
        Assert.Empty(t.OnFlagsChanged(MacModifiers.KeyFunction, MacEvents.FlagSecondaryFn));
        Assert.Empty(t.Down);

        // 没有设备位的合成事件：按状态切换
        Assert.Equal([(cmd, true)], t.OnFlagsChanged(MacModifiers.KeyCommand, MacEvents.FlagCommand));
        Assert.Equal([(cmd, false)], t.OnFlagsChanged(MacModifiers.KeyCommand, 0));

        // 漏掉了松开（监听被临时停用）：之后的事件按标志补报
        t.OnFlagsChanged(MacModifiers.KeyCommand, MacEvents.FlagCommand | MacEvents.DeviceLeftCommand);
        Assert.Empty(t.Reconcile(MacEvents.FlagCommand | MacEvents.DeviceLeftCommand));
        Assert.Equal([(cmd, false)], t.Reconcile(MacEvents.FlagNonCoalesced));
        t.OnFlagsChanged(MacModifiers.KeyCommand, MacEvents.FlagCommand | MacEvents.DeviceLeftCommand);
        Assert.Equal([(cmd, false), (shiftL, true)],
            t.OnFlagsChanged(MacModifiers.KeyShift, MacEvents.FlagShift | MacEvents.DeviceLeftShift));
        // 标志里没有设备位时无法区分左右，保持原状
        Assert.Empty(t.Reconcile(MacEvents.FlagShift));
        t.Reset();
        Assert.Empty(t.Down);
    }

    // ---------------- 鼠标 ----------------

    [Fact]
    public void Mouse_ButtonsBothWays()
    {
        Assert.Equal(1, MacMouse.ButtonFromEvent(MacEvents.LeftMouseDown, 0, out bool down));
        Assert.True(down);
        Assert.Equal(1, MacMouse.ButtonFromEvent(MacEvents.LeftMouseUp, 0, out down));
        Assert.False(down);
        Assert.Equal(2, MacMouse.ButtonFromEvent(MacEvents.RightMouseDown, 1, out down));
        Assert.True(down);
        Assert.Equal(3, MacMouse.ButtonFromEvent(MacEvents.OtherMouseDown, 2, out _));
        Assert.Equal(4, MacMouse.ButtonFromEvent(MacEvents.OtherMouseUp, 3, out down));
        Assert.False(down);
        Assert.Equal(5, MacMouse.ButtonFromEvent(MacEvents.OtherMouseDown, 4, out _));
        Assert.Equal(0, MacMouse.ButtonFromEvent(MacEvents.OtherMouseDown, 7, out _));
        Assert.Equal(0, MacMouse.ButtonFromEvent(MacEvents.MouseMoved, 0, out _));
        Assert.Equal(0, MacMouse.ButtonFromEvent(MacEvents.KeyDown, 0, out _));

        for (int button = 1; button <= 5; button++)
        {
            foreach (bool d in new[] { true, false })
            {
                var (type, cg) = MacMouse.ButtonEvent(button, d);
                Assert.Equal(button, MacMouse.ButtonFromEvent(type, cg, out bool back));
                Assert.Equal(d, back);
            }
        }
        Assert.Equal((MacEvents.OtherMouseDown, 2u), MacMouse.ButtonEvent(3, true));
        Assert.Equal(0u, MacMouse.ButtonEvent(0, true).Type);
        Assert.Equal(0u, MacMouse.ButtonEvent(6, false).Type);
    }

    [Fact]
    public void Mouse_DragTypeFollowsPressedButtons()
    {
        Assert.Equal((MacEvents.MouseMoved, MacEvents.ButtonLeft), MacMouse.MoveEvent(0));
        Assert.Equal((MacEvents.LeftMouseDragged, MacEvents.ButtonLeft), MacMouse.MoveEvent(1 << 1));
        Assert.Equal((MacEvents.LeftMouseDragged, MacEvents.ButtonLeft), MacMouse.MoveEvent((1 << 1) | (1 << 2)));
        Assert.Equal((MacEvents.RightMouseDragged, MacEvents.ButtonRight), MacMouse.MoveEvent(1 << 2));
        Assert.Equal((MacEvents.OtherMouseDragged, 2u), MacMouse.MoveEvent(1 << 3));
        Assert.Equal((MacEvents.OtherMouseDragged, 4u), MacMouse.MoveEvent(1 << 5));
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(1511.6, 1511)]
    [InlineData(1511.0, 1511)]
    [InlineData(-0.5, -1)]
    [InlineData(-1920.0, -1920)]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    public void Mouse_LocationToInputCoordinate(double value, int expected) =>
        Assert.Equal(expected, MacMouse.ToInputCoordinate(value));

    [Fact]
    public void ListenMask_CoversInputEvents()
    {
        uint[] wanted =
        [
            MacEvents.LeftMouseDown, MacEvents.LeftMouseUp, MacEvents.RightMouseDown, MacEvents.RightMouseUp,
            MacEvents.MouseMoved, MacEvents.LeftMouseDragged, MacEvents.RightMouseDragged, MacEvents.KeyDown, MacEvents.KeyUp,
            MacEvents.FlagsChanged, MacEvents.ScrollWheel, MacEvents.OtherMouseDown, MacEvents.OtherMouseUp,
            MacEvents.OtherMouseDragged, MacEvents.Gesture, MacEvents.Magnify
        ];
        foreach (var type in wanted) Assert.NotEqual(0UL, MacEvents.ListenMask & MacEvents.Mask(type));
        Assert.Equal(0UL, MacEvents.ListenMask & MacEvents.Mask(0));  // kCGEventNull
        Assert.Equal(0UL, MacEvents.ListenMask & MacEvents.Mask(14)); // NX_SYSDEFINED（媒体键）
        Assert.Equal(0UL, MacEvents.Mask(MacEvents.TapDisabledByTimeout));
        Assert.True(MacEvents.IsPointerMove(MacEvents.OtherMouseDragged));
        Assert.False(MacEvents.IsPointerMove(MacEvents.ScrollWheel));
        Assert.True(MacEvents.IsKeyboard(MacEvents.FlagsChanged));
        Assert.Equal(0x4D534852L, MacEvents.InjectedSignature);
    }

    // ---------------- 滚轮与累积 ----------------

    [Fact]
    public void Scroll_CaptureToProtocol()
    {
        // 普通滚轮：一行 = 一格；垂直向上为正，水平轴取反（macOS 第二轴向左为正）
        Assert.Equal(120, MacScroll.ToProtocol(false, 1, 10, horizontal: false));
        Assert.Equal(-360, MacScroll.ToProtocol(false, -3, -30, horizontal: false));
        Assert.Equal(-120, MacScroll.ToProtocol(false, 1, 10, horizontal: true));
        Assert.Equal(240, MacScroll.ToProtocol(false, -2, -20, horizontal: true));
        // 行数为 0 时退回点数；连续滚动（触控板）按点数
        Assert.Equal(6, MacScroll.ToProtocol(false, 0, 3, horizontal: false));
        Assert.Equal(10, MacScroll.ToProtocol(true, 1, 5, horizontal: false));
        Assert.Equal(-10, MacScroll.ToProtocol(true, 1, 5, horizontal: true));
        Assert.Equal(0, MacScroll.ToProtocol(true, 0, double.NaN, horizontal: false));
    }

    [Fact]
    public void Scroll_InjectionLines_AccumulateFractions()
    {
        Assert.Equal(3, MacScroll.ToLines(120, horizontal: false));
        Assert.Equal(-3, MacScroll.ToLines(-120, horizontal: false));
        Assert.Equal(-3, MacScroll.ToLines(120, horizontal: true)); // 向右 → macOS 第二轴负值
        Assert.Equal(1.5, MacScroll.ToLines(-60, horizontal: true));

        // 高精度滚轮 / 触控板：不足一行的增量累积
        var acc = new FractionAccumulator();
        Assert.Equal(0, acc.Add(MacScroll.ToLines(20, false)));
        Assert.Equal(1, acc.Add(MacScroll.ToLines(20, false)));
        Assert.Equal(0, acc.Add(MacScroll.ToLines(20, false)));
        Assert.Equal(1, acc.Add(MacScroll.ToLines(20, false)));
        Assert.Equal(3, acc.Add(MacScroll.ToLines(120, false)));
        // 方向反转时丢弃余数
        acc.Add(0.7);
        Assert.Equal(0, acc.Add(-0.5));
        Assert.Equal(-0.5, acc.Rest, 6);
        Assert.Equal(-1, acc.Add(-0.6));
        Assert.Equal(0, acc.Add(double.NaN));
        Assert.Equal(0, acc.Add(0));
        acc.Reset();
        Assert.Equal(0, acc.Rest);
    }

    [Fact]
    public void FractionAccumulator_RelativeMotion()
    {
        var acc = new FractionAccumulator();
        int total = 0;
        for (int i = 0; i < 10; i++) total += acc.Add(0.25);
        Assert.Equal(2, total);
        Assert.Equal(0.5, acc.Rest, 6);
        Assert.Equal(7, acc.Add(6.75));
        Assert.Equal(0.25, acc.Rest, 6);
        Assert.Equal(-3, acc.Add(-3.2));
    }

    // ---------------- 连击 ----------------

    [Fact]
    public void ClickTracker_CountsLikeWindows()
    {
        var c = new MacClickTracker();
        Assert.Equal(1, c.Down(1, 100, 100, 1000));
        Assert.Equal(1, c.Up(1));
        Assert.Equal(2, c.Down(1, 102, 99, 1300));   // 双击
        Assert.Equal(2, c.Up(1));
        Assert.Equal(3, c.Down(1, 101, 101, 1700));  // 三击（与上一次间隔 400 毫秒）
        Assert.Equal(1, c.Down(1, 101, 101, 2300));  // 超过 500 毫秒
        Assert.Equal(1, c.Down(1, 110, 101, 2400));  // 移动太远
        Assert.Equal(1, c.Down(2, 110, 101, 2500));  // 换了键
        Assert.Equal(1, c.Up(1));                    // 松开的不是最近按下的键
        Assert.Equal(2, c.Down(2, 110, 101, 2600));
        Assert.Equal(1, c.Down(2, 110, 101, 2000));  // 时间倒退
    }

    // ---------------- 显示器 ----------------

    [Fact]
    public void DisplayInfo_UsesPointsWithPhysicalPixels()
    {
        var retina = MacDisplayMath.ToDisplayInfo(1, "37D8832A-2D66-02CA-B9F7-8F30A301B230", 0, 0, 1512, 982, 3024, 1964, main: true, builtin: true);
        Assert.Equal("37D8832A-2D66-02CA-B9F7-8F30A301B230", retina.Id);
        Assert.Equal(MacDisplayMath.BuiltinName, retina.Name);
        Assert.Equal(new PixelRect(0, 0, 1512, 982), retina.Bounds);
        Assert.Equal((3024, 1964), (retina.PixelWidth, retina.PixelHeight));
        Assert.Equal(1, retina.Scale);
        Assert.True(retina.Primary);
        Assert.Equal(new LayoutRect(0, 0, 1512, 982), retina.LogicalBounds);

        // 主显示器左侧、略低的外接显示器：负坐标；没有 UUID 时用显示器 ID；拿不到像素时按点数
        var external = MacDisplayMath.ToDisplayInfo(69733378, null, -1920, 120.4, 1920, 1080, 0, 0, main: false, builtin: false);
        Assert.Equal("69733378", external.Id);
        Assert.Equal(MacDisplayMath.ExternalName, external.Name);
        Assert.Equal(new PixelRect(-1920, 120, 1920, 1080), external.Bounds);
        Assert.Equal((1920, 1080), (external.PixelWidth, external.PixelHeight));
        Assert.False(external.Primary);

        Assert.Equal(new PixelRect(1512, -540, 1280, 720), MacDisplayMath.ToDisplayInfo(2, " ", 1511.5, -539.5, 1279.6, 720, 2560, 1440, false, false).Bounds);
        Assert.Equal("2", MacDisplayMath.ToDisplayInfo(2, " ", 0, 0, 1, 1, 1, 1, false, false).Id);

        // 排列：主显示器在前；Retina 写出 pw / ph，界面显示 3024 × 1964（200%）；外接显示器与 Windows 版相同
        var monitors = DisplayMath.ToMonitorInfos([external, retina]);
        Assert.Equal(retina.Id, monitors[0].Id);
        Assert.Equal((1512, 982, 3024, 1964), (monitors[0].W, monitors[0].H, monitors[0].PixelW, monitors[0].PixelH));
        Assert.Equal(2.0, monitors[0].ResolutionScale, 6);
        Assert.Equal(1.0, monitors[0].Scale);
        Assert.Equal((0, 0), (monitors[1].PixelW, monitors[1].PixelH));
        Assert.Equal((-1920, 120), (monitors[1].X, monitors[1].Y));
    }

    [Fact]
    public void CocoaCoordinates_FlipAroundMainDisplay()
    {
        Assert.Equal(0, MacDisplayMath.ToCocoaY(new PixelRect(0, 0, 1512, 982), 982));
        Assert.Equal(982, MacDisplayMath.ToCocoaY(new PixelRect(0, -1080, 1920, 1080), 982));  // 主显示器上方
        Assert.Equal(-1080, MacDisplayMath.ToCocoaY(new PixelRect(0, 982, 1920, 1080), 982));  // 主显示器下方
        Assert.Equal(332, MacDisplayMath.ToCocoaY(new PixelRect(100, 300, 350, 350), 982));
    }

    // ---------------- 识别浮层 ----------------

    [Fact]
    public void IdentifyScript_LayoutAndEscaping()
    {
        var labels = new List<IdentifyLabel>
        {
            new(new PixelRect(0, 0, 1512, 982), "1"),
            new(new PixelRect(-1920, -98, 1920, 1080), "2\"'</x>")
        };
        var items = MacIdentifyScript.Layout(labels, 982);
        // 方块大小同 Windows：短边的 30%
        Assert.Equal(new MacIdentifyScript.Item(609, 344, 294, 7, 176, "1"), items[0]);
        var box = DisplayMath.IdentifyBox(labels[1].Bounds);
        Assert.Equal(box.W, items[1].Size);
        Assert.Equal(box.X, items[1].X);
        Assert.Equal(982 - box.Y - box.H, items[1].Y);
        Assert.Equal(Math.Max(3, box.W / 40), items[1].Border);

        var script = MacIdentifyScript.Build(labels, 982)!;
        Assert.StartsWith("ObjC.import('Cocoa');", script);
        Assert.Contains("{\"x\":609,\"y\":344,\"s\":294,\"b\":7,\"f\":176,\"t\":\"1\"}", script);
        Assert.Contains("dateWithTimeIntervalSinceNow(2.5)", script);
        Assert.DoesNotContain("__ITEMS__", script);
        Assert.DoesNotContain("\"2\"'</x>\"", script); // 引号与尖括号已转义
        Assert.Contains("2\\u0022\\u0027\\u003C/x\\u003E", script);

        Assert.Null(MacIdentifyScript.Build([], 982));
        Assert.Contains("dateWithTimeIntervalSinceNow(1.25)", MacIdentifyScript.Build(labels, 982, 1.25));
        Assert.Contains("dateWithTimeIntervalSinceNow(2.5)", MacIdentifyScript.Build(labels, 982, double.NaN));
    }

    // ---------------- 能力 ----------------

    [Fact]
    public void Capabilities_Evaluate_AddsListenFailure()
    {
        var granted = new MacPermissionState(true, true);
        Assert.True(MacCapabilities.Evaluate(granted, listenFailed: false).IsFull);

        var failed = MacCapabilities.Evaluate(granted, listenFailed: true);
        Assert.False(failed.CanControlOthers);
        Assert.True(failed.CanBeControlled);
        var issue = Assert.Single(failed.Issues);
        Assert.Same(MacCapabilities.ListenFailedIssue, issue);
        Assert.Equal(PlatformIssue.SeverityWarning, issue.Severity);
        Assert.Contains("停用再启用", issue.Message);
        Assert.Equal(MacCapabilities.OpenSettingsLabel, failed.ActionLabel);
        Assert.NotEqual(MacCapabilities.Evaluate(granted, false).Signature, failed.Signature);

        // 缺少权限时只提示权限（监听失败是预料之中的）
        var missing = new MacPermissionState(true, false);
        Assert.Equal(MacCapabilities.FromPermissions(missing).Signature, MacCapabilities.Evaluate(missing, listenFailed: true).Signature);

        var frameworks = MacCapabilities.FrameworksUnavailable("无法加载 CoreGraphics");
        Assert.False(frameworks.CanControlOthers || frameworks.CanBeControlled);
        Assert.Contains("（无法加载 CoreGraphics）", Assert.Single(frameworks.Issues).Message);
        Assert.Contains("失败，", MacCapabilities.FrameworksUnavailable(null).Issues[0].Message);
        Assert.Contains("失败，", MacCapabilities.FrameworksUnavailable("  ").Issues[0].Message);
    }

    // ---------------- 非 macOS 上的降级 ----------------

    [Fact]
    public void Components_OffMacOS_DoNotTouchSystemFrameworks()
    {
        if (OperatingSystem.IsMacOS()) return;

        using var displays = new MacDisplayProvider();
        Assert.Empty(displays.GetDisplays());
        displays.DisplaysChanged += () => { };

        using var injector = new MacInputInjector();
        Assert.False(injector.IsAvailable);
        injector.MoveTo(10, 20);
        injector.Button(1, true);
        injector.Wheel(-120, true);
        injector.Key(new KeyStroke(0x41, 0x1E, false), true);
        Assert.Equal([1], injector.PressedButtons.ToArray());
        injector.ReleaseAll();
        Assert.Empty(injector.PressedKeys);
        injector.Dispose();
        injector.MoveTo(1, 1); // 释放后调用也不抛异常

        var capture = new MacInputCapture();
        var ran = new ManualResetEventSlim();
        capture.Post(() => { });             // 启动前投递：启动后执行
        capture.Start(new NullSink());
        capture.Start(new NullSink());       // 只启动一次
        capture.Post(ran.Set);
        Assert.True(ran.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(capture.StartListening());
        Assert.False(capture.IsListening);
        capture.StopListening();
        capture.EnterRemote(5, 5);
        capture.ExitRemote(5, 5);
        capture.ShowIdentify([new IdentifyLabel(new PixelRect(0, 0, 100, 100), "1")]);
        capture.Dispose();
        capture.Dispose();
        bool late = false;
        capture.Post(() => late = true);     // 释放后静默丢弃
        Thread.Sleep(50);
        Assert.False(late);
    }

    private sealed class NullSink : IInputCaptureSink
    {
        public void OnPointerMoved(int x, int y, int dx, int dy)
        {
        }

        public void OnRelativeMove(int dx, int dy)
        {
        }

        public void OnButton(int button, bool down)
        {
        }

        public void OnWheel(int delta, bool horizontal)
        {
        }

        public void OnKey(KeyStroke key, bool down)
        {
        }

        public void OnCaptureLost()
        {
        }
    }
}
