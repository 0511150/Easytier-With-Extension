using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 组网管理（网络概览）一体化可折叠卡片测试：网络头部控制与节点列表合并、本机置顶、拖动排序、搜索过滤、状态标签与节点详情展开。
/// </summary>
public class OverviewPeerGroupsTests
{
    [AvaloniaFact]
    public void Peers_GroupedByNetwork_SelfFirstInEachGroup()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_peers_{Guid.NewGuid():N}");
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        try
        {
            main.Show();
            main.PeersForTest =
            [
                new HostPeerInfo { NetworkId = "b", NetworkName = "Minecraft", Hostname = "0511150", Ipv4 = "10.126.126.1/24", RouteType = "local", IsSelf = true, NatType = "PortRestricted" },
                new HostPeerInfo { NetworkId = "a", NetworkName = "Private", Hostname = "OsakaStar", Ipv4 = "10.10.0.9/24", RouteType = "p2p", LatencyMs = "295.45", LossRate = "22.0%", NatType = "PortRestricted" },
                new HostPeerInfo { NetworkId = "a", NetworkName = "Private", Hostname = "Gaming", Ipv4 = "10.10.0.1/24", RouteType = "local", IsSelf = true, NatType = "PortRestricted" },
                new HostPeerInfo { NetworkId = "a", NetworkName = "Private", Hostname = "Tokyo", Ipv4 = "10.10.0.12/24", RouteType = "relay", LatencyMs = "80.1", LossRate = "0.0%", NatType = "FullCone" },
            ];
            main.NavigateTo("core:overview");
            NetworkAdvancedUiTests.Pump(main);

            var groups = main.GetVisualDescendants().OfType<Border>().Where(b => Equals(b.Tag, MainWindow.PeerGroupTag)).ToList();
            // 1 个默认配置网络 + 2 个测试注入网络
            Assert.Equal(3, groups.Count);
            string[] Hosts(Border g) => [.. g.GetVisualDescendants().OfType<Border>()
                .Where(b => Equals(b.Tag, MainWindow.OverviewPeerRowTag))
                .Select(r => r.GetVisualDescendants().OfType<TextBlock>().First().Text!)];

            var all = groups.Select(Hosts).ToList();
            Assert.Contains(all, h => h.SequenceEqual(["Gaming", "OsakaStar", "Tokyo"]));
            Assert.Contains(all, h => h.SequenceEqual(["0511150"]));

            var privateGroup = groups.Single(g => Hosts(g).Length == 3);
            var privateRows = privateGroup.GetVisualDescendants().OfType<Border>()
                .Where(b => Equals(b.Tag, MainWindow.OverviewPeerRowTag))
                .ToList();
            // 本机有深色高亮底，远端节点为透明底
            Assert.NotEqual(Brushes.Transparent, privateRows[0].Background);
            Assert.Equal(Brushes.Transparent, privateRows[1].Background);

            // IP 去掉掩码展示，延迟带 ms 单位，丢包率与 NAT 类型直接显示在单行上，路由徽标正确
            var texts = privateGroup.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("10.10.0.1", texts);
            Assert.Contains("LOCAL", texts);
            Assert.Contains("P2P", texts);
            Assert.Contains("RELAY", texts);
            Assert.Contains("295.45 ms", texts);
            Assert.Contains("22.0%", texts);
            Assert.Contains("PortRestricted", texts);
            Assert.Contains("FullCone", texts);

            // 不再有点击展开的下方详情行
            var osakaRow = privateRows[1];
            var clickPt = osakaRow.TranslatePoint(new Point(80, osakaRow.Bounds.Height / 2), main)!.Value;
            main.MouseDown(clickPt, MouseButton.Left);
            main.MouseUp(clickPt, MouseButton.Left);
            NetworkAdvancedUiTests.Pump(main);
            Assert.DoesNotContain(main.GetVisualDescendants().OfType<TextBlock>(), t => t.Text is "虚拟 IP" or "传输模式" or "Virtual IP" or "Transport");

            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                Directory.CreateDirectory(shots);
                main.CaptureRenderedFrame()?.Save(Path.Combine(shots, "overview-peer-groups.png"));
            }
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void Overview_TopBarActionsAndAlwaysExpandedCards_Work()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_topbar_{Guid.NewGuid():N}");
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        try
        {
            main.Show();
            main.PeersForTest =
            [
                new HostPeerInfo { NetworkId = "a", NetworkName = "Private", Hostname = "Gaming", Ipv4 = "10.10.0.2/24", RouteType = "local", IsSelf = true },
                new HostPeerInfo { NetworkId = "a", NetworkName = "Private", Hostname = "MacBookKiller", Ipv4 = "10.10.0.1/24", RouteType = "p2p", LatencyMs = "26.09" },
                new HostPeerInfo { NetworkId = "b", NetworkName = "MC", Hostname = "0511150", Ipv4 = "10.10.10.10/24", RouteType = "local", IsSelf = true },
            ];
            main.NavigateTo("core:overview");
            NetworkAdvancedUiTests.Pump(main);

            // 刷新与新建网络按钮位于顶部栏，且概览页不再有搜索框、状态筛选标签或“组网管理”二级标题
            var refreshBtn = main.TopBar.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.OverviewRefreshTag));
            var addBtn = main.TopBar.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.OverviewAddNetworkTag));
            Assert.True(refreshBtn.IsEffectivelyVisible);
            Assert.True(addBtn.IsEffectivelyVisible);
            Assert.DoesNotContain(main.ContentHost.GetVisualDescendants().OfType<TextBox>(), _ => true);
            Assert.DoesNotContain(main.ContentHost.GetVisualDescendants().OfType<TextBlock>(), t => t.Text is "组网管理" or "全部网络" or "Network management");

            // 卡片头部不再折叠：点击头部后节点分组仍保持展开
            Assert.Equal(3, main.GetVisualDescendants().OfType<Border>().Count(b => Equals(b.Tag, MainWindow.PeerGroupTag)));
            var cardA = main.GetVisualDescendants().OfType<Border>().Single(b => Equals(b.Tag, "a"));
            var headerA = (Border)((StackPanel)cardA.Child!).Children[0];
            var hdrPt = headerA.TranslatePoint(new Point(40, headerA.Bounds.Height / 2), main)!.Value;
            main.MouseDown(hdrPt, MouseButton.Left);
            main.MouseUp(hdrPt, MouseButton.Left);
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal(3, main.GetVisualDescendants().OfType<Border>().Count(b => Equals(b.Tag, MainWindow.PeerGroupTag)));

            // 离开概览页后顶部栏按钮自动清理
            main.NavigateTo("core:quick");
            NetworkAdvancedUiTests.Pump(main);
            Assert.DoesNotContain(main.TopBar.GetVisualDescendants().OfType<Button>(), b => Equals(b.Tag, MainWindow.OverviewAddNetworkTag));
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void NetworkCards_DragToReorder_SavesOrder()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_drag_{Guid.NewGuid():N}");
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        try
        {
            main.Show();
            main.NavigateTo("core:overview");
            NetworkAdvancedUiTests.Pump(main);
            main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.OverviewAddNetworkTag))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            main.NavigateTo("core:overview");
            NetworkAdvancedUiTests.Pump(main);

            List<Border> Cards() => [.. main.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Tag is string s && !s.StartsWith("overview-", StringComparison.Ordinal) && s != MainWindow.PeerGroupTag
                            && b.Child is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is Border hdr
                            && hdr.Child is Grid g && g.Children.OfType<ToggleSwitch>().Any())];
            var before = Cards();
            Assert.Equal(2, before.Count);
            string first = (string)before[0].Tag!, second = (string)before[1].Tag!;

            Border HeaderOf(Border card) => (Border)((StackPanel)card.Child!).Children[0];
            // 在第一张卡片的头部按下，拖到第二张卡片下方后松开
            var h0 = HeaderOf(before[0]);
            var start = h0.TranslatePoint(new Point(60, h0.Bounds.Height / 2), main)!.Value;
            var end = before[1].TranslatePoint(new Point(60, before[1].Bounds.Height - 4), main)!.Value;
            main.MouseDown(start, MouseButton.Left);
            main.MouseMove(new Point(start.X, start.Y + 12));
            main.MouseMove(end);
            main.MouseUp(end, MouseButton.Left);
            NetworkAdvancedUiTests.Pump(main);

            var after = Cards().Select(c => (string)c.Tag!).ToList();
            Assert.Equal([second, first], after);

            main.ReorderNetworks([first, second]);
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal([first, second], Cards().Select(c => (string)c.Tag!).ToList());
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
