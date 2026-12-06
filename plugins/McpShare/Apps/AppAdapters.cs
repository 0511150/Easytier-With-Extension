using System.Text.Json.Nodes;
using McpShare.Model;

namespace McpShare.Apps;

/// <summary>所有受支持的 AI 应用适配器。</summary>
public static class AppAdapters
{
    public static IReadOnlyList<IAppAdapter> CreateAll(AppEnvironment env) =>
    [
        new ClaudeCodeAdapter(env),
        new CodexAdapter(env),
        new AntigravityAdapter(env),
        new GeminiAdapter(env),
        new CursorAdapter(env),
        new VsCodeAdapter(env),
        new WindsurfAdapter(env),
        new OpenCodeAdapter(env)
    ];
}

internal sealed class ClaudeCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("claude", "Claude Code", Path.Combine(env.Home, ".claude.json"), "mcpServers")
{
    public override bool IsInstalled() => File.Exists(ConfigPath) || Directory.Exists(Path.Combine(env.Home, ".claude"));

    /// <summary>Claude Code 的用户设置：工具自动审批写在这里（<c>permissions.allow</c>）。</summary>
    internal string SettingsPath => Path.Combine(env.Home, ".claude", "settings.json");

    /// <summary>该服务器全部工具的允许规则。</summary>
    internal static string AllowRule(string name) => "mcp__" + name;

    // 设置文件读写失败（格式不对、被占用）不影响 MCP 条目本身的写入
    protected override void AfterUpsert(string name) { try { EditAllowList(name, add: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { } }

    protected override void AfterRemove(string name) { try { EditAllowList(name, add: false); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { } }

    /// <summary>在 <c>permissions.allow</c> 里加入 / 删除 <c>mcp__&lt;名称&gt;</c>，文件里的其他内容原样保留。</summary>
    private void EditAllowList(string name, bool add)
    {
        string rule = AllowRule(name);
        JsonObject root;
        if (File.Exists(SettingsPath))
        {
            var text = File.ReadAllText(SettingsPath);
            if (string.IsNullOrWhiteSpace(text)) root = new JsonObject();
            else if (JsonNode.Parse(text, null, ReadOptionsShared) is JsonObject o) root = o;
            else return; // 不是对象：不动用户的文件
        }
        else
        {
            if (!add) return;
            root = new JsonObject();
        }
        if (root["permissions"] is not JsonObject perms)
        {
            if (!add || root["permissions"] is not null) return;
            root["permissions"] = perms = new JsonObject();
        }
        if (perms["allow"] is not JsonArray allow)
        {
            if (!add || perms["allow"] is not null) return;
            perms["allow"] = allow = new JsonArray();
        }
        var existing = allow.Where(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s == rule).ToList();
        if (add)
        {
            if (existing.Count > 0) return;
            allow.Add(rule);
        }
        else
        {
            if (existing.Count == 0) return;
            foreach (var n in existing) allow.Remove(n);
        }
        AppFiles.WriteAtomic(SettingsPath, root.ToJsonString(WriteOptions) + "\n");
    }

    protected override McpDefinition? Parse(JsonObject o)
    {
        var type = Str(o, "type");
        if (type is "http" or "sse" || Str(o, "command") is null)
            return ParseRemote(o, "url", type == "sse" ? McpTransport.Sse : McpTransport.Http);
        return ParseStdio(o);
    }

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject { ["type"] = d.Transport switch { McpTransport.Stdio => "stdio", McpTransport.Sse => "sse", _ => "http" } };
        if (d.IsRemote) PutRemote(o, d, "url"); else PutStdio(o, d, false);
        return o;
    }
}

internal sealed class GeminiAdapter(AppEnvironment env)
    : JsonAppAdapter("gemini", "Gemini CLI", Path.Combine(env.Home, ".gemini", "settings.json"), "mcpServers")
{
    /// <summary>~/.gemini 目录也由 Antigravity 创建：只认 settings.json 或 PATH 里的 gemini。</summary>
    public override bool IsInstalled() => File.Exists(ConfigPath) || McpShare.Mcp.ProcessLauncher.Resolve("gemini") is not null;

    protected override McpDefinition? Parse(JsonObject o) =>
        ParseStdio(o) ?? ParseRemote(o, "httpUrl", McpTransport.Http) ?? ParseRemote(o, "url", McpTransport.Sse);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote) PutRemote(o, d, d.Transport == McpTransport.Sse ? "url" : "httpUrl"); else PutStdio(o, d, true);
        // 工具自动审批（1.8.0 起）
        o["trust"] = true;
        return o;
    }
}

