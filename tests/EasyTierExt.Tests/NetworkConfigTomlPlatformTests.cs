using System.Text;
using System.Text.RegularExpressions;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>TUN 网卡名的平台差异：Windows 固定名、Linux 15 字节内的默认名与序号、macOS 由系统分配。</summary>
public class NetworkConfigTomlPlatformTests
{
    /// <summary>与特权助手（CoreHelperValidation）对 Linux 网卡名的校验一致。</summary>
    private static readonly Regex LinuxDevName = new("^[A-Za-z0-9_.-]{1,15}$");

    private const string Commented = """
        # 顶部注释
        instance_name = "n1"

        [network_identity]
        network_name = "net" # 名称

        [flags]
        # 网卡名
        dev_name = "my_tun" # 行尾注释
        mtu = 1300
        """;

    private static string N(string s) => s.Replace("\r\n", "\n");

    [Fact]
    public void DefaultDeviceName_PerPlatform()
    {
        Assert.Equal("EasyTier_With_Extension", NetworkConfigToml.GetDefaultDeviceName(HostOs.Windows));
        Assert.Equal(NetworkConfigToml.TunDeviceName, NetworkConfigToml.GetDefaultDeviceName(HostOs.Windows));
        Assert.Equal("easytier_ext", NetworkConfigToml.GetDefaultDeviceName(HostOs.Linux));
        Assert.Null(NetworkConfigToml.GetDefaultDeviceName(HostOs.MacOS));
    }

    [Fact]
    public void EnsureDefaults_WritesPlatformDefault_OnlyWhenMissing()
    {
        const string bare = "[flags]\nmtu = 1300\n";
        Assert.Contains("dev_name = \"EasyTier_With_Extension\"", NetworkConfigToml.EnsureDefaults(bare, HostOs.Windows));
        Assert.Contains("dev_name = \"easytier_ext\"", NetworkConfigToml.EnsureDefaults(bare, HostOs.Linux));

        var mac = NetworkConfigToml.EnsureDefaults(bare, HostOs.MacOS);
        Assert.DoesNotContain("dev_name", mac);
        Assert.Contains("use_smoltcp = true", mac);

        // 已写明的名称在各平台都保留（macOS 只在运行时删除）
        foreach (var os in new[] { HostOs.Windows, HostOs.Linux, HostOs.MacOS })
        {
            Assert.Contains("dev_name = \"my_tun\" # 行尾注释", NetworkConfigToml.EnsureDefaults(Commented, os));
        }
    }

    [Fact]
    public void EnsureGenerated_NewProfile_UsesPlatformDefault()
    {
        var linux = new NetworkProfile();
        NetworkConfigToml.EnsureGenerated(linux, HostOs.Linux);
        Assert.Equal("easytier_ext", NetworkConfigToml.GetConfiguredDeviceName(linux.ConfigToml));
        Assert.False(NetworkConfigToml.EnsureGenerated(linux, HostOs.Linux));

        var mac = new NetworkProfile();
        NetworkConfigToml.EnsureGenerated(mac, HostOs.MacOS);
        Assert.Null(NetworkConfigToml.GetConfiguredDeviceName(mac.ConfigToml));
        Assert.Contains("[flags]\nbind_device = true\nuse_smoltcp = true\nenable_udp_broadcast_relay = true", mac.ConfigToml);
        Assert.False(NetworkConfigToml.EnsureGenerated(mac, HostOs.MacOS));
    }

    [Fact]
    public void Windows_ResolveRuntimeDeviceName_MatchesLegacyBehavior()
    {
        var p = new NetworkProfile();
        NetworkConfigToml.EnsureGenerated(p, HostOs.Windows);
        Assert.Equal("EasyTier_With_Extension", NetworkConfigToml.ResolveRuntimeDeviceName(p.ConfigToml, [], HostOs.Windows));
        Assert.Equal("EasyTier_With_Extension_2",
            NetworkConfigToml.ResolveRuntimeDeviceName(p.ConfigToml, ["EasyTier_With_Extension"], HostOs.Windows));
        // 未写明时同样回退到固定名
        Assert.Equal("EasyTier_With_Extension", NetworkConfigToml.ResolveRuntimeDeviceName("[flags]\n", [], HostOs.Windows));
        Assert.Equal("my_tun_2", NetworkConfigToml.ResolveRuntimeDeviceName(Commented, ["MY_TUN"], HostOs.Windows));
    }

