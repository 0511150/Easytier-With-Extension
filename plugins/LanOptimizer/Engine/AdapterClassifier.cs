using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;

namespace LanOptimizer.Engine;

/// <summary>
/// 网卡分类、冲突检测、主网卡选择与跃点计划计算（纯逻辑，便于单元测试）。
/// </summary>
public static class AdapterClassifier
{
    private static readonly (string Keyword, string Reason)[] ProxyTunKeywords =
    [
        ("mihomo", "Mihomo / Clash TUN 代理网卡"),
        ("clash", "Clash TUN 代理网卡"),
        ("meta tunnel", "Clash Meta / Mihomo TUN 代理网卡"),
        ("sing-box", "sing-box TUN 代理网卡"),
        ("v2ray", "V2Ray TUN 代理网卡"),
        ("nekoray", "NekoRay TUN 代理网卡"),
        ("nekobox", "NekoBox TUN 代理网卡"),
        ("flclash", "FlClash TUN 代理网卡"),
        ("metacubex", "MetaCubeX TUN 代理网卡"),
        ("hiddify", "Hiddify TUN 代理网卡"),
        ("karing", "Karing TUN 代理网卡")
    ];

    private static readonly (string Keyword, string Reason)[] ConflictKeywords =
    [
        ..ProxyTunKeywords,
        ("zerotier", "ZeroTier 虚拟局域网网卡"),
        ("tailscale", "Tailscale 虚拟网卡"),
        ("radmin", "Radmin VPN 虚拟网卡"),
        ("hamachi", "Hamachi 虚拟网卡"),
        ("wireguard", "WireGuard VPN 网卡"),
        ("openvpn", "OpenVPN 虚拟网卡"),
        ("tap-windows", "TAP-Windows VPN 网卡"),
        ("vmware", "VMware 虚拟网卡"),
        ("virtualbox", "VirtualBox 虚拟网卡"),
        ("vboxnet", "VirtualBox 虚拟网卡"),
        ("hyper-v", "Hyper-V 虚拟交换机"),
        ("vethernet", "Hyper-V / WSL 虚拟网卡"),
        ("wsl", "WSL 虚拟网卡"),
        ("docker", "Docker 虚拟网桥"),
        ("virbr", "libvirt 虚拟网桥")
    ];

    private static readonly string[] OtherVirtualKeywords =
    [
        "loopback", "teredo", "isatap", "6to4", "miniport", "bluetooth", "virtual", "tunnel", "utun", "tun", "tap"
    ];

    /// <summary>对所有采集到的网卡做分类并匹配 EasyTier 运行中网络。</summary>
    public static void ClassifyAll(IList<AdapterInfo> adapters, IReadOnlyList<HostNetworkStatus> hostNetworks)
    {
        var ipToNetwork = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var net in hostNetworks)
        {
            var ip = HostNetworks.StripPrefix(net.Ipv4);
            if (!string.IsNullOrWhiteSpace(ip))
            {
                var label = string.IsNullOrWhiteSpace(net.DisplayName) ? net.NetworkName : net.DisplayName;
                ipToNetwork[ip] = string.IsNullOrWhiteSpace(label) ? net.NetworkId : label;
            }
        }

