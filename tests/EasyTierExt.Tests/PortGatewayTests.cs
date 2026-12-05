using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.PluginKit;
using Xunit;

namespace EasyTierExt.Tests;

public class PortGatewayTests
{
    [Fact]
    public void Protocol_RoundTrips()
    {
        Assert.True(PortGatewayProtocol.TryParseTcpPreamble("ETGW1 clipboard-share", out var svc));
        Assert.Equal("clipboard-share", svc);
        Assert.False(PortGatewayProtocol.TryParseTcpPreamble("ETGW1 Bad Name", out _));
        Assert.False(PortGatewayProtocol.TryParseTcpPreamble("GET / HTTP/1.1", out _));

        var header = Encoding.ASCII.GetString(PortGatewayProtocol.BuildForwardHeader("abc",
            new IPEndPoint(IPAddress.Parse("10.0.0.2"), 5000), new IPEndPoint(IPAddress.Parse("10.0.0.1"), 65000))).TrimEnd('\n');
        Assert.True(PortGatewayProtocol.TryParseForwardHeader(header, "abc", out var remote, out var local));
        Assert.Equal("10.0.0.2:5000", remote.ToString());
        Assert.Equal("10.0.0.1:65000", local.ToString());
        Assert.False(PortGatewayProtocol.TryParseForwardHeader(header, "abd", out _, out _));

        var buf = new byte[256];
        int n = PortGatewayProtocol.WriteWireHeader(buf, "screen-share.v1");
        Assert.True(PortGatewayProtocol.TryParseWireHeader(buf.AsSpan(0, n + 3), out var ch, out int off));
        Assert.Equal("screen-share.v1", ch);
        Assert.Equal(n, off);

        n = PortGatewayProtocol.WriteLoopOutboundHeader(buf, new IPEndPoint(IPAddress.Parse("10.1.2.3"), 65000), null, "x.y");
        Assert.True(PortGatewayProtocol.TryParseLoopOutbound(buf.AsSpan(0, n), out var r2, out var l2, out var ch2, out off));
        Assert.Equal("10.1.2.3:65000", r2.ToString());
        Assert.Null(l2);
        Assert.Equal("x.y", ch2);
        Assert.Equal(n, off);

        n = PortGatewayProtocol.WriteLoopInboundHeader(buf, new IPEndPoint(IPAddress.Parse("10.1.2.3"), 65000), IPAddress.Parse("10.1.2.4"));
        Assert.True(PortGatewayProtocol.TryParseLoopInbound(buf.AsSpan(0, n), out var r3, out var l3, out off));
        Assert.Equal("10.1.2.3:65000", r3.ToString());
        Assert.Equal("10.1.2.4", l3.ToString());

        Assert.True(PortGatewayProtocol.IsServiceOwnedBy("screen-share", "screen-share"));
        Assert.True(PortGatewayProtocol.IsServiceOwnedBy("screen-share.v1", "screen-share"));
        Assert.False(PortGatewayProtocol.IsServiceOwnedBy("screen-sharex", "screen-share"));
        Assert.False(PortGatewayProtocol.IsServiceOwnedBy("host.discovery", "host"));
    }

