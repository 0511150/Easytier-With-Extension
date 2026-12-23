using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using EasyTierExt.App;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>3.0.4 的布局调整：插件中心只有列表滚动、客户端设置节顺序、概览“新建网络实例”位置。截图目录设置时保存截图。</summary>
public class Layout304Tests
{
    private static void Shot(Window w, string name)
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
    }

    [AvaloniaFact]
    public void Market_HeaderFixed_OnlyListScrolls()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_l304_{Guid.NewGuid():N}");
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        try
        {
            main.Show();
            main.NavigateTo("market:main");
            NetworkAdvancedUiTests.Pump(main);
            var list = main.GetVisualDescendants().OfType<ScrollViewer>().Single(s => Equals(s.Tag, MainWindow.MarketListScrollTag));
            var search = main.GetVisualDescendants().OfType<TextBox>().First(t => t.Watermark?.ToString()?.Contains("搜索插件") == true);
            Assert.False(list.IsVisualAncestorOf(search)); // 搜索栏不在滚动区里
            Assert.False(main.GetVisualDescendants().OfType<ScrollViewer>().Any(s => s.IsVisualAncestorOf(search)));
            Shot(main, "market-header-fixed");
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void ClientSettings_Order_Interface_Core_Startup()
    {
        var data = Path.Combine(Path.GetTempPath(), $"et_l304_{Guid.NewGuid():N}");
        var main = NetworkAdvancedUiTests.OpenConfigPage(data, NetworkAdvancedUiTests.SampleToml, height: 740);
        try
        {
            main.SelectNetworkConfigTab("客户端设置");
            NetworkAdvancedUiTests.Pump(main);
            var texts = main.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            int iface = texts.IndexOf("界面"), core = texts.IndexOf("EasyTier 核心"), startup = texts.IndexOf("启动与授权");
            Assert.True(iface >= 0 && core > iface && startup > core, $"{iface} {core} {startup}");
            Shot(main, "client-settings-order");
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void Overview_ActionButtons_LiveInTopBar_WithoutRedundantHeaderOrFilterBars()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_l304_{Guid.NewGuid():N}");
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        try
        {
            main.Show();
            main.NavigateTo("core:overview");
            NetworkAdvancedUiTests.Pump(main);
            var add = main.TopBar.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.OverviewAddNetworkTag));
            var refresh = main.TopBar.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.OverviewRefreshTag));
            Assert.True(main.TopBar.IsVisualAncestorOf(add));
            Assert.True(main.TopBar.IsVisualAncestorOf(refresh));
            Assert.DoesNotContain(main.ContentHost.GetVisualDescendants().OfType<Button>(), b => Equals(b.Tag, MainWindow.OverviewAddNetworkTag));
            Assert.DoesNotContain(main.ContentHost.GetVisualDescendants().OfType<TextBox>(), _ => true);
            Assert.DoesNotContain(main.ContentHost.GetVisualDescendants().OfType<TextBlock>(), t => t.Text is "组网管理" or "全部网络");
            Assert.DoesNotContain(main.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.StartsWith("核心就绪") == true);
            Shot(main, "overview-add-network");
        }
        finally { main.Close(); }
    }
}
