using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>网络概览的节点列表按网络分组：每个网络一个描边分组，本机在组内第一行。</summary>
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
            Assert.Equal(2, groups.Count);
            string[] Hosts(Border g) => [.. g.GetVisualDescendants().OfType<Border>().Where(b => b.Parent is StackPanel)
                .Select(r => r.GetVisualDescendants().OfType<TextBlock>().ElementAt(1).Text!)];
            var all = groups.Select(Hosts).ToList();
            Assert.Contains(all, h => h.SequenceEqual(["Gaming", "OsakaStar", "Tokyo"]));
            Assert.Contains(all, h => h.SequenceEqual(["0511150"]));
            // 本机深色底，其他节点无底色
            var privateRows = groups.Single(g => Hosts(g).Length == 3).GetVisualDescendants().OfType<Border>().Where(b => b.Parent is StackPanel).ToList();
            Assert.NotNull(privateRows[0].Background);
            Assert.Null(privateRows[1].Background);
            // 首行上圆角、末行下圆角贴合分组描边内侧，底色不露直角
            Assert.Equal(new CornerRadius(6.5, 6.5, 0, 0), privateRows[0].CornerRadius);
            Assert.Equal(new CornerRadius(0), privateRows[1].CornerRadius);
            Assert.Equal(new CornerRadius(0, 0, 6.5, 6.5), privateRows[2].CornerRadius);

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
                .Where(b => b.Tag is string && b.Child is Grid g && g.Children.OfType<ToggleSwitch>().Any())];
            var before = Cards();
            Assert.Equal(2, before.Count);
            string first = (string)before[0].Tag!, second = (string)before[1].Tag!;

            // 在第一张卡片的标题处按下，拖到第二张卡片下半部分后松开
            Avalonia.Point Center(Border b, double dy = 0) => b.TranslatePoint(new Avalonia.Point(60, b.Bounds.Height / 2 + dy), main)!.Value;
            var start = Center(before[0]);
            var end = Center(before[1], before[1].Bounds.Height / 2 - 4);
            main.MouseDown(start, Avalonia.Input.MouseButton.Left);
            main.MouseMove(new Avalonia.Point(start.X, start.Y + 10));
            main.MouseMove(end);
            main.MouseUp(end, Avalonia.Input.MouseButton.Left);
            NetworkAdvancedUiTests.Pump(main);

            var after = Cards().Select(c => (string)c.Tag!).ToList();
            Assert.Equal([second, first], after);

            // 点开关、按钮不触发拖动；ReorderNetworks 可直接还原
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
