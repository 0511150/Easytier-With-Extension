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
    public void ResolvePrimaryAdapter_AutoSelectsOnlyWhenSingle_AndRequiresManualWhenMultiple()
    {
        var singleSet = new List<AdapterInfo>
        {
            new() { Id = "{eth}", InterfaceIndex = 5, Name = "以太网 3", Kind = AdapterKind.Physical, IsUp = true, HasDefaultGateway = true, IsWireless = false },
            new() { Id = "{et1}", InterfaceIndex = 10, Name = "EasyTier_With_Extension", Kind = AdapterKind.EasyTier, IsUp = true }
        };

        // 只有 1 个 EasyTier、1 张物理网卡时自动选中
        Assert.Equal("{et1}", AdapterClassifier.ResolvePrimaryAdapter(singleSet, null)?.Id);
        Assert.Equal("{eth}", AdapterClassifier.ResolvePrimaryPhysicalAdapter(singleSet, null)?.Id);

        var multiSet = new List<AdapterInfo>
        {
            new() { Id = "{wifi}", InterfaceIndex = 6, Name = "WLAN", Kind = AdapterKind.Physical, IsUp = true, HasDefaultGateway = true, IsWireless = true },
            new() { Id = "{eth}", InterfaceIndex = 5, Name = "以太网 3", Kind = AdapterKind.Physical, IsUp = true, HasDefaultGateway = true, IsWireless = false },
            new() { Id = "{et1}", InterfaceIndex = 10, Name = "EasyTier_With_Extension", Kind = AdapterKind.EasyTier, IsUp = true },
            new() { Id = "{et2}", InterfaceIndex = 11, Name = "EasyTier_With_Extension_2", Kind = AdapterKind.EasyTier, IsUp = true }
        };

        // 有 2 个 EasyTier 网络时，未手动选择则不自动选
        Assert.Null(AdapterClassifier.ResolvePrimaryAdapter(multiSet, null));
        // 有 2 张物理网卡时，未手动选择则不自动选
        Assert.Null(AdapterClassifier.ResolvePrimaryPhysicalAdapter(multiSet, null));
        Assert.True(AdapterClassifier.NeedsPhysicalSelection(multiSet, null));

        // 存在 EasyTier 网卡时，即使旧配置指定了物理网卡，也不会把物理网卡绑到联机网络槽位
        Assert.Null(AdapterClassifier.ResolvePrimaryAdapter(multiSet, "{eth}"));

        // 手动选择后正确返回
        Assert.Equal("{et2}", AdapterClassifier.ResolvePrimaryAdapter(multiSet, "{et2}")?.Id);
        Assert.Equal("{wifi}", AdapterClassifier.ResolvePrimaryPhysicalAdapter(multiSet, "{wifi}")?.Id);
    }

    [Fact]
    public void BuildMetricPlan_AppliesFourTierSchedule_AndRaisesUnselectedEasyTier()
    {
        var settings = new OptimizerSettings
        {
            PrimaryMetric = 1,
            PhysicalMetric = 50,
            SecondaryPhysicalMetric = 100,
            OtherMetric = 200
        };
        var et1 = new AdapterInfo { Id = "{et1}", InterfaceIndex = 10, Name = "EasyTier_With_Extension", Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Metric = 5 };
        var et2 = new AdapterInfo { Id = "{et2}", InterfaceIndex = 11, Name = "EasyTier_With_Extension_2", Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Metric = 5 };
        var eth = new AdapterInfo { Id = "{eth}", InterfaceIndex = 5, Name = "以太网 3", Kind = AdapterKind.Physical, IsUp = true, HasDefaultGateway = true, IsWireless = false, Ipv4Metric = 35 };
        var wifi = new AdapterInfo { Id = "{wifi}", InterfaceIndex = 6, Name = "WLAN", Kind = AdapterKind.Physical, IsUp = true, HasDefaultGateway = true, IsWireless = true, Ipv4Metric = 25 };
        var clash = new AdapterInfo { Id = "{clash}", InterfaceIndex = 12, Name = "Mihomo", Description = "Meta Tunnel", Kind = AdapterKind.ConflictVirtual, IsUp = true, Ipv4Metric = 0 };
        var vmware = new AdapterInfo { Id = "{vmnet8}", InterfaceIndex = 13, Name = "VMnet8", Description = "VMware Virtual Ethernet Adapter", Kind = AdapterKind.ConflictVirtual, IsUp = true, Ipv4Metric = 35 };
        var downNic = new AdapterInfo { Id = "{down}", InterfaceIndex = 15, Name = "未连接网卡", Kind = AdapterKind.Physical, IsUp = false, Ipv4Metric = 50 };

        var plan = AdapterClassifier.BuildMetricPlan([et1, et2, eth, wifi, clash, vmware, downNic], et1, eth, settings);

        Assert.Equal(5, plan.Count);
        Assert.Contains(plan, p => p.Adapter.Id == "{et1}" && p.IsPrimary && p.TargetMetric == 1);
        Assert.Contains(plan, p => p.Adapter.Id == "{eth}" && !p.IsPrimary && p.TargetMetric == 50);
        Assert.Contains(plan, p => p.Adapter.Id == "{wifi}" && !p.IsPrimary && p.TargetMetric == 100);
        Assert.Contains(plan, p => p.Adapter.Id == "{et2}" && !p.IsPrimary && p.TargetMetric == 200);
        Assert.Contains(plan, p => p.Adapter.Id == "{vmnet8}" && !p.IsPrimary && p.TargetMetric == 300);
        // 代理 TUN（Mihomo/Clash）绝不能改其跃点，否则代理 TUN 会直接失效
        Assert.DoesNotContain(plan, p => p.Adapter.Id == "{clash}");
        Assert.DoesNotContain(plan, p => p.Adapter.Id == "{down}");
    }

    [Fact]
    public void IsMetricOptimized_RejectsSecondLowMetricEasyTier_AndValidatesFourTiers()
    {
        var settings = new OptimizerSettings();
        var et1 = new AdapterInfo { Id = "{et1}", InterfaceIndex = 10, Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Metric = 1 };
        var et2 = new AdapterInfo { Id = "{et2}", InterfaceIndex = 11, Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Metric = 5 };
        var eth = new AdapterInfo { Id = "{eth}", InterfaceIndex = 5, Kind = AdapterKind.Physical, IsUp = true, IsWireless = false, Ipv4Metric = 50 };
        var wifi = new AdapterInfo { Id = "{wifi}", InterfaceIndex = 6, Kind = AdapterKind.Physical, IsUp = true, IsWireless = true, Ipv4Metric = 100 };

        // 第二条 EasyTier 仍为低跃点 5，必须判定为未优化
        Assert.False(AdapterClassifier.IsMetricOptimized([et1, et2, eth, wifi], et1, eth, settings));

        // 第二条 EasyTier 调高到 200 后，满足四级顺延阶梯
        et2.Ipv4Metric = 200;
        Assert.True(AdapterClassifier.IsMetricOptimized([et1, et2, eth, wifi], et1, eth, settings));

        // 若备用 Wi-Fi 跃点低于或等于首选有线，必须判定为未优化
        wifi.Ipv4Metric = 50;
        Assert.False(AdapterClassifier.IsMetricOptimized([et1, et2, eth, wifi], et1, eth, settings));
    }

    [Fact]
    public void SettingsNormalize_ClampsInvalidValues()
    {
        var settings = new OptimizerSettings
        {
            PrimaryMetric = -5,
            PhysicalMetric = 2,
            SecondaryPhysicalMetric = 5,
            OtherMetric = 3,
            PrimaryAdapterId = "   ",
            PreferredPhysicalAdapterId = "  "
        };
        settings.Normalize();

        Assert.Equal(1, settings.PrimaryMetric);
        Assert.Equal(11, settings.PhysicalMetric);
        Assert.Equal(21, settings.SecondaryPhysicalMetric);
        Assert.Equal(50, settings.OtherMetric);
        Assert.Null(settings.PrimaryAdapterId);
        Assert.Null(settings.PreferredPhysicalAdapterId);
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

        // 标题栏带外置文字左对齐选择器与设置入口，主界面分三个页签（网络总览 / 优化项目 [x/x] / 网卡状态）
        var modern = OptimizerUi.BuildSchema(state, primary, settings, snapshot, ActiveOverlay.None, false, _ => true, true);
        var toolbar = modern.Sections.First(s => s.Id == OptimizerUi.SectionToolbar);
        Assert.Equal("title", toolbar.Layout);
        Assert.DoesNotContain(toolbar.Items, i => i.Key == OptimizerUi.KeyChips);
        Assert.Contains(toolbar.Items, i => i.Key == OptimizerUi.KeyOpenSettings);

        var main = modern.Sections.First(s => s.Id == OptimizerUi.SectionMain);
        Assert.Equal(3, main.Tabs!.Count);
        Assert.Equal(OptimizerUi.TabDashboard, main.Tabs[0].Id);
        Assert.Equal(OptimizerUi.TabHealth, main.Tabs[1].Id);
        Assert.Contains("/", main.Tabs[1].Badge);
        Assert.Equal(OptimizerUi.TabAdapters, main.Tabs[2].Id);
        Assert.Null(main.Tabs[2].Badge);
        Assert.Contains(main.Items, i => i.Key == OptimizerUi.KeyGameCanvas && i.Type == "canvas" && i.Tab == OptimizerUi.TabDashboard);
        Assert.Contains(main.Items, i => i.Key == OptimizerUi.KeyHealthList && i.Type == "item_list" && i.Tab == OptimizerUi.TabHealth);
        Assert.Contains(main.Items, i => i.Key == OptimizerUi.KeyTopologyCanvas && i.Type == "canvas" && i.Tab == OptimizerUi.TabAdapters);
        Assert.Contains(main.Items, i => i.Key == OptimizerUi.KeyAdaptersTable && i.Type == "table" && i.Tab == OptimizerUi.TabAdapters);

        var legacy = OptimizerUi.BuildSchema(state, primary, settings, snapshot, ActiveOverlay.Firewall, false, _ => false, false);
        Assert.Contains(legacy.Sections, s => s.Id == OptimizerUi.SectionFirewall && s.Overlay is null);
        Assert.Contains(legacy.Sections.First(s => s.Id == OptimizerUi.SectionMain).Items, i => i.Type == "table");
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
        var schema = OptimizerUi.BuildSchema(state, wlan, new OptimizerSettings(), new OptimizerSnapshot(), ActiveOverlay.None, false, _ => true, true);

        var toolbar = schema.Sections.First(s => s.Id == OptimizerUi.SectionToolbar);
        var select = toolbar.Items.First(i => i.Key == OptimizerUi.KeyPrimaryAdapter);
        Assert.DoesNotContain(select.Options!, o => o.Value.GetString() == "{mihomo}");

        var adaptersTable = schema.Sections.First(s => s.Id == OptimizerUi.SectionMain).Items.First(i => i.Key == OptimizerUi.KeyAdaptersTable);
        Assert.Null(adaptersTable.RowActions);
        var wlanRow = adaptersTable.Rows!.First(r => r["row_id"].GetString() == "{wlan2}");
        Assert.Equal("物理网卡 (有线)", wlanRow["kind"].GetString());
    }

    [Fact]
    public void ToolbarDropdowns_UseConciseEasyTierDisplayNameAndPlainPhysicalName()
    {
        var et = new AdapterInfo { Id = "{et1}", InterfaceIndex = 10, Name = "EasyTier_With_Extension", MatchedNetworkName = "游戏联机房", Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Addresses = ["10.10.0.2"], Ipv4Metric = 5 };
        var eth = new AdapterInfo { Id = "{eth}", InterfaceIndex = 5, Name = "以太网 3", Kind = AdapterKind.Physical, IsUp = true, IsWireless = false, Ipv4Addresses = ["192.168.50.108"], Ipv4Metric = 35 };

        var state = new SystemNetworkState { Platform = "windows", Adapters = [et, eth] };
        var schema = OptimizerUi.BuildSchema(state, et, new OptimizerSettings(), new OptimizerSnapshot(), ActiveOverlay.None, false, _ => true, true, eth);

        var toolbar = schema.Sections.First(s => s.Id == OptimizerUi.SectionToolbar);
        var etSelect = toolbar.Items.First(i => i.Key == OptimizerUi.KeyPrimaryAdapter);
        var physSelect = toolbar.Items.First(i => i.Key == OptimizerUi.KeyPrimaryPhysicalAdapter);

        // 下拉选项保持纯名称，前缀文字在外部且整组靠左（Column="left"）
        Assert.Equal("游戏联机房", etSelect.Options![0].Label);
        Assert.Equal("以太网 3", physSelect.Options![0].Label);
        Assert.Equal("left", etSelect.Column);
        Assert.Equal("left", physSelect.Column);
        Assert.Contains(toolbar.Items, i => i.Type == "text" && i.Column == "left" && i.Label == "游戏网络：");
        Assert.Contains(toolbar.Items, i => i.Type == "text" && i.Column == "left" && i.Label == "通过");
        Assert.Contains(toolbar.Items, i => i.Type == "text" && i.Column == "left" && i.Label == "访问");
        Assert.DoesNotContain(toolbar.Items, i => i.Key == OptimizerUi.KeyChips);

        // 未完全优化时显示「一键优化」且未改动时不显示「一键还原」；保留高级设置按钮
        var applyBtn = toolbar.Items.First(i => i.Key == OptimizerUi.KeyApplyAll);
        Assert.NotEqual("left", applyBtn.Column);
        Assert.DoesNotContain(toolbar.Items, i => i.Key == OptimizerUi.KeyRestoreAll);
        Assert.Contains(toolbar.Items, i => i.Key == OptimizerUi.KeyOpenSettings);

        // 只要有 1 项优化快照即显示「一键还原」
        var partialSnap = new OptimizerSnapshot { FirewallIcmpModified = true };
        var partialSchema = OptimizerUi.BuildSchema(state, et, new OptimizerSettings(), partialSnap, ActiveOverlay.None, false, _ => true, true, eth);
        var partialToolbar = partialSchema.Sections.First(s => s.Id == OptimizerUi.SectionToolbar);
        Assert.Contains(partialToolbar.Items, i => i.Key == OptimizerUi.KeyApplyAll);
        Assert.Contains(partialToolbar.Items, i => i.Key == OptimizerUi.KeyRestoreAll);
    }

    [Fact]
    public void HealthChecks_MergeSmbBlockIntoPrivateProfile_AndKeepOneClickLowLatencyStack()
    {
        var et = new AdapterInfo
        {
            Id = "{et1}",
            InterfaceIndex = 10,
            Name = "EasyTier_With_Extension",
            MatchedNetworkName = "游戏联机房",
            Kind = AdapterKind.EasyTier,
            IsUp = true,
            Ipv4Metric = 1,
            NetworkCategory = "Private" // 模拟主程序“信任网络”已将其设为专用网络
        };
        var eth = new AdapterInfo { Id = "{eth}", InterfaceIndex = 5, Name = "以太网 3", Kind = AdapterKind.Physical, IsUp = true, Ipv4Metric = 50 };
        var state = new SystemNetworkState
        {
            Platform = "windows",
            Adapters = [et, eth],
            SmbBlockSupported = true,
            SmbBlockedOnEasyTier = false,
            NetworkThrottlingDisabled = false
        };

        var checks = AdapterClassifier.BuildHealthChecks(state, et, new OptimizerSettings(), eth);

        // 不单独设 smb_block 开关项
        Assert.DoesNotContain(checks, c => c.Id == "smb_block");

        // 即使主程序已设为 Private，未拦截共享时“专用网络与共享隔离”仍提示并给出一键拦截按钮
        var priv = Assert.Single(checks, c => c.Id == "private_profile");
        Assert.Equal("warning", priv.Tone);
        Assert.Equal("apply_private", priv.ActionId);
        Assert.Equal("拦截共享", priv.ActionLabel);

        // 拦截生效后才变为 success 且无待修复按钮
        state.SmbBlockedOnEasyTier = true;
        var checksAfter = AdapterClassifier.BuildHealthChecks(state, et, new OptimizerSettings(), eth);
        var privAfter = Assert.Single(checksAfter, c => c.Id == "private_profile");
        Assert.Equal("success", privAfter.Tone);
        Assert.Null(privAfter.ActionId);

        var stack = Assert.Single(checks, c => c.Id == "stack_tweaks");
        Assert.Equal("一键优化", stack.ActionLabel);
        Assert.Equal("apply_stack", stack.ActionId);
    }

    [Fact]
    public void ConflictCheck_PreservesProxyTunMetricAndCoexistsOnceBroadcastRoutesMatchPrimary()
    {
        var et = new AdapterInfo { Id = "{et1}", InterfaceIndex = 10, Name = "EasyTier_With_Extension", MatchedNetworkName = "游戏联机房", Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Metric = 1 };
        var clash = new AdapterInfo { Id = "{mihomo}", InterfaceIndex = 17, Name = "Mihomo", Description = "Meta Tunnel", Kind = AdapterKind.ConflictVirtual, ConflictReason = "Mihomo / Clash TUN 代理网卡", IsUp = true, Ipv4Metric = 0 };
        var state = new SystemNetworkState
        {
            Platform = "windows",
            Adapters = [et, clash],
            BroadcastRoutes = new BroadcastRouteStatus
            {
                Supported = true,
                BroadcastMatchesPrimary = false,
                MulticastMatchesPrimary = false
            }
        };

        // 即使 Mihomo 跃点为 0，只要不改它且其他网卡符合四级阶梯，IsMetricOptimized 也应通过
        Assert.True(AdapterClassifier.IsMetricOptimized([et, clash], et, null, new OptimizerSettings()));

        var before = Assert.Single(AdapterClassifier.BuildHealthChecks(state, et, new OptimizerSettings()), c => c.Id == "conflicts");
        Assert.Equal("warning", before.Tone);
        Assert.Equal("修复路由", before.ActionLabel);

        state.BroadcastRoutes.BroadcastMatchesPrimary = true;
        state.BroadcastRoutes.MulticastMatchesPrimary = true;

        var after = Assert.Single(AdapterClassifier.BuildHealthChecks(state, et, new OptimizerSettings()), c => c.Id == "conflicts");
        Assert.Equal("success", after.Tone);
        Assert.Equal("已共存", after.StatusText);
    }

    [Fact]
    public void Tabs_PlaceGameDashboardInOverview_HealthStatsWithoutSubInOptimizeTab_AndAdapterTopologyInAdaptersTab()
    {
        var et = new AdapterInfo { Id = "{et1}", InterfaceIndex = 10, Name = "EasyTier_With_Extension", MatchedNetworkName = "MC", Kind = AdapterKind.EasyTier, IsUp = true, Ipv4Addresses = ["10.10.10.10"], Ipv4Metric = 1 };
        var eth = new AdapterInfo { Id = "{eth}", InterfaceIndex = 5, Name = "以太网 3", Kind = AdapterKind.Physical, IsUp = true, Ipv4Addresses = ["192.168.50.108"], Ipv4Metric = 50 };
        var state = new SystemNetworkState { Platform = "windows", Adapters = [et, eth] };

        var networks = new List<HostNetworkStatus>
        {
            new() { NetworkId = "net-mc", NetworkName = "mc-room", DisplayName = "MC", Running = true, Ipv4 = "10.10.10.10/24", Hostname = "MyPC", UptimeSec = 1800 }
        };
        var peers = new List<HostPeerInfo>
        {
            new() { NetworkId = "net-mc", Hostname = "Alex", Ipv4 = "10.10.10.11", RouteType = "p2p", LatencyMs = "14.2", TunnelProto = "udp", LossRate = "0%" },
            new() { NetworkId = "net-mc", Hostname = "Steve", Ipv4 = "10.10.10.12", RouteType = "relay", LatencyMs = "68.5", TunnelProto = "tcp", LossRate = "0.5%" },
            new() { NetworkId = "net-mc", Hostname = "PublicServer_EasyTier", Ipv4 = "", RouteType = "p2p", LatencyMs = "292", TunnelProto = "tcp", LossRate = "0%" },
            new() { NetworkId = "net-mc", Hostname = "PublicServer_CN", Ipv4 = "10.10.10.254", RouteType = "p2p", LatencyMs = "40", TunnelProto = "tcp", LossRate = "0%" }
        };

        var schema = OptimizerUi.BuildSchema(state, et, new OptimizerSettings(), new OptimizerSnapshot(), ActiveOverlay.None, false, _ => true, true, eth, OptimizerUi.TabDashboard, networks, peers);
        var main = schema.Sections.First(s => s.Id == OptimizerUi.SectionMain);

        // 三个页签标题：网络总览 / 优化项目 / 网卡状态
        Assert.Equal(["网络总览", "优化项目", "网卡状态"], main.Tabs!.Select(t => t.Label).ToArray());

        // Tab 1: 游戏网络 Dashboard (stats + canvas)，过滤掉 EasyTier 公网服务器
        var gameCanvas = main.Items.First(i => i.Key == OptimizerUi.KeyGameCanvas);
        Assert.Equal(OptimizerUi.TabDashboard, gameCanvas.Tab);
        var shapeTexts = gameCanvas.Value!.Value.GetProperty("shapes").EnumerateArray()
            .Where(s => s.TryGetProperty("text", out _))
            .Select(s => s.GetProperty("text").GetString() ?? "")
            .ToList();
        Assert.Contains(shapeTexts, t => t.Contains("MyPC"));
        Assert.Contains(shapeTexts, t => t.Contains("Alex"));
        Assert.Contains(shapeTexts, t => t.Contains("Steve"));
        Assert.Contains(shapeTexts, t => t.Contains("中继转发节点"));
        Assert.DoesNotContain(shapeTexts, t => t.Contains("PublicServer"));

        // Tab 2: 优化项目 (无顶部统计卡，直接展示精炼优化列表)
        Assert.DoesNotContain(main.Items, i => i.Key == OptimizerUi.KeyHealthStats);
        Assert.Contains(main.Items, i => i.Key == OptimizerUi.KeyHealthList && i.Tab == OptimizerUi.TabHealth);

        // Tab 3: 网卡状态 (本机网卡拓扑图 + adapters_table)
        var adapterCanvas = main.Items.First(i => i.Key == OptimizerUi.KeyTopologyCanvas);
        Assert.Equal(OptimizerUi.TabAdapters, adapterCanvas.Tab);

        // 无其他玩家时仅显示本机卡片，不绘制假房间节点
        var soloCanvas = GameDashboardBuilder.BuildCanvas(networks[0], [], et, eth);
        var soloShapes = (List<object>)soloCanvas["shapes"]!;
        Assert.Contains(soloShapes, s => s is Dictionary<string, object?> d && d.TryGetValue("id", out var id) && (string?)id == "node_self");
        Assert.DoesNotContain(soloShapes, s => s is Dictionary<string, object?> d && d.TryGetValue("id", out var id) && (string?)id == "room_ready");
    }
}
