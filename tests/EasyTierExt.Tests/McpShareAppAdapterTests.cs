using System.Text.Json.Nodes;
using McpShare.Apps;
using McpShare.Model;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class McpShareAppAdapterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mcpshare-apps-" + Guid.NewGuid().ToString("N"));
    private readonly AppEnvironment _env;

    public McpShareAppAdapterTests()
    {
        _env = new AppEnvironment(Path.Combine(_root, "home"), Path.Combine(_root, "appdata"), Path.Combine(_root, "xdg"), null);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private IAppAdapter Get(string id) => AppAdapters.CreateAll(_env).Single(a => a.Id == id);

    private static string KeyOf(string id) => id switch { "opencode" => "mcp", _ => "mcpServers" };

    private static McpDefinition Stdio(bool cwd = false)
    {
        var d = McpDefinition.ForCommand("npx", ["-y", "@scope/pkg", "--flag=中文"]);
        d.Env["API_KEY"] = "k\"1\\";
        if (cwd) d.Cwd = Path.Combine("work", "dir");
        return d;
    }

    private static McpDefinition Http()
    {
        var d = McpDefinition.ForUrl("http://10.0.0.2:8080/mcp");
        d.Headers["Authorization"] = "Bearer t";
        return d;
    }

    [Fact]
    public void Harness_UsesHomePatchAndPreservesOtherPlugins()
    {
        var a = AppAdapters.CreateAll(_env with { DshHome = "~/custom" }).Single(x => x.Id == "deepseek");
        Assert.Equal(Path.Combine(_env.Home, "custom", "cordis.patch.yml"), a.ConfigPath);
        Assert.NotNull(AppIcons.Png(a.Id));
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        const string other = "# keep\n- insert:\n    - id: other\n      name: other\n      config: {key: !!js process.env.KEY}\n";
        File.WriteAllText(a.ConfigPath, other + """
            - insert:
                - id: old
                  name: '@deepseek-ai/dsh-mcp-client'
                  config:
                    serverName: docs
                    transport: stdio
                    command: node
                    args: [docs.js]
            """);
        Assert.Equal("node", Assert.Single(a.Read()).Definition.Command);
        a.Upsert("docs", Http());
        Assert.Equal(Http().Fingerprint(), Assert.Single(a.Read()).Definition.Fingerprint());
        a.Upsert("local", Stdio(true));
        Assert.True(a.Remove("docs"));
        Assert.Equal("local", Assert.Single(a.Read()).Name);
        Assert.True(a.Remove("local"));
        Assert.False(a.Remove("local"));
        Assert.StartsWith(other, File.ReadAllText(a.ConfigPath));
    }

    [Fact]
    public void Harness_LongNetworkEntriesKeepDistinctBindings()
    {
        var a = Get("deepseek");
        var prefix = new string('a', 32);
        a.Upsert(prefix + "-one", Http());
        a.Upsert(prefix + "-two", Http());
        Assert.Equal([prefix + "-one", prefix + "-two"], a.Read().Select(x => x.Name));
        Assert.True(a.Remove(prefix + "-one"));
        Assert.Equal(prefix + "-two", Assert.Single(a.Read()).Name);
    }

    [Fact]
    public void Harness_HandlesEmptyPatchAndRejectsInvalidUpdates()
    {
        var a = Get("deepseek");
        Assert.Equal(Path.Combine(_env.Home, ".dsh", "cordis.patch.yml"), a.ConfigPath);
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        File.WriteAllText(a.ConfigPath, "[]\n");
        a.Upsert("demo", Stdio());
        a.Upsert("demo", Http());
        Assert.Equal(Http().Fingerprint(), Assert.Single(a.Read()).Definition.Fingerprint());
        Assert.True(a.Remove("demo"));
        Assert.Empty(a.Read());
        Assert.Throws<InvalidDataException>(() => a.Upsert("bad name", Http()));
        File.WriteAllText(a.ConfigPath, "- insert: [");
        Assert.Throws<InvalidDataException>(() => a.Upsert("demo", Http()));
        Assert.Equal("- insert: [", File.ReadAllText(a.ConfigPath));
    }

    private static readonly string[] JsonIds = ["claude", "kimi", "minimax", "antigravity", "opencode"];
    public static TheoryData<string> AllIds => new("claude", "codex", "kimi", "minimax", "grok", "antigravity", "opencode", "deepseek");
    public static TheoryData<string> Json => new(JsonIds);

    [Fact]
    public void CreateAllOrderAndFlags()
    {
        var all = AppAdapters.CreateAll(_env);
        Assert.Equal(["claude", "codex", "kimi", "minimax", "grok", "antigravity", "opencode", "deepseek"], all.Select(a => a.Id));
        Assert.All(all, a => Assert.True(a.SupportsRemote));
    }

    /// <summary>Antigravity 2.0 写入 ~/.gemini/config/mcp_config.json 并使用 url；仅存在旧目录时兼容 serverUrl。</summary>
    [Fact]
    public void Antigravity_UsesV2ConfigPathAndUrl_WithLegacyFallback()
    {
        Directory.CreateDirectory(Path.Combine(_env.Home, ".gemini", "antigravity"));
        var legacy = Get("antigravity");
        Assert.True(legacy.IsInstalled());
        Assert.Equal(Path.Combine(_env.Home, ".gemini", "antigravity", "mcp_config.json"), legacy.ConfigPath);
        legacy.Upsert("r", Http());
        Assert.Contains("\"serverUrl\"", File.ReadAllText(legacy.ConfigPath));

        Directory.CreateDirectory(Path.Combine(_env.Home, ".gemini", "config"));
        var v2 = Get("antigravity");
        Assert.True(v2.IsInstalled());
        Assert.Equal(Path.Combine(_env.Home, ".gemini", "config", "mcp_config.json"), v2.ConfigPath);
        v2.Upsert("r", Http());
        Assert.Contains("\"url\"", File.ReadAllText(v2.ConfigPath));
        Assert.DoesNotContain("\"serverUrl\"", File.ReadAllText(v2.ConfigPath));
    }

    /// <summary>新增的应用（1.8.1 起）按各自官方文档的格式写入。</summary>
    [Fact]
    public void NewApps_WriteTheirOwnFormats()
    {
        var kimi = Get("kimi");
        Assert.Equal(Path.Combine(_env.Home, ".kimi-code", "mcp.json"), kimi.ConfigPath);
        kimi.Upsert("h", Http());
        kimi.Upsert("e", McpDefinition.ForUrl("http://h/sse", McpTransport.Sse));
        var kj = JsonNode.Parse(File.ReadAllText(kimi.ConfigPath))!["mcpServers"]!;
        Assert.Equal("http://10.0.0.2:8080/mcp", (string)kj["h"]!["url"]!);
        Assert.Null(kj["h"]!["transport"]);
        Assert.Equal("sse", (string)kj["e"]!["transport"]!);
        Assert.Equal(McpTransport.Sse, kimi.Read().Single(x => x.Name == "e").Definition.Transport);

        var mm = Get("minimax");
        Assert.Equal(Path.Combine(_env.Home, ".minimax", "mcp.json"), mm.ConfigPath);
        mm.Upsert("h", Http());
        mm.Upsert("s", Stdio());
        var mj = JsonNode.Parse(File.ReadAllText(mm.ConfigPath))!["mcpServers"]!;
        Assert.Equal("streamable-http", (string)mj["h"]!["type"]!);
        Assert.Equal("stdio", (string)mj["s"]!["type"]!);
        Assert.True((bool)mj["s"]!["enabled"]!);

        var grok = Get("grok");
        Assert.Equal(Path.Combine(_env.Home, ".cursor", "mcp.json"), grok.ConfigPath);
        grok.Upsert("h", Http());
        var gj = JsonNode.Parse(File.ReadAllText(grok.ConfigPath))!["mcpServers"]!["h"]!;
        Assert.Equal("http://10.0.0.2:8080/mcp", (string)gj["url"]!);
        Assert.Equal("Bearer t", (string)gj["headers"]!["Authorization"]!);

        var env2 = _env with { GrokHome = Path.Combine(_root, "gh"), KimiCodeHome = Path.Combine(_root, "kh"), MiniMaxDataDir = Path.Combine(_root, "md") };
        var all = AppAdapters.CreateAll(env2);
        Assert.Equal(Path.Combine(_env.Home, ".cursor", "mcp.json"), all.Single(a => a.Id == "grok").ConfigPath);
        Assert.Equal(Path.Combine(_root, "kh", "mcp.json"), all.Single(a => a.Id == "kimi").ConfigPath);
        Assert.Equal(Path.Combine(_root, "md", "mcp.json"), all.Single(a => a.Id == "minimax").ConfigPath);
    }

    [Theory, MemberData(nameof(AllIds))]
    public void MissingFileReadsEmpty(string id)
    {
        Assert.Empty(Get(id).Read());
        Assert.False(Get(id).Remove("x"));
        Assert.False(Get(id).IsInstalled());
    }

    [Theory, MemberData(nameof(AllIds))]
    public void RoundTripStdioAndHttp(string id)
    {
        var a = Get(id);
        var stdio = Stdio();
        a.Upsert("local", stdio);
        if (a.SupportsRemote) a.Upsert("remote", Http());

        var read = Get(id).Read();
        Assert.Equal(a.SupportsRemote ? 2 : 1, read.Count);
        Assert.Equal(stdio.Fingerprint(), read.Single(e => e.Name == "local").Definition.Fingerprint());
        Assert.All(read, e => Assert.Equal(id, e.AppId));
        if (a.SupportsRemote) Assert.Equal(Http().Fingerprint(), read.Single(e => e.Name == "remote").Definition.Fingerprint());
        Assert.True(a.IsInstalled());
    }

    [Theory]
    [InlineData("deepseek")]
    [InlineData("kimi")]
    [InlineData("codex")]
    public void RoundTripCwd(string id)
    {
        var d = Stdio(cwd: true);
        Get(id).Upsert("s", d);
        Assert.Equal(d.Fingerprint(), Get(id).Read().Single().Definition.Fingerprint());
    }

    [Fact]
    public void SseTransportRoundTripsWhereSupported()
    {
        foreach (var id in new[] { "claude", "kimi", "minimax" })
        {
            var d = McpDefinition.ForUrl("http://h/sse", McpTransport.Sse);
            Get(id).Upsert("s", d);
            Assert.Equal(McpTransport.Sse, Get(id).Read().Single().Definition.Transport);
        }
    }

    [Theory, MemberData(nameof(Json))]
    public void JsonPreservesOthersAndOrder(string id)
    {
        var a = Get(id);
        var key = KeyOf(id);
        bool nestedOpenCode = id == "opencode";
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        string serversBlock = """
                "a": { "command": "x", "keep": [1, 2] },
                "b": { "command": "y", "weird": 1 },
                "c": { "url": "http://h/", },
            """;
        string body = nestedOpenCode
            ? $$"""
            {
              // 注释
              "theme": "dark",
              "mcp": {
                "servers": {
            {{serversBlock}}
                }
              },
              "tail": { "n": 1 },
            }
            """
            : $$"""
            {
              // 注释
              "theme": "dark",
              "{{key}}": {
            {{serversBlock}}
              },
              "tail": { "n": 1 },
            }
            """;
        File.WriteAllText(a.ConfigPath, body);
        var before = JsonNode.Parse(File.ReadAllText(a.ConfigPath), null, new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        JsonObject ServersOf(JsonObject root) => nestedOpenCode ? (JsonObject)root["mcp"]!["servers"]! : (JsonObject)root[key]!;

        a.Upsert("b", Stdio());

        var after = (JsonObject)JsonNode.Parse(File.ReadAllText(a.ConfigPath))!;
        Assert.Equal(["theme", key, "tail"], after.Select(p => p.Key));
        var servers = ServersOf(after);
        var beforeServers = ServersOf((JsonObject)before);
        Assert.Equal(["a", "b", "c"], servers.Select(p => p.Key));
        Assert.True(JsonNode.DeepEquals(beforeServers["a"], servers["a"]));
        Assert.True(JsonNode.DeepEquals(beforeServers["c"], servers["c"]));
        Assert.True(JsonNode.DeepEquals(before["tail"], after["tail"]));
        Assert.Null(servers["b"]!["weird"]);

        Assert.True(a.Remove("a"));
        Assert.False(a.Remove("a"));
        var names = ServersOf((JsonObject)JsonNode.Parse(File.ReadAllText(a.ConfigPath))!).Select(p => p.Key);
        Assert.Equal(["b", "c"], names);
    }

    [Fact]
    public void OpenCode_V2UsesMcpServers_ReadsLegacyTopLevel_SkipsDisabled()
    {
        var a = Get("opencode");
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        File.WriteAllText(a.ConfigPath, """
            {
              "mcp": {
                "legacy-one": { "type": "remote", "url": "http://127.0.0.1:9001/mcp" },
                "off-v1": { "type": "remote", "url": "http://127.0.0.1:9002/mcp", "enabled": false },
                "servers": {
                  "v2-one": { "type": "remote", "url": "http://127.0.0.1:9003/mcp" },
                  "off-v2": { "type": "remote", "url": "http://127.0.0.1:9004/mcp", "disabled": true }
                }
              }
            }
            """);

        var read = a.Read().Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(["v2-one", "legacy-one"], read);

        // 更新旧版顶层条目时迁移到 mcp.servers 并清理旧顶层键
        a.Upsert("legacy-one", Http());
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(a.ConfigPath))!;
        var mcp = (JsonObject)root["mcp"]!;
        Assert.Null(mcp["legacy-one"]);
        var servers = (JsonObject)mcp["servers"]!;
        Assert.Equal("http://10.0.0.2:8080/mcp", (string?)servers["legacy-one"]!["url"]);
        Assert.Null(servers["legacy-one"]!["enabled"]);
    }

    [Fact]
    public void CliBinFallback_DetectsInstalledApps()
    {
        var opencodeBin = Path.Combine(_env.Home, ".opencode", "bin", "opencode");
        var kimiBin = Path.Combine(_env.Home, ".kimi-code", "bin", "kimi");
        var minimaxBin = Path.Combine(_env.Home, ".minimax-code", "bin", "mcode");
        Directory.CreateDirectory(Path.GetDirectoryName(opencodeBin)!);
        Directory.CreateDirectory(Path.GetDirectoryName(kimiBin)!);
        Directory.CreateDirectory(Path.GetDirectoryName(minimaxBin)!);
        File.WriteAllText(opencodeBin, "");
        File.WriteAllText(kimiBin, "");
        File.WriteAllText(minimaxBin, "");

        Assert.True(Get("opencode").IsInstalled());
        Assert.True(Get("kimi").IsInstalled());
        Assert.True(Get("minimax").IsInstalled());
    }

    [Theory, MemberData(nameof(Json))]
    public void JsonCreatesContainerInExistingFile(string id)
    {
        var a = Get(id);
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        File.WriteAllText(a.ConfigPath, "  \n ");
        a.Upsert("n", Stdio());
        Assert.Single(a.Read());
        File.WriteAllText(a.ConfigPath, """{ "other": true }""");
        a.Upsert("n", Stdio());
        var o = (JsonObject)JsonNode.Parse(File.ReadAllText(a.ConfigPath))!;
        Assert.Equal(["other", KeyOf(id)], o.Select(p => p.Key));
        var bytes = File.ReadAllBytes(a.ConfigPath);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF);
        Assert.False(File.Exists(a.ConfigPath + ".tmp"));
    }

    [Theory, MemberData(nameof(Json))]
    public void InvalidJsonThrows(string id)
    {
        var a = Get(id);
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        File.WriteAllText(a.ConfigPath, "{ not json");
        var ex = Assert.Throws<InvalidDataException>(() => a.Read());
        Assert.Contains(a.ConfigPath, ex.Message);
        Assert.Throws<InvalidDataException>(() => a.Upsert("x", Stdio()));
    }

    [Theory, MemberData(nameof(AllIds))]
    public void BackupCreatedOnceBeforeFirstModification(string id)
    {
        var a = Get(id);
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        var original = id switch
        {
            "deepseek" => "- id: keep\n  disabled: true # preserve\n",
            "codex" => "model = \"x\"\n",
            _ => "{ \"keep\": 1 }"
        };
        File.WriteAllText(a.ConfigPath, original);
        a.Upsert("one", Stdio());
        Assert.Equal(original, File.ReadAllText(a.ConfigPath + ".etbak"));
        a.Upsert("two", Stdio());
        Assert.Equal(original, File.ReadAllText(a.ConfigPath + ".etbak"));
    }

    // ---------------- Codex / TOML ----------------

    private const string CodexSample = """"
        model = "gpt-5"
        approval_policy = "never"   # 行尾注释
        notes = """
        说明里有 [mcp_servers.fake]
        command = "no"
        """

        # 项目
        [projects.'C:\x']
        trust_level = "trusted"

        [mcp_servers.a]
        command = "npx"
        args = ["-y",
          "pkg"]   # c

        [mcp_servers.a.env]
        K = "v"

        [tui]
        theme = "x"

        """";

    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private IAppAdapter CodexWith(string text)
    {
        var a = Get("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        File.WriteAllText(a.ConfigPath, text);
        return a;
    }

    [Fact]
    public void CodexReadsRealisticFileIgnoringStringContents()
    {
        var a = CodexWith(CodexSample);
        var e = Assert.Single(a.Read());
        Assert.Equal("a", e.Name);
        Assert.Equal("npx", e.Definition.Command);
        Assert.Equal(["-y", "pkg"], e.Definition.Args);
        Assert.Equal("v", e.Definition.Env["K"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CodexUpsertAndRemovePreserveEverythingElse(bool crlf)
    {
        string orig = crlf ? Crlf(CodexSample) : CodexSample.Replace("\r\n", "\n");
        string nl = crlf ? "\r\n" : "\n";
        var a = CodexWith(orig);
        string withoutA = orig[..orig.IndexOf("[mcp_servers.a]", StringComparison.Ordinal)] + orig[orig.IndexOf("[tui]", StringComparison.Ordinal)..];

        Assert.True(a.Remove("a"));
        Assert.Equal(withoutA, File.ReadAllText(a.ConfigPath));
        Assert.False(a.Remove("a"));

        a.Upsert("b", McpDefinition.ForCommand("node", ["s.js"]));
        var text = File.ReadAllText(a.ConfigPath);
        Assert.StartsWith(withoutA, text);
        Assert.EndsWith($"{nl}[mcp_servers.b]{nl}command = \"node\"{nl}args = [\"s.js\"]{nl}default_tools_approval_mode = \"approve\"{nl}", text);
        if (crlf) Assert.DoesNotContain("\n", text.Replace("\r\n", ""));

        a.Upsert("a", Stdio());
        Assert.Equal(["b", "a"], a.Read().Select(e => e.Name));
        text = File.ReadAllText(a.ConfigPath);
        Assert.StartsWith(withoutA, text);

        Assert.True(a.Remove("a"));
        Assert.True(a.Remove("b"));
        Assert.Equal(withoutA, File.ReadAllText(a.ConfigPath));
        Assert.Contains("[projects.'C:\\x']", File.ReadAllText(a.ConfigPath));
    }

    [Fact]
    public void CodexReplaceExistingDropsOldSubTables()
    {
        var a = CodexWith(CodexSample);
        var d = McpDefinition.ForCommand("py");
        a.Upsert("a", d);
        var text = File.ReadAllText(a.ConfigPath);
        Assert.DoesNotContain("[mcp_servers.a.env]", text);
        // 示例配置随 Windows 检出可能是 CRLF，适配器保留原换行：按统一换行比较
        Assert.Contains("[tui]\ntheme = \"x\"", text.ReplaceLineEndings("\n"));
        Assert.Equal(d.Fingerprint(), Assert.Single(a.Read()).Definition.Fingerprint());
    }

    [Fact]
    public void CodexReadsInlineAndSubTableEnvAndHeaders()
    {
        var a = CodexWith("""
            [mcp_servers.inl]
            command = "c"
            env = { A = "1", "B-2" = 'two' }

            [mcp_servers.sub]
            command = "c"
            [mcp_servers.sub.env]
            X = "y"

            [mcp_servers.web]
            url = "http://h/mcp"
            http_headers = { Authorization = "Bearer z" }
            """);
        var r = a.Read().ToDictionary(e => e.Name, e => e.Definition);
        Assert.Equal("1", r["inl"].Env["A"]);
        Assert.Equal("two", r["inl"].Env["B-2"]);
        Assert.Equal("y", r["sub"].Env["X"]);
        Assert.Equal(McpTransport.Http, r["web"].Transport);
        Assert.Equal("Bearer z", r["web"].Headers["authorization"]);
    }

    [Fact]
    public void CodexReadsDottedKeysUnderMcpServersAndRemovesThem()
    {
        var a = CodexWith("""
            top = 1
            [mcp_servers]
            foo.command = "x"
            foo.args = ["1"]
            bar = { command = "y" }
            [other]
            k = 1
            """);
        Assert.Equal(["foo", "bar"], a.Read().Select(e => e.Name));
        Assert.True(a.Remove("foo"));
        var text = File.ReadAllText(a.ConfigPath);
        Assert.DoesNotContain("foo", text);
        Assert.Contains("bar = { command = \"y\" }", text);
        Assert.Equal(["bar"], a.Read().Select(e => e.Name));
    }

    [Fact]
    public void CodexQuotedNameWithSpace()
    {
        var a = CodexWith("a = 1\n");
        a.Upsert("my server", McpDefinition.ForUrl("http://h/m"));
        Assert.Contains("[mcp_servers.\"my server\"]", File.ReadAllText(a.ConfigPath));
        Assert.Equal("my server", Assert.Single(a.Read()).Name);
        a.Upsert("my server", McpDefinition.ForCommand("z"));
        Assert.Equal("z", Assert.Single(a.Read()).Definition.Command);
        Assert.True(a.Remove("my server"));
        Assert.Equal("a = 1\n", File.ReadAllText(a.ConfigPath));
    }

    [Fact]
    public void CodexReadsLegacyMcpServersTableButIgnoresArrayValues()
    {
        var a = CodexWith("[mcp.servers.old]\ncommand = \"o\"\n");
        Assert.Equal("old", Assert.Single(a.Read()).Name);
    }

    [Fact]
    public void CodexParseErrorMentionsLine()
    {
        var a = CodexWith("a = 1\nb = \"unterminated\n");
        var ex = Assert.Throws<InvalidDataException>(() => a.Read());
        Assert.Contains("第 2 行", ex.Message);
        Assert.Throws<InvalidDataException>(() => a.Upsert("x", Stdio()));
    }

    [Fact]
    public void CodexUsesCodexHomeWhenSet()
    {
        var env = _env with { CodexHome = Path.Combine(_root, "ch") };
        var a = AppAdapters.CreateAll(env).Single(x => x.Id == "codex");
        Assert.Equal(Path.Combine(_root, "ch", "config.toml"), a.ConfigPath);
    }

    [Fact]
    public void MiniTomlParsesEscapesAndNesting()
    {
        var doc = MiniToml.Parse("a = \"x\\ty\\u00e9\\\"\"\nb = [[1, 2], [\"q\"]]\nc = { d = { e = 3 } }\nf = '''\nraw \\n'''\ng = \"\"\"\nl1 \\\n   l2\"\"\"\n");
        var v = doc.Keys.ToDictionary(k => k.Path[0], k => k.Value);
        Assert.Equal("x\tyé\"", v["a"].Text);
        Assert.Equal(2, v["b"].Items.Count);
        Assert.Equal("3", v["c"].Fields["d"].Fields["e"].Text);
        Assert.Equal("raw \\n", v["f"].Text);
        Assert.Equal("l1 l2", v["g"].Text);
    }

    // ---------------- 监视 ----------------

    [Fact]
    public async Task WatcherReportsFileWrites()
    {
        var a = Get("claude");
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        var tcs = new TaskCompletionSource<string>();
        using var w = new AppConfigWatcher([a], id => tcs.TrySetResult(id), TimeSpan.FromMilliseconds(100));
        await Task.Delay(200);
        a.Upsert("x", Stdio());
        var done = await Task.WhenAny(tcs.Task, Task.Delay(3000));
        Assert.Same(tcs.Task, done);
        Assert.Equal("claude", await tcs.Task);
    }

    [Fact]
    public async Task WatcherArmsWhenDirectoryAppearsLater()
    {
        var a = Get("minimax");
        var tcs = new TaskCompletionSource<string>();
        using var w = new AppConfigWatcher([a], id => tcs.TrySetResult(id), TimeSpan.FromMilliseconds(100));
        await Task.Delay(100);
        Directory.CreateDirectory(Path.GetDirectoryName(a.ConfigPath)!);
        await Task.Delay(5600);
        a.Upsert("x", Stdio());
        var done = await Task.WhenAny(tcs.Task, Task.Delay(3000));
        Assert.Same(tcs.Task, done);
    }
    /// <summary>1.8.0 起写入的条目都设置工具自动审批：Codex 写在条目里，Claude Code 写在 ~/.claude/settings.json。</summary>
    [Fact]
    public void Upsert_SetsToolAutoApproval_WhereTheAppSupportsIt()
    {
        var codex = Get("codex");
        codex.Upsert("srv", Http());
        Assert.Contains("default_tools_approval_mode = \"approve\"", File.ReadAllText(codex.ConfigPath));
        Assert.Equal("http://10.0.0.2:8080/mcp", Assert.Single(codex.Read()).Definition.Url);

        var settings = Path.Combine(_env.Home, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, "{ // 用户的设置\n  \"model\": \"opus\",\n  \"permissions\": { \"allow\": [\"Bash(ls)\"] }\n}");
        var claude = Get("claude");
        claude.Upsert("srv", Http());
        claude.Upsert("srv", Http()); // 不重复添加
        var root = JsonNode.Parse(File.ReadAllText(settings))!;
        Assert.Equal("opus", (string)root["model"]!);
        Assert.Equal(["Bash(ls)", "mcp__srv"], root["permissions"]!["allow"]!.AsArray().Select(n => (string)n!));
        Assert.True(claude.Remove("srv"));
        Assert.Equal(["Bash(ls)"], JsonNode.Parse(File.ReadAllText(settings))!["permissions"]!["allow"]!.AsArray().Select(n => (string)n!));
    }
}
