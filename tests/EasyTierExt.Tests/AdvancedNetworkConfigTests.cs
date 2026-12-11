using System.Diagnostics;
using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

public class AdvancedNetworkConfigTests
{
    private const string Base = """
        instance_name = "n1"
        hostname = "OSAKASTAR"
        dhcp = true
        listeners = []

        # 用户注释
        [network_identity]
        network_name = "Minecraft"
        network_secret = "Minecraft"

        [[peer]]
        uri = "wss://lan.05s.us:443"

        [flags]
        use_smoltcp = true
        enable_quic_proxy = true
        """;

    private static AdvancedFlag Flag(string key) => AdvancedNetworkConfig.Flags.Single(f => f.Key == key);

    [Fact]
    public void Flags_ReadDefaults_WriteExplicit_KeepOtherContent()
    {
        Assert.False(AdvancedNetworkConfig.GetFlag(Base, Flag("latency_first")));
        Assert.True(AdvancedNetworkConfig.GetFlag(Base, Flag("multi_thread")));       // 核心默认开启
        Assert.False(AdvancedNetworkConfig.GetFlag(Base, Flag("enable_encryption"))); // “禁用加密”默认不勾

        var t = AdvancedNetworkConfig.SetFlag(Base, Flag("latency_first"), true);
        t = AdvancedNetworkConfig.SetFlag(t, Flag("enable_encryption"), true);         // 勾“禁用加密” → enable_encryption = false
        t = AdvancedNetworkConfig.SetFlag(t, Flag("ipv6_public_addr_auto"), true);     // 顶层键
        Assert.Contains("latency_first = true", t);
        Assert.Contains("enable_encryption = false", t);
        Assert.Contains("ipv6_public_addr_auto = true", t.Split("[network_identity]")[0]);
        Assert.Contains("# 用户注释", t);
        Assert.Equal("Minecraft", NetworkConfigToml.Read(t).NetworkName);
        Assert.True(AdvancedNetworkConfig.GetFlag(t, Flag("enable_encryption")));

        // 普通设置已有的项不重复出现（含协议与 FEC 开关）
        Assert.DoesNotContain(AdvancedNetworkConfig.Flags, f => f.Key is "enable_kcp_proxy" or "enable_quic_proxy" or "use_smoltcp" or "bind_device"
            or "enable_udp_fec" or "enable_udp_fec_kcp" or "enable_udp_fec_quic");

        // EasyTier 2.7.1 新增高级开关可正常读写
        t = AdvancedNetworkConfig.SetFlag(t, Flag("disable_relay_data"), true);
        t = AdvancedNetworkConfig.SetFlag(t, Flag("prefer_peer_relay"), true);
        Assert.Contains("disable_relay_data = true", t);
        Assert.Contains("prefer_peer_relay = true", t);
        Assert.True(AdvancedNetworkConfig.GetFlag(t, Flag("disable_relay_data")));
        Assert.True(AdvancedNetworkConfig.GetFlag(t, Flag("prefer_peer_relay")));
    }

