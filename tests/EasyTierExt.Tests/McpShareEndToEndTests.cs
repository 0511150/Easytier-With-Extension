using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>
/// 两台“设备”（127.0.0.2 / 127.0.0.3 上的两个插件实例，各连一个假宿主）走完整流程：读取与启动时读取工具（没有单独的发布）、共享（配对）与同意、挂载（带密钥）、写入应用、stdio 桥、
/// 无密钥拒绝、暂停与恢复、刷新对方的工具、添加与删除、文件监视、取消共享、完全信任网络。
/// 需要 node，并占用 65000 起的端口，所以只在设置 <c>MCP_SHARE_E2E=1</c> 时运行；页面快照写到 <see cref="ShotDir"/>。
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
        Assert.Contains("echo", Str(a.Row("l:echo-stdio"), "tip"));
        // 手动刷新工具：结果只显示在行里，不弹通知
        int notices = a.Notifications.Count;
        await a.UiAsync("rows", "more", "refresh", "l:echo-stdio");
        await WaitAsync(() => Str(a.Row("l:echo-stdio"), "subtitle") == "1 个工具", "A 手动刷新 echo-stdio 的工具", a);
        Assert.Equal(notices, a.Notifications.Count);
        a.Snapshot(ShotDir, "a-local");
        // 默认筛选“全部”；工具栏不随筛选变化（没有调用记录按钮，“添加”始终在）
        Assert.Equal("all", Str(ToolbarItem(a, "tab"), "value"));
        string toolbarAll = ToolbarKeys(a);
        Assert.Equal("summary,tab,search,btn_refresh,btn_settings,btn_devices,btn_add", toolbarAll);
        await a.UiAsync("tab", "change", "network");
        await WaitAsync(() => Str(ToolbarItem(a, "tab"), "value") == "network", "A 切换到组网", a);
        Assert.Equal(toolbarAll, ToolbarKeys(a));
        await a.UiAsync("tab", "change", "local");
        await WaitAsync(() => Str(ToolbarItem(a, "tab"), "value") == "local", "A 切换到本机", a);
        Assert.Equal(toolbarAll, ToolbarKeys(a));
        await a.UiAsync("tab", "change", "all");

        // ---- 未共享：B 的组网列表为空；设备表里能看到 A ----
        await b.UiAsync("tab", "change", "network");
        await b.UiAsync("btn_devices");
        await WaitAsync(() => DeviceRow(b, aid) is { } r && Str(r, "status") == "未共享" && Str(r, "can_share") == "True", "B 的设备表列出 A（未共享）", b);
        Assert.Empty(Rows(b));
        b.Snapshot(ShotDir, "b-devices");

        // ---- 共享（配对）：B 发起 → A 同意，之后长期有效 ----
        await b.UiAsync("devices_table", "share", null, aid);
        await WaitAsync(() => a.HasSection("consent"), "A 弹出共享请求", a);
        a.Snapshot(ShotDir, "a-consent");
        await a.UiAsync("btn_accept");
        await WaitAsync(() => b.Notified("已与 devA 共享 MCP"), "B 共享成功", b);
        await WaitAsync(() => a.Notified("已与 devB 共享 MCP"), "A 记录共享", a);
        await WaitAsync(() => Str(DeviceRow(b, aid), "status") == "双向共享", "B 设备表显示双向共享", b);
        await b.UiAsync("devices", "dismiss");
        await WaitAsync(() => Str(b.Row($"r:{aid}/local-http"), "ra") == "apps" && b.Row($"r:{aid}/node") is not null
                              && Str(b.Row($"r:{aid}/echo-stdio"), "subtitle") == "devA · 1 个工具", "B 看到 A 的全部服务与工具", b);
        b.Snapshot(ShotDir, "b-network");
        int httpPort = MountPortOf(b.Row($"r:{aid}/local-http"));
        Assert.InRange(httpPort, 65001, 65535); // 原端口不在组网端口段内：在段内分配
        int echoPort = MountPortOf(b.Row($"r:{aid}/echo-stdio"));
        Assert.InRange(echoPort, 65001, 65535);

        // ---- 写入 B 的 Claude Code：挂载到 127.0.0.1，经挂载访问时自动带上配对密钥 ----
        await b.UiAsync("rows", "check", new { column = "claude", @checked = true }, $"r:{aid}/local-http");
        await WaitAsync(() => b.Notified("已写入 Claude Code：local-http-deva"), "B 写入 Claude Code", b);
        var bClaude = JsonNode.Parse(File.ReadAllText(Path.Combine(b.AppHome, ".claude.json")))!;
        Assert.Equal(3, (int)bClaude["numStartups"]!);
        string mountUrl = (string)bClaude["mcpServers"]!["local-http-deva"]!["url"]!;
        output.WriteLine("mount url: " + mountUrl);
        Assert.StartsWith("http://127.0.0.1:", mountUrl);
        var viaMount = await McpClient.ProbeHttpAsync(mountUrl, null, McpTransport.Http, TimeSpan.FromSeconds(15), default);
        Assert.True(viaMount.Ok, "经挂载探测失败：" + viaMount.Error);
        Assert.Equal(2, viaMount.Tools.Count);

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

        // ---- stdio 服务：挂载后直接调用（共享后不再逐个申请） ----
        await b.UiAsync("rows", "more", "mount", $"r:{aid}/echo-stdio");
        // 同一台电脑上该端口已被“设备 A”（127.0.0.2）占用，所以顺延；两台真实设备时是同端口
        await WaitAsync(() => b.Notified("已挂载到 http://127.0.0.1:"), "B 挂载 echo-stdio 到 127.0.0.1", b);
        string echoMount = b.Notifications.Last(n => n.StartsWith("已挂载到 ", StringComparison.Ordinal))["已挂载到 ".Length..];
        Assert.Contains("echo:你好 hi", await CallEchoAsync(echoMount));

        // ---- 没有密钥：未装插件的设备（127.0.0.4）与不经挂载直连的 B 都是 403，不弹确认 ----
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync($"http://127.0.0.2:{echoPort}/mcp", "127.0.0.4"));
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync($"http://127.0.0.2:{echoPort}/mcp", "127.0.0.3"));
        Assert.Equal(HttpStatusCode.Forbidden, await DirectInitializeAsync($"http://127.0.0.2:{httpPort}/mcp", "127.0.0.3"));
        Assert.False(a.HasSection("consent"));

        // ---- A 暂停与 B 的共享：B 暂时不能使用 A 的服务；恢复后继续 ----
        await a.UiAsync("btn_devices");
        await WaitAsync(() => Str(DeviceRow(a, bid), "status") == "双向共享", "A 设备表显示双向共享", a);
        a.Snapshot(ShotDir, "a-devices");
        await a.UiAsync("devices_table", "pause", null, bid);
        await WaitAsync(() => Str(DeviceRow(a, bid), "status").StartsWith("已暂停"), "A 暂停与 B 的共享", a);
        var paused = await McpClient.ProbeHttpAsync(mountUrl, null, McpTransport.Http, TimeSpan.FromSeconds(10), default);
        Assert.False(paused.Ok);
        Assert.Contains("403", paused.Error);
        await b.UiAsync("btn_refresh");
        await b.UiAsync("btn_devices");
        await WaitAsync(() => Str(DeviceRow(b, aid), "status") == "对方已暂停", "B 看到对方已暂停", b);
        await b.UiAsync("devices", "dismiss");
        await a.UiAsync("devices_table", "resume", null, bid);
        await WaitAsync(() => Str(DeviceRow(a, bid), "status") == "双向共享", "A 恢复共享", a);
        Assert.True((await McpClient.ProbeHttpAsync(mountUrl, null, McpTransport.Http, TimeSpan.FromSeconds(10), default)).Ok);
        await a.UiAsync("devices", "dismiss");

        // ---- B 刷新 A 的服务的工具：经组网直接连接（带配对密钥）读取，显示在行里 ----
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
        // HTTP 服务的“⋯”菜单里有登录
        Assert.Contains(a.Row("l:added-http")!.Value.GetProperty("menus").GetProperty("more").EnumerateArray(),
            m => m.TryGetProperty("id", out var mid) && mid.GetString() == "login");
        // 已经是勾选状态：再次勾选不重复写入
        string before = File.ReadAllText(codexPath);
        await a.UiAsync("rows", "check", new { column = "codex", @checked = true }, "l:added-http");
        await Task.Delay(300);
        Assert.Equal(before, File.ReadAllText(codexPath));
        // 设置里取消显示 Codex：勾选列不再有 Codex；再打开恢复
        await a.UiAsync("st_apps", "change", new[] { "claude", "gemini", "cursor", "vscode", "windsurf", "opencode", "claude-desktop" });
        await WaitAsync(() => Checked(a.Row("l:added-http"), "codex") is null && Checked(a.Row("l:added-http"), "claude") is not null, "设置中隐藏 Codex 勾选列", a);
        await a.UiAsync("st_apps", "change", new[] { "claude", "codex", "gemini", "cursor", "vscode", "windsurf", "opencode", "claude-desktop" });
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

        // ---- 取消共享：通知对方，B 删除挂载与写入应用的条目 ----
        await b.UiAsync("devices_table", "unpair", null, aid);
        await WaitAsync(() => a.Notified("devB 取消了 MCP 共享"), "A 收到取消共享", a);
        await WaitAsync(() => !File.ReadAllText(Path.Combine(b.AppHome, ".claude.json")).Contains("local-http-deva"), "B 的 Claude Code 不再有 local-http-deva", b);
        await WaitAsync(() => Rows(b).Count == 0, "B 组网列表清空", b);

        // ---- 完全信任：只有 B 信任时自动共享被 A 静默拒绝（A 不弹窗）；A 也信任后无需配对即可使用 ----
        await b.SetTrustedAsync(true);
        await b.UiAsync("btn_refresh");
        await b.UiAsync("btn_devices");
        await WaitAsync(() => Str(DeviceRow(b, aid), "status") == "未共享 · 对方没有信任该网络", "B 自动共享被 A 静默拒绝", b);
        Assert.False(a.HasSection("consent"));
        await b.UiAsync("devices", "dismiss");
        await a.SetTrustedAsync(true);
        await b.UiAsync("btn_refresh");
        await WaitAsync(() => Str(b.Row($"r:{aid}/echo-stdio"), "ra") == "apps", "A 信任后 B 无需配对即可看到服务", b);
        Assert.Equal(HttpStatusCode.OK, await DirectInitializeAsync($"http://127.0.0.2:{echoPort}/mcp", "127.0.0.4"));
        b.Snapshot(ShotDir, "b-network-trusted");
        // “全部”：本机（绿色）与组网（蓝色）在同一列表
        await b.UiAsync("tab", "change", "all");
        await WaitAsync(() => Str(b.Row("c:node"), "dot") == "success" && Str(b.Row($"r:{aid}/echo-stdio"), "dot") == "accent", "B 的“全部”同时列出本机与组网", b);
        b.Snapshot(ShotDir, "b-all");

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

    /// <summary>组网列表行“更多”菜单里“挂载到 127.0.0.1:端口”的端口（与对方服务的端口相同）。</summary>
    private static int MountPortOf(JsonElement? row)
    {
        Assert.NotNull(row);
        foreach (var item in row.Value.GetProperty("menus").GetProperty("more").EnumerateArray())
        {
            if (item.TryGetProperty("id", out var id) && id.GetString() == "mount")
                return int.Parse(System.Text.RegularExpressions.Regex.Match(item.GetProperty("label").GetString()!, @":(\d+)$").Groups[1].Value);
        }
        throw new Xunit.Sdk.XunitException("没有挂载菜单项");
    }

    private static JsonElement? DeviceRow(McpShareFakeHost host, string deviceId)
    {
        if (!host.Values.TryGetValue("devices_table", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
        foreach (var r in rows.EnumerateArray())
        {
            if (r.TryGetProperty("id", out var id) && id.GetString() == deviceId) return r.Clone();
        }
        return null;
    }

    private static List<JsonElement> Rows(McpShareFakeHost host) =>
        host.Values.TryGetValue("rows", out var rows) && rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray().Select(r => r.Clone()).ToList() : [];

    private static async Task<string> CallEchoAsync(string url)
    {
        await using var t = new StreamableHttpClientTransport(url, null);
        await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), default);
        await t.NotifyAsync("notifications/initialized", null, default);
        var call = await t.RequestAsync("tools/call", new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = "你好 hi" } }, default);
        return call.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>从指定源地址直接（不经挂载、不带密钥）发 initialize。</summary>
    private static async Task<HttpStatusCode> DirectInitializeAsync(string url, string sourceIp)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonRpc.Request(1, "initialize", McpClient.ClientInitializeParams()).ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.ParseAdd("application/json, text/event-stream");
        req.Options.Set(McpClient.LocalBind, IPAddress.Parse(sourceIp));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var resp = await McpClient.Http.SendAsync(req, cts.Token);
        return resp.StatusCode;
    }
}
