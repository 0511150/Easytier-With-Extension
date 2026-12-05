using System.Net;
using System.Net.Sockets;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.PluginKit;

namespace EasyTierExt.Tests;

/// <summary>
/// 网关测试工具：在回环地址上起一个宿主网关（127.0.0.1、127.0.0.2… 模拟不同节点），插件侧用 <see cref="Registrar"/> 直接登记。
/// </summary>
public sealed class GatewayTestNode : IAsyncDisposable
{
    public GatewayTestNode(string ip, int port, string pluginId = "test-plugin")
    {
        Address = IPAddress.Parse(ip);
        Networks = [new HostNetworkStatus { NetworkId = "n1", NetworkName = "lan", Running = true, Ipv4 = ip, Hostname = "node-" + ip }];
        Gateway = new PortGateway(() => Networks, port);
        Gateway.Start();
        Gateway.Sync();
        Registrar = new DirectRegistrar(Gateway, pluginId);
    }

    public IPAddress Address { get; }
    public List<HostNetworkStatus> Networks { get; }
    public PortGateway Gateway { get; }
    public DirectRegistrar Registrar { get; }
    public IPEndPoint GatewayEndPoint => new(Address, Gateway.Port);

    /// <summary>取一个当前在 127.0.0.1 与 127.0.0.2 上 TCP / UDP 都空闲的端口。</summary>
    public static int FreePort()
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            try
            {
                foreach (var ip in new[] { "127.0.0.1", "127.0.0.2", "127.0.0.3" })
                {
                    using var t = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    t.Bind(new IPEndPoint(IPAddress.Parse(ip), port));
                    using var u = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    u.Bind(new IPEndPoint(IPAddress.Parse(ip), port));
                }
                return port;
            }
            catch (SocketException)
            {
            }
        }
        throw new InvalidOperationException("找不到空闲端口");
    }

    public ValueTask DisposeAsync() => Gateway.DisposeAsync();

    /// <summary>插件侧登记：直接调用宿主网关（代替经管道的 gateway.register）。</summary>
    public sealed class DirectRegistrar(PortGateway gateway, string pluginId) : IGatewayRegistrar
    {
        public Task<GatewayRegisterResult> RegisterGatewayAsync(string service, int tcpPort, int udpPort) =>
            Task.FromResult(gateway.Register(pluginId, new GatewayRegisterParams { Service = service, TcpPort = tcpPort, UdpPort = udpPort }));

        public Task UnregisterGatewayAsync(string service, string? kind = null)
        {
            gateway.Unregister(pluginId, service, kind);
            return Task.CompletedTask;
        }
    }
}
