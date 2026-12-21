using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

public class ClientConfigStoreTests
{
    [Fact]
    public void DefaultAppDataRoot_PointsTo_AppData_EasytierWithExtension()
    {
        var path = ClientConfigStore.GetDefaultAppDataRoot();
        string expected;
        if (OperatingSystem.IsWindows())
        {
            expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Easytier_With_Extension");
        }
        else if (OperatingSystem.IsLinux())
        {
            expected = Path.Combine(
                UserDirectories.ResolveXdgConfigHome(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"), UserDirectories.GetHomeDirectory()),
                "Easytier_With_Extension");
        }
        else
        {
            expected = Path.Combine(UserDirectories.GetHomeDirectory(), "Library", "Application Support", "Easytier_With_Extension");
        }
        Assert.Equal(expected, path);
    }

    [Fact]
    public void ResolveAppDataRoot_FollowsPlatformConventions()
    {
        Assert.Equal(
            Path.Combine(@"C:\Users\u\AppData\Roaming", "Easytier_With_Extension"),
            ClientConfigStore.ResolveAppDataRoot(HostOs.Windows, @"C:\Users\u\AppData\Roaming", null, "ignored"));

        // Linux：$XDG_CONFIG_HOME 为绝对路径时使用，未设置、为空或相对路径时回退到 ~/.config
        Assert.Equal(
            Path.Combine("/xdg/cfg", "Easytier_With_Extension"),
            ClientConfigStore.ResolveAppDataRoot(HostOs.Linux, null, "/xdg/cfg", "/home/u"));
        Assert.Equal(
            Path.Combine(Path.Combine("/home/u", ".config"), "Easytier_With_Extension"),
            ClientConfigStore.ResolveAppDataRoot(HostOs.Linux, null, null, "/home/u"));
        Assert.Equal(
            Path.Combine(Path.Combine("/home/u", ".config"), "Easytier_With_Extension"),
            ClientConfigStore.ResolveAppDataRoot(HostOs.Linux, null, "  ", "/home/u"));
        Assert.Equal(
            Path.Combine(Path.Combine("/home/u", ".config"), "Easytier_With_Extension"),
            ClientConfigStore.ResolveAppDataRoot(HostOs.Linux, null, "relative/cfg", "/home/u"));

        Assert.Equal(
            Path.Combine("/Users/u", "Library", "Application Support", "Easytier_With_Extension"),
            ClientConfigStore.ResolveAppDataRoot(HostOs.MacOS, null, "/xdg/ignored", "/Users/u"));
    }

    [Fact]
    public void ConfigDirectoryAndFiles_ArePrivate_OnUnix()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_cfg_perm_{Guid.NewGuid():N}");
        try
        {
            var dataRoot = Path.Combine(tempRoot, "data");
            var store = new ClientConfigStore(dataRoot);
            store.Load();
            store.LoadPluginStates();
            var configDir = Path.Combine(dataRoot, "config");
            Assert.True(File.Exists(Path.Combine(configDir, "client.json")));
            Assert.True(File.Exists(Path.Combine(configDir, "plugins_state.json")));

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(ClientConfigStore.PrivateDirectoryMode, File.GetUnixFileMode(dataRoot));
                Assert.Equal(ClientConfigStore.PrivateDirectoryMode, File.GetUnixFileMode(configDir));
                Assert.Equal(ClientConfigStore.PrivateFileMode, File.GetUnixFileMode(Path.Combine(configDir, "client.json")));
                Assert.Equal(ClientConfigStore.PrivateFileMode, File.GetUnixFileMode(Path.Combine(configDir, "plugins_state.json")));

                // 已存在、权限过宽的 config 目录会被收紧
                File.SetUnixFileMode(configDir, (UnixFileMode)0b111_101_101);
                _ = new ClientConfigStore(dataRoot);
                Assert.Equal(ClientConfigStore.PrivateDirectoryMode, File.GetUnixFileMode(configDir));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void LegacyMigration_IgnoresMissingOrSameLocation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_cfg_legacy_same_{Guid.NewGuid():N}");
        try
        {
            // 旧目录不存在：照常生成默认配置
            var store = new ClientConfigStore(Path.Combine(tempRoot, "a"), Path.Combine(tempRoot, "missing"));
            Assert.Single(store.Load().Networks);

            // 旧目录就是数据目录本身：不会自我复制，也不报错
            var same = Path.Combine(tempRoot, "b");
            var sameStore = new ClientConfigStore(same, same);
            Assert.Single(sameStore.Load().Networks);
            Assert.True(sameStore.LoadPluginStates()["screen-share"]);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void MigratesLegacyClientJson_And_SavesInTargetDataRoot()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_cfg_test_{Guid.NewGuid():N}");
        var appDataDir = Path.Combine(tempRoot, "appdata");
        var legacyDir = Path.Combine(tempRoot, "legacy");
        Directory.CreateDirectory(Path.Combine(legacyDir, "config"));

        try
        {
            var legacyStore = new ClientConfigStore(legacyDir);
            var cfg = legacyStore.Load();
            var toml = cfg.Networks[0].ConfigToml;
            NetworkConfigToml.Store(cfg.Networks[0], NetworkConfigToml.Apply(toml, NetworkConfigToml.Read(toml) with { NetworkName = "migrated-net" }));
            legacyStore.Save(cfg);

            var newStore = new ClientConfigStore(appDataDir, legacyDir);
            var loaded = newStore.Load();
            Assert.Equal("migrated-net", loaded.Networks[0].NetworkName);
            Assert.True(File.Exists(Path.Combine(appDataDir, "config", "client.json")));

            var states = newStore.LoadPluginStates();
            Assert.True(states["screen-share"]);
            Assert.True(File.Exists(Path.Combine(appDataDir, "config", "plugins_state.json")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void DefaultNetworkProfile_UsesDhcpAnd_10_10_10_1_32_StaticIpv4()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_cfg_default_{Guid.NewGuid():N}");
        try
        {
            var store = new ClientConfigStore(tempRoot);
            var loaded = store.Load();
            var direct = new NetworkProfile();

            Assert.Equal("dhcp", direct.Ipv4Mode);
            Assert.Equal("10.10.10.1/32", direct.StaticIpv4);
            Assert.Single(loaded.Networks);
            Assert.Equal("dhcp", loaded.Networks[0].Ipv4Mode);
            Assert.Equal("10.10.10.1/32", loaded.Networks[0].StaticIpv4);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void Load_ReplacesOldDefaultStaticIpv4_OnlyWhenStaticWasNeverUsed()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_cfg_oldip_{Guid.NewGuid():N}");
        try
        {
            var store = new ClientConfigStore(tempRoot);
            var cfg = store.Load();
            cfg.Networks[0].StaticIpv4 = "10.10.10.10/24";
            var broadcastDhcpNet = new NetworkProfile { Ipv4Mode = "dhcp", StaticIpv4 = "10.10.10.255/32" };
            var staticNet = new NetworkProfile { Ipv4Mode = "static", StaticIpv4 = "10.10.10.10/24" };
            cfg.Networks.Add(broadcastDhcpNet);
            cfg.Networks.Add(staticNet);
            store.Save(cfg);

            var loaded = new ClientConfigStore(tempRoot).Load();
            Assert.Equal("10.10.10.1/32", loaded.Networks[0].StaticIpv4);
            Assert.Equal("10.10.10.1/32", loaded.Networks[1].StaticIpv4);
            Assert.Equal("10.10.10.10/24", loaded.Networks[2].StaticIpv4);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Theory]
    [InlineData("10.10.10.1", "10.10.10.1/32", "10.10.10.1")]
    [InlineData(" 10.10.10.1/32 ", "10.10.10.1/32", "10.10.10.1")]
    [InlineData("10.10.10.8/24", "10.10.10.8/24", "10.10.10.8/24")]
    [InlineData("", "", "")]
    public void StaticIpv4_DefaultsTo32_AndHides32(string input, string normalized, string shown)
    {
        Assert.Equal(normalized, NetworkConfigToml.NormalizeIpv4(input));
        Assert.Equal(shown, NetworkConfigToml.DisplayIpv4(input));
    }

    [Theory]
    [InlineData("10.10.10.0", true)]
    [InlineData("10.10.10.0/32", true)]
    [InlineData("10.10.10.0/24", true)]
    [InlineData("10.10.10.255", true)]
    [InlineData("10.10.10.255/24", true)]
    [InlineData("10.10.0.0/16", false)]
    [InlineData("10.10.255.255/16", false)]
    [InlineData("10.10.1.0/16", true)]
    [InlineData("10.10.10.4/30", true)]
    [InlineData("10.10.10.7/30", true)]
    [InlineData("127.0.0.1/24", false)]
    [InlineData("0.0.0.0/24", false)]
    [InlineData("224.0.0.1/24", false)]
    public void StaticIpv4_RejectsUnusableNetworkBroadcastOrEndingZeroAddresses(string ipv4, bool smoltcp)
    {
        Assert.NotNull(NetworkConfigToml.ValidateStaticIpv4Error(ipv4, smoltcp));
    }

    [Theory]
    [InlineData("10.10.10.1", true)]
    [InlineData("10.10.10.254/24", true)]
    [InlineData("10.10.1.0/16", false)]
    [InlineData("10.10.10.5/30", true)]
    public void StaticIpv4_AcceptsUsableHostAddresses(string ipv4, bool smoltcp)
    {
        Assert.Null(NetworkConfigToml.ValidateStaticIpv4Error(ipv4, smoltcp));
    }
}