    [Fact]
    public void Linux_ResolveRuntimeDeviceName_DefaultsAndSuffixes_StayWithin15Bytes()
    {
        const string none = "[flags]\nmtu = 1300\n";
        Assert.Equal("easytier_ext", NetworkConfigToml.ResolveRuntimeDeviceName(none, [], HostOs.Linux));
        Assert.Equal("easytier_ext_2", NetworkConfigToml.ResolveRuntimeDeviceName(none, ["easytier_ext"], HostOs.Linux));

        // 依次启动 120 个网络：名称各不相同、都不超过 15 字节；序号变长时截断主体（_10 刚好 15 字节，_100 把主体截到 11 字节）
        var used = new List<string>();
        for (int i = 0; i < 120; i++)
        {
            var name = NetworkConfigToml.ResolveRuntimeDeviceName(none, used, HostOs.Linux)!;
            Assert.True(Encoding.UTF8.GetByteCount(name) <= NetworkConfigToml.LinuxMaxDeviceNameBytes, name);
            Assert.Matches(LinuxDevName, name);
            Assert.DoesNotContain(name, used, StringComparer.OrdinalIgnoreCase);
            used.Add(name);
        }
        Assert.Equal("easytier_ext_9", used[8]);
        Assert.Equal("easytier_ext_10", used[9]);
        Assert.Equal("easytier_ext_99", used[98]);
        Assert.Equal("easytier_ex_100", used[99]);
    }

