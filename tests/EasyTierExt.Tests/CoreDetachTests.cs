using System.Diagnostics;
using System.Text;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Update;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 核心与界面生命周期解耦：分离启动、运行记录、进程身份（防 PID 复用）、日志 tail、接管决策、退出语义、更新脚本，
/// 以及端到端：分离启动假核心 → 丢弃 manager（更新后重启）→ 新 manager 接管 → 读到日志、能停止。
/// </summary>
public class CoreDetachTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    // ---------------- 运行记录 ----------------

    [Fact]
    public void RunRecord_RoundTrips_AndRejectsCorruptOrIncompleteFiles()
    {
        using var dir = new TempDir();
        var record = SampleRecord("net1");
        CoreRunFiles.Write(dir.Path, record);
        var path = CoreRunFiles.GetRecordPath(dir.Path, "net1");
        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
        if (!OperatingSystem.IsWindows())
        {
            // 记录里有配置原文（含密钥）：只允许当前用户读写
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        var read = CoreRunFiles.TryRead(path);
        Assert.NotNull(read);
        Assert.Equal(record.Pid, read!.Pid);
        Assert.Equal(record.StartTime, read.StartTime);
        Assert.Equal(record.ProcessName, read.ProcessName);
        Assert.Equal(record.ConfigToml, read.ConfigToml);
        Assert.Equal(record.LogPath, read.LogPath);
        Assert.Equal(record.StartedAtUtc, read.StartedAtUtc);
        Assert.Equal(new CoreProcessIdentity(record.Pid, record.StartTime, record.ProcessName), read.Identity);
        Assert.Equal([path], CoreRunFiles.ListRecordFiles(dir.Path));

        // 损坏、字段缺失、文件名与网络 ID 不符
        File.WriteAllText(path, "{ not json");
        Assert.Null(CoreRunFiles.TryRead(path));
        Assert.False(CoreRunFiles.IsValid(null));
        Assert.False(CoreRunFiles.IsValid(SampleRecord("net1", pid: 0)));
        Assert.False(CoreRunFiles.IsValid(SampleRecord("net1", startTime: 0)));
        Assert.False(CoreRunFiles.IsValid(SampleRecord("../x")));
        Assert.False(CoreRunFiles.IsValid(SampleRecord("net1"), "net2"));
        var wrongVersion = SampleRecord("net1");
        wrongVersion.Version = 99;
        Assert.False(CoreRunFiles.IsValid(wrongVersion));
        Assert.Null(CoreRunFiles.TryRead(Path.Combine(dir.Path, "missing.json")));

        CoreRunFiles.Delete(dir.Path, "net1");
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void LogFile_IsRotatedToDotOne_OnEachStart()
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "sub", "net.log");
        CoreRunFiles.PrepareLogFile(log);
        Assert.True(File.Exists(log));
        Assert.Equal(0, new FileInfo(log).Length);
        File.WriteAllText(log, "first run\n");
        CoreRunFiles.PrepareLogFile(log);
        Assert.Equal("first run\n", File.ReadAllText(log + ".1"));
        Assert.Equal(0, new FileInfo(log).Length);
        File.WriteAllText(log, "second run\n");
        CoreRunFiles.PrepareLogFile(log);
        // 只保留上一份
        Assert.Equal("second run\n", File.ReadAllText(log + ".1"));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(log)!).Length);
    }

    // ---------------- 进程身份（防 PID 复用） ----------------

    [Fact]
    public void Inspector_IdentifiesProcess_ByPidStartTimeAndName()
    {
        int self = Environment.ProcessId;
        var start = CoreProcessInspector.TryGetStartTime(self);
        Assert.NotNull(start);
        Assert.Equal(start, CoreProcessInspector.TryGetStartTime(self)); // 稳定
        var name = CoreProcessInspector.TryGetProcessName(self);
        Assert.False(string.IsNullOrEmpty(name));

        Assert.True(CoreProcessInspector.Matches(new CoreProcessIdentity(self, start!.Value, name!)));
        // PID 相同但启动时间不同（PID 被复用）、进程名不同、启动时间未知：都不是同一个进程
        Assert.False(CoreProcessInspector.Matches(new CoreProcessIdentity(self, start.Value + 1, name!)));
        Assert.False(CoreProcessInspector.Matches(new CoreProcessIdentity(self, start.Value, "easytier-core")));
        Assert.False(CoreProcessInspector.Matches(new CoreProcessIdentity(self, 0, name!)));
        Assert.False(CoreProcessInspector.Matches(new CoreProcessIdentity(0, start.Value, name!)));

        // 已退出的进程
        using var p = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            OperatingSystem.IsWindows() ? "/d /c exit 0" : "-c true") { UseShellExecute = false, CreateNoWindow = true })!;
        var exitedPid = p.Id;
        p.WaitForExit();
        Assert.Null(CoreProcessInspector.TryGetStartTime(exitedPid));
        Assert.False(CoreProcessInspector.Matches(new CoreProcessIdentity(exitedPid, start.Value, FakeCore.ProcessName)));
    }

    [Fact]
    public void Inspector_NameMatching_And_LinuxStatParsing()
    {
        Assert.True(CoreProcessInspector.NameMatches("easytier-core", "easytier-core"));
        Assert.True(CoreProcessInspector.NameMatches("EasyTier-Core.exe", "easytier-core"));
        Assert.True(CoreProcessInspector.NameMatches(@"C:\x\core\easytier-core.exe", "easytier-core"));
        // 更新时被改名的旧核心
        Assert.True(CoreProcessInspector.NameMatches("easytier-core.exe.old-20261130120000", "easytier-core"));
        // Linux comm 最多 15 字节
        Assert.True(CoreProcessInspector.NameMatches("easytier-core-a", "easytier-core-abcdef"));
        Assert.False(CoreProcessInspector.NameMatches("easytier-cli", "easytier-core"));
        Assert.False(CoreProcessInspector.NameMatches(null, "easytier-core"));
        Assert.False(CoreProcessInspector.NameMatches("easytier-core", ""));
        Assert.Equal("easytier-core", CoreProcessInspector.ProcessNameOf("/opt/app/core/easytier-core"));
        Assert.Equal("easytier-core", CoreProcessInspector.ProcessNameOf(@"C:\app\core\easytier-core.exe"));

        // 进程名含空格与括号；starttime 为第 22 项
        var fields = string.Join(' ', Enumerable.Range(3, 50).Select(i => i == 22 ? "987654" : i.ToString()));
        var stat = $"4242 (weird (name) x) S {fields[2..]}";
        Assert.Equal(987654, CoreProcessInspector.ParseLinuxStatStartTime(stat, out var state));
        Assert.Equal('S', state);
        Assert.Equal(987654, CoreProcessInspector.ParseLinuxStatStartTime(stat.Replace(") S ", ") Z "), out state));
        Assert.Equal('Z', state);
        Assert.Null(CoreProcessInspector.ParseLinuxStatStartTime("garbage", out _));
        Assert.Null(CoreProcessInspector.ParseLinuxStatStartTime("1 (x) S 1 2", out _));
    }

    [Fact]
    public void KillTargetValidation_RequiresMatchingStartTimeAndCoreName()
    {
        const int self = 100;
        Assert.Null(CoreHelperValidation.ValidateKillTarget(4242, 77, 77, "easytier-core", "easytier-core", self, out var gone));
        Assert.False(gone);
        // 启动时间不同（PID 已被复用）或进程已不在：不结束任何进程、视为成功
        Assert.Null(CoreHelperValidation.ValidateKillTarget(4242, 77, 78, "easytier-core", "easytier-core", self, out gone));
        Assert.True(gone);
        Assert.Null(CoreHelperValidation.ValidateKillTarget(4242, 77, null, null, "easytier-core", self, out gone));
        Assert.True(gone);
        // 不是核心程序：拒绝
        Assert.Contains("拒绝结束", CoreHelperValidation.ValidateKillTarget(4242, 77, 77, "sshd", "easytier-core", self, out gone));
        Assert.False(gone);
        // 无效 PID、助手自己、缺少启动时间
        Assert.NotNull(CoreHelperValidation.ValidateKillTarget(1, 77, 77, "easytier-core", "easytier-core", self, out _));
        Assert.NotNull(CoreHelperValidation.ValidateKillTarget(0, 77, 77, "easytier-core", "easytier-core", self, out _));
        Assert.NotNull(CoreHelperValidation.ValidateKillTarget(self, 77, 77, "easytier-core", "easytier-core", self, out _));
        Assert.NotNull(CoreHelperValidation.ValidateKillTarget(4242, 0, 0, "easytier-core", "easytier-core", self, out _));
    }

    // ---------------- 分离启动的命令行 ----------------

    [Fact]
    public void DetachedLaunch_CommandLines_DoNotSpliceArgumentsIntoShell()
    {
        var spec = new DetachedLaunchSpec("/opt/app/core/easytier-core", ["-c", "/home/o'neil/$HOME/a b.toml", "--dev-name", "x;rm -rf /"], "/opt/app/core", "/home/u/run/cores/n.log");
        var args = DetachedProcessLauncher.BuildUnixWrapperArguments(spec);
        Assert.Equal(["-c", DetachedProcessLauncher.UnixWrapperScript, "sh", spec.LogPath, spec.FileName, .. spec.Arguments], args);
        // 脚本是常量：日志路径与命令行都作为位置参数传入
        Assert.DoesNotContain("o'neil", DetachedProcessLauncher.UnixWrapperScript);
        Assert.Contains("exec \"$@\"", DetachedProcessLauncher.UnixWrapperScript);
        Assert.Contains(">>\"$log\" 2>&1", DetachedProcessLauncher.UnixWrapperScript);
        Assert.Contains("</dev/null", DetachedProcessLauncher.UnixWrapperScript);
        Assert.StartsWith("trap '' HUP;", DetachedProcessLauncher.UnixWrapperScript);

        Assert.Equal("\"C:\\a b\\easytier-core.exe\" -c \"C:\\x y\\n.toml\" \"\" \"a\\\"b\" \"c d\\\\\" e\\f",
            DetachedProcessLauncher.BuildWindowsCommandLine(@"C:\a b\easytier-core.exe", ["-c", @"C:\x y\n.toml", "", "a\"b", "c d\\", @"e\f"]));
    }

    [Fact]
    public async Task DetachedLaunch_WritesOutputToLogFile_OutsideTheJobObject()
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "core.log");
        CoreRunFiles.PrepareLogFile(log);
        var started = DetachedProcessLauncher.Start(FakeCore.AsShell(new DetachedLaunchSpec("x", [], dir.Path, log), FakeCore.ShortLived));
        Assert.NotNull(started.Process);
        Assert.True(started.Identity.IsKnown);
        Assert.Equal(FakeCore.ProcessName, started.Identity.ProcessName);
        await started.Process!.WaitForExitAsync().WaitAsync(Timeout);
        Assert.Equal(3, started.Process.ExitCode);
        var lines = File.ReadAllLines(log).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        Assert.Equal(["line1", "line2", "line3"], lines);
    }

    // ---------------- 日志 tail ----------------

    [Fact]
    public async Task LogTail_FollowsAppends_PartialLines_Truncation_AndReplacement()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "a.log");
        File.WriteAllText(path, "old1\nold2\n");
        var lines = new List<string>();
        var tail = new CoreLogTail(path, lines.Add, startAtEnd: true);

        tail.Poll();
        Assert.Empty(lines); // 从末尾开始
        Append(path, "new1\r\nnew2-par");
        tail.Poll();
        Assert.Equal(["new1"], lines);
        Append(path, "tial\n\n");
        tail.Poll();
        Assert.Equal(["new1", "new2-partial"], lines);

        // 截断：从头读
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.SetLength(0);
        }
        tail.Poll();
        Append(path, "after-truncate\n");
        tail.Poll();
        Assert.Equal("after-truncate", lines[^1]);

        // 改名后旧文件继续写入的内容仍能读到；路径上出现新文件后改读新文件（从头读）
        var rotated = path + ".1";
        File.Move(path, rotated);
        Append(rotated, "late-in-old\n");
        tail.Poll();
        Assert.Equal("late-in-old", lines[^1]);
        File.WriteAllText(path, "fresh1\nfresh2\n");
        for (int i = 0; i < 4 && lines[^1] != "fresh2"; i++)
        {
            tail.Poll();
        }
        Assert.Equal(["fresh1", "fresh2"], lines.TakeLast(2));

        // 中文按 UTF-8 解码
        Append(path, "核心已启动\n");
        tail.Poll();
        Assert.Equal("核心已启动", lines[^1]);
        await tail.StopAsync(drain: true);
    }

    [Fact]
    public async Task LogTail_StopWithDrain_EmitsUnterminatedLastLine_AndReadLastLinesSkipsPartialHead()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "b.log");
        var lines = new List<string>();
        await using (var tail = new CoreLogTail(path, l => { lock (lines) lines.Add(l); }, interval: TimeSpan.FromMilliseconds(50)))
        {
            tail.Start(); // 文件还不存在
            await Task.Delay(120);
            File.WriteAllText(path, "a\nb\nno-newline");
            await WaitUntilAsync(() => { lock (lines) return lines.Count == 2; });
            await tail.StopAsync(drain: true);
        }
        Assert.Equal(["a", "b", "no-newline"], lines);

        var big = new StringBuilder();
        for (int i = 0; i < 200; i++)
        {
            big.Append("line-").Append(i).Append('\n');
        }
        File.WriteAllText(path, big.ToString());
        Assert.Equal(["line-197", "line-198", "line-199"], CoreLogTail.ReadLastLines(path, 3));
        // 只读末尾若干字节时丢弃开头不完整的一行
        var tailBytes = CoreLogTail.ReadLastLines(path, 1000, maxBytes: 30);
        Assert.All(tailBytes, l => Assert.StartsWith("line-", l));
        Assert.Equal("line-199", tailBytes[^1]);
        Assert.Empty(CoreLogTail.ReadLastLines(Path.Combine(dir.Path, "missing.log"), 5));
    }

    // ---------------- 接管决策与退出语义 ----------------

    [Fact]
    public void AdoptionDecision_CoversInvalidExitedOrphanChangedAndUpdated()
    {
        var profile = new NetworkProfile { NetworkId = "net1", DisplayName = "N", ConfigToml = "a = 1" };
        var record = SampleRecord("net1");
        record.ConfigToml = profile.ConfigToml;
        record.ConfigSha256 = CoreRunFiles.Sha256Hex(profile.ConfigToml);
        record.CoreVersion = "sha256:aa";

        Assert.Equal(CoreAdoptAction.DiscardInvalid, CoreAdoption.Decide(null, true, profile, false, null).Action);
        Assert.Equal(CoreAdoptAction.DiscardInvalid, CoreAdoption.Decide(SampleRecord("net1", pid: 0), true, profile, false, null).Action);
        Assert.Equal(CoreAdoptAction.DiscardExited, CoreAdoption.Decide(record, false, profile, false, null).Action);
        Assert.Equal(CoreAdoptAction.DiscardExited, CoreAdoption.Decide(record, false, null, false, null).Action);
        Assert.Equal(CoreAdoptAction.StopOrphan, CoreAdoption.Decide(record, true, null, false, null).Action);
        Assert.Equal(CoreAdoptAction.Skip, CoreAdoption.Decide(record, true, profile, true, null).Action);

        Assert.Equal(new CoreAdoptDecision(CoreAdoptAction.Adopt), CoreAdoption.Decide(record, true, profile, false, "sha256:aa"));
        Assert.Equal(new CoreAdoptDecision(CoreAdoptAction.Adopt), CoreAdoption.Decide(record, true, profile, false, null)); // 当前核心未知：不比较
        Assert.Equal(new CoreAdoptDecision(CoreAdoptAction.Adopt, CoreUpdated: true), CoreAdoption.Decide(record, true, profile, false, "sha256:bb"));
        var changed = new NetworkProfile { NetworkId = "net1", DisplayName = "N", ConfigToml = "a = 2" };
        Assert.Equal(new CoreAdoptDecision(CoreAdoptAction.Adopt, ConfigChanged: true), CoreAdoption.Decide(record, true, changed, false, "sha256:aa"));
    }

    [Fact]
    public void UnexpectedExit_DescribesUnknownExitCode()
    {
        Assert.Equal("退出码 3", new UnexpectedCoreExit("n", "N", 3, []).ExitCodeText);
        Assert.Equal("退出码未知", new UnexpectedCoreExit("n", "N", null, []).ExitCodeText);
        Assert.Equal("退出码 -1", UnexpectedCoreExit.DescribeExitCode(-1));
    }

    [Fact]
    public async Task ManagerDispose_StopsCoresNormally_ButKeepsThemForUpdateRestart()
    {
        using var env = new CoreEnv();
        var profile = new NetworkProfile { NetworkId = "keep", DisplayName = "保留" };
        List<NetworkProfile> profiles = [profile];

        // 正常关闭：停止全部网络，删除运行记录
        var host1 = new RecordingHost(env);
        await using (var mgr = env.CreateManager(host1))
        {
            await mgr.StartNetworkAsync(profile, () => profiles);
            Assert.True(File.Exists(env.RecordPath("keep")));
        }
        Assert.True(host1.Last!.Stopped);
        Assert.False(host1.KeepRequested);
        Assert.False(File.Exists(env.RecordPath("keep")));

        // 更新后重启：不停止，只断开；运行记录与运行时配置保留，主机不发送 shutdown
        var host2 = new RecordingHost(env);
        var mgr2 = env.CreateManager(host2);
        await mgr2.StartNetworkAsync(profile, () => profiles);
        mgr2.KeepCoresRunningOnDispose();
        await mgr2.DisposeAsync();
        Assert.False(host2.Last!.Stopped);
        Assert.True(host2.Last.Detached);
        Assert.True(host2.KeepRequested);
        Assert.True(File.Exists(env.RecordPath("keep")));
        Assert.True(File.Exists(Path.Combine(env.NetworksDir, "keep.toml")));
    }

    // ---------------- 端到端：分离启动 → 丢弃 manager → 新 manager 接管 ----------------

    [Fact]
    public async Task StopRefused_KeepsShowingRunning_RefusesASecondCore_AndCanStopAgain()
    {
        using var env = new CoreEnv();
        var profile = new NetworkProfile { NetworkId = "refuse", DisplayName = "拒绝停止" };
        List<NetworkProfile> profiles = [profile];
        var host = new RefusingStopHost(env.LocalHost());
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        await using var mgr = env.CreateManager(host, guard);
        await mgr.StartNetworkAsync(profile, () => profiles);
        await WaitUntilAsync(() => mgr.GetLogs("refuse").Any(l => l.EndsWith("] ready", StringComparison.Ordinal)));
        var record = CoreRunFiles.TryRead(env.RecordPath("refuse"));
        Assert.NotNull(record);
        using var watch = Process.GetProcessById(record!.Pid);

        // 停止被拒绝（如拒绝了管理员授权）：如实返回失败，仍显示为运行中，而不是“已断开”
        host.RefuseStop = true;
        var statuses = new List<List<EasyTierExt.Contracts.Models.HostNetworkStatus>>();
        mgr.NetworksChanged += statuses.Add;
        Assert.False(await mgr.StopNetworkAsync("refuse", () => profiles));
        Assert.True(mgr.IsNetworkRunning("refuse"));
        Assert.True(mgr.GetNetworkStatuses(profiles)[0].Running);
        Assert.True(statuses[^1][0].Running);
        Assert.Contains(mgr.GetLogs("refuse"), l => l.Contains("可以再次断开"));
        Assert.False(watch.HasExited);

        // 旧核心还在：重新连接不会再起一个
        await Assert.ThrowsAsync<InvalidOperationException>(() => mgr.StartNetworkAsync(profile, () => profiles));
        Assert.True(mgr.IsNetworkRunning("refuse"));

        // 再次断开（这次允许）：真正结束
        host.RefuseStop = false;
        Assert.True(await mgr.StopNetworkAsync("refuse", () => profiles));
        Assert.True(watch.WaitForExit(10000));
        Assert.False(mgr.IsNetworkRunning("refuse"));
        Assert.False(File.Exists(env.RecordPath("refuse")));
    }

    [Fact]
    public async Task EndToEnd_DetachedCoreSurvivesManagerAndJob_IsAdopted_ShowsLogs_AndStops()
    {
        using var env = new CoreEnv();
        var profile = new NetworkProfile { NetworkId = "e2e", DisplayName = "端到端" };
        List<NetworkProfile> profiles = [profile];

        int pid;
        var guard1 = ChildProcessGuard.CreateForCurrentPlatform();
        var mgr1 = env.CreateManager(env.LocalHost(), guard1);
        await mgr1.StartNetworkAsync(profile, () => profiles);
        await WaitUntilAsync(() => mgr1.GetLogs("e2e").Any(l => l.EndsWith("] ready", StringComparison.Ordinal)));
        var record = CoreRunFiles.TryRead(env.RecordPath("e2e"));
        Assert.NotNull(record);
        Assert.Equal(FakeCore.ProcessName, record!.ProcessName);
        Assert.Equal(CoreRunFiles.GetLogPath(env.CoresDir, "e2e"), record.LogPath);
        Assert.Equal(CoreRunFiles.Sha256Hex(profile.ConfigToml), record.ConfigSha256);
        Assert.Equal(CoreRunFiles.TryGetFileFingerprint(env.CoreExe), record.CoreVersion);
        pid = record.Pid;
        using var watch = Process.GetProcessById(pid);

        // 模拟“更新后重启”：manager 不停止核心；关闭子进程托管（Windows Job Object kill-on-close）也不影响它
        mgr1.KeepCoresRunningOnDispose();
        await mgr1.DisposeAsync();
        guard1.Dispose();
        Assert.False(watch.WaitForExit(1500));
        Assert.True(File.Exists(env.RecordPath("e2e")));

        // 新 manager 接管
        using var guard2 = ChildProcessGuard.CreateForCurrentPlatform();
        await using var mgr2 = env.CreateManager(env.LocalHost(), guard2);
        var exits = new List<UnexpectedCoreExit>();
        mgr2.CoreExitedUnexpectedly += exits.Add;
        var report = await mgr2.AdoptRunningCoresAsync(() => profiles);
        Assert.Equal(["e2e"], report.AdoptedNetworkIds);
        Assert.Empty(report.Notes);
        Assert.True(mgr2.IsNetworkRunning("e2e"));
        Assert.True(mgr2.GetNetworkStatuses(profiles)[0].Running);
        await WaitUntilAsync(() => mgr2.GetLogs("e2e").Any(l => l.EndsWith("] ready", StringComparison.Ordinal))); // 回放日志末尾
        var logs = mgr2.GetLogs("e2e");
        Assert.Contains(logs, l => l.Contains("[Host] 已接管运行中的核心 端到端") && l.Contains($"PID={pid}"));
        Assert.DoesNotContain(logs, l => l.Contains("核心已更新") || l.Contains("配置在核心运行期间已修改"));

        // 之后写入日志文件的内容持续读到
        Append(record.LogPath!, "appended-after-adopt\n");
        await WaitUntilAsync(() => mgr2.GetLogs("e2e").Any(l => l.EndsWith("] appended-after-adopt", StringComparison.Ordinal)),
            () => string.Join('\n', mgr2.GetLogs("e2e")) + "\n--- file:\n" + ReadShared(record.LogPath!));

        // 自动启动不会重启已接管的网络；停止接管的核心
        await mgr2.StopNetworkAsync("e2e", () => profiles);
        Assert.True(watch.WaitForExit(10000));
        Assert.False(mgr2.IsNetworkRunning("e2e"));
        Assert.False(File.Exists(env.RecordPath("e2e")));
        Assert.Empty(exits);
    }

    [Fact]
    public async Task Adopt_CleansStaleRecords_StopsOrphans_FlagsChanges_AndReportsUnexpectedExit()
    {
        using var env = new CoreEnv();
        static string Toml(string name, int ip) =>
            $"ipv4 = \"10.77.{ip}.1/24\"\ndhcp = false\nlisteners = []\n[network_identity]\nnetwork_name = \"{name}\"\n";
        var keep = new NetworkProfile { NetworkId = "keep", DisplayName = "保留", ConfigToml = Toml("keep", 1) };
        var gone = new NetworkProfile { NetworkId = "gone", DisplayName = "已删除", ConfigToml = Toml("gone", 2) };
        List<NetworkProfile> all = [keep, gone];

        var mgr1 = env.CreateManager(env.LocalHost());
        await mgr1.StartNetworkAsync(keep, () => all);
        await mgr1.StartNetworkAsync(gone, () => all);
        var keepPid = CoreRunFiles.TryRead(env.RecordPath("keep"))!.Pid;
        var gonePid = CoreRunFiles.TryRead(env.RecordPath("gone"))!.Pid;
        mgr1.KeepCoresRunningOnDispose();
        await mgr1.DisposeAsync();
        using var watchKeep = Process.GetProcessById(keepPid);
        using var watchGone = Process.GetProcessById(gonePid);

        // 已退出的核心（PID 已不存在）、损坏的记录
        var stale = SampleRecord("stale", pid: int.MaxValue - 7);
        CoreRunFiles.Write(env.CoresDir, stale);
        File.WriteAllText(Path.Combine(env.NetworksDir, "stale.toml"), "secret");
        File.WriteAllText(CoreRunFiles.GetRecordPath(env.CoresDir, "broken"), "{");
        File.WriteAllText(Path.Combine(env.NetworksDir, "broken.toml"), "secret");
        // 更新时被改名的旧核心文件（不再被占用）
        var leftover = Path.Combine(env.CoreDir, PlatformInfo.CoreExeName + ".old-20261130120000");
        File.WriteAllText(leftover, "old");

        // 网络“gone”已被删除；“keep”的配置在运行期间被修改；核心程序已更新
        keep.ConfigToml += "\n# changed\n";
        File.WriteAllText(env.CoreExe, "new core");
        List<NetworkProfile> remaining = [keep];
        await using var mgr2 = env.CreateManager(env.LocalHost());
        var exits = new List<UnexpectedCoreExit>();
        mgr2.CoreExitedUnexpectedly += e => { lock (exits) exits.Add(e); };
        var report = await mgr2.AdoptRunningCoresAsync(() => remaining);

        Assert.Equal(["keep"], report.AdoptedNetworkIds);
        Assert.True(watchGone.WaitForExit(10000));
        Assert.False(File.Exists(env.RecordPath("gone")));
        Assert.False(File.Exists(env.RecordPath("stale")));
        Assert.False(File.Exists(Path.Combine(env.NetworksDir, "stale.toml")));
        Assert.False(File.Exists(CoreRunFiles.GetRecordPath(env.CoresDir, "broken")));
        Assert.False(File.Exists(Path.Combine(env.NetworksDir, "broken.toml")));
        Assert.False(File.Exists(leftover));
        var logs = mgr2.GetLogs("keep");
        Assert.Contains(logs, l => l.Contains("配置在核心运行期间已修改"));
        Assert.Contains(logs, l => l.Contains("核心已更新"));
        // 冲突检查按实际运行的（启动时的）配置
        Assert.True(mgr2.IsNetworkRunning("keep"));

        // 接管的核心自己退出：按意外退出通知（Windows 能取得退出码，Unix 上退出码未知）
        watchKeep.Kill(entireProcessTree: true);
        await WaitUntilAsync(() => { lock (exits) return exits.Count == 1; });
        Assert.Equal("keep", exits[0].NetworkId);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(exits[0].ExitCode);
        }
        Assert.False(mgr2.IsNetworkRunning("keep"));
        Assert.False(File.Exists(env.RecordPath("keep")));
    }

    [Fact]
    public void UpdateLeftovers_AreRecognized_AndOnlyUnlockedOnesDeleted()
    {
        Assert.True(CoreRunFiles.IsUpdateLeftover("easytier-core.exe.old-20261130120000"));
        Assert.True(CoreRunFiles.IsUpdateLeftover("wintun.dll.old-20261130120000"));
        Assert.False(CoreRunFiles.IsUpdateLeftover("easytier-core.exe"));
        Assert.False(CoreRunFiles.IsUpdateLeftover("notes.old-abc"));
        Assert.False(CoreRunFiles.IsUpdateLeftover(".old-20261130120000"));

        using var dir = new TempDir();
        var free = Path.Combine(dir.Path, "a.dll.old-20261130120000");
        var busy = Path.Combine(dir.Path, "sub", "b.dll.old-20261130120000");
        var normal = Path.Combine(dir.Path, "c.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(busy)!);
        File.WriteAllText(free, "x");
        File.WriteAllText(busy, "x");
        File.WriteAllText(normal, "x");
        using (OperatingSystem.IsWindows() ? new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
        {
            int deleted = CoreRunFiles.CleanupUpdateLeftovers(dir.Path);
            Assert.False(File.Exists(free));
            Assert.True(File.Exists(normal));
            Assert.Equal(OperatingSystem.IsWindows(), File.Exists(busy)); // Windows 上仍被占用的留到下次
            Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, deleted);
        }
    }

    // ---------------- 更新脚本 ----------------

    [Fact]
    public void UpdaterPowerShellScript_SkipsIdenticalCoreFiles_AndRenamesLockedOnes()
    {
        var script = ClientUpdateService.BuildUpdaterPowerShellScript(@"C:\Temp\stage", @"C:\Temp\stage\x", @"C:\App", 4321);
        Assert.Contains("Get-Sha256", script);
        Assert.Contains("Test-Locked", script);
        Assert.Contains("'.old-' + $stamp", script);
        Assert.Contains("Get-Date -Format 'yyyyMMddHHmmss'", script);
        // 先处理 core\ 下被占用的文件，再 robocopy
        Assert.True(script.IndexOf("Move-Aside $old", StringComparison.Ordinal) < script.IndexOf("& robocopy", StringComparison.Ordinal));
        // 旧的 x64 驱动删不掉时改名
        Assert.Contains("if (Test-Path -LiteralPath $oldDriver) { Move-Aside $oldDriver }", script);

        var sh = ClientUpdateService.BuildUpdaterShellScript("/tmp/stage", "/tmp/stage/x", "/opt/app", 1, HostOs.Linux);
        // Unix：先删除再复制（新 inode），运行中的核心不受影响
        Assert.True(sh.IndexOf("rm -f \"$dst/$f\"", StringComparison.Ordinal) < sh.IndexOf("cp -R \"$src/.\" \"$dst/\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UpdaterPowerShellScript_OnWindows_LeavesRunningCoreFilesUsable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(ps))
        {
            return;
        }
        using var dir = new TempDir();
        var stage = Path.Combine(dir.Path, "stage");
        var src = Path.Combine(stage, "extracted");
        var dst = Path.Combine(dir.Path, "app");
        Directory.CreateDirectory(Path.Combine(src, "core"));
        Directory.CreateDirectory(Path.Combine(dst, "core"));
        File.WriteAllText(Path.Combine(src, "core", "same.dll"), "same");
        File.WriteAllText(Path.Combine(dst, "core", "same.dll"), "same");
        File.WriteAllText(Path.Combine(src, "core", "busy.dll"), "new");
        File.WriteAllText(Path.Combine(dst, "core", "busy.dll"), "old");
        File.WriteAllText(Path.Combine(src, "core", "free.dll"), "new");
        File.WriteAllText(Path.Combine(dst, "core", "free.dll"), "old");
        File.WriteAllText(Path.Combine(src, "readme.txt"), "new");
        var sameTime = File.GetLastWriteTimeUtc(Path.Combine(dst, "core", "same.dll"));
        var marker = Path.Combine(dir.Path, "failed.txt");
        var scriptPath = Path.Combine(dir.Path, "updater.ps1");
        File.WriteAllText(scriptPath, ClientUpdateService.BuildUpdaterPowerShellScript(stage, src, dst, waitPid: int.MaxValue - 1, marker),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // 模拟运行中的核心占用的文件：可以读、可以改名，不能写（与已加载的 DLL / 运行中的 exe 相同）
        using (var busy = new FileStream(Path.Combine(dst, "core", "busy.dll"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        using (var sameLock = new FileStream(Path.Combine(dst, "core", "same.dll"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            var psi = new ProcessStartInfo(ps) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath })
            {
                psi.ArgumentList.Add(a);
            }
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
        }

        var listing = string.Join(", ", Directory.GetFiles(Path.Combine(dst, "core")).Select(f => Path.GetFileName(f) + "@" + File.GetLastWriteTimeUtc(f).Ticks)) + " same0@" + sameTime.Ticks;
        Assert.True(Directory.GetFiles(Path.Combine(dst, "core"), "same.dll.old-*").Length == 0, listing);
        Assert.Equal("new", File.ReadAllText(Path.Combine(dst, "core", "busy.dll")));
        var renamed = Assert.Single(Directory.GetFiles(Path.Combine(dst, "core"), "busy.dll.old-*"));
        Assert.Equal("old", File.ReadAllText(renamed));
        Assert.True(CoreRunFiles.IsUpdateLeftover(Path.GetFileName(renamed)));
        Assert.Equal("new", File.ReadAllText(Path.Combine(dst, "core", "free.dll")));
        Assert.Empty(Directory.GetFiles(Path.Combine(dst, "core"), "free.dll.old-*")); // 未被占用的直接覆盖
        Assert.Equal("same", File.ReadAllText(Path.Combine(dst, "core", "same.dll")));
        Assert.Equal(sameTime, File.GetLastWriteTimeUtc(Path.Combine(dst, "core", "same.dll"))); // 内容相同的不复制
        Assert.Equal("new", File.ReadAllText(Path.Combine(dst, "readme.txt")));
        // 没有主程序可启动：写入失败说明（复制本身成功）
        Assert.DoesNotContain("robocopy 退出码", File.ReadAllText(marker));
    }

    // ---------------- 辅助 ----------------

    private static CoreRunRecord SampleRecord(string networkId, int pid = 4242, long startTime = 123456789) => new()
    {
        NetworkId = networkId,
        Pid = pid,
        StartTime = startTime,
        ProcessName = "easytier-core",
        CoreExePath = "/opt/app/core/easytier-core",
        CoreVersion = "sha256:00",
        RpcPort = 15890,
        DevName = "easytier_ext",
        ConfigPath = "/data/config/networks/" + networkId + ".toml",
        ConfigToml = "instance_name = \"x\"\n",
        ConfigSha256 = CoreRunFiles.Sha256Hex("instance_name = \"x\"\n"),
        LogPath = "/data/run/cores/" + networkId + ".log",
        LaunchMode = "本机直接启动",
        ClientVersion = "2.0.2",
        StartedAtUtc = new DateTime(2026, 11, 30, 1, 2, 3, DateTimeKind.Utc)
    };

    private static void Append(string path, string text)
    {
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var bytes = Encoding.UTF8.GetBytes(text);
        fs.Write(bytes);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? describe = null)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > Timeout)
            {
                throw new TimeoutException("等待条件超时" + (describe is null ? string.Empty : "\n" + describe()));
            }
            await Task.Delay(50);
        }
    }

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        return reader.ReadToEnd();
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"etdt-{Guid.NewGuid():N}"[..13]);
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                    return;
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
        }
    }

    /// <summary>数据目录与假核心目录（核心程序是空文件，真正运行的是 <see cref="FakeCore"/> 的 shell 脚本）。</summary>
    private sealed class CoreEnv : IDisposable
    {
        private readonly TempDir _dir = new();
        private readonly List<IDisposable> _guards = [];

        public CoreEnv()
        {
            DataRoot = _dir.Path;
            CoreDir = Path.Combine(DataRoot, "core");
            Directory.CreateDirectory(CoreDir);
            CoreExe = Path.Combine(CoreDir, PlatformInfo.CoreExeName);
            File.WriteAllText(CoreExe, "fake core");
            File.WriteAllText(Path.Combine(CoreDir, PlatformInfo.CliExeName), string.Empty);
            NetworksDir = CoreHelperProtocol.GetNetworksConfigDirectory(DataRoot);
            CoresDir = CoreRunFiles.GetDirectory(DataRoot);
        }

        public string DataRoot { get; }
        public string CoreDir { get; }
        public string CoreExe { get; }
        public string NetworksDir { get; }
        public string CoresDir { get; }

        public string RecordPath(string networkId) => CoreRunFiles.GetRecordPath(CoresDir, networkId);

        public LocalCoreProcessHost LocalHost() => new(CoreDir, "测试启动", FakeCore.Launcher(FakeCore.LongRunning));

        public EasyTierManager CreateManager(ICoreProcessHost host, IChildProcessGuard? guard = null)
        {
            if (guard is null)
            {
                guard = ChildProcessGuard.CreateForCurrentPlatform();
                _guards.Add(guard);
            }
            return new EasyTierManager(DataRoot, guard, CoreDir, DataRoot, host);
        }

        public void Dispose()
        {
            // 结束测试留下的假核心
            foreach (var file in CoreRunFiles.ListRecordFiles(CoresDir))
            {
                if (CoreRunFiles.TryRead(file) is { } r)
                {
                    try { CoreProcessInspector.KillAsync(r.Identity, TimeSpan.FromSeconds(3)).Wait(); } catch { }
                }
            }
            foreach (var g in _guards)
            {
                try { g.Dispose(); } catch { }
            }
            _dir.Dispose();
        }
    }

    /// <summary>真实启动假核心，但 <see cref="RefuseStop"/> 时停止请求无效（模拟拒绝管理员授权等）。</summary>
    private sealed class RefusingStopHost(LocalCoreProcessHost inner) : ICoreProcessHost
    {
        public bool RefuseStop { get; set; }
        public string CoreExePath => inner.CoreExePath;
        public string CliExePath => inner.CliExePath;
        public bool IsCoreAvailable => inner.IsCoreAvailable;
        public string Description => inner.Description;

        public async Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default) =>
            new RefusingProcess(await inner.StartAsync(request, ct), this);

        public Task PrepareAsync(CancellationToken ct = default) => ((ICoreProcessHost)inner).PrepareAsync(ct);

        public Task KillDetachedAsync(CoreProcessIdentity identity, TimeSpan timeout) =>
            RefuseStop ? Task.CompletedTask : ((ICoreProcessHost)inner).KillDetachedAsync(identity, timeout);

        public void KeepCoresOnDispose() => ((ICoreProcessHost)inner).KeepCoresOnDispose();

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class RefusingProcess(ICoreProcess inner, RefusingStopHost host) : ICoreProcess
    {
        public int Id => inner.Id;
        public bool HasExited => inner.HasExited;
        public long StartTime => inner.StartTime;
        public string ProcessName => inner.ProcessName;
        public string? LogPath => inner.LogPath;
        public Task StopAsync(TimeSpan timeout) => host.RefuseStop ? Task.CompletedTask : inner.StopAsync(timeout);
        public void Detach() => inner.Detach();
    }

    /// <summary>记录停止与断开的测试主机：进程有身份（写运行记录），但不是真实进程。</summary>
    private sealed class RecordingHost(CoreEnv env) : ICoreProcessHost
    {
        public string CoreExePath { get; } = env.CoreExe;
        public string CliExePath { get; } = Path.Combine(env.CoreDir, PlatformInfo.CliExeName);
        public bool IsCoreAvailable => true;
        public string Description => "测试启动";
        public FakeProcess? Last { get; private set; }
        public bool KeepRequested { get; private set; }

        public Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default)
        {
            Last = new FakeProcess();
            return Task.FromResult<ICoreProcess>(Last);
        }

        public void KeepCoresOnDispose() => KeepRequested = true;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeProcess : ICoreProcess
    {
        public int Id => 4242;
        public long StartTime => 987;
        public string ProcessName => "easytier-core";
        public bool HasExited => Stopped;
        public bool Stopped { get; private set; }
        public bool Detached { get; private set; }

        public Task StopAsync(TimeSpan timeout)
        {
            Stopped = true;
            return Task.CompletedTask;
        }

        public void Detach() => Detached = true;
    }
}
