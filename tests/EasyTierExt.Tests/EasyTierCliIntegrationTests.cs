using System.Runtime.CompilerServices;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

public class EasyTierCliIntegrationTests
{
    private static bool HasCoreBinaries(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) &&
        File.Exists(Path.Combine(dir, PlatformInfo.CoreExeName)) &&
        File.Exists(Path.Combine(dir, PlatformInfo.CliExeName));

    private static string ResolveCoreDirectory([CallerFilePath] string callerPath = "")
    {
        var envCore = Environment.GetEnvironmentVariable("EASYTIER_CORE_SRC");
        if (HasCoreBinaries(envCore))
        {
            return envCore!;
        }

        var testsDir = Path.GetDirectoryName(callerPath)!;
        var repoRoot = Path.GetFullPath(Path.Combine(testsDir, "..", ".."));
        var candidates = new List<string>
        {
            Path.Combine(repoRoot, "dist", "core"),
            Path.Combine(repoRoot, "dist", PlatformInfo.Rid, "core")
        };
        if (OperatingSystem.IsWindows())
        {
            // 本地构建缓存中解压好的 Windows 核心
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EasytierExtBuild", "core-unpack", "easytier-windows-x86_64"));
            candidates.Add(@"C:\Users\admin\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\EasytierExtBuild\core-unpack\easytier-windows-x86_64");
        }
        foreach (var candidate in candidates)
        {
            if (HasCoreBinaries(candidate))
            {
                return candidate;
            }
        }

        return @"C:\Users\admin\AppData\Local\Temp\claude\3b77ca5fb4cc6fe1\5c502608-3145-4885-b6e9-2c94e0df5bb4\scratchpad\root1\core";
    }

    private static NetworkProfile CreateProfile(string id) => new()
    {
        NetworkId = id,
        DisplayName = id,
        ConfigToml = $$"""
            instance_name = "{{id}}"
            listeners = []

            [network_identity]
            network_name = "{{id}}${TEMP}"
            network_secret = "s${TEMP}"

            [flags]
            no_tun = true
            """
    };

    [Fact]
    public async Task CheckConfig_AcceptsGenerated_AndRejectsBrokenToml()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        await using var mgr = new EasyTierManager(Path.GetTempPath(), guard, ResolveCoreDirectory());
        var profile = new NetworkProfile();
        NetworkConfigToml.EnsureGenerated(profile);
        Assert.True(await mgr.CheckConfigAsync(profile.ConfigToml));
        Assert.False(await mgr.CheckConfigAsync("dhcp = maybe"));
    }

    [Fact]
    public async Task MultiInstance_EasyTierCore_Runs_Concurrently_And_StopsCleanly()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"et_core_test_{Guid.NewGuid():N}");
        var coreDir = ResolveCoreDirectory();
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        // no_tun 不需要特权：任何平台都直接启动核心
        await using var mgr = new EasyTierManager(Path.GetTempPath(), guard, coreDir, dataRoot, new LocalCoreProcessHost(coreDir));
        Assert.True(mgr.IsCoreAvailable);
        Assert.Equal(LocalCoreProcessHost.DefaultDescription, mgr.CoreLaunchDescription);

        List<NetworkProfile> profiles = [CreateProfile("tnet1"), CreateProfile("tnet2")];
        foreach (var p in profiles)
        {
            await mgr.StartNetworkAsync(p, () => profiles);
        }

        // 运行期间的配置文件只允许当前用户读写
        var runtimeConfigs = Directory.GetFiles(Path.Combine(dataRoot, "config", "networks"));
        Assert.Equal(2, runtimeConfigs.Length);
        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in runtimeConfigs)
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            }
        }

        await Task.Delay(2500);

        var statuses = mgr.GetNetworkStatuses(profiles);
        Assert.Equal(2, statuses.Count);
        Assert.All(statuses, s => Assert.True(s.Running));

        var peersWithSelf = mgr.GetPeers("tnet1", includeSelf: true);
        Assert.NotEmpty(peersWithSelf);
        Assert.True(peersWithSelf[0].IsSelf);
        Assert.Empty(mgr.GetPeers("tnet1", includeSelf: false));

        await mgr.StopNetworkAsync("tnet1", () => profiles);
        await mgr.StopNetworkAsync("tnet2", () => profiles);

        var after = mgr.GetNetworkStatuses(profiles);
        Assert.All(after, s => Assert.False(s.Running));

        // 第二个实例的网卡名自动避让；密钥不展开环境变量；停止后运行时配置被清理
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(mgr.GetLogs("tnet1"), l => l.Contains("网卡 EasyTier_With_Extension,"));
            Assert.Contains(mgr.GetLogs("tnet2"), l => l.Contains("网卡 EasyTier_With_Extension_2,"));
            Assert.Contains(mgr.GetLogs("tnet1"), l => l.Contains("dev_name = \"EasyTier_With_Extension\""));
        }
        else
        {
            var dev1 = NetworkConfigToml.ResolveRuntimeDeviceName(profiles[0].ConfigToml, []);
            var dev2 = NetworkConfigToml.ResolveRuntimeDeviceName(profiles[1].ConfigToml, dev1 is null ? [] : [dev1]);
            Assert.Contains(mgr.GetLogs("tnet1"), l => l.Contains($"网卡 {dev1 ?? "系统分配"},"));
            Assert.Contains(mgr.GetLogs("tnet2"), l => l.Contains($"网卡 {dev2 ?? "系统分配"},"));
            if (dev1 is not null)
            {
                Assert.NotEqual(dev1, dev2);
                Assert.Contains(mgr.GetLogs("tnet1"), l => l.Contains($"dev_name = \"{dev1}\""));
            }
        }
        if (OperatingSystem.IsWindows())
        {
            // Windows 启动行与 2.0 之前一致：不写启动方式
            Assert.Contains(mgr.GetLogs("tnet1"), l => l.StartsWith("[Host] 启动实例 ", StringComparison.Ordinal) || l.Contains("] [Host] 启动实例 ", StringComparison.Ordinal));
            Assert.DoesNotContain(mgr.GetLogs("tnet1"), l => l.Contains("启动方式", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(mgr.GetLogs("tnet1"), l => l.Contains($"启动方式 {LocalCoreProcessHost.DefaultDescription}"));
        }
        // v2.7.1 起核心日志对 network_secret 脱敏，通过 network_name 验证 --disable-env-parsing 未展开环境变量
        Assert.Contains(mgr.GetLogs("tnet1"), l => l.Contains("tnet1${TEMP}"));
        Assert.Empty(Directory.GetFiles(Path.Combine(dataRoot, "config", "networks")));
        Directory.Delete(dataRoot, true);
    }
}
