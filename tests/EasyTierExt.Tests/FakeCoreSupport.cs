using System.Collections.Concurrent;
using EasyTierExt.HostCore.Core;

namespace EasyTierExt.Tests;

/// <summary>
/// 假“核心”：以真正的分离方式（<see cref="DetachedProcessLauncher"/>）启动受控的 shell 进程，输出写入核心日志文件。
/// Windows 为 <c>cmd /d /c &lt;脚本&gt;</c>，其他平台为 <c>/bin/sh -c &lt;脚本&gt;</c>（进程名分别为 cmd / sh）。
/// </summary>
internal static class FakeCore
{
    /// <summary>假核心的进程名（助手 core.kill 校验用）。</summary>
    public static string ProcessName => OperatingSystem.IsWindows() ? "cmd" : "sh";

    /// <summary>输出 line1、line2（stderr）、line3，退出码 3。</summary>
    public static string ShortLived => OperatingSystem.IsWindows()
        ? "echo line1&1>&2 echo line2&echo line3&exit /b 3"
        : "echo line1; echo line2 1>&2; echo line3; exit 3";

    /// <summary>输出 ready 后长时间运行（shell 自身保持运行，进程名不变）。</summary>
    public static string LongRunning => OperatingSystem.IsWindows()
        ? "echo ready&ping -n 120 127.0.0.1>nul"
        : "echo ready; while :; do sleep 1; done";

    /// <summary>把核心的启动说明换成执行 <paramref name="script"/> 的 shell（日志文件、工作目录不变）。</summary>
    public static DetachedLaunchSpec AsShell(DetachedLaunchSpec spec, string script) => OperatingSystem.IsWindows()
        ? new DetachedLaunchSpec(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", script], spec.WorkingDirectory, spec.LogPath)
        : new DetachedLaunchSpec("/bin/sh", ["-c", script], spec.WorkingDirectory, spec.LogPath);

    /// <summary>忽略核心命令行，始终执行 <paramref name="script"/> 的启动器（<see cref="LocalCoreProcessHost"/> 用）。</summary>
    public static Func<DetachedLaunchSpec, StartedDetachedProcess> Launcher(string script) =>
        spec => DetachedProcessLauncher.Start(AsShell(spec, script));
}

/// <summary>记录助手构造的核心启动参数，实际运行配置文件里的 shell 脚本（配置文件的内容就是脚本）。</summary>
internal sealed class FakeCoreStarter
{
    public ConcurrentQueue<(string FileName, string[] Args, string WorkingDirectory)> Requests { get; } = new();

    public StartedDetachedProcess Start(DetachedLaunchSpec spec)
    {
        Requests.Enqueue((spec.FileName, [.. spec.Arguments], spec.WorkingDirectory));
        var script = File.ReadAllText(spec.Arguments[1]).Trim();
        return DetachedProcessLauncher.Start(FakeCore.AsShell(spec, script));
    }
}
