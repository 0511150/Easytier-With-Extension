using System.Net;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using PeerSpeedTest.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>对端测速经统一端口网关：两个模拟节点（127.0.0.1 / 127.0.0.2），服务端要拿到真实对端 IP。</summary>
public class PeerSpeedTestGatewayTests
{
    [Fact]
    public async Task SpeedTest_ViaGateway_SeesRealRemoteIp()
    {
        int port = GatewayTestNode.FreePort();
        await using var node = new GatewayTestNode("127.0.0.1", port, "peer-speedtest");

        ConsentRequest? seen = null;
        await using var server = new SpeedTestServer((r, _) =>
        {
            seen = r;
            return Task.FromResult(true);
        }, legacyListeners: false);
        await server.StartGatewayAsync(node.Registrar);
        Assert.True(node.Gateway.HasService("peer-speedtest"));
        Assert.Equal(0, server.ListeningCount);

        var peer = new ServicePeerInfo { Port = SpeedProtocol.DefaultPort, GatewayPort = port };
        Assert.Equal(port, PortGatewayClient.ResolvePort(peer, SpeedProtocol.DefaultPort));

        await using var client = new SpeedTestClient(node.Address,
            PortGatewayClient.ResolvePort(peer, SpeedProtocol.DefaultPort),
            IPAddress.Parse("127.0.0.2"),
            PortGatewayClient.ResolveService(peer, "peer-speedtest"));
        await client.RequestSessionAsync("peer-b", CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal("127.0.0.2", seen!.RemoteIp.ToString());
        Assert.Equal("127.0.0.2", server.CurrentSession!.RemoteIp.ToString());

        var ping = await client.PingAsync(3, 20, CancellationToken.None);
        Assert.Equal(3, ping.Received);

        // 多条数据连接都要带前导并通过会话 IP 校验
        var up = await client.UploadAsync(2, 1_000, null, CancellationToken.None);
        Assert.True(up.TotalBytes > 0);
        var down = await client.DownloadAsync(2, 1_000, null, CancellationToken.None);
        Assert.True(down.TotalBytes > 0);
    }
}
