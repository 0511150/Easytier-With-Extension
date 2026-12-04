using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using McpShare.Mcp;

namespace McpShare.Cli;

/// <summary>命令行工具的登录状态。</summary>
public enum CliLoginState
{
    Unknown,
    Checking,
    LoggedIn,
    LoggedOut
}

/// <summary>
/// 需要登录的命令行工具：登录命令在新的终端窗口里运行（交互式，常会打开浏览器），状态命令无交互地判断是否已登录。
/// 组网设备调用这些工具时使用的就是本机这份登录凭据。
/// </summary>
public static partial class CliLogin
{
    /// <param name="Login">登录命令参数。</param>
    /// <param name="Status">判断是否已登录的命令参数（退出码 0 且输出里没有“未登录”字样即为已登录）；null 时不检测。</param>
    /// <param name="NeedOutput">状态命令必须有输出才算已登录（如 gcloud 列出活动账号）。</param>
    public sealed record Spec(string[] Login, string[]? Status, bool NeedOutput = false);

    private static readonly Dictionary<string, Spec> Specs = new(StringComparer.Ordinal)
    {
        ["cf"] = new(["auth", "login"], ["auth", "whoami"]),
        ["wrangler"] = new(["login"], ["whoami"]),
        ["gh"] = new(["auth", "login"], ["auth", "status"]),
        ["az"] = new(["login"], ["account", "show", "--output", "none"]),
        ["aws"] = new(["login"], ["sts", "get-caller-identity"]),
        ["gcloud"] = new(["auth", "login"], ["auth", "list", "--filter=status:ACTIVE", "--format=value(account)"], NeedOutput: true),
        ["docker"] = new(["login"], null)
    };

    /// <summary>该工具是否支持登录（按内置清单的名称）。</summary>
    public static Spec? For(string cliName) => Specs.GetValueOrDefault(cliName);

    /// <summary>无交互地判断是否已登录（最多等 20 秒）；不支持检测时为 Unknown。</summary>
    public static async Task<CliLoginState> CheckAsync(CliInfo cli, CancellationToken ct)
    {
        if (For(cli.Name) is not { Status: { } status } spec) return CliLoginState.Unknown;
        try
        {
            var r = await CliRunner.RunAsync(cli.Path, status, null, null, TimeSpan.FromSeconds(20), null, ct).ConfigureAwait(false);
            if (r.TimedOut) return CliLoginState.Unknown;
            return IsLoggedIn(r.ExitCode, r.Stdout + "\n" + r.Stderr, spec.NeedOutput && r.Stdout.Trim().Length == 0)
                ? CliLoginState.LoggedIn
                : CliLoginState.LoggedOut;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return CliLoginState.Unknown;
        }
    }

    /// <summary>按状态命令的结果判断：退出码 0、有需要的输出、且没有“未登录”字样。</summary>
    public static bool IsLoggedIn(int exitCode, string output, bool missingOutput) =>
        exitCode == 0 && !missingOutput && !NotLoggedInRegex().IsMatch(output);

    [GeneratedRegex(@"not (currently )?(logged|signed) in|not authenticated|unauthenticated|no active (account|credential)|please run .*login|未登录", RegexOptions.IgnoreCase)]
    private static partial Regex NotLoggedInRegex();

    /// <summary>
    /// 在新的终端窗口里运行登录命令，返回终端进程（Windows 上窗口关闭即退出；其他系统的终端可能立即返回，调用方应按状态命令轮询）。
    /// </summary>
    public static Process? LaunchInTerminal(CliInfo cli)
    {
        if (For(cli.Name) is not { } spec) return null;
        string title = $"登录 {cli.DisplayName}";
        if (OperatingSystem.IsWindows())
        {
            // 插件没有控制台：不重定向、不隐藏窗口时 cmd 会打开一个新的控制台窗口；结束后按任意键关闭
            var line = new StringBuilder();
            line.Append("title ").Append(title).Append(" & ");
            line.Append(ProcessLauncher.QuoteForCmd(cli.Path));
            foreach (var a in spec.Login) line.Append(' ').Append(ProcessLauncher.QuoteForCmd(a));
            line.Append(" & echo. & pause");
            var psi = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comspec ? comspec : "cmd.exe",
                Arguments = "/d /s /c \"" + line + "\"",
                UseShellExecute = false,
                CreateNoWindow = false,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            return Process.Start(psi);
        }
        string command = string.Join(' ', new[] { cli.Path }.Concat(spec.Login).Select(ShellQuote));
        if (OperatingSystem.IsMacOS())
        {
            string script = $"tell application \"Terminal\" to do script \"{command.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
            var psi = new ProcessStartInfo("osascript") { UseShellExecute = false };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("tell application \"Terminal\" to activate");
            return Process.Start(psi);
        }
        string shell = command + "; echo; read -r -p '按回车关闭' _";
        foreach (var (term, prefix) in new[]
                 {
                     ("x-terminal-emulator", new[] { "-e" }), ("gnome-terminal", new[] { "--" }), ("konsole", new[] { "-e" }),
                     ("xfce4-terminal", new[] { "-x" }), ("xterm", new[] { "-e" })
                 })
        {
            if (ProcessLauncher.Resolve(term) is not { } path) continue;
            var psi = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var p in prefix) psi.ArgumentList.Add(p);
            psi.ArgumentList.Add("sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(shell);
            return Process.Start(psi);
        }
        throw new InvalidOperationException("没有找到终端程序，请在终端里运行：" + command);
    }

    private static string ShellQuote(string s) =>
        s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || "-_./=:@%+,".Contains(c)) ? s : "'" + s.Replace("'", "'\\''") + "'";
}
