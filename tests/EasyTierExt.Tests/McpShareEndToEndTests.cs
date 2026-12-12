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
/// 两台“设备”（127.0.0.2 / 127.0.0.3 上的两个插件实例，各连一个假宿主）走完整流程：读取与启动时读取工具（没有单独的发布）、共享（配对）与同意、写入应用（直连对方 IP:端口，请求头带密钥）、stdio 桥、
/// 无密钥拒绝、暂停与恢复、刷新对方的工具、添加与删除、文件监视、取消共享、完全信任网络。
/// 需要 node，并占用 65000 起的端口，所以只在设置 <c>MCP_SHARE_E2E=1</c> 时运行；页面快照写到 <see cref="ShotDir"/>。
/// </summary>
public sealed class McpShareEndToEndTests(ITestOutputHelper output)
{
    public static readonly string ShotDir = Environment.GetEnvironmentVariable("MCP_SHARE_SHOTS") is { Length: > 0 } dir ? dir : Path.Combine(Path.GetTempPath(), "mcpe2e-shots");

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

    /// <summary>行的勾选列：null 为该应用没有显示勾选列。</summary>
    private static bool? Checked(JsonElement? row, string app) =>
        row is { } r && r.TryGetProperty("checks", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty(app, out var v)
            ? v.ValueKind == JsonValueKind.True
            : null;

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
            (remote, head, ct) => Task.FromResult(head.Get("Host") == $"127.0.0.1:{localPort}" && head.Get("X-EtMcp-Key") is null // 配对密钥不应转给本机服务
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
        File.WriteAllText(codexPath, $"model = \"gpt-x\" # keep\n\n[mcp_servers.echo-stdio]\ncommand = \"node\"\nargs = [{JsonSerializer.Serialize(script)}]\n\n[mcp_servers.node_repl]\ncommand = \"node\"\nargs = [\"repl.js\"]\n");
        Directory.CreateDirectory(Path.Combine(b.AppHome, "AppData", "Claude"));
        File.WriteAllText(Path.Combine(b.AppHome, ".claude.json"), "{\"numStartups\": 3}");

        await a.StartAsync(exe);
        await b.StartAsync(exe);
        string aid = a.DeviceId, bid = b.DeviceId;

        // ---- 本机读取：MCP 与命令行工具都直接可用（没有单独的发布）；启动时读取工具，显示在行里 ----
        await WaitAsync(() => a.Row("l:echo-stdio") is not null, "A 读到 echo-stdio（Claude Code、Codex 合并）", a);
        await WaitAsync(() => Str(a.Row("l:local-http"), "subtitle") == "2 个工具", "A 启动时读取 local-http 的工具", a);
        await WaitAsync(() => Str(a.Row("l:echo-stdio"), "subtitle") == "1 个工具", "A 启动时读取 echo-stdio（stdio）的工具", a);
        await WaitAsync(() => Str(a.Row("c:node"), "subtitle") == "2 个工具", "A 检测到 node（与 MCP 在同一列表）", a, 40);
        Assert.Null(a.Row("l:node_repl")); // Codex 内置项不列出
        Assert.Equal("success", Str(a.Row("l:echo-stdio"), "dot"));
        Assert.Equal("", Status(a.Row("l:local-http")));
        // 工具列表（1.8.1 起）：“⋯ → 查看工具”打开浮层，只显示已读取的工具，不自动重新读取
        await a.UiAsync("rows", "more", "tools", "l:echo-stdio");
        await WaitAsync(() => a.HasSection("tools") && a.Values.TryGetValue("tools_list", out var tl) && tl.ToString().Contains("echo"), "A 的工具浮层列出 echo", a);
        // 标题只有名称（1.8.2 起），工具数在内容里；读取期间保留上次的结果，“刷新”变为不可点的“读取中…”，读完不重建浮层
        Assert.Equal("echo-stdio", a.Schema!.Sections.Single(s => s.Id == "tools").Title);
        var toolsSchema = a.Schema;
        await a.UiAsync("tools_refresh");
        await WaitAsync(() => a.Values.TryGetValue("tools_state", out var ts) && ts.ToString() == "1 个工具"
                              && a.Values.TryGetValue("tools_refresh", out var tr) && tr.ToString().Contains("\"disabled\":false"), "刷新后重新读取到 1 个工具", a);
        Assert.Same(toolsSchema, a.Schema);
        a.Snapshot(ShotDir, "a-tools");
        await a.UiAsync("tools_close");
        await WaitAsync(() => !a.HasSection("tools"), "关闭工具浮层", a);
        await a.UiAsync("btn_settings");
        await WaitAsync(() => a.HasSection("settings"), "打开设置", a);
        a.Snapshot(ShotDir, "a-settings");
        await a.UiAsync("btn_settings");
        // 手动刷新工具：结果只显示在行里，不弹通知
        int notices = a.Notifications.Count;
        await a.UiAsync("rows", "more", "refresh", "l:echo-stdio");
        await WaitAsync(() => Str(a.Row("l:echo-stdio"), "subtitle") == "1 个工具", "A 手动刷新 echo-stdio 的工具", a);
        Assert.Equal(notices, a.Notifications.Count);
        a.Snapshot(ShotDir, "a-local");
        // 默认筛选“全部”；工具栏不随筛选变化（没有调用记录按钮，“添加”始终在）
        Assert.Equal("all", Str(ToolbarItem(a, "tab"), "value"));
        string toolbarAll = ToolbarKeys(a);
        Assert.Equal("tab,search,btn_refresh,btn_settings,btn_add", toolbarAll);
        Assert.Equal("title", a.Schema!.Sections.Single(s => s.Id == "toolbar").Layout);
        Assert.Equal("btn_devices", a.Schema!.NetworkAction?.Key);
        await a.UiAsync("tab", "change", "network");
        await WaitAsync(() => Str(ToolbarItem(a, "tab"), "value") == "network", "A 切换到组网", a);
        Assert.Equal(toolbarAll, ToolbarKeys(a));
        await a.UiAsync("tab", "change", "local");
        await WaitAsync(() => Str(ToolbarItem(a, "tab"), "value") == "local", "A 切换到本机", a);
        Assert.Equal(toolbarAll, ToolbarKeys(a));
        await a.UiAsync("tab", "change", "all");

        // ---- 没有完全信任的网络：组网共享不可用，B 的组网列表与设备表都是空的，A 也拒绝 B 直接访问 ----
        await b.UiAsync("tab", "change", "network");
        await b.UiAsync("btn_devices");
        await Task.Delay(1500);
        Assert.Null(DeviceRow(b, aid));
        Assert.Empty(Rows(b));
        Assert.Contains("完全信任该网络", b.Schema!.Sections.Single(sec => sec.Id == "devices").Items[0].Placeholder);
        b.Snapshot(ShotDir, "b-devices-untrusted");
        await b.UiAsync("devices", "dismiss");

        // ---- 双方都信任该网络：默认关闭接收，A 单向授权 B 后，B 可以访问 A ----
        await a.SetTrustedAsync(true);
        await b.SetTrustedAsync(true);
        await a.UiAsync("btn_devices");
        await WaitAsync(() => Str(DeviceRow(a, bid), "accepted") == "False", "A 默认关闭接收", a);
        await b.UiAsync("btn_devices");
        await WaitAsync(() => Str(DeviceRow(b, aid), "state_detail") == "对方未开启接收", "未授权时 B 无法读取 A 的服务", b);
        Assert.Null(b.Row($"r:{aid}/local-http"));
        await b.UiAsync("devices", "dismiss");
        await a.UiAsync("devices_table", "accept", null, bid);
        await WaitAsync(() => Str(DeviceRow(a, bid), "accepted") == "True", "A 允许 B 访问", a);
        await a.UiAsync("devices", "dismiss");
        await b.UiAsync("btn_refresh");
        await WaitAsync(() => Str(b.Row($"r:{aid}/local-http"), "ra") == "apps" && b.Row($"r:{aid}/node") is not null
                              && Str(b.Row($"r:{aid}/echo-stdio"), "subtitle") == "devA · 1 个工具", "B 看到 A 的全部服务与工具", b);
        Assert.False(a.HasSection("consent"));
        b.Snapshot(ShotDir, "b-network");
        await b.UiAsync("btn_devices");
        await WaitAsync(() => DeviceRow(b, aid) is { } r && Str(r, "state_detail") == "可以使用对方的 MCP" && Str(r, "accepted") == "False", "B 关闭接收仍可访问 A", b);
        var devices = b.Schema!.Sections.Single(s => s.Id == "devices");
        Assert.Equal("btn_devices", devices.Overlay);
        var deviceTable = Assert.Single(devices.Items);
        Assert.Equal("table", deviceTable.Type);
        Assert.Equal(new[] { "name", "network", "state" }, deviceTable.Columns!.Select(c => c.Key));
        Assert.Equal("state_detail", deviceTable.Columns![2].TooltipKey);
        Assert.Equal("e2e", Str(DeviceRow(b, aid), "network"));
        Assert.Equal("在线", Str(DeviceRow(b, aid), "state"));
        Assert.Contains("接收已关闭", Str(b.Values["btn_devices"], "tooltip"));
        b.Snapshot(ShotDir, "b-devices");
        await b.UiAsync("devices", "dismiss");
        // 行右侧显示对方的组网地址（IP:端口），菜单里没有挂载
        int httpPort = AddrPortOf(b.Row($"r:{aid}/local-http"), "127.0.0.2");
        Assert.InRange(httpPort, 65001, 65535); // 原端口不在组网端口段内：在段内分配
        int echoPort = AddrPortOf(b.Row($"r:{aid}/echo-stdio"), "127.0.0.2");
        Assert.InRange(echoPort, 65001, 65535);
        Assert.DoesNotContain(b.Row($"r:{aid}/local-http")!.Value.GetProperty("menus").GetProperty("more").EnumerateArray(),
            m => m.TryGetProperty("id", out var mid) && mid.GetString() is "mount" or "unmount");

        // ---- 写入 B 的 Claude Code：直接写对方的 IP:端口，不带密钥（对方按来源网络是否信任决定） ----
        await b.UiAsync("rows", "check", new { column = "claude", @checked = true }, $"r:{aid}/local-http");
        await WaitAsync(() => b.Notified("已写入 Claude Code：local-http-deva"), "B 写入 Claude Code", b);
        var bClaude = JsonNode.Parse(File.ReadAllText(Path.Combine(b.AppHome, ".claude.json")))!;
        Assert.Equal(3, (int)bClaude["numStartups"]!);
        var written = bClaude["mcpServers"]!["local-http-deva"]!;
        string directUrl = (string)written["url"]!;
        output.WriteLine("direct url: " + directUrl);
        Assert.Equal($"http://127.0.0.2:{httpPort}/mcp", directUrl);
        Assert.Null(written["headers"]?[CatalogProtocol.KeyHeader]);
        Assert.Equal(HttpStatusCode.OK, await DirectInitializeAsync(directUrl, "127.0.0.3"));

        // ---- stdio 客户端桥：McpShare --stdio-bridge <地址>，实际跑一遍 ----
        string bridgeCmd = exe;
        var bridgeArgs = new List<string> { "--stdio-bridge", directUrl };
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

        // ---- stdio 服务：直接调用对方的 IP:端口 ----
        Assert.Contains("echo:你好 hi", await CallEchoAsync($"http://127.0.0.2:{echoPort}/mcp"));
        // 信任网络内没装插件的设备（127.0.0.4）不能访问
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync($"http://127.0.0.2:{echoPort}/mcp", "127.0.0.4"));

        // B 也授权 A 后，A 关闭接收不影响其访问 B。
        await b.UiAsync("btn_devices");
        await b.UiAsync("devices_table", "accept", null, aid);
        await WaitAsync(() => Str(DeviceRow(b, aid), "accepted") == "True", "B 允许 A 调用", b);
        await b.UiAsync("devices", "dismiss");
        await a.UiAsync("btn_refresh");
        string remoteShell = $"r:{bid}/{ShellAccess.ServiceId}";
        await WaitAsync(() => a.Row(remoteShell) is not null, "A 看到 B 的服务", a);
        await a.UiAsync("btn_devices");
        await WaitAsync(() => Str(DeviceRow(a, bid), "accepted") == "True", "A 仍允许 B 调用", a);
        await a.UiAsync("devices_table", "reject", null, bid);
        await WaitAsync(() => Str(DeviceRow(a, bid), "accepted") == "False", "A 不再接受 B", a);
        a.Snapshot(ShotDir, "a-devices");
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync(directUrl, "127.0.0.3"));
        await a.UiAsync("btn_refresh");
        await WaitAsync(() => a.Row(remoteShell) is not null && Str(DeviceRow(a, bid), "state_detail") == "可以使用对方的 MCP", "A 关闭接收后仍可调用 B", a);
        await b.UiAsync("btn_refresh");
        await b.UiAsync("btn_devices");
        await WaitAsync(() => Str(DeviceRow(b, aid), "state_detail") == "对方未开启接收" && b.Row($"r:{aid}/local-http") is null, "B 看到 A 没有接受本机", b);
        await b.UiAsync("devices", "dismiss");
        await a.UiAsync("devices_table", "accept", null, bid);
        await WaitAsync(() => Str(DeviceRow(a, bid), "accepted") == "True", "A 重新接受 B", a);
        Assert.Equal(HttpStatusCode.OK, await DirectInitializeAsync(directUrl, "127.0.0.3"));
        await a.UiAsync("devices", "dismiss");
        await b.UiAsync("btn_refresh");
        await WaitAsync(() => Str(b.Row($"r:{aid}/local-http"), "ra") == "apps", "B 重新看到 A 的服务", b);

