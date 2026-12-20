using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using EasyTierExt.Contracts.Models;

namespace LanOptimizer.Engine;

/// <summary>
/// Linux / macOS 跨平台网络后端：提供网卡识别、冲突虚拟网卡检测、联机链路体检，
/// 并在 Linux 上支持通过 ip route（自动按需 pkexec）调整组播/广播路由与路由跃点。
/// </summary>
public sealed class UnixNetworkBackend : ISystemNetworkBackend
{
    public string PlatformName => OperatingSystem.IsMacOS() ? "macos" : "linux";
    public bool SupportsWindowsFeatures => false;

    public async Task<SystemNetworkState> InspectAsync(
        IReadOnlyList<HostNetworkStatus> hostNetworks,
        string? primaryAdapterId,
        CancellationToken ct = default)
    {
        var state = new SystemNetworkState
        {
            Platform = PlatformName,
            IsElevated = Environment.UserName == "root",
            CollectedAtUtc = DateTimeOffset.UtcNow,
            Discovery = new DiscoveryStatus { Supported = false },
            NetworkThrottlingSupported = false
        };

        var adapters = EnumerateBaseAdapters();
        if (OperatingSystem.IsLinux())
        {
            await EnrichLinuxRoutesAsync(state, adapters, ct).ConfigureAwait(false);
        }
        else
        {
            state.BroadcastRoutes = new BroadcastRouteStatus
            {
                Supported = false,
                Summary = "macOS 暂不修改系统广播路由，请在系统设置 -> 网络中调整服务顺序"
            };
        }

        AdapterClassifier.ClassifyAll(adapters, hostNetworks);
        state.Adapters = adapters
            .OrderBy(a => a.Kind switch
            {
                AdapterKind.EasyTier => 0,
                AdapterKind.Physical => 1,
                AdapterKind.ConflictVirtual => 2,
                _ => 3
            })
            .ThenByDescending(a => a.IsUp)
            .ThenBy(a => a.Ipv4Metric ?? int.MaxValue)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (state.BroadcastRoutes.Supported)
        {
            var primary = AdapterClassifier.ResolvePrimaryAdapter(state.Adapters, primaryAdapterId);
            if (primary is not null)
            {
                state.BroadcastRoutes.BroadcastMatchesPrimary = state.BroadcastRoutes.BroadcastInterfaceIndex == primary.InterfaceIndex;
                state.BroadcastRoutes.MulticastMatchesPrimary = state.BroadcastRoutes.MulticastInterfaceIndex == primary.InterfaceIndex;
                string bName = state.Adapters.FirstOrDefault(a => a.InterfaceIndex == state.BroadcastRoutes.BroadcastInterfaceIndex)?.Name ?? "未绑定";
                string mName = state.Adapters.FirstOrDefault(a => a.InterfaceIndex == state.BroadcastRoutes.MulticastInterfaceIndex)?.Name ?? "未绑定";
                state.BroadcastRoutes.Summary = $"广播(255.255.255.255) → {bName} · 组播(224.0.0.0/4) → {mName}";
            }
        }

        return state;
    }

    public async Task<OperationResult> ApplyMetricsAsync(
        IReadOnlyList<MetricAdjustment> plan,
        bool includeIpv6,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        if (OperatingSystem.IsMacOS())
            return new OperationResult(false, "macOS 请在“系统设置 → 网络 → 设定服务顺序”中调整网卡优先级");

        var primary = plan.FirstOrDefault(p => p.IsPrimary);
        if (primary is null)
            return new OperationResult(false, "未选择主网卡");

        // Linux 上通过优先绑定广播/组播路由到主网卡并设置低 metric
        return await FixBroadcastMulticastRoutesAsync(primary.Adapter, snapshot, ct).ConfigureAwait(false);
    }

    public Task<OperationResult> SetPrivateNetworkAsync(AdapterInfo adapter, OptimizerSnapshot snapshot, CancellationToken ct = default) =>
        Task.FromResult(new OperationResult(false, "专用网络配置文件仅适用于 Windows"));

    public Task<OperationResult> OptimizeDiscoveryAsync(OptimizerSnapshot snapshot, CancellationToken ct = default) =>
        Task.FromResult(new OperationResult(false, "Windows 网络发现服务与规则仅适用于 Windows"));

    public async Task<OperationResult> FixBroadcastMulticastRoutesAsync(
        AdapterInfo primaryAdapter,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux())
            return new OperationResult(false, "广播/组播路由自动修正仅支持 Windows 与 Linux");

        string dev = primaryAdapter.Name;
        var res = await RunPrivilegedLinuxAsync(
            "sh",
            ["-c", $"ip route replace 255.255.255.255 dev {ShellEscape(dev)} metric 1 && ip route replace 224.0.0.0/4 dev {ShellEscape(dev)} metric 1"],
            ct).ConfigureAwait(false);

        if (res.ExitCode == 0)
        {
            foreach (var prefix in new[] { "255.255.255.255", "224.0.0.0/4" })
            {
                if (!snapshot.RoutesAdded.Any(r => r.DestinationPrefix == prefix && r.InterfaceName == dev))
                {
                    snapshot.RoutesAdded.Add(new RouteSnapshot
                    {
                        DestinationPrefix = prefix,
                        InterfaceIndex = primaryAdapter.InterfaceIndex,
                        InterfaceName = dev
                    });
                }
            }
            return new OperationResult(true, $"已将广播与组播路由指向 {dev}");
        }

