using System.Text.Json;
using MouseShare.Engine;
using MouseShare.Platform;
using MouseShare.Platform.Linux;
using MouseShare.Platform.MacOS;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>共享鼠标平台层的纯逻辑：键码表、显示器换算、注入器状态、会话 / 权限判断、平台选择。</summary>
public class MouseSharePlatformTests
{
    // ---------------- 键码 ----------------

    [Fact]
    public void KeyCodes_TableIsConsistent_AndRoundTrips()
    {
        var all = KeyCodes.All;
        Assert.True(all.Count > 100);
        Assert.Equal(all.Count, all.Select(k => (k.Scan, k.Extended)).Distinct().Count());
        Assert.Equal(all.Count, all.Select(k => k.Name).Distinct().Count());

        foreach (var def in all)
        {
            Assert.Same(def, KeyCodes.Find(def.Stroke));
            if (def.Evdev >= 0)
            {
                Assert.Equal(def.Stroke, KeyCodes.FromEvdev(def.Evdev));
                Assert.Equal(def.Evdev, KeyCodes.ToEvdev(def.Stroke));
                Assert.Equal(def.Evdev + KeyCodes.X11KeycodeOffset, KeyCodes.ToX11Keycode(def.Stroke));
            }
            if (def.Mac >= 0)
            {
                Assert.Equal(def.Stroke, KeyCodes.FromMacKeyCode(def.Mac));
                Assert.Equal(def.Mac, KeyCodes.ToMacKeyCode(def.Stroke));
            }
        }
    }

    [Fact]
    public void KeyCodes_KnownKeys()
    {
        var a = new KeyStroke(0x41, 0x1E, false);
        Assert.Equal(a, KeyCodes.FromEvdev(30));
        Assert.Equal(a, KeyCodes.FromX11Keycode(38));
        Assert.Equal(38, KeyCodes.ToX11Keycode(a));
        Assert.Equal(a, KeyCodes.FromMacKeyCode(0x00));
        Assert.Equal(0x00, KeyCodes.ToMacKeyCode(a));

        // 方向键是 E0 扩展键，与同扫描码的小键盘键区分
        Assert.Equal(103, KeyCodes.ToEvdev(new KeyStroke(0x26, 0x48, true)));
        Assert.Equal(72, KeyCodes.ToEvdev(new KeyStroke(0x68, 0x48, false)));
        Assert.Equal(0x7E, KeyCodes.ToMacKeyCode(new KeyStroke(0x26, 0x48, true)));
        Assert.Equal(new KeyStroke(0x0D, 0x1C, true), KeyCodes.FromEvdev(96)); // 小键盘回车

        // Windows 键 ↔ Command，Alt ↔ Option
        Assert.Equal(0x37, KeyCodes.ToMacKeyCode(new KeyStroke(0x5B, 0x5B, true)));
        Assert.Equal(0x3A, KeyCodes.ToMacKeyCode(new KeyStroke(0xA4, 0x38, false)));
        Assert.Equal(new KeyStroke(0xA5, 0x38, true), KeyCodes.FromMacKeyCode(0x3D));
    }

    [Fact]
    public void KeyCodes_PauseAndNumLock_FollowWindowsConvention()
    {
        Assert.Equal(new KeyStroke(KeyCodes.VkNumLock, 0x45, true), KeyCodes.FromEvdev(69));
        Assert.Equal(new KeyStroke(KeyCodes.VkPause, 0x45, false), KeyCodes.FromEvdev(119));
        Assert.Equal(69, KeyCodes.ToEvdev(new KeyStroke(KeyCodes.VkNumLock, 0x45, true)));
        Assert.Equal(69, KeyCodes.ToEvdev(new KeyStroke(KeyCodes.VkNumLock, 0x45, false)));
        Assert.Equal(119, KeyCodes.ToEvdev(new KeyStroke(KeyCodes.VkPause, 0x45, false)));
        Assert.Equal(119, KeyCodes.ToEvdev(new KeyStroke(KeyCodes.VkPause, 0x45, true)));
        Assert.Equal(119, KeyCodes.ToEvdev(new KeyStroke(0x03, 0x46, true))); // Ctrl+Break
    }

