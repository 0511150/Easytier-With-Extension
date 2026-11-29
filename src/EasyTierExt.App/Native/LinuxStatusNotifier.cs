using System.Diagnostics;
using System.Runtime.Versioning;
using Tmds.DBus.Protocol;

namespace EasyTierExt.App.Native;

/// <summary>
/// Linux 系统托盘检测：Avalonia 的托盘图标走 StatusNotifierItem 协议，
/// 只有会话 D-Bus 上存在 <c>org.kde.StatusNotifierWatcher</c>（由面板 / 托盘宿主提供）时图标才会显示。
/// </summary>
public static class LinuxStatusNotifier
{
    public const string WatcherName = "org.kde.StatusNotifierWatcher";

    /// <summary>每个命令行工具至少给的等待时间（总时限已用完时也让快速返回的工具有机会完成）。</summary>
    internal static readonly TimeSpan MinimumCommandTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// 检测托盘宿主是否存在。优先用 Avalonia 依赖的 Tmds.DBus.Protocol 直接查询会话总线，
    /// 失败时依次尝试 dbus-send / busctl / gdbus 命令行；全部失败按不可用处理。
    /// 各步骤共用 <paramref name="timeout"/>（每个命令行工具至少 200 毫秒），可能阻塞，不要在界面线程上调用。
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool IsWatcherAvailable(TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        bool? viaDBus = QueryViaDBus(timeout);
        if (viaDBus is { } known)
        {
            return known;
        }
        return QueryViaCommandLine(() => RemainingCommandTimeout(timeout, elapsed.Elapsed));
    }

    /// <summary>纯函数：总时限 <paramref name="total"/> 已用去 <paramref name="elapsed"/> 时，下一个命令行工具可等待的时间。</summary>
    internal static TimeSpan RemainingCommandTimeout(TimeSpan total, TimeSpan elapsed)
    {
        var remaining = total - elapsed;
        return remaining < MinimumCommandTimeout ? MinimumCommandTimeout : remaining;
    }

    /// <summary>
    /// 解析命令行工具查询 NameHasOwner 的输出：
    /// dbus-send 输出 <c>boolean true</c>，gdbus 输出 <c>(true,)</c>，busctl call 输出 <c>b true</c>。
    /// </summary>
    public static bool ParseNameHasOwnerOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }
        var text = output.Trim();
        return text.Contains("boolean true", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("(true,)", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("b true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>返回 null 表示 D-Bus 库查询本身失败（交给命令行工具再试）。</summary>
    private static bool? QueryViaDBus(TimeSpan timeout)
    {
        try
        {
            string? address = Address.Session;
            if (string.IsNullOrWhiteSpace(address))
            {
                // 没有会话总线：任何托盘协议都不可用
                return false;
            }

            var query = Task.Run(async () =>
            {
                using var connection = new Connection(address);
                await connection.ConnectAsync().ConfigureAwait(false);
                var names = await connection.ListServicesAsync().ConfigureAwait(false);
                return names.Contains(WatcherName, StringComparer.Ordinal);
            });
            if (!query.Wait(timeout))
            {
                // 总线无响应：命令行工具同样会超时，直接按不可用处理
                _ = query.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return false;
            }
            return query.Result;
        }
        catch
        {
            return null;
        }
    }

    /// <param name="timeout">每次调用给出下一个工具可等待的时间（按剩余总时限计算，避免三个工具各等满一次）。</param>
    private static bool QueryViaCommandLine(Func<TimeSpan> timeout)
    {
        (string File, string[] Args)[] candidates =
        [
            ("dbus-send", ["--session", "--print-reply", "--dest=org.freedesktop.DBus", "/org/freedesktop/DBus",
                "org.freedesktop.DBus.NameHasOwner", "string:" + WatcherName]),
            ("busctl", ["--user", "call", "org.freedesktop.DBus", "/org/freedesktop/DBus",
                "org.freedesktop.DBus", "NameHasOwner", "s", WatcherName]),
            ("gdbus", ["call", "--session", "--dest", "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
                "--method", "org.freedesktop.DBus.NameHasOwner", WatcherName])
        ];

        foreach (var (file, args) in candidates)
        {
            if (TryRun(file, args, timeout(), out string output))
            {
                return ParseNameHasOwnerOutput(output);
            }
        }
        return false;
    }

    /// <summary>运行命令并读取标准输出；命令不存在、超时或退出码非 0 时返回 false。</summary>
    private static bool TryRun(string file, string[] args, TimeSpan timeout, out string output)
    {
        output = string.Empty;
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }
            var stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                return false;
            }
            if (process.ExitCode != 0 || !stdout.Wait(TimeSpan.FromSeconds(1)))
            {
                return false;
            }
            output = stdout.Result;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
