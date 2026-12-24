using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App;
using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 主窗口无界面冒烟测试：在临时数据目录下构造 MainWindow（不启动托盘、插件管道、局域网发现、核心进程与更新检查），
/// 依次打开各核心页面，确认渲染不抛异常且表单与 TOML 双向同步。
/// </summary>
public sealed class MainWindowHeadlessTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"et_mainwindow_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir))
            {
                Directory.Delete(_dataDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private MainWindow CreateWindow() =>
        new(new MainWindowOptions { DataRootDirectory = _dataDir, StartBackgroundServices = false });

    [AvaloniaFact]
    public async Task SidebarSplitter_ResizesWithKeyboardAndPointerWithinLimits()
    {
        var window = CreateWindow();
        window.Width = window.MinWidth;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var sidebar = window.RootGrid.ColumnDefinitions[0];
            var splitter = window.SidebarSplitter;
            double initialWidth = Math.Max(158, sidebar.MinWidth);
            Assert.Equal(initialWidth, sidebar.ActualWidth);
            Assert.Equal(6, splitter.Bounds.Width);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(splitter.Background).Color);
            Assert.Equal("调整侧栏宽度", Avalonia.Automation.AutomationProperties.GetName(splitter));
            Assert.Equal("拖动或按左右方向键调整侧栏宽度", ToolTip.GetTip(splitter));

            Assert.True(splitter.Focus());
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialWidth + splitter.KeyboardIncrement, sidebar.ActualWidth);

            DragSplitterBy(400);
            Assert.Equal(300, sidebar.ActualWidth);
            var contentWidthAtMaximum = window.ContentHost.Bounds.Width;
            Assert.True(contentWidthAtMaximum > 0);
            Assert.False(window.StatusPill.IsVisible);
            Assert.True(window.PageTitleText.Bounds.Right <= window.TopBarGrid.Bounds.Width);

            DragSplitterBy(-250);
            Assert.Equal(sidebar.MinWidth, sidebar.ActualWidth);
            Assert.Equal(contentWidthAtMaximum + sidebar.MaxWidth - sidebar.MinWidth, window.ContentHost.Bounds.Width);

            void DragSplitterBy(double delta)
            {
                var start = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, 115), window)!.Value;
                var end = start + new Vector(delta, 0);
                window.MouseMove(start);
                Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(splitter.Background).Color);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(splitter.Background).Color);
                window.MouseUp(end, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task SidebarNetworkDots_CapAtFourAndKeepTheActualCountInTheTooltip()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            foreach (int online in new[] { 0, 1, 4, 5, 0 })
            {
                window.UpdateNetworkIndicators(online);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(Math.Min(online, 4), window.SidebarNetworkDots.Children.Count);
                Assert.All(window.SidebarNetworkDots.Children, dot => Assert.True(dot.IsEffectivelyVisible));
                Assert.Contains(online.ToString(), Assert.IsType<string>(ToolTip.GetTip(window.BrandNetworkRow)));
                Assert.False(window.StatusPill.IsVisible);
            }
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_NavigatesEveryCorePageWithoutErrors()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("core:overview", window.ActiveRoute);
            AssertPageRendered(window, "网络概览");
            Assert.Contains(Texts(window.ContentHost), t => t == "当前暂无在线节点");
            Assert.Contains(window.TopBar.GetLogicalDescendants().OfType<Button>(), b => Equals(b.Tag, MainWindow.OverviewAddNetworkTag));

            window.NavigateTo("core:quick");
            AssertPageRendered(window, "设置");
            Assert.Contains(Texts(window.PluginTitleSlot), t => t == "普通设置");
            Assert.Contains(Texts(window.PluginTitleSlot), t => t == "客户端设置");

            // 插件未运行时说明原因并给出“重新启动”，而不是一直停在“正在等待”或抛出异常
            window.NavigateTo("plugin:missing.plugin:main");
            AssertPageRendered(window, "main");
            Assert.Contains(Texts(window.ContentHost), t => t == "插件未运行");
            Assert.DoesNotContain(Texts(window.ContentHost), t => t == "正在等待插件初始化界面...");
            Assert.Contains(window.ContentHost.GetLogicalDescendants().OfType<Button>(), b => Equals(b.Tag, MainWindow.PluginRestartButtonTag));

            window.NavigateTo("core:overview");
            AssertPageRendered(window, "网络概览");
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task NetworkConfigPage_SyncsFormAndToml()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.NavigateTo("core:quick");
            Dispatcher.UIThread.RunJobs();

            var nameBox = FindOptionControl<TextBox>(window.ContentHost, "网络名称");

            // 普通设置 → 配置文件（文件编辑窗口打开时显示页面当前的内容）
            nameBox.Text = "headless-net";
            Dispatcher.UIThread.RunJobs();
            window.ContentHost.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.FileEditButtonTag))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var editor = window.OwnedWindows.OfType<TomlEditorWindow>().Single();
            Assert.Equal("headless-net", NetworkConfigToml.Read(editor.Editor.Text ?? string.Empty).NetworkName);

            // 配置文件 → 普通设置：文件编辑保存后页面按新文件显示
            var current = NetworkConfigToml.Read(editor.Editor.Text ?? string.Empty);
            editor.Editor.Text = NetworkConfigToml.Apply(editor.Editor.Text ?? string.Empty, current with { NetworkSecret = "headless-secret" });
            await editor.SaveAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("headless-secret", FindOptionControl<TextBox>(window.ContentHost, "网络密钥").Text);
            Assert.Equal("headless-net", FindOptionControl<TextBox>(window.ContentHost, "网络名称").Text);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task OverviewPage_AddNetworkButtonPersistsNewProfile()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var addBtn = window.TopBar.GetLogicalDescendants().OfType<Button>()
                .Single(b => Equals(b.Tag, MainWindow.OverviewAddNetworkTag));
            addBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            AssertPageRendered(window, "网络概览");
            Assert.Contains(Texts(window.ContentHost), t => t.StartsWith("网络 2", StringComparison.Ordinal));
            Assert.Equal(2, new ClientConfigStore(_dataDir).Load().Networks.Count);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    private static void AssertPageRendered(MainWindow window, string expectedTitle)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(expectedTitle, window.PageTitleText.Text);
        Assert.Single(window.ContentHost.Children);
        Assert.DoesNotContain(Texts(window.ContentHost), t => t.StartsWith("页面渲染异常", StringComparison.Ordinal));
    }

    private static List<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();

    /// <summary>找到“标题 + 控件”设置行中标题为 <paramref name="label"/> 的控件。</summary>
    private static T FindOptionControl<T>(Control root, string label) where T : Control =>
        root.GetLogicalDescendants().OfType<Grid>()
            .Where(g => g.Children.Count == 2 && g.Children[0] is TextBlock tb && tb.Text == label)
            .Select(g => g.Children[1])
            .OfType<T>()
            .Single();
}
