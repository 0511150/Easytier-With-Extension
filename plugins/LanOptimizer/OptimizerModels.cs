using System.Text.Json.Serialization;

namespace LanOptimizer;

/// <summary>插件持久化设置（保存在 plugins_data/lan-optimizer/settings.json）。</summary>
public sealed class OptimizerSettings
{
    public const int DefaultPrimaryMetric = 1;
    public const int DefaultPhysicalMetric = 50;
    public const int DefaultSecondaryPhysicalMetric = 100;
    public const int DefaultOtherMetric = 200;

    /// <summary>用户指定的联机虚拟网卡 ID（Windows 为 GUID）；为空时自动匹配在线的 EasyTier 虚拟网卡。</summary>
    [JsonPropertyName("primary_adapter_id")]
    public string? PrimaryAdapterId { get; set; }

    /// <summary>用户指定的首选上网物理网卡 ID（Windows 为 GUID）；为空时自动优先选择在线有线以太网。</summary>
    [JsonPropertyName("preferred_physical_adapter_id")]
    public string? PreferredPhysicalAdapterId { get; set; }

    /// <summary>联机虚拟网卡目标跃点（越低优先级越高，默认 1）。</summary>
    [JsonPropertyName("primary_metric")]
    public int PrimaryMetric { get; set; } = DefaultPrimaryMetric;

    /// <summary>首选物理网卡目标跃点（默认 50，高于联机虚拟网卡、低于备用物理与冲突虚拟网卡）。</summary>
    [JsonPropertyName("physical_metric")]
    public int PhysicalMetric { get; set; } = DefaultPhysicalMetric;

    /// <summary>其他备用物理网卡（如备用 Wi-Fi）目标跃点（默认 100）。</summary>
    [JsonPropertyName("secondary_physical_metric")]
    public int SecondaryPhysicalMetric { get; set; } = DefaultSecondaryPhysicalMetric;

    /// <summary>其他虚拟网卡及未选中的 EasyTier 网卡目标跃点（默认 200，冲突虚拟网卡再 +100）。</summary>
    [JsonPropertyName("other_metric")]
    public int OtherMetric { get; set; } = DefaultOtherMetric;

    /// <summary>是否同步调整 IPv6 接口跃点。</summary>
    [JsonPropertyName("optimize_ipv6_metric")]
    public bool OptimizeIpv6Metric { get; set; } = true;

    /// <summary>EasyTier 网络启动或虚拟网卡重建时自动重新应用跃点。</summary>
    [JsonPropertyName("auto_guard_metrics")]
    public bool AutoGuardMetrics { get; set; } = true;

    /// <summary>插件停用或主程序退出时自动还原所有已记录的修改。</summary>
    [JsonPropertyName("auto_restore_on_exit")]
    public bool AutoRestoreOnExit { get; set; }

    public void Normalize()
    {
        PrimaryMetric = Math.Clamp(PrimaryMetric, 1, 20);
        PhysicalMetric = Math.Clamp(PhysicalMetric, Math.Max(PrimaryMetric + 10, 10), 150);
        SecondaryPhysicalMetric = Math.Clamp(SecondaryPhysicalMetric, Math.Max(PhysicalMetric + 10, 20), 500);
        OtherMetric = Math.Clamp(OtherMetric, Math.Max(SecondaryPhysicalMetric + 10, 50), 9999);
        if (string.IsNullOrWhiteSpace(PrimaryAdapterId))
            PrimaryAdapterId = null;
        if (string.IsNullOrWhiteSpace(PreferredPhysicalAdapterId))
            PreferredPhysicalAdapterId = null;
    }
}

/// <summary>修改前的系统原始状态快照，用于随时一键还原。</summary>
public sealed class OptimizerSnapshot
{
    [JsonPropertyName("created_at_utc")]
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("adapter_metrics")]
    public List<AdapterMetricSnapshot> AdapterMetrics { get; set; } = [];

    [JsonPropertyName("network_categories")]
    public List<NetworkCategorySnapshot> NetworkCategories { get; set; } = [];

    [JsonPropertyName("routes_added")]
    public List<RouteSnapshot> RoutesAdded { get; set; } = [];

    [JsonPropertyName("nagle_entries")]
    public List<NagleSnapshot> NagleEntries { get; set; } = [];

    [JsonPropertyName("throttling")]
    public ThrottlingSnapshot? Throttling { get; set; }

    [JsonPropertyName("firewall_discovery_modified")]
    public bool FirewallDiscoveryModified { get; set; }

    [JsonPropertyName("firewall_icmp_modified")]
    public bool FirewallIcmpModified { get; set; }

    [JsonPropertyName("firewall_smb_block_modified")]
    public bool FirewallSmbBlockModified { get; set; }

    public bool HasAnyChanges =>
        AdapterMetrics.Count > 0 ||
        NetworkCategories.Count > 0 ||
        RoutesAdded.Count > 0 ||
        NagleEntries.Count > 0 ||
        Throttling is not null ||
        FirewallDiscoveryModified ||
        FirewallIcmpModified ||
        FirewallSmbBlockModified;
}

public sealed class AdapterMetricSnapshot
{
    [JsonPropertyName("interface_index")]
    public int InterfaceIndex { get; set; }

    [JsonPropertyName("interface_id")]
    public string InterfaceId { get; set; } = string.Empty;

    [JsonPropertyName("adapter_name")]
    public string AdapterName { get; set; } = string.Empty;

    [JsonPropertyName("ipv4_auto")]
    public bool? Ipv4AutomaticMetric { get; set; }

    [JsonPropertyName("ipv4_metric")]
    public int? Ipv4Metric { get; set; }

    [JsonPropertyName("ipv6_auto")]
    public bool? Ipv6AutomaticMetric { get; set; }

