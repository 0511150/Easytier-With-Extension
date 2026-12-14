using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using Xunit;

namespace EasyTierExt.Tests;

public class DiscoveryServiceTests
{
    [Theory]
    [InlineData(3, false)]
    [InlineData(9, true)]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(15, true)]
    [InlineData(60, true)]
    public void ProbeGap_GrantsGraceBeforePeerExpiry(int seconds, bool expected) =>
        Assert.Equal(expected, DiscoveryService.NeedsResumeGrace(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public async Task GetServicePeers_ToleratesDuplicatePeerRows()
    {
        // 节点表里同一网络同一 IP 出现两次（对方重连、旧节点未过期）时不能抛出“重复键”（插件启动时会因此退出）
        var peers = new List<HostPeerInfo>
        {
            new() { NetworkId = "n1", Ipv4 = "10.10.10.10", Hostname = "old", RouteType = "relay" },
            new() { NetworkId = "n1", Ipv4 = "10.10.10.10", Hostname = "pc", RouteType = "p2p" }
        };
        var nets = new List<HostNetworkStatus> { new() { NetworkId = "n1", NetworkName = "net" }, new() { NetworkId = "n1", NetworkName = "net" } };
        await using var disc = new DiscoveryService(() => nets, _ => peers, listenPort: 0);
        Assert.Empty(disc.GetServicePeers("screen-share"));
    }

    [Fact]
    public async Task TwoNodes_DiscoverEachOther_And_PropagateMeta()
    {
        int portA = 41521;
        int portB = 41522;

        var netsA = new List<HostNetworkStatus> { new() { NetworkId = "n1", NetworkName = "lan", Running = true, Ipv4 = "127.0.0.1", Hostname = "NodeA" } };
        var peersA = new List<HostPeerInfo> { new() { NetworkId = "n1", NetworkName = "lan", Ipv4 = "127.0.0.1", Hostname = "NodeB", RouteType = "p2p", LatencyMs = "1.2" } };

        var netsB = new List<HostNetworkStatus> { new() { NetworkId = "n1", NetworkName = "lan", Running = true, Ipv4 = "127.0.0.1", Hostname = "NodeB" } };
        var peersB = new List<HostPeerInfo> { new() { NetworkId = "n1", NetworkName = "lan", Ipv4 = "127.0.0.1", Hostname = "NodeA", RouteType = "p2p", LatencyMs = "1.2" } };

        await using var discA = new DiscoveryService(() => netsA, _ => peersA, listenPort: portA, targetPortOverride: portB);
        await using var discB = new DiscoveryService(() => netsB, _ => peersB, listenPort: portB, targetPortOverride: portA);

        var tcs = new TaskCompletionSource<List<ServicePeerInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        discA.DiscoveryUpdated += (pid, list) =>
        {
            if (pid == "screen-share" && list.Count > 0)
            {
                tcs.TrySetResult(list);
            }
        };

        discA.Start();
        discB.Start();

        discA.RegisterService("screen-share", 39600, "tcp", JsonSerializer.SerializeToElement(new { sharing = false }), null);
        discB.RegisterService("screen-share", 39600, "tcp", JsonSerializer.SerializeToElement(new { sharing = true }), null);

        await discB.BroadcastOnceAsync();
        var discovered = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(discovered);
        Assert.Equal("n1", discovered[0].NetworkId);
        Assert.True(discovered[0].Meta.GetProperty("sharing").GetBoolean());
    }

    /// <summary>
    /// 各设备的网络 ID 是本地随机生成的（两台设备不同）：发现结果要按本机网络 ID 对应本机节点表，
    /// 链路类型、延迟与网络名称取自本机节点表（以前按对方的网络 ID 查不到，P2P 也显示成 relay）。
    /// </summary>
    [Fact]
    public async Task DifferentLocalNetworkIds_UseLocalPeerRouteAndNetworkName()
    {
        int portA = 41523;
        int portB = 41524;

        var netsA = new List<HostNetworkStatus> { new() { NetworkId = "aaaa1111", NetworkName = "Minecraft", Running = true, Ipv4 = "127.0.0.1", Hostname = "NodeA" } };
        var peersA = new List<HostPeerInfo> { new() { NetworkId = "aaaa1111", NetworkName = "Minecraft", Ipv4 = "127.0.0.1", Hostname = "NodeB", RouteType = "p2p", LatencyMs = "302.03" } };
        var netsB = new List<HostNetworkStatus> { new() { NetworkId = "bbbb2222", NetworkName = "Minecraft", Running = true, Ipv4 = "127.0.0.1", Hostname = "NodeB" } };
        var peersB = new List<HostPeerInfo> { new() { NetworkId = "bbbb2222", NetworkName = "Minecraft", Ipv4 = "127.0.0.1", Hostname = "NodeA", RouteType = "p2p", LatencyMs = "302.03" } };

        await using var discA = new DiscoveryService(() => netsA, _ => peersA, listenPort: portA, targetPortOverride: portB);
        await using var discB = new DiscoveryService(() => netsB, _ => peersB, listenPort: portB, targetPortOverride: portA);
        var tcs = new TaskCompletionSource<List<ServicePeerInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        discA.DiscoveryUpdated += (pid, list) =>
        {
            if (pid == "peer-speedtest" && list.Count > 0) tcs.TrySetResult(list);
        };
        discA.Start();
        discB.Start();
        discA.RegisterService("peer-speedtest", 39610, "tcp", JsonSerializer.SerializeToElement(new { v = 1 }), null);
        discB.RegisterService("peer-speedtest", 39610, "tcp", JsonSerializer.SerializeToElement(new { v = 1 }), null);

        await discB.BroadcastOnceAsync();
        var peer = Assert.Single(await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("aaaa1111", peer.NetworkId);
        Assert.Equal("Minecraft", peer.NetworkName);
        Assert.Equal("p2p", peer.RouteType);
        Assert.Equal("302.03", peer.LatencyMs);
        // 插件按本机网络 ID 过滤时也能取到
        Assert.Single(discA.GetServicePeers("peer-speedtest", "aaaa1111"));
    }
}