    [Fact]
    public void KeyCodes_AliasesAndFallbacks()
    {
        Assert.Equal(54, KeyCodes.ToEvdev(new KeyStroke(0xA1, 0x36, true)));  // 带扩展标志的右 Shift
        Assert.Equal(99, KeyCodes.ToEvdev(new KeyStroke(0x2C, 0x54, false))); // Alt+PrintScreen
        Assert.Equal(30, KeyCodes.ToEvdev(new KeyStroke(0x41, 0, false)));    // 没有扫描码时按虚拟键码
        Assert.Equal(42, KeyCodes.ToEvdev(new KeyStroke(0x10, 0, false)));    // VK_SHIFT → 左 Shift
        Assert.Null(KeyCodes.ToEvdev(new KeyStroke(0xE7, 0, false)));         // VK_PACKET
        Assert.Null(KeyCodes.ToEvdev(new KeyStroke(0, 0x7F, true)));
        Assert.Null(KeyCodes.FromEvdev(9999));
        Assert.Null(KeyCodes.FromMacKeyCode(0x3F)); // Fn 没有对应键
        Assert.Null(KeyCodes.ToMacKeyCode(new KeyStroke(0x2C, 0x37, true))); // PrintScreen
        Assert.Equal("ArrowUp", KeyCodes.ByKeyName("ArrowUp")?.Name);
    }

    // ---------------- 显示器 ----------------

    [Fact]
    public void ToMonitorInfos_FiltersSortsAndKeepsWindowsShape()
    {
        var displays = new[]
        {
            new DisplayInfo(@"\\.\DISPLAY2", "", new PixelRect(3840, 0, 1920, 1080), 1920, 1080, 1, false),
            new DisplayInfo(@"\\.\DISPLAY3", "", new PixelRect(-1920, 200, 1920, 1080), 1920, 1080, 1.0049, false),
            new DisplayInfo(@"\\.\DISPLAY1", "", new PixelRect(0, 0, 3840, 2160), 3840, 2160, 1.5, true),
            new DisplayInfo("ghost", "", new PixelRect(0, 0, 0, 1080), 0, 1080, 1, false)
        };

        var list = DisplayMath.ToMonitorInfos(displays);
        Assert.Equal(new[] { @"\\.\DISPLAY1", @"\\.\DISPLAY3", @"\\.\DISPLAY2" }, list.Select(m => m.Id).ToArray());
        var primary = list[0];
        Assert.True(primary.Primary);
        Assert.Equal((0, 0, 3840, 2160, 1.5), (primary.X, primary.Y, primary.W, primary.H, primary.Scale));
        Assert.Equal(1.0, list[1].Scale);
        Assert.All(list, m => Assert.Equal((0, 0), (m.PixelW, m.PixelH)));

        // Windows 上报的 JSON 与 1.0 相同：没有 pw / ph 字段
        var json = JsonSerializer.Serialize(primary);
        Assert.DoesNotContain("\"pw\"", json);
        Assert.DoesNotContain("\"ph\"", json);
    }

    [Fact]
    public void ToMonitorInfos_PointsWithPhysicalPixels_GeneratedAndDuplicateIds()
    {
        var displays = new[]
        {
            new DisplayInfo("", "", new PixelRect(0, 0, 1512, 982), 3024, 1964, 1, true),
            new DisplayInfo("", "", new PixelRect(1512, 0, 1920, 1080), 1920, 1080, double.NaN, false),
            new DisplayInfo("HDMI-1", "", new PixelRect(3432, 0, 1920, 1080), 1920, 1080, 1, false),
            new DisplayInfo("HDMI-1", "", new PixelRect(5352, 0, 1920, 1080), 1920, 1080, 1, false)
        };

        var list = DisplayMath.ToMonitorInfos(displays);
        Assert.Equal(new[] { "M1", "M2", "HDMI-1", "HDMI-1#2" }, list.Select(m => m.Id).ToArray());
        var retina = list[0];
        Assert.Equal((1512, 982, 3024, 1964), (retina.W, retina.H, retina.PixelW, retina.PixelH));
        Assert.Equal((3024, 1964), (retina.ResolutionW, retina.ResolutionH));
        Assert.Equal(2.0, retina.ResolutionScale, 6);
        Assert.Equal(1.0, list[1].Scale);

        var json = JsonSerializer.Serialize(retina);
        Assert.Contains("\"pw\":3024", json);
        var back = JsonSerializer.Deserialize<MonitorInfo>(json)!;
        Assert.True(back.SameGeometry(retina));
        back.PixelW = 0;
        Assert.False(back.SameGeometry(retina));

        // 旧版本（没有 pw / ph）按 W / H 显示
        var old = JsonSerializer.Deserialize<MonitorInfo>("""{"id":"A","x":0,"y":0,"w":2560,"h":1440,"scale":1.25,"primary":true}""")!;
        Assert.Equal((2560, 1440, 1.25), (old.ResolutionW, old.ResolutionH, old.ResolutionScale));
    }