        // ---- B 刷新 A 的服务的工具：经组网直接连接读取，显示在行里 ----
        await b.UiAsync("rows", "more", "refresh", $"r:{aid}/local-http");
        await WaitAsync(() => Str(b.Row($"r:{aid}/local-http"), "subtitle") == "devA · 2 个工具", "B 刷新 A 的 local-http 的工具", b);

        // ---- 添加：任何筛选下都能添加，切换筛选不关闭；不选择应用（共享的设备照样可以使用），需要时再用“应用”菜单写入 ----
        await a.UiAsync("tab", "change", "network");
        await a.UiAsync("btn_add");
        await WaitAsync(() => a.HasSection("edit"), "A 在组网筛选下打开添加浮层", a);
        await a.UiAsync("tab", "change", "all");
        Assert.True(a.HasSection("edit"));
        a.Snapshot(ShotDir, "a-add");
        await a.UiAsync("ed_name", "change", "added-http");
        await a.UiAsync("ed_url", "change", localUrl);
        await Task.Delay(300);
        await a.UiAsync("ed_save");
        await WaitAsync(() => a.Notified("已保存 added-http"), "A 保存 added-http", a);
        await WaitAsync(() => Str(a.Row("l:added-http"), "subtitle") == "2 个工具", "A 列出 added-http（未写入应用）并读取工具", a);
        await WaitAsync(() => b.Row($"r:{aid}/added-http") is not null, "B 直接看到 A 新添加的 added-http", b);
        Assert.DoesNotContain("added-http", File.ReadAllText(codexPath));
        await a.UiAsync("rows", "check", new { column = "codex", @checked = true }, "l:added-http");
        await WaitAsync(() => File.ReadAllText(codexPath).Contains("[mcp_servers.added-http]"), "勾选 Codex 列写入 Codex", a);
        await WaitAsync(() => Checked(a.Row("l:added-http"), "codex") == true, "勾选列显示已写入 Codex", a);
        Assert.Null(Checked(a.Row("c:node"), "codex")); // 命令行工具没有勾选列
        // 登录改为行内“登录”链接（不需要登录的服务不显示），“⋯”菜单里没有登录
        Assert.False(a.Row("l:added-http")!.Value.GetProperty("login").GetBoolean());
        Assert.DoesNotContain(a.Row("l:added-http")!.Value.GetProperty("menus").GetProperty("more").EnumerateArray(),
            m => m.TryGetProperty("id", out var mid) && mid.GetString() == "login");
        // 已经是勾选状态：再次勾选不重复写入
        string before = File.ReadAllText(codexPath);
        await a.UiAsync("rows", "check", new { column = "codex", @checked = true }, "l:added-http");
        await Task.Delay(300);
        Assert.Equal(before, File.ReadAllText(codexPath));
        // 设置里取消显示 Codex：勾选列不再有 Codex；再打开恢复
        await a.UiAsync("st_apps", "change", new[] { "claude", "kimi", "minimax", "grok", "opencode" });
        await WaitAsync(() => Checked(a.Row("l:added-http"), "codex") is null && Checked(a.Row("l:added-http"), "claude") is not null, "设置中隐藏 Codex 勾选列", a);
        await a.UiAsync("st_apps", "change", new[] { "claude", "codex", "kimi", "minimax", "grok", "opencode" });
        await WaitAsync(() => Checked(a.Row("l:added-http"), "codex") == true, "设置中恢复 Codex 勾选列", a);
        string codex = File.ReadAllText(codexPath);
        Assert.Contains("model = \"gpt-x\" # keep", codex);
        Assert.Contains("[mcp_servers.echo-stdio]", codex);
        await a.UiAsync("rows", "more", "delete", "l:added-http");
        await WaitAsync(() => !File.ReadAllText(codexPath).Contains("added-http") && a.Row("l:added-http") is null, "删除 added-http", a);
        Assert.True(File.Exists(codexPath + ".etbak"));