    [Fact]
    public void ListsNumbersAndOptionalFeatures_RoundTrip()
    {
        var t = AdvancedNetworkConfig.SetList(Base, "listeners", ["tcp://0.0.0.0:11010", "udp://0.0.0.0:11010"], keepEmpty: true);
        Assert.Equal(["tcp://0.0.0.0:11010", "udp://0.0.0.0:11010"], AdvancedNetworkConfig.GetList(t, "listeners"));
        t = AdvancedNetworkConfig.SetList(t, "listeners", [], keepEmpty: true);
        Assert.Contains("listeners = []", t);
        t = AdvancedNetworkConfig.SetList(t, "exit_nodes", ["10.10.10.1"]);
        Assert.Equal(["10.10.10.1"], AdvancedNetworkConfig.GetList(t, "exit_nodes"));
        t = AdvancedNetworkConfig.SetList(t, "exit_nodes", []);
        Assert.DoesNotContain("exit_nodes", t);

        t = AdvancedNetworkConfig.SetNumber(t, "flags", "mtu", "1300")!;
        Assert.Equal("1300", AdvancedNetworkConfig.GetNumber(t, "flags", "mtu"));
        Assert.Null(AdvancedNetworkConfig.SetNumber(t, "flags", "mtu", "abc"));
        t = AdvancedNetworkConfig.SetRecvLimitMbps(t, "8")!;
        Assert.Contains("instance_recv_bps_limit = 1000000", t);
        Assert.Equal("8", AdvancedNetworkConfig.GetRecvLimitMbps(t));

        t = AdvancedNetworkConfig.SetProxyNetworks(t, ["192.168.1.0/24", "10.0.0.0/24->172.16.0.0/24"]);
        Assert.Equal(["192.168.1.0/24", "10.0.0.0/24->172.16.0.0/24"], AdvancedNetworkConfig.GetProxyNetworks(t));
        Assert.Contains("mapped_cidr = \"172.16.0.0/24\"", t);

        t = AdvancedNetworkConfig.SetVpnPortal(t, (AdvancedNetworkConfig.DefaultVpnPortalCidr, AdvancedNetworkConfig.DefaultVpnPortalListen));
        Assert.Equal((string.Empty, AdvancedNetworkConfig.DefaultVpnPortalListen), AdvancedNetworkConfig.GetVpnPortal(t));
        Assert.DoesNotContain("client_cidr", t);
        Assert.Contains("enabled = true", t);
        t = AdvancedNetworkConfig.SetSocks5Port(t, 1081);
        Assert.Equal(1081, AdvancedNetworkConfig.GetSocks5Port(t));

        t = AdvancedNetworkConfig.SetPortForwards(t, [new("udp", "0.0.0.0:12345", "10.126.126.1:23456"), new("tcp", "", "x")]);
        Assert.Equal([new PortForwardEntry("udp", "0.0.0.0:12345", "10.126.126.1:23456")], AdvancedNetworkConfig.GetPortForwards(t));

        // 关掉可选项：对应的表 / 键删除
        t = AdvancedNetworkConfig.SetVpnPortal(t, null);
        t = AdvancedNetworkConfig.SetSocks5Port(t, null);
        t = AdvancedNetworkConfig.SetProxyNetworks(t, []);
        t = AdvancedNetworkConfig.SetPortForwards(t, []);
        Assert.Null(AdvancedNetworkConfig.GetVpnPortal(t));
        Assert.Null(AdvancedNetworkConfig.GetSocks5Port(t));
        Assert.DoesNotContain("proxy_network", t);
        Assert.DoesNotContain("port_forward", t);
        Assert.Equal("Minecraft", NetworkConfigToml.Read(t).NetworkSecret);
    }

    [Fact]
    public void AclChains_RoundTrip_KeepGroupsAndUnknownKeys()
    {
        var withGroup = Base + "\n\n[acl.acl_v1.group]\nmembers = [\"g1\"]\n";
        var chains = new List<AclChain>
        {
            new()
            {
                Name = "Inbound", ChainType = AdvancedNetworkConfig.AclInbound, DefaultAction = AdvancedNetworkConfig.AclDrop,
                Rules =
                [
                    new AclRule { Name = "web", Protocol = "TCP", Ports = ["80", "8000-9000"], SourceIps = ["10.10.10.0/24"] },
                    new AclRule { Name = "off", Enabled = false, Action = AdvancedNetworkConfig.AclDrop, Extra = [("rate_limit", "100")] }
                ]
            },
            new() { Name = "Out", ChainType = AdvancedNetworkConfig.AclOutbound }
        };
        var t = AdvancedNetworkConfig.SetAclChains(withGroup, chains);
        var back = AdvancedNetworkConfig.GetAclChains(t);
        Assert.Equal(2, back.Count);
        Assert.Equal(AdvancedNetworkConfig.AclDrop, back[0].DefaultAction);
        Assert.Equal(["80", "8000-9000"], back[0].Rules[0].Ports);
        Assert.Equal(["10.10.10.0/24"], back[0].Rules[0].SourceIps);
        Assert.False(back[0].Rules[1].Enabled);
        Assert.Contains(("rate_limit", "100"), back[0].Rules[1].Extra);
        Assert.Empty(back[1].Rules);
        Assert.Contains("[acl.acl_v1.group]", t);
        Assert.Contains("TCP · 10.10.10.0/24 → 任意:80,8000-9000", AdvancedNetworkConfig.DescribeMatch(back[0].Rules[0]));

        // 再写一次结果不变（没有重复的表）
        Assert.Equal(t, AdvancedNetworkConfig.SetAclChains(t, back));
        Assert.Empty(AdvancedNetworkConfig.GetAclChains(AdvancedNetworkConfig.SetAclChains(t, [])));

        // 分组（声明分组与节点所属分组）读写，且不影响规则链
        var g = new AclGroupConfig([new("admins", "s1"), new("dev", "s2")], ["admins"]);
        var withGroups = AdvancedNetworkConfig.SetAclGroups(t, g);
        var readBack = AdvancedNetworkConfig.GetAclGroups(withGroups);
        Assert.Equal(g.Declares, readBack.Declares);
        Assert.Equal(g.Members, readBack.Members);
        Assert.Equal(2, AdvancedNetworkConfig.GetAclChains(withGroups).Count);
        var cleared = AdvancedNetworkConfig.SetAclGroups(withGroups, new AclGroupConfig([], []));
        Assert.DoesNotContain("[acl.acl_v1.group]", cleared);
        Assert.DoesNotContain("[[acl.acl_v1.group.declares]]", cleared);
    }