    [Fact]
    public void DisplayGeometryHelpers()
    {
        Assert.Equal(new PixelRect(798, 378, 324, 324), DisplayMath.IdentifyBox(new PixelRect(0, 0, 1920, 1080)));
        Assert.Equal(new PixelRect(-1830, 40, 120, 120), DisplayMath.IdentifyBox(new PixelRect(-1920, 0, 300, 200)));
        Assert.Equal((1060, 590), DisplayMath.ParkPoint(new PixelRect(100, 50, 1920, 1080)));
        var d = new DisplayInfo("A", "A", new PixelRect(3840, 0, 3840, 2160), 3840, 2160, 1.5, false);
        Assert.Equal(new LayoutRect(2560, 0, 2560, 1440), d.LogicalBounds);
        Assert.Equal(1, DisplayMath.SanitizeScale(0));
        Assert.Equal(1, DisplayMath.SanitizeScale(double.PositiveInfinity));
        Assert.Equal(2.5, DisplayMath.SanitizeScale(2.5));
    }

    // ---------------- 注入器 ----------------

    [Fact]
    public void InjectorBase_TracksPressedState_AndReleasesAll()
    {
        var inj = new LogInjector();
        var a = new KeyStroke(0x41, 0x1E, false);
        var ctrl = new KeyStroke(0xA2, 0x1D, false);
        inj.Key(a, true);
        inj.Key(ctrl, true);
        inj.Key(a, false);
        inj.Button(1, true);
        inj.Button(0, true); // 无效键忽略
        inj.Button(6, true);
        inj.Wheel(-120, false);
        inj.MoveTo(5, 6);
        Assert.Equal(new[] { ctrl }, inj.PressedKeys.ToArray());
        Assert.Equal(new[] { 1 }, inj.PressedButtons.ToArray());

        inj.Log.Clear();
        inj.ReleaseAll();
        Assert.Equal(new[] { $"key {ctrl} up", "button 1 up" }, inj.Log.ToArray());
        Assert.Empty(inj.PressedKeys);
        Assert.Empty(inj.PressedButtons);

        inj.Log.Clear();
        inj.ReleaseKeys([a]);
        Assert.Equal(new[] { $"key {a} up" }, inj.Log.ToArray());
        Assert.Empty(inj.PressedKeys); // 不记录
    }

    // ---------------- 能力 / 会话 ----------------

    [Theory]
    [InlineData("wayland", ":0", "wayland-0", LinuxSessionKind.Wayland)]
    [InlineData("Wayland", null, null, LinuxSessionKind.Wayland)]
    [InlineData("x11", ":0", null, LinuxSessionKind.X11)]
    [InlineData("x11", "", null, LinuxSessionKind.None)]
    [InlineData(null, ":1", null, LinuxSessionKind.X11)]
    [InlineData("tty", ":1", "wayland-1", LinuxSessionKind.Wayland)]
    [InlineData(null, null, null, LinuxSessionKind.None)]
    public void LinuxSession_Detect(string? type, string? display, string? wayland, LinuxSessionKind expected)
    {
        var env = new Dictionary<string, string?> { ["XDG_SESSION_TYPE"] = type, ["DISPLAY"] = display, ["WAYLAND_DISPLAY"] = wayland };
        var session = LinuxSessionInfo.Detect(k => env.GetValueOrDefault(k));
        Assert.Equal(expected, session.Kind);
        Assert.Equal(string.IsNullOrWhiteSpace(display) ? null : display, session.DisplayName);
    }

    [Fact]
    public void LinuxCapabilities_SessionAndLibraries()
    {
        var wayland = LinuxCapabilities.ForSession(new LinuxSessionInfo(LinuxSessionKind.Wayland, ":0", "wayland"))!;
        Assert.False(wayland.CanControlOthers || wayland.CanBeControlled);
        Assert.Equal("需要 X11 会话", Assert.Single(wayland.Issues).Title);
        Assert.Contains("Wayland", wayland.Issues[0].Message);
        Assert.Equal(PlatformIssue.SeverityError, wayland.Issues[0].Severity);
        Assert.NotNull(LinuxCapabilities.ForSession(new LinuxSessionInfo(LinuxSessionKind.None, null, null)));
        Assert.Null(LinuxCapabilities.ForSession(new LinuxSessionInfo(LinuxSessionKind.X11, ":0", "x11")));

        var missing = LinuxCapabilities.FindMissingLibraries(lib => lib switch
        {
            "libXtst.so.6" => false,
            "libXi.so.6" => throw new DllNotFoundException(),
            _ => true
        });
        Assert.Equal(new[] { "libXtst.so.6", "libXi.so.6" }, missing.ToArray());
        Assert.Contains("libXtst.so.6、libXi.so.6", LinuxCapabilities.MissingLibrariesIssue(missing).Message);
    }

