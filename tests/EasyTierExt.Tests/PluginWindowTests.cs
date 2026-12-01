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

            // 侧栏点击已分离的页面：切到它的窗口，主窗口仍在概览
            main.NavigateTo("plugin:demo:main");
            Settle();
            Assert.False(HasText(main, "共享中的节点"));

            // 再次“在新窗口中打开”不会多开
            Assert.Same(window, main.OpenPluginWindow("demo", "main"));

            // 关闭窗口即收回：之后点侧栏在主窗口显示
            window.Close();
            Settle();
            Assert.Empty(main.PluginWindows);
            // （主窗口的页面内容取自插件管理器，测试里没有真实插件：显示等待文字即说明主窗口在显示该插件页面）
            main.NavigateTo("plugin:demo:main");
            Settle();
            Assert.True(HasText(main, "正在等待插件初始化界面..."));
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
            Assert.Equal(["最小化", "最大化", "关闭"], captions.Select(c => ToolTip.GetTip(c) as string));
            // 窗口按钮在顶栏最右侧
            var close = captions[2];
            var p = Avalonia.VisualExtensions.TranslatePoint(close, new Avalonia.Point(close.Bounds.Width, 0), main)!.Value;
            Assert.True(Math.Abs(p.X - main.Bounds.Width) < 1 && p.Y < 1, $"{p}");

            // 分离出的插件窗口同样
            var window = main.OpenPluginWindow("demo", "main");
            Settle();
            Assert.True(window.ExtendClientAreaToDecorationsHint);
            Assert.Equal(3, window.GetVisualDescendants().OfType<Border>().Count(b => Equals(b.Tag, EasyTierExt.App.Controls.WindowChrome.CaptionTag)));
            window.Close();
        }
        finally
        {
            main.Close();
        }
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
