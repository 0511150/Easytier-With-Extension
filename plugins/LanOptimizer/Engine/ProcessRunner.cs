using System.Diagnostics;
using System.Text;

namespace LanOptimizer.Engine;

public sealed record ProcessRunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

/// <summary>安全执行系统命令行工具（无 shell 拼接，Windows PowerShell 使用 UTF-16LE Base64 编码）。</summary>
internal static class ProcessRunner
{
    public static Task<ProcessRunResult> RunPowerShellAsync(string script, int timeoutMs = 15000, CancellationToken ct = default)
    {
        // 在脚本前强制 UTF-8 输出，避免中文 Windows 控制台代码页（GBK/936）导致 JSON 解析乱码
        string wrapped = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8; $ProgressPreference = 'SilentlyContinue';\n" + script;
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        return RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
            timeoutMs,
            ct);
    }

    public static async Task<ProcessRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        int timeoutMs = 15000,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
                return new ProcessRunResult(-1, string.Empty, $"无法启动进程: {fileName}", false);
        }
        catch (Exception ex)
        {
            return new ProcessRunResult(-1, string.Empty, ex.Message, false);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeoutMs);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return new ProcessRunResult(proc.ExitCode, stdout, stderr, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new ProcessRunResult(-1, string.Empty, $"命令执行超时（{timeoutMs}ms）", true);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    /// <summary>PowerShell 单引号字符串转义（将单引号替换为双单引号）。</summary>
    public static string EscapePsSingleQuoted(string value) =>
        "'" + (value ?? string.Empty).Replace("'", "''") + "'";
}