    [Fact]
    public async Task Tcp_ForwardsToRegisteredPlugin_WithRealRemoteAddress()
    {
        int port = GatewayTestNode.FreePort();
        await using var node = new GatewayTestNode("127.0.0.1", port);
        await using var listener = await GatewayTcpListener.StartAsync(node.Registrar, "test-plugin");
        Assert.True(node.Gateway.HasService("test-plugin"));

        using var client = await PortGatewayClient.ConnectAsync(node.GatewayEndPoint, "test-plugin", IPAddress.Parse("127.0.0.2"));
        await client.SendAsync(Encoding.ASCII.GetBytes("ping"), SocketFlags.None);

        var accepted = await listener.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var server = accepted.Client;
        Assert.Equal("127.0.0.2", accepted.RemoteEndPoint.Address.ToString());
        Assert.Equal(((IPEndPoint)client.LocalEndPoint!).Port, accepted.RemoteEndPoint.Port);
        Assert.Equal(port, accepted.LocalEndPoint.Port);

        var stream = server.GetStream();
        var buf = new byte[4];
        await stream.ReadExactlyAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ping", Encoding.ASCII.GetString(buf));

        await stream.WriteAsync(Encoding.ASCII.GetBytes("pong"));
        server.Client.Shutdown(SocketShutdown.Send);
        var reply = new byte[16];
        int total = 0, n;
        while ((n = await client.ReceiveAsync(reply.AsMemory(total), SocketFlags.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5))) > 0) total += n;
        Assert.Equal("pong", Encoding.ASCII.GetString(reply, 0, total));
    }

    [Fact]
    public async Task Tcp_UnknownService_IsClosed()
    {
        int port = GatewayTestNode.FreePort();
        await using var node = new GatewayTestNode("127.0.0.1", port);
        using var client = await PortGatewayClient.ConnectAsync(node.GatewayEndPoint, "nobody", null);
        var buf = new byte[1];
        int n = await client.ReceiveAsync(buf, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, n);
    }

    [Fact]
    public void Register_RejectsForeignServiceNames()
    {
        var gateway = new EasyTierExt.HostCore.Gateway.PortGateway(() => [], 1);
        Assert.Throws<ArgumentException>(() => gateway.Register("a", new GatewayRegisterParams { Service = "b", TcpPort = 1 }));
        Assert.Throws<ArgumentException>(() => gateway.Register("a", new GatewayRegisterParams { Service = "host.discovery", UdpPort = 1 }));
        gateway.Register("a", new GatewayRegisterParams { Service = "a.x", TcpPort = 1 });
        Assert.Throws<ArgumentException>(() => gateway.Register("b", new GatewayRegisterParams { Service = "a.x", TcpPort = 2 }));
        gateway.UnregisterPlugin("a");
        Assert.False(gateway.HasService("a.x"));
    }

    [Fact]
    public async Task SameService_TcpAndUdp_RegisterSeparately_AndUnregisterPerKind()
    {
        int port = GatewayTestNode.FreePort();
        await using var a = new GatewayTestNode("127.0.0.1", port);
        await using var b = new GatewayTestNode("127.0.0.2", port);
        var listener = await GatewayTcpListener.StartAsync(a.Registrar, "test-plugin");
        using var udpA = await GatewayUdpChannel.OpenAsync(a.Registrar, "test-plugin");
        using var udpB = await GatewayUdpChannel.OpenAsync(b.Registrar, "test-plugin");

        // 关掉 TCP 后 UDP 仍可用
        await listener.DisposeAsync();
        Assert.True(a.Gateway.HasService("test-plugin"));
        udpB.Send("x"u8, a.GatewayEndPoint, "test-plugin");
        var got = await udpA.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("x", Encoding.ASCII.GetString(got.Buffer));

        using var client = await PortGatewayClient.ConnectAsync(a.GatewayEndPoint, "test-plugin", null);
        int n = await client.ReceiveAsync(new byte[1], SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, n);

        udpA.Dispose();
        await Task.Delay(50);
        Assert.False(a.Gateway.HasService("test-plugin"));
    }

    [Fact]
    public async Task Udp_TwoNodes_DeliverBothWays()
    {
        int port = GatewayTestNode.FreePort();
        await using var a = new GatewayTestNode("127.0.0.1", port);
        await using var b = new GatewayTestNode("127.0.0.2", port);
        using var chA = await GatewayUdpChannel.OpenAsync(a.Registrar, "test-plugin.a");
        using var chB = await GatewayUdpChannel.OpenAsync(b.Registrar, "test-plugin.b", 1 << 20);
        Assert.Equal(port, chA.GatewayPort);

        var payload = new byte[1200];
        Random.Shared.NextBytes(payload);
        chA.Send(payload, b.GatewayEndPoint, "test-plugin.b");
        var got = await chB.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(payload, got.Buffer);
        Assert.Equal("127.0.0.1", got.RemoteEndPoint.Address.ToString());
        Assert.Equal(port, got.RemoteEndPoint.Port);
        Assert.Equal("127.0.0.2", got.LocalAddress.ToString());

        chB.Send("back"u8, got.RemoteEndPoint, "test-plugin.a");
        var back = await chA.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("back", Encoding.ASCII.GetString(back.Buffer));
    }

    [Fact]
    public async Task Discovery_LearnsGatewayAndSwitchesToIt()
    {
        int gwPort = GatewayTestNode.FreePort();
        int legacyPort = GatewayTestNode.FreePort();
        await using var a = new GatewayTestNode("127.0.0.1", gwPort);
        await using var b = new GatewayTestNode("127.0.0.2", gwPort);
        var peersA = new List<HostPeerInfo> { new() { NetworkId = "n1", NetworkName = "lan", Ipv4 = "127.0.0.2", Hostname = "B" } };
        var peersB = new List<HostPeerInfo> { new() { NetworkId = "n1", NetworkName = "lan", Ipv4 = "127.0.0.1", Hostname = "A" } };
        await using var discA = new DiscoveryService(() => a.Networks, _ => peersA, legacyPort, gateway: a.Gateway);
        await using var discB = new DiscoveryService(() => b.Networks, _ => peersB, legacyPort, gateway: b.Gateway);

        await using var listenerA = await GatewayTcpListener.StartAsync(a.Registrar, "test-plugin");
        discA.RegisterService("test-plugin", 39999, "tcp", JsonSerializer.SerializeToElement(new { v = 1 }), null);
        discB.RegisterService("other", 1, "tcp", JsonSerializer.SerializeToElement(new { v = 1 }), null);

        // 第一轮经旧端口互相认识，之后改走网关
        for (int i = 0; i < 4; i++)
        {
            await discA.BroadcastOnceAsync();
            await discB.BroadcastOnceAsync();
            await Task.Delay(150);
        }

        var seen = discB.GetServicePeers("test-plugin");
        Assert.Single(seen);
        Assert.Equal(39999, seen[0].Port);
        Assert.Equal(gwPort, seen[0].GatewayPort);
        Assert.True(PortGatewayClient.UsesGateway(seen[0]));
        Assert.Equal(gwPort, PortGatewayClient.ResolvePort(seen[0], 39999));

        // 对端插件没在网关登记时不标记网关端口（避免连 65000 被拒）
        var other = discA.GetServicePeers("other");
        Assert.Single(other);
        Assert.Equal(0, other[0].GatewayPort);
    }
}
