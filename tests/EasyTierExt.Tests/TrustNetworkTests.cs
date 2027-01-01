using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using ClipboardShare.Engine;
using EasyTierExt.App;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.PluginKit;
using MouseShare.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>“完全信任该网络”：PluginKit 判定、主程序设置的持久化与下发、插件自动同意 / 自动配对。</summary>
public class TrustNetworkTests
{
    private static HostNetworkStatus Net(string id, string ipv4, bool running = true, bool trusted = true) =>
        new() { NetworkId = id, Ipv4 = ipv4, Running = running, Trusted = trusted };

    // ---------------- PluginKit 判定 ----------------

    [Fact]
    public void HostNetworks_TrustedAddress_RequiresRunningTrustedNetworkAndSubnetMatch()
    {
        List<HostNetworkStatus> nets =
        [
            Net("a", "10.0.0.1/24"),
            Net("b", "10.1.0.1/16", trusted: false),
            Net("c", "10.2.0.1/24", running: false),
            Net("d", "10.3.0.1")                    // 无前缀长度按 /24
        ];
        Assert.True(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("10.0.0.77")));
        Assert.False(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("10.0.1.77")));   // 同网络之外的网段
        Assert.False(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("10.1.5.5")));    // 未勾选信任
        Assert.False(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("10.2.0.9")));    // 网络未运行
        Assert.True(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("10.3.0.200")));
        Assert.False(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("10.3.1.1")));
        Assert.True(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("10.0.0.9").MapToIPv6())); // 双栈套接字给出的映射地址
        Assert.False(HostNetworks.IsTrustedAddress(nets, null));
        Assert.False(HostNetworks.IsTrustedAddress(nets, IPAddress.Parse("fd00::1")));
        Assert.False(HostNetworks.IsTrustedAddress([], IPAddress.Parse("10.0.0.9")));
        Assert.Equal("a", HostNetworks.TrustedNetworkFor(nets, IPAddress.Parse("10.0.0.5"))?.NetworkId);
    }

    [Fact]
    public void HostNetworks_IsTrustedNetwork_ById()
    {
        List<HostNetworkStatus> nets = [Net("a", "10.0.0.1/24"), Net("b", "10.1.0.1/24", trusted: false), Net("c", "10.2.0.1/24", running: false)];
        Assert.True(HostNetworks.IsTrustedNetwork(nets, "a"));
        Assert.False(HostNetworks.IsTrustedNetwork(nets, "b"));
        Assert.False(HostNetworks.IsTrustedNetwork(nets, "c"));
        Assert.False(HostNetworks.IsTrustedNetwork(nets, null));
        Assert.False(HostNetworks.IsTrustedNetwork(nets, "zzz"));
    }

    [Fact]
    public void HostNetworkStatus_TrustedField_RoundTripsAndDefaultsToFalse()
    {
        Assert.Contains("\"trusted\":true", JsonSerializer.Serialize(new HostNetworkStatus { Trusted = true }));
        Assert.False(JsonSerializer.Deserialize<HostNetworkStatus>("""{"network_id":"x"}""")!.Trusted); // 旧主程序不发送该字段
    }

    [Fact]
    public void TrustedPairing_Decide_AndShouldAutoPair()
    {
        List<HostNetworkStatus> nets = [Net("a", "10.0.0.1/24")];
        var inside = IPAddress.Parse("10.0.0.2");
        var outside = IPAddress.Parse("10.9.0.2");

        Assert.Equal(PairRequestDecision.AutoAccept, TrustedPairing.Decide(nets, inside, auto: false));
        Assert.Equal(PairRequestDecision.AutoAccept, TrustedPairing.Decide(nets, inside, auto: true));
        Assert.Equal(PairRequestDecision.Ask, TrustedPairing.Decide(nets, outside, auto: false));
        Assert.Equal(PairRequestDecision.SilentReject, TrustedPairing.Decide(nets, outside, auto: true));
        Assert.Equal(PairRequestDecision.SilentReject, TrustedPairing.Decide([Net("a", "10.0.0.1/24", trusted: false)], inside, auto: true));

        Assert.True(TrustedPairing.ShouldAutoPair(nets, inside, online: true, paired: false, inProgress: false, alreadyAttempted: false));
        Assert.False(TrustedPairing.ShouldAutoPair(nets, inside, online: false, paired: false, inProgress: false, alreadyAttempted: false));
        Assert.False(TrustedPairing.ShouldAutoPair(nets, inside, online: true, paired: true, inProgress: false, alreadyAttempted: false));
        Assert.False(TrustedPairing.ShouldAutoPair(nets, inside, online: true, paired: false, inProgress: true, alreadyAttempted: false));
        Assert.False(TrustedPairing.ShouldAutoPair(nets, inside, online: true, paired: false, inProgress: false, alreadyAttempted: true));
        Assert.False(TrustedPairing.ShouldAutoPair(nets, outside, online: true, paired: false, inProgress: false, alreadyAttempted: false));
        Assert.False(TrustedPairing.ShouldAutoPair(nets, null, online: true, paired: false, inProgress: false, alreadyAttempted: false));
    }

    // ---------------- 主程序：持久化与下发 ----------------

    [Fact]
    public void NetworkProfile_TrustNetwork_PersistsPerNetwork_AndIsNotWrittenToToml()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_trust_{Guid.NewGuid():N}");
        try
        {
            var store = new ClientConfigStore(dir);
            var config = store.Load();
            Assert.False(config.Networks[0].TrustNetwork);               // 默认不信任
            var second = NetworkProfile.CreateNew("另一个");
            config.Networks.Add(second);
            config.Networks[0].TrustNetwork = true;
            var tomlBefore = config.Networks[0].ConfigToml;
            store.Save(config);

            var reloaded = new ClientConfigStore(dir).Load();
            Assert.True(reloaded.Networks[0].TrustNetwork);
            Assert.False(reloaded.Networks.Single(n => n.NetworkId == second.NetworkId).TrustNetwork);
            Assert.Equal(tomlBefore, reloaded.Networks[0].ConfigToml);   // 本程序自己的设置，不进传给核心的配置
            Assert.DoesNotContain("trust", reloaded.Networks[0].ConfigToml, StringComparison.OrdinalIgnoreCase);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task EasyTierManager_ReportsTrustedInStatuses_AndPushesNetworksChanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_trust_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var guard = ChildProcessGuard.CreateForCurrentPlatform();
            await using var mgr = new EasyTierManager(dir, guard, dataRootDirectory: dir);
            var a = NetworkProfile.CreateNew("a");
            var b = NetworkProfile.CreateNew("b");
            a.TrustNetwork = true;
            List<NetworkProfile> profiles = [a, b];

            var statuses = mgr.GetNetworkStatuses(profiles);
            Assert.True(statuses.Single(s => s.NetworkId == a.NetworkId).Trusted);
            Assert.False(statuses.Single(s => s.NetworkId == b.NetworkId).Trusted);

            List<HostNetworkStatus>? pushed = null;
            mgr.NetworksChanged += n => pushed = n;
            b.TrustNetwork = true;
            mgr.NotifyNetworksChanged(profiles);
            Assert.NotNull(pushed);
            Assert.All(pushed!, s => Assert.True(s.Trusted));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("short", false)]
    [InlineData("1234567890123456", false)]      // 恰好 16 个字符不允许（必须大于 16）
    [InlineData("  1234567890123456  ", false)]  // 去首尾空白后仍为 16 个字符
    [InlineData("12345678901234567", true)]      // 17 个字符允许
    [InlineData("abcdefghijklmnopq", true)]
    public void NetworkProfile_CanTrustSecret_RequiresMoreThan16Characters(string? secret, bool expected) =>
        Assert.Equal(expected, NetworkProfile.CanTrustSecret(secret));

    [AvaloniaFact]
    public void GeneralTab_TrustCheckbox_RejectsSecretNotLongerThan16Chars()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_trust_short_{Guid.NewGuid():N}");
        var toml16 = NetworkAdvancedUiTests.SampleToml.Replace("network_secret = \"Minecraft\"", "network_secret = \"1234567890123456\"");
        var main = NetworkAdvancedUiTests.OpenConfigPage(dir, toml16);
        try
        {
            main.SelectNetworkConfigTab(MainWindow.NetworkTabGeneral);
            NetworkAdvancedUiTests.Pump(main);
            var box = main.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == MainWindow.TrustNetworkLabel && c.IsEffectivelyVisible);
            Assert.False(box.IsChecked);

            box.IsChecked = true;
            NetworkAdvancedUiTests.Pump(main);

            // 密钥长度不超过 16：自动恢复不勾选、不保存，并在顶栏通知中提示原因
            Assert.False(box.IsChecked);
            Assert.False(main.SelectedProfileForTest.TrustNetwork);
            Assert.DoesNotContain(new ClientConfigStore(dir).Load().Networks, n => n.TrustNetwork);
            Assert.DoesNotContain(main.GetVisualDescendants().OfType<Grid>(), g => Equals(g.Tag, MainWindow.InWindowDialogTag));
            var texts = main.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains(texts, t => t is not null && t.Contains(MainWindow.TrustNetworkSecretTooShortTitle, StringComparison.Ordinal));
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void GeneralTab_TrustCheckbox_ConfirmsInWindow_ThenSavesImmediately()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_trust_{Guid.NewGuid():N}");
        var tomlLongSecret = NetworkAdvancedUiTests.SampleToml.Replace("network_secret = \"Minecraft\"", "network_secret = \"MinecraftSecretKey123\"");
        var main = NetworkAdvancedUiTests.OpenConfigPage(dir, tomlLongSecret);
        try
        {
            main.SelectNetworkConfigTab(MainWindow.NetworkTabGeneral);
            NetworkAdvancedUiTests.Pump(main);
            var box = main.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == MainWindow.TrustNetworkLabel && c.IsEffectivelyVisible);
            Assert.Equal("完全信任该网络（所有插件都无需配对，无需申请同意）", MainWindow.TrustNetworkLabel);
            Assert.False(box.IsChecked);
            Assert.False(main.SelectedProfileForTest.TrustNetwork);

            // 勾选：先在窗口内弹出警告，取消则恢复为不勾选、不保存
            box.IsChecked = true;
            NetworkAdvancedUiTests.Pump(main);
            Button DialogButton(string tag) => main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, tag));
            Assert.Single(main.GetVisualDescendants().OfType<Grid>(), g => Equals(g.Tag, MainWindow.InWindowDialogTag));
            Assert.False(main.SelectedProfileForTest.TrustNetwork);
            DialogButton(MainWindow.InWindowDialogCancelTag).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            NetworkAdvancedUiTests.Pump(main);
            Assert.False(box.IsChecked);
            Assert.False(main.SelectedProfileForTest.TrustNetwork);
            Assert.DoesNotContain(main.GetVisualDescendants().OfType<Grid>(), g => Equals(g.Tag, MainWindow.InWindowDialogTag));

            box.IsChecked = true;
            NetworkAdvancedUiTests.Pump(main);
            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                Directory.CreateDirectory(shots);
                main.CaptureRenderedFrame()?.Save(Path.Combine(shots, "trust-network-confirm.png"));
            }
            DialogButton(MainWindow.InWindowDialogConfirmTag).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            NetworkAdvancedUiTests.Pump(main);
            Assert.True(box.IsChecked);
            Assert.True(main.SelectedProfileForTest.TrustNetwork);
            Assert.True(new ClientConfigStore(dir).Load().Networks.Any(n => n.TrustNetwork)); // 不用点“保存配置”也已落盘
            Assert.DoesNotContain("trust", main.SelectedProfileForTest.ConfigToml, StringComparison.OrdinalIgnoreCase);

            box.IsChecked = false;
            NetworkAdvancedUiTests.Pump(main);
            Assert.False(main.SelectedProfileForTest.TrustNetwork);
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------- 剪贴板共享 ----------------

    private sealed class ClipSide : IAsyncDisposable
    {
        public ClipSide(string name)
        {
            Name = name;
            Id = Guid.NewGuid().ToString("N");
            Node = new ClipSyncNode(Id, () => Name, new PairingStore(null), new ClipHistory(TimeSpan.FromHours(1)),
                (_, _) => { Asked++; return Task.FromResult(true); }, port: 0);
            Node.SetBindAddresses([IPAddress.Loopback]);
            Port = Node.GetBoundPort(IPAddress.Loopback);
        }

        public string Name { get; }
        public string Id { get; }
        public int Port { get; }
        public int Asked;
        public ClipSyncNode Node { get; }
        public PeerEndpoint Endpoint => new(Id, Name, IPAddress.Loopback, Port, null, "net");
        public bool Paired(ClipSide other) => Node.GetPeers().FirstOrDefault(p => p.DeviceId == other.Id)?.Pairing is { Revoked: false };
        public ValueTask DisposeAsync() => Node.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clipboard_TrustedSide_AcceptsWithoutAsking(bool autoRequest)
    {
        await using var a = new ClipSide("A");
        await using var b = new ClipSide("B");
        a.Node.UpdateEndpoints([b.Endpoint]);
        b.Node.UpdateEndpoints([a.Endpoint]);
        b.Node.PairDecider = (_, _) => PairRequestDecision.AutoAccept;

        Assert.Equal(PairResult.Accepted, await a.Node.RequestPairAsync(b.Id, auto: autoRequest));
        Assert.Equal(0, b.Asked);
        Assert.True(a.Paired(b));
        Assert.True(b.Paired(a));
    }

    [Fact]
    public async Task Clipboard_UntrustedSide_SilentlyRejectsAutoRequest_ButStillAsksForManual()
    {
        await using var a = new ClipSide("A");
        await using var b = new ClipSide("B");
        a.Node.UpdateEndpoints([b.Endpoint]);
        b.Node.UpdateEndpoints([a.Endpoint]);
        // 接收方不信任来源网络：按真实判定（没有任何信任网络）
        b.Node.PairDecider = (remote, auto) => TrustedPairing.Decide([], remote, auto);

        Assert.Equal(PairResult.Rejected, await a.Node.RequestPairAsync(b.Id, auto: true));
        Assert.Equal(0, b.Asked);                 // 不弹窗
        Assert.False(a.Paired(b));
        Assert.False(b.Paired(a));

        Assert.Equal(PairResult.Accepted, await a.Node.RequestPairAsync(b.Id));   // 手动请求照常询问
        Assert.Equal(1, b.Asked);
        Assert.True(b.Paired(a));
    }

    [Fact]
    public async Task Clipboard_AutoRequestWithoutDecider_FallsBackToAsking()
    {
        // 旧主程序 / 未设置判定：自动请求等同普通请求，照常询问
        await using var a = new ClipSide("A");
        await using var b = new ClipSide("B");
        a.Node.UpdateEndpoints([b.Endpoint]);
        b.Node.UpdateEndpoints([a.Endpoint]);
        Assert.Equal(PairResult.Accepted, await a.Node.RequestPairAsync(b.Id, auto: true));
        Assert.Equal(1, b.Asked);
    }

    // ---------------- 共享鼠标 ----------------

    [Theory]
    [InlineData(PairRequestDecision.AutoAccept, false, true, 0)]
    [InlineData(PairRequestDecision.AutoAccept, true, true, 0)]
    [InlineData(PairRequestDecision.SilentReject, true, false, 0)]
    [InlineData(PairRequestDecision.Ask, false, true, 1)]
    public async Task MouseShare_Hub_AppliesPairDecision(PairRequestDecision decision, bool auto, bool expectAccepted, int expectAsked)
    {
        var keysB = new Dictionary<string, byte[]>();
        string idA = "00aa" + Guid.NewGuid().ToString("N")[..28];
        string idB = "ffbb" + Guid.NewGuid().ToString("N")[..28];
        await using var a = new PeerHub(idA, () => "A", _ => null, port: 0);
        await using var b = new PeerHub(idB, () => "B", id => keysB.GetValueOrDefault(id), port: 0);
        int asked = 0;
        b.ConsentAsync = (_, _) => { Interlocked.Increment(ref asked); return Task.FromResult(true); };
        b.PairDecider = (_, _) => decision;
        b.Paired = (id, _, key) => keysB[id] = key;
        b.SetBindAddresses([IPAddress.Loopback]);
        var endpoint = new IPEndPoint(IPAddress.Loopback, b.GetBoundPort(IPAddress.Loopback));

        var key = RandomNumberGenerator.GetBytes(Protocol.KeyBytes);
        var (outcome, _) = await a.RequestPairAsync(idB, endpoint, key, CancellationToken.None, auto);
        Assert.Equal(expectAccepted ? PairOutcome.Accepted : PairOutcome.Rejected, outcome);
        Assert.Equal(expectAsked, asked);
        Assert.Equal(expectAccepted, keysB.ContainsKey(idA));
    }

    [Fact]
    public void MouseShare_PairRequestMsg_CarriesAutoFlag_AndOldPeersOmitIt()
    {
        var json = JsonSerializer.Serialize(new PairRequestMsg { Id = "x", Auto = true });
        Assert.Contains("\"auto\":true", json);
        Assert.False(JsonSerializer.Deserialize<PairRequestMsg>("""{"id":"x","name":"n","key":"k"}""")!.Auto);
    }
}
