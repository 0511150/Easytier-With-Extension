using System.Net;
using System.Security.Cryptography;
using EasyTierExt.PluginKit;
using MouseShare.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>共享鼠标经统一端口网关连接（两个回环节点 127.0.0.1 / 127.0.0.2）。</summary>
public sealed class MouseShareGatewayTests
{
    [Fact]
    public async Task Hubs_PairAndExchangeMessage_ThroughGateway_SeeRealRemoteIp()
    {
        int port = GatewayTestNode.FreePort();
        await using var nodeA = new GatewayTestNode("127.0.0.1", port, "mouse-share");
        await using var nodeB = new GatewayTestNode("127.0.0.2", port, "mouse-share");

        var keysA = new Dictionary<string, byte[]>();
        var keysB = new Dictionary<string, byte[]>();
        string idA = "00aa" + Guid.NewGuid().ToString("N")[..28];
        string idB = "ffbb" + Guid.NewGuid().ToString("N")[..28];
        await using var a = new PeerHub(idA, () => "A", id => keysA.GetValueOrDefault(id), port: 0) { LegacyListening = false };
        await using var b = new PeerHub(idB, () => "B", id => keysB.GetValueOrDefault(id), port: 0) { LegacyListening = false };
        a.AttachGateway(await GatewayTcpListener.StartAsync(nodeA.Registrar, Protocol.ServiceName));
        b.AttachGateway(await GatewayTcpListener.StartAsync(nodeB.Registrar, Protocol.ServiceName));

        PairRequestInfo? asked = null;
        b.ConsentAsync = (info, _) =>
        {
            asked = info;
            return Task.FromResult(true);
        };
        b.Paired = (id, _, key) => keysB[id] = key;

        // A 经 B 的网关（127.0.0.2:port）发起配对；B 看到的对端必须是 A 的真实地址 127.0.0.1，而不是回环转发连接
        var endpoint = new IPEndPoint(nodeB.Address, port);
        var key = RandomNumberGenerator.GetBytes(Protocol.KeyBytes);
        var (outcome, name) = await a.RequestPairAsync(idB, endpoint, key, CancellationToken.None, service: Protocol.ServiceName);
        Assert.Equal(PairOutcome.Accepted, outcome);
        Assert.Equal("B", name);
        Assert.Equal(IPAddress.Parse("127.0.0.1"), asked!.RemoteIp);
        keysA[idB] = key;

        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.SessionOpened += s => opened.TrySetResult(s);
        b.MessageReceived += (_, type, payload) =>
        {
            if (type == MsgType.Ping) return;
            received.TrySetResult(payload);
        };
        a.Connect(idB, endpoint, Protocol.ServiceName);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var session = await opened.Task.WaitAsync(cts.Token);
        Assert.Equal(IPAddress.Parse("127.0.0.1"), session.Remote!.Address);
        Assert.True(await WaitAsync(() => a.IsConnected(idB), cts.Token));

        Assert.True(a.Send(idB, Protocol.Frame(MsgType.Identify, [1, 2, 3])));
        Assert.Equal(new byte[] { 1, 2, 3 }, await received.Task.WaitAsync(cts.Token));
    }

    private static async Task<bool> WaitAsync(Func<bool> cond, CancellationToken ct)
    {
        while (!cond())
        {
            await Task.Delay(20, ct);
        }
        return true;
    }
}
