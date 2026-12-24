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
    public void Expand_FillsDefaultPorts_AndWsWssAlsoUse443()
    {
        Assert.Equal(["tcp://a.example.com:11010", "tcp://b:12345"], PeerAddresses.Expand("tcp", ["a.example.com", "b:12345"]));
        Assert.Equal(["quic://1.2.3.4:11012"], PeerAddresses.Expand("quic", ["1.2.3.4"]));
        Assert.Equal(["ws://h:11011", "ws://h:443"], PeerAddresses.Expand("ws", ["h"]));
        Assert.Equal(["wss://h:11012", "wss://h:443"], PeerAddresses.Expand("wss", ["h"]));
        // 写了端口就只用这个端口
        Assert.Equal(["ws://h:8080"], PeerAddresses.Expand("ws", ["h:8080"]));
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

        var (sWs, eWs) = PeerAddresses.Compact(["ws://h:11011", "ws://h:443", "ws://k:8080"]);
        Assert.Equal("ws", sWs);
        Assert.Equal(["h", "k:8080"], eWs);
        Assert.Equal(["ws://h:11011", "ws://h:443", "ws://k:8080"], PeerAddresses.Expand(sWs, eWs));

        // 没有 Peer：协议 TCP
        var (s3, e3) = PeerAddresses.Compact([]);
        Assert.Equal("tcp", s3);
        Assert.Empty(e3);
    }

    [Fact]
    public void SplitRows_AndExpandRows_PreserveMultipleSchemesAndWsWssFallback()
    {
        var rows = PeerAddresses.SplitRows(["tcp://a.com:11010", "ws://w.com:11011", "ws://w.com:443", "wss://h:11012", "wss://h:443", "udp://b.com:12345"]);
        Assert.Equal([("tcp", "a.com"), ("ws", "w.com"), ("wss", "h"), ("udp", "b.com:12345")], rows);
        Assert.Equal(["tcp://a.com:11010", "ws://w.com:11011", "ws://w.com:443", "wss://h:11012", "wss://h:443", "udp://b.com:12345"], PeerAddresses.ExpandRows(rows));
        Assert.Empty(PeerAddresses.SplitRows([]));
    }

    [Theory]
    [InlineData("tcp", "", "tcp://0.0.0.0:11010")]
    [InlineData("udp", "", "udp://0.0.0.0:11010")]
    [InlineData("ws", "", "ws://0.0.0.0:11011")]
    [InlineData("wg", "", "wg://0.0.0.0:11011")]
    [InlineData("wss", "", "wss://0.0.0.0:11012")]
    [InlineData("quic", "", "quic://0.0.0.0:11012")]
    [InlineData("faketcp", "", "faketcp://0.0.0.0:11013")]
    [InlineData("tcp", "23456", "tcp://0.0.0.0:23456")]
    [InlineData("quic", "[::]:12000", "quic://[::]:12000")]
    [InlineData("udp", "127.0.0.1:19999", "udp://127.0.0.1:19999")]
    public void ListenerAddresses_FormatRow_ExpandsDefaultAndFixedPorts(string scheme, string input, string expected) =>
        Assert.Equal(expected, ListenerAddresses.FormatRow(scheme, input));

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("http://0.0.0.0:80")]
    public void ListenerAddresses_FormatRow_RejectsInvalidInput(string input) =>
        Assert.Null(ListenerAddresses.FormatRow("tcp", input));

    [Fact]
    public void ListenerAddresses_ParseRows_AndNextSuggestedScheme_RoundTrip()
    {
        var parsed = ListenerAddresses.ParseRows(["tcp://0.0.0.0:11010", "udp://0.0.0.0:23456", "quic://[::]:12000"]);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(("tcp", ""), (parsed[0].Scheme, parsed[0].PortText));
        Assert.Equal(("udp", "23456"), (parsed[1].Scheme, parsed[1].PortText));
        Assert.Equal(("quic", "[::]:12000"), (parsed[2].Scheme, parsed[2].PortText));

        var formatted = parsed.Select(r => ListenerAddresses.FormatRow(r.Scheme, r.PortText)).ToList();
        Assert.Equal(["tcp://0.0.0.0:11010", "udp://0.0.0.0:23456", "quic://[::]:12000"], formatted);

        Assert.Equal("tcp", ListenerAddresses.NextSuggestedScheme([]));
        Assert.Equal("udp", ListenerAddresses.NextSuggestedScheme(["tcp"]));
        Assert.Equal("quic", ListenerAddresses.NextSuggestedScheme(["tcp", "udp"]));
    }
}
