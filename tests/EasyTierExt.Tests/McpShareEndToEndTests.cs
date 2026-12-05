using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>
/// 两台“设备”（127.0.0.2 / 127.0.0.3 上的两个插件实例，各连一个假宿主）走完整流程：读取、发布、申请与同意、挂载、写入应用、stdio 桥、远程管理（网络上只经各节点网关的 TCP 端口）、编辑与删除、文件监视。
/// 需要 node，所以只在设置 <c>MCP_SHARE_E2E=1</c> 时运行；页面快照写到 <see cref="ShotDir"/>。
/// </summary>
public sealed class McpShareEndToEndTests(ITestOutputHelper output)
{
    public static readonly string ShotDir = Path.Combine(Path.GetTempPath(), "mcpe2e-shots");

    private const string EchoServer = """
        const rl = require('readline').createInterface({ input: process.stdin });
        console.log('log: echo server starting');
        console.error('stderr line');
        rl.on('line', l => {
          let m; try { m = JSON.parse(l); } catch { return; }
          if (m.id === undefined) return;
          let r;
          if (m.method === 'initialize') r = { protocolVersion: '2025-06-18', capabilities: { tools: {} }, serverInfo: { name: 'echo', version: '1.0' } };
          else if (m.method === 'tools/list') r = { tools: [{ name: 'echo', description: 'echo text back', inputSchema: { type: 'object', properties: { text: { type: 'string' } } } }] };
          else if (m.method === 'tools/call') r = { content: [{ type: 'text', text: 'echo:' + m.params.arguments.text }] };
          else { process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, error: { code: -32601, message: 'nf' } }) + '\n'); return; }
          process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result: r }) + '\n');
        });
        """;

