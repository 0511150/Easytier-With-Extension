using EasyTierExt.Contracts.Models;
using LanOptimizer;
using LanOptimizer.Engine;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class LanOptimizerTests
{
    [Fact]
    public void ClassifyAll_IdentifiesEasyTier_Physical_AndConflictAdapters()
    {
        var hostNetworks = new List<HostNetworkStatus>
        {
            new() { NetworkId = "n1", NetworkName = "game-lan", DisplayName = "游戏联机", Running = true, Ipv4 = "10.126.126.1/24" }
        };

        var adapters = new List<AdapterInfo>
        {
            new() { Id = "{et}", InterfaceIndex = 10, Name = "et_game", Description = "Wintun Userspace Tunnel", Ipv4Addresses = ["10.126.126.1"], IsUp = true },
            new() { Id = "{clash}", InterfaceIndex = 11, Name = "Meta", Description = "Mihomo Wintun Tunnel", Ipv4Addresses = ["198.18.0.1"], IsUp = true },
            new() { Id = "{vmware}", InterfaceIndex = 12, Name = "VMnet8", Description = "VMware Virtual Ethernet Adapter", Ipv4Addresses = ["192.168.152.1"], IsUp = true },
            new() { Id = "{eth}", InterfaceIndex = 5, Name = "以太网", Description = "Realtek PCIe GbE Family Controller", Ipv4Addresses = ["192.168.1.20"], IsUp = true }
        };

        AdapterClassifier.ClassifyAll(adapters, hostNetworks);

        Assert.Equal(AdapterKind.EasyTier, adapters[0].Kind);
        Assert.Equal("游戏联机", adapters[0].MatchedNetworkName);

        Assert.Equal(AdapterKind.ConflictVirtual, adapters[1].Kind);
        Assert.NotNull(adapters[1].ConflictReason);

        Assert.Equal(AdapterKind.ConflictVirtual, adapters[2].Kind);
        Assert.Contains("VMware", adapters[2].ConflictReason!);

        Assert.Equal(AdapterKind.Physical, adapters[3].Kind);
        Assert.Null(adapters[3].ConflictReason);
    }

    [Fact]
    public void ResolvePrimaryAdapter_PrefersManualSelection_ThenOnlineEasyTier()
    {
        var adapters = new List<AdapterInfo>
        {
            new() { Id = "{eth}", InterfaceIndex = 5, Name = "以太网", Kind = AdapterKind.Physical, IsUp = true },
            new() { Id = "{et}", InterfaceIndex = 10, Name = "et_game", Kind = AdapterKind.EasyTier, IsUp = true }
        };

        var auto = AdapterClassifier.ResolvePrimaryAdapter(adapters, null);
        Assert.Equal("{et}", auto?.Id);

        var manual = AdapterClassifier.ResolvePrimaryAdapter(adapters, "{eth}");
        Assert.Equal("{eth}", manual?.Id);
    }

    [Fact]
    public void BuildMetricPlan_LowersPrimary_RaisesOthers_AndGivesConflictExtraMetric()
    {
        var settings = new OptimizerSettings { PrimaryMetric = 1, OtherMetric = 200 };
        var primary = new AdapterInfo { Id = "{et}", InterfaceIndex = 10, Name = "et_game", Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Metric = 35 };
        var eth = new AdapterInfo { Id = "{eth}", InterfaceIndex = 5, Name = "以太网", Kind = AdapterKind.Physical, IsUp = true, Ipv4Metric = 25 };
        var clash = new AdapterInfo { Id = "{clash}", InterfaceIndex = 11, Name = "Meta", Kind = AdapterKind.ConflictVirtual, IsUp = true, Ipv4Metric = 5 };
        var downNic = new AdapterInfo { Id = "{down}", InterfaceIndex = 15, Name = "未连接网卡", Kind = AdapterKind.Physical, IsUp = false, Ipv4Metric = 50 };

        var plan = AdapterClassifier.BuildMetricPlan([primary, eth, clash, downNic], primary, settings);

        Assert.Equal(3, plan.Count);
        Assert.Contains(plan, p => p.Adapter.Id == "{et}" && p.IsPrimary && p.TargetMetric == 1);
        Assert.Contains(plan, p => p.Adapter.Id == "{eth}" && !p.IsPrimary && p.TargetMetric == 200);
        Assert.Contains(plan, p => p.Adapter.Id == "{clash}" && !p.IsPrimary && p.TargetMetric == 300);
        Assert.DoesNotContain(plan, p => p.Adapter.Id == "{down}");
    }

    [Fact]
    public void IsMetricOptimized_ReturnsTrueOnlyWhenPrimaryIsStrictlyLowest()
    {
        var settings = new OptimizerSettings { PrimaryMetric = 1, OtherMetric = 200 };
        var primary = new AdapterInfo { Id = "{et}", InterfaceIndex = 10, Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Metric = 1 };
        var eth = new AdapterInfo { Id = "{eth}", InterfaceIndex = 5, Kind = AdapterKind.Physical, IsUp = true, Ipv4Metric = 200 };

        Assert.True(AdapterClassifier.IsMetricOptimized([primary, eth], primary, settings));

        eth.Ipv4Metric = 1;
        Assert.False(AdapterClassifier.IsMetricOptimized([primary, eth], primary, settings));
    }

    [Fact]
    public void SettingsNormalize_ClampsInvalidValues()
    {
        var settings = new OptimizerSettings
        {
            PrimaryMetric = -5,
            OtherMetric = 3,
            PrimaryAdapterId = "   "
        };
        settings.Normalize();

        Assert.Equal(1, settings.PrimaryMetric);
        Assert.Equal(11, settings.OtherMetric);
        Assert.Null(settings.PrimaryAdapterId);
    }

    [Fact]
    public void ParseInspectJson_ParsesWindowsProbePayload()
    {
        const string json = """
        {
          "is_elevated": true,
          "ip_interfaces": [
            { "interface_index": 10, "address_family": "IPv4", "interface_metric": 1, "automatic_metric": "Disabled" }
          ],
          "profiles": [
            { "interface_index": 10, "network_category": "Private" }
          ],
          "services": [
            { "name": "FDResPub", "display_name": "Function Discovery Resource Publication", "status": "Running", "start_type": "Manual" }
          ],
          "discovery_firewall_enabled": true,
          "icmp_firewall_enabled": true,
          "broadcast_interface_index": 10,
          "multicast_interface_index": 10,
          "game_rules": [
            { "name": "EasyTier-LanOptimizer-Game-ABCDEF1234-In", "display_name": "EasyTier 联机放行 - javaw (入站)", "program": "C:\\Java\\javaw.exe", "enabled": true }
          ],
          "nagle_disabled_guids": ["{11111111-1111-1111-1111-111111111111}"],
          "throttling_value": 4294967295
        }
        """;

        var dto = WindowsNetworkBackend.ParseInspectJson(json);

        Assert.True(dto.IsElevated);
        Assert.Single(dto.IpInterfaces!);
        Assert.Equal(1, dto.IpInterfaces![0].InterfaceMetric);
        Assert.Equal("Private", dto.Profiles![0].NetworkCategory);
        Assert.True(dto.DiscoveryFirewallEnabled);
        Assert.True(dto.IcmpFirewallEnabled);
        Assert.Equal(10, dto.BroadcastInterfaceIndex);
        Assert.Equal(4294967295L, dto.ThrottlingValue);
    }

    [Fact]
    public void BuildSchema_SupportsModernAndLegacyHostsAndOverlays()
    {
        var primary = new AdapterInfo
        {
            Id = "{et}",
            InterfaceIndex = 10,
            Name = "et_game",
            Kind = AdapterKind.EasyTier,
            IsUp = true,
            Ipv4Addresses = ["10.126.126.1"],
            Ipv4Metric = 1,
            Ipv4AutomaticMetric = false,
            NetworkCategory = "Private"
        };
        var state = new SystemNetworkState
        {
            Platform = "windows",
            IsElevated = true,
            Adapters = [primary],
            Discovery = new DiscoveryStatus
            {
                Supported = true,
                Services = [new DiscoveryServiceInfo { Name = "FDResPub", Running = true }],
                NetworkDiscoveryFirewallEnabled = true,
                IcmpFirewallEnabled = true
            },
            BroadcastRoutes = new BroadcastRouteStatus
            {
                Supported = true,
                BroadcastInterfaceIndex = 10,
                MulticastInterfaceIndex = 10,
                BroadcastMatchesPrimary = true,
                MulticastMatchesPrimary = true,
                Summary = "广播 → et_game"
            }
        };
        var settings = new OptimizerSettings();
        var snapshot = new OptimizerSnapshot();

        var modern = OptimizerUi.BuildSchema(state, primary, [], settings, snapshot, ActiveOverlay.Settings, false, _ => true, true);
        Assert.Contains(modern.Sections, s => s.Id == OptimizerUi.SectionSettings && s.Overlay == OptimizerUi.KeyOpenSettings);
        Assert.Contains(modern.Sections, s => s.Id == OptimizerUi.SectionHealth && s.Items[0].Type == "item_list");

        var legacy = OptimizerUi.BuildSchema(state, primary, [], settings, snapshot, ActiveOverlay.Firewall, false, _ => false, false);
        Assert.Contains(legacy.Sections, s => s.Id == OptimizerUi.SectionFirewall && s.Overlay is null);
        Assert.Contains(legacy.Sections, s => s.Id == OptimizerUi.SectionHealth && s.Items[0].Type == "table");
    }

    [Fact]
    public void FilterEffectiveAdapters_DropsSystemFilterMiniportHiddenAndInactiveAdapters()
    {
        var adapters = new List<AdapterInfo>
        {
            new() { Id = "{et}", InterfaceIndex = 11, Name = "EasyTier_With_Extension", Description = "EasyTier_With_Extension Tunnel", Kind = AdapterKind.EasyTier, Ipv4Addresses = ["10.126.126.1"], IsUp = true },
            new() { Id = "{wlan2}", InterfaceIndex = 7, Name = "WLAN 2", Description = "Intel(R) Wi-Fi 7 BE201 320MHz", Kind = AdapterKind.Physical, Ipv4Addresses = ["192.168.1.20"], IsUp = true },
            new() { Id = "{mihomo}", InterfaceIndex = 17, Name = "Mihomo", Description = "Meta Tunnel", Kind = AdapterKind.ConflictVirtual, Ipv4Addresses = ["198.18.0.1"], IsUp = true },
            new() { Id = "{lc6}", InterfaceIndex = 19, Name = "本地连接* 6", Description = "WAN Miniport (IP)", Kind = AdapterKind.OtherVirtual, IsUp = true },
            new() { Id = "{lc6-qos}", InterfaceIndex = 0, Name = "本地连接* 6-QoS Packet Scheduler-0000", Description = "WAN Miniport (IP)-QoS Packet Scheduler-0000", Kind = AdapterKind.OtherVirtual, IsUp = true },
            new() { Id = "{lc6-wfp}", InterfaceIndex = 0, Name = "本地连接* 6-WFP Native MAC Layer LightWeight Filter-0000", Description = "WFP Native MAC Layer LightWeight Filter", Kind = AdapterKind.OtherVirtual, IsUp = true },
            new() { Id = "{eth3-qos}", InterfaceIndex = 0, Name = "以太网 3-QoS Packet Scheduler-0000", Description = "Realtek PCIe-QoS Packet Scheduler-0000", Kind = AdapterKind.Physical, IsUp = true },
            new() { Id = "{eth3-wfp}", InterfaceIndex = 0, Name = "以太网 3-WFP 802.3 MAC Layer LightWeight Filter-0000", Description = "Realtek PCIe-WFP 802.3 MAC Layer LightWeight Filter-0000", Kind = AdapterKind.Physical, IsUp = true },
            new() { Id = "{lc7}", InterfaceIndex = 21, Name = "本地连接* 7", Description = "WAN Miniport (IPv6)", Kind = AdapterKind.OtherVirtual, IsUp = true },
            new() { Id = "{wlan3}", InterfaceIndex = 10, Name = "WLAN 3", Description = "Intel(R) Wi-Fi 7 BE201 320MHz #2", Kind = AdapterKind.Physical, IsUp = false },
            new() { Id = "{bt}", InterfaceIndex = 4, Name = "蓝牙网络连接", Description = "Bluetooth Device (Personal Area Network)", Kind = AdapterKind.OtherVirtual, IsUp = false }
        };

        var probe = new WindowsNetworkBackend.WindowsProbeDto
        {
            VisibleAdapterIndices = [17, 11, 7, 4],
            IpInterfaces =
            [
                new() { InterfaceIndex = 17, AddressFamily = "IPv4", InterfaceMetric = 0, AutomaticMetric = "Disabled" },
                new() { InterfaceIndex = 11, AddressFamily = "IPv4", InterfaceMetric = 5, AutomaticMetric = "Enabled" },
                new() { InterfaceIndex = 7, AddressFamily = "IPv4", InterfaceMetric = 30, AutomaticMetric = "Enabled" },
                new() { InterfaceIndex = 4, AddressFamily = "IPv4", InterfaceMetric = 65, AutomaticMetric = "Enabled" },
                new() { InterfaceIndex = 10, AddressFamily = "IPv4", InterfaceMetric = 25, AutomaticMetric = "Enabled" }
            ]
        };

        var filtered = WindowsNetworkBackend.FilterEffectiveAdapters(adapters, probe, null);

        Assert.Equal(3, filtered.Count);
        Assert.Contains(filtered, a => a.Id == "{et}");
        Assert.Contains(filtered, a => a.Id == "{wlan2}");
        Assert.Contains(filtered, a => a.Id == "{mihomo}");
    }

    [Fact]
    public void ProxyTunAdapters_AreBlacklistedFromPrimarySelectionAndUiPicker()
    {
        var clash = new AdapterInfo { Id = "{mihomo}", InterfaceIndex = 17, Name = "Mihomo", Description = "Meta Tunnel", Kind = AdapterKind.ConflictVirtual, IsUp = true, Ipv4Addresses = ["198.18.0.1"] };
        var wlan = new AdapterInfo { Id = "{wlan2}", InterfaceIndex = 7, Name = "WLAN 2", Description = "Intel Wi-Fi", Kind = AdapterKind.Physical, IsUp = true, Ipv4Addresses = ["192.168.1.20"] };

        Assert.True(AdapterClassifier.IsPrimaryBlacklisted(clash));
        Assert.False(AdapterClassifier.IsPrimaryBlacklisted(wlan));

        // 即使手动指定 Mihomo，也不允许选为主网卡
        var resolved = AdapterClassifier.ResolvePrimaryAdapter([clash, wlan], "{mihomo}");
        Assert.Equal("{wlan2}", resolved?.Id);

        // 仅剩黑名单网卡时返回 null，不误选 Clash
        Assert.Null(AdapterClassifier.ResolvePrimaryAdapter([clash], null));

        var state = new SystemNetworkState { Platform = "windows", Adapters = [wlan, clash] };
        var schema = OptimizerUi.BuildSchema(state, wlan, [], new OptimizerSettings(), new OptimizerSnapshot(), ActiveOverlay.None, false, _ => true, true);

        var toolbar = schema.Sections.First(s => s.Id == OptimizerUi.SectionToolbar);
        var select = toolbar.Items.First(i => i.Key == OptimizerUi.KeyPrimaryAdapter);
        Assert.DoesNotContain(select.Options!, o => o.Value.GetString() == "{mihomo}");

        var adaptersTable = schema.Sections.First(s => s.Id == OptimizerUi.SectionAdapters).Items[0];
        var mihomoRow = adaptersTable.Rows!.First(r => r["row_id"].GetString() == "{mihomo}");
        Assert.Equal("false", mihomoRow["can_select"].GetString());
    }
}