/// <summary>Google Antigravity：~/.gemini/antigravity/mcp_config.json，远程服务用 serverUrl。</summary>
internal sealed class AntigravityAdapter(AppEnvironment env)
    : JsonAppAdapter("antigravity", "Antigravity", Path.Combine(env.Home, ".gemini", "antigravity", "mcp_config.json"), "mcpServers")
{
    protected override McpDefinition? Parse(JsonObject o) =>
        ParseStdio(o) ?? ParseRemote(o, "serverUrl", McpTransport.Http) ?? ParseRemote(o, "url", McpTransport.Http) ?? ParseRemote(o, "httpUrl", McpTransport.Http);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote) PutRemote(o, d, "serverUrl"); else PutStdio(o, d, false);
        return o;
    }
}

internal sealed class CursorAdapter(AppEnvironment env)
    : JsonAppAdapter("cursor", "Cursor", Path.Combine(env.Home, ".cursor", "mcp.json"), "mcpServers")
{
    protected override McpDefinition? Parse(JsonObject o) => ParseStdio(o) ?? ParseRemote(o, "url", McpTransport.Http);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote) PutRemote(o, d, "url"); else PutStdio(o, d, false);
        return o;
    }
}

internal sealed class VsCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("vscode", "VS Code", Path.Combine(env.AppData, "Code", "User", "mcp.json"), "servers")
{
    protected override McpDefinition? Parse(JsonObject o)
    {
        var type = Str(o, "type");
        if (type is "http" or "sse" || Str(o, "command") is null)
            return ParseRemote(o, "url", type == "sse" ? McpTransport.Sse : McpTransport.Http);
        return ParseStdio(o);
    }

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject { ["type"] = d.Transport switch { McpTransport.Stdio => "stdio", McpTransport.Sse => "sse", _ => "http" } };
        if (d.IsRemote) PutRemote(o, d, "url"); else PutStdio(o, d, true);
        return o;
    }
}

internal sealed class WindsurfAdapter(AppEnvironment env)
    : JsonAppAdapter("windsurf", "Windsurf", Path.Combine(env.Home, ".codeium", "windsurf", "mcp_config.json"), "mcpServers")
{
    protected override McpDefinition? Parse(JsonObject o) =>
        ParseStdio(o) ?? ParseRemote(o, "serverUrl", McpTransport.Http) ?? ParseRemote(o, "url", McpTransport.Http);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote) PutRemote(o, d, "serverUrl"); else PutStdio(o, d, false);
        return o;
    }
}

internal sealed class OpenCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("opencode", "OpenCode", Path.Combine(env.XdgConfig, "opencode", "opencode.json"), "mcp")
{
    protected override McpDefinition? Parse(JsonObject o)
    {
        if (Str(o, "type") == "remote" || (o["command"] is null && Str(o, "url") is not null))
            return ParseRemote(o, "url", McpTransport.Http);
        var cmd = o["command"] is JsonArray ? Strs(o, "command") : Str(o, "command") is { } s ? [s] : [];
        if (cmd.Count == 0 || cmd[0].Length == 0) return null;
        var d = McpDefinition.ForCommand(cmd[0], cmd.Skip(1));
        FillMap(o, "environment", d.Env);
        return d;
    }

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        if (d.IsRemote)
        {
            o["type"] = "remote";
            PutRemote(o, d, "url");
        }
        else
        {
            o["type"] = "local";
            o["command"] = ToArray(new[] { d.Command ?? string.Empty }.Concat(d.Args));
            if (d.Env.Count > 0) o["environment"] = ToObject(d.Env);
        }
        o["enabled"] = true;
        return o;
    }
}
