using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpShare.Mcp;

namespace McpShare.Cli;

/// <summary>CLI 调用记录（审计）。</summary>
public sealed record CliCallRecord(DateTime Time, string Cli, string Device, string RemoteIp, IReadOnlyList<string> Args, int ExitCode, bool TimedOut, long DurationMs);

/// <summary>被包装成 MCP 的命令行工具。</summary>
/// <param name="IsShell">特殊项 Full Shell Access For CLI：一个工具 shell（<see cref="ShellAccess"/>）。</param>
/// <param name="Admin">shell 以管理员权限运行。</param>
public sealed record CliTarget(string Name, string DisplayName, string Path, string Version, string Description, string? Cwd, string DeviceName,
    bool IsShell = false, bool Admin = false);

/// <summary>
/// 插件内置的 MCP 服务器：把一个命令行工具包装成 <c>run</c> 与 <c>help</c> 两个工具。参数数组直接作为 argv，不经过 shell。
/// </summary>
public sealed class CliBackend(Func<CliTarget> target, Action<CliCallRecord>? audit = null, Func<ElevatedShell?>? elevated = null) : IMcpBackend
{
    public const int DefaultTimeoutSec = 120;
    public const int MaxTimeoutSec = 1800;

    public Task<IMcpSession> StartSessionAsync(McpCaller caller, CancellationToken ct) =>
        Task.FromResult<IMcpSession>(new CliSession(target, caller, audit, elevated));

