using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 测试进程的临时目录：Windows 上把 TMP / TEMP 指到 <c>%TEMP%\easytier-tests\&lt;进程号&gt;</c>，测试里各处 <see cref="Path.GetTempPath"/>
/// 建的目录（以及测试启动的子进程的临时文件）都落在这里，进程退出时整个删除；异常退出没删掉的，下次运行时删除。
/// Unix 上不改：命名管道的套接字在 $TMPDIR 下，路径变长会超过 sun_path 上限（macOS 104 字节）。
/// </summary>
internal static class TestTempRoot
{
    public static string? Directory { get; private set; }

    [ModuleInitializer]
    internal static void Init()
    {
        if (!OperatingSystem.IsWindows() || Directory is not null) return;
        var baseDir = Path.Combine(Path.GetTempPath(), "easytier-tests");
        try
        {
            SweepStale(baseDir);
            var dir = Path.Combine(baseDir, Environment.ProcessId.ToString());
            System.IO.Directory.CreateDirectory(dir);
            Environment.SetEnvironmentVariable("TMP", dir);
            Environment.SetEnvironmentVariable("TEMP", dir);
            Directory = dir;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDelete(dir);
        }
        catch
        {
            // 建不了就照旧用系统临时目录
        }
    }

    private static void SweepStale(string baseDir)
    {
        if (!System.IO.Directory.Exists(baseDir)) return;
        foreach (var dir in System.IO.Directory.GetDirectories(baseDir))
        {
            if (int.TryParse(Path.GetFileName(dir), out var pid) && IsAlive(pid)) continue;
            TryDelete(dir);
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }
}

public class TestTempRootTests
{
    [Fact]
    public void TempPath_IsPerRunDirectory_OnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.NotNull(TestTempRoot.Directory);
        Assert.StartsWith(TestTempRoot.Directory!, Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("easytier-tests", Environment.ProcessId.ToString()), TestTempRoot.Directory!, StringComparison.OrdinalIgnoreCase);
    }
}
