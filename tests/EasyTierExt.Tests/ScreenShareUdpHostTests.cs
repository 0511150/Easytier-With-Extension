using System.Net;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>观看端握手里告诉共享端的本机地址（TCP 经代理转发时共享端按它发送画面）。</summary>
public class ScreenShareUdpHostTests
{
    [Fact]
    public void PrefersHostGivenAddress_FallsBackToTcpLocalAddress()
    {
        Assert.Equal("10.10.10.100", ScreenShareClient.ResolveUdpHost("10.10.10.100", IPAddress.Parse("10.10.10.7")));
        // 宿主没给出组网地址（例如节点来自局域网发现、网络 ID 对不上）：用 TCP 连接的本机地址
        Assert.Equal("10.10.10.100", ScreenShareClient.ResolveUdpHost(null, IPAddress.Parse("10.10.10.100")));
        Assert.Equal("10.10.10.100", ScreenShareClient.ResolveUdpHost("", IPAddress.Parse("::ffff:10.10.10.100")));
        Assert.Equal("10.10.10.100", ScreenShareClient.ResolveUdpHost("0.0.0.0", IPAddress.Parse("10.10.10.100")));
        Assert.Equal("127.0.0.1", ScreenShareClient.ResolveUdpHost("127.0.0.1", IPAddress.Loopback));   // 宿主明确给出的地址原样使用
        Assert.Null(ScreenShareClient.ResolveUdpHost(null, IPAddress.Loopback));
        Assert.Null(ScreenShareClient.ResolveUdpHost(null, null));
    }
}