        string detail = string.IsNullOrWhiteSpace(res.StdErr) ? $"退出码 {res.ExitCode}" : res.StdErr.Trim();
        return new OperationResult(false, $"设置 Linux 路由失败: {detail}");
    }

    public Task<OperationResult> AddGameFirewallRuleAsync(string exePath, CancellationToken ct = default) =>
        Task.FromResult(new OperationResult(false, "游戏程序防火墙自动放行仅适用于 Windows"));

    public Task<OperationResult> RemoveGameFirewallRuleAsync(string ruleName, CancellationToken ct = default) =>
        Task.FromResult(new OperationResult(false, "游戏程序防火墙自动放行仅适用于 Windows"));

    public Task<OperationResult> ApplyNetworkStackTweaksAsync(
        AdapterInfo? primaryAdapter,
        bool disableNagle,
        bool disableThrottling,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default) =>
        Task.FromResult(new OperationResult(false, "Nagle 与多媒体网络节流注册表调优仅适用于 Windows"));

    public async Task<OperationResult> RestoreAllAsync(OptimizerSnapshot snapshot, CancellationToken ct = default)
    {
        if (!snapshot.HasAnyChanges)
            return new OperationResult(true, "当前没有需要还原的修改");

        if (OperatingSystem.IsLinux() && snapshot.RoutesAdded.Count > 0)
        {
            var cmds = snapshot.RoutesAdded.Select(r =>
                $"ip route del {ShellEscape(r.DestinationPrefix)} dev {ShellEscape(r.InterfaceName)} 2>/dev/null || true");
            await RunPrivilegedLinuxAsync("sh", ["-c", string.Join("; ", cmds)], ct).ConfigureAwait(false);
        }

        snapshot.AdapterMetrics.Clear();
        snapshot.NetworkCategories.Clear();
        snapshot.RoutesAdded.Clear();
        snapshot.NagleEntries.Clear();
        snapshot.Throttling = null;
        snapshot.FirewallDiscoveryModified = false;
        snapshot.FirewallIcmpModified = false;
        return new OperationResult(true, "已还原所有记录的网络路由修改");
    }

    private static List<AdapterInfo> EnumerateBaseAdapters()
    {
        var list = new List<AdapterInfo>();
        int idxCounter = 1;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            int ifIndex = 0;
            var ipv4s = new List<string>();
            bool hasGateway = false;
            try
            {
                var props = nic.GetIPProperties();
                if (nic.Supports(NetworkInterfaceComponent.IPv4))
                    ifIndex = props.GetIPv4Properties()?.Index ?? 0;

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        string ip = ua.Address.ToString();
                        if (!ip.StartsWith("127.", StringComparison.Ordinal))
                            ipv4s.Add(ip);
                    }
                }
                hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
            }
            catch { }

            if (ipv4s.Count == 0 && nic.OperationalStatus != OperationalStatus.Up)
                continue;

            list.Add(new AdapterInfo
            {
                Id = nic.Name,
                InterfaceIndex = ifIndex > 0 ? ifIndex : idxCounter++,
                Name = nic.Name,
                Description = nic.Description,
                Ipv4Addresses = ipv4s,
                HasDefaultGateway = hasGateway,
                IsUp = nic.OperationalStatus == OperationalStatus.Up
            });
        }
        return list;
    }

    private static async Task EnrichLinuxRoutesAsync(SystemNetworkState state, List<AdapterInfo> adapters, CancellationToken ct)
    {
        var res = await ProcessRunner.RunAsync("ip", ["-j", "route", "show"], 8000, ct).ConfigureAwait(false);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
        {
            state.BroadcastRoutes = new BroadcastRouteStatus { Supported = false, Summary = "无法读取 ip route" };
            return;
        }

        state.BroadcastRoutes = new BroadcastRouteStatus { Supported = true };
        try
        {
            using var doc = JsonDocument.Parse(res.StdOut);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            var byName = adapters.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                string? dev = entry.TryGetProperty("dev", out var devEl) ? devEl.GetString() : null;
                string? dst = entry.TryGetProperty("dst", out var dstEl) ? dstEl.GetString() : null;
                int metric = entry.TryGetProperty("metric", out var mEl) && mEl.ValueKind == JsonValueKind.Number
                    ? mEl.GetInt32()
                    : 0;

                if (string.IsNullOrWhiteSpace(dev) || !byName.TryGetValue(dev, out var adapter))
                    continue;

                if (!adapter.Ipv4Metric.HasValue || metric < adapter.Ipv4Metric.Value)
                    adapter.Ipv4Metric = metric;

                if (dst is "255.255.255.255" or "255.255.255.255/32")
                    state.BroadcastRoutes.BroadcastInterfaceIndex ??= adapter.InterfaceIndex;
                else if (dst is "224.0.0.0/4")
                    state.BroadcastRoutes.MulticastInterfaceIndex ??= adapter.InterfaceIndex;
            }
        }
        catch { }
    }

    private static Task<ProcessRunResult> RunPrivilegedLinuxAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (Environment.UserName == "root")
            return ProcessRunner.RunAsync(fileName, args, 15000, ct);

        var pkArgs = new List<string>(args.Count + 1) { fileName };
        pkArgs.AddRange(args);
        return ProcessRunner.RunAsync("pkexec", pkArgs, 20000, ct);
    }

    private static string ShellEscape(string s) =>
        "'" + s.Replace("'", "'\\''") + "'";
}
