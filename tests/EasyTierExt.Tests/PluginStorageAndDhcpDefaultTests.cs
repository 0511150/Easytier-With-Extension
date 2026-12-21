using System.Net;
using System.Reflection;
using ClipboardShare.Engine;
using EasyTierExt.App;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.PluginKit;
using EasyTierExt.PluginKit.Setup;
using Xunit;

namespace EasyTierExt.Tests;

public class PluginStorageAndDhcpDefaultTests
{
    [Theory]
    [InlineData("host-dotnet", "FileShare.dll", true)]
    [InlineData("HOST-DOTNET", "FileShare.exe", true)]
    [InlineData(null, "FileShare.dll", true)]
    [InlineData("", "FileShare.exe", false)]
    [InlineData(null, "FileShare", false)]
    public void PluginRuntimes_UsesHostDotnet_DetectsManagedPlugins(string? runtime, string entry, bool expected)
    {
        Assert.Equal(expected, PluginRuntimes.UsesHostDotnet(runtime, entry));
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("osx-x64")]
    [InlineData("osx-arm64")]
    public void ResolveEntryFileName_PreservesDllOnAllPlatforms(string rid)
    {
        Assert.Equal("FileShare.dll", PluginPlatforms.ResolveEntryFileName("FileShare.dll", rid));
    }

    [Fact]
    public void PluginSelfLaunch_UsesRunPluginPrefix_WhenHostPluginDllEnvIsSet()
    {
        var previous = Environment.GetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar, "/plugins/mcp-share/McpShare.dll");
            var (exe, prefix) = PluginSelfLaunch.Resolve("McpShare");
            Assert.False(string.IsNullOrWhiteSpace(exe));
            Assert.Equal([PluginRuntimes.RunPluginArg, "/plugins/mcp-share/McpShare.dll", "--"], prefix);

