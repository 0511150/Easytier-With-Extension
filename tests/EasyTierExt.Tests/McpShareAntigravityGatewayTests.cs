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

    [Fact]
    public async Task CodexCompatGateway_SearchDescribeCall_WorksWithoutRefreshingToolList()
    {
        await using var backendA = StartMockMcpBackend("echo", "Echo from Codex backend A");
        await using var gateway = new AntigravityMcpGateway("codex", compatTools: true);

        Assert.True(gateway.EnsureStarted());
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };

        // 1. 初始化并拉取一次 tools/list（此时还没有注册任何后端，模拟 Windows Codex Desktop 首次连接后不再刷新 tools/list）
        var (sessionId, initResult) = await PostJsonRpcAsync(http, gateway.Url, null, 1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "codex-desktop", ["version"] = "1.0.0" }
        });
        Assert.False(string.IsNullOrEmpty(sessionId));
        Assert.Equal("use-unlisted-tools-here", JsonRpc.GetString(initResult["serverInfo"], "name"));
        Assert.Contains("search_unlisted_tools", JsonRpc.GetString(initResult, "instructions"));
        Assert.True((bool)initResult["capabilities"]!["tools"]!["listChanged"]!);

        var (_, initialList) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 2, "tools/list", new JsonObject());
        var initialNames = ((JsonArray)initialList["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList();
        Assert.Equal(["search_unlisted_tools", "describe_unlisted_tool", "call_unlisted_tool"], initialNames);

        // 2. 动态添加后端 A（客户端不重新拉取 tools/list，直接通过 3 个固定工具发现并调用！）
        gateway.UpsertBackend("svc-codex", McpDefinition.ForUrl(backendA.Url));

        var (_, searchRes) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 3, "tools/call", new JsonObject
        {
            ["name"] = "search_unlisted_tools",
            ["arguments"] = new JsonObject { ["query"] = "echo" }
        });
        var searchJson = (JsonObject)JsonNode.Parse(JsonRpc.GetString(searchRes["content"]?[0], "text")!)!;
        var foundTool = Assert.Single((JsonArray)searchJson["tools"]!);
        Assert.Equal("svc-codex__echo", JsonRpc.GetString(foundTool, "name"));

        var (_, describeRes) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 4, "tools/call", new JsonObject
        {
            ["name"] = "describe_unlisted_tool",
            ["arguments"] = new JsonObject { ["server"] = "svc-codex", ["tool"] = "echo" }
        });
        var describeJson = (JsonObject)JsonNode.Parse(JsonRpc.GetString(describeRes["content"]?[0], "text")!)!;
        Assert.Equal("svc-codex__echo", JsonRpc.GetString(describeJson, "name"));
        Assert.Equal("object", JsonRpc.GetString(describeJson["inputSchema"], "type"));

        var (_, callRes) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 5, "tools/call", new JsonObject
        {
            ["name"] = "call_unlisted_tool",
            ["arguments"] = new JsonObject
            {
                ["name"] = "svc-codex__echo",
                ["arguments"] = new JsonObject { ["text"] = "hello-codex-hot" }
            }
        });
        Assert.Contains("echo:hello-codex-hot", JsonRpc.GetString(callRes["content"]?[0], "text"));

        // 3. 动态移除后端 A -> search_unlisted_tools 立即返回空
        Assert.True(gateway.RemoveBackend("svc-codex"));
        var (_, searchAfterRemove) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 6, "tools/call", new JsonObject
        {
            ["name"] = "search_unlisted_tools",
            ["arguments"] = new JsonObject()
        });
        var afterJson = (JsonObject)JsonNode.Parse(JsonRpc.GetString(searchAfterRemove["content"]?[0], "text")!)!;
        Assert.Empty((JsonArray)afterJson["tools"]!);
    }

    [Fact]
    public async Task CodexAdapter_EnsureGatewayRegistered_UsesCliOrFallsBack_AndControlSocketReturnsFalseWhenMissing()
    {
        var env = new AppEnvironment(Path.Combine(_root, "home"), Path.Combine(_root, "appdata"), Path.Combine(_root, "xdg"), null);
        Directory.CreateDirectory(Path.Combine(env.Home, ".codex"));
        var adapter = (CodexAdapter)AppAdapters.CreateAll(env).Single(a => a.Id == "codex");

        int cliCalls = 0;
        Assert.True(adapter.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, "http://127.0.0.1:19872/mcp", (name, url) =>
        {
            cliCalls++;
            adapter.Upsert(name, McpDefinition.ForUrl(url));
            return true;
        }));
        Assert.Equal(1, cliCalls);

        // 幂等跳过
        adapter.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, "http://127.0.0.1:19872/mcp", (_, _) =>
        {
            cliCalls++;
            return true;
        });
        Assert.Equal(1, cliCalls);

        // CLI 失败时回退写入 config.toml
        adapter.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, "http://127.0.0.1:19873/mcp", (_, _) => false);
        var entry = Assert.Single(adapter.Read(), e => e.Name == AntigravityMcpGateway.ServerName);
        Assert.Equal("http://127.0.0.1:19873/mcp", entry.Definition.Url);

        // 无控制 Socket 时返回 false（不另起 App Server）
        Assert.False(await adapter.TryReloadControlSocketAsync());
    }

    [Fact]
    public async Task Gateway_PeerOffline_ReturnsIsErrorWarningForAi_AndReportsOfflineServersInSearch()
    {
        var backend = StartMockMcpBackend("run", "Remote shell");
        var backendUrl = backend.Url;
        await using var gateway = new AntigravityMcpGateway("codex", compatTools: true);
        Assert.True(gateway.EnsureStarted());
        gateway.UpsertBackend("shell-peer", McpDefinition.ForUrl(backendUrl));

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
        var (sessionId, _) = await PostJsonRpcAsync(http, gateway.Url, null, 1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "codex-desktop", ["version"] = "1.0.0" }
        });

        // 先拉取一次工具列表（此时对端在线）
        var (_, listOnline) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 2, "tools/list", new JsonObject());
        Assert.Contains(((JsonArray)listOnline["tools"]!), t => JsonRpc.GetString(t, "name") == "shell-peer__run");

        // 模拟对端掉线
        await backend.DisposeAsync();

        // 1. 直接调用工具 -> 返回 isError=true 的结构化警告，明确提示 AI 提醒用户对端掉线
        var (_, callOffline) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 3, "tools/call", new JsonObject
        {
            ["name"] = "call_tool",
            ["arguments"] = new JsonObject { ["name"] = "shell-peer__run", ["arguments"] = new JsonObject { ["text"] = "ls" } }
        });
        Assert.True((bool)callOffline["isError"]!);
        var warnText = JsonRpc.GetString(callOffline["content"]?[0], "text") ?? string.Empty;
        Assert.Contains("shell-peer", warnText);
        Assert.Contains("请提醒用户", warnText);
        Assert.Contains("掉线", warnText);

        // 2. search_tools 报告 offline_servers 与提醒警告
        var (_, searchOffline) = await PostJsonRpcAsync(http, gateway.Url, sessionId, 4, "tools/call", new JsonObject
        {
            ["name"] = "search_tools",
            ["arguments"] = new JsonObject()
        });
        var searchJson = (JsonObject)JsonNode.Parse(JsonRpc.GetString(searchOffline["content"]?[0], "text")!)!;
        var offlineServers = (JsonArray)searchJson["offline_servers"]!;
        var offlineEntry = Assert.Single(offlineServers);
        Assert.Equal("shell-peer", JsonRpc.GetString(offlineEntry, "server"));
        Assert.Contains("掉线", JsonRpc.GetString(offlineEntry, "warning"));
    }

    [Fact]
    public async Task Gateway_WatermarkPrunesReloadedBackends_AndMigratesLegacyServerName()
    {
        var env = new AppEnvironment(Path.Combine(_root, "mig-home"), Path.Combine(_root, "mig-appdata"), Path.Combine(_root, "mig-xdg"), null);
        Directory.CreateDirectory(Path.Combine(env.Home, ".codex"));
        var codex = (CodexAdapter)AppAdapters.CreateAll(env).Single(a => a.Id == "codex");
        codex.Upsert(AntigravityMcpGateway.LegacyServerName, McpDefinition.ForUrl("http://127.0.0.1:19870/mcp"));

        // 注册新名称时自动清理旧 easytier-mcp-gateway
        Assert.True(codex.EnsureGatewayRegistered(AntigravityMcpGateway.ServerName, "http://127.0.0.1:19871/mcp", (_, _) => false));
        Assert.DoesNotContain(codex.Read(), e => e.Name == AntigravityMcpGateway.LegacyServerName);
        Assert.Contains(codex.Read(), e => e.Name == AntigravityMcpGateway.ServerName);

        // 水位线自动清理：T1、T2 <= watermark 被清理，T3 > watermark 保留
        await using var gateway = new AntigravityMcpGateway("codex", compatTools: true);
        var t1 = DateTimeOffset.UtcNow.AddSeconds(-30);
        var t2 = DateTimeOffset.UtcNow.AddSeconds(-20);
        var t3 = DateTimeOffset.UtcNow.AddSeconds(-5);
        gateway.UpsertBackend("svc-old-1", McpDefinition.ForUrl("http://127.0.0.1:19901/mcp"), t1);
        gateway.UpsertBackend("svc-old-2", McpDefinition.ForUrl("http://127.0.0.1:19902/mcp"), t2);
        gateway.UpsertBackend("svc-new-3", McpDefinition.ForUrl("http://127.0.0.1:19903/mcp"), t3);

        IReadOnlyList<string>? prunedCallback = null;
        gateway.BackendsPruned += list => prunedCallback = list;

        var pruned = gateway.MarkNativeReloadVerified(t2);
        Assert.Equal(2, pruned.Count);
        Assert.Contains("svc-old-1", pruned);
        Assert.Contains("svc-old-2", pruned);
        Assert.NotNull(prunedCallback);
        Assert.False(gateway.HasBackend("svc-old-1"));
        Assert.False(gateway.HasBackend("svc-old-2"));
        Assert.True(gateway.HasBackend("svc-new-3"));
    }

    [Fact]
    public async Task AntigravityGateway_SessionChange_AutoPrunesBackends_AndKeepsNewOnes()
    {
        await using var backendA = StartMockMcpBackend("echo", "Echo from A");
        await using var backendB = StartMockMcpBackend("ping", "Ping from B");
        await using var gateway = new AntigravityMcpGateway("antigravity", compatTools: false);
        Assert.True(gateway.EnsureStarted());

        var prunedHistory = new List<string>();
        gateway.BackendsPruned += list => prunedHistory.AddRange(list);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };

        // 1. 会话 S1 建立并添加后端 A
        var (s1, _) = await PostJsonRpcAsync(http, gateway.Url, null, 1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "antigravity-client", ["version"] = "v1.0.0" }
        });
        gateway.UpsertBackend("svc-a", McpDefinition.ForUrl(backendA.Url));
        var (_, listS1) = await PostJsonRpcAsync(http, gateway.Url, s1, 2, "tools/list", new JsonObject());
        Assert.Equal(["svc-a__echo"], ((JsonArray)listS1["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList());

        // 2. 模拟 Antigravity 重启/切换会话（不发 DELETE /mcp，直接建立新会话 S2）
        var (s2, _) = await PostJsonRpcAsync(http, gateway.Url, null, 3, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "antigravity-client", ["version"] = "v1.0.0" }
        });
        Assert.NotEqual(s1, s2);
        Assert.False(gateway.HasBackend("svc-a"));
        Assert.Contains("svc-a", prunedHistory);

        var (_, listS2) = await PostJsonRpcAsync(http, gateway.Url, s2, 4, "tools/list", new JsonObject());
        Assert.Empty((JsonArray)listS2["tools"]!);

        // 3. 在 S2 期间新加入后端 B -> S2 立即可见，直到 S3 到来再自动清理
        gateway.UpsertBackend("svc-b", McpDefinition.ForUrl(backendB.Url));
        var (_, listS2WithB) = await PostJsonRpcAsync(http, gateway.Url, s2, 5, "tools/list", new JsonObject());
        Assert.Equal(["svc-b__ping"], ((JsonArray)listS2WithB["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList());

        var (s3, _) = await PostJsonRpcAsync(http, gateway.Url, null, 6, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "antigravity-client", ["version"] = "v1.0.0" }
        });
        Assert.False(gateway.HasBackend("svc-b"));
        var (_, listS3) = await PostJsonRpcAsync(http, gateway.Url, s3, 7, "tools/list", new JsonObject());
        Assert.Empty((JsonArray)listS3["tools"]!);
    }

    [Fact]
    public async Task AntigravityGateway_ConcurrentSessions_HidesForNewSession_AndPrunesWhenOldSseCloses()
    {
        await using var backendA = StartMockMcpBackend("echo", "Echo from A");
        await using var gateway = new AntigravityMcpGateway("antigravity", compatTools: false);
        Assert.True(gateway.EnsureStarted());

        var prunedTcs = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.BackendsPruned += list => prunedTcs.TrySetResult(list);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };

        // 1. 窗口 1（S1）建立并持有 GET SSE 长连接
        var (s1, _) = await PostJsonRpcAsync(http, gateway.Url, null, 1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "antigravity-client", ["version"] = "v1.0.0" }
        });

        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, gateway.Url);
        sseReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        sseReq.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, s1);
        using var sseResp = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);
        await using var sseStream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);

        gateway.UpsertBackend("svc-a", McpDefinition.ForUrl(backendA.Url));

        // 2. 窗口 2（S2）在 S1 仍在线时建立 -> S2 不再看到 svc-a，但 S1 仍可见
        var (s2, _) = await PostJsonRpcAsync(http, gateway.Url, null, 2, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "antigravity-client", ["version"] = "v1.0.0" }
        });
        var (_, listS2) = await PostJsonRpcAsync(http, gateway.Url, s2, 3, "tools/list", new JsonObject());
        Assert.Empty((JsonArray)listS2["tools"]!);

        var (_, listS1) = await PostJsonRpcAsync(http, gateway.Url, s1, 4, "tools/list", new JsonObject());
        Assert.Equal(["svc-a__echo"], ((JsonArray)listS1["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList());
        Assert.True(gateway.HasBackend("svc-a"));

        // 3. 窗口 1 关闭（断开 GET SSE 流）-> 自动淘汰 S1 并彻底清理 svc-a
        sseCts.Cancel();
        await sseStream.DisposeAsync();
        sseResp.Dispose();
        var pruned = await prunedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("svc-a", pruned);
        Assert.False(gateway.HasBackend("svc-a"));
    }

    [Fact]
    public async Task CodexGateway_SessionChange_AutoPrunesBackends()
    {
        await using var backendA = StartMockMcpBackend("echo", "Echo from Codex");
        await using var gateway = new AntigravityMcpGateway("codex", compatTools: true);
        Assert.True(gateway.EnsureStarted());

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };

        var (s1, _) = await PostJsonRpcAsync(http, gateway.Url, null, 1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "codex-desktop", ["version"] = "1.0.0" }
        });
        gateway.UpsertBackend("svc-codex", McpDefinition.ForUrl(backendA.Url));

        // S2 到来 -> 自动清理 svc-codex，仅保留 3 个元工具且 search 结果为空
        var (s2, _) = await PostJsonRpcAsync(http, gateway.Url, null, 2, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "codex-desktop", ["version"] = "1.0.0" }
        });
        Assert.False(gateway.HasBackend("svc-codex"));

        var (_, listS2) = await PostJsonRpcAsync(http, gateway.Url, s2, 3, "tools/list", new JsonObject());
        Assert.Equal(
            ["search_unlisted_tools", "describe_unlisted_tool", "call_unlisted_tool"],
            ((JsonArray)listS2["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList());

        var (_, searchS2) = await PostJsonRpcAsync(http, gateway.Url, s2, 4, "tools/call", new JsonObject
        {
            ["name"] = "search_unlisted_tools",
            ["arguments"] = new JsonObject()
        });
        var searchJson = (JsonObject)JsonNode.Parse(JsonRpc.GetString(searchS2["content"]?[0], "text")!)!;
        Assert.Empty((JsonArray)searchJson["servers"]!);
        Assert.Empty((JsonArray)searchJson["tools"]!);
    }

    [Fact]
    public async Task McpShareStartup_AutoRegistersGatewayForInstalledApps_AndSkipsUninstalled()
    {
        if (!OperatingSystem.IsWindows()) return;

        string exe = Path.Combine(
            Path.GetDirectoryName(typeof(Settings).Assembly.Location)!,
            "McpShare.exe");
        Assert.True(File.Exists(exe), exe);

        // 1. 已安装 Antigravity 与 Codex 的设备：插件首次启动即自动注册 use-unlisted-tools-here（无需勾选任何 MCP）
        string installedRoot = Path.Combine(_root, "startup-installed");
        await using (var host = new McpShareFakeHost("devInstall", "127.0.0.4", installedRoot))
        {
            var agyConfigDir = Path.Combine(host.AppHome, ".gemini", "config");
            var agyConfigPath = Path.Combine(agyConfigDir, "mcp_config.json");
            var codexDir = Path.Combine(host.AppHome, ".codex");
            var codexPath = Path.Combine(codexDir, "config.toml");
            Directory.CreateDirectory(agyConfigDir);
            Directory.CreateDirectory(codexDir);

            await host.StartAsync(exe);

            var env = new AppEnvironment(host.AppHome, Path.Combine(host.AppHome, "AppData"), Path.Combine(host.AppHome, ".config"), null);
            var agy = (AntigravityAdapter)AppAdapters.CreateAll(env).Single(a => a.Id == "antigravity");
            var codex = (CodexAdapter)AppAdapters.CreateAll(env).Single(a => a.Id == "codex");

            string? agyUrl = null;
            string? codexUrl = null;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    agyUrl = agy.Read().FirstOrDefault(e => e.Name == AntigravityMcpGateway.ServerName)?.Definition.Url;
                    codexUrl = codex.Read().FirstOrDefault(e => e.Name == AntigravityMcpGateway.ServerName)?.Definition.Url;
                    if (!string.IsNullOrEmpty(agyUrl) && !string.IsNullOrEmpty(codexUrl) && host.HasSection("gateway_hint"))
                        break;
                }
                catch
                {
                }
                await Task.Delay(100);
            }

            Assert.True(File.Exists(agyConfigPath), $"Antigravity config not written; stderr={host.StdErr}");
            Assert.True(File.Exists(codexPath), $"Codex config not written; stderr={host.StdErr}");
            Assert.StartsWith("http://127.0.0.1:", agyUrl);
            Assert.StartsWith("http://127.0.0.1:", codexUrl);
            var agyUri = new Uri(agyUrl!);
            var codexUri = new Uri(codexUrl!);
            // Antigravity (/mcp) 与 Codex (/codex) 共用同一个 65001+ 热加载端口
            Assert.Equal(agyUri.Port, codexUri.Port);
            Assert.InRange(agyUri.Port, 65001, 65535);
            Assert.Equal("/mcp", agyUri.AbsolutePath);
            Assert.Equal("/codex", codexUri.AbsolutePath);
            Assert.NotEqual(agyUrl, codexUrl);
            Assert.True(host.HasSection("gateway_hint"));
            Assert.Null(host.Row("l:" + AntigravityMcpGateway.ServerName));

            // 组网 MCP 服务（如 shell）从热加载端口之外的其余端口（65002+）分配，绝不与热加载端口冲突
            var settingsText = File.ReadAllText(Path.Combine(host.DataDir, "settings.json"));
            var settingsDoc = JsonNode.Parse(settingsText)!;
            var servicePorts = settingsDoc["services"]!.AsArray()
                .Select(s => s?["port"]?.GetValue<int>() ?? 0)
                .Where(p => p > 0)
                .ToList();
            Assert.NotEmpty(servicePorts);
            Assert.DoesNotContain(agyUri.Port, servicePorts);
            Assert.All(servicePorts, p => Assert.InRange(p, 65002, 65535));

            // 两个已注册的网关地址立即可响应 initialize 与 tools/list
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
            var (agySid, agyInit) = await PostJsonRpcAsync(http, agyUrl!, null, 1, "initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-11-25",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "antigravity-client", ["version"] = "1.0.0" }
            });
            Assert.Equal(AntigravityMcpGateway.ServerName, JsonRpc.GetString(agyInit["serverInfo"], "name"));
            var (_, agyTools) = await PostJsonRpcAsync(http, agyUrl!, agySid, 2, "tools/list", new JsonObject());
            Assert.Empty((JsonArray)agyTools["tools"]!);

            var (codexSid, codexInit) = await PostJsonRpcAsync(http, codexUrl!, null, 1, "initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "codex-desktop", ["version"] = "1.0.0" }
            });
            Assert.Equal(AntigravityMcpGateway.ServerName, JsonRpc.GetString(codexInit["serverInfo"], "name"));
            var (_, codexTools) = await PostJsonRpcAsync(http, codexUrl!, codexSid, 2, "tools/list", new JsonObject());
            Assert.Equal(
                ["search_unlisted_tools", "describe_unlisted_tool", "call_unlisted_tool"],
                ((JsonArray)codexTools["tools"]!).Select(t => JsonRpc.GetString(t, "name")).ToList());
        }

        // 2. 再次启动同一插件实例：已注册且提示已展示过，不重复弹出 gateway_hint
        await using (var host2 = new McpShareFakeHost("devInstall", "127.0.0.4", installedRoot))
        {
            await host2.StartAsync(exe);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && host2.Schema is null) await Task.Delay(100);
            await Task.Delay(500);
            Assert.NotNull(host2.Schema);
            Assert.False(host2.HasSection("gateway_hint"));
        }

        // 3. 未安装 Antigravity 与 Codex 的设备：启动时不会创建多余配置目录或文件
        string cleanRoot = Path.Combine(_root, "startup-clean");
        await using (var cleanHost = new McpShareFakeHost("devClean", "127.0.0.5", cleanRoot))
        {
            await cleanHost.StartAsync(exe);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && cleanHost.Schema is null) await Task.Delay(100);
            await Task.Delay(500);
            Assert.False(File.Exists(Path.Combine(cleanHost.AppHome, ".gemini", "config", "mcp_config.json")));
            Assert.False(File.Exists(Path.Combine(cleanHost.AppHome, ".codex", "config.toml")));
            Assert.False(cleanHost.HasSection("gateway_hint"));
        }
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
        var listener = new TcpListenerSet(0, server.HandleAsync);
        listener.SetAddresses([IPAddress.Loopback]);
        int port = listener.Port;
        Assert.True(port > 0, listener.LastError);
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
