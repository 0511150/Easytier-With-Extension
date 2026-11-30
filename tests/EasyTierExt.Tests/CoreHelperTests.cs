using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 核心启动模型：启动方式选择、命令行、助手协议（AF_UNIX，Windows 上同样可用）与请求校验。
/// 假“核心”是受控的 shell 子进程：配置文件的内容就是它要执行的脚本。
/// </summary>
public class CoreHelperTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    // ---------------- 启动方式与命令行 ----------------

    [Fact]
    public void Decide_SelectsLaunchMode_ByPlatformPrivilegeCapabilityAndOverride()
    {
        // Windows：始终直接启动，不探测文件能力，也不受环境变量影响
        var win = CoreProcessHosts.Decide(true, false, false, () => throw new InvalidOperationException("不应探测"), "helper");
        Assert.Equal(CoreLaunchMode.Local, win.Mode);
        Assert.Equal("本机直接启动", win.Description);

        var linuxRoot = CoreProcessHosts.Decide(false, true, true, () => false, null);
        Assert.Equal(CoreLaunchMode.Local, linuxRoot.Mode);
        Assert.Contains("root", linuxRoot.Description);

        var macRoot = CoreProcessHosts.Decide(false, false, true, () => false, null);
        Assert.Equal(CoreLaunchMode.Local, macRoot.Mode);

        var linuxCap = CoreProcessHosts.Decide(false, true, false, () => true, null);
        Assert.Equal(CoreLaunchMode.Local, linuxCap.Mode);
        Assert.Contains("cap_net_admin", linuxCap.Description);

        var linuxUser = CoreProcessHosts.Decide(false, true, false, () => false, null);
        Assert.Equal(new CoreLaunchDecision(CoreLaunchMode.Helper, "特权助手（pkexec）"), linuxUser);

        // macOS 不看文件能力
        var macUser = CoreProcessHosts.Decide(false, false, false, () => true, null);
        Assert.Equal(new CoreLaunchDecision(CoreLaunchMode.Helper, "特权助手（osascript）"), macUser);

        Assert.Equal(CoreLaunchMode.Local, CoreProcessHosts.Decide(false, true, false, () => false, " Local ").Mode);
        Assert.Equal(CoreLaunchMode.Helper, CoreProcessHosts.Decide(false, true, true, () => true, "HELPER").Mode);
        Assert.Equal(CoreLaunchMode.Helper, CoreProcessHosts.Decide(false, true, false, () => false, "bogus").Mode);
    }

    [Fact]
    public void CoreCommandLine_MatchesOriginalManager()
    {
        Assert.Equal(
            ["-c", "/data/a.toml", "-r", "127.0.0.1:15890", "--dev-name", "easytier_ext", "--disable-env-parsing"],
            LocalCoreProcessHost.BuildArguments("/data/a.toml", 15890, "easytier_ext"));
        // macOS：不传 --dev-name
        Assert.Equal(
            ["-c", "/data/a.toml", "-r", "127.0.0.1:15890", "--disable-env-parsing"],
            LocalCoreProcessHost.BuildArguments("/data/a.toml", 15890, null));

        var coreDir = Path.Combine(Path.GetTempPath(), "et-core-dir");
        var log = Path.Combine(coreDir, "x.log");
        var spec = LocalCoreProcessHost.CreateLaunchSpec(Path.Combine(coreDir, PlatformInfo.CoreExeName), "/data/a.toml", 15890, "x", log);
        Assert.Equal(coreDir, spec.WorkingDirectory);
        Assert.Equal(Path.Combine(coreDir, PlatformInfo.CoreExeName), spec.FileName);
        Assert.Equal(["-c", "/data/a.toml", "-r", "127.0.0.1:15890", "--dev-name", "x", "--disable-env-parsing"], spec.Arguments);
        Assert.Equal(log, spec.LogPath);

        var host = new LocalCoreProcessHost(coreDir);
        Assert.Equal(Path.Combine(coreDir, PlatformInfo.CoreExeName), host.CoreExePath);
        Assert.Equal(Path.Combine(coreDir, PlatformInfo.CliExeName), host.CliExePath);
        Assert.False(host.IsCoreAvailable);
        Assert.Equal("本机直接启动", host.Description);
    }

    // ---------------- 纯函数校验 ----------------

    [Fact]
    public void Validation_NetworkId_Port_DevName()
    {
        Assert.Null(CoreHelperValidation.ValidateNetworkId("a1B2_c-3"));
        Assert.NotNull(CoreHelperValidation.ValidateNetworkId("../x"));
        Assert.NotNull(CoreHelperValidation.ValidateNetworkId("a b"));
        Assert.NotNull(CoreHelperValidation.ValidateNetworkId(""));
        Assert.NotNull(CoreHelperValidation.ValidateNetworkId(null));
        Assert.NotNull(CoreHelperValidation.ValidateNetworkId(new string('a', 65)));

        Assert.Null(CoreHelperValidation.ValidateRpcPort(1024));
        Assert.Null(CoreHelperValidation.ValidateRpcPort(65535));
        Assert.NotNull(CoreHelperValidation.ValidateRpcPort(1023));
        Assert.NotNull(CoreHelperValidation.ValidateRpcPort(65536));

        Assert.Null(CoreHelperValidation.ValidateDevName(null, "linux-x64"));
        Assert.Null(CoreHelperValidation.ValidateDevName("easytier_ext", "linux-x64"));
        Assert.Null(CoreHelperValidation.ValidateDevName("et.0-1_abcdefgh", "linux-x64"));
        Assert.NotNull(CoreHelperValidation.ValidateDevName("easytier_ext_123", "linux-x64"));
        Assert.NotNull(CoreHelperValidation.ValidateDevName("bad name", "linux-x64"));
        Assert.NotNull(CoreHelperValidation.ValidateDevName("eth0;id", "linux-x64"));
        Assert.NotNull(CoreHelperValidation.ValidateDevName("..", "linux-x64"));

        Assert.Null(CoreHelperValidation.ValidateDevName(null, "osx-arm64"));
        Assert.Null(CoreHelperValidation.ValidateDevName("", "osx-x64"));
        Assert.Contains("macOS", CoreHelperValidation.ValidateDevName("utun9", "osx-arm64"));
    }

    [Fact]
    public void Validation_ConfigPath_OnlyExistingRegularFilesDirectlyInNetworksDir()
    {
        using var env = new HelperEnv();
        var good = env.WriteConfig("abc", "x");
        Assert.Null(CoreHelperValidation.ValidateConfigPath(good, env.DataRoot, out var full));
        Assert.Equal(good, full);

        // 规范化后比较：.. 不能逃出 networks 目录
        File.WriteAllText(Path.Combine(env.DataRoot, "config", "evil.toml"), "x");
        Assert.NotNull(CoreHelperValidation.ValidateConfigPath(Path.Combine(env.NetworksDir, "..", "evil.toml"), env.DataRoot, out _));
        Assert.NotNull(CoreHelperValidation.ValidateConfigPath(Path.Combine(env.NetworksDir, "sub", "..", "..", "evil.toml"), env.DataRoot, out _));

        // 子目录、不存在、目录、相对路径、空
        Directory.CreateDirectory(Path.Combine(env.NetworksDir, "sub"));
        File.WriteAllText(Path.Combine(env.NetworksDir, "sub", "a.toml"), "x");
        Assert.NotNull(CoreHelperValidation.ValidateConfigPath(Path.Combine(env.NetworksDir, "sub", "a.toml"), env.DataRoot, out _));
        Assert.Contains("不存在", CoreHelperValidation.ValidateConfigPath(Path.Combine(env.NetworksDir, "missing.toml"), env.DataRoot, out _));
        Directory.CreateDirectory(Path.Combine(env.NetworksDir, "dir.toml"));
        Assert.NotNull(CoreHelperValidation.ValidateConfigPath(Path.Combine(env.NetworksDir, "dir.toml"), env.DataRoot, out _));
        Assert.NotNull(CoreHelperValidation.ValidateConfigPath("abc.toml", env.DataRoot, out _));
        Assert.NotNull(CoreHelperValidation.ValidateConfigPath("", env.DataRoot, out _));
        Assert.NotNull(CoreHelperValidation.ValidateConfigPath(good, Path.Combine(env.DataRoot, "other"), out _));

        // 符号链接（Windows 需开发者模式或管理员权限，创建不了就跳过这一项）
        var outside = Path.Combine(env.DataRoot, "outside.toml");
        File.WriteAllText(outside, "secret");
        var link = Path.Combine(env.NetworksDir, "link.toml");
        if (TryCreateSymbolicLink(link, outside))
        {
            Assert.Contains("符号链接", CoreHelperValidation.ValidateConfigPath(link, env.DataRoot, out _));
        }
    }

    [Fact]
    public void Validation_SocketAndTokenPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "et-validation-root");
        var fallback = CoreHelperProtocol.GetFallbackSocketRoot();
        Assert.Null(CoreHelperValidation.ValidateSocketPath(Path.Combine(root, "run", "core-helper.sock"), root, fallback));
        Assert.Null(CoreHelperValidation.ValidateSocketPath(
            Path.Combine(fallback, CoreHelperProtocol.BuildFallbackDirectoryName(1000, "0123456789abcdef"), "core-helper.sock"), root, fallback));
        Assert.NotNull(CoreHelperValidation.ValidateSocketPath(Path.Combine(root, "run", "other.sock"), root, fallback));
        Assert.NotNull(CoreHelperValidation.ValidateSocketPath(Path.Combine(root, "core-helper.sock"), root, fallback));
        Assert.NotNull(CoreHelperValidation.ValidateSocketPath(Path.Combine(fallback, "etext-1000-zz", "core-helper.sock"), root, fallback));

        Assert.Null(CoreHelperValidation.ValidateTokenFilePath(Path.Combine(root, "run", "core-helper-0123456789abcdef.token"), root));
        Assert.NotNull(CoreHelperValidation.ValidateTokenFilePath(Path.Combine(root, "run", "..", "core-helper-0123456789abcdef.token"), root));
        Assert.NotNull(CoreHelperValidation.ValidateTokenFilePath(Path.Combine(root, "run", "shadow"), root));
    }

    [Fact]
    public void SocketPath_FallsBackWhenLongerThan100Bytes()
    {
        var baseRoot = Path.GetPathRoot(Path.GetTempPath())!;
        var shortRoot = Path.Combine(baseRoot, "et");
        Assert.Equal(Path.Combine(shortRoot, "run", "core-helper.sock"), CoreHelperProtocol.GetPreferredSocketPath(shortRoot));

        // 中文目录名每个字 3 字节
        var longRoot = Path.Combine(baseRoot, "home", new string('长', 30));
        Assert.Null(CoreHelperProtocol.GetPreferredSocketPath(longRoot));
        Assert.Equal("etext-1000-0123456789abcdef", CoreHelperProtocol.BuildFallbackDirectoryName(1000, "0123456789abcdef"));
    }

    [Fact]
    public void HelperArguments_RoundTrip_AndRejectBadInput()
    {
        var root = Path.Combine(Path.GetTempPath(), "et-args-root");
        var socket = Path.Combine(root, "run", "core-helper.sock");
        var token = Path.Combine(root, "run", "core-helper-0123456789abcdef.token");
        var args = CoreHelperProtocol.BuildHelperArguments(socket, token, 4321, root);
        Assert.True(CoreHelperEntry.IsHelperInvocation([.. args]));
        Assert.True(CoreHelperArguments.TryParse(args, out var parsed, out _));
        Assert.Equal(new CoreHelperArguments(socket, token, 4321, root), parsed);

        Assert.False(CoreHelperArguments.TryParse([CoreHelperEntry.HelperArg, "--socket", socket], out _, out _));
        Assert.False(CoreHelperArguments.TryParse([CoreHelperEntry.HelperArg, "--socket", socket, "--token-file", token, "--parent-pid", "abc", "--data-root", root], out _, out _));
        Assert.False(CoreHelperArguments.TryParse([CoreHelperEntry.HelperArg, "--socket", socket, "--token-file", token, "--parent-pid", "1", "--data-root", root, "--bogus", "1"], out _, out _));
        Assert.False(CoreHelperArguments.TryParse([CoreHelperEntry.HelperArg, "--socket", "rel.sock", "--token-file", token, "--parent-pid", "1", "--data-root", root], out _, out _));
        Assert.False(CoreHelperArguments.TryParse([CoreHelperEntry.HelperArg, "--socket"], out _, out var error));
        Assert.Contains("--socket", error);
    }

    [Fact]
    public void LaunchCommands_QuoteForShellAndAppleScript()
    {
        Assert.Equal("'a'\\''b'", CoreHelperLaunchers.ShellQuote("a'b"));

        var info = new CoreHelperLaunchInfo(
            "/Applications/EasyTier with Extension.app/Contents/MacOS/EasyTierClient",
            ["--core-helper", "--data-root", "/Users/o'neil/Library/Application Support/Easytier_With_Extension", "--x", "say \"hi\" \\ ok"],
            "/x/core/easytier-core");
        var shell = CoreHelperLaunchers.BuildMacShellCommand(info);
        // 以 root 运行前清空环境变量（env -i），只保留默认 PATH
        Assert.Equal(
            "/usr/bin/env -i PATH=/usr/bin:/bin:/usr/sbin:/sbin " +
            "'/Applications/EasyTier with Extension.app/Contents/MacOS/EasyTierClient' '--core-helper' '--data-root' " +
            "'/Users/o'\\''neil/Library/Application Support/Easytier_With_Extension' '--x' 'say \"hi\" \\ ok' >/dev/null 2>&1 &",
            shell);

        var script = CoreHelperLaunchers.BuildAppleScript(info);
        const string prefix = "do shell script \"";
        const string suffix = "\" with administrator privileges with prompt \"EasyTier with Extension 需要管理员权限来创建虚拟网卡\"";
        Assert.StartsWith(prefix, script);
        Assert.EndsWith(suffix, script);
        var literal = script[prefix.Length..^suffix.Length];
        Assert.Contains("'say \\\"hi\\\" \\\\ ok'", literal);
        Assert.Equal(shell, UnescapeAppleScript(literal));

        // dotnet 宿主运行时入口程序集放在参数最前面
        var dll = Path.GetFullPath("/opt/app/EasyTierClient.dll");
        var viaDotnet = CoreHelperLaunchers.ResolveHelperCommand("/usr/share/dotnet/dotnet", "/opt/app/EasyTierClient.dll", ["--core-helper"]);
        Assert.Equal("/usr/share/dotnet/dotnet", viaDotnet.ExecutablePath);
        Assert.Equal([dll, "--core-helper"], viaDotnet.Arguments);
        var apphost = CoreHelperLaunchers.ResolveHelperCommand("/opt/app/EasyTierClient", "/opt/app/EasyTierClient.dll", ["--core-helper"]);
        Assert.Equal(["--core-helper"], apphost.Arguments);
    }

    [Fact]
    public void LauncherFailureMessages_AreChinese()
    {
        var pkexec = new PkexecCoreHelperLauncher();
        Assert.False(pkexec.HelperOutlivesLauncher);
        Assert.Equal(CoreHelperLaunchers.UserCanceledMessage, pkexec.DescribeFailure(new CoreHelperLaunchResult(126, "")));
        Assert.Contains("127", pkexec.DescribeFailure(new CoreHelperLaunchResult(127, "Error executing command as another user: Not authorized")));
        Assert.Contains("认证代理", pkexec.DescribeFailure(new CoreHelperLaunchResult(127, "Error executing command as another user: No authentication agent found.")));

        var osascript = new OsascriptCoreHelperLauncher();
        Assert.True(osascript.HelperOutlivesLauncher);
        Assert.Equal(CoreHelperLaunchers.UserCanceledMessage, osascript.DescribeFailure(new CoreHelperLaunchResult(1, "0:120: execution error: User canceled. (-128)")));
        Assert.Contains("osascript", osascript.DescribeFailure(new CoreHelperLaunchResult(1, "boom")));
    }

    // ---------------- 界面侧：提权与等待 ----------------

    [Fact]
    public async Task Host_ReportsMissingPkexec_WithSetcapHint_AndCleansUp()
    {
        if (CoreHelperLaunchers.FindExecutable("pkexec", ["/usr/bin/pkexec", "/bin/pkexec", "/usr/local/bin/pkexec", "/usr/sbin/pkexec"]) is not null)
        {
            return; // 本机装有 pkexec：不在测试中弹出授权
        }
        using var env = new HelperEnv();
        await using var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, new PkexecCoreHelperLauncher());
        Assert.Equal("特权助手（pkexec）", host.Description);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(Request("neta", env.WriteConfig("neta", "x"))));
        Assert.Contains("找不到 pkexec", ex.Message);
        Assert.Contains($"sudo setcap cap_net_admin,cap_net_raw+ep {CoreHelperLaunchers.ShellQuote(env.CoreExe)}", ex.Message);
        Assert.Empty(Directory.GetFiles(env.RunDir));
        Assert.False(host.IsConnected);
    }

    [Fact]
    public async Task Host_ReportsCanceledAuthorization_AndTimeout()
    {
        using var env = new HelperEnv();
        var config = env.WriteConfig("neta", "x");

        await using (var canceled = new HelperCoreProcessHost(env.CoreDir, env.DataRoot,
            new StubLauncher(_ => Task.FromResult(new CoreHelperLaunchResult(PkexecCoreHelperLauncher.ExitDismissed, "")), outlives: false)))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => canceled.StartAsync(Request("neta", config)));
            Assert.Equal(CoreHelperLaunchers.UserCanceledMessage, ex.Message);
        }

        CancellationToken launcherToken = default;
        await using (var slow = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, new StubLauncher(async ct =>
        {
            launcherToken = ct;
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return new CoreHelperLaunchResult(0, "");
        }, outlives: false), TimeSpan.FromMilliseconds(300)))
        {
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => slow.StartAsync(Request("neta", config)));
            Assert.Contains("等待管理员授权超时", ex.Message);
            Assert.True(launcherToken.IsCancellationRequested); // 超时后结束启动器（关闭授权对话框）
        }

        // osascript：启动器正常退出后继续等待助手连接，直到超时
        await using (var detached = new HelperCoreProcessHost(env.CoreDir, env.DataRoot,
            new StubLauncher(_ => Task.FromResult(new CoreHelperLaunchResult(0, "")), outlives: true), TimeSpan.FromMilliseconds(500)))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => detached.StartAsync(Request("neta", config)));
        }

        Assert.Empty(Directory.GetFiles(env.RunDir));
    }

    // ---------------- 助手协议（进程内，AF_UNIX） ----------------

    [Fact]
    public async Task Helper_RejectsWrongToken()
    {
        using var env = new HelperEnv();
        var launcher = new InProcessLauncher(env.Options()) { WrongToken = new string('0', 64) };
        await using var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, launcher);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(Request("neta", env.WriteConfig("neta", Scripts.ShortLived))));
        Assert.Contains("鉴权失败", ex.Message);
        Assert.Equal(CoreHelperServer.ExitRejected, await launcher.LastRun!.WaitAsync(Timeout));
        Assert.False(host.IsConnected);
        Assert.Empty(env.Starter.Requests);
        Assert.Empty(Directory.GetFiles(env.RunDir, "*.token"));
    }

    [Fact]
    public async Task Helper_StartsCores_ForwardsOutput_StopsAndShutsDown()
    {
        using var env = new HelperEnv();
        var launcher = new InProcessLauncher(env.Options());
        var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, launcher);
        try
        {
            Assert.Equal("特权助手（测试助手）", host.Description);
            Assert.True(host.IsCoreAvailable);
            Assert.False(host.IsConnected);

            // 短命核心：stdout / stderr 一起写入日志文件（不经管道），读完日志才回调退出（只回调一次），退出码来自助手
            var configA = env.WriteConfig("neta", Scripts.ShortLived);
            var outputs = new ConcurrentQueue<(string Line, bool IsError)>();
            var exitedA = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int exitCallsA = 0;
            var procA = await host.StartAsync(Request("neta", configA, 15999, "et_test",
                (line, isError) => outputs.Enqueue((line.Trim(), isError)),
                code => { Interlocked.Increment(ref exitCallsA); exitedA.TrySetResult(code); })).WaitAsync(Timeout);
            Assert.True(host.IsConnected);
            Assert.True(procA.Id > 0);
            Assert.NotEqual(0, procA.StartTime);
            Assert.Equal(3, await exitedA.Task.WaitAsync(Timeout));
            Assert.True(procA.HasExited);
            Assert.Equal(["line1", "line2", "line3"], outputs.Select(o => o.Line));
            Assert.All(outputs, o => Assert.False(o.IsError));
            // 非 root 的助手（测试）把日志写在数据目录的 run/cores 下
            Assert.Equal(CoreRunFiles.GetLogPath(CoreRunFiles.GetDirectory(env.DataRoot), "neta"), procA.LogPath);

            // 核心路径固定为助手配置的路径，命令行与原版一致
            Assert.True(env.Starter.Requests.TryDequeue(out var requestA));
            Assert.Equal(env.CoreExe, requestA.FileName);
            Assert.Equal(env.CoreDir, requestA.WorkingDirectory);
            Assert.Equal(["-c", configA, "-r", "127.0.0.1:15999", "--dev-name", "et_test", "--disable-env-parsing"], requestA.Args);

            // 令牌文件读后即删，socket 文件在连接建立后删除
            Assert.Empty(Directory.GetFiles(env.RunDir));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, launcher.TokenFileMode);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(env.RunDir));
            }

            // 长时间运行的核心：StopAsync 返回时进程树已结束、退出已回调
            var configB = env.WriteConfig("netb", Scripts.LongRunning);
            var readyB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exitedB = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int exitCallsB = 0;
            var procB = await host.StartAsync(Request("netb", configB, 16000, null,
                (line, _) => { if (line.Trim() == "ready") readyB.TrySetResult(); },
                code => { Interlocked.Increment(ref exitCallsB); exitedB.TrySetResult(code); })).WaitAsync(Timeout);
            await readyB.Task.WaitAsync(Timeout);
            Assert.False(procB.HasExited);
            Assert.True(env.Starter.Requests.TryDequeue(out var requestB));
            Assert.DoesNotContain("--dev-name", requestB.Args);

            // 同一网络仍在运行时助手拒绝再次启动
            var dup = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(Request("netb", configB, 16001)));
            Assert.Contains("仍在运行", dup.Message);

            using (var watch = Process.GetProcessById(procB.Id))
            {
                await procB.StopAsync(TimeSpan.FromSeconds(5));
                Assert.True(procB.HasExited);
                Assert.True(exitedB.Task.IsCompleted);
                Assert.True(watch.WaitForExit(10000));
            }
            Assert.Equal(1, exitCallsB);
            Assert.Equal(1, exitCallsA);
            Assert.Equal(1, launcher.LaunchCount);
        }
        finally
        {
            await host.DisposeAsync();
        }

        // DisposeAsync 发送 helper.shutdown：助手正常退出
        Assert.Equal(CoreHelperServer.ExitOk, await launcher.LastRun!.WaitAsync(Timeout));
        Assert.Equal("shutdown", launcher.LastServerStopReason());
        Assert.False(host.IsConnected);
    }

    [Fact]
    public async Task Helper_ConcurrentFirstStarts_ShareOneElevation()
    {
        using var env = new HelperEnv();
        var launcher = new InProcessLauncher(env.Options());
        await using var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, launcher);
        var exits = new[] { new TaskCompletionSource<int?>(), new TaskCompletionSource<int?>() };
        await Task.WhenAll(
            host.StartAsync(Request("neta", env.WriteConfig("neta", Scripts.ShortLived), onExited: c => exits[0].TrySetResult(c))),
            host.StartAsync(Request("netb", env.WriteConfig("netb", Scripts.ShortLived), onExited: c => exits[1].TrySetResult(c)))).WaitAsync(Timeout);
        var codes = await Task.WhenAll(exits.Select(e => e.Task)).WaitAsync(Timeout);
        Assert.Equal(2, codes.Length);
        Assert.All(codes, code => Assert.Equal(3, code));
        Assert.Equal(1, launcher.LaunchCount);
    }

    [Fact]
    public async Task Helper_ValidatesRequests_WithChineseErrors()
    {
        using var env = new HelperEnv();
        var launcher = new InProcessLauncher(env.Options());
        await using var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, launcher);
        var good = env.WriteConfig("neta", Scripts.ShortLived);
        File.WriteAllText(Path.Combine(env.DataRoot, "config", "outside.toml"), Scripts.ShortLived);

        async Task<string> Fail(CoreLaunchRequest request)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(request));
            Assert.DoesNotContain("IPC Error", ex.Message);
            return ex.Message;
        }

        Assert.Contains("网络 ID 无效", await Fail(Request("../neta", good)));
        Assert.Contains("配置文件必须位于", await Fail(Request("neta", Path.Combine(env.NetworksDir, "..", "outside.toml"))));
        Assert.Contains("配置文件不存在", await Fail(Request("neta", Path.Combine(env.NetworksDir, "missing.toml"))));
        Assert.Contains("RPC 端口无效", await Fail(Request("neta", good, port: 80)));
        Assert.Contains("网卡名无效", await Fail(Request("neta", good, dev: "name_longer_than_15")));
        Assert.Contains("网卡名无效", await Fail(Request("neta", good, dev: "a;b")));

        Assert.Empty(env.Starter.Requests);
        Assert.True(host.IsConnected); // 请求被拒不影响连接
        Assert.Equal(1, launcher.LaunchCount);

        // 核心路径来自助手自身，缺失时报错
        File.Delete(env.CoreExe);
        Assert.Contains("找不到核心程序", await Fail(Request("neta", good)));
    }

    [Fact]
    public async Task Helper_WithPrivateDirectory_RunsCoreOnPrivateCopyOfConfig()
    {
        using var env = new HelperEnv();
        var privateRoot = Path.Combine(env.DataRoot, "priv");
        Directory.CreateDirectory(privateRoot);
        var baseOptions = env.Options();
        var launcher = new InProcessLauncher(new CoreHelperServerOptions
        {
            CoreExePath = baseOptions.CoreExePath,
            StartDetached = baseOptions.StartDetached,
            CoreProcessName = baseOptions.CoreProcessName,
            IsParentAlive = baseOptions.IsParentAlive,
            ParentCheckInterval = baseOptions.ParentCheckInterval,
            TargetRid = baseOptions.TargetRid,
            PrivateDirectoryRoot = privateRoot
        });
        var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, launcher);
        try
        {
            var config = env.WriteConfig("neta", Scripts.ShortLived);
            var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            await host.StartAsync(Request("neta", config, onExited: c => exited.TrySetResult(c))).WaitAsync(Timeout);
            // 假核心执行的是副本里的脚本：退出码一致说明内容来自主程序发来的 config_text
            Assert.Equal(3, await exited.Task.WaitAsync(Timeout));

            Assert.True(env.Starter.Requests.TryDequeue(out var request));
            var used = request.Args[1];
            Assert.NotEqual(config, used);
            var privateDir = Path.GetDirectoryName(used)!;
            Assert.Equal(Path.GetFullPath(privateRoot), Path.GetDirectoryName(privateDir));
            Assert.StartsWith(CoreHelperServer.PrivateDirectoryPrefix, Path.GetFileName(privateDir));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(privateDir));
            }
            // 核心退出后副本随即删除
            await WaitUntilAsync(() => !File.Exists(used));
        }
        finally
        {
            await host.DisposeAsync();
        }
        Assert.Equal(CoreHelperServer.ExitOk, await launcher.LastRun!.WaitAsync(Timeout));
        // 助手退出时删除整个私有目录
        Assert.Empty(Directory.GetFileSystemEntries(privateRoot));
    }

    [Fact]
    public void Validation_TokenFormat_And_ConfigText()
    {
        Assert.True(CoreHelperValidation.IsValidToken(new string('0', 64)));
        Assert.True(CoreHelperValidation.IsValidToken("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
        Assert.False(CoreHelperValidation.IsValidToken(null));
        Assert.False(CoreHelperValidation.IsValidToken(new string('A', 64)));
        Assert.False(CoreHelperValidation.IsValidToken(new string('0', 63)));
        Assert.False(CoreHelperValidation.IsValidToken(new string('0', 64) + "\n" + new string('0', 64)));
        Assert.False(CoreHelperValidation.IsValidToken("root:$6$abc:19000:0:99999:7:::"));

        Assert.Null(CoreHelperValidation.ValidateConfigText("instance_name = \"a\"\n"));
        Assert.NotNull(CoreHelperValidation.ValidateConfigText(null));
        Assert.NotNull(CoreHelperValidation.ValidateConfigText(""));
        Assert.NotNull(CoreHelperValidation.ValidateConfigText("a\0b"));
        Assert.NotNull(CoreHelperValidation.ValidateConfigText(new string('x', CoreHelperValidation.MaxConfigTextLength + 1)));
    }

    [Fact]
    public void ReadAndDeleteTokenFile_AcceptsOnlyGeneratedTokenFormat_AndBoundsTheRead()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"etct-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, CoreHelperProtocol.BuildTokenFileName("0123456789abcdef"));
            var token = new string('c', 64);
            File.WriteAllText(path, token + "\r\n");
            Assert.Equal(token, CoreHelperEntry.ReadAndDeleteTokenFile(path));
            Assert.False(File.Exists(path));

            // 不是令牌格式（例如换成了其他文件的内容）：拒绝，异常信息里不带文件内容
            File.WriteAllText(path, "secret-password-line\n");
            var ex = Assert.Throws<InvalidOperationException>(() => CoreHelperEntry.ReadAndDeleteTokenFile(path));
            Assert.DoesNotContain("secret", ex.Message);
            Assert.False(File.Exists(path));

            // 超过 4 KB
            File.WriteAllText(path, token + new string(' ', 5000));
            Assert.Throws<InvalidOperationException>(() => CoreHelperEntry.ReadAndDeleteTokenFile(path));
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void FindExecutable_PrefersKnownLocations_OverPath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"etfx-{Guid.NewGuid():N}");
        var known = Path.Combine(root, "known");
        var userBin = Path.Combine(root, "home", ".local", "bin");
        Directory.CreateDirectory(known);
        Directory.CreateDirectory(userBin);
        try
        {
            var knownPkexec = Path.Combine(known, "pkexec");
            var fakePkexec = Path.Combine(userBin, "pkexec");
            File.WriteAllText(fakePkexec, "fake");
            // 系统位置不存在时才退回 PATH
            Assert.Equal(fakePkexec, CoreHelperLaunchers.FindExecutable("pkexec", [knownPkexec], userBin));
            // 系统位置存在时，PATH 里排在前面的假 pkexec 不会被使用
            File.WriteAllText(knownPkexec, "real");
            Assert.Equal(knownPkexec, CoreHelperLaunchers.FindExecutable("pkexec", [knownPkexec], userBin + Path.PathSeparator + known));
            Assert.Null(CoreHelperLaunchers.FindExecutable("pkexec", [Path.Combine(root, "none")], "relative/dir"));
            Assert.Equal("/usr/bin/pkexec", PkexecCoreHelperLauncher.KnownLocations[0]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void FileCapabilities_RequireEffectiveNetAdmin()
    {
        static byte[] Xattr(uint magic, uint permitted, int length, uint rootId = 0)
        {
            var b = new byte[length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, magic);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), permitted);
            if (length >= 24) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), rootId);
            return b;
        }
        const uint netAdmin = 1u << 12, netRaw = 1u << 13;
        // setcap cap_net_admin,cap_net_raw+ep（版本 2，带 effective 标志）
        Assert.True(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x02000001, netAdmin | netRaw, 20)));
        Assert.True(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x01000001, netAdmin, 12)));
        Assert.True(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x03000001, netAdmin, 24)));
        // 只有 cap_net_raw、只有 +p（无 effective）、命名空间能力（rootid ≠ 0）、未知版本或长度不足
        Assert.False(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x02000001, netRaw, 20)));
        Assert.False(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x02000000, netAdmin, 20)));
        Assert.False(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x03000001, netAdmin, 24, rootId: 1000)));
        Assert.False(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x07000001, netAdmin, 20)));
        Assert.False(CoreFileCapabilities.HasEffectiveNetAdmin(Xattr(0x02000001, netAdmin, 20)[..12]));
        Assert.False(CoreFileCapabilities.HasEffectiveNetAdmin([]));
    }

    [Fact]
    public async Task Helper_ExitsWhenParentGone_CoreKeepsRunning_ThenStoppedViaNewHelper()
    {
        using var env = new HelperEnv();
        int parentAlive = 1;
        var launcher = new InProcessLauncher(env.Options(_ => Volatile.Read(ref parentAlive) == 1));
        await using var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, launcher);

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int exitCalls = 0;
        var proc = await host.StartAsync(Request("netb", env.WriteConfig("netb", Scripts.LongRunning), 16000, null,
            (line, _) => { if (line.Trim() == "ready") ready.TrySetResult(); },
            code => { Interlocked.Increment(ref exitCalls); exited.TrySetResult(code); })).WaitAsync(Timeout);
        await ready.Task.WaitAsync(Timeout);

        // 主程序“消失”：助手退出，核心以分离方式运行，不受影响
        using var watch = Process.GetProcessById(proc.Id);
        Volatile.Write(ref parentAlive, 0);
        Assert.Equal(CoreHelperServer.ExitOk, await launcher.LastRun!.WaitAsync(Timeout));
        Assert.Equal("parent-exited", launcher.LastServerStopReason());
        await WaitUntilAsync(() => !host.IsConnected);
        Assert.False(watch.WaitForExit(1500));
        Assert.False(proc.HasExited);
        Assert.Equal(0, exitCalls);

        // 结束它：重新提权连接助手，按 PID + 启动时间发送 core.kill；退出由轮询发现，退出码未知
        Volatile.Write(ref parentAlive, 1);
        await proc.StopAsync(TimeSpan.FromSeconds(5));
        Assert.True(watch.WaitForExit(10000));
        Assert.Null(await exited.Task.WaitAsync(Timeout));
        Assert.True(proc.HasExited);
        Assert.Equal(1, exitCalls);
        Assert.Equal(2, launcher.LaunchCount);

        // 新的助手照常启动核心
        var exitedA = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await host.StartAsync(Request("neta", env.WriteConfig("neta", Scripts.ShortLived), onExited: c => exitedA.TrySetResult(c))).WaitAsync(Timeout);
        Assert.Equal(3, await exitedA.Task.WaitAsync(Timeout));
        Assert.Equal(2, launcher.LaunchCount);
    }

    [Fact]
    public async Task Host_OldHelperWithoutStartTime_DisconnectEndsInstancesWithUnknownCode_AndRestoresNotificationOrder()
    {
        using var env = new HelperEnv();
        var launcher = new ScriptedHelperLauncher();
        await using var host = new HelperCoreProcessHost(env.CoreDir, env.DataRoot, launcher);
        var outputs = new ConcurrentQueue<string>();
        var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int exitCalls = 0;
        var proc = await host.StartAsync(Request("netd", env.WriteConfig("netd", "x"), onOutput: (line, _) => outputs.Enqueue(line),
            onExited: code => { Interlocked.Increment(ref exitCalls); exited.TrySetResult(code); })).WaitAsync(Timeout);
        Assert.Equal(ScriptedHelperLauncher.FakePid, proc.Id);

        // 旧版助手不返回启动时间：断开后无法确认进程身份，按已退出（退出码未知）处理
        Assert.Null(await exited.Task.WaitAsync(Timeout));
        Assert.True(proc.HasExited);
        // 乱序发出的通知按 seq 还原；其他 PID 的通知不会串到当前实例
        Assert.Equal(["first", "second"], outputs);
        await WaitUntilAsync(() => !host.IsConnected);
        Assert.Equal(1, exitCalls);

        await host.StartAsync(Request("netd", env.WriteConfig("netd", "x"))).WaitAsync(Timeout);
        Assert.Equal(2, launcher.LaunchCount);
    }

    [Fact]
    public async Task Server_KeepsCoresWhenConnectionDrops_AndKillsOnlyVerifiedCoresOnRequest()
    {
        using var env = new HelperEnv();
        Directory.CreateDirectory(env.RunDir);

        CoreStartResult started;
        await using (var first = await ServerConnection.ConnectAsync(env, "0123456789abcdef", new string('a', 64)))
        {
            started = (await first.Connection.SendRequestAsync<CoreStartResult>(CoreHelperProtocol.CoreStart, new CoreStartParams
            {
                NetworkId = "netc",
                ConfigPath = env.WriteConfig("netc", Scripts.LongRunning),
                RpcPort = 20000,
                DevName = "et_c"
            }).WaitAsync(Timeout))!;
            Assert.Equal(new string('a', 64), first.ReceivedToken);
            Assert.NotEqual(0, started.StartTime);
            Assert.Equal(CoreRunFiles.GetLogPath(CoreRunFiles.GetDirectory(env.DataRoot), "netc"), started.LogPath);
        }
        // 模拟主程序崩溃：连接直接断开（释放时等待助手退出）。核心继续运行
        using var core = Process.GetProcessById(started.Pid);
        Assert.False(core.WaitForExit(1500));

        await using var second = await ServerConnection.ConnectAsync(env, "fedcba9876543210", new string('b', 64));
        // 启动时间不符（PID 已被复用）：什么也不结束
        var stale = await second.Connection.SendRequestAsync<CoreKillResult>(CoreHelperProtocol.CoreKill,
            new CoreKillParams { Pid = started.Pid, StartTime = started.StartTime + 1, TimeoutMs = 2000 }).WaitAsync(Timeout);
        Assert.True(stale!.Exited);
        Assert.False(core.HasExited);

        // 不是核心程序的进程：拒绝
        var otherPsi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
            : new ProcessStartInfo("/bin/sleep", "30");
        otherPsi.UseShellExecute = false;
        otherPsi.CreateNoWindow = true;
        otherPsi.RedirectStandardOutput = true;
        using var other = Process.Start(otherPsi)!;
        try
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => second.Connection.SendRequestAsync<CoreKillResult>(CoreHelperProtocol.CoreKill,
                new CoreKillParams { Pid = other.Id, StartTime = CoreProcessInspector.TryGetStartTime(other.Id)!.Value, TimeoutMs = 2000 }).WaitAsync(Timeout));
            Assert.Contains("拒绝结束", refused.Message);
            Assert.False(other.HasExited);
        }
        finally
        {
            try { other.Kill(); } catch { }
        }

        // 身份相符：结束
        var killed = await second.Connection.SendRequestAsync<CoreKillResult>(CoreHelperProtocol.CoreKill,
            new CoreKillParams { Pid = started.Pid, StartTime = started.StartTime, TimeoutMs = 5000 }).WaitAsync(Timeout);
        Assert.True(killed!.Exited);
        Assert.True(core.WaitForExit(10000));
    }

    /// <summary>直接与进程内运行的助手（CoreHelperEntry.RunAsync）对话；释放时模拟主程序崩溃（直接断开）并等待助手退出。</summary>
    private sealed class ServerConnection : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly Socket _accepted;
        private readonly NetworkStream _stream;
        private readonly Task<int> _run;

        private ServerConnection(Socket listener, Socket accepted, NetworkStream stream, JsonRpcPipeConnection connection, Task<int> run)
        {
            _listener = listener;
            _accepted = accepted;
            _stream = stream;
            Connection = connection;
            _run = run;
        }

        public JsonRpcPipeConnection Connection { get; }
        public string? ReceivedToken { get; private set; }

        public static async Task<ServerConnection> ConnectAsync(HelperEnv env, string tokenId, string token)
        {
            var socketPath = Path.Combine(env.RunDir, CoreHelperProtocol.SocketFileName);
            var tokenPath = Path.Combine(env.RunDir, CoreHelperProtocol.BuildTokenFileName(tokenId));
            // 令牌须为主程序生成的格式（64 位小写十六进制），见 CoreHelperValidation.IsValidToken
            File.WriteAllText(tokenPath, token + "\n");
            try { File.Delete(socketPath); } catch { }
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(1);
            var args = CoreHelperProtocol.BuildHelperArguments(socketPath, tokenPath, Environment.ProcessId, env.DataRoot);
            var run = Task.Run(() => CoreHelperEntry.RunAsync(args, env.Options()));
            var accepted = await listener.AcceptAsync().WaitAsync(Timeout);
            Assert.False(File.Exists(tokenPath));
            var stream = new NetworkStream(accepted, ownsSocket: false);
            var conn = new JsonRpcPipeConnection(stream);
            var result = new ServerConnection(listener, accepted, stream, conn, run);
            var hello = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            conn.Start((method, p) =>
            {
                Assert.Equal(CoreHelperProtocol.HelperHello, method);
                result.ReceivedToken = p?.Deserialize<HelperHelloParams>(IpcJsonContext.Options)?.Token;
                hello.TrySetResult();
                return Task.FromResult<object?>(new HelperOkResult { Ok = true });
            }, null);
            await hello.Task.WaitAsync(Timeout);
            return result;
        }

        public async ValueTask DisposeAsync()
        {
            try { _accepted.Shutdown(SocketShutdown.Both); } catch { }
            await Connection.DisposeAsync();
            _stream.Dispose();
            _accepted.Dispose();
            _listener.Dispose();
            Assert.Equal(CoreHelperServer.ExitOk, await _run.WaitAsync(Timeout));
        }
    }

    [Fact]
    public async Task Helper_RejectsInvalidArgumentsAndTokenFiles_WithoutConnecting()
    {
        using var env = new HelperEnv();
        Directory.CreateDirectory(env.RunDir);
        var socket = Path.Combine(env.RunDir, CoreHelperProtocol.SocketFileName);
        var token = Path.Combine(env.RunDir, CoreHelperProtocol.BuildTokenFileName("0123456789abcdef"));

        Assert.Equal(CoreHelperServer.ExitInvalidArguments, await CoreHelperEntry.RunAsync(["--core-helper", "--socket"], env.Options()));
        // 令牌文件必须位于 run 目录
        var outsideToken = Path.Combine(env.DataRoot, "core-helper-0123456789abcdef.token");
        File.WriteAllText(outsideToken, "t");
        Assert.Equal(CoreHelperServer.ExitInvalidArguments,
            await CoreHelperEntry.RunAsync(CoreHelperProtocol.BuildHelperArguments(socket, outsideToken, 1, env.DataRoot), env.Options()));
        Assert.True(File.Exists(outsideToken));
        // socket 路径不在允许的位置
        Assert.Equal(CoreHelperServer.ExitInvalidArguments,
            await CoreHelperEntry.RunAsync(CoreHelperProtocol.BuildHelperArguments(Path.Combine(env.DataRoot, "x.sock"), token, 1, env.DataRoot), env.Options()));
        // 令牌文件不存在 / 为空
        Assert.Equal(CoreHelperServer.ExitConnectFailed,
            await CoreHelperEntry.RunAsync(CoreHelperProtocol.BuildHelperArguments(socket, token, 1, env.DataRoot), env.Options()));
        File.WriteAllText(token, "");
        Assert.Equal(CoreHelperServer.ExitConnectFailed,
            await CoreHelperEntry.RunAsync(CoreHelperProtocol.BuildHelperArguments(socket, token, 1, env.DataRoot), env.Options()));
        Assert.False(File.Exists(token));
        // 内容不是主程序生成的令牌格式：拒绝（不会发往 socket），文件照样删除
        File.WriteAllText(token, "root:$6$hash:19000:0:99999:7:::\n");
        Assert.Equal(CoreHelperServer.ExitConnectFailed,
            await CoreHelperEntry.RunAsync(CoreHelperProtocol.BuildHelperArguments(socket, token, 1, env.DataRoot), env.Options()));
        Assert.False(File.Exists(token));
        // 没有主程序在监听
        File.WriteAllText(token, new string('b', 64));
        Assert.Equal(CoreHelperServer.ExitConnectFailed,
            await CoreHelperEntry.RunAsync(CoreHelperProtocol.BuildHelperArguments(socket, token, 1, env.DataRoot), env.Options()).WaitAsync(Timeout));
    }

    // ---------------- EasyTierManager 与 ICoreProcessHost ----------------

    [Fact]
    public async Task Manager_LogsStartLineBeforeEarlyOutput_AndHandlesExit()
    {
        using var env = new HelperEnv();
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var fakeHost = new FakeCoreHost(env.CoreExe, Path.Combine(env.CoreDir, PlatformInfo.CliExeName));
        await using var mgr = new EasyTierManager(env.DataRoot, guard, env.CoreDir, env.DataRoot, fakeHost);
        Assert.Equal("测试启动", mgr.CoreLaunchDescription);

        var profile = new NetworkProfile { NetworkId = "netm", DisplayName = "测试网络" };
        List<NetworkProfile> profiles = [profile];
        await mgr.StartNetworkAsync(profile, () => profiles);

        var request = fakeHost.LastRequest!;
        Assert.Equal(Path.Combine(env.NetworksDir, "netm.toml"), request.ConfigPath);
        Assert.True(File.Exists(request.ConfigPath));
        Assert.Equal(NetworkConfigToml.ResolveRuntimeDeviceName(profile.ConfigToml, []), request.DevName);
        Assert.True(mgr.GetNetworkStatuses(profiles)[0].Running);

        var logs = mgr.GetLogs("netm");
        // Windows 上启动行与 2.0 之前一致，不写启动方式；Linux / macOS 注明启动方式
        int startLine = logs.ToList().FindIndex(l => l.Contains("[Host] 启动实例 测试网络") && l.Contains("PID=77") &&
                                                     l.Contains("启动方式 测试启动") == !OperatingSystem.IsWindows());
        int early = logs.ToList().FindIndex(l => l.EndsWith("] early-output", StringComparison.Ordinal));
        int earlyErr = logs.ToList().FindIndex(l => l.EndsWith("] [ERR] early-error", StringComparison.Ordinal));
        Assert.True(startLine >= 0 && early > startLine && earlyErr > early, string.Join('\n', logs));

        fakeHost.LastProcess!.Exit(5);
        Assert.False(mgr.GetNetworkStatuses(profiles)[0].Running);
        Assert.Contains(mgr.GetLogs("netm"), l => l.Contains("[Host] 核心进程已退出 (Code=5)"));

        await mgr.StopNetworkAsync("netm", () => profiles);
        Assert.False(File.Exists(request.ConfigPath));
    }

    [Fact]
    public async Task Manager_RefusesToStartConflictingNetwork_WithoutTouchingRunningOne()
    {
        using var env = new HelperEnv();
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var fakeHost = new FakeCoreHost(env.CoreExe, Path.Combine(env.CoreDir, PlatformInfo.CliExeName));
        await using var mgr = new EasyTierManager(env.DataRoot, guard, env.CoreDir, env.DataRoot, fakeHost);

        static string Toml(string name) =>
            $"ipv4 = \"10.10.10.100/32\"\ndhcp = false\nlisteners = []\n[network_identity]\nnetwork_name = \"{name}\"\n";
        var mc = new NetworkProfile { NetworkId = "mc", DisplayName = "MC", ConfigToml = Toml("Minecraft") };
        var terraria = new NetworkProfile { NetworkId = "tr", DisplayName = "Terraria", ConfigToml = Toml("Terraria") };
        List<NetworkProfile> profiles = [mc, terraria];

        await mgr.StartNetworkAsync(mc, () => profiles);
        var mcRequest = fakeHost.LastRequest;

        var ex = await Assert.ThrowsAsync<NetworkStartConflictException>(() => mgr.StartNetworkAsync(terraria, () => profiles));
        Assert.Contains("10.10.10.100", ex.Message);
        Assert.Contains("“MC”", ex.Message);
        Assert.Same(mcRequest, fakeHost.LastRequest);  // 没有启动核心
        Assert.Contains("10.10.10.100/32", terraria.ConfigToml);  // 配置没被改
        var statuses = mgr.GetNetworkStatuses(profiles);
        Assert.True(statuses[0].Running);
        Assert.False(statuses[1].Running);
        Assert.Contains(mgr.GetLogs("tr"), l => l.Contains("[Host] 未启动：") && l.Contains("“MC”"));

        // 用户停止、重新连接都不算意外退出；核心自己退出才通知
        var exits = new List<UnexpectedCoreExit>();
        mgr.CoreExitedUnexpectedly += exits.Add;

        // 重新连接同一个网络不算冲突
        await mgr.StartNetworkAsync(mc, () => profiles);
        Assert.NotSame(mcRequest, fakeHost.LastRequest);
        Assert.True(mgr.GetNetworkStatuses(profiles)[0].Running);
        Assert.Empty(exits);

        fakeHost.LastProcess!.Exit(3);
        var exit = Assert.Single(exits);
        Assert.Equal(("mc", "MC", (int?)3), (exit.NetworkId, exit.DisplayName, exit.ExitCode));
        Assert.Contains(exit.RecentLogs, l => l.EndsWith("] early-output", StringComparison.Ordinal));
        Assert.DoesNotContain(exit.RecentLogs, l => l.Contains("核心进程已退出 (Code=3)"));
        Assert.False(File.Exists(Path.Combine(env.NetworksDir, "mc.toml")));  // 不把密钥留在磁盘上

        await mgr.StartNetworkAsync(mc, () => profiles);
        await mgr.StopNetworkAsync("mc", () => profiles);
        Assert.Single(exits);
    }

    // ---------------- 辅助 ----------------

    private static CoreLaunchRequest Request(string networkId, string configPath, int port = 15999, string? dev = null,
        Action<string, bool>? onOutput = null, Action<int?>? onExited = null) => new()
        {
            NetworkId = networkId,
            ConfigPath = configPath,
            RpcPort = port,
            DevName = dev,
            OnOutput = onOutput,
            OnExited = onExited
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > Timeout)
            {
                throw new TimeoutException("等待条件超时");
            }
            await Task.Delay(50);
        }
    }

    private static bool TryCreateSymbolicLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string UnescapeAppleScript(string literal)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < literal.Length; i++)
        {
            if (literal[i] == '\\' && i + 1 < literal.Length)
            {
                i++;
            }
            sb.Append(literal[i]);
        }
        return sb.ToString();
    }

    private static class Scripts
    {
        /// <summary>stdout: line1、line3；stderr: line2；退出码 3。</summary>
        public static string ShortLived => OperatingSystem.IsWindows()
            ? "echo line1&1>&2 echo line2&echo line3&exit /b 3"
            : "echo line1; echo line2 1>&2; echo line3; exit 3";

        /// <summary>输出 ready 后长时间运行。</summary>
        public static string LongRunning => OperatingSystem.IsWindows()
            ? "echo ready&ping -n 120 127.0.0.1>nul"
            : "echo ready; while :; do sleep 1; done";
    }

    /// <summary>测试用的数据目录与假核心目录。</summary>
    private sealed class HelperEnv : IDisposable
    {
        public HelperEnv()
        {
            // 保持路径较短，socket 路径不超过 100 字节
            DataRoot = Path.Combine(Path.GetTempPath(), $"etch-{Guid.NewGuid():N}"[..13]);
            NetworksDir = CoreHelperProtocol.GetNetworksConfigDirectory(DataRoot);
            Directory.CreateDirectory(NetworksDir);
            RunDir = CoreHelperProtocol.GetRunDirectory(DataRoot);
            CoreDir = Path.Combine(DataRoot, "core");
            Directory.CreateDirectory(CoreDir);
            CoreExe = Path.Combine(CoreDir, PlatformInfo.CoreExeName);
            File.WriteAllText(CoreExe, string.Empty);
            File.WriteAllText(Path.Combine(CoreDir, PlatformInfo.CliExeName), string.Empty);
        }

        public string DataRoot { get; }
        public string NetworksDir { get; }
        public string RunDir { get; }
        public string CoreDir { get; }
        public string CoreExe { get; }
        public FakeCoreStarter Starter { get; } = new();

        public string WriteConfig(string networkId, string script)
        {
            var path = Path.Combine(NetworksDir, networkId + ".toml");
            File.WriteAllText(path, script);
            return path;
        }

        public CoreHelperServerOptions Options(Func<int, bool>? isParentAlive = null) => new()
        {
            CoreExePath = CoreExe,
            StartDetached = Starter.Start,
            CoreProcessName = FakeCore.ProcessName,
            IsParentAlive = isParentAlive ?? (_ => true),
            ParentCheckInterval = TimeSpan.FromMilliseconds(200),
            TargetRid = "linux-x64"
        };

        public void Dispose()
        {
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

    /// <summary>在进程内运行真正的助手（CoreHelperEntry.RunAsync），代替 pkexec。</summary>
    private sealed class InProcessLauncher(CoreHelperServerOptions options) : ICoreHelperLauncher
    {
        private int _launchCount;
        private string? _lastStopReason;

        public int LaunchCount => Volatile.Read(ref _launchCount);
        public string? WrongToken { get; init; }
        public Task<int>? LastRun { get; private set; }
        public UnixFileMode TokenFileMode { get; private set; }
        public string Name => "测试助手";
        public bool HelperOutlivesLauncher => false;

        public string? LastServerStopReason() => Volatile.Read(ref _lastStopReason);

        public Task<CoreHelperLaunchResult> LaunchAsync(CoreHelperLaunchInfo info, CancellationToken ct)
        {
            Interlocked.Increment(ref _launchCount);
            var args = info.Arguments.SkipWhile(a => a != CoreHelperEntry.HelperArg).ToArray();
            Assert.True(CoreHelperArguments.TryParse(args, out var parsed, out _));
            Assert.Equal(Environment.ProcessId, parsed!.ParentPid);
            // 主程序生成的路径必须能通过助手入口的校验
            Assert.Null(CoreHelperValidation.ValidateSocketPath(parsed.SocketPath, parsed.DataRoot, CoreHelperProtocol.GetFallbackSocketRoot()));
            Assert.Null(CoreHelperValidation.ValidateTokenFilePath(parsed.TokenFilePath, parsed.DataRoot));
            if (!OperatingSystem.IsWindows())
            {
                TokenFileMode = File.GetUnixFileMode(parsed.TokenFilePath);
            }
            if (WrongToken is not null)
            {
                File.WriteAllText(parsed.TokenFilePath, WrongToken);
            }

            var token = File.ReadAllText(parsed.TokenFilePath).Trim();
            File.Delete(parsed.TokenFilePath);
            Assert.Equal(64, token.Length);
            var server = new CoreHelperServer(parsed, token, options);
            var run = Task.Run(async () =>
            {
                var code = await server.RunAsync();
                Volatile.Write(ref _lastStopReason, server.StopReason);
                return code;
            });
            LastRun = run;
            return run.ContinueWith(
                t => new CoreHelperLaunchResult(t.IsCompletedSuccessfully ? t.Result : -1, t.Exception?.GetBaseException().Message ?? string.Empty),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        public string DescribeFailure(CoreHelperLaunchResult result) => $"测试助手退出（{result.ExitCode}）{result.ErrorOutput}";
    }

    /// <summary>模拟一个按脚本行事后突然断开的助手。</summary>
    private sealed class ScriptedHelperLauncher : ICoreHelperLauncher
    {
        public const int FakePid = 4242;
        private int _launchCount;

        public int LaunchCount => Volatile.Read(ref _launchCount);
        public string Name => "脚本助手";
        public bool HelperOutlivesLauncher => false;

        public Task<CoreHelperLaunchResult> LaunchAsync(CoreHelperLaunchInfo info, CancellationToken ct)
        {
            Interlocked.Increment(ref _launchCount);
            var args = info.Arguments.SkipWhile(a => a != CoreHelperEntry.HelperArg).ToArray();
            Assert.True(CoreHelperArguments.TryParse(args, out var parsed, out _));
            var token = File.ReadAllText(parsed!.TokenFilePath).Trim();
            File.Delete(parsed.TokenFilePath);
            return Task.Run(async () =>
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(parsed.SocketPath));
                var stream = new NetworkStream(socket, ownsSocket: false);
                var conn = new JsonRpcPipeConnection(stream);
                var startSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                conn.Start((method, p) =>
                {
                    if (method == CoreHelperProtocol.CoreStart)
                    {
                        startSeen.TrySetResult(p!.Value.Deserialize<CoreStartParams>(IpcJsonContext.Options)!.NetworkId);
                        return Task.FromResult<object?>(new CoreStartResult { Pid = FakePid });
                    }
                    return Task.FromResult<object?>(new HelperOkResult { Ok = true });
                }, null);
                await conn.SendRequestAsync<HelperOkResult>(CoreHelperProtocol.HelperHello, new HelperHelloParams { Token = token, Pid = 1 });
                var networkId = await startSeen.Task.WaitAsync(Timeout);
                await Task.Delay(300);
                // 故意乱序发出
                await conn.SendNotificationAsync(CoreHelperProtocol.CoreOutput, new CoreOutputNotification { NetworkId = networkId, Pid = FakePid, Seq = 2, Line = "second" });
                await conn.SendNotificationAsync(CoreHelperProtocol.CoreOutput, new CoreOutputNotification { NetworkId = networkId, Pid = FakePid, Seq = 1, Line = "first" });
                await conn.SendNotificationAsync(CoreHelperProtocol.CoreOutput, new CoreOutputNotification { NetworkId = networkId, Pid = 999, Seq = 3, Line = "stale" });
                await Task.Delay(300);
                socket.Shutdown(SocketShutdown.Both);
                await conn.DisposeAsync();
                stream.Dispose();
                return new CoreHelperLaunchResult(0, string.Empty);
            });
        }

        public string DescribeFailure(CoreHelperLaunchResult result) => $"脚本助手退出（{result.ExitCode}）";
    }

    private sealed class StubLauncher(Func<CancellationToken, Task<CoreHelperLaunchResult>> run, bool outlives) : ICoreHelperLauncher
    {
        public string Name => "stub";
        public bool HelperOutlivesLauncher => outlives;
        public Task<CoreHelperLaunchResult> LaunchAsync(CoreHelperLaunchInfo info, CancellationToken ct) => run(ct);
        public string DescribeFailure(CoreHelperLaunchResult result) => new PkexecCoreHelperLauncher().DescribeFailure(result);
    }

    /// <summary>在 StartAsync 返回前就回调输出，用于验证主程序的日志顺序。</summary>
    private sealed class FakeCoreHost(string coreExePath, string cliExePath) : ICoreProcessHost
    {
        public string CoreExePath { get; } = coreExePath;
        public string CliExePath { get; } = cliExePath;
        public bool IsCoreAvailable => true;
        public string Description => "测试启动";
        public CoreLaunchRequest? LastRequest { get; private set; }
        public FakeCoreProcess? LastProcess { get; private set; }

        public Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            request.OnOutput?.Invoke("early-output", false);
            request.OnOutput?.Invoke("early-error", true);
            LastProcess = new FakeCoreProcess(request);
            return Task.FromResult<ICoreProcess>(LastProcess);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCoreProcess(CoreLaunchRequest request) : ICoreProcess
    {
        private int _exited;

        public int Id => 77;
        public bool HasExited => Volatile.Read(ref _exited) != 0;

        public void Exit(int code)
        {
            if (Interlocked.Exchange(ref _exited, 1) == 0)
            {
                request.OnExited?.Invoke(code);
            }
        }

        public Task StopAsync(TimeSpan timeout)
        {
            Exit(-1);
            return Task.CompletedTask;
        }
    }
}
