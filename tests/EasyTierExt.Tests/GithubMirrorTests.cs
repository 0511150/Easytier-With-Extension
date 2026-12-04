using System.Net;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>GitHub 加速前缀：每次请求都先试加速，临时错误重试一次，仍失败则本次直连，下次照样先试加速。</summary>
public class GithubMirrorTests
{
    private const string Raw = "https://github.com/o/r/releases/download/v1/a.zip";
    private const string Prefix = "https://mirror.example/";

    [Fact]
    public async Task EveryRequest_TriesMirrorFirst_EvenAfterAFailure()
    {
        MarketplaceService.MirrorRetryDelay = TimeSpan.Zero;
        var calls = new List<string>();
        bool mirrorDown = true;
        Task<string> Request(string url)
        {
            calls.Add(url);
            if (url.StartsWith(Prefix, StringComparison.Ordinal) && mirrorDown) throw new HttpRequestException("timeout", null, HttpStatusCode.GatewayTimeout);
            return Task.FromResult(url);
        }

        // 加速前缀两次临时错误：本次直连
        Assert.Equal(Raw, await MarketplaceService.WithMirrorAsync(Raw, Prefix, Request));
        Assert.Equal([Prefix + Raw, Prefix + Raw, Raw], calls);

        // 下一次请求照样先试加速前缀
        calls.Clear();
        mirrorDown = false;
        Assert.Equal(Prefix + Raw, await MarketplaceService.WithMirrorAsync(Raw, Prefix, Request));
        Assert.Equal([Prefix + Raw], calls);
    }

    [Fact]
    public async Task NonTransientMirrorError_GoesDirectWithoutRetry_AndNonGithubIsDirect()
    {
        MarketplaceService.MirrorRetryDelay = TimeSpan.Zero;
        var calls = new List<string>();
        Task<int> Request(string url)
        {
            calls.Add(url);
            if (url.StartsWith(Prefix, StringComparison.Ordinal)) throw new HttpRequestException("nf", null, HttpStatusCode.NotFound);
            return Task.FromResult(1);
        }
        await MarketplaceService.WithMirrorAsync(Raw, Prefix, Request);
        Assert.Equal([Prefix + Raw, Raw], calls);

        calls.Clear();
        await MarketplaceService.WithMirrorAsync("https://0511150.github.io/reg/registry.json", Prefix, Request);
        Assert.Equal(["https://0511150.github.io/reg/registry.json"], calls);
    }
}
