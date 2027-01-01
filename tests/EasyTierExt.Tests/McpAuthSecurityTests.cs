using McpShare.Http;
using McpShare.Model;
using McpShare.Net;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>MCP 共享的无感鉴权与 HTTP 请求守卫（自动派生 X-EtMcp-Key、拒 Origin、防 DNS Rebinding）测试。</summary>
public class McpAuthSecurityTests
{
    private static HttpHead Head(params (string Key, string Value)[] headers)
    {
        var head = new HttpHead { Method = "POST", Target = "/mcp" };
        foreach (var (k, v) in headers) head.Set(k, v);
        return head;
    }

    [Theory]
    [InlineData("127.0.0.1:65001", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.10.10.2:65002", true)]
    [InlineData("localhost:65001", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("[::1]:65001", true)]
    [InlineData("evil.example:65001", false)]
    [InlineData("rebind.attacker.io", false)]
    [InlineData("localhost.evil.com:65001", false)]
    [InlineData("", false)]
    public void HttpRequestGuard_IsAllowedHost_AllowsOnlyIpAndLocalhost(string host, bool expected) =>
        Assert.Equal(expected, HttpRequestGuard.IsAllowedHost(host));

    [Fact]
    public void HttpRequestGuard_Validate_BlocksOriginAndDomainHost_AllowsNormalMcp()
    {
        Assert.True(HttpRequestGuard.Validate(Head(("Host", "127.0.0.1:65001"))).Allowed);
        Assert.True(HttpRequestGuard.Validate(Head(("Host", "10.10.10.2:65002"))).Allowed);

        var withOrigin = HttpRequestGuard.Validate(Head(("Host", "127.0.0.1:65001"), ("Origin", "https://evil.example")));
        Assert.False(withOrigin.Allowed);
        Assert.Equal(403, withOrigin.Status);

        var withBadHost = HttpRequestGuard.Validate(Head(("Host", "rebind.evil.example:65001")));
        Assert.False(withBadHost.Allowed);
        Assert.Equal(403, withBadHost.Status);
    }

    [Fact]
    public void CatalogProtocol_DerivePeerKey_IsDeterministicAndIsolatedPerPeer()
    {
        string secret1 = PairedDevice.NewKey();
        string secret2 = PairedDevice.NewKey();

        string k1a = CatalogProtocol.DerivePeerKey(secret1, "peer-a");
        string k1aAgain = CatalogProtocol.DerivePeerKey(secret1, "peer-a");
        string k1b = CatalogProtocol.DerivePeerKey(secret1, "peer-b");
        string k2a = CatalogProtocol.DerivePeerKey(secret2, "peer-a");

        Assert.True(PairedDevice.IsValidKey(k1a));
        Assert.Equal(k1a, k1aAgain);
        Assert.NotEqual(k1a, k1b);
        Assert.NotEqual(k1a, k2a);
    }
}