    /// <summary>生成的各项能被真实核心解析（本机有构建好的核心时运行）。</summary>
    [Fact]
    public async Task Generated_IsAcceptedByCore()
    {
        var core = new[] { "dist/win-x64/core/easytier-core.exe", "dist/win-arm64/core/easytier-core.exe" }
            .Select(p => Path.Combine(FindRepoRoot(), p)).FirstOrDefault(File.Exists);
        if (core is null || !OperatingSystem.IsWindows()) return;

        var t = Base;
        foreach (var f in AdvancedNetworkConfig.Flags) t = AdvancedNetworkConfig.SetFlag(t, f, !AdvancedNetworkConfig.GetFlag(t, f));
        t = AdvancedNetworkConfig.SetList(t, "listeners", ["tcp://0.0.0.0:11010"], keepEmpty: true);
        t = AdvancedNetworkConfig.SetList(t, "routes", ["192.168.0.0/16"]);
        t = AdvancedNetworkConfig.SetList(t, "exit_nodes", ["10.10.10.1"]);
        t = AdvancedNetworkConfig.SetList(t, "mapped_listeners", ["tcp://1.2.3.4:11010"]);
        t = AdvancedNetworkConfig.SetNumber(t, "flags", "mtu", "1300")!;
        t = AdvancedNetworkConfig.SetRecvLimitMbps(t, "10")!;
        t = AdvancedNetworkConfig.SetString(t, "flags", "relay_network_whitelist", "net1 net2");
        t = AdvancedNetworkConfig.SetProxyNetworks(t, ["192.168.1.0/24", "10.0.0.0/24->172.16.0.0/24"]);
        t = AdvancedNetworkConfig.SetVpnPortal(t, (AdvancedNetworkConfig.DefaultVpnPortalCidr, AdvancedNetworkConfig.DefaultVpnPortalListen));
        t = AdvancedNetworkConfig.SetSocks5Port(t, 1080);
        t = AdvancedNetworkConfig.SetPortForwards(t, [new("udp", "0.0.0.0:12345", "10.126.126.1:23456")]);
        t = AdvancedNetworkConfig.SetAclChains(t,
        [
            new AclChain
            {
                Name = "Inbound", DefaultAction = AdvancedNetworkConfig.AclDrop,
                Rules = [new AclRule { Name = "web", Protocol = "TCP", Ports = ["80"], SourceIps = ["10.10.10.0/24"], DestinationIps = ["10.10.10.2/32"], SourcePorts = ["1000-2000"] }]
            },
            new AclChain { Name = "Fwd", ChainType = AdvancedNetworkConfig.AclForward, Rules = [new AclRule { Name = "any", Action = AdvancedNetworkConfig.AclDrop }] }
        ]);
        t = AdvancedNetworkConfig.SetAclGroups(t, new AclGroupConfig([new("admins", "secret1")], ["admins"]));

        var file = Path.Combine(Path.GetTempPath(), $"adv_{Guid.NewGuid():N}.toml");
        File.WriteAllText(file, t);
        try
        {
            var psi = new ProcessStartInfo(core) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-c", file, "--disable-env-parsing", "--check-config" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            string err = await p.StandardError.ReadToEndAsync() + await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            Assert.True(p.ExitCode == 0, err + "\n" + t);

            // 类型写错时核心确实会拒绝（说明上面的通过有意义）
            File.WriteAllText(file, AdvancedNetworkConfig.SetPortForwards(Base, [new("udp", "not-an-address", "10.1.1.1:1")]));
            using var bad = Process.Start(psi)!;
            await bad.StandardError.ReadToEndAsync();
            await bad.WaitForExitAsync();
            Assert.NotEqual(0, bad.ExitCode);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Directory.Build.props"))) dir = Path.GetDirectoryName(dir);
        // 本地构建输出在临时目录（见 Directory.Build.props）：可用 EASYTIER_REPO_ROOT 指明仓库位置
        return dir ?? Environment.GetEnvironmentVariable("EASYTIER_REPO_ROOT") ?? string.Empty;
    }
}