        foreach (var adapter in adapters)
        {
            ClassifySingle(adapter, ipToNetwork);
        }
    }

    public static void ClassifySingle(AdapterInfo adapter, IReadOnlyDictionary<string, string> easyTierIpMap)
    {
        foreach (var ip in adapter.Ipv4Addresses)
        {
            if (easyTierIpMap.TryGetValue(ip, out var netName))
            {
                adapter.Kind = AdapterKind.EasyTier;
                adapter.MatchedNetworkName = netName;
                adapter.ConflictReason = null;
                return;
            }
        }

        string combined = $"{adapter.Name} {adapter.Description}".ToLowerInvariant();

        if (combined.Contains("easytier", StringComparison.Ordinal) ||
            adapter.Name.StartsWith("et_", StringComparison.OrdinalIgnoreCase))
        {
            adapter.Kind = AdapterKind.EasyTier;
            adapter.ConflictReason = null;
            return;
        }

        foreach (var (keyword, reason) in ConflictKeywords)
        {
            if (combined.Contains(keyword, StringComparison.Ordinal))
            {
                adapter.Kind = AdapterKind.ConflictVirtual;
                adapter.ConflictReason = reason;
                return;
            }
        }

        // WinTun 网卡若未匹配到 EasyTier IP，通常是 Clash/Mihomo/WireGuard 等其他 TUN 代理
        if (combined.Contains("wintun", StringComparison.Ordinal))
        {
            adapter.Kind = AdapterKind.ConflictVirtual;
            adapter.ConflictReason = "其他 WinTun 虚拟网卡（可能为代理 TUN 或其他 VPN）";
            return;
        }

        foreach (var kw in OtherVirtualKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
            {
                adapter.Kind = AdapterKind.OtherVirtual;
                adapter.ConflictReason = null;
                return;
            }
        }

        adapter.Kind = AdapterKind.Physical;
        adapter.ConflictReason = null;
    }

    /// <summary>判断是否在联机主网卡黑名单中（如 Clash/Mihomo/sing-box/V2Ray 等代理 TUN 网卡，仅用于冲突检测与调高跃点，禁止选为主网卡）。</summary>
    public static bool IsPrimaryBlacklisted(AdapterInfo adapter)
    {
        if (adapter.Kind == AdapterKind.EasyTier)
            return false;

        string combined = $"{adapter.Name} {adapter.Description}".ToLowerInvariant();
        foreach (var (keyword, _) in ProxyTunKeywords)
        {
            if (combined.Contains(keyword, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>选择主网卡：优先用户手动选择，否则优先在线 EasyTier 网卡，再退回首个活动物理网卡（自动跳过代理 TUN 黑名单）。</summary>
    public static AdapterInfo? ResolvePrimaryAdapter(IReadOnlyList<AdapterInfo> adapters, string? preferredAdapterId)
    {
        var eligible = adapters.Where(a => !IsPrimaryBlacklisted(a)).ToList();

        if (!string.IsNullOrWhiteSpace(preferredAdapterId))
        {
            var matched = eligible.FirstOrDefault(a =>
                string.Equals(a.Id, preferredAdapterId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Name, preferredAdapterId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                return matched;
        }

        return eligible.FirstOrDefault(a => a.Kind == AdapterKind.EasyTier && a.IsUp)
            ?? eligible.FirstOrDefault(a => a.Kind == AdapterKind.EasyTier)
            ?? eligible.FirstOrDefault(a => a.Kind == AdapterKind.Physical && a.IsUp)
            ?? eligible.FirstOrDefault(a => a.IsUp)
            ?? eligible.FirstOrDefault();
    }

    /// <summary>生成跃点调整计划：主网卡设为低跃点，其他活动网卡（或冲突虚拟网卡）调高跃点。</summary>
    public static List<MetricAdjustment> BuildMetricPlan(
        IReadOnlyList<AdapterInfo> adapters,
        AdapterInfo primaryAdapter,
        OptimizerSettings settings)
    {
        settings.Normalize();
        var plan = new List<MetricAdjustment>
        {
            new(primaryAdapter, settings.PrimaryMetric, true)
        };

        foreach (var adapter in adapters)
        {
            if (adapter.InterfaceIndex == primaryAdapter.InterfaceIndex &&
                string.Equals(adapter.Id, primaryAdapter.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 只调整已启用或有 IPv4/冲突风险的网卡，跳过完全断开且无跃点意义的虚拟设备
            if (!adapter.IsUp && adapter.Kind != AdapterKind.ConflictVirtual)
                continue;

            int target = adapter.Kind == AdapterKind.ConflictVirtual
                ? Math.Min(9999, settings.OtherMetric + 100)
                : settings.OtherMetric;

            plan.Add(new MetricAdjustment(adapter, target, false));
        }

        return plan;
    }

    /// <summary>检查当前网卡跃点是否已满足“主网卡严格最低且其他网卡已调高”。</summary>
    public static bool IsMetricOptimized(
        IReadOnlyList<AdapterInfo> adapters,
        AdapterInfo? primaryAdapter,
        OptimizerSettings settings)
    {
        if (primaryAdapter?.Ipv4Metric is not int primaryMetric)
            return false;

        if (primaryMetric > settings.PrimaryMetric)
            return false;

        foreach (var other in adapters)
        {
            if (other.InterfaceIndex == primaryAdapter.InterfaceIndex &&
                string.Equals(other.Id, primaryAdapter.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!other.IsUp && other.Kind != AdapterKind.ConflictVirtual)
                continue;

            if (other.Ipv4Metric is int otherMetric && otherMetric <= primaryMetric)
                return false;
        }

        return true;
    }

    /// <summary>构建联机体检项列表。</summary>
    public static List<HealthCheckItem> BuildHealthChecks(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        IReadOnlyList<HostPeerInfo> peers,
        OptimizerSettings settings)
    {
        var items = new List<HealthCheckItem>();

        // 1. 网卡跃点优先级
        if (primaryAdapter is null)
        {
            items.Add(new HealthCheckItem(
                "metric", "网卡跃点优先级", "未检测到可用网卡，请先启动 EasyTier 网络",
                "warning", "未就绪", null, null));
        }
        else
        {
            bool metricOk = IsMetricOptimized(state.Adapters, primaryAdapter, settings);
            var otherLowest = state.Adapters
                .Where(a => a.InterfaceIndex != primaryAdapter.InterfaceIndex && a.IsUp && a.Ipv4Metric.HasValue)
                .Select(a => a.Ipv4Metric!.Value)
                .DefaultIfEmpty()
                .Min();
            string curText = primaryAdapter.Ipv4Metric.HasValue ? $"跃点 {primaryAdapter.Ipv4Metric}" : "未知";
            string sub = metricOk
                ? $"主网卡 {primaryAdapter.Name} 跃点最低（{curText}），游戏局域网广播将优先走该网卡"
                : $"主网卡 {primaryAdapter.Name} 当前为 {curText}" + (otherLowest > 0 ? $"，其他网卡最低为 {otherLowest}" : "");
            items.Add(new HealthCheckItem(
                "metric", "网卡跃点优先级", sub,
                metricOk ? "success" : "warning",
                metricOk ? "已优化" : "待优化",
                "apply_metrics", metricOk ? "重新应用" : "优化跃点",
                metricOk ? "outline" : "accent"));
        }

        // 2. 专用网络配置（Windows）
        if (state.Platform == "windows")
        {
            bool isPrivate = string.Equals(primaryAdapter?.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase);
            string catLabel = primaryAdapter?.NetworkCategory switch
            {
                "Private" => "专用网络",
                "Public" => "公用网络（会拦截局域网联机）",
                "DomainAuthenticated" => "域网络",
                _ => "未识别（网络可能未连接）"
            };
            items.Add(new HealthCheckItem(
                "private_profile", "专用网络配置",
                primaryAdapter is null ? "请先选择主网卡" : $"{primaryAdapter.Name} · {catLabel}",
                isPrivate ? "success" : "warning",
                isPrivate ? "专用" : (primaryAdapter?.NetworkCategory ?? "未知"),
                isPrivate || primaryAdapter is null ? null : "apply_private",
                isPrivate || primaryAdapter is null ? null : "设为专用",
                "accent"));

            // 3. 网络发现与 Ping
            int runningCount = state.Discovery.Services.Count(s => s.Running);
            int totalServices = state.Discovery.Services.Count;
            bool discOk = state.Discovery.IsHealthy;
            string discSub = $"发现服务 {runningCount}/{totalServices} 运行中 · 防火墙发现 {(state.Discovery.NetworkDiscoveryFirewallEnabled ? "已放行" : "未放行")} · Ping {(state.Discovery.IcmpFirewallEnabled ? "已放行" : "未放行")}";
            items.Add(new HealthCheckItem(
                "discovery", "网络发现与 ICMP", discSub,
                discOk ? "success" : "warning",
                discOk ? "正常" : "需修复",
                discOk ? null : "apply_discovery",
                discOk ? null : "一键修复",
                "accent"));
        }

        // 4. 广播与组播路由
        if (state.BroadcastRoutes.Supported)
        {
            bool routeOk = state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary;
            items.Add(new HealthCheckItem(
                "broadcast_route", "广播与组播路由", state.BroadcastRoutes.Summary,
                routeOk ? "success" : "warning",
                routeOk ? "已指向主网卡" : "未绑定主网卡",
                primaryAdapter is null ? null : "apply_routes",
                routeOk ? "重新修正" : "修复路由",
                routeOk ? "outline" : "accent"));
        }

        // 5. 冲突虚拟网卡检测
        var conflicts = state.Adapters.Where(a => a.Kind == AdapterKind.ConflictVirtual && a.IsUp).ToList();
        if (conflicts.Count == 0)
        {
            items.Add(new HealthCheckItem(
                "conflicts", "冲突虚拟网卡检测", "未检测到正在运行的代理 TUN 或冲突虚拟网卡",
                "success", "无冲突", null, null));
        }
        else
        {
            var names = string.Join("、", conflicts.Take(3).Select(c => $"{c.Name}({c.ConflictReason ?? "虚拟网卡"})"));
            items.Add(new HealthCheckItem(
                "conflicts", "冲突虚拟网卡检测",
                $"检测到 {conflicts.Count} 个活跃虚拟网卡：{names}。建议调高其跃点并在代理中跳过 EasyTier 网段",
                "warning", $"{conflicts.Count} 个冲突",
                "apply_metrics", "调高跃点", "accent"));
        }

        // 6. 低延迟网络栈（Windows）
        if (state.Platform == "windows")
        {
            bool nagleOff = primaryAdapter?.NagleDisabled == true;
            bool throttleOff = state.NetworkThrottlingDisabled;
            string stackSub = $"Nagle 算法：{(nagleOff ? "已关闭（低延迟）" : "系统默认")} · 网络节流：{(throttleOff ? "已关闭" : "系统默认")}";
            items.Add(new HealthCheckItem(
                "stack_tweaks", "低延迟网络栈调优", stackSub,
                (nagleOff || throttleOff) ? "success" : "muted",
                (nagleOff && throttleOff) ? "已全开" : (nagleOff || throttleOff ? "部分开启" : "默认"),
                "open_settings", "高级调优", "outline"));
        }

        // 7. EasyTier 联机链路
        var remotePeers = peers.Where(p => !p.IsSelf).ToList();
        if (remotePeers.Count == 0)
        {
            items.Add(new HealthCheckItem(
                "peers", "EasyTier 联机链路", "当前暂无其他在线队友节点",
                "muted", "0 节点", "open_peers", "查看链路", "outline"));
        }
        else
        {
            int p2p = remotePeers.Count(p => string.Equals(p.RouteType, "p2p", StringComparison.OrdinalIgnoreCase));
            int relay = remotePeers.Count - p2p;
            var latencies = remotePeers
                .Select(p => HostNetworks.ParseLatencyMs(p.LatencyMs))
                .Where(ms => ms < double.MaxValue)
                .ToList();
            string avgLat = latencies.Count > 0 ? $"平均延迟 {latencies.Average():0.#} ms" : "延迟测算中";
            string peerTone = relay == 0 ? "success" : (p2p > 0 ? "warning" : "error");
            items.Add(new HealthCheckItem(
                "peers", "EasyTier 联机链路",
                $"共 {remotePeers.Count} 台队友：直连 {p2p} 台 · 中转 {relay} 台 · {avgLat}",
                peerTone,
                relay == 0 ? "全直连" : $"{relay} 台走中转",
                "open_peers", "链路详情", "outline"));
        }

        return items;
    }
}