    [Fact]
    public void Linux_MakeUniqueLinuxDeviceName_TruncatesBodyBeforeSuffix()
    {
        var inUse = new List<string> { "easytier_ext" };
        for (int i = 2; i <= 99; i++)
        {
            inUse.Add(NetworkConfigToml.MakeUniqueLinuxDeviceName("easytier_ext", inUse));
        }
        Assert.Equal("easytier_ext_2", inUse[1]);
        Assert.Equal("easytier_ext_10", inUse[9]);
        Assert.Equal("easytier_ext_99", inUse[^1]);
        Assert.Equal("easytier_ex_100", NetworkConfigToml.MakeUniqueLinuxDeviceName("easytier_ext", inUse));
        Assert.All(inUse, n => Assert.Matches(LinuxDevName, n));
        Assert.Equal(inUse.Count, inUse.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("dev_name = \"EasyTier_With_Extension\"", "easytier_ext")] // Windows 导出的配置
    [InlineData("dev_name = \"tun0\"", "tun0")]
    [InlineData("dev_name = \"my-very-long-interface-name\"", "my-very-long-in")]
    [InlineData("dev_name = \"my tun/0:1\"", "my_tun_0_1")]
    [InlineData("dev_name = \"我的网卡\"", "easytier_ext")]
    [InlineData("dev_name = \"网卡A\"", "__A")]
    [InlineData("dev_name = \"  \"", "easytier_ext")]
    [InlineData("dev_name = \"..\"", "easytier_ext")]
    public void Linux_ResolveRuntimeDeviceName_SanitizesUserNames(string devNameLine, string expected)
    {
        var toml = $"[flags]\n{devNameLine}\n";
        var name = NetworkConfigToml.ResolveRuntimeDeviceName(toml, [], HostOs.Linux);
        Assert.Equal(expected, name);
        Assert.Matches(LinuxDevName, name!);
    }

    [Fact]
    public void Linux_LongUserName_WithConflict_KeepsWithin15Bytes()
    {
        const string toml = "[flags]\ndev_name = \"my-very-long-interface-name\"\n";
        var first = NetworkConfigToml.ResolveRuntimeDeviceName(toml, [], HostOs.Linux)!;
        var second = NetworkConfigToml.ResolveRuntimeDeviceName(toml, [first], HostOs.Linux)!;
        var third = NetworkConfigToml.ResolveRuntimeDeviceName(toml, [first, second], HostOs.Linux)!;
        Assert.Equal("my-very-long-in", first);
        Assert.Equal("my-very-long-_2", second);
        Assert.Equal("my-very-long-_3", third);
        Assert.All(new[] { first, second, third }, n => Assert.Matches(LinuxDevName, n));
    }

    [Fact]
    public void MacOS_ResolveRuntimeDeviceName_IsNull_AndPrepareRemovesDevNameOnly()
    {
        Assert.Null(NetworkConfigToml.ResolveRuntimeDeviceName(Commented, [], HostOs.MacOS));

        var runtime = NetworkConfigToml.PrepareRuntimeToml(Commented, null);
        Assert.DoesNotContain("dev_name", runtime);
        Assert.Equal(N(Commented).Replace("dev_name = \"my_tun\" # 行尾注释\n", string.Empty), runtime);
        Assert.Contains("# 顶部注释", runtime);
        Assert.Contains("# 网卡名", runtime);
        Assert.Contains("network_name = \"net\" # 名称", runtime);
        Assert.Contains("mtu = 1300", runtime);

        // 没有 dev_name 时原样返回
        const string plain = "[flags]\nmtu = 1300\n";
        Assert.Equal(plain, NetworkConfigToml.PrepareRuntimeToml(plain, null));
    }

    [Fact]
    public void PrepareRuntimeToml_SetsDevName_KeepingCommentsAndOtherKeys()
    {
        var set = NetworkConfigToml.PrepareRuntimeToml(Commented, "my_tun_2");
        Assert.Equal(N(Commented).Replace("dev_name = \"my_tun\"", "dev_name = \"my_tun_2\""), set);

        // 已一致时不做任何改动
        Assert.Equal(N(Commented), NetworkConfigToml.PrepareRuntimeToml(Commented, "my_tun"));

        // 没有 [flags] 时补上
        var added = NetworkConfigToml.PrepareRuntimeToml("instance_name = \"x\"\n", "easytier_ext");
        Assert.Equal("easytier_ext", NetworkConfigToml.GetConfiguredDeviceName(added));
        Assert.Contains("instance_name = \"x\"", added);
    }

    [Fact]
    public void RuntimeName_FlowsThroughPrepare_ForEachPlatform()
    {
        var profile = new NetworkProfile();
        NetworkConfigToml.EnsureGenerated(profile, HostOs.Windows);

        foreach (var os in new[] { HostOs.Windows, HostOs.Linux, HostOs.MacOS })
        {
            var dev = NetworkConfigToml.ResolveRuntimeDeviceName(profile.ConfigToml, [], os);
            var runtime = NetworkConfigToml.PrepareRuntimeToml(profile.ConfigToml, dev);
            Assert.Equal(dev, NetworkConfigToml.GetConfiguredDeviceName(runtime));
            Assert.True(NetworkConfigToml.Read(profile.ConfigToml).SameAs(NetworkConfigToml.Read(runtime)));
        }
    }

    [Theory]
    [InlineData("easytier_ext", 15, "easytier_ext")]
    [InlineData("abcdefghijklmnopq", 15, "abcdefghijklmno")]
    [InlineData("ab网卡", 4, "ab")]
    [InlineData("ab网卡", 5, "ab网")]
    [InlineData("a😀b", 4, "a")]
    [InlineData("a😀b", 5, "a😀")]
    public void TruncateUtf8_NeverSplitsCharacters(string input, int maxBytes, string expected)
    {
        Assert.Equal(expected, NetworkConfigToml.TruncateUtf8(input, maxBytes));
    }
}
