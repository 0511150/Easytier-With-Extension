using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// viewport 独立窗口（ui.setViewportPopout / event.viewportPopoutChanged）：在 Windows 上强制使用 shared_memory 模式验证
/// 包装控件占位、画面控件跨窗口移动、尺寸通知、收回与清理。hwnd 模式在无界面环境拿不到 HWND，只测纯逻辑。
/// </summary>
public class ViewportPopoutTests
{
    private const string PluginId = "com.example.popout";
    private const string OtherPluginId = "com.example.other";
    private const string MenuId = "main";

    /// <summary>记录控制器发给插件的通知（viewportChanged 与 popoutChanged 在界面线程同步调用）。</summary>
    private sealed class Recorder
    {
        public List<(string PluginId, EventViewportChangedParams Args)> Changes { get; } = [];
        public List<(string PluginId, string MenuId, bool PoppedOut)> Popouts { get; } = [];
        public ConcurrentQueue<(string PluginId, EventViewportInputParams Input)> Inputs { get; } = new();

        public ViewportHostController Create(Window window, ViewportHostMode mode = ViewportHostMode.SharedMemory) =>
            new(window,
                (pid, args) =>
                {
                    Changes.Add((pid, args));
                    return Task.CompletedTask;
                },
                (pid, input) =>
                {
                    Inputs.Enqueue((pid, input));
                    return Task.CompletedTask;
                },
                mode,
                (pid, args) =>
                {
                    Popouts.Add((pid, args.MenuId, args.PoppedOut));
                    return Task.CompletedTask;
                });

        public EventViewportChangedParams Last(string pluginId, string menuId) =>
            Changes.Last(c => c.PluginId == pluginId && c.Args.MenuId == menuId).Args;

        public int HiddenCount(string pluginId, string menuId) =>
            Changes.Count(c => c.PluginId == pluginId && c.Args.MenuId == menuId && !c.Args.Visible);
    }

    [AvaloniaFact]
    public async Task Popout_MovesSurfaceIntoWindow_ShowsPlaceholder_AndReportsWindowSize()
    {
        var rec = new Recorder();
        var main = new Window { Width = 700, Height = 500 };
        var controller = rec.Create(main);
        var path = NewFramePath();
        try
        {
            var host = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
            main.Content = new Border { Padding = new Thickness(10), Child = host };
            main.Show();
            Pump(main);

            var surface = controller.GetSurfaceControl(PluginId, MenuId)!;
            Assert.Same(surface, host.Child);
            var onPage = rec.Last(PluginId, MenuId);
            Assert.True(onPage.Visible);

            // 4:3 的画面
            using var writer = ViewportSharedBuffer.CreateWriter(path, 320, 240);
            await controller.AttachSurfaceAsync(PluginId, MenuId, path);
            var (slot, seq) = WriteSolidFrame(writer, 320, 240);
            controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq, Width = 320, Height = 240 });
            Pump(main);
            Assert.Equal(new PixelSize(320, 240), surface.FrameSize);

            Assert.True(controller.SetPopout(PluginId, MenuId, true, "屏幕共享 - 张三"));
            var popout = controller.GetPopoutWindow(PluginId, MenuId);
            Assert.NotNull(popout);
            Pump(popout!);
            Pump(main);

            // 独立顶层窗口：不设 Owner、黑色背景、可缩放、最小 320×180、带图标，初始大小按画面宽高比
            Assert.Equal("屏幕共享 - 张三", popout!.Title);
            Assert.Null(popout.Owner);
            Assert.True(popout.IsVisible);
            Assert.True(popout.CanResize);
            Assert.Same(Brushes.Black, popout.Background);
            Assert.Equal(320, popout.MinWidth);
            Assert.Equal(180, popout.MinHeight);
            Assert.NotNull(popout.Icon);
            Assert.True(popout.Height <= 720 && popout.Width <= 1280);
            Assert.Equal(4.0 / 3.0, popout.Width / popout.Height, 2);