            Environment.SetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar, null);
            var (_, emptyPrefix) = PluginSelfLaunch.Resolve("McpShare");
            Assert.Empty(emptyPrefix);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar, previous);
        }
    }

    [Fact]
    public void BundledNative_UsesHostedPluginDirectory_WhenHostPluginDllEnvIsSet()
    {
        var previous = Environment.GetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar);
        var root = Path.Combine(Path.GetTempPath(), "et-bundled-native-" + Guid.NewGuid().ToString("N"));
        try
        {
            var binDir = Path.Combine(root, "native", "bin");
            Directory.CreateDirectory(binDir);
            var toolPath = Path.Combine(binDir, "ffmpeg");
            File.WriteAllText(toolPath, "stub");

            Environment.SetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar, Path.Combine(root, "ScreenShare.dll"));
            Assert.Equal(root, BundledNative.PluginBaseDirectory);
            Assert.Equal(binDir, BundledNative.BinDirectory);
            Assert.Equal(toolPath, BundledNative.FindTool("ffmpeg", isUsable: File.Exists));

            Environment.SetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar, null);
            Assert.Equal(AppContext.BaseDirectory, BundledNative.PluginBaseDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar, previous);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HostAppCsproj_EnablesBuiltInComInterop_ForHostedPlugins()
    {
        var repoRoot = FindRepoRoot();
        var appCsproj = File.ReadAllText(Path.Combine(repoRoot, "src", "EasyTierExt.App", "EasyTierExt.App.csproj"));
        Assert.Contains("<BuiltInComInteropSupport>true</BuiltInComInteropSupport>", appCsproj);
        Assert.DoesNotContain("<BuiltInComInteropSupport>false</BuiltInComInteropSupport>", appCsproj);

        var buildDist = File.ReadAllText(Path.Combine(repoRoot, "scripts", "build-dist.ps1"));
        Assert.Contains("runtimepack.Microsoft.NETCore.App.*", buildDist);
    }

    [Fact]
    public void PluginRunnerEntry_RunsNonStaPluginsOnMtaThreadOnWindows()
    {
        var normalMethod = typeof(SampleEntryPoints).GetMethod(nameof(SampleEntryPoints.NormalMain), BindingFlags.Static | BindingFlags.Public)!;
        var staMethod = typeof(SampleEntryPoints).GetMethod(nameof(SampleEntryPoints.StaMain), BindingFlags.Static | BindingFlags.Public)!;

        Assert.True(PluginRunnerEntry.ShouldRunOnMtaThread(normalMethod, isWindows: true, ApartmentState.STA));
        Assert.False(PluginRunnerEntry.ShouldRunOnMtaThread(normalMethod, isWindows: true, ApartmentState.MTA));
        Assert.False(PluginRunnerEntry.ShouldRunOnMtaThread(normalMethod, isWindows: false, ApartmentState.STA));
        Assert.False(PluginRunnerEntry.ShouldRunOnMtaThread(staMethod, isWindows: true, ApartmentState.STA));
    }

    [Fact]
    public void CoreAutoReconnectPolicy_BacksOffAndResetsAfterHealthyUptime()
    {
        var r1 = CoreAutoReconnectPolicy.Decide(0, TimeSpan.FromSeconds(5));
        Assert.True(r1.ShouldRetry);
        Assert.Equal(1, r1.NextAttempt);
        Assert.Equal(TimeSpan.FromSeconds(2), r1.Delay);

        var r2 = CoreAutoReconnectPolicy.Decide(1, TimeSpan.FromSeconds(5));
        Assert.True(r2.ShouldRetry);
        Assert.Equal(2, r2.NextAttempt);
        Assert.Equal(TimeSpan.FromSeconds(5), r2.Delay);

        var r3 = CoreAutoReconnectPolicy.Decide(2, TimeSpan.FromSeconds(5));
        Assert.True(r3.ShouldRetry);
        Assert.Equal(3, r3.NextAttempt);
        Assert.Equal(TimeSpan.FromSeconds(10), r3.Delay);

        var exhausted = CoreAutoReconnectPolicy.Decide(3, TimeSpan.FromSeconds(5));
        Assert.False(exhausted.ShouldRetry);

        // 稳定运行超过阈值后再次异常退出，重置失败计数
        var reset = CoreAutoReconnectPolicy.Decide(3, TimeSpan.FromMinutes(2));
        Assert.True(reset.ShouldRetry);
        Assert.Equal(1, reset.NextAttempt);
        Assert.Equal(TimeSpan.FromSeconds(2), reset.Delay);
    }

    [Fact]
    public void ParseReconnectNetworksArg_ExtractsDistinctNetworkIds()
    {
        Assert.Empty(MainWindow.ParseReconnectNetworksArg(["--wait-pid", "123"]));
        Assert.Equal(
            ["net-1", "net-2"],
            MainWindow.ParseReconnectNetworksArg(["--wait-pid", "123", MainWindow.ReconnectNetworksArg, "net-1, net-2, net-1,"]));
    }

    [Fact]
    public async Task PortGateway_RebindAll_RestoresLoopbackListener()
    {
        var net = new HostNetworkStatus { NetworkId = "n1", Running = true, Ipv4 = "127.0.0.1/32" };
        int freePort;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        await using var gateway = new PortGateway(() => [net], port: freePort);
        gateway.Start();
        gateway.Sync();
        Assert.True(gateway.IsListening(IPAddress.Loopback));

        gateway.RebindAll();
        Assert.True(gateway.IsListening(IPAddress.Loopback));
    }

    [Fact]
    public async Task ClipSyncNode_NudgeReconnect_IsSafeWhenIdleOrRetrying()
    {
        var pairs = new PairingStore(null);
        pairs.Upsert(new PairingRecord
        {
            DeviceId = "peer-12345678",
            Name = "Peer",
            Key = Convert.ToBase64String(ClipProtocol.NewKey()),
            SendEnabled = true,
            SendEnabledSinceUtc = DateTime.UtcNow,
            PairedAtUtc = DateTime.UtcNow
        });
        await using var node = new ClipSyncNode("self-12345678", () => "Self", pairs, new ClipHistory(TimeSpan.FromHours(1)), (_, _) => Task.FromResult(false), port: 0);
        node.LegacyListen = false;
        // 不可达的端口使发送连接快速进入 Retrying，验证 NudgeReconnect 不会抛异常
        node.UpdateEndpoints([new PeerEndpoint("peer-12345678", "Peer", IPAddress.Loopback, 1, null, "Net", "clipboard-share")]);
        await TestWait.UntilAsync(() => node.GetPeers().Any(p => p.DeviceId == "peer-12345678" && p.Link == LinkState.Retrying), TimeSpan.FromSeconds(5));
        node.NudgeReconnect();
    }

    [Fact]
    public void NewNetwork_DefaultsToDhcp101010x()
    {
        var profile = new NetworkProfile
        {
            NetworkId = "net-default-dhcp",
            NetworkName = "test-net",
            NetworkSecret = "test-secret"
        };

        Assert.True(NetworkConfigToml.EnsureGenerated(profile, HostOs.Windows));
        Assert.Contains("dhcp = \"10.10.10.0/24\"", profile.ConfigToml);

        var values = NetworkConfigToml.Read(profile.ConfigToml);
        Assert.True(values.Dhcp);
        Assert.Equal("10.10.10.0/24", values.DhcpSubnet);
        Assert.Equal("10.10.10.x", NetworkConfigToml.DisplayDhcpSubnet(values.DhcpSubnet));
    }

    private static string FindRepoRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EasyTierExtension.sln")))
        {
            dir = dir.Parent;
        }
        if (dir is not null) return dir.FullName;

        var source = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (source is not null && !File.Exists(Path.Combine(source.FullName, "EasyTierExtension.sln")))
        {
            source = source.Parent;
        }
        return source?.FullName ?? throw new DirectoryNotFoundException("EasyTierExtension.sln not found.");
    }

    private static class SampleEntryPoints
    {
        public static void NormalMain() { }

        [STAThread]
        public static void StaMain() { }
    }
}