    [Fact]
    public void MacCapabilities_FromPermissions()
    {
        var granted = MacCapabilities.FromPermissions(new MacPermissionState(true, true));
        Assert.True(granted.IsFull);
        Assert.Null(granted.ActionLabel);

        var unknown = MacCapabilities.FromPermissions(MacPermissionState.Unknown);
        Assert.True(unknown.IsFull);

        var noInput = MacCapabilities.FromPermissions(new MacPermissionState(true, false));
        Assert.False(noInput.CanControlOthers);
        Assert.True(noInput.CanBeControlled);
        Assert.Equal(MacCapabilities.InputMonitoringIssue, Assert.Single(noInput.Issues));
        Assert.Equal(MacCapabilities.OpenSettingsLabel, noInput.ActionLabel);

        var none = MacCapabilities.FromPermissions(new MacPermissionState(false, false));
        Assert.False(none.CanControlOthers || none.CanBeControlled);
        Assert.Equal(new[] { MacCapabilities.AccessibilityIssue, MacCapabilities.InputMonitoringIssue }, none.Issues.ToArray());
        Assert.Contains("辅助功能", none.Issues[0].Title);
        Assert.Contains("输入监控", none.Issues[1].Title);
    }

    [Fact]
    public void PlatformCapability_SignatureTracksChanges()
    {
        Assert.True(PlatformCapability.Full.IsFull);
        var a = PlatformCapability.Unsupported("标题", "内容");
        var b = PlatformCapability.Unsupported("标题", "内容");
        var c = PlatformCapability.Unsupported("标题", "另一个内容");
        Assert.Equal(a.Signature, b.Signature);
        Assert.NotEqual(a.Signature, c.Signature);
        Assert.NotEqual(a.Signature, (a with { ActionLabel = "打开" }).Signature);
        Assert.NotEqual(PlatformCapability.Full.Signature, a.Signature);
    }

    [Theory]
    [InlineData(true, false, false, true, PlatformKind.Windows)]
    [InlineData(true, false, false, false, PlatformKind.Unsupported)]
    [InlineData(false, true, false, false, PlatformKind.Linux)]
    [InlineData(false, true, false, true, PlatformKind.Linux)]
    [InlineData(false, false, true, false, PlatformKind.MacOS)]
    [InlineData(false, false, false, false, PlatformKind.Unsupported)]
    public void Factory_ResolvesPlatformKind(bool windows, bool linux, bool mac, bool hasWindowsImpl, PlatformKind expected) =>
        Assert.Equal(expected, MouseSharePlatform.ResolveKind(windows, linux, mac, hasWindowsImpl));

    [Fact]
    public void Factory_WindowsBuildContainsWindowsImplementation()
    {
        // 测试工程的 Windows 目标引用插件的 Windows 目标，net10.0 目标引用插件的 net10.0 目标
#if WINDOWS
        Assert.True(MouseSharePlatform.HasWindowsImplementation);
#else
        Assert.False(MouseSharePlatform.HasWindowsImplementation);
#endif
    }

    // ---------------- 骨架实现：构造与调用都不抛异常 ----------------

    [Fact]
    public void LinuxPlatform_WithoutUsableX11_DegradesWithoutThrowing()
    {
        // 不存在的显示：Windows / macOS 上不加载任何 X 库（按缺少依赖库处理），Linux 上 XOpenDisplay 失败；都不得抛异常
        using var x11 = new LinuxPlatform(new LinuxSessionInfo(LinuxSessionKind.X11, ":9876", "x11"));
        var cap = x11.ProbeCapability();
        Assert.False(cap.CanControlOthers || cap.CanBeControlled);
        var issue = Assert.Single(cap.Issues);
        Assert.Equal(PlatformIssue.SeverityError, issue.Severity);
        Assert.NotEqual("暂不支持", issue.Title);
        if (!OperatingSystem.IsLinux())
        {
            Assert.Equal(LinuxCapabilities.MissingLibrariesIssue(LinuxCapabilities.RequiredLibraries), issue);
        }
        else
        {
            Assert.Contains(issue.Title, new[] { "缺少 X11 依赖库", "无法连接 X11 显示" });
        }
        Assert.Equal(cap.Signature, x11.ProbeCapability().Signature);
        Assert.False(x11.TryFixCapability());
        Assert.Equal("Linux (X11)", x11.Name);
        ExerciseSkeleton(x11);

        using var wayland = new LinuxPlatform(new LinuxSessionInfo(LinuxSessionKind.Wayland, null, "wayland"));
        Assert.Equal("需要 X11 会话", Assert.Single(wayland.ProbeCapability().Issues).Title);
        Assert.Equal("Linux (Wayland)", wayland.Name);
        Assert.Empty(wayland.Displays.GetDisplays());
        Assert.False(wayland.Injector.IsAvailable);
    }

