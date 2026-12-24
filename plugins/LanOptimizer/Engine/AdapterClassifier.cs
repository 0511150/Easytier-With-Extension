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

    /// <summary>
    /// 选择联机虚拟网卡：
    /// 1) 优先匹配用户手动选择（非黑名单）；
    /// 2) 未手动选择时，仅当只有 1 张 EasyTier 网卡才自动选中；存在 2 张及以上 EasyTier 网卡时不自动选择（返回 null）；
    /// 3) 若无 EasyTier 网卡，仅当可用非黑名单网卡只有 1 张时自动选中。
    /// </summary>
    public static AdapterInfo? ResolvePrimaryAdapter(IReadOnlyList<AdapterInfo> adapters, string? preferredAdapterId)
    {
        var eligible = adapters.Where(a => !IsPrimaryBlacklisted(a)).ToList();
        var easyTierAdapters = eligible.Where(a => a.Kind == AdapterKind.EasyTier).ToList();

        if (!string.IsNullOrWhiteSpace(preferredAdapterId))
        {
            var matched = eligible.FirstOrDefault(a =>
                string.Equals(a.Id, preferredAdapterId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Name, preferredAdapterId, StringComparison.OrdinalIgnoreCase));
            // 存在 EasyTier 网卡时，联机虚拟网卡槽位优先保证绑定在 EasyTier 上，避免旧配置把物理网卡当联机网卡导致 EasyTier 全部被拉高
            if (matched is not null && (matched.Kind == AdapterKind.EasyTier || easyTierAdapters.Count == 0))
                return matched;
        }

        if (easyTierAdapters.Count == 1)
            return easyTierAdapters[0];
        if (easyTierAdapters.Count > 1)
            return null;

        var physicals = eligible.Where(a => a.Kind == AdapterKind.Physical).ToList();
        if (physicals.Count == 1)
            return physicals[0];
        if (physicals.Count > 1)
            return null;

        return eligible.Count == 1 ? eligible[0] : null;
    }

    /// <summary>
    /// 选择首选上网物理网卡：
    /// 1) 优先匹配用户手动指定的物理网卡；
    /// 2) 未手动指定时，仅当只有 1 张物理网卡才自动选中；存在 2 张及以上物理网卡时不自动选择（返回 null）。
    /// </summary>
    public static AdapterInfo? ResolvePrimaryPhysicalAdapter(IReadOnlyList<AdapterInfo> adapters, string? preferredPhysicalAdapterId)
    {
        var physicals = adapters
            .Where(a => a.Kind == AdapterKind.Physical && !IsPrimaryBlacklisted(a))
            .ToList();
        if (physicals.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(preferredPhysicalAdapterId))
        {
            var matched = physicals.FirstOrDefault(a =>
                string.Equals(a.Id, preferredPhysicalAdapterId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Name, preferredPhysicalAdapterId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                return matched;
        }

        return physicals.Count == 1 ? physicals[0] : null;
    }

    /// <summary>检查是否存在多张物理网卡但尚未选定首选物理网卡。</summary>
    public static bool NeedsPhysicalSelection(IReadOnlyList<AdapterInfo> adapters, AdapterInfo? primaryPhysicalAdapter) =>
        primaryPhysicalAdapter is null &&
        adapters.Count(a => a.Kind == AdapterKind.Physical && !IsPrimaryBlacklisted(a)) > 1;

    private static bool IsSameAdapter(AdapterInfo a, AdapterInfo? b) =>
        b is not null &&
        a.InterfaceIndex == b.InterfaceIndex &&
        string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);

    /// <summary>生成四级顺延跃点计划（兼容重载，自动解析首选物理网卡）。</summary>
    public static List<MetricAdjustment> BuildMetricPlan(
        IReadOnlyList<AdapterInfo> adapters,
        AdapterInfo primaryAdapter,
        OptimizerSettings settings) =>
        BuildMetricPlan(adapters, primaryAdapter, ResolvePrimaryPhysicalAdapter(adapters, settings.PreferredPhysicalAdapterId), settings);

    /// <summary>
    /// 生成四级顺延跃点计划：
    /// 1) 选中的联机虚拟网卡 → PrimaryMetric (默认 1)
    /// 2) 选中的首选物理网卡 → PhysicalMetric (默认 50，保证有线优先于 Wi-Fi)
    /// 3) 其他活动物理网卡（备用 Wi-Fi）→ SecondaryPhysicalMetric (默认 100)
    /// 4) 未选中的其他 EasyTier 网卡及其他虚拟网卡 → OtherMetric (默认 200)
    /// 5) 冲突虚拟网卡（Clash/VMware 等）→ OtherMetric + 100 (默认 300)
    /// </summary>
    public static List<MetricAdjustment> BuildMetricPlan(
        IReadOnlyList<AdapterInfo> adapters,
        AdapterInfo primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings)
    {
        settings.Normalize();
        var plan = new List<MetricAdjustment>
        {
            new(primaryAdapter, settings.PrimaryMetric, true)
        };

        var effectivePhysical = IsSameAdapter(primaryAdapter, primaryPhysicalAdapter)
            ? null
            : primaryPhysicalAdapter;

        if (effectivePhysical is not null)
        {
            plan.Add(new MetricAdjustment(effectivePhysical, settings.PhysicalMetric, false));
        }

        foreach (var adapter in adapters)
        {
            if (IsSameAdapter(adapter, primaryAdapter) || IsSameAdapter(adapter, effectivePhysical))
                continue;

            // 代理 TUN 网卡（Clash/Mihomo/sing-box/V2Ray 等）强依赖自身的低跃点接管 DNS 与外网代理，
            // 绝不能修改其 InterfaceMetric，否则 Clash TUN 会直接失效；广播/组播与精确子网通过路由表优先走 EasyTier 即可。
            if (IsPrimaryBlacklisted(adapter))
                continue;

            // 未选中的其他 EasyTier 网卡和非代理冲突虚拟网卡（VMware/ZeroTier 等）必须强制拉高跃点
            bool forceAdjust = adapter.Kind is AdapterKind.EasyTier or AdapterKind.ConflictVirtual;
            if (!adapter.IsUp && !forceAdjust)
                continue;

            int target = adapter.Kind switch
            {
                AdapterKind.Physical => settings.SecondaryPhysicalMetric,
                AdapterKind.ConflictVirtual => Math.Min(9999, settings.OtherMetric + 100),
                _ => settings.OtherMetric // 未选中的 EasyTier 与其他虚拟网卡
            };

            plan.Add(new MetricAdjustment(adapter, target, false));
        }

        return plan;
    }

    /// <summary>检查当前网卡跃点是否已满足四级优先级阶梯（兼容重载）。</summary>
    public static bool IsMetricOptimized(
        IReadOnlyList<AdapterInfo> adapters,
        AdapterInfo? primaryAdapter,
        OptimizerSettings settings) =>
        IsMetricOptimized(adapters, primaryAdapter, ResolvePrimaryPhysicalAdapter(adapters, settings.PreferredPhysicalAdapterId), settings);

    /// <summary>
    /// 检查当前网卡跃点是否满足：
    /// 1) 选中的联机虚拟网卡跃点 ≤ PrimaryMetric；
    /// 2) 若有首选物理网卡，其跃点严格高于联机网卡且严格低于其他在线物理网卡、未选中 EasyTier 与冲突网卡；
    /// 3) 所有未选中的 EasyTier 网卡与冲突虚拟网卡均已调高至 ≥ OtherMetric（绝不允许两条 EasyTier 同时低跃点）。
    /// </summary>
    public static bool IsMetricOptimized(
        IReadOnlyList<AdapterInfo> adapters,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings)
    {
        settings.Normalize();
        if (primaryAdapter?.Ipv4Metric is not int primaryMetric)
            return false;

        if (primaryMetric > settings.PrimaryMetric)
            return false;

        var effectivePhysical = IsSameAdapter(primaryAdapter, primaryPhysicalAdapter)
            ? null
            : primaryPhysicalAdapter;

        int? physicalMetric = null;
        if (effectivePhysical is not null && effectivePhysical.IsUp)
        {
            if (effectivePhysical.Ipv4Metric is not int pm)
                return false;
            if (pm <= primaryMetric || pm > settings.PhysicalMetric)
                return false;
            physicalMetric = pm;
        }

        foreach (var other in adapters)
        {
            if (IsSameAdapter(other, primaryAdapter) || IsSameAdapter(other, effectivePhysical))
                continue;

            // 代理 TUN 网卡保持自身跃点不参与调高校验，避免破坏 Clash/Mihomo TUN 代理
            if (IsPrimaryBlacklisted(other))
                continue;

            bool forceCheck = other.Kind is AdapterKind.EasyTier or AdapterKind.ConflictVirtual;
            if (!other.IsUp && !forceCheck)
                continue;

            if (other.Ipv4Metric is not int otherMetric)
                continue;

            if (otherMetric <= primaryMetric)
                return false;

            if (physicalMetric.HasValue && otherMetric <= physicalMetric.Value)
                return false;

            // 未选中的 EasyTier 或冲突虚拟网卡必须拉高到 OtherMetric 以上，禁止停留在默认低跃点（如 5）
            if (forceCheck && otherMetric < settings.OtherMetric)
                return false;
        }

        return true;
    }

    /// <summary>构建联机体检项列表。</summary>
    public static List<HealthCheckItem> BuildHealthChecks(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        OptimizerSettings settings,
        AdapterInfo? primaryPhysicalAdapter = null,
        OptimizerSnapshot? snapshot = null)
    {
        var items = new List<HealthCheckItem>();
        var effectivePhysical = primaryPhysicalAdapter
            ?? ResolvePrimaryPhysicalAdapter(state.Adapters, settings.PreferredPhysicalAdapterId);
        if (primaryAdapter is not null && IsSameAdapter(primaryAdapter, effectivePhysical))
            effectivePhysical = null;

        // 1. 网卡跃点优先级（四级阶梯）
        int easyTierCount = state.Adapters.Count(a => a.Kind == AdapterKind.EasyTier && !IsPrimaryBlacklisted(a));
        int physicalCount = state.Adapters.Count(a => a.Kind == AdapterKind.Physical && !IsPrimaryBlacklisted(a));
        if (primaryAdapter is null)
        {
            string msg = easyTierCount > 1
                ? $"检测到 {easyTierCount} 个 EasyTier 网络，请先在上方下拉框或表格中选择要优化的联机网络"
                : physicalCount > 1
                    ? $"检测到 {physicalCount} 张物理网卡，请先选择主网卡"
                    : "未检测到可用网卡，请先启动 EasyTier 网络";
            items.Add(new HealthCheckItem(
                "metric", "网卡跃点优先级", msg,
                "warning", easyTierCount > 1 || physicalCount > 1 ? "待选择" : "未就绪", null, null));
        }
        else if (NeedsPhysicalSelection(state.Adapters, effectivePhysical))
        {
            items.Add(new HealthCheckItem(
                "metric", "网卡跃点优先级",
                $"检测到 {physicalCount} 张物理网卡，请先在上方选择首选物理网卡再优化跃点",
                "warning", "待选物理网卡", null, null));
        }
        else
        {
            bool metricOk = IsMetricOptimized(state.Adapters, primaryAdapter, effectivePhysical, settings);
            var lowOtherEasyTier = state.Adapters
                .Where(a => a.Kind == AdapterKind.EasyTier &&
                            !IsSameAdapter(a, primaryAdapter) &&
                            a.Ipv4Metric is int m && m < settings.OtherMetric)
                .ToList();
            string curText = primaryAdapter.Ipv4Metric.HasValue ? $"跃点 {primaryAdapter.Ipv4Metric}" : "未知";
            string physText = effectivePhysical is not null
                ? $" · 首选物理 {effectivePhysical.Name}({(effectivePhysical.Ipv4Metric.HasValue ? $"跃点 {effectivePhysical.Ipv4Metric}" : "未知")})"
                : "";
            string sub;
            if (metricOk)
            {
                sub = $"联机网络 {primaryAdapter.DisplayName} 跃点最低（{curText}）{physText}，其余网卡已按级顺延调高";
            }
            else if (lowOtherEasyTier.Count > 0)
            {
                var names = string.Join("、", lowOtherEasyTier.Take(2).Select(a => $"{a.DisplayName}(跃点 {a.Ipv4Metric})"));
                sub = $"联机网络 {primaryAdapter.DisplayName}（{curText}）{physText}；另有未选中 EasyTier 网络跃点偏低：{names}";
            }
            else
            {
                var otherLowest = state.Adapters
                    .Where(a => !IsSameAdapter(a, primaryAdapter) && !IsSameAdapter(a, effectivePhysical) && a.IsUp && a.Ipv4Metric.HasValue)
                    .Select(a => a.Ipv4Metric!.Value)
                    .DefaultIfEmpty()
                    .Min();
                sub = $"联机网络 {primaryAdapter.DisplayName}（{curText}）{physText}" + (otherLowest > 0 ? $"，其他网卡最低为 {otherLowest}" : "");
            }
            bool canRestoreMetric = metricOk || (snapshot?.AdapterMetrics.Count > 0);
            items.Add(new HealthCheckItem(
                "metric", "网卡跃点优先级", sub,
                metricOk ? "success" : "warning",
                metricOk ? "已优化" : "待优化",
                metricOk ? null : "apply_metrics",
                metricOk ? null : "优化跃点",
                "accent",
                CanRestore: metricOk && (snapshot is null || snapshot.AdapterMetrics.Count > 0)));
        }

        // 2. 专用网络与虚拟网共享隔离（Windows：设为专用时自动拦截 EasyTier 虚拟网卡的文件/打印机共享）
        if (state.Platform == "windows")
        {
            bool isPrivate = string.Equals(primaryAdapter?.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase);
            bool needSmbBlock = state.SmbBlockSupported &&
                                (primaryAdapter?.Kind == AdapterKind.EasyTier ||
                                 state.Adapters.Any(a => a.Kind == AdapterKind.EasyTier));
            bool smbOk = !needSmbBlock || state.SmbBlockedOnEasyTier;
            bool privAndIsolated = isPrivate && smbOk;

            string catLabel = primaryAdapter?.NetworkCategory switch
            {
                "Private" => smbOk
                    ? "专用网络 · 已拦截虚拟网文件/打印机共享（不影响本地物理网络）"
                    : "已为专用网络，但尚未拦截虚拟网文件/打印机共享（TCP 445/139、UDP 137/138）",
                "Public" => "公用网络（会拦截局域网联机；设为专用时将自动拦截虚拟网共享）",
                "DomainAuthenticated" => smbOk ? "域网络 · 已拦截虚拟网共享" : "域网络（未拦截虚拟网文件/打印机共享）",
                _ => "未识别（网络可能未连接）"
            };
            string statusText = privAndIsolated
                ? "专用 · 已隔离"
                : isPrivate
                    ? "未隔离共享"
                    : (primaryAdapter?.NetworkCategory ?? "未知");
            string? actionLabel = primaryAdapter is null || privAndIsolated
                ? null
                : (isPrivate ? "拦截共享" : "设为专用");

            bool canRestorePriv = privAndIsolated && (snapshot is null || snapshot.NetworkCategories.Count > 0 || snapshot.FirewallSmbBlockModified || state.SmbBlockedOnEasyTier);
            items.Add(new HealthCheckItem(
                "private_profile", "专用网络与共享隔离",
                primaryAdapter is null ? "请先选择联机网络" : $"{primaryAdapter.DisplayName} · {catLabel}",
                privAndIsolated ? "success" : "warning",
                statusText,
                actionLabel is null ? null : "apply_private",
                actionLabel,
                "accent",
                CanRestore: canRestorePriv));

            // 3. 网络发现与 Ping
            int runningCount = state.Discovery.Services.Count(s => s.Running);
            int totalServices = state.Discovery.Services.Count;
            bool discOk = state.Discovery.IsHealthy;
            string discSub = $"发现服务 {runningCount}/{totalServices} 运行中 · 防火墙发现 {(state.Discovery.NetworkDiscoveryFirewallEnabled ? "已放行" : "未放行")} · Ping {(state.Discovery.IcmpFirewallEnabled ? "已放行" : "未放行")}";
            bool canRestoreDisc = discOk && (snapshot is null || snapshot.FirewallIcmpModified || snapshot.FirewallDiscoveryModified);
            items.Add(new HealthCheckItem(
                "discovery", "网络发现与 ICMP", discSub,
                discOk ? "success" : "warning",
                discOk ? "正常" : "需修复",
                discOk ? null : "apply_discovery",
                discOk ? null : "一键修复",
                "accent",
                CanRestore: canRestoreDisc));
        }

        // 4. 广播与组播路由
        if (state.BroadcastRoutes.Supported)
        {
            bool routeOk = state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary;
            bool canRestoreRoute = routeOk && (snapshot is null || snapshot.RoutesAdded.Count > 0);
            items.Add(new HealthCheckItem(
                "broadcast_route", "广播与组播路由", state.BroadcastRoutes.Summary,
                routeOk ? "success" : "warning",
                routeOk ? "已指向主网卡" : "未绑定主网卡",
                routeOk || primaryAdapter is null ? null : "apply_routes",
                routeOk || primaryAdapter is null ? null : "修复路由",
                "accent",
                CanRestore: canRestoreRoute));
        }

        // 5. 冲突虚拟网卡检测（代理 TUN 保持原跃点避免失效；VMware/VPN 等非代理冲突网卡调高跃点）
        var conflicts = state.Adapters.Where(a => a.Kind == AdapterKind.ConflictVirtual && a.IsUp).ToList();
        if (conflicts.Count == 0)
        {
            items.Add(new HealthCheckItem(
                "conflicts", "冲突虚拟网卡检测", "未检测到正在运行的代理 TUN 或冲突虚拟网卡",
                "success", "无冲突", null, null));
        }
        else
        {
            var proxyTuns = conflicts.Where(IsPrimaryBlacklisted).ToList();
            var otherConflicts = conflicts.Where(c => !IsPrimaryBlacklisted(c)).ToList();
            var names = string.Join("、", conflicts.Take(3).Select(c => $"{c.Name}({c.ConflictReason ?? "虚拟网卡"})"));

            bool otherMetricsRaised = otherConflicts.All(c => c.Ipv4Metric is int m && m >= settings.OtherMetric);
            bool routesBound = !state.BroadcastRoutes.Supported ||
                               (state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary);

            if (otherConflicts.Count == 0)
            {
                items.Add(new HealthCheckItem(
                    "conflicts", "冲突虚拟网卡检测",
                    routesBound
                        ? $"检测到代理 TUN（{names}）：已保留其跃点以防代理失效，局域网广播/组播与 EasyTier 子网已直走联机网卡"
                        : $"检测到代理 TUN（{names}）：为防代理失效不会调高其跃点，请修复上方广播/组播路由指向联机网卡",
                    routesBound ? "success" : "warning",
                    routesBound ? "已共存" : "需修路由",
                    routesBound || primaryAdapter is null ? null : "apply_routes",
                    routesBound || primaryAdapter is null ? null : "修复路由",
                    "accent",
                    CanRestore: routesBound && (snapshot is null || snapshot.RoutesAdded.Count > 0)));
            }
            else if (otherMetricsRaised)
            {
                items.Add(new HealthCheckItem(
                    "conflicts", "冲突虚拟网卡检测",
                    $"已调高 {string.Join("、", otherConflicts.Take(3).Select(c => c.Name))} 跃点" +
                    (proxyTuns.Count > 0 ? $"；代理 TUN（{string.Join("、", proxyTuns.Select(c => c.Name))}）已保留原跃点避免失效" : ""),
                    "success", "已隔离", null, null,
                    CanRestore: snapshot is null || snapshot.AdapterMetrics.Count > 0));
            }
            else
            {
                items.Add(new HealthCheckItem(
                    "conflicts", "冲突虚拟网卡检测",
                    $"检测到 {otherConflicts.Count} 个冲突虚拟网卡：{string.Join("、", otherConflicts.Take(3).Select(c => $"{c.Name}({c.ConflictReason ?? "虚拟网卡"})"))}，建议调高其跃点",
                    "warning", $"{otherConflicts.Count} 个冲突",
                    primaryAdapter is null ? null : "apply_metrics",
                    primaryAdapter is null ? null : "调高跃点",
                    "accent"));
            }
        }

        // 6. 低延迟网络栈（Windows，支持一键优化与单项恢复）
        if (state.Platform == "windows")
        {
            bool nagleOff = primaryAdapter?.NagleDisabled == true || effectivePhysical?.NagleDisabled == true;
            bool throttleOff = state.NetworkThrottlingDisabled;
            bool allOn = nagleOff && throttleOff;
            string stackSub = $"Nagle 算法：{(nagleOff ? "已关闭（低延迟）" : "系统默认")} · 网络节流：{(throttleOff ? "已关闭" : "系统默认")}";
            items.Add(new HealthCheckItem(
                "stack_tweaks", "低延迟网络栈调优", stackSub,
                allOn ? "success" : (nagleOff || throttleOff ? "warning" : "muted"),
                allOn ? "已优化" : (nagleOff || throttleOff ? "部分开启" : "默认"),
                allOn ? null : "apply_stack",
                allOn ? null : "一键优化",
                "accent",
                CanRestore: nagleOff || throttleOff));
        }

        return items;
    }
}
