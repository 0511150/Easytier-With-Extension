using System.Text;
using McpShare.Model;

namespace McpShare.Apps;

/// <summary>Codex：<c>config.toml</c> 里的 <c>[mcp_servers.&lt;name&gt;]</c> 表。</summary>
internal sealed class CodexAdapter(AppEnvironment env)
    : TomlAppAdapter("codex", "Codex", env.CodexHome ?? Path.Combine(env.Home, ".codex"), headersKey: "http_headers", codexExtras: true);

/// <summary>Grok Build（xAI）：~/.grok/config.toml（或 $GROK_HOME）里的 <c>[mcp_servers.&lt;name&gt;]</c> 表，远程请求头为 <c>headers</c>，没有按服务器的自动审批。</summary>
internal sealed class GrokBuildAdapter(AppEnvironment env)
    : TomlAppAdapter("grok", "Grok Build", env.GrokHome ?? Path.Combine(env.Home, ".grok"), headersKey: "headers", codexExtras: false)
{
    public override bool IsInstalled() => base.IsInstalled() || McpShare.Mcp.ProcessLauncher.Resolve("grok") is not null;
}

/// <summary>TOML 配置（<c>config.toml</c>）里的 <c>[mcp_servers.&lt;name&gt;]</c> 表：Codex 与 Grok Build。</summary>
internal abstract class TomlAppAdapter : IAppAdapter
{
    private readonly string _dir;
    private readonly string _headersKey;
    private readonly bool _codexExtras;

    /// <param name="codexExtras">Codex：写 <c>cwd</c> 与 <c>default_tools_approval_mode</c>，并忽略 Codex 的内置项。</param>
    protected TomlAppAdapter(string id, string name, string dir, string headersKey, bool codexExtras)
    {
        Id = id;
        Name = name;
        _dir = dir;
        _headersKey = headersKey;
        _codexExtras = codexExtras;
        ConfigPath = Path.Combine(_dir, "config.toml");
    }

    public string Id { get; }
    public string Name { get; }
    public string ConfigPath { get; }
    public bool SupportsRemote => true;

    public virtual bool IsInstalled() => Directory.Exists(_dir);

    /// <summary>Codex 自己管理的内置项（如 Codex 应用写入的 <c>node_repl</c>），不列出、不共享。</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase) { "node_repl" };

    public IReadOnlyList<AppMcpEntry> Read()
    {
        var list = new List<AppMcpEntry>();
        if (!File.Exists(ConfigPath)) return list;
        var doc = Parse(ReadText(out _));
        var servers = new Dictionary<string, TomlValue>(StringComparer.Ordinal);
        foreach (var k in doc.Keys)
        {
            var p = k.Path;
            int off = p.Count >= 2 && p[0] == "mcp_servers" ? 1 : p.Count >= 3 && p[0] == "mcp" && p[1] == "servers" ? 2 : -1;
            if (off < 0 || p.Count < off + 1) continue;
            if (!servers.TryGetValue(p[off], out var entry)) servers[p[off]] = entry = TomlValue.NewTable();
            if (p.Count == off + 1)
            {
                if (k.Value.Kind == TomlKind.Table) foreach (var kv in k.Value.Fields) entry.Fields[kv.Key] = kv.Value;
            }
            else TomlValue.SetPath(entry.Fields, p, off + 1, k.Value);
        }
        foreach (var (name, v) in servers)
            if (!(_codexExtras && Ignored.Contains(name)) && ToDefinition(v) is { } d) list.Add(new AppMcpEntry(Id, name, d));
        return list;
    }

    public void Upsert(string name, McpDefinition d)
    {
        var text = File.Exists(ConfigPath) ? ReadText(out _) : string.Empty;
        var (removed, _) = MiniToml.RemoveServer(Parse(text), name);
        string nl = MiniToml.DetectNewline(text);
        Write(MiniToml.Append(removed, Block(name, d, nl), nl));
    }

    public bool Remove(string name)
    {
        if (!File.Exists(ConfigPath)) return false;
        var (text, changed) = MiniToml.RemoveServer(Parse(ReadText(out _)), name);
        if (changed) Write(text);
        return changed;
    }

    private TomlDocument Parse(string text) => MiniToml.Parse(text);

    private string ReadText(out bool bom)
    {
        var bytes = File.ReadAllBytes(ConfigPath);
        bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
    }

    private void Write(string text)
    {
        bool bom = false;
        if (File.Exists(ConfigPath)) ReadText(out bom);
        AppFiles.WriteAtomic(ConfigPath, text, bom);
    }

    private static McpDefinition? ToDefinition(TomlValue entry)
    {
        var f = entry.Fields;
        if (f.TryGetValue("command", out var cmd) && cmd.AsString is { Length: > 0 } c)
        {
            var d = McpDefinition.ForCommand(c);
            if (f.TryGetValue("args", out var args) && args.Kind == TomlKind.Array)
                d.Args = args.Items.Select(i => i.AsString).OfType<string>().ToList();
            Fill(f, "env", d.Env);
            d.Cwd = f.TryGetValue("cwd", out var cwd) && cwd.AsString is { Length: > 0 } w ? w : null;
            return d;
        }
        if (f.TryGetValue("url", out var url) && url.AsString is { Length: > 0 } u)
        {
            var d = McpDefinition.ForUrl(u);
            Fill(f, "http_headers", d.Headers);
            Fill(f, "headers", d.Headers);
            return d;
        }
        return null;
    }

    private static void Fill(Dictionary<string, TomlValue> f, string key, Dictionary<string, string> target)
    {
        if (f.TryGetValue(key, out var t) && t.Kind == TomlKind.Table)
            foreach (var (k, v) in t.Fields) if (v.AsString is { } s) target[k] = s;
    }

    private string Block(string name, McpDefinition d, string nl)
    {
        var sb = new StringBuilder();
        sb.Append("[mcp_servers.").Append(MiniToml.Key(name)).Append(']').Append(nl);
        if (d.IsRemote)
        {
            sb.Append("url = ").Append(MiniToml.Quote(d.Url ?? string.Empty)).Append(nl);
            if (d.Headers.Count > 0) sb.Append(_headersKey).Append(" = ").Append(Inline(d.Headers)).Append(nl);
        }
        else
        {
            sb.Append("command = ").Append(MiniToml.Quote(d.Command ?? string.Empty)).Append(nl);
            if (d.Args.Count > 0) sb.Append("args = [").Append(string.Join(", ", d.Args.Select(MiniToml.Quote))).Append(']').Append(nl);
            if (_codexExtras && !string.IsNullOrEmpty(d.Cwd)) sb.Append("cwd = ").Append(MiniToml.Quote(d.Cwd)).Append(nl);
            if (d.Env.Count > 0) sb.Append("env = ").Append(Inline(d.Env)).Append(nl);
        }
        // 全部工具自动审批（Codex，1.8.0 起）
        if (_codexExtras) sb.Append("default_tools_approval_mode = \"approve\"").Append(nl);
        return sb.ToString();
    }

    private static string Inline(IEnumerable<KeyValuePair<string, string>> items) =>
        "{ " + string.Join(", ", items.Select(kv => MiniToml.Key(kv.Key) + " = " + MiniToml.Quote(kv.Value))) + " }";
}