    [Fact]
    public void MacPlatform_OffMacOS_DegradesWithoutThrowing()
    {
        // 非 macOS 上构造 macOS 实现（只在测试中出现）：不调用任何系统框架，能力为“不支持”，各组件按不可用降级
        using var mac = new MacPlatform();
        Assert.Equal("macOS", mac.Name);
        var cap = mac.ProbeCapability();
        Assert.DoesNotContain(cap.Issues, i => i.Title == "暂不支持");
        if (OperatingSystem.IsMacOS()) return;

        Assert.Same(MacCapabilities.NotMacOS, cap);
        Assert.False(cap.CanControlOthers || cap.CanBeControlled);
        Assert.Equal(PlatformIssue.SeverityError, Assert.Single(cap.Issues).Severity);
        Assert.Equal(cap.Signature, mac.ProbeCapability().Signature);
        Assert.Equal(MacPermissionState.Unknown, MacPermissions.Query());
        Assert.Null(MacPermissions.QueryAccessibility());
        Assert.False(mac.TryFixCapability());
        Assert.False(MacPermissions.OpenSettings(MacPermissions.AccessibilitySettingsUrl));
        mac.Injector.Wheel(-120, false);
        mac.Injector.Button(1, true);
        mac.Capture.EnterRemote(10, 10); // 输入线程尚未启动时也不抛异常
        mac.Capture.ExitRemote(10, 10);
        ExerciseSkeleton(mac);
    }

    [Fact]
    public void UnsupportedPlatform_ReportsMessage()
    {
        using var p = new UnsupportedPlatform("Test", "说明");
        var issue = Assert.Single(p.ProbeCapability().Issues);
        Assert.Equal("说明", issue.Message);
        ExerciseSkeleton(p);
    }

    private static void ExerciseSkeleton(IMouseSharePlatform platform)
    {
        Assert.Empty(platform.Displays.GetDisplays());
        Assert.False(platform.Injector.IsAvailable);
        platform.Injector.MoveTo(1, 2);
        platform.Injector.Key(new KeyStroke(0x41, 0x1E, false), true);
        platform.Injector.ReleaseAll();

        // 引擎在骨架上照常工作：投递的操作会执行，监听失败，对方切换过来会被退回
        var sent = new List<MsgType>();
        var engine = new InputEngine(platform.Capture, platform.Injector, platform.Overlay, (_, frame) =>
        {
            lock (sent) sent.Add(Protocol.TypeOf(frame));
            return true;
        });
        engine.SetListening(true);
        engine.ShowIdentify(new Dictionary<string, string>());
        engine.HandleRemote("peer", MsgType.Enter, new byte[8]);
        lock (sent) Assert.Equal(new[] { MsgType.TakeBack }, sent.ToArray());
        engine.Dispose(); // 等待投递的操作执行完（骨架的输入线程会执行）
        Assert.False(engine.IsListening);
        Assert.False(platform.Capture.IsListening);
    }

    [Fact]
    public void ActionThread_RunsInOrder_SwallowsErrors_AndIgnoresAfterDispose()
    {
        var order = new List<int>();
        var done = new ManualResetEventSlim();
        var thread = new ActionThread("test");
        thread.Post(() => order.Add(1));
        thread.Post(() => throw new InvalidOperationException());
        thread.Post(() => order.Add(2));
        thread.Post(() => order.Add(thread.IsCurrent ? 3 : -1));
        thread.Post(done.Set);
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 1, 2, 3 }, order.ToArray());
        Assert.False(thread.IsCurrent);
        thread.Dispose();
        thread.Post(() => order.Add(4));
        thread.Dispose();
        Assert.Equal(3, order.Count);
    }

    private sealed class LogInjector : InjectorBase
    {
        public List<string> Log { get; } = [];

        protected override void InjectMove(int x, int y) => Log.Add($"move {x},{y}");

        protected override void InjectButton(int button, bool down) => Log.Add($"button {button} {(down ? "down" : "up")}");

        protected override void InjectWheel(int delta, bool horizontal) => Log.Add($"wheel {delta} {(horizontal ? "h" : "v")}");

        protected override void InjectKey(KeyStroke key, bool down) => Log.Add($"key {key} {(down ? "down" : "up")}");
    }
}