        // ---- 外部修改配置：监视器实时刷新 ----
        var claudePath = Path.Combine(a.AppHome, ".claude.json");
        var aClaude = JsonNode.Parse(File.ReadAllText(claudePath))!;
        aClaude["mcpServers"]!["ext-one"] = new JsonObject { ["type"] = "http", ["url"] = "https://example.invalid/mcp" };
        File.WriteAllText(claudePath, aClaude.ToJsonString());
        await WaitAsync(() => a.Row("l:ext-one") is not null, "A 实时读到外部新增的 ext-one", a, 10);
        Assert.Equal("dark", (string)JsonNode.Parse(File.ReadAllText(claudePath))!["theme"]!);

        // ---- A 取消信任该网络：B 立即不能使用 A 的服务；B 的组网列表里不再有 A ----
        await a.SetTrustedAsync(false);
        for (int i = 0; i < 50 && await DirectInitializeAsync($"http://127.0.0.2:{echoPort}/mcp", "127.0.0.3") != HttpStatusCode.Forbidden; i++) await Task.Delay(200);
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync($"http://127.0.0.2:{echoPort}/mcp", "127.0.0.3"));
        await b.UiAsync("btn_refresh");
        await WaitAsync(() => b.Row($"r:{aid}/echo-stdio") is null, "B 的组网列表不再有 A", b);
        await a.SetTrustedAsync(true);
        await b.UiAsync("btn_refresh");
        await WaitAsync(() => Str(b.Row($"r:{aid}/echo-stdio"), "ra") == "apps", "A 重新信任后 B 又能看到服务", b);
        b.Snapshot(ShotDir, "b-network-trusted");
        // “全部”：本机（绿色）与组网（蓝色）在同一列表
        await b.UiAsync("tab", "change", "all");
        await WaitAsync(() => Str(b.Row("c:node"), "dot") == "success" && Str(b.Row($"r:{aid}/echo-stdio"), "dot") == "accent", "B 的“全部”同时列出本机与组网", b);
        b.Snapshot(ShotDir, "b-all");

        // ---- Full Shell Access（1.7.0 起始终共享、不能关闭）：B 不做任何操作就能看到 A 的 shell ----
        string aShellRow = "s:" + ShellAccess.ServiceId, bSeesShell = $"r:{aid}/{ShellAccess.ServiceId}";
        Assert.DoesNotContain(a.Row(aShellRow)!.Value.GetProperty("menus").GetProperty("more").EnumerateArray(),
            m => m.TryGetProperty("id", out var mid) && mid.GetString() is "shell_on" or "shell_off");
        await WaitAsync(() => Str(b.Row(bSeesShell), "ra") == "apps", "B 直接看到 A 的 Full Shell Access", b);
        // 顶栏刷新：读完后提示“已刷新”；经组网读取工具时用本机虚拟 IP 连接，A 的 shell 行不会因被当作 A 本机而拒绝（403）变红
        int refreshNotices = b.Notifications.Count;
        await b.UiAsync("btn_refresh");
        await WaitAsync(() => b.Notifications.Skip(refreshNotices).Any(n => n.StartsWith("已刷新", StringComparison.Ordinal)), "B 刷新完成并提示", b);
        Assert.Equal("已刷新", b.Notifications.Skip(refreshNotices).First(n => n.StartsWith("已刷新", StringComparison.Ordinal)));
        Assert.NotEqual("error", Str(b.Row(bSeesShell), "dot"));
        Assert.DoesNotContain("连接失败", Str(b.Row(bSeesShell), "subtitle"));
        // 写入前警告：勾选后先弹浮层，取消不写入
        string bClaudePath = Path.Combine(b.AppHome, ".claude.json");
        await b.UiAsync("rows", "check", new { column = "claude", @checked = true }, bSeesShell);
        await WaitAsync(() => b.HasSection("shellwarn"), "B 写入 A 的 shell 前弹出警告", b);
        b.Snapshot(ShotDir, "b-shell-warn");
        await b.UiAsync("sw_cancel");
        await WaitAsync(() => !b.HasSection("shellwarn") && Checked(b.Row(bSeesShell), "claude") == false, "B 取消后不写入", b);
        Assert.DoesNotContain("full-shell", File.ReadAllText(bClaudePath));
        await b.UiAsync("rows", "check", new { column = "claude", @checked = true }, bSeesShell);
        await WaitAsync(() => b.HasSection("shellwarn"), "B 再次勾选弹出警告", b);
        await b.UiAsync("sw_ok");
        await WaitAsync(() => Checked(b.Row(bSeesShell), "claude") == true, "B 确认后写入 Claude Code", b);
        Assert.Contains("full-shell", File.ReadAllText(bClaudePath));
        Assert.DoesNotContain(Rows(b), r => Str(r, "id").StartsWith("l:full-shell", StringComparison.Ordinal)); // 写入的组网条目不算本机的 MCP

        // 本机：A 把自己的 shell 写进 Codex（经 127.0.0.1，带本机密钥）。换一个端口段，避免与同一台电脑上的 B 抢 127.0.0.1 的端口
        await a.UiAsync("st_ports", "change", "65400-65535");
        await WaitAsync(() => AddrPortOf(a.Row(aShellRow), "127.0.0.2") >= 65400 && Str(a.Row(aShellRow), "dot") == "success", "A 的 shell 换到新端口段并在 127.0.0.1 上监听", a);
        int shellPort = AddrPortOf(a.Row(aShellRow), "127.0.0.2");
        await a.UiAsync("rows", "check", new { column = "codex", @checked = true }, aShellRow);
        // 1.8.0 起写进 Codex 不弹出警告，直接写入
        await WaitAsync(() => Checked(a.Row(aShellRow), "codex") == true, "A 把本机 shell 直接写进 Codex（不弹警告）", a);
        Assert.False(a.HasSection("shellwarn"));
        string codexShell = File.ReadAllText(codexPath);
        Assert.Contains($"127.0.0.1:{shellPort}/mcp", codexShell);
        string localKey = System.Text.RegularExpressions.Regex.Match(codexShell, "[0-9a-f]{64}").Value;
        Assert.Equal(64, localKey.Length);
        Assert.DoesNotContain(Rows(a), r => Str(r, "id").StartsWith("l:full-shell", StringComparison.Ordinal)); // 不当作本机 MCP 再发布
        string loopUrl = $"http://127.0.0.1:{shellPort}/mcp";
        var keyHeader = new Dictionary<string, string> { [CatalogProtocol.KeyHeader] = localKey };
        Assert.Equal(HttpStatusCode.OK, await DirectInitializeAsync(loopUrl, "127.0.0.1", keyHeader));
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync(loopUrl, "127.0.0.1")); // 本机其他程序不带密钥不能用
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync($"http://127.0.0.2:{shellPort}/mcp", "127.0.0.2"));
        Assert.Equal(HttpStatusCode.OK, await DirectInitializeAsync($"http://127.0.0.2:{shellPort}/mcp", "127.0.0.3")); // 信任网络里的 B 照常
        // 取消勾选：直接移除，不再询问
        await a.UiAsync("rows", "check", new { column = "codex", @checked = false }, aShellRow);
        await WaitAsync(() => Checked(a.Row(aShellRow), "codex") == false && !File.ReadAllText(codexPath).Contains(localKey), "A 从 Codex 移除本机 shell", a);
        Assert.False(a.HasSection("shellwarn"));

        b.Other = null;
        await b.PushDiscoveryAsync();
        await WaitAsync(() => b.Values.TryGetValue("btn_devices", out var devicesTip) &&
                              Str(devicesTip, "tooltip").Contains("devA（离线）"), "离线设备仍显示在当前会话的标题悬停中", b);

        output.WriteLine("A notifications: " + string.Join(" | ", a.Notifications));
        output.WriteLine("B notifications: " + string.Join(" | ", b.Notifications));
        output.WriteLine("A stderr: " + a.StdErr);
        output.WriteLine("B stderr: " + b.StdErr);
    }

    private static List<UiItemView> Toolbar(McpShareFakeHost host) =>
        host.Schema!.Sections.Single(sec => sec.Id == "toolbar").Items.Select(i => new UiItemView(i.Key, i.Value)).ToList();

    private sealed record UiItemView(string Key, JsonElement? Value);

    private static string ToolbarKeys(McpShareFakeHost host) => string.Join(',', Toolbar(host).Select(i => i.Key));

    private static JsonElement? ToolbarItem(McpShareFakeHost host, string key) =>
        Toolbar(host).Single(i => i.Key == key) is { Value: { } v } ? JsonSerializer.SerializeToElement(new { value = v }) : null;

    /// <summary>组网列表行右侧的地址（<c>addr</c>，对方虚拟 IP:端口）里的端口。</summary>
    private static int AddrPortOf(JsonElement? row, string expectedIp)
    {
        Assert.NotNull(row);
        var addr = row.Value.GetProperty("addr").GetString()!;
        Assert.StartsWith(expectedIp + ":", addr);
        return int.Parse(addr[(expectedIp.Length + 1)..]);
    }

    private static JsonElement? DeviceRow(McpShareFakeHost host, string deviceId)
    {
        if (!host.Values.TryGetValue("devices_table", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
        foreach (var r in rows.EnumerateArray())
        {
            if (r.TryGetProperty("row_id", out var id) && id.GetString() == deviceId) return r.Clone();
        }
        return null;
    }

    private static List<JsonElement> Rows(McpShareFakeHost host) =>
        host.Values.TryGetValue("rows", out var rows) && rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray().Select(r => r.Clone()).ToList() : [];

    private static async Task<string> CallEchoAsync(string url, IReadOnlyDictionary<string, string>? headers = null)
    {
        await using var t = new StreamableHttpClientTransport(url, headers);
        await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), default);
        await t.NotifyAsync("notifications/initialized", null, default);
        var call = await t.RequestAsync("tools/call", new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = "你好 hi" } }, default);
        return call.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>从指定源地址直接发 initialize（默认不带密钥）。</summary>
    private static async Task<HttpStatusCode> DirectInitializeAsync(string url, string sourceIp, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonRpc.Request(1, "initialize", McpClient.ClientInitializeParams()).ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.ParseAdd("application/json, text/event-stream");
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) req.Headers.TryAddWithoutValidation(k, v);
        req.Options.Set(McpClient.LocalBind, IPAddress.Parse(sourceIp));
        // 每次用新的连接：共用连接池时可能复用别的来源地址（如 127.0.0.1 = 本机）建立的连接，检查的就不是 sourceIp 了
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, ct) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(IPAddress.Parse(sourceIp), 0));
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var resp = await client.SendAsync(req, cts.Token);
        return resp.StatusCode;
    }
}
