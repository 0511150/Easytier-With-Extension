using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.PluginKit;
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
}
