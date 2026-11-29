using System.Diagnostics;
using System.Text.Json;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// Linux / macOS 的子进程托管：children.json 记录、释放时结束子进程、启动时清理上次遗留的子进程。
/// 实现只用跨平台的 Process API，Windows 上同样可测（不注册信号处理）。
/// </summary>
public class UnixChildProcessGuardTests : IDisposable
{
    private readonly string _stateDir = Path.Combine(Path.GetTempPath(), $"et_guard_{Guid.NewGuid():N}", "run");
    private readonly List<Process> _spawned = [];

    public void Dispose()
    {
        foreach (var p in _spawned)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
        }
        try { Directory.Delete(Path.GetDirectoryName(_stateDir)!, true); } catch { }
    }

    /// <summary>启动一个长时间运行的子进程（Windows 为 ping，其他平台为 sleep）。</summary>
    private Process StartSleeper()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", ["-n", "120", "127.0.0.1"])
            : new ProcessStartInfo("sleep", ["120"]);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        var p = Process.Start(psi)!;
        _spawned.Add(p);
        return p;
    }

    private static bool WaitExit(Process p) => p.WaitForExit(10_000);

    private string StatePath => Path.Combine(_stateDir, UnixChildProcessGuard.StateFileName);

    private static UnixChildProcessGuard.ChildProcessRecord RecordOf(Process p, int ownerPid, DateTime ownerStartUtc, TimeSpan startOffset = default) => new()
    {
        Pid = p.Id,
        Name = p.ProcessName,
        StartTimeUtc = p.StartTime.ToUniversalTime() + startOffset,
        OwnerPid = ownerPid,
        OwnerStartTimeUtc = ownerStartUtc
    };

    private void WriteState(params UnixChildProcessGuard.ChildProcessRecord[] records)
    {
        Directory.CreateDirectory(_stateDir);
        File.WriteAllText(StatePath, JsonSerializer.Serialize(new UnixChildProcessGuard.ChildProcessState { Children = [.. records] }));
    }

    private UnixChildProcessGuard.ChildProcessState ReadState() =>
        JsonSerializer.Deserialize<UnixChildProcessGuard.ChildProcessState>(File.ReadAllText(StatePath))!;

    [Fact]
    public void AssignProcess_RecordsChild_AndDisposeKillsItAndClearsState()
    {
        var child = StartSleeper();
        var guard = new UnixChildProcessGuard(_stateDir, registerSignalHandlers: false);
        Assert.Equal(StatePath, guard.StateFilePath);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_stateDir));
        }

        guard.AssignProcess(child);
        Assert.Equal([child.Id], guard.GetTrackedProcessIds());

        var state = ReadState();
        var record = Assert.Single(state.Children);
        Assert.Equal(child.Id, record.Pid);
        Assert.Equal(child.ProcessName, record.Name);
        Assert.True((record.StartTimeUtc - child.StartTime.ToUniversalTime()).Duration() < TimeSpan.FromSeconds(1));
        Assert.Equal(Environment.ProcessId, record.OwnerPid);
        Assert.Empty(Directory.GetFiles(_stateDir, "*.tmp"));

        guard.Dispose();
        Assert.True(WaitExit(child));
        Assert.False(File.Exists(StatePath));

        // 释放后再托管的进程立即结束
        var late = StartSleeper();
        guard.AssignProcess(late);
        Assert.True(WaitExit(late));
    }

    [Fact]
    public void ExitedChildren_ArePrunedFromState()
    {
        using var guard = new UnixChildProcessGuard(_stateDir, registerSignalHandlers: false);
        var first = StartSleeper();
        guard.AssignProcess(first);
        first.Kill();
        Assert.True(WaitExit(first));

        var second = StartSleeper();
        guard.AssignProcess(second);
        Assert.Equal([second.Id], ReadState().Children.Select(c => c.Pid));
    }

    [Fact]
    public void Constructor_KillsLeftoverChildren_OnlyWhenNameAndStartTimeMatch()
    {
        var leftover = StartSleeper();
        var reusedPid = StartSleeper();
        var otherInstanceChild = StartSleeper();
        var otherInstance = StartSleeper(); // 充当仍在运行的另一个主程序实例

        // 上次异常退出的主程序（PID 已不存在）
        const int deadOwner = int.MaxValue;
        var deadOwnerStart = DateTime.UtcNow.AddHours(-1);
        WriteState(
            RecordOf(leftover, deadOwner, deadOwnerStart),
            // 启动时间不符：PID 被其他进程复用，不能结束
            RecordOf(reusedPid, deadOwner, deadOwnerStart, TimeSpan.FromMinutes(-5)),
            // 属于仍在运行的实例：保留，不清理
            RecordOf(otherInstanceChild, otherInstance.Id, otherInstance.StartTime.ToUniversalTime()));

        using var guard = new UnixChildProcessGuard(_stateDir, registerSignalHandlers: false);

        Assert.True(WaitExit(leftover));
        Assert.False(reusedPid.WaitForExit(500));
        Assert.False(otherInstanceChild.HasExited);

        var kept = Assert.Single(ReadState().Children);
        Assert.Equal(otherInstanceChild.Id, kept.Pid);

        // 名称不符同样不结束
        var renamed = StartSleeper();
        var wrongName = RecordOf(renamed, deadOwner, deadOwnerStart);
        wrongName.Name = "definitely-not-" + wrongName.Name;
        WriteState(wrongName);
        using var guard2 = new UnixChildProcessGuard(_stateDir, registerSignalHandlers: false);
        Assert.False(renamed.WaitForExit(500));
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public void CorruptStateFile_IsIgnored()
    {
        Directory.CreateDirectory(_stateDir);
        File.WriteAllText(StatePath, "{ not json");
        using var guard = new UnixChildProcessGuard(_stateDir, registerSignalHandlers: false);
        var child = StartSleeper();
        guard.AssignProcess(child);
        Assert.Equal([child.Id], ReadState().Children.Select(c => c.Pid));
    }

    [Fact]
    public void WithoutStateDirectory_StillKillsOnDispose()
    {
        var child = StartSleeper();
        var guard = new UnixChildProcessGuard(null, registerSignalHandlers: false);
        Assert.Null(guard.StateFilePath);
        guard.AssignProcess(child);
        guard.Dispose();
        Assert.True(WaitExit(child));
    }

    [Fact]
    public void ChildProcessGuardFactory_UsesJobObjectOnWindows_AndUnixGuardElsewhere()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        if (OperatingSystem.IsWindows())
        {
            Assert.IsNotType<UnixChildProcessGuard>(guard);
        }
        else
        {
            Assert.IsType<UnixChildProcessGuard>(guard);
        }
    }
}
