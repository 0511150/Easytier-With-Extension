using EasyTierExt.Contracts.Models;

namespace LanOptimizer.Engine;

/// <summary>
/// 平台网络优化后端抽象：Windows 实现完整优化（跃点、专用网络、网络发现、广播路由、防火墙、Nagle/节流），
/// Linux / macOS 实现跨平台网卡识别、冲突检测与基础路由跃点优化。
/// </summary>
public interface ISystemNetworkBackend
{
    string PlatformName { get; }
    bool SupportsWindowsFeatures { get; }

    Task<SystemNetworkState> InspectAsync(
        IReadOnlyList<HostNetworkStatus> hostNetworks,
        string? primaryAdapterId,
        string? preferredPhysicalAdapterId = null,
        CancellationToken ct = default);

    Task<OperationResult> ApplyMetricsAsync(
        IReadOnlyList<MetricAdjustment> plan,
        bool includeIpv6,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);

    Task<OperationResult> SetPrivateNetworkAsync(
        AdapterInfo adapter,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);

    Task<OperationResult> OptimizeDiscoveryAsync(
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);

    Task<OperationResult> FixBroadcastMulticastRoutesAsync(
        AdapterInfo primaryAdapter,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);

    Task<OperationResult> ApplyProxyBypassRouteAsync(
        AdapterInfo primaryAdapter,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);

    Task<OperationResult> AddGameFirewallRuleAsync(
        string exePath,
        CancellationToken ct = default);

    Task<OperationResult> RemoveGameFirewallRuleAsync(
        string ruleName,
        CancellationToken ct = default);

    Task<OperationResult> SetSmbBlockOnEasyTierAsync(
        IReadOnlyList<AdapterInfo> easyTierAdapters,
        bool enable,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);

    Task<OperationResult> ApplyNetworkStackTweaksAsync(
        IReadOnlyList<AdapterInfo> targetAdapters,
        bool disableNagle,
        bool disableThrottling,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);

    Task<OperationResult> RestoreMetricsAsync(OptimizerSnapshot snapshot, CancellationToken ct = default);
    Task<OperationResult> RestorePrivateAndSmbAsync(OptimizerSnapshot snapshot, CancellationToken ct = default);
    Task<OperationResult> RestoreDiscoveryAsync(OptimizerSnapshot snapshot, CancellationToken ct = default);
    Task<OperationResult> RestoreRoutesAsync(OptimizerSnapshot snapshot, CancellationToken ct = default);

    Task<OperationResult> RestoreAllAsync(
        OptimizerSnapshot snapshot,
        CancellationToken ct = default);
}
