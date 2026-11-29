using System.Text.Json;
using MouseShare.Engine;
using MouseShare.Platform;
using MouseShare.Platform.Linux;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>共享鼠标 Linux（X11）实现中的纯函数：按键 / 滚轮 / 键码换算、XTest 设备过滤、光标拉回判断、显示器与缩放、识别浮层布局、能力判断。</summary>
public class MouseShareLinuxTests
{
    // ---------------- 鼠标键与滚轮 ----------------

    [Theory]
    [InlineData(1, 1)] // 左键
    [InlineData(2, 3)] // X 的 2 是中键
    [InlineData(3, 2)] // X 的 3 是右键
    [InlineData(8, 4)] // 后退
    [InlineData(9, 5)] // 前进
    public void Buttons_MapBetweenX11AndProtocol(int xButton, int protocol)
    {
        Assert.Equal(protocol, X11Input.ToProtocolButton(xButton));
        Assert.Equal(xButton, X11Input.ToXButton(protocol));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(-1)]
    public void Buttons_WheelAndUnknownAreNotMouseButtons(int xButton) => Assert.Equal(0, X11Input.ToProtocolButton(xButton));

    [Fact]
    public void Buttons_InvalidProtocolButtonsAreIgnored()
    {
        Assert.Equal(0, X11Input.ToXButton(0));
        Assert.Equal(0, X11Input.ToXButton(6));
    }

