using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>普通设置的 Peer 地址：协议单独选择、不写端口用默认端口、wss 同时连 443、显示时还原为简写。</summary>
public class PeerAddressesTests
{
    [Theory]
    [InlineData("tcp", 11010)]
    [InlineData("udp", 11010)]
    [InlineData("ws", 11011)]
    [InlineData("wg", 11011)]
    [InlineData("wss", 11012)]
    [InlineData("quic", 11012)]
    [InlineData("faketcp", 11013)]
    public void DefaultPorts_MatchCoreListeners(string scheme, int port) =>
        Assert.Equal(port, PeerAddresses.DefaultPort(scheme));

    [Fact]
    public void WebSocketPathsAreCaseSensitiveAndWssKeepsCdnFallback()
    {
        var (scheme, entries) = PeerAddresses.Compact(["wss://host:11012/Alpha", "wss://host:11012/alpha"]);
        Assert.Equal(["wss://host:11012/Alpha", "wss://host:443/Alpha", "wss://host:11012/alpha", "wss://host:443/alpha"],
            PeerAddresses.Expand(scheme, entries));
    }

    [Fact]
    public void Expand_FillsDefaultPorts_AndWssAlsoUses443()
    {
        Assert.Equal(["tcp://a.example.com:11010", "tcp://b:12345"], PeerAddresses.Expand("tcp", ["a.example.com", "b:12345"]));
        Assert.Equal(["quic://1.2.3.4:11012"], PeerAddresses.Expand("quic", ["1.2.3.4"]));
        Assert.Equal(["wss://h:11012", "wss://h:443"], PeerAddresses.Expand("wss", ["h"]));
        // 写了端口就只用这个端口
        Assert.Equal(["wss://h:8443"], PeerAddresses.Expand("wss", ["h:8443"]));
        // 写了协议的条目按自己的协议，不写端口同样补默认端口
        Assert.Equal(["udp://x:11010", "tcp://y:5"], PeerAddresses.Expand("tcp", ["udp://x", "tcp://y:5"]));
        // IPv6 与去重
        Assert.Equal(["tcp://[::1]:11010", "tcp://[::1]:7"], PeerAddresses.Expand("tcp", ["[::1]", "[::1]:7", "[::1]"]));
        Assert.Empty(PeerAddresses.Expand("tcp", ["", "  "]));
    }

    [Fact]
    public void Compact_ShowsHostsForChosenProtocol_AndRoundTrips()
    {
        var (s1, e1) = PeerAddresses.Compact([NetworkProfile.DefaultPeer]);
        Assert.Equal("tcp", s1);
        Assert.Equal(["public.easytier.top"], e1);

        var (s2, e2) = PeerAddresses.Compact(["wss://h:11012", "wss://h:443", "wss://k:8443", "udp://u:11010"]);
        Assert.Equal("wss", s2);
        Assert.Equal(["h", "k:8443", "udp://u:11010"], e2);
        Assert.Equal(["wss://h:11012", "wss://h:443", "wss://k:8443", "udp://u:11010"], PeerAddresses.Expand(s2, e2));

        // 没有 Peer：协议 TCP
        var (s3, e3) = PeerAddresses.Compact([]);
        Assert.Equal("tcp", s3);
        Assert.Empty(e3);
    }
}
