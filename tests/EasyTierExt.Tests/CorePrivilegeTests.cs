using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>启动时提权与“免重复授权”：Linux setcap、macOS 常驻助手（LaunchDaemon）的决策、脚本与守护进程服务。</summary>
public class CorePrivilegeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    // ---------------- Linux ----------------

    [Fact]
    public void LinuxSetcap_Decide_FollowsConditions()
    {
        const string setcap = "/usr/sbin/setcap", pkexec = "/usr/bin/pkexec";
        Assert.Equal(LinuxSetcapAction.NotNeeded, LinuxCorePrivilege.Decide(true, false, setcap, pkexec, false, true).Action);
        Assert.Equal(LinuxSetcapAction.NotNeeded, LinuxCorePrivilege.Decide(false, true, setcap, pkexec, false, true).Action);
        Assert.Equal(LinuxSetcapAction.Disabled, LinuxCorePrivilege.Decide(false, false, setcap, pkexec, false, false).Action);
        Assert.Equal(LinuxSetcapAction.MissingTools, LinuxCorePrivilege.Decide(false, false, null, pkexec, false, true).Action);
        Assert.Equal(LinuxSetcapAction.MissingTools, LinuxCorePrivilege.Decide(false, false, setcap, null, false, true).Action);
        Assert.Equal(LinuxSetcapAction.NosuidMount, LinuxCorePrivilege.Decide(false, false, setcap, pkexec, true, true).Action);
        var grant = LinuxCorePrivilege.Decide(false, false, setcap, pkexec, false, true);
        Assert.Equal(LinuxSetcapAction.Grant, grant.Action);
        // 已有能力时即使关闭开关也不算失败
        Assert.Equal(LinuxSetcapAction.NotNeeded, LinuxCorePrivilege.Decide(false, true, null, null, true, false).Action);
    }

    [Fact]
    public void NosuidFlag_IsBit2_AndSetcapIsNeverSearchedOnPath()
    {
        Assert.True(CoreFileCapabilities.IsNosuidFlag(2));
        Assert.True(CoreFileCapabilities.IsNosuidFlag(0x1000 | 2));
        Assert.False(CoreFileCapabilities.IsNosuidFlag(0));
        Assert.False(CoreFileCapabilities.IsNosuidFlag(1 | 4));

        // 以 root 执行的 setcap 不能取自用户可控的 PATH
        var dir = Path.Combine(Path.GetTempPath(), "etp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "setcap"), string.Empty);
            Assert.Null(CoreHelperLaunchers.FindExecutable("setcap", [], string.Empty));
            Assert.NotNull(CoreHelperLaunchers.FindExecutable("setcap", [], dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LinuxSetcap_RunsPkexecSetcap_AndVerifiesCapability()
    {
        var core = Path.Combine(Path.GetTempPath(), "etp-core-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(core, string.Empty);
        try
        {
            var probe = new LinuxCoreProbe(false, false, "/usr/sbin/setcap", "/usr/bin/pkexec", false);
            ProcessStartInfo? seen = null;
            Task<CoreHelperLaunchResult> Ok(ProcessStartInfo psi, CancellationToken _) { seen = psi; return Task.FromResult(new CoreHelperLaunchResult(0, "")); }

            var granted = await LinuxCorePrivilege.TryGrantCoreCapabilityAsync(core, probe, true, Ok, () => true, default);
            Assert.True(granted.Success);
            Assert.Equal("/usr/bin/pkexec", seen!.FileName);
            Assert.Equal(["/usr/sbin/setcap", "cap_net_admin,cap_net_raw+ep", core], seen.ArgumentList);

            // 命令成功但能力没生效（例如文件系统不支持 xattr）
            var noEffect = await LinuxCorePrivilege.TryGrantCoreCapabilityAsync(core, probe, true, Ok, () => false, default);
            Assert.False(noEffect.Success);
            Assert.Contains("没有生效", noEffect.Message);

            // 用户取消 / 授权失败
            var dismissed = await LinuxCorePrivilege.TryGrantCoreCapabilityAsync(core, probe, true,
                (_, _) => Task.FromResult(new CoreHelperLaunchResult(126, "")), () => false, default);
            Assert.False(dismissed.Success);
            Assert.Contains("取消", dismissed.Message);
            var failed = await LinuxCorePrivilege.TryGrantCoreCapabilityAsync(core, probe, true,
                (_, _) => Task.FromResult(new CoreHelperLaunchResult(2, "boom")), () => false, default);
            Assert.False(failed.Success);
            Assert.Contains("boom", failed.Message);

            // 不满足条件时不运行 pkexec
            bool ran = false;
            Task<CoreHelperLaunchResult> Never(ProcessStartInfo psi, CancellationToken _) { ran = true; return Task.FromResult(new CoreHelperLaunchResult(0, "")); }
            var nosuid = await LinuxCorePrivilege.TryGrantCoreCapabilityAsync(core, probe with { IsNosuid = true }, true, Never, () => true, default);
            Assert.False(nosuid.Success);
            var already = await LinuxCorePrivilege.TryGrantCoreCapabilityAsync(core, probe with { HasCapability = true }, true, Never, () => true, default);
            Assert.True(already.Success);
            Assert.False(ran);

            Assert.Equal(["/usr/sbin/setcap", "-r", core], LinuxCorePrivilege.BuildSetcapRemoveArguments("/usr/sbin/setcap", core));
        }
        finally
        {
            File.Delete(core);
        }
    }

    // ---------------- 启动方式选择（含 macOS 常驻助手） ----------------

    [Fact]
    public void Decide_UsesDaemon_OnlyOnMac_AndOverridesStillWin()
    {
        var mac = CoreProcessHosts.Decide(false, false, false, () => false, null, () => true);
        Assert.Equal(CoreLaunchMode.Daemon, mac.Mode);
        Assert.Equal(CoreProcessHosts.DaemonDescription, mac.Description);

        Assert.Equal(CoreLaunchMode.Helper, CoreProcessHosts.Decide(false, false, false, () => false, null, () => false).Mode);
        Assert.Equal(CoreLaunchMode.Helper, CoreProcessHosts.Decide(false, false, false, () => false, "helper", () => true).Mode);
        Assert.Equal(CoreLaunchMode.Local, CoreProcessHosts.Decide(false, false, false, () => false, "local", () => true).Mode);
        Assert.Equal(CoreLaunchMode.Local, CoreProcessHosts.Decide(false, false, true, () => false, null, () => true).Mode);
        // Linux 不看常驻助手
        Assert.Equal(CoreLaunchMode.Helper, CoreProcessHosts.Decide(false, true, false, () => false, null, () => true).Mode);
        Assert.Equal(CoreLaunchMode.Local, CoreProcessHosts.Decide(true, false, false, () => false, "helper", () => true).Mode);
    }

    [Fact]
    public void MacDaemonPlan_DecidesInstallReinstallOrUse()
    {
        // 就绪：直接用（关了开关也不静默卸载）
        Assert.Equal(MacDaemonAction.UseExisting, MacDaemonPlan.Decide(false, true, MacDaemonState.Ready, true, true));
        Assert.Equal(MacDaemonAction.UseExisting, MacDaemonPlan.Decide(false, false, MacDaemonState.Ready, true, true));
        // 开关打开：缺失 → 安装；版本不符 / 失效 → 重装
        Assert.Equal(MacDaemonAction.Install, MacDaemonPlan.Decide(false, true, MacDaemonState.NotInstalled, true, true));
        Assert.Equal(MacDaemonAction.Reinstall, MacDaemonPlan.Decide(false, true, MacDaemonState.VersionMismatch, true, true));
        Assert.Equal(MacDaemonAction.Reinstall, MacDaemonPlan.Decide(false, true, MacDaemonState.Unreachable, true, true));
        // 开关关闭：不装；版本不符也不动
        Assert.Equal(MacDaemonAction.None, MacDaemonPlan.Decide(false, false, MacDaemonState.NotInstalled, true, true));
        Assert.Equal(MacDaemonAction.None, MacDaemonPlan.Decide(false, false, MacDaemonState.VersionMismatch, true, true));
        // 条件不满足
        Assert.Equal(MacDaemonAction.None, MacDaemonPlan.Decide(false, true, MacDaemonState.NotInstalled, false, true));
        Assert.Equal(MacDaemonAction.None, MacDaemonPlan.Decide(false, true, MacDaemonState.NotInstalled, true, false));
        Assert.Equal(MacDaemonAction.None, MacDaemonPlan.Decide(true, true, MacDaemonState.NotInstalled, true, true));

        Assert.Equal(MacDaemonState.Ready, MacDaemonPlan.Classify(true, true, "2.0.1", "2.0.1"));
        Assert.Equal(MacDaemonState.VersionMismatch, MacDaemonPlan.Classify(true, true, "2.0.0", "2.0.1"));
        Assert.Equal(MacDaemonState.Unreachable, MacDaemonPlan.Classify(true, false, null, "2.0.1"));
        Assert.Equal(MacDaemonState.Unreachable, MacDaemonPlan.Classify(false, true, null, "2.0.1"));
        Assert.Equal(MacDaemonState.NotInstalled, MacDaemonPlan.Classify(false, false, null, "2.0.1"));
    }

    // ---------------- 脚本与 plist ----------------

    [Fact]
    public void Plist_HasLabelArgumentsAndKeepAlive_WithXmlEscaping()
    {
        var plist = MacDaemonInstaller.BuildPlist("/Library/PrivilegedHelperTools/com.easytier-ext.corehelper/EasyTierClient", 501, "2.0.1&<x>");
        Assert.Contains("<key>Label</key><string>com.easytier-ext.corehelper</string>", plist);
        Assert.Contains("<string>/Library/PrivilegedHelperTools/com.easytier-ext.corehelper/EasyTierClient</string><string>--core-daemon</string><string>--uid</string><string>501</string><string>--version</string><string>2.0.1&amp;&lt;x&gt;</string>", plist);
        Assert.Contains("<key>RunAtLoad</key><true/>", plist);
        Assert.Contains("<key>KeepAlive</key><true/>", plist);
        // 守护进程退出 / 重装时 launchd 不结束已分离的核心
        Assert.Contains("<key>AbandonProcessGroup</key><true/>", plist);
        Assert.DoesNotContain('\n', plist);
        System.Xml.Linq.XDocument.Parse(plist.Replace("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">", string.Empty));
    }

    [Fact]
    public void InstallScript_CopiesToRootOwnedLocation_QuotesPaths_AndBootstraps()
    {
        const string source = "/Applications/EasyTier with 'Ext'.app/Contents/MacOS";
        var script = MacDaemonInstaller.BuildInstallScript(source, 501, "2.0.1");
        var quotedSource = CoreHelperLaunchers.ShellQuote(source);
        Assert.Contains("'/Applications/EasyTier with '\\''Ext'\\''.app/Contents/MacOS'", script);
        Assert.Contains($"/usr/bin/ditto {quotedSource} '/Library/PrivilegedHelperTools/com.easytier-ext.corehelper.new'", script);
        // 安全：root:wheel、去掉组 / 其他用户写权限、删除符号链接
        Assert.Contains("/usr/sbin/chown -R root:wheel '/Library/PrivilegedHelperTools/com.easytier-ext.corehelper.new'", script);
        Assert.Contains("/bin/chmod -R go-w '/Library/PrivilegedHelperTools/com.easytier-ext.corehelper.new'", script);
        Assert.Contains("-type l -exec /bin/rm -f {} +", script);
        Assert.Contains("/bin/mv '/Library/PrivilegedHelperTools/com.easytier-ext.corehelper.new' '/Library/PrivilegedHelperTools/com.easytier-ext.corehelper'", script);
        Assert.Contains("'/Library/LaunchDaemons/com.easytier-ext.corehelper.plist'", script);
        Assert.Contains("/bin/launchctl bootstrap system '/Library/LaunchDaemons/com.easytier-ext.corehelper.plist' || /bin/launchctl load -w", script);
        Assert.Contains("--core-daemon", script);
        Assert.Contains("<string>501</string>", script);
        Assert.DoesNotContain('\n', script);
        // 守护进程执行的是安装目录里的副本，而不是用户可写的源目录
        Assert.Contains($"<string>/Library/PrivilegedHelperTools/com.easytier-ext.corehelper/{PlatformInfo.ClientExecutableName}</string>", script);

        var uninstall = MacDaemonInstaller.BuildUninstallScript();
        Assert.Contains("/bin/launchctl bootout system/com.easytier-ext.corehelper", uninstall);
        Assert.Contains("/bin/rm -rf '/Library/PrivilegedHelperTools/com.easytier-ext.corehelper'", uninstall);
        Assert.Contains("/bin/rm -f '/Library/LaunchDaemons/com.easytier-ext.corehelper.plist'", uninstall);
    }

    [Fact]
    public async Task InstallAndUninstall_RunOsascriptWithAdministratorPrivileges()
    {
        ProcessStartInfo? seen = null;
        Task<CoreHelperLaunchResult> Run(ProcessStartInfo psi, CancellationToken _) { seen = psi; return Task.FromResult(new CoreHelperLaunchResult(0, "")); }
        var ok = await MacDaemonInstaller.InstallAsync("/Applications/X.app/Contents/MacOS", 501, "2.0.1", default, Run);
        Assert.True(ok.Success);
        Assert.Equal("/usr/bin/osascript", seen!.FileName);
        Assert.Equal("-e", seen.ArgumentList[0]);
        var apple = seen.ArgumentList[1];
        Assert.StartsWith("do shell script \"", apple);
        Assert.Contains("with administrator privileges with prompt", apple);
        // plist 里的双引号在 AppleScript 字面量里被转义
        Assert.Contains("encoding=\\\"UTF-8\\\"", apple);

        var canceled = await MacDaemonInstaller.InstallAsync("/x", 501, "1",
            default, (_, _) => Task.FromResult(new CoreHelperLaunchResult(1, "execution error: User canceled. (-128)")));
        Assert.False(canceled.Success);
        Assert.Contains("取消", canceled.Message);

        var removed = await MacDaemonInstaller.UninstallDetailedAsync(default, Run);
        Assert.True(removed.Success);
        Assert.Contains("bootout", seen.ArgumentList[1]);
    }

    [Fact]
    public void ResolveSourceDirectory_RequiresClientExecutableWithBundledCore()
    {
        bool Exists(string p) => p.Replace('\\', '/').EndsWith("/core/easytier-core", StringComparison.Ordinal) ||
                                 p.Replace('\\', '/').EndsWith("/core/easytier-core.exe", StringComparison.Ordinal);
        var exe = Path.GetFullPath(Path.Combine("app", "Contents", "MacOS", PlatformInfo.ClientExecutableName));
        Assert.Equal(Path.GetDirectoryName(exe), MacDaemonInstaller.ResolveSourceDirectory(exe, Exists));
        Assert.Null(MacDaemonInstaller.ResolveSourceDirectory(Path.GetFullPath("dotnet"), Exists));
        Assert.Null(MacDaemonInstaller.ResolveSourceDirectory(exe, _ => false));
        Assert.Null(MacDaemonInstaller.ResolveSourceDirectory(null, Exists));
    }

    // ---------------- 守护进程：参数、对端校验、安全 ----------------

    [Fact]
    public void DaemonArguments_RoundTrip_AndRejectBadInput()
    {
        var args = CoreDaemonArguments.BuildProgramArguments("/x/EasyTierClient", 501, "2.0.1").Skip(1).ToArray();
        Assert.True(CoreDaemonArguments.TryParse(args, out var parsed, out _));
        Assert.Equal(new CoreDaemonArguments(501, "2.0.1"), parsed);
        Assert.True(CoreHelperEntry.IsHelperInvocation(args));
        Assert.True(CoreHelperEntry.IsDaemonInvocation(args));
        Assert.False(CoreHelperEntry.IsOneShotHelperInvocation(args));

        Assert.False(CoreDaemonArguments.TryParse(["--core-daemon", "--uid", "abc", "--version", "1"], out _, out var e1));
        Assert.Contains("uid", e1);
        Assert.False(CoreDaemonArguments.TryParse(["--core-daemon", "--uid", "-1", "--version", "1"], out _, out _));
        Assert.False(CoreDaemonArguments.TryParse(["--core-daemon", "--uid", "5"], out _, out _));
        Assert.False(CoreDaemonArguments.TryParse(["--core-daemon", "--bogus", "1"], out _, out _));
    }

    [Fact]
    public void PeerUidPolicy_AllowsOnlyConfiguredUidAndRoot()
    {
        Assert.True(PeerUidPolicy.IsAllowed(501, 501));
        Assert.True(PeerUidPolicy.IsAllowed(0, 501));
        Assert.False(PeerUidPolicy.IsAllowed(502, 501));
        Assert.False(PeerUidPolicy.IsAllowed(null, 501));
    }

    [Fact]
    public void DaemonSecurity_RequiresExecutableUnderTrustedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "etp-" + Guid.NewGuid().ToString("N")[..8]);
        var core = Path.Combine(root, "core", PlatformInfo.CoreExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(core)!);
        File.WriteAllText(core, string.Empty);
        var outside = Path.Combine(Path.GetTempPath(), "etp-out-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(outside, string.Empty);
        try
        {
            Assert.Null(CoreDaemonSecurity.ValidateExecutableLocation(core, null));
            Assert.Null(CoreDaemonSecurity.ValidateExecutableLocation(core, root));
            Assert.NotNull(CoreDaemonSecurity.ValidateExecutableLocation(outside, root));
            // 用 .. 逃出受信任目录
            Assert.NotNull(CoreDaemonSecurity.ValidateExecutableLocation(Path.Combine(root, "core", "..", "..", Path.GetFileName(outside)), root));
            Assert.NotNull(CoreDaemonSecurity.ValidateExecutableLocation(Path.Combine(root, "core", "missing"), root));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(core, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
                Assert.NotNull(CoreDaemonSecurity.ValidateExecutableLocation(core, root));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            File.Delete(outside);
        }
    }

    // ---------------- 守护进程服务（真实 Unix socket） ----------------

    [Fact]
    public async Task Daemon_ServesStartStop_ForwardsOutput_AndReportsVersion()
    {
        using var env = new DaemonEnv(allowedUid: 501, peerUid: _ => 501);
        await env.StartAsync();

        Assert.Equal("2.0.1", await CoreDaemonClient.TryGetVersionAsync(env.SocketPath, Timeout));

        await using var host = env.CreateHost("2.0.1");
        Assert.Equal(CoreProcessHosts.DaemonDescription, host.Description);
        Assert.False(host.RequiresElevationPrompt);

        var outputs = new ConcurrentQueue<(string Line, bool IsError)>();
        var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proc = await host.StartAsync(env.Request("neta", Scripts.ShortLived,
            (line, isError) => outputs.Enqueue((line.Trim(), isError)), code => exited.TrySetResult(code))).WaitAsync(Timeout);
        Assert.True(host.IsConnected);
        Assert.True(proc.Id > 0);
        Assert.Equal(3, await exited.Task.WaitAsync(Timeout));
        // stdout / stderr 一起写入日志文件（守护进程模式写在私有目录根下的 etext-cores-<uid>）
        Assert.Equal(["line1", "line2", "line3"], outputs.Select(o => o.Line));
        Assert.StartsWith(Path.Combine(env.PrivateRoot, CoreHelperServer.CoreLogDirectoryPrefix + "501"), proc.LogPath);
        // 配置经私有目录的副本交给核心
        Assert.True(env.Starter.Requests.TryDequeue(out var req));
        Assert.StartsWith(env.PrivateRoot, req.Args[1]);
        Assert.Contains(CoreHelperServer.PrivateDirectoryPrefix, req.Args[1]);
        Assert.Null(host.DaemonFailure);

        var readyB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedB = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var procB = await host.StartAsync(env.Request("netb", Scripts.LongRunning,
            (line, _) => { if (line.Trim() == "ready") readyB.TrySetResult(); }, code => exitedB.TrySetResult(code))).WaitAsync(Timeout);
        await readyB.Task.WaitAsync(Timeout);
        using var watch = Process.GetProcessById(procB.Id);
        await procB.StopAsync(TimeSpan.FromSeconds(5));
        Assert.True(procB.HasExited);
        Assert.True(watch.WaitForExit(10000));

        // 输入校验与特权助手一致
        var bad = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(env.Request("bad id!", Scripts.ShortLived)));
        Assert.Contains("网络 ID 无效", bad.Message);
    }

    [Fact]
    public async Task Daemon_StopsConnectionsCoresOnShutdown_KeepsThemOnDetach_AndKeepsRunning()
    {
        using var env = new DaemonEnv(501, _ => 501);
        await env.StartAsync();

        var host = env.CreateHost("2.0.1");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proc = await host.StartAsync(env.Request("netc", Scripts.LongRunning,
            (line, _) => { if (line.Trim() == "ready") ready.TrySetResult(); })).WaitAsync(Timeout);
        await ready.Task.WaitAsync(Timeout);
        using var watch = Process.GetProcessById(proc.Id);

        // 正常释放（helper.shutdown）：结束本连接启动的核心
        await host.DisposeAsync();
        Assert.True(watch.WaitForExit(10000));
        // 守护进程仍在服务
        Assert.Equal("2.0.1", await CoreDaemonClient.TryGetVersionAsync(env.SocketPath, Timeout));

        // 更新后重启：只断开连接，核心继续运行；新的连接按 PID + 启动时间结束它（core.kill）
        var detaching = env.CreateHost("2.0.1");
        var ready2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kept = await detaching.StartAsync(env.Request("netd", Scripts.LongRunning,
            (line, _) => { if (line.Trim() == "ready") ready2.TrySetResult(); })).WaitAsync(Timeout);
        await ready2.Task.WaitAsync(Timeout);
        using var watchKept = Process.GetProcessById(kept.Id);
        var identity = new CoreProcessIdentity(kept.Id, kept.StartTime, kept.ProcessName);
        detaching.KeepCoresOnDispose();
        await detaching.DisposeAsync();
        Assert.False(watchKept.WaitForExit(1500));
        Assert.True(CoreProcessInspector.Matches(identity));

        await using var next = env.CreateHost("2.0.1");
        await next.KillDetachedAsync(identity, TimeSpan.FromSeconds(5));
        Assert.True(watchKept.WaitForExit(10000));
    }

    [Fact]
    public async Task Daemon_RejectsOtherUids_AcceptsRoot()
    {
        uint peer = 502;
        using var env = new DaemonEnv(501, _ => Volatile.Read(ref peer));
        await env.StartAsync();

        Assert.Null(await CoreDaemonClient.TryGetVersionAsync(env.SocketPath, Timeout));
        Volatile.Write(ref peer, 0);
        Assert.Equal("2.0.1", await CoreDaemonClient.TryGetVersionAsync(env.SocketPath, Timeout));
        Volatile.Write(ref peer, 501);
        Assert.Equal("2.0.1", await CoreDaemonClient.TryGetVersionAsync(env.SocketPath, Timeout));

        // 读不到对端 uid 时同样拒绝
        using var unknown = new DaemonEnv(501, _ => null);
        await unknown.StartAsync();
        Assert.Null(await CoreDaemonClient.TryGetVersionAsync(unknown.SocketPath, Timeout));
    }

    [Fact]
    public async Task Host_VersionMismatchOrMissingDaemon_FallsBackToOneShotHelper()
    {
        using var env = new DaemonEnv(501, _ => 501);
        await env.StartAsync();

        // 守护进程版本 2.0.1，客户端期望 2.0.2：视为需要重装，退回一次性助手
        var launcher = new FailingLauncher();
        await using var host = env.CreateHost("2.0.2", launcher);
        Assert.False(host.RequiresElevationPrompt);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(env.Request("neta", Scripts.ShortLived)));
        Assert.Contains("no-helper", ex.Message);
        Assert.Equal(1, launcher.LaunchCount);
        Assert.Contains("不一致", host.DaemonFailure);
        Assert.True(host.RequiresElevationPrompt);
        Assert.Contains("特权助手", host.Description);
        Assert.NotEqual(CoreProcessHosts.DaemonDescription, host.Description);

        // socket 不存在
        await using var missing = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, new FailingLauncher(),
            daemonSocketPath: Path.Combine(env.DataRoot, "none.sock"), expectedDaemonVersion: "2.0.1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => missing.PrepareAsync());
        Assert.NotNull(missing.DaemonFailure);
    }

    [Fact]
    public async Task Manager_PrepareCoreHost_ConnectsHelperEarly_AndReportsDeclines()
    {
        using var env = new DaemonEnv(501, _ => 501);
        await env.StartAsync();

        await using (var host = env.CreateHost("2.0.1"))
        {
            await using var manager = new EasyTierManager(env.DataRoot, ChildProcessGuard.CreateForCurrentPlatform(), env.CoreDir, env.DataRoot, host);
            var result = await manager.PrepareCoreHostAsync();
            Assert.True(result.Ready);
            Assert.True(host.IsConnected);
            Assert.Contains("常驻特权助手", result.Message);
        }

        var launcher = new FailingLauncher();
        await using var declined = env.CreateHost(null, launcher, withDaemon: false);
        await using var manager2 = new EasyTierManager(env.DataRoot, ChildProcessGuard.CreateForCurrentPlatform(), env.CoreDir, env.DataRoot, declined);
        var failed = await manager2.PrepareCoreHostAsync();
        Assert.False(failed.Ready);
        Assert.Contains("启动网络时会再次询问", failed.Message);
        Assert.Equal(1, launcher.LaunchCount);
        // 失败后仍可再次尝试（延迟授权）
        await manager2.PrepareCoreHostAsync();
        Assert.Equal(2, launcher.LaunchCount);
    }

    // ---------------- 测试支架 ----------------

    private static class Scripts
    {
        public static string ShortLived => OperatingSystem.IsWindows()
            ? "echo line1&1>&2 echo line2&echo line3&exit /b 3"
            : "echo line1; echo line2 1>&2; echo line3; exit 3";

        public static string LongRunning => OperatingSystem.IsWindows()
            ? "echo ready&ping -n 120 127.0.0.1>nul"
            : "echo ready; while :; do sleep 1; done";
    }

    private sealed class FailingLauncher : ICoreHelperLauncher
    {
        private int _count;
        public int LaunchCount => Volatile.Read(ref _count);
        public string Name => "测试助手";
        public bool HelperOutlivesLauncher => false;

        public Task<CoreHelperLaunchResult> LaunchAsync(CoreHelperLaunchInfo info, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            throw new InvalidOperationException("no-helper");
        }

        public string DescribeFailure(CoreHelperLaunchResult result) => "失败";
    }

    /// <summary>在进程内运行真正的 <see cref="CoreDaemon"/>（假核心、可注入的对端 uid），socket 放在临时目录。</summary>
    private sealed class DaemonEnv : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private Task<int>? _run;

        public DaemonEnv(uint allowedUid, Func<Socket, uint?> peerUid)
        {
            DataRoot = Path.Combine(Path.GetTempPath(), $"etd-{Guid.NewGuid():N}"[..12]);
            CoreDir = Path.Combine(DataRoot, "core");
            Directory.CreateDirectory(CoreDir);
            Directory.CreateDirectory(CoreHelperProtocol.GetNetworksConfigDirectory(DataRoot));
            PrivateRoot = Path.Combine(DataRoot, "priv");
            Directory.CreateDirectory(PrivateRoot);
            File.WriteAllText(Path.Combine(CoreDir, PlatformInfo.CoreExeName), string.Empty);
            File.WriteAllText(Path.Combine(CoreDir, PlatformInfo.CliExeName), string.Empty);
            SocketDirectory = Path.Combine(DataRoot, "sock");
            Daemon = new CoreDaemon(new CoreDaemonArguments(allowedUid, "2.0.1"), new CoreDaemonOptions
            {
                SocketDirectory = SocketDirectory,
                GetPeerUid = peerUid,
                ApplyUnixOwnership = false,
                TrustedExecutableRoot = null,
                ServerOptions = new CoreHelperServerOptions
                {
                    CoreExePath = Path.Combine(CoreDir, PlatformInfo.CoreExeName),
                    StartDetached = Starter.Start,
            CoreProcessName = FakeCore.ProcessName,
                    TargetRid = "linux-x64",
                    PrivateDirectoryRoot = PrivateRoot
                }
            });
        }

        public string DataRoot { get; }
        public string CoreDir { get; }
        public string PrivateRoot { get; }
        public string SocketDirectory { get; }
        public FakeCoreStarter Starter { get; } = new();
        public CoreDaemon Daemon { get; }
        public string SocketPath => Daemon.SocketPath;

        public async Task StartAsync()
        {
            var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Daemon.Listening += () => listening.TrySetResult();
            _run = Task.Run(() => Daemon.RunAsync(_cts.Token));
            await Task.WhenAny(listening.Task, _run).WaitAsync(Timeout);
            Assert.True(listening.Task.IsCompleted, "守护进程未能开始监听");
        }

        public HelperCoreProcessHost CreateHost(string? expectedVersion, ICoreHelperLauncher? launcher = null, bool withDaemon = true) =>
            new(CoreDir, DataRoot, launcher ?? new FailingLauncher(),
                daemonSocketPath: withDaemon ? SocketPath : null, expectedDaemonVersion: expectedVersion);

        public CoreLaunchRequest Request(string networkId, string script, Action<string, bool>? onOutput = null, Action<int?>? onExited = null)
        {
            var path = Path.Combine(CoreHelperProtocol.GetNetworksConfigDirectory(DataRoot), networkId.Replace('!', '_').Replace(' ', '_') + ".toml");
            File.WriteAllText(path, script);
            return new CoreLaunchRequest
            {
                NetworkId = networkId,
                ConfigPath = path,
                RpcPort = 15999,
                DevName = "et_test",
                OnOutput = onOutput,
                OnExited = onExited
            };
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _run?.Wait(TimeSpan.FromSeconds(15)); } catch { }
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (Directory.Exists(DataRoot))
                    {
                        Directory.Delete(DataRoot, recursive: true);
                    }
                    return;
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
        }
    }
}