            // 画面控件移入独立窗口；页面上的包装控件改为占位卡片
            Assert.Same(surface, popout.Content);
            Assert.Same(popout, TopLevel.GetTopLevel(surface));
            Assert.Same(host, controller.CreateViewportElement(PluginId, MenuId));
            Assert.True(host.IsPoppedOut);
            Assert.NotSame(surface, host.Child);
            Assert.Contains(ViewportSlotHost.PoppedOutText, Texts(host));
            Assert.Equal(ViewportSlotHost.RestoreButtonText, host.RestoreButton!.Content);
            Assert.Equal([(PluginId, MenuId, true)], rec.Popouts);

            // event.viewportChanged 按独立窗口里的尺寸发出
            var inWindow = rec.Last(PluginId, MenuId);
            Assert.True(inWindow.Visible);
            var expected = ViewportGeometry.ToPhysicalSize(surface.Bounds.Size, popout.RenderScaling);
            Assert.Equal((expected.Width, expected.Height), (inWindow.Width, inWindow.Height));
            Assert.InRange(surface.Bounds.Width, popout.Width - 0.5, popout.Width + 0.5);
            Assert.Equal(expected.Width, controller.GetOrCreateHost(PluginId, MenuId).Width);

            popout.Width = 640;
            Pump(popout);
            var resized = rec.Last(PluginId, MenuId);
            Assert.True(resized.Visible);
            Assert.Equal(ViewportGeometry.ToPhysicalSize(new Size(640, 0), popout.RenderScaling).Width, resized.Width);

            // 重复请求幂等：同一个窗口，只更新标题，不再通知
            Assert.True(controller.SetPopout(PluginId, MenuId, true, "新标题"));
            Assert.Same(popout, controller.GetPopoutWindow(PluginId, MenuId));
            Assert.Equal("新标题", popout.Title);
            Assert.Single(rec.Popouts);

