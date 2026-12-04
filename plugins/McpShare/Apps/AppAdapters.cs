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
        new OpenCodeAdapter(env),
        new ClaudeDesktopAdapter(env)
    ];
}

internal sealed class ClaudeCodeAdapter(AppEnvironment env)
    : JsonAppAdapter("claude", "Claude Code", Path.Combine(env.Home, ".claude.json"), "mcpServers")
{
    public override bool IsInstalled() => File.Exists(ConfigPath) || Directory.Exists(Path.Combine(env.Home, ".claude"));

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

internal sealed class ClaudeDesktopAdapter(AppEnvironment env)
    : JsonAppAdapter("claude-desktop", "Claude Desktop", Path.Combine(env.AppData, "Claude", "claude_desktop_config.json"), "mcpServers")
{
    public override bool SupportsRemote => false;

    protected override McpDefinition? Parse(JsonObject o) => ParseStdio(o) ?? ParseRemote(o, "url", McpTransport.Http);

    protected override JsonObject Build(McpDefinition d)
    {
        var o = new JsonObject();
        PutStdio(o, d, false);
        return o;
    }
}
