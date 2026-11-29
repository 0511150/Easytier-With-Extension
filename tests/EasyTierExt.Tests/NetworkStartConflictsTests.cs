using EasyTierExt.HostCore.Configuration;
using Xunit;
using Running = EasyTierExt.HostCore.Configuration.NetworkStartConflicts.RunningNetwork;

namespace EasyTierExt.Tests;

public class NetworkStartConflictsTests
{
    private static string Toml(string? ipv4 = null, bool dhcp = false, params string[] listeners) =>
        (ipv4 is null ? "" : $"ipv4 = \"{ipv4}\"\n") +
        $"dhcp = {(dhcp ? "true" : "false")}\n" +
        $"listeners = [{string.Join(", ", listeners.Select(l => $"\"{l}\""))}]\n" +
        "[network_identity]\nnetwork_name = \"n\"\n";

    [Fact]
    public void SameStaticIp_IsConflict()
    {
        // 用户实际遇到的情形：两个网络都填 10.10.10.100（/32）
        var conflicts = NetworkStartConflicts.Find(Toml("10.10.10.100/32"), [new Running("MC", Toml("10.10.10.100"))]);
        var c = Assert.Single(conflicts);
        Assert.Contains("10.10.10.100", c);
        Assert.Contains("“MC”", c);
    }

    [Fact]
    public void SameIpWithDifferentMask_IsConflict()
    {
        Assert.Single(NetworkStartConflicts.Find(Toml("10.10.10.100/24"), [new Running("MC", Toml("10.10.10.100/32"))]));
    }

    [Fact]
    public void DifferentHostAddresses_NoConflict()
    {
        // 都是 /32：没有网段路由，地址不同即可
        Assert.Empty(NetworkStartConflicts.Find(Toml("10.10.10.101"), [new Running("MC", Toml("10.10.10.100"))]));
        Assert.Empty(NetworkStartConflicts.Find(Toml("10.10.20.1/24"), [new Running("MC", Toml("10.10.10.1/24"))]));
        Assert.Empty(NetworkStartConflicts.Find(Toml("10.10.10.1/24"), [new Running("MC", Toml("10.10.10.2/32"))]));
    }

    [Fact]
    public void OverlappingSubnets_IsConflict()
    {
        var c = Assert.Single(NetworkStartConflicts.Find(Toml("10.10.10.1/24"), [new Running("MC", Toml("10.10.0.5/16"))]));
        Assert.Contains("重叠", c);
    }

    [Fact]
    public void DhcpRunningNetwork_UsesAssignedAddress()
    {
        Assert.Single(NetworkStartConflicts.Find(Toml("10.126.126.1"), [new Running("MC", Toml(dhcp: true), "10.126.126.1/24")]));
        // 还没分到地址
        Assert.Empty(NetworkStartConflicts.Find(Toml("10.126.126.1"), [new Running("MC", Toml(dhcp: true))]));
        // 新网络是 DHCP：启动前不知道地址，不判断
        Assert.Empty(NetworkStartConflicts.Find(Toml(dhcp: true), [new Running("MC", Toml("10.126.126.1"))]));
    }

    [Fact]
    public void SameListenerPort_IsConflict()
    {
        var running = new Running("MC", Toml("10.10.10.1", false, "tcp://0.0.0.0:11010", "udp://0.0.0.0:11010"));
        var c = Assert.Single(NetworkStartConflicts.Find(Toml("10.10.20.1", false, "tcp://0.0.0.0:11010"), [running]));
        Assert.Contains("11010", c);
        // ws 也占用 TCP 端口
        Assert.Single(NetworkStartConflicts.Find(Toml("10.10.20.1", false, "ws://0.0.0.0:11010/"), [running]));
        // 不同端口、或两边绑定不同的具体地址：不冲突
        Assert.Empty(NetworkStartConflicts.Find(Toml("10.10.20.1", false, "tcp://0.0.0.0:11011"), [running]));
        Assert.Empty(NetworkStartConflicts.Find(Toml("10.10.20.1", false, "tcp://192.168.1.2:12000"),
            [new Running("MC", Toml("10.10.10.1", false, "tcp://192.168.1.3:12000"))]));
    }

    [Fact]
    public void ExceptionMessage_ListsEveryConflict()
    {
        var ex = new NetworkStartConflictException("Terraria", ["第一条", "第二条"]);
        Assert.Equal("网络“Terraria”没有启动：\n• 第一条\n• 第二条", ex.Message);
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
    }
}
