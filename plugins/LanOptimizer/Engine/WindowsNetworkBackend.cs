using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Models;

namespace LanOptimizer.Engine;

/// <summary>
/// Windows 平台联机优化后端：通过单次批处理 PowerShell（UTF-8 JSON）完成网卡跃点、专用网络、
/// 网络发现服务、防火墙放行、广播/组播路由及低延迟网络栈调优，100% 语言无关（中英文系统通用）。
/// </summary>
public sealed class WindowsNetworkBackend : ISystemNetworkBackend
{
    public const string IcmpRuleName = "EasyTier-LanOptimizer-ICMPv4";
    public const string SmbBlockTcpRuleName = "EasyTier-LanOptimizer-BlockSMB-TCP";
    public const string SmbBlockUdpRuleName = "EasyTier-LanOptimizer-BlockSMB-UDP";
    public const string GameRulePrefix = "EasyTier-LanOptimizer-Game-";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string PlatformName => "windows";
    public bool SupportsWindowsFeatures => true;

    public async Task<SystemNetworkState> InspectAsync(
        IReadOnlyList<HostNetworkStatus> hostNetworks,
        string? primaryAdapterId,
        string? preferredPhysicalAdapterId = null,
        CancellationToken ct = default)
    {
        var state = new SystemNetworkState
        {
            Platform = PlatformName,
            CollectedAtUtc = DateTimeOffset.UtcNow,
            SmbBlockSupported = true,
            NetworkThrottlingSupported = true
        };

        // 1. 通过 .NET 跨平台 API 快速获取网卡基础信息（GUID、名称、描述、IPv4、网关、Index）
        var adapters = EnumerateBaseAdapters();

        // 2. 单次 PowerShell 批处理采集全部 Windows 网络配置
        WindowsProbeDto? lastProbe = null;
        var res = await ProcessRunner.RunPowerShellAsync(InspectScript, 20000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut))
        {
            try
            {
                lastProbe = ParseInspectJson(res.StdOut);
                ApplyWindowsProbe(state, adapters, lastProbe);
            }
            catch (Exception ex)
            {
                state.DiagnosticError = $"解析系统网络状态失败: {ex.Message}";
            }
        }
        else
        {
            state.DiagnosticError = string.IsNullOrWhiteSpace(res.StdErr)
                ? $"读取系统网络状态失败（退出码 {res.ExitCode}）"
                : res.StdErr.Trim();
        }

        // 3. 网卡分类、过滤系统伪接口/隐藏/未连接噪声网卡，并按优先级排序（EasyTier -> 物理 -> 冲突虚拟 -> 其他虚拟）
        AdapterClassifier.ClassifyAll(adapters, hostNetworks);
        adapters = FilterEffectiveAdapters(adapters, lastProbe, primaryAdapterId, preferredPhysicalAdapterId);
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

        // 4. 结合主网卡计算广播/组播路由与 SMB 共享拦截覆盖状态
        var primary = AdapterClassifier.ResolvePrimaryAdapter(state.Adapters, primaryAdapterId);
        FinalizeBroadcastRouteSummary(state, primary);
        if (state.SmbBlockedOnEasyTier && primary is not null && primary.Kind == AdapterKind.EasyTier)
        {
            state.SmbBlockedOnEasyTier = state.SmbBlockedInterfaces.Contains(primary.Name, StringComparer.OrdinalIgnoreCase);
        }