            // 独立窗口里的输入照常以同一 menu_id 发送
            popout.MouseDown(new Point(320, popout.Height / 2), MouseButton.Left);
            popout.MouseUp(new Point(320, popout.Height / 2), MouseButton.Left);
            await WaitUntilAsync(() => rec.Inputs.Any(i => i.Input.Kind == ViewportInputKinds.MouseUp), popout);
            var down = rec.Inputs.First(i => i.Input.Kind == ViewportInputKinds.MouseDown);
            Assert.Equal(PluginId, down.PluginId);
            Assert.Equal(MenuId, down.Input.MenuId);
            Assert.Equal(0.5, down.Input.X, 3);
            Assert.Equal(1, down.Input.ClickCount);
        }
        finally
        {
            controller.Dispose();
            main.Close();
            TryDelete(path);
        }
    }

    [AvaloniaFact]
    public void ClosingPopoutWindow_RestoresToPage_AndNotifiesPlugin()
    {
        var rec = new Recorder();
        var main = new Window { Width = 600, Height = 400 };
        using var controller = rec.Create(main);
        try
        {
            var host = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
            main.Content = host;
            main.Show();
            Pump(main);
            var surface = controller.GetSurfaceControl(PluginId, MenuId)!;
            var onPage = rec.Last(PluginId, MenuId);

            controller.SetPopout(PluginId, MenuId, true, null);
            var popout = controller.GetPopoutWindow(PluginId, MenuId)!;
            Assert.Equal(ViewportPopoutWindow.DefaultTitle, popout.Title);
            Pump(popout);
            Assert.NotEqual(onPage.Width, rec.Last(PluginId, MenuId).Width);

            bool closed = false;
            popout.Closed += (_, _) => closed = true;
            popout.Close();
            Pump(main);

            Assert.True(closed);
            Assert.Null(controller.GetPopoutWindow(PluginId, MenuId));
            Assert.False(host.IsPoppedOut);
            Assert.Same(surface, host.Child);
            Assert.Same(main, TopLevel.GetTopLevel(surface));
            Assert.Equal([(PluginId, MenuId, true), (PluginId, MenuId, false)], rec.Popouts);

            // 回到页面后按页面尺寸重新通知
            var back = rec.Last(PluginId, MenuId);
            Assert.True(back.Visible);
            Assert.Equal((onPage.Width, onPage.Height), (back.Width, back.Height));

            // 可以再次弹出
            Assert.True(controller.SetPopout(PluginId, MenuId, true, null));
            Assert.NotSame(popout, controller.GetPopoutWindow(PluginId, MenuId));
            Assert.Equal(3, rec.Popouts.Count);
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public void PoppedOutSlot_IgnoresHideAll_AndPageSwitches_ThenClosingOnlyHides()
    {
        var rec = new Recorder();
        var main = new Window { Width = 600, Height = 400 };
        using var controller = rec.Create(main);
        try
        {
            var host = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
            main.Content = host;
            main.Show();
            Pump(main);
            var surface = controller.GetSurfaceControl(PluginId, MenuId)!;

            controller.SetPopout(PluginId, MenuId, true, "画面");
            var popout = controller.GetPopoutWindow(PluginId, MenuId)!;
            Pump(popout);
            int hiddenBefore = rec.HiddenCount(PluginId, MenuId);

            // 离开插件页面（渲染器对没有 viewport 的页面调用 HideAll）与切到别的插件的 viewport 页面，都不影响已弹出的槽位
            controller.HideAll();
            var other = controller.CreateViewportElement(OtherPluginId, MenuId);
            main.Content = other;
            Pump(main);
            Pump(popout);

            Assert.Equal(hiddenBefore, rec.HiddenCount(PluginId, MenuId));
            Assert.True(rec.Last(PluginId, MenuId).Visible);
            Assert.True(popout.IsVisible);
            Assert.Same(popout, TopLevel.GetTopLevel(surface));
            Assert.True(rec.Last(OtherPluginId, MenuId).Visible);

            // 独立窗口继续跟随缩放通知
            popout.Height = 300;
            Pump(popout);
            var resized = rec.Last(PluginId, MenuId);
            Assert.True(resized.Visible);
            Assert.Equal(ViewportGeometry.ToPhysicalSize(new Size(0, 300), popout.RenderScaling).Height, resized.Height);

            // 新的未弹出槽位仍然互斥：再切回第三个槽位会隐藏 other
            controller.CreateViewportElement(OtherPluginId, "second");
            Assert.False(rec.Last(OtherPluginId, MenuId).Visible);
            Assert.True(rec.Last(PluginId, MenuId).Visible);

            // 页面已不显示该槽位时关闭独立窗口：画面回到包装控件，但只隐藏并通知收回
            popout.Close();
            Pump(main);
            Assert.False(rec.Last(PluginId, MenuId).Visible);
            Assert.Equal((PluginId, MenuId, false), rec.Popouts[^1]);
            Assert.Same(surface, host.Child);
            Assert.False(host.IsPoppedOut);
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public void PlaceholderRestoreButton_RestoresAndClosesWindow()
    {
        var rec = new Recorder();
        var main = new Window { Width = 600, Height = 400 };
        using var controller = rec.Create(main);
        try
        {
            var host = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
            main.Content = host;
            main.Show();
            Pump(main);
            var surface = controller.GetSurfaceControl(PluginId, MenuId)!;

            controller.SetPopout(PluginId, MenuId, true, null);
            var popout = controller.GetPopoutWindow(PluginId, MenuId)!;
            bool closed = false;
            popout.Closed += (_, _) => closed = true;
            Pump(main);

            var button = host.RestoreButton!;
            Assert.True(button.IsEffectivelyVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(main);

            Assert.True(closed);
            Assert.False(popout.IsVisible);
            Assert.Null(controller.GetPopoutWindow(PluginId, MenuId));
            Assert.Same(surface, host.Child);
            Assert.Equal([(PluginId, MenuId, true), (PluginId, MenuId, false)], rec.Popouts);
            Assert.True(rec.Last(PluginId, MenuId).Visible);
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public async Task SetPopout_RequiresSlot_IsIdempotent_AndWorksBeforePageIsShown()
    {
        var rec = new Recorder();
        var main = new Window { Width = 600, Height = 400 };
        using var controller = rec.Create(main);
        try
        {
            // 没有槽位：弹出报错，收回是空操作
            var error = Assert.Throws<InvalidOperationException>(() => controller.SetPopout(PluginId, MenuId, true, null));
            Assert.Equal("该菜单没有可弹出的画面。", error.Message);
            Assert.False(controller.SetPopout(PluginId, MenuId, false, null));
            var asyncError = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SetPopoutAsync(PluginId, "missing", true, "x"));
            Assert.Contains("没有可弹出的画面", asyncError.Message);
            Assert.Empty(rec.Popouts);

            // 插件只取过槽位、页面还没显示过画面时也能弹出
            controller.GetOrCreateHost(PluginId, MenuId);
            Assert.False(controller.SetPopout(PluginId, MenuId, false, null));
            Assert.Empty(rec.Popouts);

            // 从后台线程请求（PluginManager 的回调线程）：切到界面线程执行
            var request = Task.Run(() => controller.SetPopoutAsync(PluginId, MenuId, true, null));
            await WaitUntilAsync(() => request.IsCompleted, main);
            Assert.True(await request);
            var popout = controller.GetPopoutWindow(PluginId, MenuId)!;
            Pump(popout);
            Assert.True(rec.Last(PluginId, MenuId).Visible);
            Assert.Same(controller.GetSurfaceControl(PluginId, MenuId), popout.Content);

            // 之后打开页面：包装控件直接显示占位卡片
            var host = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
            main.Content = host;
            main.Show();
            Pump(main);
            Assert.True(host.IsPoppedOut);
            Assert.Contains(ViewportSlotHost.PoppedOutText, Texts(host));

            // 收回：每次状态变化通知一次，重复收回不再通知
            Assert.False(controller.SetPopout(PluginId, MenuId, false, null));
            Assert.False(popout.IsVisible);
            Assert.False(controller.SetPopout(PluginId, MenuId, false, null));
            Assert.Equal([(PluginId, MenuId, true), (PluginId, MenuId, false)], rec.Popouts);
            Pump(main);
            Assert.Same(controller.GetSurfaceControl(PluginId, MenuId), host.Child);
            Assert.True(rec.Last(PluginId, MenuId).Visible);
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public void Dispose_ClosesPopoutWindows_WithoutNotifying()
    {
        var rec = new Recorder();
        var main = new Window { Width = 600, Height = 400 };
        var controller = rec.Create(main);
        try
        {
            controller.GetOrCreateHost(PluginId, MenuId);
            controller.GetOrCreateHost(OtherPluginId, MenuId);
            controller.SetPopout(PluginId, MenuId, true, null);
            controller.SetPopout(OtherPluginId, MenuId, true, null);
            var first = controller.GetPopoutWindow(PluginId, MenuId)!;
            var second = controller.GetPopoutWindow(OtherPluginId, MenuId)!;
            int closed = 0;
            first.Closed += (_, _) => closed++;
            second.Closed += (_, _) => closed++;
            Assert.Equal(2, rec.Popouts.Count);

            controller.Dispose();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, closed);
            Assert.False(first.IsVisible);
            Assert.False(second.IsVisible);
            // 主程序退出时不再通知插件
            Assert.Equal(2, rec.Popouts.Count);

            // 释放后：弹出报错、收回为空操作、页面拿到不关联槽位的占位控件
            var error = Assert.Throws<InvalidOperationException>(() => controller.SetPopout(PluginId, MenuId, true, null));
            Assert.Contains("退出", error.Message);
            Assert.False(controller.SetPopout(PluginId, MenuId, false, null));
            Assert.IsNotType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
        }
        finally
        {
            controller.Dispose();
            main.Close();
        }
    }

    [AvaloniaFact]
    public void OnPluginStopped_ClosesOnlyThatPluginsWindows_WithoutNotifying()
    {
        var rec = new Recorder();
        var main = new Window { Width = 600, Height = 400 };
        using var controller = rec.Create(main);
        try
        {
            var host = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
            main.Content = host;
            main.Show();
            Pump(main);
            controller.GetOrCreateHost(OtherPluginId, MenuId);
            controller.SetPopout(PluginId, MenuId, true, null);
            controller.SetPopout(OtherPluginId, MenuId, true, null);
            var mine = controller.GetPopoutWindow(PluginId, MenuId)!;
            var others = controller.GetPopoutWindow(OtherPluginId, MenuId)!;
            Assert.Equal(2, rec.Popouts.Count);

            controller.OnPluginStopped(PluginId);
            Pump(main);

            Assert.False(mine.IsVisible);
            Assert.Null(controller.GetPopoutWindow(PluginId, MenuId));
            Assert.False(host.IsPoppedOut);
            Assert.Same(controller.GetSurfaceControl(PluginId, MenuId), host.Child);
            Assert.True(others.IsVisible);
            Assert.Same(others, controller.GetPopoutWindow(OtherPluginId, MenuId));
            Assert.Equal(2, rec.Popouts.Count);

            // 重复调用无害
            controller.OnPluginStopped(PluginId);
            controller.OnPluginStopped("not.running");
            Assert.True(others.IsVisible);
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public void HwndMode_WithoutNativeHandle_RefusesPopout()
    {
        // 无界面环境没有 HWND：槽位子窗口无法创建，弹出报错而不是留下空窗口
        var rec = new Recorder();
        var main = new Window { Width = 600, Height = 400 };
        using var controller = rec.Create(main, ViewportHostMode.Hwnd);
        try
        {
            var host = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
            main.Content = host;
            main.Show();
            Pump(main);

            Assert.Throws<InvalidOperationException>(() => controller.SetPopout(PluginId, MenuId, true, null));
            Assert.Null(controller.GetPopoutWindow(PluginId, MenuId));
            Assert.False(host.IsPoppedOut);
            Assert.IsType<HwndViewportPlaceholder>(host.Child);
            Assert.Empty(rec.Popouts);
        }
        finally
        {
            main.Close();
        }
    }

    [Theory]
    [InlineData(1920, 1080, 1280, 720)]
    [InlineData(1600, 1200, 960, 720)]
    [InlineData(1080, 1920, 405, 720)]
    [InlineData(0, 0, 1280, 720)]
    [InlineData(10000, 10, 1280, 640)]
    [InlineData(1, 10000, 360, 720)]
    public void ComputePopoutSize_FollowsAspectRatio_AroundHd(int width, int height, double expectedWidth, double expectedHeight)
    {
        var size = ViewportGeometry.ComputePopoutSize(width, height);
        Assert.Equal(expectedWidth, size.Width);
        Assert.Equal(expectedHeight, size.Height);
    }

    [Fact]
    public void ComputePopoutSize_FitsWorkingArea_AndKeepsMinimum()
    {
        var fitted = ViewportGeometry.ComputePopoutSize(1920, 1080, new Size(1000, 600));
        Assert.True(fitted.Width <= 900 && fitted.Height <= 540);
        Assert.Equal(16.0 / 9.0, fitted.Width / fitted.Height, 2);

        Assert.Equal(new Size(320, 180), ViewportGeometry.ComputePopoutSize(1920, 1080, new Size(200, 100)));
        // 无效的工作区被忽略
        Assert.Equal(new Size(1280, 720), ViewportGeometry.ComputePopoutSize(1920, 1080, new Size(double.PositiveInfinity, 0)));
    }

    [Fact]
    public void PopoutTitle_IsSanitizedByPluginManager()
    {
        Assert.Null(PluginManager.SanitizeViewportPopoutTitle(null));
        Assert.Null(PluginManager.SanitizeViewportPopoutTitle(" \u0001\u0007 "));
        Assert.Equal("屏幕共享 - 张三", PluginManager.SanitizeViewportPopoutTitle("屏幕共享\u0000 - ‮张三‏"));
        Assert.Equal("a b c", PluginManager.SanitizeViewportPopoutTitle("a\nb\tc\r"));

        var longTitle = PluginManager.SanitizeViewportPopoutTitle(new string('长', 200));
        Assert.Equal(UiSetViewportPopoutParams.MaxTitleLength, longTitle!.Length);

        // 截断不拆开代理对
        var emoji = new string('x', UiSetViewportPopoutParams.MaxTitleLength - 1) + "\U0001F600" + "tail";
        var cut = PluginManager.SanitizeViewportPopoutTitle(emoji)!;
        Assert.Equal(UiSetViewportPopoutParams.MaxTitleLength - 1, cut.Length);
        Assert.False(char.IsHighSurrogate(cut[^1]));

        Assert.Equal(ViewportPopoutWindow.DefaultTitle, ViewportPopoutWindow.NormalizeTitle(null));
        Assert.Equal(ViewportPopoutWindow.DefaultTitle, ViewportPopoutWindow.NormalizeTitle("  "));
        Assert.Equal("标题", ViewportPopoutWindow.NormalizeTitle("标题"));
    }

    [Fact]
    public void PopoutContracts_UseSnakeCase()
    {
        var request = System.Text.Json.JsonSerializer.Serialize(
            new UiSetViewportPopoutParams { MenuId = MenuId, PoppedOut = true, Title = "t" }, IpcJsonContext.Options);
        Assert.Equal("""{"menu_id":"main","popped_out":true,"title":"t"}""", request);
        Assert.Equal("""{"menu_id":"main","popped_out":false}""",
            System.Text.Json.JsonSerializer.Serialize(new UiSetViewportPopoutParams { MenuId = MenuId }, IpcJsonContext.Options));
        Assert.Equal("""{"popped_out":true}""",
            System.Text.Json.JsonSerializer.Serialize(new UiSetViewportPopoutResult { PoppedOut = true }, IpcJsonContext.Options));
        Assert.Equal("""{"menu_id":"main","popped_out":true}""",
            System.Text.Json.JsonSerializer.Serialize(new EventViewportPopoutChangedParams { MenuId = MenuId, PoppedOut = true }, IpcJsonContext.Options));
        Assert.Equal("ui.setViewportPopout", IpcMethods.UiSetViewportPopout);
        Assert.Equal("event.viewportPopoutChanged", IpcMethods.EventViewportPopoutChanged);
        Assert.Equal("ui.viewportCursor", IpcMethods.UiViewportCursor);
    }

    [AvaloniaFact]
    public async Task MainWindow_BridgeReportsFeatures_AndRoutesPopoutAndStopNotifications()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"et_popout_main_{Guid.NewGuid():N}");
        var window = new MainWindow(new MainWindowOptions { DataRootDirectory = dataDir, StartBackgroundServices = false });
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            IHostUiBridge bridge = window;

            var hostTask = bridge.GetViewportHostAsync(PluginId, MenuId);
            await WaitUntilAsync(() => hostTask.IsCompleted, window);
            var host = await hostTask;
            Assert.True(host.HasFeature(ViewportFeatures.Popout));
            Assert.True(host.HasFeature(ViewportFeatures.Cursor));

            var popout = bridge.SetViewportPopoutAsync(PluginId, "missing", true, null);
            await WaitUntilAsync(() => popout.IsCompleted, window);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => popout);
            Assert.Contains("没有可弹出的画面", error.Message);

            // 光标通知与插件停止回调不抛异常
            bridge.OnViewportCursor(PluginId, new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.Overlay });
            bridge.OnPluginStopped(PluginId);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            await window.ShutdownAndExitAsync();
            // 退出后的回调为空操作
            ((IHostUiBridge)window).OnPluginStopped(PluginId);
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dataDir, recursive: true); } catch { }
        }
    }

    // ---------------- 辅助 ----------------

    private static List<string> Texts(Control root) =>
        [.. root.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty)];

    private static (int Slot, long Seq) WriteSolidFrame(ViewportSharedBuffer writer, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)0x80);
        return writer.WriteFrame(pixels, width, height, width * 4);
    }

    private static string NewFramePath() =>
        Path.Combine(Path.GetTempPath(), $"etvp-popout-{Guid.NewGuid():N}.bin");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private static void Pump(Window window)
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Window? window = null)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("等待条件超时。");
            }
            if (window is not null)
            {
                Dispatcher.UIThread.RunJobs();
            }
            await Task.Delay(10);
        }
    }
}