    private async Task WaitAsync(Func<bool> cond, string what, McpShareFakeHost? dump = null, int seconds = 25)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            try { if (cond()) { output.WriteLine($"ok ({sw.ElapsedMilliseconds} ms): {what}"); return; } } catch { }
            await Task.Delay(150);
        }
        var msg = $"超时：{what}";
        if (dump is not null) msg += $"\nrows={dump.RowsDump()}\nnotify={string.Join(" | ", dump.Notifications)}\nstderr={dump.StdErr}";
        throw new Xunit.Sdk.XunitException(msg);
    }

    private static string Str(JsonElement? row, string prop) =>
        row is { } r && r.TryGetProperty(prop, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";

    private static string Status(JsonElement? row) =>
        row is { } r && r.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";

    [Fact]
    public async Task TwoDevices_FullFlow()
    {
        if (Environment.GetEnvironmentVariable("MCP_SHARE_E2E") != "1") return;
        string root = Path.Combine(Path.GetTempPath(), "mcpe2e-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(root);
        if (Directory.Exists(ShotDir)) Directory.Delete(ShotDir, true);
        string exe = Path.Combine(Path.GetDirectoryName(typeof(McpShare.Model.Settings).Assembly.Location)!, OperatingSystem.IsWindows() ? "McpShare.exe" : "McpShare");
        Assert.True(File.Exists(exe), exe);
        string script = Path.Combine(root, "echo.js");
        File.WriteAllText(script, EchoServer);

        // 本机 HTTP MCP（模拟 Unity MCP）：只接受 Host: 127.0.0.1:<端口>，与 MCP SDK 的 DNS rebinding 防护相同
        int localPort = 0;
        await using var localServer = new StreamableHttpServer(
            new CliBackend(() => new CliTarget("fake", "Fake", (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("ComSpec")! : "/bin/sh"), "1", "fake", null, "devA")), "/mcp",
            (remote, head, ct) => Task.FromResult(head.Get("Host") == $"127.0.0.1:{localPort}"
                ? (AccessDecision.Allow, new McpCaller("x", "x", "x"))
                : (AccessDecision.Deny("DNS rebinding: Host " + head.Get("Host"), 421), new McpCaller("x", "x", "x"))));
        await using var localListener = new TcpListenerSet(0, localServer.HandleAsync);
        localListener.SetAddresses([IPAddress.Loopback]);
        localPort = localListener.Port;
        string localUrl = $"http://127.0.0.1:{localPort}/mcp";

        await using var a = new McpShareFakeHost("devA", "127.0.0.2", Path.Combine(root, "A"));
        await using var b = new McpShareFakeHost("devB", "127.0.0.3", Path.Combine(root, "B"));
        a.Other = b;
        b.Other = a;

        File.WriteAllText(Path.Combine(a.AppHome, ".claude.json"), new JsonObject
        {
            ["theme"] = "dark",
            ["mcpServers"] = new JsonObject
            {
                ["echo-stdio"] = new JsonObject { ["type"] = "stdio", ["command"] = "node", ["args"] = new JsonArray(script) },
                ["local-http"] = new JsonObject { ["type"] = "http", ["url"] = localUrl }
            }
        }.ToJsonString());
        Directory.CreateDirectory(Path.Combine(a.AppHome, ".codex"));
        string codexPath = Path.Combine(a.AppHome, ".codex", "config.toml");
        File.WriteAllText(codexPath, $"model = \"gpt-x\" # keep\n\n[mcp_servers.echo-stdio]\ncommand = \"node\"\nargs = [{JsonSerializer.Serialize(script)}]\n");
        Directory.CreateDirectory(Path.Combine(b.AppHome, "AppData", "Claude"));
        File.WriteAllText(Path.Combine(b.AppHome, ".claude.json"), "{\"numStartups\": 3}");

        await a.StartAsync(exe);
        await b.StartAsync(exe);
        string aid = a.DeviceId, bid = b.DeviceId;

        // ---- 本机读取与探测 ----
        await WaitAsync(() => a.Row("l:echo-stdio") is { } r && Str(r, "subtitle").Contains("Claude Code、Codex"), "A 读到 echo-stdio（Claude Code、Codex 合并）", a);
        await WaitAsync(() => Status(a.Row("l:local-http")).Contains("2 工具"), "A 探测 local-http 成功", a);
        a.Snapshot(ShotDir, "a-local-initial");

        // ---- 发布 ----
        await a.UiAsync("rows", "publish", null, "l:local-http");
        await WaitAsync(() => a.Notified("已发布 local-http"), "A 发布 local-http", a);
        await a.UiAsync("rows", "publish", null, "l:echo-stdio");
        await WaitAsync(() => a.Notified("已发布 echo-stdio"), "A 发布 echo-stdio（stdio → HTTP）", a);
        await a.UiAsync("tab", "change", "cli");
        await WaitAsync(() => a.Row("c:node") is not null, "A 检测到 node", a, 40);
        await a.UiAsync("rows", "publish", null, "c:node");
        await WaitAsync(() => a.Notified("已发布 Node.js"), "A 发布 node CLI", a);
        a.Snapshot(ShotDir, "a-cli");
        await a.UiAsync("tab", "change", "local");
        await WaitAsync(() => Status(a.Row("l:echo-stdio")).Contains("已发布") && Status(a.Row("l:echo-stdio")).Contains("1 工具"), "A echo-stdio 显示已发布与工具数", a);
        a.Snapshot(ShotDir, "a-local-published");

        // ---- B 看到 A 的目录 ----
        await b.UiAsync("tab", "change", "network");
        await WaitAsync(() => Str(b.Row($"r:{aid}/local-http"), "ra") == "request", "B 看到 A 的 local-http，需要申请", b);
        await WaitAsync(() => b.Row($"r:{aid}/node") is not null && b.Row($"rc:{aid}/git") is not null, "B 看到 A 的 node（已发布）与 git（未发布）", b);
        b.Snapshot(ShotDir, "b-network-before");

        // ---- 申请 → A 同意 ----
        await b.UiAsync("rows", "request", null, $"r:{aid}/local-http");
        await WaitAsync(() => a.HasSection("consent"), "A 弹出确认浮层", a);
        a.Snapshot(ShotDir, "a-consent");
        await a.UiAsync("btn_accept");
        await WaitAsync(() => b.Notified("devA 同意了 local-http"), "B 收到同意", b);
        await WaitAsync(() => Str(b.Row($"r:{aid}/local-http"), "ra") == "granted", "B 行变为可用", b);

        // ---- 写入 B 的 Claude Code：挂载到 127.0.0.1（端口被本机服务占用，顺延） ----
        await b.UiAsync("rows", "apps", "app:claude", $"r:{aid}/local-http");
        await WaitAsync(() => b.Notified("已写入 Claude Code：local-http-deva"), "B 写入 Claude Code", b);
        var bClaude = JsonNode.Parse(File.ReadAllText(Path.Combine(b.AppHome, ".claude.json")))!;
        Assert.Equal(3, (int)bClaude["numStartups"]!);
        string mountUrl = (string)bClaude["mcpServers"]!["local-http-deva"]!["url"]!;
        output.WriteLine("mount url: " + mountUrl);
        Assert.StartsWith("http://127.0.0.1:", mountUrl);
        Assert.NotEqual(localUrl, mountUrl);
        var viaMount = await McpClient.ProbeHttpAsync(mountUrl, null, McpTransport.Http, TimeSpan.FromSeconds(15), default);
        Assert.True(viaMount.Ok, "经挂载探测失败：" + viaMount.Error);
        Assert.Equal(2, viaMount.Tools.Count);
        await WaitAsync(() => Str(b.Row($"r:{aid}/local-http"), "subtitle").Contains("已挂载"), "B 行显示已挂载", b);
        b.Snapshot(ShotDir, "b-network-mounted");

        // ---- Claude Desktop 只支持 stdio：写成 --stdio-bridge，实际跑一遍 ----
        await b.UiAsync("rows", "apps", "app:claude-desktop", $"r:{aid}/local-http");
        await WaitAsync(() => b.Notified("已写入 Claude Desktop"), "B 写入 Claude Desktop", b);
        var desk = JsonNode.Parse(File.ReadAllText(Path.Combine(b.AppHome, "AppData", "Claude", "claude_desktop_config.json")))!["mcpServers"]!["local-http-deva"]!;
        string bridgeCmd = (string)desk["command"]!;
        var bridgeArgs = desk["args"]!.AsArray().Select(x => (string)x!).ToList();
        Assert.Equal("--stdio-bridge", bridgeArgs[0]);
        var psi = new ProcessStartInfo(bridgeCmd) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in bridgeArgs) psi.ArgumentList.Add(arg);
        using (var bridge = Process.Start(psi)!)
        {
            bridge.StandardInput.WriteLine(JsonRpc.Request(1, "initialize", McpClient.ClientInitializeParams()).ToJsonString());
            bridge.StandardInput.WriteLine(JsonRpc.Notification("notifications/initialized").ToJsonString());
            bridge.StandardInput.WriteLine(JsonRpc.Request(2, "tools/list").ToJsonString());
            bridge.StandardInput.Flush();
            var lines = new List<string>();
            var readTask = Task.Run(async () =>
            {
                while (lines.Count < 2 && await bridge.StandardOutput.ReadLineAsync() is { } line) lines.Add(line);
            });
            Assert.True(readTask.Wait(TimeSpan.FromSeconds(15)), "stdio 桥没有回应");
            Assert.Contains("\"id\":2", lines[1]);
            Assert.Contains("\"run\"", lines[1]);
            bridge.StandardInput.Close();
            Assert.True(bridge.WaitForExit(8000), "stdio 桥没有在 stdin 关闭后退出");
        }

        // ---- stdio 服务：B 申请并经直连调用 echo ----
        await b.UiAsync("rows", "request", null, $"r:{aid}/echo-stdio");
        await WaitAsync(() => a.HasSection("consent"), "A 弹出第二次确认", a);
        await a.UiAsync("btn_accept");
        await WaitAsync(() => Str(b.Row($"r:{aid}/echo-stdio"), "ra") == "granted", "B 获准 echo-stdio", b);
        await b.UiAsync("rows", "more", "mount", $"r:{aid}/echo-stdio");
        await WaitAsync(() => b.Notified("已挂载到 http://127.0.0.1:"), "B 挂载 echo-stdio 到 127.0.0.1", b);
        string echoMount = b.Notifications.Last(n => n.StartsWith("已挂载到 ", StringComparison.Ordinal))["已挂载到 ".Length..];
        output.WriteLine("echo mount: " + echoMount);
        var t = new StreamableHttpClientTransport(echoMount, null);
        await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), default);
        await t.NotifyAsync("notifications/initialized", null, default);
        var call = await t.RequestAsync("tools/call", new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = "你好 hi" } }, default);
        Assert.Contains("echo:你好 hi", call.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        await t.DisposeAsync();

        // ---- 未授权的设备（未装插件，127.0.0.4）直连：A 拒绝 → 403 ----
        var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.2:{a.Node.Gateway.Port}/mcp")
        {
            Content = new StringContent(JsonRpc.Request(1, "initialize", McpClient.ClientInitializeParams()).ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.ParseAdd("application/json, text/event-stream");
        req.Options.Set(McpClient.LocalBind, IPAddress.Parse("127.0.0.4"));
        req.Options.Set(McpClient.GatewayService, CatalogProtocol.ServiceName("echo-stdio")); // 经 A 的宿主网关访问 stdio 服务
        var pending = McpClient.Http.SendAsync(req);
        await WaitAsync(() => a.HasSection("consent"), "A 对陌生设备弹出确认", a);
        a.Snapshot(ShotDir, "a-consent-stranger");
        await a.UiAsync("btn_reject");
        var denied = await pending;
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        output.WriteLine("stranger: " + await denied.Content.ReadAsStringAsync());

        // ---- 远程管理：A 授权 B 管理 → B 发布 A 的 git → B 停止 ----
        await b.UiAsync("rows", "more", "rpublish", $"rc:{aid}/git");
        await WaitAsync(() => b.Notified("发布失败：没有管理权限"), "未授权时远程发布被拒绝", b);
        await a.UiAsync("st_managers", "change", new[] { "id:" + bid });
        await WaitAsync(() => b.Row($"rc:{aid}/git") is { } r && Status(r) == "可远程发布", "B 获得管理权限", b);
        await b.UiAsync("rows", "more", "rpublish", $"rc:{aid}/git");
        await WaitAsync(() => b.Notified("已在 devA 上发布"), "B 远程发布 git", b);
        await WaitAsync(() => b.Row($"r:{aid}/git") is not null, "B 看到 A 的 git 已发布", b);
        await WaitAsync(() => a.Notified("devB 发布了 Git"), "A 收到远程发布通知", a);
        b.Snapshot(ShotDir, "b-network-managed");
        await b.UiAsync("rows", "more", "runpublish", $"r:{aid}/git");
        await WaitAsync(() => b.Notified("已在 devA 上停止发布 Git"), "B 远程停止发布 git", b);

        // ---- 编辑：A 新增一个 HTTP MCP 写入 Codex，再删除 ----
        await a.UiAsync("btn_add");
        await WaitAsync(() => a.HasSection("edit"), "A 打开添加浮层", a);
        a.Snapshot(ShotDir, "a-add");
        await a.UiAsync("ed_name", "change", "added-http");
        await a.UiAsync("ed_url", "change", localUrl);
        await a.UiAsync("ed_apps", "change", new[] { "codex" });
        await Task.Delay(300);
        await a.UiAsync("ed_save");
        await WaitAsync(() => a.Notified("已保存 added-http"), "A 保存 added-http", a);
        string codex = File.ReadAllText(codexPath);
        output.WriteLine(codex);
        Assert.Contains("model = \"gpt-x\" # keep", codex);
        Assert.Contains("[mcp_servers.echo-stdio]", codex);
        Assert.Contains("[mcp_servers.added-http]", codex);
        Assert.Contains(localUrl, codex);
        await WaitAsync(() => a.Row("l:added-http") is { } r && Str(r, "subtitle").Contains("Codex"), "A 列出 added-http（Codex）", a);
        await a.UiAsync("rows", "more", "delete", "l:added-http");
        await WaitAsync(() => !File.ReadAllText(codexPath).Contains("added-http"), "删除后 Codex 配置不再包含 added-http", a);
        Assert.True(File.Exists(codexPath + ".etbak"));

        // ---- 外部修改配置：监视器实时刷新 ----
        var claudePath = Path.Combine(a.AppHome, ".claude.json");
        var aClaude = JsonNode.Parse(File.ReadAllText(claudePath))!;
        aClaude["mcpServers"]!["ext-one"] = new JsonObject { ["type"] = "http", ["url"] = "https://example.invalid/mcp" };
        File.WriteAllText(claudePath, aClaude.ToJsonString());
        await WaitAsync(() => a.Row("l:ext-one") is not null, "A 实时读到外部新增的 ext-one", a, 10);
        Assert.Equal("dark", (string)JsonNode.Parse(File.ReadAllText(claudePath))!["theme"]!);

        // ---- 访问设置浮层 ----
        await a.UiAsync("rows", "more", "access", "l:echo-stdio");
        await WaitAsync(() => a.HasSection("access") && a.Values.ContainsKey("ac_grants"), "A 打开访问设置", a);
        await Task.Delay(500);
        a.Snapshot(ShotDir, "a-access");
        await a.UiAsync("access", "dismiss");
        await a.UiAsync("btn_settings");
        await WaitAsync(() => a.HasSection("settings"), "A 打开设置", a);
        await Task.Delay(500);
        a.Snapshot(ShotDir, "a-settings");

        output.WriteLine("A notifications: " + string.Join(" | ", a.Notifications));
        output.WriteLine("B notifications: " + string.Join(" | ", b.Notifications));
        output.WriteLine("A stderr: " + a.StdErr);
        output.WriteLine("B stderr: " + b.StdErr);
    }
}
