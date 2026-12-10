using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Linux;
using ScreenShare.Platform.Unix;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// Linux（X11）屏幕共享的纯函数：x11grab 参数（不含光标）、显示器 / 窗口几何、扫描码 → X 键码、XTest 操作序列、像素格式换算、
/// 能力判断（H.265 硬件编码 / 硬件解码分别判断）与提示文字、强制硬件帧的解码参数、XFixes 光标（结构体布局、像素换算、坐标、形状缓存）。
/// 都不依赖 X 服务器，在任何系统上都能运行；真实 ffmpeg 测试在本机没有 ffmpeg 时跳过。
/// </summary>
public class ScreenShareLinuxTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // ---------------- x11grab 参数 ----------------

    [Fact]
    public void X11GrabArgs_RegionPlaceholderAndSnapshot()
    {
        Assert.Equal(":0+1920,0", X11GrabArgs.DisplayUrl(":0", 1920, 0));
        Assert.Equal(":1.0+10,20", X11GrabArgs.DisplayUrl(" :1.0 ", 10, 20));
        Assert.Equal("localhost:10.0+0,0", X11GrabArgs.DisplayUrl("localhost:10.0", 0, 0));

        Assert.Equal(
            ["-f", "x11grab", "-framerate", "30", "-draw_mouse", "0", "-video_size", "1920x1080", "-i", ":0+1920,0"],
            X11GrabArgs.Region(":0", new ScreenRect(1920, 0, 1920, 1080), 30));
        Assert.Equal(
            ["-f", "x11grab", "-draw_mouse", "0", "-video_size", "801x601", "-i", ":0+5,7"],
            X11GrabArgs.Snapshot(":0", new ScreenRect(5, 7, 801, 601)));
        Assert.Equal(
            ["-re", "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=60"],
            X11GrabArgs.Placeholder(1280, 720, 60));
    }

    [Fact]
    public void CapturePlanner_Screen_ResolvesMonitorByIdDeviceThenPrimary_AndClipsToRoot()
    {
        var monitors = LinuxGeometry.BuildMonitorList(
        [
            new X11MonitorGeometry("eDP-1", 0, 0, 1920, 1080, false),
            new X11MonitorGeometry("HDMI-1", 1920, 0, 2560, 1440, true)
        ], 4480, 1440);
        var hdmi = monitors.Single(m => m.DeviceName == "HDMI-1");
        var edp = monitors.Single(m => m.DeviceName == "eDP-1");

        var plan = LinuxCapturePlanner.PlanScreen(monitors, edp.Id, "HDMI-1", 4480, 1440, ":0", 60);
        Assert.Equal(LinuxCapturePlanKind.Region, plan.Kind);
        Assert.Equal(new ScreenRect(0, 0, 1920, 1080), plan.Region);
        Assert.Equal((1920, 1080), (plan.SourceWidth, plan.SourceHeight));
        Assert.Equal(["-f", "x11grab", "-framerate", "60", "-draw_mouse", "0", "-video_size", "1920x1080", "-i", ":0+0,0"], plan.InputArgs);

        // 标识失效（如换了 Windows 上保存的句柄）→ 按设备名；设备名也找不到 → 主屏
        Assert.Equal(new ScreenRect(1920, 0, 2560, 1440), LinuxCapturePlanner.PlanScreen(monitors, 12345, "hdmi-1", 4480, 1440, ":0", 30).Region);
        Assert.Equal(new ScreenRect(1920, 0, 2560, 1440), LinuxCapturePlanner.PlanScreen(monitors, 0, "DP-9", 4480, 1440, ":0", 30).Region);
        Assert.Equal(hdmi.Id, LinuxGeometry.ResolveMonitor(monitors, 0, null)!.Id);

        // 显示器超出根窗口的部分裁掉（x11grab 不能抓屏幕外的区域）
        var clipped = LinuxCapturePlanner.PlanScreen(monitors, hdmi.Id, "", 4000, 1440, ":0", 30);
        Assert.Equal(new ScreenRect(1920, 0, 2080, 1440), clipped.Region);
        Assert.Contains("2080x1440", clipped.InputArgs);

        var none = LinuxCapturePlanner.PlanScreen([], 1, "HDMI-1", 1920, 1080, ":0", 30);
        Assert.Equal(LinuxCapturePlanKind.Failure, none.Kind);
        Assert.Equal(LinuxHints.NoMonitor, none.ToResult().Error);
    }

    [Fact]
    public void CapturePlanner_Window_RegionPlaceholderClosedAndFailure()
    {
        var visible = new LinuxWindowState(true, true, new ScreenRect(102, 130, 800, 600), new ScreenRect(100, 100, 804, 632), new ScreenRect(100, 100, 804, 632));
        var plan = LinuxCapturePlanner.PlanWindow(visible, null, ":0", 30, hasLavfi: true);
        Assert.Equal(LinuxCapturePlanKind.Region, plan.Kind);
        Assert.Equal(new ScreenRect(100, 100, 804, 632), plan.Region);
        var result = plan.ToResult();
        Assert.NotNull(result.Input);
        Assert.Equal((804, 632), (result.Input!.SourceWidth, result.Input.SourceHeight));
        Assert.Null(result.Input.InputFilter);
        Assert.Equal(["-f", "x11grab", "-framerate", "30", "-draw_mouse", "0", "-video_size", "804x632", "-i", ":0+100,100"], result.Input.InputArgs);

        // 最小化 / 其他工作区：同尺寸的黑色占位画面（沿用上次画面尺寸，观众端不必切换分辨率）
        var hidden = visible with { Viewable = false, Region = null };
        var placeholder = LinuxCapturePlanner.PlanWindow(hidden, (700, 500), ":0", 30, hasLavfi: true);
        Assert.Equal(LinuxCapturePlanKind.Placeholder, placeholder.Kind);
        Assert.Equal((700, 500), (placeholder.SourceWidth, placeholder.SourceHeight));
        Assert.Equal(["-re", "-f", "lavfi", "-i", "color=c=black:s=700x500:r=30"], placeholder.InputArgs);
        Assert.True(placeholder.HasInput);
        Assert.Equal((804, 632), LinuxCapturePlanner.PlaceholderSize(hidden, null));
        Assert.Equal((800, 600), LinuxCapturePlanner.PlaceholderSize(hidden with { Frame = default }, null));
        Assert.Equal((1280, 720), LinuxCapturePlanner.PlaceholderSize(LinuxWindowState.Missing with { Exists = true }, null));

        var noLavfi = LinuxCapturePlanner.PlanWindow(hidden, null, ":0", 30, hasLavfi: false);
        Assert.Equal(LinuxHints.WindowHidden, noLavfi.ToResult().Error);

        var closed = LinuxCapturePlanner.PlanWindow(LinuxWindowState.Missing, (700, 500), ":0", 30, hasLavfi: true).ToResult();
        Assert.True(closed.TargetClosed);
        Assert.Null(closed.Input);
    }

    [Fact]
    public void CaptureState_MatchesSameTargetByValue()
    {
        var state = new LinuxCaptureState();
        Assert.Null(state.Active);
        var target = new VideoCaptureTarget("window", 0x3a00007, 0, "", "wgc");
        state.SetActive(new LinuxActiveCapture(target, new ScreenRect(10, 20, 640, 480), 640, 480));

        // 服务端每次注入都重新生成目标（值相同即同一目标）
        var same = new VideoCaptureTarget("window", 0x3a00007, 0, "", "wgc");
        Assert.NotNull(state.ActiveFor(same));
        Assert.False(state.ActiveFor(same)!.IsPlaceholder);
        Assert.Null(state.ActiveFor(same with { WindowId = 0x3a00008 }));
        Assert.Null(state.ActiveFor(new VideoCaptureTarget("fullscreen", 0, 1, "HDMI-1", "wgc")));

        state.SetActive(new LinuxActiveCapture(target, default, 640, 480));
        Assert.True(state.ActiveFor(same)!.IsPlaceholder);
    }

    // ---------------- 几何 ----------------

    [Fact]
    public void Geometry_WindowInput_UsesCaptureBoundsAndAvoidsStaleClicks()
    {
        var original = new ScreenRect(400, 300, 800, 600);
        var moved = new ScreenRect(600, 350, 720, 500);

        Assert.Equal((1199, 899), LinuxGeometry.MapWindowPoint(original, original, 1, 1, requiresCurrentCapture: true));
        Assert.Null(LinuxGeometry.MapWindowPoint(original, moved, 0.5, 0.5, requiresCurrentCapture: true));
        Assert.Null(LinuxGeometry.MapWindowPoint(original, moved, 0, 0, requiresCurrentCapture: false));
        Assert.Equal((800, 600), LinuxGeometry.MapWindowPoint(original, moved, 0.5, 0.5, requiresCurrentCapture: false));
        Assert.Equal((960, 600), LinuxGeometry.MapWindowPoint(moved, moved, 0.5, 0.5, requiresCurrentCapture: true));
        Assert.Null(LinuxGeometry.MapWindowPoint(default, moved, 0.5, 0.5, requiresCurrentCapture: true));
        Assert.Null(LinuxGeometry.MapWindowPoint(moved, moved, double.NaN, 0.5, requiresCurrentCapture: true));
        Assert.Null(LinuxGeometry.MapWindowPoint(moved, moved, 1.01, 0.5, requiresCurrentCapture: true));
    }

    [Fact]
    public void RemoteInputPlanner_WindowClickAndWheelMoveBeforeActing()
    {
        var vertical = new WheelAccumulator();
        var horizontal = new WheelAccumulator();
        var click = RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.LeftDown, 0);
        var scroll = RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Wheel, 120);

        Assert.Equal([X11InputOp.Motion(850, 460), X11InputOp.Press(1)],
            LinuxInputPlanner.PlanMouse(click, (850, 460), vertical, horizontal, 0, moveBeforeActions: true));
        Assert.Equal([X11InputOp.Motion(850, 460), X11InputOp.Press(4), X11InputOp.Release(4)],
            LinuxInputPlanner.PlanMouse(scroll, (850, 460), vertical, horizontal, 0, moveBeforeActions: true));
        Assert.Empty(LinuxInputPlanner.PlanMouse(click, null, vertical, horizontal, 0, moveBeforeActions: true));
        Assert.Equal([X11InputOp.Press(1)],
            LinuxInputPlanner.PlanMouse(click, (850, 460), vertical, horizontal, 0));
    }

    [Fact]
    public void Geometry_MapToRoot_ClampsInsideRegion()
    {
        var region = new ScreenRect(1920, 0, 1920, 1080);
        Assert.Equal((1920, 0), LinuxGeometry.MapToRoot(region, 0, 0));
        Assert.Equal((2880, 540), LinuxGeometry.MapToRoot(region, 0.5, 0.5));
        Assert.Equal((3839, 1079), LinuxGeometry.MapToRoot(region, 1, 1));
        Assert.Equal((1920, 0), LinuxGeometry.MapToRoot(region, -0.2, double.NaN));
        Assert.Equal((3839, 1079), LinuxGeometry.MapToRoot(region, 7, 1.5));
        Assert.Equal((1920, 0), LinuxGeometry.MapToRoot(region, double.PositiveInfinity, double.NegativeInfinity));
        Assert.Equal((5, 6), LinuxGeometry.MapToRoot(new ScreenRect(5, 6, 0, 0), 0.5, 0.5));
    }

    [Fact]
    public void Geometry_VisibleWindowRect_AddsWmFrameAndRemovesClientShadow()
    {
        // 窗口管理器加的标题栏 30、边框 2
        var client = new ScreenRect(102, 130, 800, 600);
        Assert.Equal(new ScreenRect(100, 100, 804, 632), LinuxGeometry.VisibleWindowRect(client, new FrameExtents(2, 2, 30, 2), null));

        // GTK 客户端装饰：窗口本身含阴影，按 _GTK_FRAME_EXTENTS 去掉
        var csd = new ScreenRect(50, 50, 900, 700);
        Assert.Equal(new ScreenRect(70, 60, 860, 660), LinuxGeometry.VisibleWindowRect(csd, new FrameExtents(0, 0, 0, 0), new FrameExtents(20, 20, 10, 30)));

        // 异常的阴影（比窗口还大）忽略
        Assert.Equal(csd, LinuxGeometry.VisibleWindowRect(csd, null, new FrameExtents(500, 500, 0, 0)));

        Assert.Null(FrameExtents.FromCardinals([1, 2, 3]));
        Assert.Null(FrameExtents.FromCardinals([1, 2, 3, 99999]));
        Assert.Equal(new FrameExtents(1, 2, 3, 4), FrameExtents.FromCardinals([1, 2, 3, 4]));

        Assert.Equal(new ScreenRect(0, 0, 50, 40), LinuxGeometry.ClipToRoot(new ScreenRect(-50, -10, 100, 50), 1920, 1080));
        Assert.Equal(new ScreenRect(1900, 1000, 20, 80), LinuxGeometry.ClipToRoot(new ScreenRect(1900, 1000, 300, 300), 1920, 1080));
        Assert.Null(LinuxGeometry.ClipToRoot(new ScreenRect(2000, 0, 100, 100), 1920, 1080));
    }

    [Fact]
    public void Geometry_ReportedBounds_RestartsOnMoveOrVisibilityChange()
    {
        var capturing = new ScreenRect(100, 100, 800, 600);
        var empty = new ScreenRect(0, 0, 0, 0);

        Assert.Equal(capturing, LinuxGeometry.ReportedBounds(capturing, capturing, holdPosition: false));
        // 移动：报告 0×0（保留新位置）促使按新位置重启；远端按住鼠标拖动时暂不跟随
        Assert.Equal(new ScreenRect(300, 120, 0, 0), LinuxGeometry.ReportedBounds(capturing, new ScreenRect(300, 120, 800, 600), holdPosition: false));
        Assert.Equal(new ScreenRect(300, 120, 800, 600), LinuxGeometry.ReportedBounds(capturing, new ScreenRect(300, 120, 800, 600), holdPosition: true));
        // 尺寸变化原样报告（管线按尺寸变化重启）
        Assert.Equal(new ScreenRect(100, 100, 1024, 768), LinuxGeometry.ReportedBounds(capturing, new ScreenRect(100, 100, 1024, 768), holdPosition: true));
        // 不可见：0×0；正在显示占位画面、窗口恢复：报告当前区域
        Assert.Equal(empty, LinuxGeometry.ReportedBounds(capturing, null, holdPosition: false));
        Assert.Equal(empty, LinuxGeometry.ReportedBounds(empty, null, holdPosition: false));
        Assert.Equal(capturing, LinuxGeometry.ReportedBounds(empty, capturing, holdPosition: false));
        Assert.Equal(capturing, LinuxGeometry.ReportedBounds(null, capturing, holdPosition: false));
    }

    [Fact]
    public void Geometry_MonitorList_PrimaryFirstStableIdsDedupAndRootFallback()
    {
        var list = LinuxGeometry.BuildMonitorList(
        [
            new X11MonitorGeometry("DP-2", 3840, 0, 1920, 1080, false),
            new X11MonitorGeometry("HDMI-1", 0, 0, 1920, 1080, false),
            new X11MonitorGeometry("DP-1", 1920, 0, 1920, 1080, true),
            new X11MonitorGeometry("HDMI-1-mirror", 0, 0, 1920, 1080, false), // 镜像
            new X11MonitorGeometry("VIRTUAL1", 0, 0, 0, 0, false)
        ], 5760, 1080);

        Assert.Equal(["DP-1", "HDMI-1", "DP-2"], list.Select(m => m.DeviceName));
        Assert.Equal(["屏幕 1 · 主屏 (1920×1080)", "屏幕 2 (1920×1080)", "屏幕 3 (1920×1080)"], list.Select(m => m.DisplayLabel));
        Assert.All(list, m => Assert.True(m.Id > 0));
        Assert.Equal(LinuxGeometry.MonitorId("DP-1"), list[0].Id);
        Assert.Equal(list.Count, list.Select(m => m.Id).Distinct().Count());
        // 标识只由输出名决定：重启、热插拔后不变
        Assert.Equal(LinuxGeometry.MonitorId("HDMI-1"), LinuxGeometry.MonitorId("HDMI-1"));
        Assert.NotEqual(LinuxGeometry.MonitorId("HDMI-1"), LinuxGeometry.MonitorId("HDMI-2"));

        // 没有主屏：包含原点的一块为主屏
        var noPrimary = LinuxGeometry.BuildMonitorList(
            [new X11MonitorGeometry("B", 1920, 0, 1280, 1024, false), new X11MonitorGeometry("A", 0, 0, 1920, 1080, false)], 3200, 1080);
        Assert.True(noPrimary.Single(m => m.DeviceName == "A").IsPrimary);
        Assert.Equal("A", noPrimary[0].DeviceName);

        // 没有 XRandR 输出：整个根窗口一块屏
        var root = Assert.Single(LinuxGeometry.BuildMonitorList([], 2560, 1600));
        Assert.Equal(("screen", 0, 0, 2560, 1600, true), (root.DeviceName, root.Left, root.Top, root.Width, root.Height, root.IsPrimary));
        Assert.Equal("屏幕 1 · 主屏 (2560×1600)", root.DisplayLabel);
        Assert.Empty(LinuxGeometry.BuildMonitorList([], 0, 0));
    }

    // ---------------- 扫描码 → X 键码 ----------------

    [Theory]
    [InlineData(0x01, false, 1)]    // Esc
    [InlineData(0x1E, false, 30)]   // A
    [InlineData(0x1C, false, 28)]   // Enter
    [InlineData(0x1C, true, 96)]    // 小键盘 Enter
    [InlineData(0x1D, false, 29)]   // 左 Ctrl
    [InlineData(0x1D, true, 97)]    // 右 Ctrl
    [InlineData(0x38, true, 100)]   // 右 Alt / AltGr
    [InlineData(0x35, true, 98)]    // 小键盘 /
    [InlineData(0x37, false, 55)]   // 小键盘 *
    [InlineData(0x37, true, 99)]    // PrintScreen
    [InlineData(0x54, false, 99)]   // Alt+PrintScreen（SysRq）
    [InlineData(0x45, true, 69)]    // NumLock（Windows 约定带 E0）
    [InlineData(0x45, false, 119)]  // Pause
    [InlineData(0x46, false, 70)]   // ScrollLock
    [InlineData(0x46, true, 119)]   // Ctrl+Pause（Break）
    [InlineData(0x47, false, 71)]   // 小键盘 7
    [InlineData(0x47, true, 102)]   // Home
    [InlineData(0x48, true, 103)]   // ↑
    [InlineData(0x4B, true, 105)]   // ←
    [InlineData(0x4D, true, 106)]   // →
    [InlineData(0x50, true, 108)]   // ↓
    [InlineData(0x52, true, 110)]   // Insert
    [InlineData(0x53, true, 111)]   // Delete
    [InlineData(0x53, false, 83)]   // 小键盘 .
    [InlineData(0x5B, true, 125)]   // 左 Win
    [InlineData(0x5C, true, 126)]   // 右 Win
    [InlineData(0x5D, true, 127)]   // 菜单键
    [InlineData(0x57, false, 87)]   // F11
    [InlineData(0x58, false, 88)]   // F12
    [InlineData(0x64, false, 183)]  // F13
    [InlineData(0x6E, false, 193)]  // F23
    [InlineData(0x76, false, 194)]  // F24
    [InlineData(0x56, false, 86)]   // 102 键 \|
    [InlineData(0x73, false, 89)]   // 日文 ろ
    [InlineData(0x7D, false, 124)]  // 日文 ￥
    [InlineData(0x20, true, 113)]   // 静音
    [InlineData(0x30, true, 115)]   // 音量 +
    [InlineData(0x22, true, 164)]   // 播放 / 暂停
    public void KeyMap_ScanCodeToEvdevAndX11Keycode(int scanCode, bool extended, int evdev)
    {
        Assert.Equal(evdev, LinuxKeyMap.ToEvdev((ushort)scanCode, extended));
        Assert.Equal((uint)(evdev + 8), LinuxKeyMap.ToX11Keycode((ushort)scanCode, extended));
    }

    [Fact]
    public void KeyMap_UnknownKeysAreIgnored_AndAllKeycodesAreValid()
    {
        Assert.Null(LinuxKeyMap.ToEvdev(0x00, false));
        Assert.Null(LinuxKeyMap.ToEvdev(0x5A, false));
        Assert.Null(LinuxKeyMap.ToX11Keycode(0x02, true)); // E0 + 数字 1 不存在
        Assert.Null(LinuxKeyMap.ToX11Keycode(0xFF, false));

        int mapped = 0;
        for (int scan = 0; scan <= 0xFF; scan++)
        {
            foreach (bool extended in new[] { false, true })
            {
                if (LinuxKeyMap.ToX11Keycode((ushort)scan, extended) is not { } keycode) continue;
                Assert.InRange(keycode, 8u, 255u);
                mapped++;
            }
        }
        Assert.Equal(LinuxKeyMap.Count, mapped);
        Assert.True(mapped > 120, $"只映射了 {mapped} 个键");
    }

    [Fact]
    public void KeyMap_AgreesWithMouseShareKeyTable()
    {
        // 两个插件的 Linux 注入端对同一物理键必须给出相同的 evdev 键码
        foreach (var key in MouseShare.Platform.KeyCodes.All.Where(k => k.Evdev >= 0))
        {
            Assert.True(LinuxKeyMap.ToEvdev(key.Scan, key.Extended) == key.Evdev,
                $"{key.Name}（0x{key.Scan:X2}{(key.Extended ? " E0" : string.Empty)}）：屏幕共享 {LinuxKeyMap.ToEvdev(key.Scan, key.Extended)?.ToString() ?? "无"}，共享鼠标 {key.Evdev}");
        }
    }

    // ---------------- 鼠标 → XTest ----------------

    [Fact]
    public void MouseButtons_MapToX11Buttons()
    {
        Assert.Equal(1u, LinuxMouseButtons.ToX11Button(RemoteMouseButton.Left));
        Assert.Equal(2u, LinuxMouseButtons.ToX11Button(RemoteMouseButton.Middle));
        Assert.Equal(3u, LinuxMouseButtons.ToX11Button(RemoteMouseButton.Right));
        Assert.Equal(8u, LinuxMouseButtons.ToX11Button(RemoteMouseButton.X1));
        Assert.Equal(9u, LinuxMouseButtons.ToX11Button(RemoteMouseButton.X2));
        Assert.Equal(4u, LinuxMouseButtons.WheelButton(horizontal: false, clicks: 1));
        Assert.Equal(5u, LinuxMouseButtons.WheelButton(horizontal: false, clicks: -2));
        Assert.Equal(7u, LinuxMouseButtons.WheelButton(horizontal: true, clicks: 1));
        Assert.Equal(6u, LinuxMouseButtons.WheelButton(horizontal: true, clicks: -1));
    }

    [Fact]
    public void WheelAccumulator_WholeNotchesPassThrough_SmallDeltasAccumulate()
    {
        var wheel = new WheelAccumulator();
        Assert.Equal(1, wheel.Add(120, 0));
        Assert.Equal(2, wheel.Add(240, 10));
        Assert.Equal(-1, wheel.Add(-120, 20)); // 换向

        // 触控板：第一次不足一格也先滚一格，之后从累积量里扣回，总量不放大
        var smooth = new WheelAccumulator();
        int total = 0;
        for (int i = 0; i < 8; i++) total += smooth.Add(30, 1000 + i * 16);
        Assert.Equal(2, total);
        Assert.Equal(1, smooth.Add(30, 1000 + 8 * 16 + WheelAccumulator.IdleResetMilliseconds + 1)); // 停顿后重新开始
        Assert.Equal(0, smooth.Add(0, 5000));
    }

    [Fact]
    public void InputPlanner_ProducesXTestOperations()
    {
        var vertical = new WheelAccumulator();
        var horizontal = new WheelAccumulator();
        (int, int)? point = (2880, 540);

        var down = LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move | RemoteMouseFlags.LeftDown, 0), point, vertical, horizontal, 0);
        Assert.Equal([X11InputOp.Motion(2880, 540), X11InputOp.Press(1)], down);

        var x2 = LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move | RemoteMouseFlags.XDown | RemoteMouseFlags.XUp, RemoteMouseFlags.XButton2), point, vertical, horizontal, 0);
        Assert.Equal([X11InputOp.Motion(2880, 540), X11InputOp.Press(9), X11InputOp.Release(9)], x2);

        var wheel = LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move | RemoteMouseFlags.Wheel, -240), point, vertical, horizontal, 0);
        Assert.Equal([X11InputOp.Motion(2880, 540), X11InputOp.Press(5), X11InputOp.Release(5), X11InputOp.Press(5), X11InputOp.Release(5)], wheel);

        var hwheel = LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.HWheel, 120), point, vertical, horizontal, 1000);
        Assert.Equal([X11InputOp.Press(7), X11InputOp.Release(7)], hwheel);

        // 异常的大增量最多滚 10 格
        var huge = LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Wheel, 120 * 50), point, new WheelAccumulator(), horizontal, 0);
        Assert.Equal(LinuxInputPlanner.MaxWheelClicksPerMessage * 2, huge.Count);
        Assert.All(huge, op => Assert.Equal(4u, op.Button));

        // 没有可对应的屏幕区域（窗口暂时不可见）：只执行抬起，避免点到其他程序或按键卡住
        Assert.Empty(LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move | RemoteMouseFlags.RightDown, 0), null, vertical, horizontal, 0));
        Assert.Empty(LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Wheel, 120), null, vertical, horizontal, 0));
        Assert.Equal([X11InputOp.Release(3)], LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move | RemoteMouseFlags.RightUp, 0), null, vertical, horizontal, 0));
        Assert.Equal([X11InputOp.Release(2)], LinuxInputPlanner.PlanMouse(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.MiddleUp, 0), null, vertical, horizontal, 0));
    }

    [Fact]
    public void RemoteInputState_TracksHeldButtons()
    {
        var state = new LinuxRemoteInputState();
        Assert.False(state.IsPointerHeld);
        state.Apply(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move | RemoteMouseFlags.LeftDown, 0));
        Assert.True(state.IsPointerHeld);
        state.Apply(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move, 0));
        Assert.True(state.IsPointerHeld);
        state.Apply(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.LeftUp, 0));
        Assert.False(state.IsPointerHeld);
        state.Apply(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.RightDown, 0));
        state.Reset();
        Assert.False(state.IsPointerHeld);
    }

    // ---------------- XGetImage 像素格式 ----------------

    [Fact]
    public void PixelConverter_NativeBgraAndOtherLayouts()
    {
        Assert.True(X11PixelConverter.IsNativeBgra(32, false, 0xFF0000, 0xFF00, 0xFF));
        Assert.False(X11PixelConverter.IsNativeBgra(32, true, 0xFF0000, 0xFF00, 0xFF));
        Assert.False(X11PixelConverter.IsNativeBgra(32, false, 0xFF, 0xFF00, 0xFF0000));
        Assert.False(X11PixelConverter.IsNativeBgra(24, false, 0xFF0000, 0xFF00, 0xFF));

        // 32 位高字节在前（大端 X 服务器）
        Assert.Equal(new byte[] { 0x33, 0x22, 0x11, 255 }, X11PixelConverter.ToBgra([0x00, 0x11, 0x22, 0x33], 1, 1, 4, 32, true, 0xFF0000, 0xFF00, 0xFF));
        // RGB 顺序掩码
        Assert.Equal(new byte[] { 0x33, 0x22, 0x11, 255 }, X11PixelConverter.ToBgra([0x11, 0x22, 0x33, 0x00], 1, 1, 4, 32, false, 0xFF, 0xFF00, 0xFF0000));
        // 24 位每像素，行尾有填充
        Assert.Equal(
            new byte[] { 0x33, 0x22, 0x11, 255, 0x66, 0x55, 0x44, 255 },
            X11PixelConverter.ToBgra([0x33, 0x22, 0x11, 0xEE, 0x66, 0x55, 0x44, 0xEE], 1, 2, 4, 24, false, 0xFF0000, 0xFF00, 0xFF));
        // 16 位 565：纯红、纯绿、纯蓝
        Assert.Equal(
            new byte[] { 0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255 },
            X11PixelConverter.ToBgra([0x00, 0xF8, 0xE0, 0x07, 0x1F, 0x00], 3, 1, 6, 16, false, 0xF800, 0x07E0, 0x001F));
        // 30 位深色（每通道 10 位）
        uint px = (1023u << 20) | (512u << 10) | 0u;
        Assert.Equal(new byte[] { 0, 128, 255, 255 }, X11PixelConverter.ToBgra(BitConverter.GetBytes(px), 1, 1, 4, 32, false, 0x3FF00000, 0xFFC00, 0x3FF));

        Assert.Null(X11PixelConverter.ToBgra([1, 2, 3], 1, 1, 4, 32, false, 0xFF0000, 0xFF00, 0xFF)); // 数据不足
        Assert.Null(X11PixelConverter.ToBgra([1, 2, 3, 4], 1, 1, 4, 8, false, 0xE0, 0x1C, 0x3));      // 8 位调色板不支持
        Assert.Null(X11PixelConverter.ToBgra([1, 2, 3, 4], 1, 1, 4, 32, false, 0xF0F000, 0xFF00, 0xFF)); // 掩码不连续
    }

    // ---------------- 窗口筛选 ----------------

    [Fact]
    public void WindowFilter_TypesStatesProcessNameAndSelf()
    {
        Assert.True(LinuxWindowFilter.IsCapturableType([]));
        Assert.True(LinuxWindowFilter.IsCapturableType(["_NET_WM_WINDOW_TYPE_NORMAL"]));
        Assert.True(LinuxWindowFilter.IsCapturableType(["_KDE_NET_WM_WINDOW_TYPE_OVERRIDE", "_NET_WM_WINDOW_TYPE_DIALOG"]));
        Assert.False(LinuxWindowFilter.IsCapturableType(["_NET_WM_WINDOW_TYPE_DOCK"]));
        Assert.False(LinuxWindowFilter.IsCapturableType(["_NET_WM_WINDOW_TYPE_DESKTOP"]));
        Assert.False(LinuxWindowFilter.IsCapturableType(["_NET_WM_WINDOW_TYPE_TOOLTIP", "_NET_WM_WINDOW_TYPE_NORMAL"]));

        Assert.True(LinuxWindowFilter.IsListedState(["_NET_WM_STATE_MAXIMIZED_VERT", "_NET_WM_STATE_FOCUSED"]));
        Assert.False(LinuxWindowFilter.IsListedState(["_NET_WM_STATE_HIDDEN"]));
        Assert.False(LinuxWindowFilter.IsListedState(["_NET_WM_STATE_SKIP_TASKBAR"]));
        Assert.True(LinuxWindowFilter.IsListedState(["_NET_WM_STATE_SKIP_TASKBAR"], allowSkipTaskbar: true));
        Assert.False(LinuxWindowFilter.IsListedState(["_NET_WM_STATE_HIDDEN"], allowSkipTaskbar: true));

        Assert.Equal("firefox", LinuxWindowFilter.ProcessName("firefox", "Firefox", "Navigator"));
        Assert.Equal("Firefox", LinuxWindowFilter.ProcessName(" ", "Firefox", "Navigator"));
        Assert.Equal("Navigator", LinuxWindowFilter.ProcessName(null, null, "Navigator"));
        Assert.Equal("App", LinuxWindowFilter.ProcessName(null, "", null));
        Assert.Equal("[firefox] 新标签页", MonitorListing.WindowLabel("firefox", "新标签页"));

        Assert.True(LinuxWindowFilter.IsSelfWindow(4321, 4321, "ScreenShare", null, null, "EasyTierClient"));
        Assert.True(LinuxWindowFilter.IsSelfWindow(1000, 4321, "EasyTierClient", null, null, "EasyTierClient"));
        Assert.True(LinuxWindowFilter.IsSelfWindow(0, 4321, null, "easytierclient", null, "EasyTierClient"));
        Assert.False(LinuxWindowFilter.IsSelfWindow(1000, 4321, "code", "code", "Code", "EasyTierClient"));
    }

    [Fact]
    public void Session_X11UsableOnlyOutsideWaylandWithDisplay()
    {
        Assert.True(LinuxSession.IsX11Usable(LinuxDisplayServer.X11, ":0"));
        Assert.True(LinuxSession.IsX11Usable(LinuxDisplayServer.Unknown, ":1")); // startx：XDG_SESSION_TYPE=tty
        Assert.False(LinuxSession.IsX11Usable(LinuxDisplayServer.Wayland, ":0")); // XWayland 兼容层
        Assert.False(LinuxSession.IsX11Usable(LinuxDisplayServer.X11, null));
        Assert.False(LinuxSession.IsX11Usable(LinuxDisplayServer.X11, " "));
        Assert.Equal(LinuxDisplayServer.X11, LinuxSession.Detect("tty", null, ":0"));
    }

    // ---------------- 能力判断 ----------------

    private static LinuxCapabilityInputs ReadyX11() => new()
    {
        IsLinux = true,
        FfmpegFound = true,
        HasX11Grab = true,
        HasHevcVaapiEncoder = true,
        HasHevcNvencEncoder = true,
        HasHevcDecoder = true,
        HasVaapiHwAccel = true,
        HasCudaHwAccel = true,
        RenderNodeCount = 1,
        EncoderProbe = LinuxProbeState.Succeeded,
        DecoderProbe = LinuxProbeState.Succeeded,
        Session = LinuxDisplayServer.X11,
        Display = ":0",
        X11 = LinuxX11Status.Connected,
        HasXTest = true,
        HasPulseInput = true,
        PulseServerAvailable = true
    };

    [Fact]
    public void Capabilities_X11WithAllDependencies_EverythingAvailable()
    {
        var caps = LinuxCapabilities.Build(ReadyX11());
        Assert.True(caps.CanShareScreen && caps.CanShareWindow && caps.CanShareAudio && caps.CanBeControlled && caps.CanView);
        Assert.Null(caps.ScreenShareHint);
        Assert.Null(caps.AudioHint);
        Assert.Null(caps.RemoteControlHint);
        Assert.Null(caps.ViewHint);
        // 只有“程序窗口按屏幕区域采集”的说明
        var notice = Assert.Single(caps.Notices);
        Assert.Equal(NoticeSeverity.Info, notice.Severity);
        Assert.Equal(LinuxHints.WindowRegionCaptureTitle, notice.Title);
        Assert.Equal(caps, LinuxCapabilities.Build(ReadyX11()));
    }

    [Fact]
    public void Capabilities_Wayland_DisablesSharingAndControl_ButKeepsViewing()
    {
        var caps = LinuxCapabilities.Build(ReadyX11() with { Session = LinuxDisplayServer.Wayland, X11 = LinuxX11Status.NotChecked, HasXTest = false });
        Assert.False(caps.CanShare);
        Assert.False(caps.CanBeControlled);
        Assert.False(caps.CanShareAudio);
        Assert.True(caps.CanView);
        Assert.Equal(LinuxHints.WaylandShort, caps.ScreenShareHint);
        Assert.Equal(LinuxHints.WaylandShort, caps.RemoteControlHint);
        var notice = Assert.Single(caps.Notices);
        Assert.Equal(UnixDependencyHints.WaylandTitle, notice.Title);
        Assert.Contains("XWayland", notice.Message);
        Assert.Contains("XTest", notice.Message);
        Assert.Contains("建议注销后在登录界面选择 Xorg（X11）会话", notice.Message);
        Assert.Contains("Xorg（X11）", caps.ScreenShareHint);
    }

    [Fact]
    public void Capabilities_MissingFfmpeg_NothingWorks()
    {
        var caps = LinuxCapabilities.Build(new LinuxCapabilityInputs { Session = LinuxDisplayServer.X11, Display = ":0", X11 = LinuxX11Status.Connected, HasXTest = true });
        Assert.False(caps.CanShare);
        Assert.False(caps.CanView);
        Assert.False(caps.CanBeControlled);
        Assert.False(caps.CanShareAudio);
        Assert.Contains("sudo apt install ffmpeg", caps.ScreenShareHint);
        Assert.Contains("ffmpeg", caps.ViewHint);
        Assert.Equal([UnixDependencyHints.FfmpegMissingTitle], caps.Notices.Select(n => n.Title));

        // 同时是 Wayland：两条提示都给出
        var wayland = LinuxCapabilities.Build(new LinuxCapabilityInputs { Session = LinuxDisplayServer.Wayland, Display = ":0" });
        Assert.Equal([UnixDependencyHints.FfmpegMissingTitle, UnixDependencyHints.WaylandTitle], wayland.Notices.Select(n => n.Title));
    }

    [Fact]
    public void Capabilities_X11Problems_ExplainedPerItem()
    {
        var noDisplay = LinuxCapabilities.Build(ReadyX11() with { Session = LinuxDisplayServer.Unknown, Display = null, X11 = LinuxX11Status.NotChecked, HasXTest = false });
        Assert.False(noDisplay.CanShare);
        Assert.True(noDisplay.CanView);
        Assert.Contains("DISPLAY", noDisplay.ScreenShareHint);
        Assert.Equal(LinuxHints.X11UnavailableTitle, Assert.Single(noDisplay.Notices).Title);

        var noLib = LinuxCapabilities.Build(ReadyX11() with { X11 = LinuxX11Status.LibraryMissing, HasXTest = false });
        Assert.Equal(LinuxHints.X11LibrariesMissing, noLib.ScreenShareHint);
        Assert.Contains("libx11-6", noLib.ScreenShareHint);

        var refused = LinuxCapabilities.Build(ReadyX11() with { X11 = LinuxX11Status.ConnectFailed, HasXTest = false });
        Assert.Contains("DISPLAY=:0", refused.ScreenShareHint);
        Assert.False(refused.CanBeControlled);

        var noXTest = LinuxCapabilities.Build(ReadyX11() with { HasXTest = false });
        Assert.True(noXTest.CanShare);
        Assert.False(noXTest.CanBeControlled);
        Assert.Equal(LinuxHints.XTestMissing, noXTest.RemoteControlHint);

        var noGrab = LinuxCapabilities.Build(ReadyX11() with { HasX11Grab = false });
        Assert.False(noGrab.CanShare);
        Assert.Equal(LinuxHints.X11GrabMissing, noGrab.WindowShareHint);
        Assert.Contains(noGrab.Notices, n => n.Title == LinuxHints.X11GrabMissingTitle);

        var noEncoder = LinuxCapabilities.Build(ReadyX11() with { EncoderProbe = LinuxProbeState.Failed });
        Assert.False(noEncoder.CanShare);
        Assert.True(noEncoder.CanView);
        Assert.StartsWith(VideoEncoderPolicy.NoAnyEncoderMessage, noEncoder.ScreenShareHint);
        Assert.Contains("已尝试 VAAPI / NVENC 硬件编码", noEncoder.ScreenShareHint);
        Assert.Equal(noEncoder.ScreenShareHint, noEncoder.WindowShareHint);
        Assert.Contains(LinuxHints.HardwareDriverNotice, noEncoder.Notices);
        Assert.False(noEncoder.CanBeControlled);

        var noDecoder = LinuxCapabilities.Build(ReadyX11() with { DecoderProbe = LinuxProbeState.Failed });
        Assert.True(noDecoder.CanShare);
        Assert.False(noDecoder.CanView);
        Assert.StartsWith(ScreenShare.Streaming.ScreenShareProtocol.NoDecoderMessage, noDecoder.ViewHint);
        Assert.Contains("已尝试 VAAPI / CUDA 硬件解码", noDecoder.ViewHint);
        Assert.Contains(LinuxHints.HardwareDriverNotice, noDecoder.Notices);

        var noPulseDevice = LinuxCapabilities.Build(ReadyX11() with { HasPulseInput = false, PulseServerAvailable = false });
        Assert.False(noPulseDevice.CanShareAudio);
        Assert.Equal(LinuxHints.PulseInputMissing, noPulseDevice.AudioHint);
        var noPulseServer = LinuxCapabilities.Build(ReadyX11() with { PulseServerAvailable = false });
        Assert.False(noPulseServer.CanShareAudio);
        Assert.Equal(UnixDependencyHints.LinuxSystemAudioUnavailable, noPulseServer.AudioHint);
        Assert.True(noPulseServer.CanShare && noPulseServer.CanBeControlled);
    }

    [Fact]
    public void Capabilities_HardwareEncodeAndDecode_JudgedSeparately()
    {
        // 实测还没结束：按 ffmpeg 编译进来、且有设备的候选判断（开始共享 / 观看时再以实测为准）
        var pending = ReadyX11() with { EncoderProbe = LinuxProbeState.Pending, DecoderProbe = LinuxProbeState.Pending };
        var pendingCaps = LinuxCapabilities.Build(pending);
        Assert.True(pendingCaps.CanShare && pendingCaps.CanView);
        Assert.Equal(LinuxHints.WindowRegionCaptureTitle, Assert.Single(pendingCaps.Notices).Title);

        // 只有 VAAPI 却没有渲染节点：两边都不行，提示装驱动（驱动提示只出现一次）
        var noNodes = LinuxCapabilities.Build(pending with { HasHevcNvencEncoder = false, HasCudaHwAccel = false, RenderNodeCount = 0 });
        Assert.False(noNodes.CanShare);
        Assert.False(noNodes.CanView);
        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + LinuxHints.NoRenderNode + UnixDependencyHints.SoftwareEncoderHint, noNodes.ScreenShareHint);
        Assert.Equal(ScreenShare.Streaming.ScreenShareProtocol.NoDecoderMessage + LinuxHints.NoRenderNode, noNodes.ViewHint);
        Assert.Equal([LinuxHints.HardwareDriverTitle], noNodes.Notices.Select(n => n.Title));

        // NVIDIA：没有渲染节点也能用 NVENC / CUDA
        var nvidia = LinuxCapabilities.Build(pending with { HasHevcVaapiEncoder = false, HasVaapiHwAccel = false, RenderNodeCount = 0 });
        Assert.True(nvidia.CanShare && nvidia.CanView);

        // 实测结果优先于候选：实测成功即可用；实测失败即不可用
        Assert.True(LinuxCapabilities.Build(ReadyX11() with { RenderNodeCount = 0, HasHevcNvencEncoder = false, HasCudaHwAccel = false }).CanView);
        Assert.False(LinuxCapabilities.Build(pending with { DecoderProbe = LinuxProbeState.Failed }).CanView);

        // ffmpeg 自身缺少硬件编码器 / hevc 解码器 / 硬件加速：提示换 ffmpeg，不提示装驱动
        var ffmpegLacks = LinuxCapabilities.Build(ReadyX11() with
        {
            HasHevcVaapiEncoder = false,
            HasHevcNvencEncoder = false,
            EncoderProbe = LinuxProbeState.Failed,
            HasHevcDecoder = false,
            DecoderProbe = LinuxProbeState.Failed
        });
        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + LinuxHints.FfmpegNoAnyHardwareEncoder + UnixDependencyHints.SoftwareEncoderHint, ffmpegLacks.ScreenShareHint);
        Assert.Equal(ScreenShare.Streaming.ScreenShareProtocol.NoDecoderMessage + LinuxHints.FfmpegNoHevcDecoder, ffmpegLacks.ViewHint);
        Assert.DoesNotContain(LinuxHints.HardwareDriverNotice, ffmpegLacks.Notices);
        Assert.Empty(ffmpegLacks.Notices);
        var noHwAccel = LinuxCapabilities.Build(ReadyX11() with { HasVaapiHwAccel = false, HasCudaHwAccel = false, DecoderProbe = LinuxProbeState.Failed });
        Assert.Equal(ScreenShare.Streaming.ScreenShareProtocol.NoDecoderMessage + LinuxHints.FfmpegNoHardwareDecode, noHwAccel.ViewHint);
        Assert.True(noHwAccel.CanShare);

        // Wayland：不能共享的原因是 Wayland，编码器缺失不再额外提示装驱动；观看仍按硬解判断
        var wayland = LinuxCapabilities.Build(ReadyX11() with
        {
            Session = LinuxDisplayServer.Wayland,
            X11 = LinuxX11Status.NotChecked,
            EncoderProbe = LinuxProbeState.Failed
        });
        Assert.Equal(LinuxHints.WaylandShort, wayland.ScreenShareHint);
        Assert.True(wayland.CanView);
        Assert.Equal([UnixDependencyHints.WaylandTitle], wayland.Notices.Select(n => n.Title));
        var waylandNoDecode = LinuxCapabilities.Build(ReadyX11() with { Session = LinuxDisplayServer.Wayland, X11 = LinuxX11Status.NotChecked, DecoderProbe = LinuxProbeState.Failed });
        Assert.False(waylandNoDecode.CanView);
        Assert.Contains(LinuxHints.HardwareDriverNotice, waylandNoDecode.Notices);

        // 能力入口（设置页“本机能力”）直接读这些字段
        var entries = ScreenShare.Streaming.ScreenShareUi.CapabilityEntries(noNodes);
        Assert.Equal("无法共享：" + ScreenShare.Streaming.ScreenShareUi.OneLine(noNodes.ScreenShareHint!), entries[0]["value"]);
        Assert.Equal("无法观看：" + ScreenShare.Streaming.ScreenShareUi.OneLine(noNodes.ViewHint!), entries[1]["value"]);
    }

    [Fact]
    public void Hints_HardwareProblems_AndSoftwareFallbackWording()
    {
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoHardwareEncoder, false), LinuxHints.HardwareEncoderProblem(false, false, false, 2));
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.NoRenderNode, true), LinuxHints.HardwareEncoderProblem(true, false, false, 0));
        var tried = LinuxHints.HardwareEncoderProblem(true, true, true, 1);
        Assert.True(tried.DriverRelated);
        Assert.StartsWith("已尝试 VAAPI / NVENC / QSV 硬件编码，均无法进行 H.265 编码：", tried.Reason);
        Assert.EndsWith(LinuxHints.DriverProblemCauses, tried.Reason);
        Assert.StartsWith("已尝试 NVENC 硬件编码", LinuxHints.HardwareEncoderProblem(true, true, false, 0).Reason);

        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoHevcDecoder, false), LinuxHints.HardwareDecoderProblem(false, true, true, 1));
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoHardwareDecode, false), LinuxHints.HardwareDecoderProblem(true, false, false, 1));
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.NoRenderNode, true), LinuxHints.HardwareDecoderProblem(true, true, false, 0));
        Assert.StartsWith("已尝试 CUDA 硬件解码，均无法解码 H.265：", LinuxHints.HardwareDecoderProblem(true, true, true, 0).Reason);
        Assert.StartsWith("已尝试 VAAPI 硬件解码", LinuxHints.HardwareDecoderProblem(true, true, false, 3).Reason);

        Assert.Equal(VideoEncoderPolicy.NoHardwareEncoderMessage + tried.Reason, LinuxHints.EncoderMissing(tried));
        Assert.Equal(ScreenShare.Streaming.ScreenShareProtocol.NoDecoderMessage + LinuxHints.NoRenderNode,
            LinuxHints.DecoderMissing(new LinuxHardwareCodecProblem(LinuxHints.NoRenderNode, true)));

        // 驱动安装提示：Intel / AMD / NVIDIA 各给出办法
        foreach (var keyword in new[] { "intel-media-va-driver", "libva", "mesa-va-drivers", "NVIDIA", "专有驱动", "NVENC", "CUDA", "vainfo" })
        {
            Assert.Contains(keyword, LinuxHints.HardwareDriverAdvice);
        }
        Assert.Equal(NoticeSeverity.Warning, LinuxHints.HardwareDriverNotice.Severity);

        // 硬件不可用的原因只说硬件（驱动、渲染节点、ffmpeg 组件），不提 libx264 / 软件编解码
        var hardwareTexts = StaticTexts.Of(typeof(LinuxHints))
            .Where(t => t.Name != nameof(LinuxHints.HardwareDriverAdvice))
            .Select(t => t.Text)
            .Concat(
            [
                tried.Reason,
                LinuxHints.HardwareDecoderProblem(true, true, true, 1).Reason,
                LinuxHints.X11Unavailable(":0"),
                LinuxHints.X11Unavailable(null)
            ])
            .ToList();
        Assert.True(hardwareTexts.Count > 20);
        foreach (var text in hardwareTexts)
        {
            foreach (var banned in new[] { "libx264", "openh264", "软解", "软件编码", "软件解码" })
            {
                Assert.DoesNotContain(banned, text, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 2.0.3 起 H.264 可回退到软件编解码：驱动说明提到回退；硬件与软件都不可用时才“无法共享”，并提示装带 libx264 的 ffmpeg
        Assert.Contains("软件编解码", LinuxHints.HardwareDriverAdvice);
        Assert.EndsWith(UnixDependencyHints.SoftwareEncoderHint, LinuxHints.EncoderMissingAny(tried));
        Assert.Contains("libx264", LinuxHints.EncoderMissingAny(tried));
        Assert.Contains("H.264 软件编码（CPU 占用较高）", LinuxHints.SoftwareShareNotice.Message);
        Assert.Contains("H.264 软件解码", LinuxHints.SoftwareViewNotice.Message);
        Assert.Equal(NoticeSeverity.Info, LinuxHints.SoftwareShareNotice.Severity);
        Assert.Contains("硬件与软件均不可用", LinuxHints.DecoderMissing(tried));
    }

    [Fact]
    public async Task HardwareProbe_StateOfTasks()
    {
        var pending = new TaskCompletionSource<FfmpegDecoderOptions>();
        Assert.Equal(LinuxProbeState.Pending, LinuxHardwareProbe.StateOf(pending.Task, d => d.SupportsHardware));

        var vaapi = new FfmpegDecoderOptions(new FfmpegHardwareDecoder("vaapi:/dev/dri/renderD128", ["-hwaccel", "vaapi"], "vaapi"));
        Assert.Equal(LinuxProbeState.Succeeded, LinuxHardwareProbe.StateOf(Task.FromResult(vaapi), d => d.SupportsHardware));
        Assert.Equal(LinuxProbeState.Failed, LinuxHardwareProbe.StateOf(Task.FromResult(FfmpegDecoderOptions.None), d => d.SupportsHardware));
        Assert.Equal(LinuxProbeState.Failed, LinuxHardwareProbe.StateOf(Task.FromException<FfmpegDecoderOptions>(new IOException()), d => d.SupportsHardware));
        Assert.Equal(LinuxProbeState.Failed, LinuxHardwareProbe.StateOf(Task.FromResult(vaapi), _ => throw new InvalidOperationException()));

        IReadOnlyList<FfmpegEncoderProfile> none = [];
        var encoders = new TaskCompletionSource<IReadOnlyList<FfmpegEncoderProfile>>();
        var probe = new LinuxHardwareProbe(pending.Task, encoders.Task);
        Assert.Equal((LinuxProbeState.Pending, LinuxProbeState.Pending), (probe.DecoderState, probe.EncoderState));
        Assert.False(probe.Wait(TimeSpan.FromMilliseconds(20)));
        Assert.False(probe.Wait(TimeSpan.FromSeconds(-1)));
        encoders.SetResult([FfmpegEncoderProfiles.Nvenc]);
        Assert.Equal(LinuxProbeState.Succeeded, probe.EncoderState);
        pending.SetResult(FfmpegDecoderOptions.None);
        Assert.True(probe.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(LinuxProbeState.Failed, probe.DecoderState);
        Assert.Equal(LinuxProbeState.Failed, new LinuxHardwareProbe(Task.FromResult(vaapi), Task.FromResult(none)).EncoderState);
        Assert.Same(FfmpegDecoderOptions.None, await pending.Task);
    }

    [Fact]
    public async Task Platform_OnNonLinux_ReportsUnsupported_WithoutTouchingX11()
    {
        if (OperatingSystem.IsLinux())
        {
            output.WriteLine("跳过：本测试验证非 Linux 系统上的降级行为");
            return;
        }
        // 有 ffmpeg（伪造）但不是 Linux：不能共享、被控与观看（不做 VAAPI / CUDA 硬解实测）；构造、选源、注入、光标都不得调用 X11
        var toolchain = new FfmpegToolchain(() => Environment.ProcessPath, FfmpegInfo.Minimal);
        var platform = new LinuxScreenSharePlatform(toolchain);
        var caps = platform.GetCapabilities();
        Assert.False(caps.CanShare);
        Assert.False(caps.CanBeControlled);
        Assert.False(caps.CanView);
        Assert.Equal(LinuxHints.NotLinux, caps.ScreenShareHint);
        Assert.Equal(LinuxHints.NotLinux, caps.ViewHint);
        Assert.DoesNotContain(LinuxHints.HardwareDriverNotice, caps.Notices);

        var cursor = Assert.IsType<LinuxCursorSource>(platform.CursorSource);
        Assert.Same(cursor, platform.CursorSource);
        Assert.Null(cursor.Sample(new VideoCaptureTarget("fullscreen", 0, 1, "HDMI-1", "wgc")));
        Assert.Null(cursor.GetShape(0));
        Assert.Null(cursor.GetShape(12345));

        Assert.Empty(platform.Sources.GetWindows());
        Assert.Empty(platform.Sources.GetMonitors());
        Assert.False(platform.Sources.IsValidWindow(0x3a00007));
        Assert.Null(await platform.Sources.CaptureWindowThumbnailAsync(0x3a00007, 288, 162));
        Assert.Null(await platform.Sources.CaptureMonitorThumbnailAsync(new CapturableMonitorInfo(1, "HDMI-1", 0, 0, 1920, 1080, true, ""), 288, 162));
        platform.InputInjector.InjectMouse(new VideoCaptureTarget("fullscreen", 0, 1, "HDMI-1", "wgc"), 0.5, 0.5, RemoteMouseFlags.Move | RemoteMouseFlags.LeftDown, 0);
        platform.InputInjector.InjectKey(0x1E, false, true);

        var backend = new LinuxCaptureBackend();
        var target = new VideoCaptureTarget("window", 0x3a00007, 0, "", "wgc");
        Assert.Equal(LinuxHints.NotLinux, backend.CreateCaptureInput(target, 30, FfmpegInfo.Minimal("ffmpeg")).Error);
        Assert.False(backend.IsTargetClosed(target));
        Assert.True(backend.IsTargetClosed(target with { WindowId = 0 }));
        Assert.False(backend.IsTargetClosed(new VideoCaptureTarget("fullscreen", 0, 1, "", "wgc")));
        Assert.Null(backend.GetTargetBounds(target));
        Assert.Empty(backend.GetHardwareEncoders(FfmpegInfo.Minimal("ffmpeg")));
        Assert.Null(((IFfmpegCaptureBackend)backend).DescribeMissingHardwareEncoder(FfmpegInfo.Minimal("ffmpeg")));
    }

    // ---------------- 声音与硬件编解码参数 ----------------

    [Fact]
    public void MediaDevices_PulseCaptureAndPlaybackArgs()
    {
        var capture = LinuxMediaDevices.PulseCaptureArgs();
        Assert.Equal(["-f", "pulse"], capture.Take(2));
        Assert.Equal(["-i", "@DEFAULT_MONITOR@"], capture.TakeLast(2));
        Assert.Equal("48000", capture[capture.ToList().IndexOf("-sample_rate") + 1]);
        Assert.Equal("2", capture[capture.ToList().IndexOf("-channels") + 1]);
        // 完整命令：输出 s16le 48 kHz 立体声，交给 OpusPcmEncoder（20 ms 一包）
        var full = FfmpegArgs.BuildPcmCapture(capture);
        Assert.Equal(["-ac", "2", "-ar", "48000", "-f", "s16le"], full.SkipWhile(a => a != "-ac").Take(6));

        Assert.Equal(["-f", "pulse"], LinuxMediaDevices.SelectPlaybackArgs(true, true, true)!.Take(2));
        Assert.Equal("default", LinuxMediaDevices.SelectPlaybackArgs(true, true, true)!.Last());
        Assert.Equal(["-f", "alsa", "default"], LinuxMediaDevices.SelectPlaybackArgs(true, true, false));
        Assert.Equal(["-f", "pulse"], LinuxMediaDevices.SelectPlaybackArgs(true, false, false)!.Take(2));
        Assert.Equal(["-f", "alsa", "default"], LinuxMediaDevices.SelectPlaybackArgs(false, true, true));
        Assert.Null(LinuxMediaDevices.SelectPlaybackArgs(false, false, true));

        Assert.True(LinuxMediaDevices.IsPulseServerAvailable("unix:/run/user/1000/pulse/native", null, _ => false));
        Assert.True(LinuxMediaDevices.IsPulseServerAvailable(null, "/run/user/1000/", p => p == "/run/user/1000/pulse/native"));
        Assert.False(LinuxMediaDevices.IsPulseServerAvailable(null, "/run/user/1000", _ => false));
        Assert.False(LinuxMediaDevices.IsPulseServerAvailable(null, null, _ => true));
        Assert.False(LinuxMediaDevices.IsPulseServerAvailable(null, "/run/user/1000", _ => throw new IOException()));
    }

    [Fact]
    public void MediaDevices_HardwareCandidatesInPreferenceOrder()
    {
        var ffmpeg = FakeFfmpeg(
            encoders: ["libx264", "h264_vaapi", "hevc_vaapi", "h264_nvenc", "h264_qsv", "hevc_qsv"],
            hwaccels: ["vaapi", "cuda"]);
        string[] nodes = ["/dev/dri/renderD128", "/dev/dri/renderD129"];

        // 只有 H.265 硬件编码器（ffmpeg 没有 hevc_nvenc，因此不列）
        var hevc = LinuxMediaDevices.HardwareEncoderCandidates(ffmpeg, nodes);
        Assert.Equal(["hevc_vaapi", "hevc_vaapi", "hevc_qsv"], hevc.Select(p => p.Name));
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD129"], hevc[1].GlobalArgs);
        Assert.Equal(["hevc_qsv"], LinuxMediaDevices.HardwareEncoderCandidates(ffmpeg, []).Select(p => p.Name));

        var decoders = LinuxMediaDevices.HardwareDecodeCandidates(ffmpeg, nodes);
        Assert.Equal(["vaapi:/dev/dri/renderD128", "vaapi:/dev/dri/renderD129", "cuda"], decoders.Select(d => d.Name));
        Assert.Equal(["-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128"], decoders[0].Args);
        Assert.Empty(LinuxMediaDevices.HardwareDecodeCandidates(FakeFfmpeg(encoders: [], hwaccels: []), nodes));

        // 硬解探测：强制硬件帧再 hwdownload（软件解码的帧过不了 hwdownload）
        var probe = LinuxMediaDevices.BuildDecodeProbeArgs(decoders[0], "/tmp/sample.hevc");
        Assert.Equal(["-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128", "-hwaccel_output_format", "vaapi", "-f", "hevc", "-i", "/tmp/sample.hevc"],
            probe.SkipWhile(a => a != "-hwaccel").Take(10));
        Assert.Contains("hwdownload,format=nv12", probe);

        // 编码探测与正式共享用同一套参数：无 B 帧、固定关键帧间隔、输出 Annex B
        var encodeProbe = LinuxMediaDevices.BuildEncodeProbeArgs(FfmpegEncoderProfiles.Vaapi(), new Version(6, 1));
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD128"], encodeProbe.SkipWhile(a => a != "-vaapi_device").Take(2));
        Assert.Equal(["-bf", "0"], encodeProbe.SkipWhile(a => a != "-bf").Take(2));
        Assert.Contains(encodeProbe, a => a.EndsWith(",format=nv12,hwupload", StringComparison.Ordinal));
        Assert.Equal(["-f", "hevc", "pipe:1"], encodeProbe.TakeLast(3));

        // 观看时使用的硬件解码方式与探测一致（同样强制硬件帧）
        var hw = LinuxMediaDevices.ToHardwareDecoder(decoders[0]);
        Assert.Equal(("vaapi:/dev/dri/renderD128", "vaapi"), (hw.Name, hw.HardwareFormat));
        Assert.Equal(decoders[0].Args, hw.Args);
    }

    [Fact]
    public void MediaDevices_DecoderOptions_ForceHardwareFrames()
    {
        var ffmpeg = FakeFfmpeg(encoders: [], hwaccels: ["vaapi", "cuda"]);
        var candidates = LinuxMediaDevices.HardwareDecodeCandidates(ffmpeg, ["/dev/dri/renderD129"]);

        // VAAPI：-hwaccel vaapi -hwaccel_device 节点 -hwaccel_output_format vaapi，滤镜以 hwdownload 开头（软件回退的帧过不了）
        var vaapi = FfmpegArgs.BuildDecode(1280, 720, LinuxMediaDevices.ToHardwareDecoder(candidates[0]), new Version(6, 1));
        Assert.Equal(
            ["-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD129", "-hwaccel_output_format", "vaapi", "-f", "hevc", "-i", "pipe:0"],
            vaapi.SkipWhile(a => a != "-hwaccel").Take(10));
        string filter = vaapi[vaapi.IndexOf("-vf") + 1];
        Assert.StartsWith("hwdownload,format=nv12,", filter);
        Assert.EndsWith("format=bgra", filter);
        Assert.Equal(["-f", "rawvideo", "pipe:1"], vaapi.TakeLast(3));

        // CUDA（NVDEC）：-hwaccel cuda -hwaccel_output_format cuda
        var cuda = FfmpegArgs.BuildDecode(1920, 1080, LinuxMediaDevices.ToHardwareDecoder(candidates[1]), null);
        Assert.Equal(["-hwaccel", "cuda", "-hwaccel_output_format", "cuda", "-f", "hevc"], cuda.SkipWhile(a => a != "-hwaccel").Take(6));
        Assert.StartsWith("hwdownload,format=nv12,", cuda[cuda.IndexOf("-vf") + 1]);
        Assert.DoesNotContain(cuda, a => a.Contains("h264", StringComparison.OrdinalIgnoreCase));

        // 没有可试的硬解方式（或 ffmpeg 没有 hevc 解码器）：直接判定不能硬解，不启动 ffmpeg
        Assert.Same(FfmpegDecoderOptions.None, LinuxMediaDevices.ProbeHardwareDecoder(FakeFfmpeg(encoders: [], hwaccels: []), ["/dev/dri/renderD128"]));
        Assert.Same(FfmpegDecoderOptions.None, LinuxMediaDevices.ProbeHardwareDecoder(FakeFfmpeg(encoders: [], hwaccels: ["vaapi"]), []));
        Assert.Same(FfmpegDecoderOptions.None, LinuxMediaDevices.ProbeHardwareDecoder(FakeFfmpeg(encoders: [], hwaccels: ["cuda"], decoders: []), []));
    }

    [Fact]
    public void MediaDevices_EncoderProbe_WithoutLavfi_AndMissingEncoderReason()
    {
        // 没有 lavfi 无法试编：给出未经确认的候选，VAAPI 只给第一个渲染节点（不启动 ffmpeg）
        var noLavfi = FakeFfmpeg(encoders: ["hevc_vaapi", "hevc_nvenc", "hevc_qsv"], hwaccels: [], inputs: ["x11grab"]);
        var unconfirmed = LinuxMediaDevices.ProbeHardwareEncoders(noLavfi, ["/dev/dri/renderD128", "/dev/dri/renderD129"]);
        Assert.Equal(["hevc_vaapi", "hevc_nvenc", "hevc_qsv"], unconfirmed.Select(p => p.Name));
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD128"], unconfirmed[0].GlobalArgs);
        Assert.Equal(["hevc_nvenc"], LinuxMediaDevices.ProbeHardwareEncoders(noLavfi with { Encoders = new HashSet<string>(["hevc_nvenc", "h264_nvenc"]) }, []).Select(p => p.Name));
        Assert.Empty(LinuxMediaDevices.ProbeHardwareEncoders(FakeFfmpeg(encoders: ["libx264", "libx265", "h264_vaapi"], hwaccels: []), ["/dev/dri/renderD128"]));

        // 开始共享时所有硬件编码器都失败：补充原因（ffmpeg 没有硬件编码器时与渲染节点无关）
        Assert.Equal(LinuxHints.FfmpegNoHardwareEncoder, LinuxMediaDevices.DescribeMissingHardwareEncoder(FakeFfmpeg(encoders: ["libx264", "libx265"], hwaccels: ["vaapi"])));
        Assert.Contains("NVENC", LinuxMediaDevices.DescribeMissingHardwareEncoder(FakeFfmpeg(encoders: ["hevc_nvenc"], hwaccels: [])));
    }

    // ---------------- XFixes 光标 ----------------

    [Fact]
    public void XFixesCursorImage_LayoutMatchesXfixesHeaderOnLp64()
    {
        if (IntPtr.Size != 8)
        {
            output.WriteLine("跳过：只在 64 位进程中核对 LP64 布局");
            return;
        }
        // <X11/extensions/Xfixes.h>：short x, y; unsigned short width, height, xhot, yhot; unsigned long cursor_serial;
        // unsigned long *pixels; Atom atom; const char *name;
        Assert.Equal(0, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.x)));
        Assert.Equal(2, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.y)));
        Assert.Equal(4, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.width)));
        Assert.Equal(6, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.height)));
        Assert.Equal(8, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.xhot)));
        Assert.Equal(10, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.yhot)));
        Assert.Equal(16, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.cursor_serial)));
        Assert.Equal(24, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.pixels)));
        Assert.Equal(32, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.atom)));
        Assert.Equal(40, (int)System.Runtime.InteropServices.Marshal.OffsetOf<XFixesCursorImage>(nameof(XFixesCursorImage.name)));
        Assert.Equal(48, System.Runtime.InteropServices.Marshal.SizeOf<XFixesCursorImage>());
        Assert.Equal(48, System.Runtime.CompilerServices.Unsafe.SizeOf<XFixesCursorImage>());
        // 字段类型宽度：x / y 有符号 16 位（根窗口坐标可为负）
        Assert.Equal(typeof(short), typeof(XFixesCursorImage).GetField(nameof(XFixesCursorImage.x))!.FieldType);
        Assert.Equal(typeof(ushort), typeof(XFixesCursorImage).GetField(nameof(XFixesCursorImage.width))!.FieldType);
    }

    [Fact]
    public void CursorPixels_Lp64LongsToStraightBgra()
    {
        ulong[] pixels =
        [
            0xFF10_2030UL,                // 不透明（高 32 位为 0）
            0xFFFF_FFFF_FF10_2030UL,      // 不透明，Xlib 按 int 符号扩展后高 32 位全为 1：只取低 32 位
            0xFFFF_FFFF_8040_2010UL,      // 半透明，预乘：A=0x80 R=0x40 G=0x20 B=0x10
            0x0000_0000UL,                // 全透明
            0xDEAD_BEEF_0000_0000UL,      // 高位杂值、低 32 位为 0：全透明
            0x00FF_FFFFUL                 // alpha 为 0 但颜色非 0（不合法的预乘值）：清零
        ];
        var bgra = LinuxCursorPixels.ToBgra(pixels, 3, 2);
        Assert.Equal(
            new byte[]
            {
                0x30, 0x20, 0x10, 0xFF,
                0x30, 0x20, 0x10, 0xFF,
                32, 64, 128, 0x80,
                0, 0, 0, 0,
                0, 0, 0, 0,
                0, 0, 0, 0
            },
            bgra);

        // 去预乘后再预乘回到原值（误差不超过 1）
        var roundTrip = (byte[])bgra.Clone();
        CursorBitmaps.Premultiply(roundTrip);
        Assert.InRange(roundTrip[8], 0x0F, 0x11);
        Assert.InRange(roundTrip[9], 0x1F, 0x21);
        Assert.InRange(roundTrip[10], 0x3F, 0x41);

        Assert.False(LinuxCursorPixels.IsFullyTransparent(bgra));
        Assert.True(LinuxCursorPixels.IsFullyTransparent(LinuxCursorPixels.ToBgra([0UL, 0xFFFF_FFFF_0000_0000UL], 2, 1)));
        Assert.True(LinuxCursorPixels.IsFullyTransparent([]));

        Assert.Throws<ArgumentException>(() => LinuxCursorPixels.ToBgra(pixels, 4, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => LinuxCursorPixels.ToBgra(pixels, 0, 2));
    }

    [Fact]
    public void CursorPixels_ShapeKey_SerialOrContentHash()
    {
        ulong[] arrow = [0xFF00_0000UL, 0xFFFF_FFFFUL, 0, 0xFF00_0000UL];
        Assert.Equal(17, LinuxCursorPixels.ShapeKey(17, arrow, 2, 2, 0, 0));
        Assert.Equal(17, LinuxCursorPixels.ShapeKey(0xFFFF_FFFF_0000_0011UL, arrow, 2, 2, 0, 0));
        Assert.Equal(0xFFFF_FFFFL, LinuxCursorPixels.ShapeKey(0xFFFF_FFFFUL, arrow, 2, 2, 0, 0));

        // serial 为 0：内容哈希（带 2^32 标志位，不为 0、不与任何 serial 冲突），相同内容相同 key
        long content = LinuxCursorPixels.ShapeKey(0, arrow, 2, 2, 0, 0);
        Assert.True(content >= LinuxCursorPixels.ContentKeyFlag && content < LinuxCursorPixels.ContentKeyFlag * 2);
        Assert.Equal(content, LinuxCursorPixels.ShapeKey(0, (ulong[])arrow.Clone(), 2, 2, 0, 0));
        // 符号扩展的高位不影响 key
        Assert.Equal(content, LinuxCursorPixels.ShapeKey(0, [0xFFFF_FFFF_FF00_0000UL, 0xFFFF_FFFF_FFFF_FFFFUL, 0, 0xFF00_0000UL], 2, 2, 0, 0));
        Assert.NotEqual(content, LinuxCursorPixels.ShapeKey(0, arrow, 2, 2, 1, 0));
        Assert.NotEqual(content, LinuxCursorPixels.ShapeKey(0, arrow, 4, 1, 0, 0));
        Assert.NotEqual(content, LinuxCursorPixels.ShapeKey(0, [0xFF00_0000UL, 0xFFFF_FFFEUL, 0, 0xFF00_0000UL], 2, 2, 0, 0));
    }

    [Fact]
    public void CursorGeometry_RootToSourceCoordinates_InverseOfInjection()
    {
        var region = new ScreenRect(1920, 0, 1920, 1080);
        Assert.Equal((0.0, 0.0), LinuxGeometry.ToSourceCoordinates(region, 1920, 0));
        Assert.Equal((0.5, 0.5), LinuxGeometry.ToSourceCoordinates(region, 2880, 540));
        // 区域外：超出 0–1（服务端按不可见处理），不截断
        var (leftX, _) = LinuxGeometry.ToSourceCoordinates(region, 100, 540);
        Assert.True(leftX < 0);
        var (rightX, belowY) = LinuxGeometry.ToSourceCoordinates(region, 3840, 1080);
        Assert.Equal((1.0, 1.0), (rightX, belowY));
        Assert.Equal((-1.0, 0.0), LinuxGeometry.ToSourceCoordinates(new ScreenRect(10, 20, 0, 0), 9, 20)); // 零尺寸按 1 处理，不除零

        // 与远控注入同一坐标系：光标所在像素换算后再按注入规则映射回去，回到同一像素（浮点误差最多差 1 像素）
        var window = new ScreenRect(-37, 123, 1001, 77);
        for (int px = window.Left; px < window.Left + window.Width; px += 7)
        {
            for (int py = window.Top; py < window.Top + window.Height; py += 5)
            {
                var (sx, sy) = LinuxGeometry.ToSourceCoordinates(window, px, py);
                var (rx, ry) = LinuxGeometry.MapToRoot(window, sx, sy);
                Assert.InRange(px - rx, 0, 1);
                Assert.InRange(py - ry, 0, 1);
            }
        }
        Assert.Equal((2880, 540), LinuxGeometry.MapToRoot(region, 0.5, 0.5));
    }

    [Fact]
    public void CursorTracker_SerialKeys_CachesShapes_AndMapsToCaptureRegion()
    {
        var tracker = new LinuxCursorTracker();
        var region = new ScreenRect(1920, 0, 1920, 1080);
        // 2×2，热点 (1,1)；预乘半透明像素
        ulong[] pixels = [0xFF00_0000UL, 0xFFFF_FFFF_FFFF_FFFFUL, 0x8040_2010UL, 0];
        var first = tracker.Process(new XFixesCursorSnapshot(2880, 540, 2, 2, 1, 1, 42, pixels), region);
        Assert.Equal(new CursorSample(true, 0.5, 0.5, 42), first);
        Assert.Equal(42UL, tracker.KnownSerial);
        Assert.Equal(1, tracker.CachedShapeCount);

        var shape = tracker.GetShape(42);
        Assert.NotNull(shape);
        Assert.Equal((2, 2, 1, 1), (shape!.Width, shape.Height, shape.HotspotX, shape.HotspotY));
        Assert.Equal(new byte[] { 0, 0, 0, 255, 255, 255, 255, 255, 32, 64, 128, 128, 0, 0, 0, 0 }, shape.Bgra);
        Assert.True(CursorBitmaps.IsValid(shape));

        // 同一 serial：读取时省略像素，沿用缓存，不重新换算
        var moved = tracker.Process(new XFixesCursorSnapshot(1920, 1080, 2, 2, 1, 1, 42, null), region);
        Assert.Equal(new CursorSample(true, 0.0, 1.0, 42), moved);
        Assert.Equal(1, tracker.CachedShapeCount);

        // 省略了像素但缓存里没有该 serial（不应发生）：本次用默认箭头，下次读取带上像素
        var unknown = tracker.Process(new XFixesCursorSnapshot(2000, 10, 2, 2, 0, 0, 43, null), region);
        Assert.Equal(0, unknown.ShapeKey);
        Assert.True(unknown.Visible);
        Assert.Equal(0UL, tracker.KnownSerial);

        // 新形状（I 形光标）：热点越界时限制在图像内
        var ibeam = tracker.Process(new XFixesCursorSnapshot(1000, 10, 1, 3, 5, 9, 44, [0xFF00_0000UL, 0xFF00_0000UL, 0xFF00_0000UL]), region);
        Assert.Equal(44, ibeam.ShapeKey);
        Assert.True(ibeam.SourceX < 0); // 光标在共享的显示器左侧
        Assert.Equal((0, 2), (tracker.GetShape(44)!.HotspotX, tracker.GetShape(44)!.HotspotY));
        Assert.Equal(44UL, tracker.KnownSerial);
        Assert.Null(tracker.GetShape(0));
        Assert.Null(tracker.GetShape(999));
    }

    [Fact]
    public void CursorTracker_HiddenCursor_ContentKeys_InvalidSizes_AndFifoEviction()
    {
        var region = new ScreenRect(0, 0, 100, 100);

        // 全透明（程序隐藏光标）：不可见，不发送空白形状
        var tracker = new LinuxCursorTracker();
        var hidden = tracker.Process(new XFixesCursorSnapshot(50, 50, 2, 1, 0, 0, 7, [0UL, 0xFFFF_FFFF_0000_0000UL]), region);
        Assert.Equal(new CursorSample(false, 0.5, 0.5, 0), hidden);
        Assert.Equal(7UL, tracker.KnownSerial);
        Assert.False(tracker.Process(new XFixesCursorSnapshot(60, 50, 2, 1, 0, 0, 7, null), region).Visible);

        // serial 为 0：每次带像素，按内容哈希得到稳定的 key，不改变 KnownSerial
        var content = new LinuxCursorTracker();
        ulong[] arrow = [0xFF00_0000UL, 0xFFFF_FFFFUL];
        var a = content.Process(new XFixesCursorSnapshot(10, 10, 2, 1, 0, 0, 0, arrow), region);
        var b = content.Process(new XFixesCursorSnapshot(20, 10, 2, 1, 0, 0, 0, (ulong[])arrow.Clone()), region);
        Assert.True(a.Visible);
        Assert.True(a.ShapeKey >= LinuxCursorPixels.ContentKeyFlag);
        Assert.Equal(a.ShapeKey, b.ShapeKey);
        Assert.Equal(1, content.CachedShapeCount);
        Assert.Equal(0UL, content.KnownSerial);
        Assert.NotNull(content.GetShape(a.ShapeKey));
        tracker.Process(new XFixesCursorSnapshot(10, 10, 2, 1, 0, 0, 0, arrow), region);
        Assert.Equal(7UL, tracker.KnownSerial);

        // 尺寸异常（过大时读取端给空数组）：默认箭头，照常显示
        Assert.Equal(new CursorSample(true, 0.1, 0.1, 0), tracker.Process(new XFixesCursorSnapshot(10, 10, 600, 600, 0, 0, 8, []), region));
        Assert.Equal(0, tracker.Process(new XFixesCursorSnapshot(10, 10, 0, 16, 0, 0, 9, []), region).ShapeKey);

        // 占位画面：不可见
        Assert.False(LinuxCursorTracker.Hidden.Visible);
        Assert.Equal(0, LinuxCursorTracker.Hidden.ShapeKey);

        // 先进先出最多缓存 64 个；最近的形状被挤出缓存后不再省略像素
        var fifo = new LinuxCursorTracker();
        for (ulong serial = 1; serial <= LinuxCursorTracker.MaxCachedShapes + 1; serial++)
        {
            fifo.Process(new XFixesCursorSnapshot(1, 1, 1, 1, 0, 0, serial, [0xFF00_0000UL]), region);
        }
        Assert.Equal(LinuxCursorTracker.MaxCachedShapes, fifo.CachedShapeCount);
        Assert.Null(fifo.GetShape(1));
        Assert.NotNull(fifo.GetShape(2));
        Assert.NotNull(fifo.GetShape(LinuxCursorTracker.MaxCachedShapes + 1));
        Assert.Equal((ulong)LinuxCursorTracker.MaxCachedShapes + 1, fifo.KnownSerial);

        var evictKnown = new LinuxCursorTracker();
        evictKnown.Process(new XFixesCursorSnapshot(1, 1, 1, 1, 0, 0, 500, [0xFF00_0000UL]), region);
        for (int i = 0; i < LinuxCursorTracker.MaxCachedShapes; i++)
        {
            evictKnown.Process(new XFixesCursorSnapshot(1, 1, 1, 1, 0, 0, 0, [0xFF00_0000UL | (ulong)i]), region);
        }
        Assert.Null(evictKnown.GetShape(500));
        Assert.Equal(0UL, evictKnown.KnownSerial);
    }

    [Fact]
    public void CursorSource_UsesSharedCaptureState_AndNeverThrows()
    {
        var state = new LinuxCaptureState();
        var source = new LinuxCursorSource(state);
        var target = new VideoCaptureTarget("window", 0x3a00007, 0, "", "wgc");

        // 还没开始采集：没有可换算的区域，保持上次状态（不访问 X 服务器）
        Assert.Null(source.Sample(target));

        // 窗口不可见、输出黑色占位画面：按不可见处理（只在能用 X11 的 Linux 上生效）
        state.SetActive(new LinuxActiveCapture(target, default, 640, 480));
        var placeholder = source.Sample(target);
        if (OperatingSystem.IsLinux() && LinuxSession.CanUseX11)
        {
            Assert.Equal(LinuxCursorTracker.Hidden, placeholder);
        }
        else
        {
            Assert.Null(placeholder);
        }

        // 其他目标（如刚切换了共享对象）不使用旧区域
        Assert.Null(source.Sample(target with { WindowId = 0x3a00008 }));
        Assert.Null(source.GetShape(0));
        Assert.Null(new LinuxCursorSource().Sample(target));
    }

    // ---------------- 真实 ffmpeg（本机没有时跳过） ----------------

    [Fact]
    public async Task RealFfmpeg_ProbeSamplesDecode_AndSoftwareFallbackIsNotMistakenForHardware()
    {
        var ffmpeg = FindRealFfmpeg();
        if (ffmpeg is null) return;

        string dir = Path.Combine(Path.GetTempPath(), "et-sslinux-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "s.hevc");
            await File.WriteAllBytesAsync(file, LinuxMediaDevices.ProbeSample());
            var decoded = await FfmpegProcess.RunAsync(ffmpeg.Path,
                [.. FfmpegArgs.CommonPrefix, "-f", "hevc", "-i", file, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "nv12", "pipe:1"],
                TimeSpan.FromSeconds(20));
            Assert.Equal(0, decoded.ExitCode);
            Assert.Equal(LinuxMediaDevices.ProbeSampleWidth * LinuxMediaDevices.ProbeSampleHeight * 3 / 2, decoded.StandardOutput.Length);

            // 没有硬件加速时解码器退回软件：探测必须判定为“不可用”
            var software = new LinuxHwDecodeCandidate("software", [], "vaapi");
            Assert.False(LinuxMediaDevices.ProbeDecoder(ffmpeg.Path, software, file));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        // 编码探测用正式参数：能编的编码器（这里用 libx265 代替显卡编码器）通过，不存在的编码器失败
        Assert.True(LinuxMediaDevices.ProbeEncoder(ffmpeg.Path, TestHevcEncoder, ffmpeg.Version), "libx265 试编失败");
        Assert.False(LinuxMediaDevices.ProbeEncoder(ffmpeg.Path, FfmpegEncoderProfiles.ForName("hevc_no_such_encoder"), ffmpeg.Version));
    }

    /// <summary>测试用的“硬件编码器”：本机通常没有显卡编码器，用 libx265 代替，验证编码管线本身。</summary>
    private static FfmpegEncoderProfile TestHevcEncoder { get; } = new(
        "libx265", [], "yuv420p", null,
        ["-preset", "ultrafast", "-tune", "zerolatency", "-x265-params", "log-level=error:repeat-headers=1:scenecut=0"]);

    [Fact]
    public async Task RealFfmpeg_HiddenWindowPlaceholder_StreamsBlackFramesAtWindowSize()
    {
        var ffmpeg = FindRealFfmpeg();
        if (ffmpeg is null) return;

        // 窗口最小化时的占位画面走完整的编码管线（与 x11grab 区域采集共用 FfmpegArgs.BuildEncode）
        var toolchain = new FfmpegToolchain(() => ffmpeg.Path, _ => ffmpeg);
        var host = new CountingHost();
        var options = new VideoStreamOptions(new VideoCaptureTarget("window", 0x3a00007, 0, "", "wgc"), "original", 30);
        using var cts = new CancellationTokenSource();
        using var streamer = new FfmpegVideoStreamer(toolchain, new HiddenWindowBackend(), options);
        var run = streamer.RunAsync(host, cts.Token);
        Assert.True(await TestWait.UntilAsync(() => Volatile.Read(ref host.Frames) >= 10 || run.IsCompleted, TimeSpan.FromSeconds(30)), "30 秒内没有得到 10 帧");
        if (run.IsCompleted)
        {
            Assert.Fail($"编码管线提前结束：{(await run).Message}");
        }
        Assert.Equal((804, 632, 804, 632), host.Geometry);
        Assert.Equal(new VideoEncoderInfo(804, 632, "libx265"), streamer.CurrentEncoder);
        cts.Cancel();
        Assert.Equal(VideoStreamEndReason.Stopped, (await run).Reason);
    }

    private FfmpegInfo? FindRealFfmpeg()
    {
        var path = FfmpegLocator.Find();
        if (path is null)
        {
            output.WriteLine($"跳过：未找到 ffmpeg（可设置环境变量 {FfmpegLocator.OverrideVariable}）");
            return null;
        }
        var info = FfmpegProbe.Probe(path, TimeSpan.FromSeconds(10));
        if (info is null || !info.HasEncoder("libx265") || !info.HasInputDevice("lavfi") || !info.HasDecoder("hevc"))
        {
            output.WriteLine("跳过：ffmpeg 无法运行，或没有 libx265 / lavfi / hevc 解码器");
            return null;
        }
        output.WriteLine($"ffmpeg {info.Version} @ {info.Path}");
        return info;
    }

    private static FfmpegInfo FakeFfmpeg(string[] encoders, string[] hwaccels, string[]? decoders = null, string[]? inputs = null) => new(
        "/usr/bin/ffmpeg",
        new Version(6, 1, 1),
        new HashSet<string>(encoders, StringComparer.Ordinal),
        new HashSet<string>(decoders ?? ["hevc"], StringComparer.Ordinal),
        new HashSet<string>(hwaccels, StringComparer.Ordinal),
        new HashSet<string>(inputs ?? ["x11grab", "pulse", "lavfi"], StringComparer.Ordinal),
        new HashSet<string>(["pulse", "alsa"], StringComparer.Ordinal));

    /// <summary>窗口一直处于最小化状态：按 Linux 采集计划输出黑色占位画面。</summary>
    private sealed class HiddenWindowBackend : IFfmpegCaptureBackend
    {
        private static readonly LinuxWindowState Hidden =
            new(true, false, new ScreenRect(102, 130, 800, 600), new ScreenRect(100, 100, 804, 632), null);

        public FfmpegCaptureInputResult CreateCaptureInput(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg) =>
            LinuxCapturePlanner.PlanWindow(Hidden, null, ":0", fps, ffmpeg.HasInputDevice("lavfi")).ToResult();

        public ScreenRect? GetTargetBounds(VideoCaptureTarget target) => LinuxGeometry.ReportedBounds(new ScreenRect(0, 0, 0, 0), null, false);

        public bool IsTargetClosed(VideoCaptureTarget target) => false;

        public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => [TestHevcEncoder];
    }

    private sealed class CountingHost : IVideoStreamHost
    {
        public int Frames;
        public (int, int, int, int) Geometry;

        public bool HasViewers => true;
        public int BitrateMbps => 2;
        public bool ConsumeBitrateChanged() => false;
        public void OnEncodedFrame(byte[] annexB, long ptsUs) => Interlocked.Increment(ref Frames);
        public void BroadcastVideoConfig(int width, int height, int fps) { }
        public void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight) =>
            Geometry = (sourceWidth, sourceHeight, outputWidth, outputHeight);
        public void NotifyStateChanged() { }
    }
}
