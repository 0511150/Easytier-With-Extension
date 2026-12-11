using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 侧栏右键“在新窗口中打开”：插件页面分离到独立窗口（最小尺寸、界面 / 值 / 通知都发到该窗口、侧栏点击切到该窗口、关闭即收回），
/// 以及分离后的画面槽位不随主窗口切换页面而隐藏。
/// </summary>
public sealed class PluginWindowTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"et_plugwin_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
        }
        catch
        {
        }
    }

    private static void Settle()
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static UiPageSchema Page(string status) => new()
    {
        Sections =
        [
            new UiSection
            {
                Id = "main", Title = "共享中的节点",
                Items = [new UiItem { Key = "status", Type = "status", Label = "状态", Value = JsonSerializer.SerializeToElement(status) }]
            }
        ]
    };

    private static bool HasText(Avalonia.Visual root, string text) =>
        root.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text);

    [AvaloniaFact]
    public void DetachedPage_RendersInOwnWindow_AndDocksBackOnClose()
    {
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = _dataDir, StartBackgroundServices = false });
        main.Show();
        try
        {
            Settle();
            main.NavigateTo("plugin:demo:main");
            main.OnPluginSchemaUpdated("demo", "main", Page("主窗口"));
            Settle();

            // 分离：主窗口切回概览，页面出现在新窗口里；新窗口有最小尺寸
            var window = main.OpenPluginWindow("demo", "main");
            main.OnPluginSchemaUpdated("demo", "main", Page("独立窗口"));
            Settle();
            Assert.Same(window, Assert.Single(main.PluginWindows).Value);
            Assert.Equal(PluginPageWindow.MinimumSize.Width, window.MinWidth);
            Assert.Equal(PluginPageWindow.MinimumSize.Height, window.MinHeight);
            Assert.True(window.MinWidth >= 900 && window.MinHeight >= 600);
            Assert.True(HasText(window, "共享中的节点"));
            Assert.False(HasText(main, "共享中的节点"));

            // 值更新发到该窗口
            main.OnPluginValuesUpdated("demo", "main", new() { ["status"] = JsonSerializer.SerializeToElement("已更新") });
            Settle();
            Assert.True(HasText(window, "已更新"));

            // 插件通知显示在该窗口顶栏，主窗口不显示
            main.ShowPluginNotification("demo", "演示", "测试通知", UiNotifySeverities.Info, 4000);
            Settle();
            Assert.True(window.Notification.IsShowing);
            Assert.False(main.Notification.IsShowing);

            // 侧栏点击已分离的页面：不打开它的窗口，只在主窗口顶栏提示，主窗口仍在概览
            main.NavigateTo("plugin:demo:main");
            Settle();
            Assert.False(HasText(main, "共享中的节点"));
            Assert.True(main.Notification.IsShowing);
            Assert.True(HasText(main, MainWindow.DetachedPageNotice));

            // 再次“在新窗口中打开”不会多开
            Assert.Same(window, main.OpenPluginWindow("demo", "main"));

            // 关闭窗口即收回：之后点侧栏在主窗口显示
            window.Close();
            Settle();
            Assert.Empty(main.PluginWindows);
            // （主窗口的页面内容取自插件管理器，测试里没有真实插件：显示“插件未运行”即说明主窗口在显示该插件页面）
            main.NavigateTo("plugin:demo:main");
            Settle();
            Assert.True(HasText(main, "插件未运行"));
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public void WindowsChrome_NoSystemTitleBar_CaptionButtonsInTopBar()
    {
        if (!EasyTierExt.App.Controls.WindowChrome.Enabled) return;
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = _dataDir, StartBackgroundServices = false });
        main.Show();
        try
        {
            Settle();
            Assert.True(main.ExtendClientAreaToDecorationsHint);
            Assert.Equal(Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome, main.ExtendClientAreaChromeHints);
            var captions = main.GetVisualDescendants().OfType<Border>()
                .Where(b => Equals(b.Tag, EasyTierExt.App.Controls.WindowChrome.CaptionTag)).ToList();
            // 主窗口只有“最小化”（不提供最大化与关闭，从托盘退出），在顶栏最右侧
            Assert.Equal(["最小化"], captions.Select(c => ToolTip.GetTip(c) as string));
            var min = captions[0];
            var p = Avalonia.VisualExtensions.TranslatePoint(min, new Avalonia.Point(min.Bounds.Width, 0), main)!.Value;
            Assert.True(Math.Abs(p.X - main.Bounds.Width) < 1 && p.Y < 1, $"{p}");

            // “在新窗口中打开”的插件窗口：最小化 / 最大化 / 关闭
            var window = main.OpenPluginWindow("demo", "main");
            Settle();
            Assert.True(window.ExtendClientAreaToDecorationsHint);
            Assert.Equal(["最小化", "最大化", "关闭"], window.GetVisualDescendants().OfType<Border>()
                .Where(b => Equals(b.Tag, EasyTierExt.App.Controls.WindowChrome.CaptionTag)).Select(c => ToolTip.GetTip(c) as string));
            window.Close();
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public void TitleTools_AlignRightAndMoveBelowCaptionWhenNarrow()
    {
        var title = new TextBlock { Text = "Plugin" };
        var pair = new Button { Content = "Devices" };
        var status = new Border { Child = new TextBlock { Text = "Connected" } };
        var tools = new Border { Child = new Button { Content = "Refresh", Width = 90 } };
        var notifications = new Panel();
        var caption = new Border { Width = 46, Height = 46 };
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,0,*,Auto") };
        Grid.SetColumn(pair, 1);
        Grid.SetColumn(status, 2);
        Grid.SetColumn(tools, 3);
        Grid.SetColumn(notifications, 2);
        Grid.SetColumn(caption, 4);
        bar.Children.Add(title);
        bar.Children.Add(pair);
        bar.Children.Add(status);
        bar.Children.Add(tools);
        bar.Children.Add(notifications);
        bar.Children.Add(caption);
        EasyTierExt.App.Controls.WindowChrome.ArrangeTitleTools(bar, status, tools, notifications);

        var window = new Window { Width = 900, Height = 300, Content = bar };
        window.Show();
        try
        {
            Settle();
            Assert.Equal(0, Grid.GetRow(tools));
            Assert.Equal(title.Bounds.Right, pair.Bounds.Left, 1);
            Assert.Equal(pair.Bounds.Right, status.Bounds.Left, 1);
            Assert.True(tools.Bounds.Left > status.Bounds.Right);
            Assert.Equal(12, caption.Bounds.Left - tools.Bounds.Right, 1);

            window.Width = 480;
            Settle();
            Assert.Equal(1, Grid.GetRow(tools));
            Assert.Equal(0, Grid.GetRow(status));
            Assert.True(tools.Bounds.Top >= caption.Bounds.Bottom);
            Assert.Equal(16, bar.Bounds.Width - tools.Bounds.Right, 1);
            Assert.Equal(bar.Bounds.Width, caption.Bounds.Right, 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ViewportSlot_MovedToAnotherWindow_LeavesNoStaleLayoutEntry()
    {
        // 观看中右键“在新窗口中打开”：画面槽位控件还在主窗口的布局队列里，就被放进了新窗口。
        // Windows 上主窗口下一次布局处理它时抛出“Attempt to call InvalidateArrange on wrong LayoutManager”，主程序闪退。
        // 修复后：槽位换到新布局前，原窗口先完成布局，它的队列里不再留有这个槽位
        var mainWindow = new Window { Width = 800, Height = 600 };
        using var controller = new ViewportHostController(mainWindow, (_, _) => Task.CompletedTask, null, ViewportHostMode.SharedMemory);
        var page = new Border { Child = controller.CreateViewportElement("screen", "main") };
        var contentHost = new Grid();
        contentHost.Children.Add(page);
        mainWindow.Content = contentHost;
        mainWindow.Show();
        var detachedWindow = new Window { Width = 900, Height = 600 };
        detachedWindow.Show();
        Settle();

        // 槽位刚好排在主窗口的排列队列里（如画面尺寸刚变）
        var host = (Control)page.Child!;
        host.InvalidateArrange();
        Assert.Contains(host, LayoutQueue(mainWindow, "_toArrange"));

        // 与 OpenPluginWindow 相同：主窗口切走页面，新窗口渲染同一个槽位
        controller.SetPageDetached("screen", "main", true);
        contentHost.Children.Clear();
        var moved = controller.CreateViewportElement("screen", "main");
        Assert.Same(host, moved);
        if (moved.Parent is Border old) old.Child = null; // 渲染器放进新布局前同样先从旧父元素取下
        detachedWindow.Content = new Border { Child = moved };

        Assert.DoesNotContain(moved, LayoutQueue(mainWindow, "_toArrange"));
        Assert.DoesNotContain(moved, LayoutQueue(mainWindow, "_toMeasure"));
        mainWindow.UpdateLayout();
        Settle();
        Assert.Same(detachedWindow, TopLevel.GetTopLevel(moved));

        detachedWindow.Close();
        mainWindow.Close();
    }

    /// <summary>窗口布局管理器的待测量 / 待排列队列（Avalonia 内部字段，改名时此测试需要随之更新）。</summary>
    private static List<object> LayoutQueue(TopLevel top, string field)
    {
        const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
        var manager = typeof(TopLevel).GetProperty("LayoutManager", Flags)!.GetValue(top)!;
        var queue = (System.Collections.IEnumerable)manager.GetType().GetField(field, Flags)!.GetValue(manager)!;
        return queue.Cast<object>().ToList();
    }

    [AvaloniaFact]
    public void DetachedViewportSlot_StaysVisible_WhenMainWindowSwitchesPages()
    {
        var mainWindow = new Window { Width = 800, Height = 600 };
        var events = new List<(string Plugin, EventViewportChangedParams Args)>();
        using var controller = new ViewportHostController(mainWindow, (p, a) => { events.Add((p, a)); return Task.CompletedTask; }, null, ViewportHostMode.SharedMemory);
        mainWindow.Show();

        // 屏幕共享的页面分离到独立窗口，画面在那里显示
        controller.SetPageDetached("screen", "main", true);
        var detachedWindow = new Window { Width = 900, Height = 600 };
        detachedWindow.Content = controller.CreateViewportElement("screen", "main");
        detachedWindow.Show();
        Settle();
        Assert.Contains(events, e => e.Plugin == "screen" && e.Args.Visible);
        Assert.True(controller.IsPageDetached("screen", "main"));

        // 主窗口切到另一个带画面的插件页面、再切到普通页面：分离窗口里的画面不被隐藏
        events.Clear();
        mainWindow.Content = controller.CreateViewportElement("other", "main");
        Settle();
        controller.HideAll();
        Settle();
        Assert.DoesNotContain(events, e => e.Plugin == "screen" && !e.Args.Visible);

        // 收回（窗口关闭前）：画面隐藏，之后随主窗口页面显示
        controller.SetPageDetached("screen", "main", false);
        Assert.False(controller.IsPageDetached("screen", "main"));
        Assert.Contains(events, e => e.Plugin == "screen" && !e.Args.Visible);
        detachedWindow.Close();
        mainWindow.Close();
    }
}