    [JsonPropertyName("ipv6_metric")]
    public int? Ipv6Metric { get; set; }
}

public sealed class NetworkCategorySnapshot
{
    [JsonPropertyName("interface_index")]
    public int InterfaceIndex { get; set; }

    [JsonPropertyName("adapter_name")]
    public string AdapterName { get; set; } = string.Empty;

    [JsonPropertyName("original_category")]
    public string OriginalCategory { get; set; } = "Public";
}

public sealed class RouteSnapshot
{
    [JsonPropertyName("destination_prefix")]
    public string DestinationPrefix { get; set; } = string.Empty;

    [JsonPropertyName("interface_index")]
    public int InterfaceIndex { get; set; }

    [JsonPropertyName("interface_name")]
    public string InterfaceName { get; set; } = string.Empty;
}

public sealed class NagleSnapshot
{
    [JsonPropertyName("interface_guid")]
    public string InterfaceGuid { get; set; } = string.Empty;

    [JsonPropertyName("had_tcp_ack_frequency")]
    public bool HadTcpAckFrequency { get; set; }

    [JsonPropertyName("original_tcp_ack_frequency")]
    public int? OriginalTcpAckFrequency { get; set; }

    [JsonPropertyName("had_tcp_no_delay")]
    public bool HadTcpNoDelay { get; set; }

    [JsonPropertyName("original_tcp_no_delay")]
    public int? OriginalTcpNoDelay { get; set; }
}

public sealed class ThrottlingSnapshot
{
    [JsonPropertyName("had_value")]
    public bool HadValue { get; set; }

    [JsonPropertyName("original_value")]
    public long? OriginalValue { get; set; }
}

public enum AdapterKind
{
    EasyTier,
    Physical,
    ConflictVirtual,
    OtherVirtual
}

public sealed class AdapterInfo
{
    public string Id { get; set; } = string.Empty;
    public int InterfaceIndex { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public AdapterKind Kind { get; set; } = AdapterKind.Physical;
    public string? ConflictReason { get; set; }
    public List<string> Ipv4Addresses { get; set; } = [];
    public bool HasDefaultGateway { get; set; }
    public bool IsWireless { get; set; }
    public bool IsUp { get; set; }
    public int? Ipv4Metric { get; set; }
    public bool? Ipv4AutomaticMetric { get; set; }
    public int? Ipv6Metric { get; set; }
    public bool? Ipv6AutomaticMetric { get; set; }
    public string? NetworkCategory { get; set; }
    public string? MatchedNetworkName { get; set; }
    public bool NagleDisabled { get; set; }

    public string PrimaryIpv4 => Ipv4Addresses.FirstOrDefault() ?? "-";

    /// <summary>界面展示名：EasyTier 网卡优先显示宿主备注网络名，其余直接显示网卡名。</summary>
    public string DisplayName => !string.IsNullOrWhiteSpace(MatchedNetworkName) ? MatchedNetworkName : Name;

    public string KindLabel => Kind switch
    {
        AdapterKind.EasyTier => "EasyTier",
        AdapterKind.Physical => "物理网卡",
        AdapterKind.ConflictVirtual => "冲突虚拟网卡",
        _ => "虚拟网卡"
    };
}

public sealed class DiscoveryServiceInfo
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Running { get; set; }
    public string StartType { get; set; } = "Unknown";
}

public sealed class DiscoveryStatus
{
    public bool Supported { get; set; }
    public List<DiscoveryServiceInfo> Services { get; set; } = [];
    public bool NetworkDiscoveryFirewallEnabled { get; set; }
    public bool IcmpFirewallEnabled { get; set; }

    public bool AllServicesRunning => Services.Count > 0 && Services.All(s => s.Running);
    public bool IsHealthy => Supported && AllServicesRunning && NetworkDiscoveryFirewallEnabled && IcmpFirewallEnabled;
}

public sealed class BroadcastRouteStatus
{
    public bool Supported { get; set; }
    public int? BroadcastInterfaceIndex { get; set; }
    public int? MulticastInterfaceIndex { get; set; }
    public int? EasyTierCidrBypassInterfaceIndex { get; set; }
    public bool BroadcastMatchesPrimary { get; set; }
    public bool MulticastMatchesPrimary { get; set; }
    public bool EasyTierCidrBypassMatchesPrimary { get; set; }
    public string Summary { get; set; } = "未检测";
}

public sealed class GameFirewallRule
{
    public string RuleName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ProgramPath { get; set; } = string.Empty;
    public bool Enabled { get; set; }
}

public sealed class SystemNetworkState
{
    public string Platform { get; set; } = "unknown";
    public bool IsElevated { get; set; }
    public List<AdapterInfo> Adapters { get; set; } = [];
    public DiscoveryStatus Discovery { get; set; } = new();
    public BroadcastRouteStatus BroadcastRoutes { get; set; } = new();
    public List<GameFirewallRule> GameFirewallRules { get; set; } = [];
    public bool SmbBlockSupported { get; set; }
    public bool SmbBlockedOnEasyTier { get; set; }
    public List<string> SmbBlockedInterfaces { get; set; } = [];
    public bool NetworkThrottlingSupported { get; set; }
    public bool NetworkThrottlingDisabled { get; set; }
    public long? NetworkThrottlingRawValue { get; set; }
    public DateTimeOffset CollectedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string? DiagnosticError { get; set; }
}

public sealed record OperationResult(bool Ok, string Message);

public sealed record MetricAdjustment(
    AdapterInfo Adapter,
    int TargetMetric,
    bool IsPrimary);

public sealed record HealthCheckItem(
    string Id,
    string Title,
    string Subtitle,
    string Tone,
    string StatusText,
    string? ActionId,
    string? ActionLabel,
    string? ActionStyle = null,
    bool CanRestore = false);