    /// <summary>工具定义（目录与 tools/list 共用）。</summary>
    public static JsonArray ToolDefinitions(CliTarget t)
    {
        if (t.IsShell) return ShellAccess.ToolDefinitions(t);
        string where = $"{t.DisplayName}{(t.Version.Length > 0 ? " " + t.Version : string.Empty)}（设备 {t.DeviceName}，{t.Path}）";
        return
        [
            new JsonObject
            {
                ["name"] = "run",
                ["title"] = $"运行 {t.DisplayName}",
                ["description"] = $"在远端设备上运行命令行工具 {where}。{t.Description}。args 是参数数组（不含程序名），不经过 shell，不支持管道和重定向；" +
                                  "以该设备当前用户及其已登录的凭据运行，不能交互输入（需要登录时先在该设备上登录）。返回退出码、标准输出与标准错误。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["args"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "参数数组，例如 [\"zones\", \"list\"]" },
                        ["cwd"] = new JsonObject { ["type"] = "string", ["description"] = "工作目录（远端设备上的路径，可选）" },
                        ["stdin"] = new JsonObject { ["type"] = "string", ["description"] = "写入标准输入的文本（可选）" },
                        ["timeout_sec"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxTimeoutSec, ["description"] = $"超时秒数，默认 {DefaultTimeoutSec}" }
                    },
                    ["required"] = new JsonArray("args")
                }
            },
            new JsonObject
            {
                ["name"] = "help",
                ["title"] = $"{t.DisplayName} 帮助",
                ["description"] = $"查看 {where} 或其子命令的帮助（运行 <args> --help）。用于了解可用的子命令与参数。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["args"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "子命令，例如 [\"dns\"]；为空时查看总帮助" }
                    }
                },
                ["annotations"] = new JsonObject { ["readOnlyHint"] = true }
            }
        ];
    }

    private sealed class CliSession(Func<CliTarget> target, McpCaller caller, Action<CliCallRecord>? audit, Func<ElevatedShell?>? elevated) : IMcpSession
    {
        private readonly Channel<JsonNode> _output = Channel.CreateUnbounded<JsonNode>();
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _cts = new();

        public ChannelReader<JsonNode> Output => _output.Reader;
        public string? ExitReason => null;

        public Task SendAsync(JsonNode message, CancellationToken ct)
        {
            var method = JsonRpc.Method(message);
            var id = message["id"];
            if (method is null) return Task.CompletedTask; // 客户端对服务器请求的响应：本服务器不发请求
            if (id is null)
            {
                if (method == "notifications/cancelled" && message["params"]?["requestId"] is { } rid &&
                    _running.TryRemove(rid.ToJsonString(), out var cts))
                {
                    cts.Cancel();
                }
                return Task.CompletedTask;
            }
            switch (method)
            {
                case "initialize":
                    var requested = JsonRpc.GetString(message["params"], "protocolVersion");
                    var t = target();
                    Reply(JsonRpc.Result(id, new JsonObject
                    {
                        ["protocolVersion"] = requested is not null && JsonRpc.SupportedVersions.Contains(requested) ? requested : JsonRpc.ProtocolVersion,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "easytier-cli-" + t.Name, ["title"] = t.DisplayName, ["version"] = t.Version.Length > 0 ? t.Version : "1.0.0" },
                        ["instructions"] = t.IsShell
                            ? $"用 shell 工具在设备 {t.DeviceName}（{ShellAccess.OsName}）上执行命令。"
                            : $"{t.DisplayName} 在设备 {t.DeviceName} 上运行。先用 help 了解子命令，再用 run 执行。"
                    }));
                    break;
                case "ping":
                    Reply(JsonRpc.Result(id, new JsonObject()));
                    break;
                case "tools/list":
                    Reply(JsonRpc.Result(id, new JsonObject { ["tools"] = ToolDefinitions(target()) }));
                    break;
                case "tools/call":
                    var key = id.ToJsonString();
                    var callCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    _running[key] = callCts;
                    var request = message.DeepClone();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            Reply(await CallAsync(request, callCts.Token).ConfigureAwait(false));
                        }
                        catch (OperationCanceledException)
                        {
                            // 已取消：规范要求不再回应
                        }
                        catch (Exception ex)
                        {
                            Reply(JsonRpc.Error(request["id"], JsonRpc.InternalError, ex.Message));
                        }
                        finally
                        {
                            _running.TryRemove(key, out _);
                            callCts.Dispose();
                        }
                    });
                    break;
                case "resources/list":
                    Reply(JsonRpc.Result(id, new JsonObject { ["resources"] = new JsonArray() }));
                    break;
                case "prompts/list":
                    Reply(JsonRpc.Result(id, new JsonObject { ["prompts"] = new JsonArray() }));
                    break;
                default:
                    Reply(JsonRpc.Error(id, JsonRpc.MethodNotFound, "不支持的方法 " + method));
                    break;
            }
            return Task.CompletedTask;
        }

        private void Reply(JsonNode msg) => _output.Writer.TryWrite(msg);

        private async Task<JsonNode> CallAsync(JsonNode request, CancellationToken ct)
        {
            var id = request["id"];
            var p = request["params"] as JsonObject;
            var name = JsonRpc.GetString(p, "name");
            var input = p?["arguments"] as JsonObject ?? new JsonObject();
            var args = new List<string>();
            if (input["args"] is JsonArray arr)
            {
                foreach (var a in arr)
                {
                    if (a is JsonValue v && v.TryGetValue<string>(out var s)) args.Add(s);
                    else if (a is not null) args.Add(a.ToJsonString().Trim('"'));
                }
            }
            else if (input["args"] is JsonValue single && single.TryGetValue<string>(out var line) && line.Length > 0)
            {
                args.AddRange(SplitArgs(line)); // 容错：模型有时把参数写成一个字符串
            }
            var t = target();
            if (t.IsShell) return await CallShellAsync(id, name, input, t, ct).ConfigureAwait(false);
            switch (name)
            {
                case "run":
                    break;
                case "help":
                    args.Add("--help");
                    break;
                default:
                    return JsonRpc.Error(id, JsonRpc.InvalidParams, "未知工具 " + name);
            }
            int timeoutSec = input["timeout_sec"] is JsonValue tv && tv.TryGetValue<int>(out var ts) ? Math.Clamp(ts, 1, MaxTimeoutSec) : DefaultTimeoutSec;
            string? cwd = JsonRpc.GetString(input, "cwd") is { Length: > 0 } c ? c : t.Cwd;
            string? stdin = name == "run" ? JsonRpc.GetString(input, "stdin") : null;

            var result = await CliRunner.RunAsync(t.Path, args, cwd, stdin, TimeSpan.FromSeconds(timeoutSec), null, ct).ConfigureAwait(false);
            audit?.Invoke(new CliCallRecord(DateTime.Now, t.Name, caller.DeviceName, caller.RemoteIp, args, result.ExitCode, result.TimedOut, result.DurationMs));
            return ToResult(id, result, timeoutSec, isError: name == "run" && (result.ExitCode != 0 || result.TimedOut));
        }

        private async Task<JsonNode> CallShellAsync(JsonNode? id, string? name, JsonObject input, CliTarget t, CancellationToken ct)
        {
            if (name != ShellAccess.ToolName) return JsonRpc.Error(id, JsonRpc.InvalidParams, "未知工具 " + name);
            var command = JsonRpc.GetString(input, "command");
            if (string.IsNullOrWhiteSpace(command)) return JsonRpc.Error(id, JsonRpc.InvalidParams, "缺少 command");
            int timeoutSec = input["timeout_sec"] is JsonValue tv && tv.TryGetValue<int>(out var ts) ? Math.Clamp(ts, 1, MaxTimeoutSec) : DefaultTimeoutSec;
            string? cwd = JsonRpc.GetString(input, "cwd") is { Length: > 0 } c ? c : t.Cwd;
            var result = await ShellAccess.RunAsync(t.Admin, command, cwd, JsonRpc.GetString(input, "stdin"), TimeSpan.FromSeconds(timeoutSec), elevated?.Invoke(), ct).ConfigureAwait(false);
            audit?.Invoke(new CliCallRecord(DateTime.Now, t.Name + (t.Admin ? "(admin)" : string.Empty), caller.DeviceName, caller.RemoteIp, [command], result.ExitCode, result.TimedOut, result.DurationMs));
            return ToResult(id, result, timeoutSec, isError: result.ExitCode != 0 || result.TimedOut);
        }

        private static JsonNode ToResult(JsonNode? id, CliResult result, int timeoutSec, bool isError)
        {
            var text = new StringBuilder();
            text.Append("exit_code: ").Append(result.ExitCode.ToString(CultureInfo.InvariantCulture));
            if (result.TimedOut) text.Append("（超时 ").Append(timeoutSec).Append(" 秒，已结束进程）");
            text.Append('\n');
            if (result.Stdout.Length > 0) text.Append("--- stdout ---\n").Append(result.Stdout.TrimEnd()).Append('\n');
            if (result.Stderr.Length > 0) text.Append("--- stderr ---\n").Append(result.Stderr.TrimEnd()).Append('\n');
            if (result.Truncated) text.Append($"（输出超过 {CliRunner.MaxOutputChars} 字符，已截断）\n");
            return JsonRpc.Result(id, new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.ToString() }),
                ["structuredContent"] = new JsonObject
                {
                    ["exit_code"] = result.ExitCode,
                    ["timed_out"] = result.TimedOut,
                    ["duration_ms"] = result.DurationMs
                },
                ["isError"] = isError
            });
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>按空白拆分参数，支持双引号与单引号（只用于容错）。</summary>
    public static List<string> SplitArgs(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        char quote = '\0';
        bool any = false;
        foreach (var ch in line)
        {
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                else sb.Append(ch);
                continue;
            }
            if (ch is '"' or '\'')
            {
                quote = ch;
                any = true;
                continue;
            }
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 || any) list.Add(sb.ToString());
                sb.Clear();
                any = false;
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0 || any) list.Add(sb.ToString());
        return list;
    }
}
