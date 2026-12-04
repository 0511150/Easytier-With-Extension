using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using McpShare.Auth;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>MCP 共享的登录：MCP OAuth（假的授权服务器 + 受保护的 MCP，全部在 127.0.0.1）与命令行工具登录状态判断。</summary>
public sealed class McpShareLoginTests
{
    [Fact]
    public async Task OAuth_Login_Refresh_And_ProbeWithToken()
    {
        await using var server = new FakeOAuthMcp();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 未登录：读取工具得到 401
        var denied = await McpClient.ProbeHttpAsync(server.McpUrl, null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token);
        Assert.False(denied.Ok);
        Assert.Contains("401", denied.Error);

        // 登录：“浏览器”打开授权地址并跟随重定向回到本机回调
        string? opened = null;
        var token = await McpOAuth.LoginAsync(server.McpUrl, url =>
        {
            opened = url;
            _ = Task.Run(async () =>
            {
                using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseProxy = false });
                await browser.GetStringAsync(url);
            });
        }, TimeSpan.FromSeconds(20), cts.Token);

        Assert.NotNull(opened);
        var q = McpOAuth.ParseQuery(new Uri(opened!).PathAndQuery);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal(McpOAuth.KeyOf(server.McpUrl), q["resource"]);
        Assert.Equal("mcp:tools", q["scope"]);
        Assert.Equal("at-1", token.AccessToken);
        Assert.Equal("cid-1", token.ClientId);
        Assert.True(server.PkceVerified);
        Assert.True(token.Expiring); // 假服务器只给 30 秒有效期

        // 刷新
        var fresh = await McpOAuth.RefreshAsync(token, cts.Token);
        Assert.Equal("at-2", fresh.AccessToken);
        Assert.Equal("rt-1", fresh.RefreshToken); // 服务器没有轮换时沿用旧的 refresh_token
        Assert.Equal(token.TokenEndpoint, fresh.TokenEndpoint);

        // 带令牌读取工具
        var ok = await McpClient.ProbeHttpAsync(server.McpUrl, new Dictionary<string, string> { ["Authorization"] = fresh.Authorization },
            McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(ok.Ok, ok.Error);
        Assert.Equal("secret_tool", Assert.Single(ok.Tools).Name);
    }

    [Fact]
    public async Task OAuth_UserDenies_ReportsCancelled()
    {
        await using var server = new FakeOAuthMcp { Deny = true };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => McpOAuth.LoginAsync(server.McpUrl, url => _ = Task.Run(async () =>
        {
            using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
            await browser.GetStringAsync(url);
        }), TimeSpan.FromSeconds(20), cts.Token));
        Assert.Contains("取消", ex.Message);
    }

    [Theory]
    [InlineData("Bearer resource_metadata=\"https://a.example/.well-known/oauth-protected-resource\", scope=\"x y\"", "resource_metadata", "https://a.example/.well-known/oauth-protected-resource")]
    [InlineData("realm=\"mcp\", scope=\"x y\"", "scope", "x y")]
    [InlineData("resource_metadata=https://b.example/m", "resource_metadata", "https://b.example/m")]
    public void WwwAuthenticate_Param(string header, string name, string expected) => Assert.Equal(expected, McpOAuth.Param(header, name));

    [Theory]
    [InlineData("https://MCP.Example.com/mcp/?x=1", "https://mcp.example.com/mcp")]
    [InlineData("http://127.0.0.1:8080/mcp", "http://127.0.0.1:8080/mcp")]
    public void TokenKey_Normalizes(string url, string key) => Assert.Equal(key, McpOAuth.KeyOf(url));

    [Theory]
    [InlineData(0, "Logged in to github.com account octo (keyring)", false, true)]
    [InlineData(1, "You are not logged into any GitHub hosts. To log in, run: gh auth login", false, false)]
    [InlineData(0, "You are not authenticated. Please run `wrangler login`.", false, false)]
    [InlineData(0, "", true, false)] // gcloud 没有活动账号
    [InlineData(0, "user@example.com", false, true)]
    public void CliLogin_StatusHeuristics(int exit, string output, bool missingOutput, bool expected) =>
        Assert.Equal(expected, CliLogin.IsLoggedIn(exit, output, missingOutput));

    [Fact]
    public void CliLogin_KnownTools()
    {
        Assert.Equal(["auth", "login"], CliLogin.For("gh")!.Login);
        Assert.Equal(["login"], CliLogin.For("wrangler")!.Login);
        Assert.Equal(["auth", "login"], CliLogin.For("cf")!.Login);
        Assert.Null(CliLogin.For("git"));
        Assert.Null(CliLogin.For("docker")!.Status);
    }

    /// <summary>
    /// 假的 MCP + 授权服务器：/mcp 没有令牌时 401（带 resource_metadata），受保护资源元数据、授权服务器元数据、
    /// 动态注册、授权（直接 302 回调）、令牌（校验 PKCE，30 秒有效期，支持 refresh_token）。
    /// </summary>
    private sealed class FakeOAuthMcp : IAsyncDisposable
    {
        private readonly TcpListenerSet _listener;
        private string? _challenge;

        public FakeOAuthMcp()
        {
            _listener = new TcpListenerSet(0, HandleAsync);
            _listener.SetAddresses([IPAddress.Loopback]);
            Assert.True(_listener.Port > 0, _listener.LastError);
        }

        public bool Deny { get; init; }
        public bool PkceVerified { get; private set; }
        private string Origin => $"http://127.0.0.1:{_listener.Port}";
        public string McpUrl => Origin + "/mcp";

        private async Task HandleAsync(TcpClient client, CancellationToken ct)
        {
            var stream = client.GetStream();
            var reader = new HttpReader(stream);
            while (await reader.ReadHeadAsync(ct) is { } head)
            {
                var body = Encoding.UTF8.GetString(await HttpBody.ReadAllAsync(reader, head, 1 << 20, ct, head.Method));
                string path = head.Target.Split('?')[0];
                switch (head.Method, path)
                {
                    case ("POST", "/mcp"):
                        await McpAsync(stream, head, body, ct);
                        break;
                    case ("GET", "/.well-known/oauth-protected-resource/mcp"):
                        await Json(stream, new JsonObject { ["resource"] = McpUrl, ["authorization_servers"] = new JsonArray(Origin), ["scopes_supported"] = new JsonArray("mcp:tools") }, ct);
                        break;
                    case ("GET", "/.well-known/oauth-authorization-server"):
                        await Json(stream, new JsonObject
                        {
                            ["issuer"] = Origin, ["authorization_endpoint"] = Origin + "/authorize", ["token_endpoint"] = Origin + "/token",
                            ["registration_endpoint"] = Origin + "/register", ["code_challenge_methods_supported"] = new JsonArray("S256")
                        }, ct);
                        break;
                    case ("POST", "/register"):
                        Assert.Contains("127.0.0.1", body);
                        await Json(stream, new JsonObject { ["client_id"] = "cid-1" }, ct, 201);
                        break;
                    case ("GET", "/authorize"):
                    {
                        var q = McpOAuth.ParseQuery(head.Target);
                        _challenge = q["code_challenge"];
                        string location = q["redirect_uri"] + (Deny ? "?error=access_denied" : "?code=code-1") + "&state=" + Uri.EscapeDataString(q["state"]);
                        await HttpResponses.WriteAsync(stream, 302, null, ReadOnlyMemory<byte>.Empty, ct, [new("Location", location)]);
                        break;
                    }
                    case ("POST", "/token"):
                    {
                        var f = McpOAuth.ParseQuery("?" + body);
                        if (f["grant_type"] == "authorization_code")
                        {
                            string expected = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(f["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                            PkceVerified = expected == _challenge && f["code"] == "code-1" && f["client_id"] == "cid-1";
                            await Json(stream, new JsonObject { ["access_token"] = "at-1", ["refresh_token"] = "rt-1", ["expires_in"] = 30, ["token_type"] = "Bearer" }, ct);
                        }
                        else if (f["grant_type"] == "refresh_token" && f["refresh_token"] == "rt-1")
                        {
                            await Json(stream, new JsonObject { ["access_token"] = "at-2", ["expires_in"] = 3600, ["token_type"] = "Bearer" }, ct);
                        }
                        else
                        {
                            await Json(stream, new JsonObject { ["error"] = "invalid_grant" }, ct, 400);
                        }
                        break;
                    }
                    default:
                        await HttpResponses.WriteErrorAsync(stream, 404, "not found", ct);
                        break;
                }
            }
        }

        private async Task McpAsync(NetworkStream stream, HttpHead head, string body, CancellationToken ct)
        {
            if (head.Get("Authorization") is not ("Bearer at-1" or "Bearer at-2"))
            {
                await HttpResponses.WriteAsync(stream, 401, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"unauthorized\"}"), ct,
                    [new("WWW-Authenticate", $"Bearer resource_metadata=\"{Origin}/.well-known/oauth-protected-resource/mcp\", scope=\"mcp:tools\"")]);
                return;
            }
            var msg = JsonNode.Parse(body)!.AsObject();
            string method = msg["method"]!.GetValue<string>();
            if (msg["id"] is null)
            {
                await HttpResponses.WriteAsync(stream, 202, null, ReadOnlyMemory<byte>.Empty, ct);
                return;
            }
            JsonNode result = method switch
            {
                "initialize" => new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" } },
                "tools/list" => new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "secret_tool", ["inputSchema"] = new JsonObject { ["type"] = "object" } }) },
                _ => new JsonObject()
            };
            await Json(stream, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = msg["id"]!.DeepClone(), ["result"] = result }, ct);
        }

        private static Task Json(Stream stream, JsonNode node, CancellationToken ct, int status = 200) =>
            HttpResponses.WriteJsonAsync(stream, status, node.ToJsonString(), ct);

        public ValueTask DisposeAsync() => _listener.DisposeAsync();
    }
}
