using System.Collections.Concurrent;
using System.Net;
using ClipboardShare.Engine;
using EasyTierExt.PluginKit;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>剪贴板共享经统一端口网关（65000）连接：两个模拟节点（127.0.0.1 / 127.0.0.2）配对并同步。</summary>
public class ClipboardShareGatewayTests
{
    private const string Service = "clipboard-share";

    private sealed class Side : IAsyncDisposable
    {
        public Side(GatewayTestNode gw, string name)
        {
            Gw = gw;
            Name = name;
            Id = Guid.NewGuid().ToString("N");
            History = new ClipHistory(TimeSpan.FromHours(1));
            Node = new ClipSyncNode(Id, () => Name, new PairingStore(null), History, (r, ct) =>
            {
                Asked.Enqueue(r);
                return Task.FromResult(true);
            }, port: 0)
            {
                LegacyListen = false
            };
            Node.ClipsReceived += Received.Enqueue;
        }

        public GatewayTestNode Gw { get; }
        public string Name { get; }
        public string Id { get; }
        public ClipHistory History { get; }
        public ClipSyncNode Node { get; }
        public ConcurrentQueue<PairRequestInfo> Asked { get; } = new();
        public ConcurrentQueue<ClipsReceivedEventArgs> Received { get; } = new();

        /// <summary>本节点对外的地址：虚拟 IP + 网关端口，经网关连接。</summary>
        public PeerEndpoint Endpoint(Side from) => new(Id, Name, Gw.Address, Gw.Gateway.Port, from.Gw.Address, "test-net", Service);

        public ValueTask DisposeAsync() => Node.DisposeAsync();
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"等待超时：{what}");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task PairAndSync_ThroughGateway_SeesRealRemoteAddress()
    {
        int port = GatewayTestNode.FreePort();
        await using var gwA = new GatewayTestNode("127.0.0.1", port, "clipboard-share");
        await using var gwB = new GatewayTestNode("127.0.0.2", port, "clipboard-share");
        await using var a = new Side(gwA, "PC-A");
        await using var b = new Side(gwB, "PC-B");
        await a.Node.StartGatewayAsync(gwA.Registrar, Service);
        await b.Node.StartGatewayAsync(gwB.Registrar, Service);
        Assert.Equal(1, a.Node.ListeningCount);
        a.Node.UpdateEndpoints([b.Endpoint(a)]);
        b.Node.UpdateEndpoints([a.Endpoint(b)]);

        Assert.Equal(PairResult.Accepted, await b.Node.RequestPairAsync(a.Id));
        await WaitUntil(() => a.Node.GetPeers().Any(p => p.DeviceId == b.Id && p.Link == LinkState.Connected && p.Receiving)
            && b.Node.GetPeers().Any(p => p.DeviceId == a.Id && p.Link == LinkState.Connected && p.Receiving), "双向连接建立");

        // B 发起、A 为服务端：A 看到的是 B 的真实地址 127.0.0.2，而不是宿主转发用的 127.0.0.1 回环连接
        Assert.Equal(IPAddress.Parse("127.0.0.2"), a.Asked.First(r => r.DeviceId == b.Id).RemoteIp);

        var entry = ClipEntry.FromText("via gateway", DateTime.UtcNow, a.Id, a.Name);
        a.History.RecordLocal(entry);
        a.Node.Publish(entry);
        await WaitUntil(() => b.Received.Any(e => e.Entries.Any(x => x.Text == "via gateway")), "B 收到内容");
    }
}