    [Theory]
    [InlineData(4, 120, false)]
    [InlineData(5, -120, false)]
    [InlineData(6, -120, true)]
    [InlineData(7, 120, true)]
    public void Wheel_ButtonsMapToProtocolDirection(int xButton, int delta, bool horizontal)
    {
        Assert.True(X11Input.TryGetWheel(xButton, out int d, out bool h));
        Assert.Equal((delta, horizontal), (d, h));
        Assert.Equal(xButton, X11Input.WheelButton(delta > 0, horizontal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public void Wheel_OtherButtonsAreNotWheel(int xButton) => Assert.False(X11Input.TryGetWheel(xButton, out _, out _));

    [Fact]
    public void WheelAccumulator_SendsWholeNotches_KeepsRemainder_ResetsOnDirectionChange()
    {
        var acc = new WheelAccumulator();
        Assert.Equal(1, acc.Add(120));
        Assert.Equal(0, acc.Remainder);
        Assert.Equal(-2, acc.Add(-240));

        // 高精度滚轮：不足一格累加，凑满再发
        Assert.Equal(0, acc.Add(40));
        Assert.Equal(0, acc.Add(40));
        Assert.Equal(1, acc.Add(50));
        Assert.Equal(10, acc.Remainder);

        // 方向改变时清零余量
        Assert.Equal(0, acc.Add(-30));
        Assert.Equal(-30, acc.Remainder);
        Assert.Equal(-1, acc.Add(-90));
        Assert.Equal(0, acc.Remainder);

        Assert.Equal(0, acc.Add(0));
        // 异常数据不会造成大量点击
        Assert.Equal(WheelAccumulator.MaxNotches, acc.Add(int.MaxValue));
        acc.Reset();
        Assert.Equal(-WheelAccumulator.MaxNotches, acc.Add(int.MinValue));
    }

    [Fact]
    public void MotionAccumulator_RoundsAndKeepsFraction()
    {
        var acc = new MotionAccumulator();
        acc.Add(0.4, -0.4);
        Assert.Equal((0, 0), acc.Take());
        acc.Add(0.2, -0.2);
        Assert.Equal((1, -1), acc.Take()); // 0.6 → 1、-0.6 → -1，余下 -0.4、0.4
        acc.Add(0.35, 0.35);
        Assert.Equal((0, 1), acc.Take()); // -0.05 → 0、0.75 → 1
        acc.Reset();
        acc.Add(double.NaN, 3.5);
        acc.Add(2.5, double.PositiveInfinity);
        Assert.Equal((3, 4), acc.Take());
    }

    // ---------------- 键码 ----------------

    [Fact]
    public void Keycodes_X11IsEvdevPlus8()
    {
        var a = new KeyStroke(0x41, 0x1E, false);
        Assert.Equal(a, X11Input.KeyFromKeycode(38));
        Assert.Equal(38, X11Input.KeycodeFromKey(a));
        Assert.Equal(new KeyStroke(0x1B, 0x01, false), X11Input.KeyFromKeycode(9)); // Esc

        // 扩展键：方向键、右 Ctrl / Alt、小键盘回车与 Windows 键
        Assert.Equal(111, X11Input.KeycodeFromKey(new KeyStroke(0x26, 0x48, true)));
        Assert.Equal(80, X11Input.KeycodeFromKey(new KeyStroke(0x68, 0x48, false)));
        Assert.Equal(new KeyStroke(0xA3, 0x1D, true), X11Input.KeyFromKeycode(105));
        Assert.Equal(new KeyStroke(0xA5, 0x38, true), X11Input.KeyFromKeycode(108));
        Assert.Equal(new KeyStroke(0x0D, 0x1C, true), X11Input.KeyFromKeycode(104));
        Assert.Equal(new KeyStroke(0x5B, 0x5B, true), X11Input.KeyFromKeycode(133));

        // Pause / NumLock 按 Windows 习惯
        Assert.Equal(new KeyStroke(KeyCodes.VkPause, 0x45, false), X11Input.KeyFromKeycode(127));
        Assert.Equal(new KeyStroke(KeyCodes.VkNumLock, 0x45, true), X11Input.KeyFromKeycode(77));
        Assert.Equal(127, X11Input.KeycodeFromKey(new KeyStroke(KeyCodes.VkPause, 0x45, false)));
    }

    [Fact]
    public void Keycodes_OutOfRangeOrUnknownAreIgnored()
    {
        Assert.Null(X11Input.KeyFromKeycode(0));
        Assert.Null(X11Input.KeyFromKeycode(7));
        Assert.Null(X11Input.KeyFromKeycode(256));
        Assert.Null(X11Input.KeyFromKeycode(8)); // evdev 0（KEY_RESERVED）
        Assert.Null(X11Input.KeycodeFromKey(new KeyStroke(0xE7, 0, false))); // VK_PACKET
    }

    [Fact]
    public void Keycodes_AllKnownKeysRoundTripWithinX11Range()
    {
        foreach (var def in KeyCodes.All.Where(k => k.Evdev >= 0))
        {
            int? keycode = X11Input.KeycodeFromKey(def.Stroke);
            Assert.NotNull(keycode);
            Assert.InRange(keycode!.Value, X11Input.MinKeycode, X11Input.MaxKeycode);
            Assert.Equal(def.Stroke, X11Input.KeyFromKeycode(keycode.Value));
        }
    }

    // ---------------- XTest 设备与光标拉回 ----------------

    [Theory]
    [InlineData("Virtual core XTEST pointer", true)]
    [InlineData("Virtual core XTEST keyboard", true)]
    [InlineData("Second XTEST pointer", true)] // 其他主设备（MPX）的 XTest 设备
    [InlineData("Virtual core pointer", false)]
    [InlineData("Virtual core keyboard", false)]
    [InlineData("Logitech USB Receiver", false)]
    [InlineData("xtest pointer", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void XTestDevices_AreRecognizedByName(string? name, bool expected) => Assert.Equal(expected, X11Input.IsXTestDeviceName(name));

    [Fact]
    public void Recenter_OnlyWhenFarFromParkPoint()
    {
        int t = X11Input.RecenterThreshold;
        Assert.False(X11Input.NeedsRecenter(960, 540, 960, 540));
        Assert.False(X11Input.NeedsRecenter(960 + t, 540 - t, 960, 540));
        Assert.True(X11Input.NeedsRecenter(960 + t + 1, 540, 960, 540));
        Assert.True(X11Input.NeedsRecenter(960, 540 - t - 1, 960, 540));
        Assert.True(X11Input.NeedsRecenter(int.MaxValue, int.MinValue, int.MinValue, int.MaxValue)); // 不溢出
        Assert.False(X11Input.NeedsRecenter(10, 10, 0, 0, threshold: 10));
    }

    // ---------------- 显示器 ----------------

    [Fact]
    public void BuildDisplays_UsesRootPixels_SharedScale_AndPrimary()
    {
        var monitors = new[]
        {
            new X11Monitor("HDMI-1", 2560, 0, 1920, 1080, 527, 296, false),
            new X11Monitor("eDP-1", 0, 0, 2560, 1600, 286, 179, true)
        };
        var displays = X11DisplayMath.BuildDisplays(monitors, 1.254);
        Assert.Equal(2, displays.Count);
        var hdmi = displays[0];
        Assert.Equal(("HDMI-1", "HDMI-1"), (hdmi.Id, hdmi.Name));
        Assert.Equal(new PixelRect(2560, 0, 1920, 1080), hdmi.Bounds);
        Assert.Equal((1920, 1080), (hdmi.PixelWidth, hdmi.PixelHeight));
        Assert.Equal(1.25, hdmi.Scale);
        Assert.False(hdmi.Primary);
        Assert.True(displays[1].Primary);

        // 排列：主显示器在前；物理分辨率与输入坐标一致，不写 pw / ph
        var infos = DisplayMath.ToMonitorInfos(displays);
        Assert.Equal(new[] { "eDP-1", "HDMI-1" }, infos.Select(m => m.Id).ToArray());
        Assert.All(infos, m => Assert.Equal(1.25, m.Scale));
        Assert.DoesNotContain("\"pw\"", JsonSerializer.Serialize(infos[0]));
    }

    [Fact]
    public void BuildDisplays_DropsEmptyAndMirrored_FallsBackForPrimaryAndNames()
    {
        var monitors = new[]
        {
            new X11Monitor("", 1920, 0, 1920, 1080, 0, 0, false),
            new X11Monitor("DP-1", -1920, 0, 1920, 1080, 0, 0, false),
            new X11Monitor("DP-2", 0, 0, 1920, 1080, 0, 0, false),
            new X11Monitor("DP-3", 0, 0, 1920, 1080, 0, 0, true), // 与 DP-2 镜像：只保留一块，主屏标记合并过去
            new X11Monitor("VGA-1", 0, 2000, 0, 768, 0, 0, false)
        };
        var displays = X11DisplayMath.BuildDisplays(monitors, double.NaN);
        Assert.Equal(new[] { "screen0", "DP-1", "DP-2" }, displays.Select(d => d.Id).ToArray());
        Assert.Equal(new[] { false, false, true }, displays.Select(d => d.Primary).ToArray());
        Assert.All(displays, d => Assert.Equal(1.0, d.Scale));

        // 没有主输出：取包含 (0, 0) 的那块，再没有取第一块
        var noPrimary = X11DisplayMath.BuildDisplays(
            [new X11Monitor("A", 1920, 0, 1920, 1080, 0, 0, false), new X11Monitor("B", 0, 0, 1920, 1080, 0, 0, false)], 1);
        Assert.Equal("B", Assert.Single(noPrimary, d => d.Primary).Id);
        var noOrigin = X11DisplayMath.BuildDisplays(
            [new X11Monitor("A", 100, 100, 800, 600, 0, 0, false), new X11Monitor("B", 900, 100, 800, 600, 0, 0, false)], 1);
        Assert.Equal("A", Assert.Single(noOrigin, d => d.Primary).Id);

        Assert.Empty(X11DisplayMath.BuildDisplays([], 1));
    }

    [Theory]
    [InlineData("Xft.antialias:\t1\nXft.dpi:\t144\nXft.hinting:\t1\n", 144.0)]
    [InlineData("Xft.dpi: 96.5", 96.5)]
    [InlineData("  Xft.dpi :\t192\r\n", 192.0)]
    [InlineData("Xcursor.size:\t24\n*dpi:\t120\n", null)]
    [InlineData("Xft.dpix:\t120", null)]
    [InlineData("Xft.dpi:\tabc", null)]
    [InlineData("Xft.dpi:\t-96", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseXftDpi_ReadsResourceDatabase(string? resources, double? expected) =>
        Assert.Equal(expected, X11DisplayMath.ParseXftDpi(resources));

    [Theory]
    [InlineData("Xft.dpi:\t192", "3", "3", 300.0, 2.0)]   // Xft.dpi 优先
    [InlineData("Xft.dpi:\t120", null, null, null, 1.25)]
    [InlineData("Xft.dpi:\t72", null, null, null, 1.0)]   // 低于 96 按 1
    [InlineData("Xft.dpi:\t960", null, null, null, 4.0)]  // 上限 4
    [InlineData("Xft.dpi:\t110", null, null, null, 1.15)] // 保留两位小数
    [InlineData(null, " 2 ", "1.5", null, 2.0)]           // 其次 GDK_SCALE
    [InlineData(null, "0", "1.5", null, 1.5)]             // GDK_SCALE 无效时 QT_SCALE_FACTOR
    [InlineData(null, "x", "abc", null, 1.0)]
    [InlineData(null, null, null, 280.0, 3.0)]            // 都没有设置：明显的高分屏按物理尺寸估算（0.25 取整）
    [InlineData(null, null, null, 150.0, 1.5)]
    [InlineData(null, null, null, 130.0, 1.0)]            // 估算不足 1.5 时按 1
    [InlineData(null, null, null, null, 1.0)]
    public void ResolveScale_FollowsPriority(string? resources, string? gdk, string? qt, double? physicalDpi, double expected) =>
        Assert.Equal(expected, X11DisplayMath.ResolveScale(resources, gdk, qt, physicalDpi));

    [Fact]
    public void EstimateDpi_RejectsUntrustworthySizes()
    {
        Assert.InRange(X11DisplayMath.EstimateDpi(3840, 2160, 597, 336)!.Value, 160, 165);   // 27 英寸 4K
        Assert.InRange(X11DisplayMath.EstimateDpi(2560, 1600, 286, 179)!.Value, 225, 230);   // 13.3 英寸
        Assert.InRange(X11DisplayMath.EstimateDpi(1080, 1920, 527, 296)!.Value, 90, 95);     // 旋转 90°，毫米尺寸未旋转
        Assert.Null(X11DisplayMath.EstimateDpi(1920, 1080, 160, 90));   // 只有宽高比（投影仪 / 电视）
        Assert.Null(X11DisplayMath.EstimateDpi(1920, 1200, 16, 10));
        Assert.Null(X11DisplayMath.EstimateDpi(1920, 1080, 300, 300));  // 宽高比不符
        Assert.Null(X11DisplayMath.EstimateDpi(1920, 1080, 60, 34));    // 小于 4 英寸
        Assert.Null(X11DisplayMath.EstimateDpi(1920, 1080, 0, 0));
        Assert.Null(X11DisplayMath.EstimateDpi(0, 1080, 527, 296));

        var monitors = new[]
        {
            new X11Monitor("HDMI-1", 0, 0, 1920, 1080, 527, 296, false),
            new X11Monitor("eDP-1", 1920, 0, 2560, 1600, 286, 179, true)
        };
        Assert.InRange(X11DisplayMath.PrimaryPhysicalDpi(monitors)!.Value, 225, 230);
        Assert.InRange(X11DisplayMath.PrimaryPhysicalDpi([monitors[0]])!.Value, 90, 95);
        Assert.Null(X11DisplayMath.PrimaryPhysicalDpi([]));
    }

    // ---------------- 识别浮层 ----------------

    [Fact]
    public void IdentifyGlyphs_BorderMatchesWindows()
    {
        var border = IdentifyGlyphs.BorderRects(324, 324);
        Assert.Equal(4, border.Count);
        Assert.Equal(new PixelRect(0, 0, 324, 8), border[0]);
        Assert.Equal(new PixelRect(316, 0, 8, 324), border[3]);
        Assert.Equal(3, IdentifyGlyphs.BorderRects(120, 120)[0].H); // 至少 3 像素
        Assert.Empty(IdentifyGlyphs.BorderRects(0, 10));
    }

    [Fact]
    public void IdentifyGlyphs_TextIsCenteredAndInsideBox()
    {
        Assert.Equal(7, IdentifyGlyphs.TextRects("1", 324, 324).Count); // “1” 每行一段

        // “8” 占满 5×7 点阵：点大小 27（字高 189 ≈ 方块的 60%），水平、垂直居中（整数取整最多差 1 像素）
        var eight = IdentifyGlyphs.TextRects("8", 324, 324);
        Assert.Equal(11, eight.Count);
        int left = eight.Min(r => r.X), right = eight.Max(r => r.Right), top = eight.Min(r => r.Y), bottom = eight.Max(r => r.Bottom);
        Assert.Equal((5 * 27, 7 * 27), (right - left, bottom - top));
        Assert.InRange(324 - right - left, 0, 1);
        Assert.InRange(324 - bottom - top, 0, 1);

        foreach (var text in new[] { "0123456789", "12", "-", "#3", "?", "A", "999999999" })
        {
            var rects = IdentifyGlyphs.TextRects(text, 200, 120);
            Assert.NotEmpty(rects);
            Assert.All(rects, r =>
            {
                Assert.True(r.W > 0 && r.H > 0);
                Assert.InRange(r.X, 0, 200 - r.W);
                Assert.InRange(r.Y, 0, 120 - r.H);
            });
        }

        Assert.Equal(IdentifyGlyphs.TextRects("?", 300, 300), IdentifyGlyphs.TextRects("A", 300, 300)); // 不认识的字符画成 “?”
        Assert.Empty(IdentifyGlyphs.TextRects("", 300, 300));
        Assert.Empty(IdentifyGlyphs.TextRects("  ", 300, 300));
        Assert.Empty(IdentifyGlyphs.TextRects(null, 300, 300));
        Assert.Empty(IdentifyGlyphs.TextRects("1", 0, 300));
        Assert.True(IdentifyGlyphs.IsSupported('7'));
        Assert.False(IdentifyGlyphs.IsSupported('A'));
    }

    // ---------------- 能力判断 ----------------

    private static readonly LinuxSessionInfo X11Session = new(LinuxSessionKind.X11, ":0", "x11");
    private static readonly X11ServerInfo GoodServer = new(true, true, 2, 4, true, true);

    [Fact]
    public void Evaluate_FullWhenEverythingAvailable()
    {
        var cap = LinuxCapabilities.Evaluate(X11Session, [], GoodServer);
        Assert.True(cap.IsFull);
        Assert.Same(PlatformCapability.Full, cap);
    }

    [Fact]
    public void Evaluate_SessionAndConnectionProblemsBlockEverything()
    {
        var wayland = LinuxCapabilities.Evaluate(new LinuxSessionInfo(LinuxSessionKind.Wayland, ":0", "wayland"), [], GoodServer);
        Assert.Equal("需要 X11 会话", Assert.Single(wayland.Issues).Title);
        Assert.False(wayland.CanControlOthers || wayland.CanBeControlled);

        var noX11 = LinuxCapabilities.Evaluate(X11Session, LinuxCapabilities.RequiredLibraries, null);
        Assert.False(noX11.CanControlOthers || noX11.CanBeControlled);
        Assert.Equal(LinuxCapabilities.MissingLibrariesIssue(LinuxCapabilities.RequiredLibraries), Assert.Single(noX11.Issues));

        foreach (var server in new[] { null, X11ServerInfo.NotConnected })
        {
            var cap = LinuxCapabilities.Evaluate(X11Session, [], server);
            Assert.False(cap.CanControlOthers || cap.CanBeControlled);
            var issue = Assert.Single(cap.Issues);
            Assert.Equal("无法连接 X11 显示", issue.Title);
            Assert.Contains(":0", issue.Message);
            Assert.Contains("XAUTHORITY", issue.Message);
            Assert.Equal(PlatformIssue.SeverityError, issue.Severity);
        }
    }

    [Fact]
    public void Evaluate_PartialCapabilities()
    {
        // XInput 过旧：只能被控制
        var oldXi = LinuxCapabilities.Evaluate(X11Session, [], GoodServer with { XInputMinor = 1 });
        Assert.False(oldXi.CanControlOthers);
        Assert.True(oldXi.CanBeControlled);
        var xiIssue = Assert.Single(oldXi.Issues);
        Assert.Equal(PlatformIssue.SeverityWarning, xiIssue.Severity);
        Assert.Contains("2.1", xiIssue.Message);
        Assert.Contains("仍可以被其他电脑控制", xiIssue.Message);

        var noXi = LinuxCapabilities.Evaluate(X11Session, [], GoodServer with { XInputMajor = 0, XInputMinor = 0 });
        Assert.Contains("未启用 XInput", Assert.Single(noXi.Issues).Message);

        // 没有 XTEST：只能控制其他电脑
        var noXTest = LinuxCapabilities.Evaluate(X11Session, [], GoodServer with { HasXTest = false });
        Assert.True(noXTest.CanControlOthers);
        Assert.False(noXTest.CanBeControlled);
        Assert.Equal(PlatformIssue.SeverityWarning, Assert.Single(noXTest.Issues).Severity);

        // 两项都不可用时为 error
        var neither = LinuxCapabilities.Evaluate(X11Session, [], GoodServer with { HasXTest = false, XInputMinor = 0 });
        Assert.False(neither.CanControlOthers || neither.CanBeControlled);
        Assert.Equal(2, neither.Issues.Count);
        Assert.All(neither.Issues, i => Assert.Equal(PlatformIssue.SeverityError, i.Severity));

        // 缺少 libXtst：不能被控制，只提示缺库（不再重复提示 XTEST 扩展）
        var noXtstLib = LinuxCapabilities.Evaluate(X11Session, [LinuxCapabilities.LibXtst], GoodServer with { HasXTest = false });
        Assert.True(noXtstLib.CanControlOthers);
        Assert.False(noXtstLib.CanBeControlled);
        var libIssue = Assert.Single(noXtstLib.Issues);
        Assert.Equal("缺少 X11 依赖库", libIssue.Title);
        Assert.Equal(PlatformIssue.SeverityWarning, libIssue.Severity);

        // 只缺 libXfixes / libXrandr：功能可用，给出警告
        var cosmetic = LinuxCapabilities.Evaluate(X11Session, [LinuxCapabilities.LibXfixes, LinuxCapabilities.LibXrandr], GoodServer);
        Assert.True(cosmetic.CanControlOthers && cosmetic.CanBeControlled);
        Assert.False(cosmetic.IsFull);
        Assert.Contains("libXfixes.so.3、libXrandr.so.2", Assert.Single(cosmetic.Issues).Message);
    }

    [Theory]
    [InlineData(2, 2, true)]
    [InlineData(2, 4, true)]
    [InlineData(3, 0, true)]
    [InlineData(2, 1, false)]
    [InlineData(2, 0, false)]
    [InlineData(0, 0, false)]
    public void ServerInfo_RawInputNeedsXInput22(int major, int minor, bool expected) =>
        Assert.Equal(expected, (GoodServer with { XInputMajor = major, XInputMinor = minor }).SupportsRawInput);

    [Fact]
    public void LinuxPlatform_WithoutGraphicalSession_IsInert()
    {
        using var none = new LinuxPlatform(new LinuxSessionInfo(LinuxSessionKind.None, null, null));
        var cap = none.ProbeCapability();
        Assert.False(cap.CanControlOthers || cap.CanBeControlled);
        Assert.Equal("未检测到图形界面", Assert.Single(cap.Issues).Title);
        Assert.Empty(none.Displays.GetDisplays());
        Assert.False(none.Injector.IsAvailable);
        none.Capture.Start(new NullSink());
        Assert.False(none.Capture.StartListening());
        var done = new ManualResetEventSlim();
        none.Capture.Post(done.Set);
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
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
