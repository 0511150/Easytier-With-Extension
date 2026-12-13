using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpShare.Apps;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class McpShareAntigravityGatewayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mcpshare-agy-gw-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Gateway_ServerDiscover_Initialize_PrefixProxy_And_HotReloadListChanged()
    {
        await using var backendA = StartMockMcpBackend("echo", "Echo from A");
        await using var backendB = StartMockMcpBackend("ping", "Ping from B");
        await using var gateway = new AntigravityMcpGateway();

        Assert.True(gateway.EnsureStarted());
        Assert.True(gateway.Listening);
        Assert.StartsWith("http://127.0.0.1:", gateway.Url, StringComparison.Ordinal);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };

        // 1. Antigravity 2.0+ 在 initialize 之前发不带 session 的 server/discover，返回 -32601 而不是 400
        using (var discoverReq = new HttpRequestMessage(HttpMethod.Post, gateway.Url)
        {
            Content = new StringContent(JsonRpc.Request(1, "server/discover").ToJsonString(), Encoding.UTF8, "application/json")
        })
        {
            discoverReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var discoverResp = await http.SendAsync(discoverReq);
            Assert.Equal(HttpStatusCode.OK, discoverResp.StatusCode);
            var discoverJson = (JsonObject)JsonNode.Parse(await discoverResp.Content.ReadAsStringAsync())!;
            Assert.Equal(1, (int)discoverJson["id"]!);
            Assert.Equal(JsonRpc.MethodNotFound, (int)discoverJson["error"]!["code"]!);
        }

        // 2. initialize 声明 capabilities.tools.listChanged = true
        var (sessionId, initResult) = await PostJsonRpcAsync(http, gateway.Url, null, 2, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "antigravity-client", ["version"] = "v1.0.0" }
        });
        Assert.False(string.IsNullOrEmpty(sessionId));
        Assert.True((bool)initResult["capabilities"]!["tools"]!["listChanged"]!);

        // 3. 建立 GET /mcp SSE 通道
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, gateway.Url);
        sseReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        sseReq.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, sessionId);
        using var sseResp = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);
        await using var sseStream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
        using var sseReader = new StreamReader(sseStream, Encoding.UTF8);

        var sseEvents = Channel.CreateUnbounded<JsonObject>();
        var ssePump = Task.Run(async () =>
        {
            try
            {
                await foreach (var ev in SseParser.ReadAsync(sseReader, sseCts.Token))
                {
                    if (ev.Event == "message" && JsonNode.Parse(ev.Data) is JsonObject obj)
                        sseEvents.Writer.TryWrite(obj);
                }
            }
            catch
            {
            }
        });

        // 初始无后端 -> tools/list 为空
        var (_, emptyList) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 3, "tools/list", new JsonObject());
        Assert.Empty((JsonArray)emptyList["tools"]!);

        // 4. 动态添加后端 A -> 收到无 id 的 notifications/tools/list_changed
        gateway.UpsertBackend("svc-a", McpDefinition.ForUrl(backendA.Url));
        var notif1 = await sseEvents.Reader.ReadAsync(sseCts.Token);
        Assert.Equal("notifications/tools/list_changed", JsonRpc.Method(notif1));
        Assert.False(JsonRpc.HasId(notif1));

        // 重新拉取 tools/list -> 工具带服务器前缀
        var (_, listA) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 4, "tools/list", new JsonObject());
        var toolsA = ((JsonArray)listA["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList();
        Assert.Equal(["svc-a__echo"], toolsA);

        // tools/call 代理到后端 A
        var (_, callA) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 5, "tools/call", new JsonObject
        {
            ["name"] = "svc-a__echo",
            ["arguments"] = new JsonObject { ["text"] = "hello-agy" }
        });
        var textA = JsonRpc.GetString(callA["content"]?[0], "text");
        Assert.Contains("echo:hello-agy", textA);

        // 5. 动态添加后端 B -> 再次推送 list_changed，两后端工具均可用且不冲突
        gateway.UpsertBackend("svc-b", McpDefinition.ForUrl(backendB.Url));
        var notif2 = await sseEvents.Reader.ReadAsync(sseCts.Token);
        Assert.Equal("notifications/tools/list_changed", JsonRpc.Method(notif2));

        var (_, listAB) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 6, "tools/list", new JsonObject());
        var toolsAB = ((JsonArray)listAB["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList();
        Assert.Equal(["svc-a__echo", "svc-b__ping"], toolsAB);

        // 6. 动态移除后端 A -> 再次推送 list_changed，仅剩后端 B 工具
        Assert.True(gateway.RemoveBackend("svc-a"));
        var notif3 = await sseEvents.Reader.ReadAsync(sseCts.Token);
        Assert.Equal("notifications/tools/list_changed", JsonRpc.Method(notif3));

        var (_, listB) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 7, "tools/list", new JsonObject());
        var toolsB = ((JsonArray)listB["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList();
        Assert.Equal(["svc-b__ping"], toolsB);

        sseCts.Cancel();
        try { await ssePump; } catch { }
    }

    [Fact]
    public void AntigravityAdapter_EnsureGatewayRegistered_UsesCliWhenAvailable_AndFallsBack()
    {
        var env = new AppEnvironment(Path.Combine(_root, "home"), Path.Combine(_root, "appdata"), Path.Combine(_root, "xdg"), null);
        Directory.CreateDirectory(Path.Combine(env.Home, ".gemini", "config"));
        var adapter = (AntigravityAdapter)AppAdapters.CreateAll(env).Single(a => a.Id == "antigravity");

        // 1. CLI 成功写入配置时不再重复写盘
        int cliCalls = 0;
        bool ok = adapter.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, "http://127.0.0.1:19870/mcp", (name, url) =>
        {
            cliCalls++;
            adapter.Upsert(name, McpDefinition.ForUrl(url));
            return true;
        });
        Assert.True(ok);
        Assert.Equal(1, cliCalls);

        // 2. 已指向相同 URL 时幂等跳过，不再调用 CLI
        adapter.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, "http://127.0.0.1:19870/mcp", (_, _) =>
        {
            cliCalls++;
            return true;
        });
        Assert.Equal(1, cliCalls);

        // 3. CLI 不可用（返回 false）时回退直接写配置文件更新 URL
        adapter.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, "http://127.0.0.1:19871/mcp", (_, _) => false);
        var entry = Assert.Single(adapter.Read(), e => e.Name == AntigravityMcpGateway.ServerName);
        Assert.Equal("http://127.0.0.1:19871/mcp", entry.Definition.Url);
    }

    private static async Task<(string? SessionId, JsonObject Result)> PostJsonRpcAsync(
        HttpClient http, string url, string? sessionId, int id, string method, JsonObject @params)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonRpc.Request(id, method, @params).ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (sessionId is not null) req.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, sessionId);
        using var resp = await http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        string? sid = resp.Headers.TryGetValues(StreamableHttpServer.SessionHeader, out var vals) ? vals.FirstOrDefault() : sessionId;
        var root = (JsonObject)JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert.Null(root["error"]);
        return (sid, (JsonObject)root["result"]!);
    }

    private static MockBackendHost StartMockMcpBackend(string toolName, string description)
    {
        var server = new StreamableHttpServer(
            new MockBackend(toolName, description),
            "/mcp",
            (_, _, _) => Task.FromResult((AccessDecision.Allow, new McpCaller("local", "test", "127.0.0.1"))));
        int port = 20100;
        while (!McpShare.Net.Gateway.IsPortFree(port)) port++;
        var listener = new TcpListenerSet(port, server.HandleAsync);
        listener.SetAddresses([IPAddress.Loopback]);
        return new MockBackendHost($"http://127.0.0.1:{port}/mcp", listener, server);
    }

    private sealed class MockBackendHost(string url, TcpListenerSet listener, StreamableHttpServer server) : IAsyncDisposable
    {
        public string Url { get; } = url;

        public async ValueTask DisposeAsync()
        {
            await listener.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private sealed class MockBackend(string toolName, string description) : IMcpBackend
    {
        public Task<IMcpSession> StartSessionAsync(McpCaller caller, CancellationToken ct) =>
            Task.FromResult<IMcpSession>(new MockSession(toolName, description));
    }

    private sealed class MockSession(string toolName, string description) : IMcpSession
    {
        private readonly Channel<JsonNode> _output = Channel.CreateUnbounded<JsonNode>();
        public ChannelReader<JsonNode> Output => _output.Reader;
        public string? ExitReason => null;

        public Task SendAsync(JsonNode message, CancellationToken ct)
        {
            if (!JsonRpc.IsRequest(message)) return Task.CompletedTask;
            var id = message["id"];
            var method = JsonRpc.Method(message);
            JsonObject resp = method switch
            {
                "initialize" => JsonRpc.Result(id, new JsonObject
                {
                    ["protocolVersion"] = JsonRpc.ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "mock-" + toolName, ["version"] = "1.0.0" }
                }),
                "tools/list" => JsonRpc.Result(id, new JsonObject
                {
                    ["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = toolName,
                            ["description"] = description,
                            ["inputSchema"] = new JsonObject { ["type"] = "object" }
                        }
                    }
                }),
                "tools/call" => JsonRpc.Result(id, new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = $"{toolName}:{JsonRpc.GetString(message["params"]?["arguments"], "text")}"
                        }
                    }
                }),
                _ => JsonRpc.Error(id, JsonRpc.MethodNotFound, "not found")
            };
            _output.Writer.TryWrite(resp);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