        return state;
    }

    public async Task<OperationResult> ApplyMetricsAsync(
        IReadOnlyList<MetricAdjustment> plan,
        bool includeIpv6,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        if (plan.Count == 0)
            return new OperationResult(false, "没有可调整跃点的网卡");

        // 首次修改前保留原始快照
        foreach (var item in plan)
        {
            if (item.Adapter.InterfaceIndex <= 0) continue;
            if (!snapshot.AdapterMetrics.Any(m => m.InterfaceIndex == item.Adapter.InterfaceIndex))
            {
                snapshot.AdapterMetrics.Add(new AdapterMetricSnapshot
                {
                    InterfaceIndex = item.Adapter.InterfaceIndex,
                    InterfaceId = item.Adapter.Id,
                    AdapterName = item.Adapter.Name,
                    Ipv4AutomaticMetric = item.Adapter.Ipv4AutomaticMetric,
                    Ipv4Metric = item.Adapter.Ipv4Metric,
                    Ipv6AutomaticMetric = item.Adapter.Ipv6AutomaticMetric,
                    Ipv6Metric = item.Adapter.Ipv6Metric
                });
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("$errors = @()");
        foreach (var item in plan)
        {
            if (item.Adapter.InterfaceIndex <= 0) continue;
            int idx = item.Adapter.InterfaceIndex;
            int metric = item.TargetMetric;
            sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {idx} -AddressFamily IPv4 -InterfaceMetric {metric} -ErrorAction Stop }} catch {{ $errors += \"IPv4#{idx}: $($_.Exception.Message)\" }}");
            if (includeIpv6 && item.Adapter.Ipv6Metric.HasValue)
            {
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {idx} -AddressFamily IPv6 -InterfaceMetric {metric} -ErrorAction Stop }} catch {{ }}");
            }
        }
        sb.AppendLine("if ($errors.Count -gt 0) { Write-Error ($errors -join '; '); exit 1 }");

        var res = await ProcessRunner.RunPowerShellAsync(sb.ToString(), 15000, ct).ConfigureAwait(false);
        return res.ExitCode == 0
            ? new OperationResult(true, $"已优化 {plan.Count} 张网卡的跃点优先级")
            : new OperationResult(false, FormatError("设置跃点失败", res));
    }

    public async Task<OperationResult> SetPrivateNetworkAsync(
        AdapterInfo adapter,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        if (adapter.InterfaceIndex <= 0)
            return new OperationResult(false, "主网卡索引无效");

        if (!string.Equals(adapter.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase) &&
            !snapshot.NetworkCategories.Any(c => c.InterfaceIndex == adapter.InterfaceIndex))
        {
            snapshot.NetworkCategories.Add(new NetworkCategorySnapshot
            {
                InterfaceIndex = adapter.InterfaceIndex,
                AdapterName = adapter.Name,
                OriginalCategory = string.IsNullOrWhiteSpace(adapter.NetworkCategory) ? "Public" : adapter.NetworkCategory
            });
        }

        string script = $"Set-NetConnectionProfile -InterfaceIndex {adapter.InterfaceIndex} -NetworkCategory Private -ErrorAction Stop";
        var res = await ProcessRunner.RunPowerShellAsync(script, 15000, ct).ConfigureAwait(false);
        return res.ExitCode == 0
            ? new OperationResult(true, $"已将 {adapter.DisplayName} 设为专用网络")
            : new OperationResult(false, FormatError("设置专用网络失败", res));
    }

    public async Task<OperationResult> OptimizeDiscoveryAsync(
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        const string script = $$"""
            $svcNames = @('FDResPub', 'fdPHost', 'SSDPSRV', 'upnphost')
            foreach ($name in $svcNames) {
                $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
                if ($null -ne $svc) {
                    if ($svc.StartType -eq 'Disabled') {
                        Set-Service -Name $name -StartupType Manual -ErrorAction SilentlyContinue
                    }
                    if ($svc.Status -ne 'Running') {
                        Start-Service -Name $name -ErrorAction SilentlyContinue
                    }
                }
            }
            # 语言无关：按系统资源组名启用“网络发现”专用防火墙规则
            $discRules = Get-NetFirewallRule -Group '@FirewallAPI.dll,-32752' -ErrorAction SilentlyContinue
            if ($discRules) {
                $discRules | Enable-NetFirewallRule -ErrorAction SilentlyContinue
            } else {
                netsh advfirewall firewall set rule group="Network Discovery" new enable=Yes 2>$null | Out-Null
            }
            # 启用系统自带 ICMPv4 回显规则，并额外确保插件托管的 ICMP 放行规则存在
            Get-NetFirewallRule -Name 'FPS-ICMP4-ERQ-In' -ErrorAction SilentlyContinue | Enable-NetFirewallRule -ErrorAction SilentlyContinue
            $customIcmp = Get-NetFirewallRule -Name '{{IcmpRuleName}}' -ErrorAction SilentlyContinue
            if (-not $customIcmp) {
                New-NetFirewallRule -Name '{{IcmpRuleName}}' -DisplayName 'EasyTier 联机优化 - ICMPv4 (Ping)' -Protocol ICMPv4 -IcmpType 8 -Direction Inbound -Action Allow -Profile Private,Domain -ErrorAction SilentlyContinue | Out-Null
            } else {
                Enable-NetFirewallRule -Name '{{IcmpRuleName}}' -ErrorAction SilentlyContinue
            }
            """;

        var res = await ProcessRunner.RunPowerShellAsync(script, 20000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.FirewallDiscoveryModified = true;
            snapshot.FirewallIcmpModified = true;
            return new OperationResult(true, "已启动网络发现服务并放行防火墙规则与 Ping");
        }
        return new OperationResult(false, FormatError("修复网络发现失败", res));
    }

    public async Task<OperationResult> FixBroadcastMulticastRoutesAsync(
        AdapterInfo primaryAdapter,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        if (primaryAdapter.InterfaceIndex <= 0)
            return new OperationResult(false, "主网卡索引无效");

        int idx = primaryAdapter.InterfaceIndex;
        string script = $$"""
            # 清理旧版本可能遗留的 10.0.0.0/8 宽泛路由，避免误伤校园网/内网/代理 Fake-IP
            Get-NetRoute -DestinationPrefix '10.0.0.0/8' -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                Where-Object { $_.NextHop -eq '0.0.0.0' } |
                ForEach-Object { Remove-NetRoute -DestinationPrefix '10.0.0.0/8' -InterfaceIndex $_.InterfaceIndex -NextHop 0.0.0.0 -Confirm:$false -ErrorAction SilentlyContinue }
            foreach ($prefix in @('255.255.255.255/32', '224.0.0.0/4')) {
                $existing = Get-NetRoute -DestinationPrefix $prefix -InterfaceIndex {{idx}} -AddressFamily IPv4 -ErrorAction SilentlyContinue
                if ($existing) {
                    Set-NetRoute -DestinationPrefix $prefix -InterfaceIndex {{idx}} -AddressFamily IPv4 -RouteMetric 1 -ErrorAction SilentlyContinue
                } else {
                    New-NetRoute -DestinationPrefix $prefix -InterfaceIndex {{idx}} -NextHop 0.0.0.0 -RouteMetric 1 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
                }
            }
            """;

        var res = await ProcessRunner.RunPowerShellAsync(script, 15000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            foreach (var prefix in new[] { "255.255.255.255/32", "224.0.0.0/4" })
            {
                if (!snapshot.RoutesAdded.Any(r => r.DestinationPrefix == prefix && r.InterfaceIndex == idx))
                {
                    snapshot.RoutesAdded.Add(new RouteSnapshot
                    {
                        DestinationPrefix = prefix,
                        InterfaceIndex = idx,
                        InterfaceName = primaryAdapter.Name
                    });
                }
            }
            return new OperationResult(true, $"已将广播与组播路由优先指向 {primaryAdapter.DisplayName}");
        }
        return new OperationResult(false, FormatError("修复广播/组播路由失败", res));
    }

    public async Task<OperationResult> ApplyProxyBypassRouteAsync(
        AdapterInfo primaryAdapter,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        if (primaryAdapter.InterfaceIndex <= 0)
            return new OperationResult(false, "联机网卡索引无效");

        const string prefix = "10.0.0.0/8";
        int idx = primaryAdapter.InterfaceIndex;
        string script = $$"""
            $prefix = '{{prefix}}'
            # 清理之前可能绑定在其他接口上的 10.0.0.0/8 绕过路由（仅删 NextHop 为 0.0.0.0 的直连路由，不碰用户物理网关静态路由）
            Get-NetRoute -DestinationPrefix $prefix -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                Where-Object { $_.NextHop -eq '0.0.0.0' -and $_.InterfaceIndex -ne {{idx}} } |
                ForEach-Object { Remove-NetRoute -DestinationPrefix $prefix -InterfaceIndex $_.InterfaceIndex -NextHop 0.0.0.0 -Confirm:$false -ErrorAction SilentlyContinue }
            $existing = Get-NetRoute -DestinationPrefix $prefix -InterfaceIndex {{idx}} -AddressFamily IPv4 -ErrorAction SilentlyContinue
            if ($existing) {
                Set-NetRoute -DestinationPrefix $prefix -InterfaceIndex {{idx}} -AddressFamily IPv4 -RouteMetric 1 -ErrorAction SilentlyContinue
            } else {
                New-NetRoute -DestinationPrefix $prefix -InterfaceIndex {{idx}} -NextHop 0.0.0.0 -RouteMetric 1 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
            }
            """;

        var res = await ProcessRunner.RunPowerShellAsync(script, 15000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.RoutesAdded.RemoveAll(r => r.DestinationPrefix == prefix && r.InterfaceIndex != idx);
            if (!snapshot.RoutesAdded.Any(r => r.DestinationPrefix == prefix && r.InterfaceIndex == idx))
            {
                snapshot.RoutesAdded.Add(new RouteSnapshot
                {
                    DestinationPrefix = prefix,
                    InterfaceIndex = idx,
                    InterfaceName = primaryAdapter.Name
                });
            }
            return new OperationResult(true, $"已添加 10.0.0.0/8 绕过路由指向 {primaryAdapter.DisplayName}（自动跳过 Clash/代理 TUN）");
        }
        return new OperationResult(false, FormatError("添加代理 TUN 绕过路由失败", res));
    }

    public async Task<OperationResult> AddGameFirewallRuleAsync(string exePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return new OperationResult(false, "程序路径不能为空");

        string fullPath;
        try { fullPath = Path.GetFullPath(exePath.Trim()); }
        catch { return new OperationResult(false, "程序路径格式无效"); }

        if (!File.Exists(fullPath))
            return new OperationResult(false, "未找到指定的游戏程序文件");

        string fileName = Path.GetFileNameWithoutExtension(fullPath);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToLowerInvariant())))[..10];
        string baseRuleName = GameRulePrefix + hash;
        string displayIn = $"EasyTier 联机放行 - {fileName} (入站)";
        string displayOut = $"EasyTier 联机放行 - {fileName} (出站)";

        string script = $$"""
            $prog = {{ProcessRunner.EscapePsSingleQuoted(fullPath)}}
            $inName = {{ProcessRunner.EscapePsSingleQuoted(baseRuleName + "-In")}}
            $outName = {{ProcessRunner.EscapePsSingleQuoted(baseRuleName + "-Out")}}
            Remove-NetFirewallRule -Name $inName -ErrorAction SilentlyContinue
            Remove-NetFirewallRule -Name $outName -ErrorAction SilentlyContinue
            New-NetFirewallRule -Name $inName -DisplayName {{ProcessRunner.EscapePsSingleQuoted(displayIn)}} -Direction Inbound -Action Allow -Program $prog -Profile Any -ErrorAction Stop | Out-Null
            New-NetFirewallRule -Name $outName -DisplayName {{ProcessRunner.EscapePsSingleQuoted(displayOut)}} -Direction Outbound -Action Allow -Program $prog -Profile Any -ErrorAction Stop | Out-Null
            """;

        var res = await ProcessRunner.RunPowerShellAsync(script, 15000, ct).ConfigureAwait(false);
        return res.ExitCode == 0
            ? new OperationResult(true, $"已放行 {fileName} 的防火墙出入站")
            : new OperationResult(false, FormatError("添加防火墙规则失败", res));
    }

    public async Task<OperationResult> RemoveGameFirewallRuleAsync(string ruleName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ruleName) || !ruleName.StartsWith(GameRulePrefix, StringComparison.OrdinalIgnoreCase))
            return new OperationResult(false, "仅允许移除本插件创建的防火墙规则");

        string baseName = ruleName.EndsWith("-In", StringComparison.OrdinalIgnoreCase)
            ? ruleName[..^3]
            : ruleName.EndsWith("-Out", StringComparison.OrdinalIgnoreCase)
                ? ruleName[..^4]
                : ruleName;

        string script = $$"""
            Remove-NetFirewallRule -Name {{ProcessRunner.EscapePsSingleQuoted(baseName + "-In")}} -ErrorAction SilentlyContinue
            Remove-NetFirewallRule -Name {{ProcessRunner.EscapePsSingleQuoted(baseName + "-Out")}} -ErrorAction SilentlyContinue
            """;

        var res = await ProcessRunner.RunPowerShellAsync(script, 15000, ct).ConfigureAwait(false);
        return res.ExitCode == 0
            ? new OperationResult(true, "已移除该游戏防火墙规则")
            : new OperationResult(false, FormatError("移除防火墙规则失败", res));
    }

    public async Task<OperationResult> SetSmbBlockOnEasyTierAsync(
        IReadOnlyList<AdapterInfo> easyTierAdapters,
        bool enable,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        if (!enable)
        {
            const string removeScript = $$"""
                Remove-NetFirewallRule -Name '{{SmbBlockTcpRuleName}}' -ErrorAction SilentlyContinue
                Remove-NetFirewallRule -Name '{{SmbBlockUdpRuleName}}' -ErrorAction SilentlyContinue
                """;
            var remRes = await ProcessRunner.RunPowerShellAsync(removeScript, 15000, ct).ConfigureAwait(false);
            if (remRes.ExitCode == 0)
            {
                snapshot.FirewallSmbBlockModified = false;
                return new OperationResult(true, "已解除 EasyTier 虚拟网卡的文件/打印机共享拦截");
            }
            return new OperationResult(false, FormatError("解除共享拦截失败", remRes));
        }

        var aliases = easyTierAdapters
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .Select(a => a.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (aliases.Count == 0)
            return new OperationResult(false, "未检测到 EasyTier 虚拟网卡");

        string aliasArray = "@(" + string.Join(", ", aliases.Select(ProcessRunner.EscapePsSingleQuoted)) + ")";
        string addScript = $$"""
            $aliases = {{aliasArray}}
            Remove-NetFirewallRule -Name '{{SmbBlockTcpRuleName}}' -ErrorAction SilentlyContinue
            Remove-NetFirewallRule -Name '{{SmbBlockUdpRuleName}}' -ErrorAction SilentlyContinue
            New-NetFirewallRule -Name '{{SmbBlockTcpRuleName}}' -DisplayName 'EasyTier 联机优化 - 阻止虚拟网文件/打印机共享 (TCP)' -Direction Inbound -Action Block -Protocol TCP -LocalPort @('445','139') -InterfaceAlias $aliases -Profile Any -ErrorAction Stop | Out-Null
            New-NetFirewallRule -Name '{{SmbBlockUdpRuleName}}' -DisplayName 'EasyTier 联机优化 - 阻止虚拟网文件/打印机共享 (UDP)' -Direction Inbound -Action Block -Protocol UDP -LocalPort @('137','138') -InterfaceAlias $aliases -Profile Any -ErrorAction Stop | Out-Null
            """;

        var res = await ProcessRunner.RunPowerShellAsync(addScript, 15000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.FirewallSmbBlockModified = true;
            return new OperationResult(true, "已仅对 EasyTier 虚拟网卡拦截文件/打印机共享（不影响本地物理网络）");
        }
        return new OperationResult(false, FormatError("设置虚拟网共享拦截失败", res));
    }

    public async Task<OperationResult> ApplyNetworkStackTweaksAsync(
        IReadOnlyList<AdapterInfo> targetAdapters,
        bool disableNagle,
        bool disableThrottling,
        OptimizerSnapshot snapshot,
        CancellationToken ct = default)
    {
        var validGuids = targetAdapters
            .Where(a => a is not null && IsGuidLike(a.Id))
            .Select(a => a.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("$out = [ordered]@{ nagle_origs = @(); throttle_orig = $null }");

        // 1. Nagle 算法（作用于选中的联机虚拟网卡与首选物理网卡）
        foreach (var guid in validGuids)
        {
            string regPath = $"HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\{guid}";
            bool needSnapshot = !snapshot.NagleEntries.Any(n => string.Equals(n.InterfaceGuid, guid, StringComparison.OrdinalIgnoreCase));

            sb.AppendLine($"$np = {ProcessRunner.EscapePsSingleQuoted(regPath)}");
            sb.AppendLine("if (Test-Path $np) {");
            sb.AppendLine("  $item = Get-ItemProperty -Path $np -ErrorAction SilentlyContinue");
            if (needSnapshot)
            {
                sb.AppendLine("  $hasAck = $null -ne $item.PSObject.Properties['TcpAckFrequency']");
                sb.AppendLine("  $hasNoDelay = $null -ne $item.PSObject.Properties['TCPNoDelay']");
                sb.AppendLine("  $out.nagle_origs += [ordered]@{ guid = " + ProcessRunner.EscapePsSingleQuoted(guid) + "; has_ack = $hasAck; ack = if ($hasAck) { [int]$item.TcpAckFrequency } else { $null }; has_nodelay = $hasNoDelay; nodelay = if ($hasNoDelay) { [int]$item.TCPNoDelay } else { $null } }");
            }

            if (disableNagle)
            {
                sb.AppendLine("  New-ItemProperty -Path $np -Name 'TcpAckFrequency' -Value 1 -PropertyType DWord -Force | Out-Null");
                sb.AppendLine("  New-ItemProperty -Path $np -Name 'TCPNoDelay' -Value 1 -PropertyType DWord -Force | Out-Null");
            }
            else
            {
                var orig = snapshot.NagleEntries.FirstOrDefault(n => string.Equals(n.InterfaceGuid, guid, StringComparison.OrdinalIgnoreCase));
                AppendRestoreNaglePs(sb, orig, "$np");
            }
            sb.AppendLine("}");
        }

        // 2. NetworkThrottlingIndex
        const string mmPath = @"HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
        sb.AppendLine($"$mp = {ProcessRunner.EscapePsSingleQuoted(mmPath)}");
        sb.AppendLine("if (Test-Path $mp) {");
        sb.AppendLine("  $mitem = Get-ItemProperty -Path $mp -ErrorAction SilentlyContinue");
        if (snapshot.Throttling is null)
        {
            sb.AppendLine("  $hasThr = $null -ne $mitem.PSObject.Properties['NetworkThrottlingIndex']");
            sb.AppendLine("  $out.throttle_orig = [ordered]@{ has_val = $hasThr; val = if ($hasThr) { [long]([uint32]$mitem.NetworkThrottlingIndex) } else { $null } }");
        }
        if (disableThrottling)
        {
            sb.AppendLine("  New-ItemProperty -Path $mp -Name 'NetworkThrottlingIndex' -Value ([int]-1) -PropertyType DWord -Force | Out-Null");
        }
        else
        {
            AppendRestoreThrottlingPs(sb, snapshot.Throttling, "$mp");
        }
        sb.AppendLine("}");
        sb.AppendLine("$out | ConvertTo-Json -Depth 5 -Compress");

        var res = await ProcessRunner.RunPowerShellAsync(sb.ToString(), 15000, ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
            return new OperationResult(false, FormatError("应用低延迟网络栈调优失败", res));

        // 写回快照
        try
        {
            using var doc = JsonDocument.Parse(ExtractJsonObject(res.StdOut));
            if (disableNagle && doc.RootElement.TryGetProperty("nagle_origs", out var nArr) && nArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var nEl in nArr.EnumerateArray())
                {
                    if (nEl.ValueKind != JsonValueKind.Object) continue;
                    string guid = nEl.GetProperty("guid").GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(guid) && !snapshot.NagleEntries.Any(n => string.Equals(n.InterfaceGuid, guid, StringComparison.OrdinalIgnoreCase)))
                    {
                        snapshot.NagleEntries.Add(new NagleSnapshot
                        {
                            InterfaceGuid = guid,
                            HadTcpAckFrequency = nEl.GetProperty("has_ack").GetBoolean(),
                            OriginalTcpAckFrequency = nEl.GetProperty("ack").ValueKind == JsonValueKind.Number ? nEl.GetProperty("ack").GetInt32() : null,
                            HadTcpNoDelay = nEl.GetProperty("has_nodelay").GetBoolean(),
                            OriginalTcpNoDelay = nEl.GetProperty("nodelay").ValueKind == JsonValueKind.Number ? nEl.GetProperty("nodelay").GetInt32() : null
                        });
                    }
                }
            }
            else if (!disableNagle && validGuids.Count > 0)
            {
                var guidSet = new HashSet<string>(validGuids, StringComparer.OrdinalIgnoreCase);
                snapshot.NagleEntries.RemoveAll(n => guidSet.Contains(n.InterfaceGuid));
            }

            if (disableThrottling && snapshot.Throttling is null && doc.RootElement.TryGetProperty("throttle_orig", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
            {
                snapshot.Throttling = new ThrottlingSnapshot
                {
                    HadValue = tEl.GetProperty("has_val").GetBoolean(),
                    OriginalValue = tEl.GetProperty("val").ValueKind == JsonValueKind.Number ? tEl.GetProperty("val").GetInt64() : null
                };
            }
            else if (!disableThrottling)
            {
                snapshot.Throttling = null;
            }
        }
        catch
        {
            // 快照解析失败不阻断成功提示
        }

        return new OperationResult(true, "已更新低延迟网络栈调优设置");
    }

    public async Task<OperationResult> RestoreMetricsAsync(OptimizerSnapshot snapshot, CancellationToken ct = default)
    {
        if (snapshot.AdapterMetrics.Count == 0)
            return new OperationResult(true, "当前没有需要恢复的跃点修改");

        var sb = new StringBuilder();
        foreach (var m in snapshot.AdapterMetrics)
        {
            if (m.InterfaceIndex <= 0) continue;
            if (m.Ipv4AutomaticMetric == true)
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction Stop }} catch {{ }}");
            else if (m.Ipv4Metric is int v4)
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv4 -InterfaceMetric {v4} -ErrorAction Stop }} catch {{ }}");

            if (m.Ipv6AutomaticMetric == true)
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv6 -AutomaticMetric Enabled -ErrorAction Stop }} catch {{ }}");
            else if (m.Ipv6Metric is int v6)
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv6 -InterfaceMetric {v6} -ErrorAction Stop }} catch {{ }}");
        }

        var res = await ProcessRunner.RunPowerShellAsync(sb.ToString(), 15000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.AdapterMetrics.Clear();
            return new OperationResult(true, "已恢复所有网卡原有跃点设置");
        }
        return new OperationResult(false, FormatError("恢复跃点失败", res));
    }

    public async Task<OperationResult> RestorePrivateAndSmbAsync(OptimizerSnapshot snapshot, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        foreach (var c in snapshot.NetworkCategories)
        {
            if (c.InterfaceIndex <= 0) continue;
            string cat = c.OriginalCategory is "Private" or "Public" ? c.OriginalCategory : "Public";
            sb.AppendLine($"try {{ Set-NetConnectionProfile -InterfaceIndex {c.InterfaceIndex} -NetworkCategory {cat} -ErrorAction SilentlyContinue }} catch {{ }}");
        }
        sb.AppendLine($"Remove-NetFirewallRule -Name {ProcessRunner.EscapePsSingleQuoted(SmbBlockTcpRuleName)} -ErrorAction SilentlyContinue");
        sb.AppendLine($"Remove-NetFirewallRule -Name {ProcessRunner.EscapePsSingleQuoted(SmbBlockUdpRuleName)} -ErrorAction SilentlyContinue");

        var res = await ProcessRunner.RunPowerShellAsync(sb.ToString(), 15000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.NetworkCategories.Clear();
            snapshot.FirewallSmbBlockModified = false;
            return new OperationResult(true, "已恢复专用网络配置并解除虚拟网共享拦截");
        }
        return new OperationResult(false, FormatError("恢复专用网络与共享隔离失败", res));
    }

    public async Task<OperationResult> RestoreDiscoveryAsync(OptimizerSnapshot snapshot, CancellationToken ct = default)
    {
        string script = $"Remove-NetFirewallRule -Name {ProcessRunner.EscapePsSingleQuoted(IcmpRuleName)} -ErrorAction SilentlyContinue";
        var res = await ProcessRunner.RunPowerShellAsync(script, 15000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.FirewallDiscoveryModified = false;
            snapshot.FirewallIcmpModified = false;
            return new OperationResult(true, "已移除插件添加的 ICMP 放行规则");
        }
        return new OperationResult(false, FormatError("恢复网络发现规则失败", res));
    }

    public async Task<OperationResult> RestoreRoutesAsync(OptimizerSnapshot snapshot, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        foreach (var r in snapshot.RoutesAdded)
        {
            if (r.InterfaceIndex <= 0 || string.IsNullOrWhiteSpace(r.DestinationPrefix)) continue;
            sb.AppendLine($"Remove-NetRoute -DestinationPrefix {ProcessRunner.EscapePsSingleQuoted(r.DestinationPrefix)} -InterfaceIndex {r.InterfaceIndex} -NextHop 0.0.0.0 -Confirm:$false -ErrorAction SilentlyContinue");
        }
        if (sb.Length == 0)
            return new OperationResult(true, "当前没有需要恢复的广播/组播路由");

        var res = await ProcessRunner.RunPowerShellAsync(sb.ToString(), 15000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.RoutesAdded.Clear();
            return new OperationResult(true, "已恢复广播与组播路由设置");
        }
        return new OperationResult(false, FormatError("恢复广播/组播路由失败", res));
    }

    public async Task<OperationResult> RestoreAllAsync(OptimizerSnapshot snapshot, CancellationToken ct = default)
    {
        if (!snapshot.HasAnyChanges)
            return new OperationResult(true, "当前没有需要还原的系统修改");

        var sb = new StringBuilder();
        sb.AppendLine("$errors = @()");

        // 1. 还原网卡跃点
        foreach (var m in snapshot.AdapterMetrics)
        {
            if (m.InterfaceIndex <= 0) continue;
            if (m.Ipv4AutomaticMetric == true)
            {
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction Stop }} catch {{ }}");
            }
            else if (m.Ipv4Metric is int v4)
            {
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv4 -InterfaceMetric {v4} -ErrorAction Stop }} catch {{ }}");
            }

            if (m.Ipv6AutomaticMetric == true)
            {
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv6 -AutomaticMetric Enabled -ErrorAction Stop }} catch {{ }}");
            }
            else if (m.Ipv6Metric is int v6)
            {
                sb.AppendLine($"try {{ Set-NetIPInterface -InterfaceIndex {m.InterfaceIndex} -AddressFamily IPv6 -InterfaceMetric {v6} -ErrorAction Stop }} catch {{ }}");
            }
        }

        // 2. 还原网络类别
        foreach (var c in snapshot.NetworkCategories)
        {
            if (c.InterfaceIndex <= 0) continue;
            string cat = c.OriginalCategory is "Private" or "Public" ? c.OriginalCategory : "Public";
            sb.AppendLine($"try {{ Set-NetConnectionProfile -InterfaceIndex {c.InterfaceIndex} -NetworkCategory {cat} -ErrorAction SilentlyContinue }} catch {{ }}");
        }

        // 3. 移除插件添加的广播/组播路由
        foreach (var r in snapshot.RoutesAdded)
        {
            if (r.InterfaceIndex <= 0 || string.IsNullOrWhiteSpace(r.DestinationPrefix)) continue;
            sb.AppendLine($"Remove-NetRoute -DestinationPrefix {ProcessRunner.EscapePsSingleQuoted(r.DestinationPrefix)} -InterfaceIndex {r.InterfaceIndex} -NextHop 0.0.0.0 -Confirm:$false -ErrorAction SilentlyContinue");
        }

        // 4. 还原 Nagle
        foreach (var n in snapshot.NagleEntries)
        {
            if (!IsGuidLike(n.InterfaceGuid)) continue;
            string regPath = $"HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\{n.InterfaceGuid}";
            sb.AppendLine($"$np = {ProcessRunner.EscapePsSingleQuoted(regPath)}");
            sb.AppendLine("if (Test-Path $np) {");
            AppendRestoreNaglePs(sb, n, "$np");
            sb.AppendLine("}");
        }

        // 5. 还原 NetworkThrottlingIndex
        if (snapshot.Throttling is not null)
        {
            const string mmPath = @"HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            sb.AppendLine($"$mp = {ProcessRunner.EscapePsSingleQuoted(mmPath)}");
            sb.AppendLine("if (Test-Path $mp) {");
            AppendRestoreThrottlingPs(sb, snapshot.Throttling, "$mp");
            sb.AppendLine("}");
        }

        // 6. 移除插件创建的 ICMP / SMB 隔离规则
        if (snapshot.FirewallIcmpModified)
        {
            sb.AppendLine($"Remove-NetFirewallRule -Name {ProcessRunner.EscapePsSingleQuoted(IcmpRuleName)} -ErrorAction SilentlyContinue");
        }
        if (snapshot.FirewallSmbBlockModified)
        {
            sb.AppendLine($"Remove-NetFirewallRule -Name {ProcessRunner.EscapePsSingleQuoted(SmbBlockTcpRuleName)} -ErrorAction SilentlyContinue");
            sb.AppendLine($"Remove-NetFirewallRule -Name {ProcessRunner.EscapePsSingleQuoted(SmbBlockUdpRuleName)} -ErrorAction SilentlyContinue");
        }

        var res = await ProcessRunner.RunPowerShellAsync(sb.ToString(), 20000, ct).ConfigureAwait(false);
        if (res.ExitCode == 0)
        {
            snapshot.AdapterMetrics.Clear();
            snapshot.NetworkCategories.Clear();
            snapshot.RoutesAdded.Clear();
            snapshot.NagleEntries.Clear();
            snapshot.Throttling = null;
            snapshot.FirewallDiscoveryModified = false;
            snapshot.FirewallIcmpModified = false;
            snapshot.FirewallSmbBlockModified = false;
            return new OperationResult(true, "已还原所有记录的系统网络设置");
        }
        return new OperationResult(false, FormatError("还原设置时出现错误", res));
    }

    // ---------------- 内部辅助与 JSON 解析 ----------------

    private static readonly string[] SystemNoiseKeywords =
    [
        "qos packet scheduler",
        "wfp native mac layer",
        "wfp 802.3 mac layer",
        "lightweight filter",
        "filter driver",
        "ndis capture",
        "wan miniport",
        "kernel debug",
        "teredo",
        "6to4",
        "isatap",
        "ip-https",
        "wi-fi direct virtual adapter"
    ];

    internal static bool IsSystemNoiseAdapter(string? name, string? description)
    {
        string combined = $"{name} {description}".ToLowerInvariant();
        foreach (var kw in SystemNoiseKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static List<AdapterInfo> FilterEffectiveAdapters(
        List<AdapterInfo> adapters,
        WindowsProbeDto? probe,
        string? primaryAdapterId,
        string? preferredPhysicalAdapterId = null)
    {
        var visibleSet = probe?.VisibleAdapterIndices is { Count: > 0 } vis
            ? new HashSet<int>(vis.Where(i => i > 0))
            : null;

        var ipv4IfSet = probe?.IpInterfaces is { Count: > 0 } ipIfs
            ? new HashSet<int>(ipIfs
                .Where(i => i.InterfaceIndex > 0 && string.Equals(i.AddressFamily, "IPv4", StringComparison.OrdinalIgnoreCase))
                .Select(i => i.InterfaceIndex))
            : null;

        bool IsPreferred(AdapterInfo a) =>
            (!string.IsNullOrWhiteSpace(primaryAdapterId) &&
             (string.Equals(a.Id, primaryAdapterId, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(a.Name, primaryAdapterId, StringComparison.OrdinalIgnoreCase))) ||
            (!string.IsNullOrWhiteSpace(preferredPhysicalAdapterId) &&
             (string.Equals(a.Id, preferredPhysicalAdapterId, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(a.Name, preferredPhysicalAdapterId, StringComparison.OrdinalIgnoreCase)));

        var candidates = adapters.Where(a =>
        {
            if (a.InterfaceIndex <= 0)
                return false;

            if (IsSystemNoiseAdapter(a.Name, a.Description))
                return false;

            // EasyTier 网卡或用户显式选定的主网卡始终保留
            if (a.Kind == AdapterKind.EasyTier || IsPreferred(a))
                return true;

            // 若 Get-NetAdapter 返回了系统可见网卡列表，过滤掉隐藏伪网卡（如 WAN Miniport / Wi-Fi Direct 等）
            if (visibleSet is not null && !visibleSet.Contains(a.InterfaceIndex))
                return false;

            // 必须具备有效的 IPv4 接口或 IPv4 地址，否则无法参与跃点/路由优化
            if (ipv4IfSet is not null && !ipv4IfSet.Contains(a.InterfaceIndex) && a.Ipv4Addresses.Count == 0)
                return false;

            return true;
        }).ToList();

        // 优先仅保留已连接的活动网卡（以及 EasyTier / 用户选定的主网卡），避免未插线或未启用的蓝牙等网卡干扰列表
        var active = candidates
            .Where(a => a.IsUp || a.Kind == AdapterKind.EasyTier || IsPreferred(a))
            .ToList();

        return active.Count > 0 ? active : candidates;
    }

    private static List<AdapterInfo> EnumerateBaseAdapters()
    {
        var list = new List<AdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            if (IsSystemNoiseAdapter(nic.Name, nic.Description))
                continue;

            int ifIndex = 0;
            var ipv4s = new List<string>();
            bool hasGateway = false;
            try
            {
                var props = nic.GetIPProperties();
                if (nic.Supports(NetworkInterfaceComponent.IPv4))
                {
                    ifIndex = props.GetIPv4Properties()?.Index ?? 0;
                }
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
            catch
            {
                // 某些断开的虚拟适配器可能抛异常，跳过 IP 读取
            }

            // 无有效 IPv4 接口索引的均为 NDIS 过滤驱动 / 纯 IPv6 伪接口，无法进行跃点与路由优化
            if (ifIndex <= 0)
                continue;

            list.Add(new AdapterInfo
            {
                Id = nic.Id,
                InterfaceIndex = ifIndex,
                Name = nic.Name,
                Description = nic.Description,
                Ipv4Addresses = ipv4s,
                HasDefaultGateway = hasGateway,
                IsWireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211,
                IsUp = nic.OperationalStatus == OperationalStatus.Up
            });
        }
        return list;
    }

    internal static WindowsProbeDto ParseInspectJson(string rawOutput)
    {
        string json = ExtractJsonObject(rawOutput);
        return JsonSerializer.Deserialize<WindowsProbeDto>(json, JsonOptions) ?? new WindowsProbeDto();
    }

    private static string ExtractJsonObject(string raw)
    {
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start >= 0 && end > start)
            return raw[start..(end + 1)];
        return raw.Trim();
    }

    private static void ApplyWindowsProbe(SystemNetworkState state, List<AdapterInfo> adapters, WindowsProbeDto probe)
    {
        state.IsElevated = probe.IsElevated;

        var byIdx = adapters.Where(a => a.InterfaceIndex > 0).ToDictionary(a => a.InterfaceIndex);
        foreach (var ipi in probe.IpInterfaces ?? [])
        {
            if (!byIdx.TryGetValue(ipi.InterfaceIndex, out var adapter)) continue;
            if (string.Equals(ipi.AddressFamily, "IPv4", StringComparison.OrdinalIgnoreCase))
            {
                adapter.Ipv4Metric = ipi.InterfaceMetric;
                adapter.Ipv4AutomaticMetric = string.Equals(ipi.AutomaticMetric, "Enabled", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(ipi.AddressFamily, "IPv6", StringComparison.OrdinalIgnoreCase))
            {
                adapter.Ipv6Metric = ipi.InterfaceMetric;
                adapter.Ipv6AutomaticMetric = string.Equals(ipi.AutomaticMetric, "Enabled", StringComparison.OrdinalIgnoreCase);
            }
        }

        foreach (var prof in probe.Profiles ?? [])
        {
            if (byIdx.TryGetValue(prof.InterfaceIndex, out var adapter))
                adapter.NetworkCategory = prof.NetworkCategory;
        }

        var nagleSet = new HashSet<string>(probe.NagleDisabledGuids ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in adapters)
        {
            if (nagleSet.Contains(adapter.Id))
                adapter.NagleDisabled = true;
        }

        state.Discovery = new DiscoveryStatus
        {
            Supported = true,
            Services = (probe.Services ?? []).Select(s => new DiscoveryServiceInfo
            {
                Name = s.Name ?? string.Empty,
                DisplayName = s.DisplayName ?? s.Name ?? string.Empty,
                Running = string.Equals(s.Status, "Running", StringComparison.OrdinalIgnoreCase),
                StartType = s.StartType ?? "Unknown"
            }).ToList(),
            NetworkDiscoveryFirewallEnabled = probe.DiscoveryFirewallEnabled,
            IcmpFirewallEnabled = probe.IcmpFirewallEnabled
        };

        state.BroadcastRoutes = new BroadcastRouteStatus
        {
            Supported = true,
            BroadcastInterfaceIndex = probe.BroadcastInterfaceIndex,
            MulticastInterfaceIndex = probe.MulticastInterfaceIndex,
            EasyTierCidrBypassInterfaceIndex = probe.EasyTierCidrBypassInterfaceIndex
        };

        // 游戏防火墙规则去重（-In / -Out 合并为一条展示）
        var seenGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in probe.GameRules ?? [])
        {
            string baseName = (r.Name ?? string.Empty);
            if (baseName.EndsWith("-In", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^3];
            else if (baseName.EndsWith("-Out", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^4];
            if (!seenGames.Add(baseName)) continue;

            string display = (r.DisplayName ?? baseName)
                .Replace(" (入站)", "", StringComparison.Ordinal)
                .Replace(" (出站)", "", StringComparison.Ordinal);

            state.GameFirewallRules.Add(new GameFirewallRule
            {
                RuleName = baseName,
                DisplayName = display,
                ProgramPath = r.Program ?? string.Empty,
                Enabled = r.Enabled
            });
        }

        state.SmbBlockedOnEasyTier = probe.SmbBlockEnabled;
        state.SmbBlockedInterfaces = probe.SmbBlockedInterfaces ?? [];
        state.NetworkThrottlingRawValue = probe.ThrottlingValue;
        state.NetworkThrottlingDisabled = probe.ThrottlingValue == 0xFFFFFFFFL || probe.ThrottlingValue == -1L;
    }

    private static void FinalizeBroadcastRouteSummary(SystemNetworkState state, AdapterInfo? primary)
    {
        if (!state.BroadcastRoutes.Supported) return;
        if (primary is null)
        {
            state.BroadcastRoutes.Summary = "未选择主网卡";
            return;
        }

        state.BroadcastRoutes.BroadcastMatchesPrimary =
            state.BroadcastRoutes.BroadcastInterfaceIndex == primary.InterfaceIndex;
        state.BroadcastRoutes.MulticastMatchesPrimary =
            state.BroadcastRoutes.MulticastInterfaceIndex == primary.InterfaceIndex;
        state.BroadcastRoutes.EasyTierCidrBypassMatchesPrimary =
            state.BroadcastRoutes.EasyTierCidrBypassInterfaceIndex == primary.InterfaceIndex;

        string bName = ResolveAdapterName(state.Adapters, state.BroadcastRoutes.BroadcastInterfaceIndex);
        string mName = ResolveAdapterName(state.Adapters, state.BroadcastRoutes.MulticastInterfaceIndex);
        state.BroadcastRoutes.Summary = $"全局广播(255.255.255.255) → {bName} · 组播(224.0.0.0/4) → {mName}";
    }

    private static string ResolveAdapterName(IReadOnlyList<AdapterInfo> adapters, int? idx)
    {
        if (idx is null) return "未绑定";
        return adapters.FirstOrDefault(a => a.InterfaceIndex == idx)?.DisplayName ?? $"接口 #{idx}";
    }

    private static bool IsGuidLike(string? s) =>
        !string.IsNullOrWhiteSpace(s) && s.Length >= 32 && s.StartsWith('{') && s.EndsWith('}');

    private static void AppendRestoreNaglePs(StringBuilder sb, NagleSnapshot? orig, string pathVar)
    {
        if (orig is null)
        {
            sb.AppendLine($"  Remove-ItemProperty -Path {pathVar} -Name 'TcpAckFrequency' -ErrorAction SilentlyContinue");
            sb.AppendLine($"  Remove-ItemProperty -Path {pathVar} -Name 'TCPNoDelay' -ErrorAction SilentlyContinue");
            return;
        }

        if (orig.HadTcpAckFrequency && orig.OriginalTcpAckFrequency is int ack)
            sb.AppendLine($"  New-ItemProperty -Path {pathVar} -Name 'TcpAckFrequency' -Value {ack} -PropertyType DWord -Force | Out-Null");
        else
            sb.AppendLine($"  Remove-ItemProperty -Path {pathVar} -Name 'TcpAckFrequency' -ErrorAction SilentlyContinue");

        if (orig.HadTcpNoDelay && orig.OriginalTcpNoDelay is int nd)
            sb.AppendLine($"  New-ItemProperty -Path {pathVar} -Name 'TCPNoDelay' -Value {nd} -PropertyType DWord -Force | Out-Null");
        else
            sb.AppendLine($"  Remove-ItemProperty -Path {pathVar} -Name 'TCPNoDelay' -ErrorAction SilentlyContinue");
    }

    private static void AppendRestoreThrottlingPs(StringBuilder sb, ThrottlingSnapshot? orig, string pathVar)
    {
        if (orig is { HadValue: true, OriginalValue: long v })
            sb.AppendLine($"  New-ItemProperty -Path {pathVar} -Name 'NetworkThrottlingIndex' -Value ([int]{unchecked((int)(uint)v)}) -PropertyType DWord -Force | Out-Null");
        else
            sb.AppendLine($"  Remove-ItemProperty -Path {pathVar} -Name 'NetworkThrottlingIndex' -ErrorAction SilentlyContinue");
    }

    private static string FormatError(string prefix, ProcessRunResult res)
    {
        string detail = string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut.Trim() : res.StdErr.Trim();
        if (detail.Length > 140) detail = detail[..140] + "…";
        return string.IsNullOrWhiteSpace(detail) ? $"{prefix}（退出码 {res.ExitCode}）" : $"{prefix}: {detail}";
    }

    private const string InspectScript = $$"""
        $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        $visibleAdapterIdxs = @(Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { $_.Status -ne 'Not Present' } | ForEach-Object { [int]$_.ifIndex })
        $ipIfs = @(Get-NetIPInterface -ErrorAction SilentlyContinue | ForEach-Object {
            [ordered]@{
                interface_index = [int]$_.InterfaceIndex
                address_family = $_.AddressFamily.ToString()
                interface_metric = [int]$_.InterfaceMetric
                automatic_metric = $_.AutomaticMetric.ToString()
            }
        })
        $profiles = @(Get-NetConnectionProfile -ErrorAction SilentlyContinue | ForEach-Object {
            [ordered]@{
                interface_index = [int]$_.InterfaceIndex
                network_category = $_.NetworkCategory.ToString()
            }
        })
        $svcNames = @('FDResPub', 'fdPHost', 'SSDPSRV', 'upnphost')
        $services = @(foreach ($n in $svcNames) {
            $s = Get-Service -Name $n -ErrorAction SilentlyContinue
            if ($null -ne $s) {
                [ordered]@{
                    name = $s.Name
                    display_name = $s.DisplayName
                    status = $s.Status.ToString()
                    start_type = $s.StartType.ToString()
                }
            }
        })
        $discRules = @(Get-NetFirewallRule -Group '@FirewallAPI.dll,-32752' -ErrorAction SilentlyContinue)
        $discEnabled = ($discRules.Count -gt 0) -and (($discRules | Where-Object { $_.Enabled -eq 'True' }).Count -ge 4)
        $icmpDefault = Get-NetFirewallRule -Name 'FPS-ICMP4-ERQ-In' -ErrorAction SilentlyContinue
        $icmpCustom = Get-NetFirewallRule -Name '{{IcmpRuleName}}' -ErrorAction SilentlyContinue
        $icmpEnabled = (($null -ne $icmpDefault) -and ($icmpDefault.Enabled -eq 'True')) -or (($null -ne $icmpCustom) -and ($icmpCustom.Enabled -eq 'True'))

        $smbTcp = Get-NetFirewallRule -Name '{{SmbBlockTcpRuleName}}' -ErrorAction SilentlyContinue
        $smbUdp = Get-NetFirewallRule -Name '{{SmbBlockUdpRuleName}}' -ErrorAction SilentlyContinue
        $smbEnabled = ($null -ne $smbTcp) -and ($smbTcp.Enabled -eq 'True') -and ($null -ne $smbUdp) -and ($smbUdp.Enabled -eq 'True')
        $smbAliases = @()
        if ($smbEnabled) {
            $ifFilter = $smbTcp | Get-NetFirewallInterfaceFilter -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($null -ne $ifFilter -and $null -ne $ifFilter.InterfaceAlias) {
                $smbAliases = @($ifFilter.InterfaceAlias | Where-Object { $_ -and $_ -ne 'Any' } | ForEach-Object { [string]$_ })
            }
        }

        $bRoute = Get-NetRoute -DestinationPrefix '255.255.255.255/32' -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
        $mRoute = Get-NetRoute -DestinationPrefix '224.0.0.0/4' -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
        $etBypassRoute = Get-NetRoute -DestinationPrefix '10.0.0.0/8' -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object { $_.NextHop -eq '0.0.0.0' } |
            Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1

        $gameRules = @(Get-NetFirewallRule -Name '{{GameRulePrefix}}*' -ErrorAction SilentlyContinue | ForEach-Object {
            $app = $_ | Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue | Select-Object -First 1
            [ordered]@{
                name = $_.Name
                display_name = $_.DisplayName
                program = if ($app) { [string]$app.Program } else { '' }
                enabled = ($_.Enabled -eq 'True')
            }
        })

        $nagleGuids = @()
        $ifRegRoot = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces'
        if (Test-Path $ifRegRoot) {
            foreach ($k in Get-ChildItem $ifRegRoot -ErrorAction SilentlyContinue) {
                $p = Get-ItemProperty -Path $k.PSPath -ErrorAction SilentlyContinue
                if ($p -and $p.TcpAckFrequency -eq 1 -and $p.TCPNoDelay -eq 1) {
                    $nagleGuids += $k.PSChildName
                }
            }
        }

        $thrVal = $null
        $mmPath = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile'
        if (Test-Path $mmPath) {
            $mp = Get-ItemProperty -Path $mmPath -ErrorAction SilentlyContinue
            if ($null -ne $mp -and $null -ne $mp.PSObject.Properties['NetworkThrottlingIndex']) {
                $thrVal = [long]([uint32]$mp.NetworkThrottlingIndex)
            }
        }

        [ordered]@{
            is_elevated = $isAdmin
            visible_adapter_indices = $visibleAdapterIdxs
            ip_interfaces = $ipIfs
            profiles = $profiles
            services = $services
            discovery_firewall_enabled = $discEnabled
            icmp_firewall_enabled = $icmpEnabled
            smb_block_enabled = $smbEnabled
            smb_blocked_interfaces = $smbAliases
            broadcast_interface_index = if ($bRoute) { [int]$bRoute.InterfaceIndex } else { $null }
            multicast_interface_index = if ($mRoute) { [int]$mRoute.InterfaceIndex } else { $null }
            easytier_cidr_bypass_interface_index = if ($etBypassRoute) { [int]$etBypassRoute.InterfaceIndex } else { $null }
            game_rules = $gameRules
            nagle_disabled_guids = $nagleGuids
            throttling_value = $thrVal
        } | ConvertTo-Json -Depth 6 -Compress
        """;

    internal sealed class WindowsProbeDto
    {
        [JsonPropertyName("is_elevated")] public bool IsElevated { get; set; }
        [JsonPropertyName("visible_adapter_indices")] public List<int>? VisibleAdapterIndices { get; set; }
        [JsonPropertyName("ip_interfaces")] public List<IpInterfaceDto>? IpInterfaces { get; set; }
        [JsonPropertyName("profiles")] public List<ProfileDto>? Profiles { get; set; }
        [JsonPropertyName("services")] public List<ServiceDto>? Services { get; set; }
        [JsonPropertyName("discovery_firewall_enabled")] public bool DiscoveryFirewallEnabled { get; set; }
        [JsonPropertyName("icmp_firewall_enabled")] public bool IcmpFirewallEnabled { get; set; }
        [JsonPropertyName("smb_block_enabled")] public bool SmbBlockEnabled { get; set; }
        [JsonPropertyName("smb_blocked_interfaces")] public List<string>? SmbBlockedInterfaces { get; set; }
        [JsonPropertyName("broadcast_interface_index")] public int? BroadcastInterfaceIndex { get; set; }
        [JsonPropertyName("multicast_interface_index")] public int? MulticastInterfaceIndex { get; set; }
        [JsonPropertyName("easytier_cidr_bypass_interface_index")] public int? EasyTierCidrBypassInterfaceIndex { get; set; }
        [JsonPropertyName("game_rules")] public List<GameRuleDto>? GameRules { get; set; }
        [JsonPropertyName("nagle_disabled_guids")] public List<string>? NagleDisabledGuids { get; set; }
        [JsonPropertyName("throttling_value")] public long? ThrottlingValue { get; set; }
    }

    internal sealed class IpInterfaceDto
    {
        [JsonPropertyName("interface_index")] public int InterfaceIndex { get; set; }
        [JsonPropertyName("address_family")] public string? AddressFamily { get; set; }
        [JsonPropertyName("interface_metric")] public int InterfaceMetric { get; set; }
        [JsonPropertyName("automatic_metric")] public string? AutomaticMetric { get; set; }
    }

    internal sealed class ProfileDto
    {
        [JsonPropertyName("interface_index")] public int InterfaceIndex { get; set; }
        [JsonPropertyName("network_category")] public string? NetworkCategory { get; set; }
    }

    internal sealed class ServiceDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("display_name")] public string? DisplayName { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("start_type")] public string? StartType { get; set; }
    }

    internal sealed class GameRuleDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("display_name")] public string? DisplayName { get; set; }
        [JsonPropertyName("program")] public string? Program { get; set; }
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    }
}
