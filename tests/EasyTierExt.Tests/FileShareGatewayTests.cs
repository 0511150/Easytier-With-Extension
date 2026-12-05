using System.Net;
using EasyTierExt.PluginKit;
using FileSharePlugin.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>文件分享经统一端口网关：两个模拟节点（127.0.0.1 / 127.0.0.2），客户端连网关并发前导，服务端看到真实对端地址。</summary>
public sealed class FileShareGatewayTests : IAsyncLifetime
{
    private const string Sharer = "5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a";
    private const string Receiver = "b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0";

    private DirectoryInfo _root = null!;

    public Task InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("fs-gw-");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { _root.Delete(true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ListAndDownload_ViaGateway_ServerSeesRealRemoteAddress()
    {
        int port = GatewayTestNode.FreePort();
        await using var nodeA = new GatewayTestNode("127.0.0.1", port, "file-share");
        await using var nodeB = new GatewayTestNode("127.0.0.2", port, "file-share");

        var store = new ShareStore(Path.Combine(_root.FullName, "shares.json"));
        await using var hasher = new ShareHasher(store);
        store.Changed += hasher.Kick;
        // 服务端不在任何虚拟 IP 上监听旧端口，只走网关
        await using var server = new FileShareServer(store, port: 0) { LegacyEnabled = false };
        await server.StartGatewayAsync(nodeA.Registrar);
        server.SetBindAddresses([IPAddress.Loopback]);
        Assert.Equal(0, server.ListeningCount);
        Assert.True(nodeA.Gateway.HasService(FileShareServer.GatewayService));

        var data = new byte[600_000];
        new Random(3).NextBytes(data);
        var src = Path.Combine(_root.FullName, "a.bin");
        File.WriteAllBytes(src, data);
        store.Add([src], true, []);

        // 对端信息：节点 A 支持网关（GatewayPort > 0），客户端从节点 B 的虚拟 IP 发起
        var peer = new EasyTierExt.Contracts.Models.ServicePeerInfo { Port = 39730, GatewayPort = nodeA.Gateway.Port };
        var addr = new List<PeerAddress>
        {
            new(nodeA.Address, PortGatewayClient.ResolvePort(peer, FileShareProtocol.DefaultPort), nodeB.Address,
                PortGatewayClient.ResolveService(peer, FileShareServer.GatewayService))
        };
        Assert.Equal(port, addr[0].Port);
        Assert.Equal("file-share", addr[0].Service);

        List<RemoteFileInfo> files;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            files = await FileShareClient.ListAsync(addr, Receiver, "peer", CancellationToken.None);
            if (files.All(f => f.Sha256 is not null)) break;
            Assert.True(DateTime.UtcNow < deadline, "分享端未在 20 秒内算完校验值");
            await Task.Delay(20);
        }
        var file = Assert.Single(files);

        var path = await FileShareClient.DownloadAsync(addr, Receiver, "peer-recv", Sharer, file,
            Path.Combine(_root.FullName, "dl"), null, CancellationToken.None);
        Assert.Equal(data, File.ReadAllBytes(path));

        // 服务端看到的是节点 B 的虚拟 IP，而不是回环连接的 127.0.0.1（节点 A 自身地址）
        Assert.Equal(nodeB.Address, server.LastRemoteEndPoint?.Address);
    }

    [Fact]
    public void ResolvePeer_WithoutGateway_UsesLegacyPortAndNoService()
    {
        var peer = new EasyTierExt.Contracts.Models.ServicePeerInfo { Port = 0, GatewayPort = 0 };
        Assert.Equal(FileShareProtocol.DefaultPort, PortGatewayClient.ResolvePort(peer, FileShareProtocol.DefaultPort));
        Assert.Null(PortGatewayClient.ResolveService(peer, FileShareServer.GatewayService));
    }
}
