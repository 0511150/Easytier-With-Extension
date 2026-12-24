using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using LanOptimizer.Engine;

namespace LanOptimizer;

internal static class Program
{
    private const string MainMenuId = "main";
    private const string SettingsFile = "settings.json";
    private const string SnapshotFile = "snapshot.json";

    private static readonly object StateLock = new();
    private static readonly SemaphoreSlim OpGate = new(1, 1);
    private static readonly SemaphoreSlim RenderGate = new(1, 1);

    private static JsonFileStore _store = null!;
    private static OptimizerSettings _settings = new();
    private static OptimizerSnapshot _snapshot = new();
    private static ISystemNetworkBackend _backend = null!;

    private static PluginHost? _host;
    private static PluginNotifier? _notices;
    private static List<HostNetworkStatus> _networks = [];
    private static SystemNetworkState _state = new();
    private static ActiveOverlay _overlay = ActiveOverlay.None;
    private static string _manualGamePath = string.Empty;
    private static bool _busy;
    private static bool _hasOptimizedMetricsOnce;
    private static int _renderQueued;
    private static CancellationTokenSource _shutdownCts = new();

    public static async Task Main(string[] args)
    {
        var launch = PluginLaunchArgs.Parse(args, "lan-optimizer");
        _store = new JsonFileStore(launch.DataDirectory, StateLock);
        _settings = _store.Load<OptimizerSettings>(SettingsFile) ?? new OptimizerSettings();
        _settings.Normalize();
        _snapshot = _store.Load<OptimizerSnapshot>(SnapshotFile) ?? new OptimizerSnapshot();

        _backend = new WindowsNetworkBackend();

        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                lock (StateLock) _networks = ev.Networks;
                _ = HandleNetworksChangedAsync();
                return Task.CompletedTask;
            },
            PageOpened = ev =>
            {
                _ = RefreshAllAsync(silent: true);
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MainMenuId, HandleUiActionAsync)
        });

        await _host.ConnectAsync();
        _notices = new PluginNotifier(_host, (_, _) => { });

        _networks = await _host.GetNetworksAsync();

        // 先推送一版初始骨架，再异步完成系统体检，避免启动卡顿
        await RenderAsync();
        await RefreshAllAsync(silent: true);

        await _host.Exited;

        _shutdownCts.Cancel();
        if (_settings.AutoRestoreOnExit && _snapshot.HasAnyChanges)
        {
            using var restoreCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
            try
            {
                await _backend.RestoreAllAsync(_snapshot, restoreCts.Token);
                SaveSnapshot();
            }
            catch { }
        }

        await _host.DisposeAsync();
    }

    // ---------------- 宿主事件与守护 ----------------

    private static async Task HandleNetworksChangedAsync()
    {
        try
        {
            await RefreshAllAsync(silent: true);

            // 若用户启用了自动守护且此前已优化过跃点（或有快照），网卡重建后自动重新应用跃点
            bool shouldGuard;
            lock (StateLock)
            {
                shouldGuard = _settings.AutoGuardMetrics &&
                              (_hasOptimizedMetricsOnce || _snapshot.AdapterMetrics.Count > 0) &&
                              _networks.Any(n => n.Running);
            }

            if (shouldGuard)
            {
                var primary = AdapterClassifier.ResolvePrimaryAdapter(_state.Adapters, _settings.PrimaryAdapterId);
                var primaryPhys = AdapterClassifier.ResolvePrimaryPhysicalAdapter(_state.Adapters, _settings.PreferredPhysicalAdapterId);
                if (primary is not null &&
                    !AdapterClassifier.NeedsPhysicalSelection(_state.Adapters, primaryPhys) &&
                    !AdapterClassifier.IsMetricOptimized(_state.Adapters, primary, primaryPhys, _settings))
                {
                    await RunOperationAsync("自动守护跃点", async ct =>
                    {
                        var plan = AdapterClassifier.BuildMetricPlan(_state.Adapters, primary, primaryPhys, _settings);
                        var res = await _backend.ApplyMetricsAsync(plan, _settings.OptimizeIpv6Metric, _snapshot, ct);
                        SaveSnapshot();
                        return res;
                    }, notifyOnSuccess: true);
                }
            }
        }
        catch { }
    }

    private static async Task RefreshAllAsync(bool silent)
    {
        if (!await OpGate.WaitAsync(0)) return;
        try
        {
            SetBusy(true);
            IReadOnlyList<HostNetworkStatus> nets;
            string? prefId;
            string? prefPhysId;
            lock (StateLock)
            {
                nets = _networks.ToList();
                prefId = _settings.PrimaryAdapterId;
                prefPhysId = _settings.PreferredPhysicalAdapterId;
            }

            var newState = await _backend.InspectAsync(nets, prefId, prefPhysId, _shutdownCts.Token);
            lock (StateLock) _state = newState;

            if (!silent)
            {
                if (!string.IsNullOrWhiteSpace(newState.DiagnosticError))
                    _notices?.Show(newState.DiagnosticError, UiNotifySeverities.Warning);
                else
                    _notices?.Show("联机体检已刷新", UiNotifySeverities.Success);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!silent) _notices?.Show($"刷新失败：{ex.Message}", UiNotifySeverities.Error);
        }
        finally
        {
            SetBusy(false);
            OpGate.Release();
            RequestRender();
        }
    }

    // ---------------- 用户交互处理 ----------------

    private static async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        // 浮层关闭
        if (ev.Action == UiOverlay.DismissAction)
        {
            lock (StateLock) _overlay = ActiveOverlay.None;
            RequestRender();
            return;
        }

        switch (ev.Key)
        {
            case OptimizerUi.KeyPrimaryAdapter when ev.Action == "change":
            {
                string? selected = ParseString(ev.Value);
                if (!string.IsNullOrWhiteSpace(selected))
                {
                    AdapterInfo? target;
                    lock (StateLock) target = _state.Adapters.FirstOrDefault(a => string.Equals(a.Id, selected, StringComparison.OrdinalIgnoreCase));
                    if (target is not null && AdapterClassifier.IsPrimaryBlacklisted(target))
                    {
                        _notices?.Show($"{target.Name} 属于代理 TUN 网卡，已加入联机主网卡黑名单", UiNotifySeverities.Warning);
                        break;
                    }
                }
                lock (StateLock)
                {
                    _settings.PrimaryAdapterId = string.IsNullOrWhiteSpace(selected) ? null : selected;
                    _store.Save(SettingsFile, _settings);
                }
                await RefreshAllAsync(silent: true);
                break;
            }

            case OptimizerUi.KeyPrimaryPhysicalAdapter when ev.Action == "change":
            {
                string? selected = ParseString(ev.Value);
                lock (StateLock)
                {
                    _settings.PreferredPhysicalAdapterId = string.IsNullOrWhiteSpace(selected) ? null : selected;
                    _store.Save(SettingsFile, _settings);
                }
                await RefreshAllAsync(silent: true);
                break;
            }

            case OptimizerUi.KeyAdaptersTable when ev.Action == OptimizerUi.ActionSetPrimary && !string.IsNullOrEmpty(ev.RowId):
            {
                AdapterInfo? target;
                lock (StateLock) target = _state.Adapters.FirstOrDefault(a => string.Equals(a.Id, ev.RowId, StringComparison.OrdinalIgnoreCase));
                if (target is not null && AdapterClassifier.IsPrimaryBlacklisted(target))
                {
                    _notices?.Show($"{target.Name} 属于代理 TUN 网卡，已加入联机主网卡黑名单", UiNotifySeverities.Warning);
                    break;
                }
                lock (StateLock)
                {
                    _settings.PrimaryAdapterId = ev.RowId;
                    _store.Save(SettingsFile, _settings);
                }
                _notices?.Show("已切换联机虚拟网卡", UiNotifySeverities.Info);
                await RefreshAllAsync(silent: true);
                break;
            }

            case OptimizerUi.KeyAdaptersTable when ev.Action == OptimizerUi.ActionSetPrimaryPhysical && !string.IsNullOrEmpty(ev.RowId):
            {
                AdapterInfo? target;
                lock (StateLock) target = _state.Adapters.FirstOrDefault(a => string.Equals(a.Id, ev.RowId, StringComparison.OrdinalIgnoreCase));
                if (target is not null && target.Kind != AdapterKind.Physical)
                {
                    _notices?.Show("首选出口只能绑定物理网卡", UiNotifySeverities.Warning);
                    break;
                }
                lock (StateLock)
                {
                    _settings.PreferredPhysicalAdapterId = ev.RowId;
                    _store.Save(SettingsFile, _settings);
                }
                _notices?.Show("已切换首选物理网卡", UiNotifySeverities.Info);
                await RefreshAllAsync(silent: true);
                break;
            }

            case OptimizerUi.KeyRefresh:
                await RefreshAllAsync(silent: false);
                break;

            case OptimizerUi.KeyOpenFirewall:
                ToggleOverlay(ActiveOverlay.Firewall);
                break;

            case OptimizerUi.KeyOpenSettings:
                ToggleOverlay(ActiveOverlay.Settings);
                break;

            case OptimizerUi.KeyApplyAll:
                await ApplyAllOptimizationsAsync();
                break;

            case OptimizerUi.KeyApplyMetrics:
                await ApplyMetricsOnlyAsync();
                break;

            case OptimizerUi.KeyRestoreAll:
                await RunOperationAsync("一键还原", async ct =>
                {
                    var res = await _backend.RestoreAllAsync(_snapshot, ct);
                    if (res.Ok)
                    {
                        _hasOptimizedMetricsOnce = false;
                        SaveSnapshot();
                    }
                    return res;
                });
                break;

            case OptimizerUi.KeyHealthList or OptimizerUi.KeyHealthTable when ev.Action == OptimizerUi.ActionHealthFix && !string.IsNullOrEmpty(ev.RowId):
                await HandleHealthItemActionAsync(ev.RowId);
                break;

            case OptimizerUi.KeyAddGameExe:
                await PickAndAddGameFirewallRuleAsync();
                break;

            case OptimizerUi.KeyManualGamePath when ev.Action == "change":
                lock (StateLock) _manualGamePath = ParseString(ev.Value) ?? string.Empty;
                break;

            case OptimizerUi.KeyAddGameManual:
                await AddGameFirewallRuleByPathAsync(_manualGamePath);
                break;

            case OptimizerUi.KeyGameRulesTable when ev.Action == OptimizerUi.ActionRemoveGame && !string.IsNullOrEmpty(ev.RowId):
                await RunOperationAsync("移除防火墙规则", ct => _backend.RemoveGameFirewallRuleAsync(ev.RowId, ct));
                break;

            // 高级设置项变更
            case OptimizerUi.KeyPrimaryMetric when ev.Action == "change" && ParseInt(ev.Value) is int pm:
                UpdateSettings(s => s.PrimaryMetric = pm);
                break;

            case OptimizerUi.KeyPhysicalMetric when ev.Action == "change" && ParseInt(ev.Value) is int phm:
                UpdateSettings(s => s.PhysicalMetric = phm);
                break;

            case OptimizerUi.KeySecondaryPhysicalMetric when ev.Action == "change" && ParseInt(ev.Value) is int spm:
                UpdateSettings(s => s.SecondaryPhysicalMetric = spm);
                break;

            case OptimizerUi.KeyOtherMetric when ev.Action == "change" && ParseInt(ev.Value) is int om:
                UpdateSettings(s => s.OtherMetric = om);
                break;

            case OptimizerUi.KeyOptimizeIpv6 when ev.Action == "change" && ParseBool(ev.Value) is bool v6:
                UpdateSettings(s => s.OptimizeIpv6Metric = v6);
                break;

            case OptimizerUi.KeyAutoGuard when ev.Action == "change" && ParseBool(ev.Value) is bool guard:
                UpdateSettings(s => s.AutoGuardMetrics = guard);
                break;

            case OptimizerUi.KeyAutoRestoreExit when ev.Action == "change" && ParseBool(ev.Value) is bool autoRestore:
                UpdateSettings(s => s.AutoRestoreOnExit = autoRestore);
                break;
        }
    }

    private static async Task HandleHealthItemActionAsync(string checkId)
    {
        switch (checkId)
        {
            case "metric":
                await ApplyMetricsOnlyAsync();
                break;
            case "conflicts":
                await BypassConflictsAsync();
                break;
            case "private_profile":
            {
                var primary = GetPrimaryAdapter();
                if (primary is null) { _notices?.Show("请先选择联机网络", UiNotifySeverities.Warning); return; }
                await RunOperationAsync("设置专用网络并隔离共享", async ct =>
                {
                    if (!string.Equals(primary.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase))
                    {
                        var privRes = await _backend.SetPrivateNetworkAsync(primary, _snapshot, ct);
                        if (!privRes.Ok) return privRes;
                    }

                    // 无论此前是否已由主程序“信任网络”设为专用，均随专用网络一并拦截 EasyTier 虚拟网卡的文件/打印机共享
                    var etAdapters = _state.Adapters.Where(a => a.Kind == AdapterKind.EasyTier).ToList();
                    if (etAdapters.Count == 0 && primary.Kind == AdapterKind.EasyTier)
                        etAdapters.Add(primary);
                    if (_state.SmbBlockSupported && etAdapters.Count > 0)
                    {
                        var smbRes = await _backend.SetSmbBlockOnEasyTierAsync(etAdapters, enable: true, _snapshot, ct);
                        SaveSnapshot();
                        return smbRes.Ok
                            ? new OperationResult(true, $"已将 {primary.DisplayName} 设为专用网络并拦截虚拟网文件/打印机共享")
                            : smbRes;
                    }

                    SaveSnapshot();
                    return new OperationResult(true, $"已将 {primary.DisplayName} 设为专用网络");
                });
                break;
            }
            case "discovery":
                await RunOperationAsync("修复网络发现", async ct =>
                {
                    var res = await _backend.OptimizeDiscoveryAsync(_snapshot, ct);
                    SaveSnapshot();
                    return res;
                });
                break;
            case "broadcast_route":
            {
                var primary = GetPrimaryAdapter();
                if (primary is null) { _notices?.Show("请先选择联机网络", UiNotifySeverities.Warning); return; }
                await RunOperationAsync("修复广播路由", async ct =>
                {
                    var res = await _backend.FixBroadcastMulticastRoutesAsync(primary, _snapshot, ct);
                    SaveSnapshot();
                    return res;
                });
                break;
            }
            case "stack_tweaks":
                await ToggleStackTweaksAsync();
                break;
        }
    }

    private static async Task ApplyMetricsOnlyAsync()
    {
        var primary = GetPrimaryAdapter();
        if (primary is null)
        {
            _notices?.Show("请先选择联机网络", UiNotifySeverities.Warning);
            return;
        }
        var primaryPhys = GetPrimaryPhysicalAdapter();
        if (AdapterClassifier.NeedsPhysicalSelection(_state.Adapters, primaryPhys))
        {
            _notices?.Show("检测到多张物理网卡，请先选择首选物理网卡", UiNotifySeverities.Warning);
            return;
        }

        await RunOperationAsync("优化网卡跃点", async ct =>
        {
            var plan = AdapterClassifier.BuildMetricPlan(_state.Adapters, primary, primaryPhys, _settings);
            var res = await _backend.ApplyMetricsAsync(plan, _settings.OptimizeIpv6Metric, _snapshot, ct);
            if (res.Ok)
            {
                _hasOptimizedMetricsOnce = true;
                SaveSnapshot();
            }
            return res;
        });
    }

    private static async Task ApplyAllOptimizationsAsync()
    {
        var primary = GetPrimaryAdapter();
        if (primary is null)
        {
            _notices?.Show("请先选择联机网络", UiNotifySeverities.Warning);
            return;
        }
        var primaryPhys = GetPrimaryPhysicalAdapter();
        if (AdapterClassifier.NeedsPhysicalSelection(_state.Adapters, primaryPhys))
        {
            _notices?.Show("检测到多张物理网卡，请先选择首选物理网卡", UiNotifySeverities.Warning);
            return;
        }

        await RunOperationAsync("一键联机优化", async ct =>
        {
            var failures = new List<string>();

            // 1. 四级网卡跃点
            var plan = AdapterClassifier.BuildMetricPlan(_state.Adapters, primary, primaryPhys, _settings);
            var rMetric = await _backend.ApplyMetricsAsync(plan, _settings.OptimizeIpv6Metric, _snapshot, ct);
            if (rMetric.Ok) _hasOptimizedMetricsOnce = true;
            else failures.Add("跃点");

            // 2. 专用网络 + 跟随开启虚拟网共享隔离（即使主程序已设为专用，仍补齐 SMB 拦截）+ 网络发现
            if (_backend.SupportsWindowsFeatures)
            {
                if (!string.Equals(primary.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase))
                {
                    var rPriv = await _backend.SetPrivateNetworkAsync(primary, _snapshot, ct);
                    if (!rPriv.Ok) failures.Add("专用网络");
                }

                if (_state.SmbBlockSupported)
                {
                    var etAdapters = _state.Adapters.Where(a => a.Kind == AdapterKind.EasyTier).ToList();
                    if (etAdapters.Count > 0 && !_state.SmbBlockedOnEasyTier)
                    {
                        var rSmb = await _backend.SetSmbBlockOnEasyTierAsync(etAdapters, enable: true, _snapshot, ct);
                        if (!rSmb.Ok) failures.Add("共享隔离");
                    }
                }

                if (!_state.Discovery.IsHealthy)
                {
                    var rDisc = await _backend.OptimizeDiscoveryAsync(_snapshot, ct);
                    if (!rDisc.Ok) failures.Add("网络发现");
                }
            }

            // 3. 广播 / 组播路由 + 10.0.0.0/8 绕过代理 TUN 路由
            if (_state.BroadcastRoutes.Supported)
            {
                var rRoute = await _backend.FixBroadcastMulticastRoutesAsync(primary, _snapshot, ct);
                if (!rRoute.Ok) failures.Add("广播路由");

                if (primary.Kind == AdapterKind.EasyTier || _state.Adapters.Any(a => a.Kind == AdapterKind.ConflictVirtual && a.IsUp))
                {
                    var rBypass = await _backend.ApplyProxyBypassRouteAsync(primary, _snapshot, ct);
                    if (!rBypass.Ok) failures.Add("代理TUN绕过");
                }
            }

            // 4. 低延迟网络栈调优（关闭联机/首选物理网卡 Nagle 与多媒体网络节流）
            if (_backend.SupportsWindowsFeatures)
            {
                var targets = BuildNagleTargets(primary, primaryPhys);
                var rStack = await _backend.ApplyNetworkStackTweaksAsync(
                    targets, disableNagle: true, disableThrottling: true, _snapshot, ct);
                if (!rStack.Ok) failures.Add("网络栈调优");
            }

            SaveSnapshot();

            return failures.Count == 0
                ? new OperationResult(true, $"已完成 {primary.DisplayName} 一键联机优化")
                : new OperationResult(false, $"部分项未完成：{string.Join("、", failures)}");
        });
    }

    private static async Task BypassConflictsAsync()
    {
        var primary = GetPrimaryAdapter();
        if (primary is null)
        {
            _notices?.Show("请先选择联机网络", UiNotifySeverities.Warning);
            return;
        }
        var primaryPhys = GetPrimaryPhysicalAdapter();

        await RunOperationAsync("一键绕过代理 TUN", async ct =>
        {
            var failures = new List<string>();

            // 1. 调高冲突网卡跃点（若物理网卡已明确则直接按四级计划调整，否则仅调高冲突网卡与联机网卡）
            List<MetricAdjustment> plan;
            if (!AdapterClassifier.NeedsPhysicalSelection(_state.Adapters, primaryPhys))
            {
                plan = AdapterClassifier.BuildMetricPlan(_state.Adapters, primary, primaryPhys, _settings);
            }
            else
            {
                _settings.Normalize();
                int conflictTarget = Math.Min(9999, _settings.OtherMetric + 100);
                plan = _state.Adapters
                    .Where(a => a.Kind == AdapterKind.ConflictVirtual)
                    .Select(a => new MetricAdjustment(a, conflictTarget, false))
                    .ToList();
            }

            if (plan.Count > 0)
            {
                var rMetric = await _backend.ApplyMetricsAsync(plan, _settings.OptimizeIpv6Metric, _snapshot, ct);
                if (rMetric.Ok) _hasOptimizedMetricsOnce = true;
                else failures.Add("冲突网卡跃点");
            }

            // 2. 添加 10.0.0.0/8 系统绕过路由指向选中的 EasyTier 网卡（最长前缀匹配压过 Clash/Mihomo TUN 的 0.0.0.0/1）
            if (_state.BroadcastRoutes.Supported)
            {
                var rBypass = await _backend.ApplyProxyBypassRouteAsync(primary, _snapshot, ct);
                if (!rBypass.Ok) failures.Add("10.0.0.0/8 绕过路由");
            }

            SaveSnapshot();
            return failures.Count == 0
                ? new OperationResult(true, $"已调高冲突网卡跃点并添加 10.0.0.0/8 绕过路由（自动跳过 Clash/代理 TUN）")
                : new OperationResult(false, $"部分项未完成：{string.Join("、", failures)}");
        });
    }

    private static async Task ToggleStackTweaksAsync()
    {
        var primary = GetPrimaryAdapter();
        var primaryPhys = GetPrimaryPhysicalAdapter();
        bool alreadyAllOn;
        lock (StateLock)
        {
            bool nagleOff = primary?.NagleDisabled == true || primaryPhys?.NagleDisabled == true;
            alreadyAllOn = nagleOff && _state.NetworkThrottlingDisabled;
        }

        bool enable = !alreadyAllOn;
        var targets = BuildNagleTargets(primary, primaryPhys);
        await RunOperationAsync(enable ? "一键开启低延迟调优" : "恢复默认网络栈设置", async ct =>
        {
            var res = await _backend.ApplyNetworkStackTweaksAsync(
                targets, disableNagle: enable, disableThrottling: enable, _snapshot, ct);
            SaveSnapshot();
            return res;
        });
    }

    private static List<AdapterInfo> BuildNagleTargets(AdapterInfo? primary, AdapterInfo? primaryPhys)
    {
        var list = new List<AdapterInfo>();
        if (primary is not null) list.Add(primary);
        if (primaryPhys is not null && !list.Any(a => string.Equals(a.Id, primaryPhys.Id, StringComparison.OrdinalIgnoreCase)))
            list.Add(primaryPhys);
        return list;
    }

    private static async Task PickAndAddGameFirewallRuleAsync()
    {
        if (_host is null || !_host.HasHostFeature(HostFeatures.PickFiles))
        {
            _notices?.Show("请直接在输入框填写游戏程序路径", UiNotifySeverities.Info);
            return;
        }

        string[] paths;
        try
        {
            paths = await _host.PickFilesAsync(MainMenuId, "选择要放行防火墙的游戏程序 (.exe)", allowMultiple: true);
        }
        catch (Exception ex)
        {
            _notices?.Show($"打开文件对话框失败：{ex.Message}", UiNotifySeverities.Error);
            return;
        }

        if (paths.Length == 0) return;

        await RunOperationAsync("添加游戏防火墙放行", async ct =>
        {
            int okCount = 0;
            string? lastErr = null;
            foreach (var p in paths)
            {
                var r = await _backend.AddGameFirewallRuleAsync(p, ct);
                if (r.Ok) okCount++;
                else lastErr = r.Message;
            }

            return okCount == paths.Length
                ? new OperationResult(true, $"已为 {okCount} 个游戏程序放行防火墙")
                : new OperationResult(false, lastErr ?? $"成功 {okCount}/{paths.Length}");
        });
    }

    private static async Task AddGameFirewallRuleByPathAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            _notices?.Show("请先输入游戏程序完整路径", UiNotifySeverities.Warning);
            return;
        }

        await RunOperationAsync("添加游戏防火墙放行", ct => _backend.AddGameFirewallRuleAsync(path, ct));
    }

    private static async Task RunOperationAsync(
        string opName,
        Func<CancellationToken, Task<OperationResult>> action,
        bool notifyOnSuccess = true)
    {
        await OpGate.WaitAsync(_shutdownCts.Token);
        try
        {
            SetBusy(true);
            var result = await action(_shutdownCts.Token);

            // 操作完成后刷新最新系统状态
            IReadOnlyList<HostNetworkStatus> nets;
            string? prefId;
            string? prefPhysId;
            lock (StateLock)
            {
                nets = _networks.ToList();
                prefId = _settings.PrimaryAdapterId;
                prefPhysId = _settings.PreferredPhysicalAdapterId;
            }
            var refreshed = await _backend.InspectAsync(nets, prefId, prefPhysId, _shutdownCts.Token);
            lock (StateLock) _state = refreshed;

            if (result.Ok)
            {
                if (notifyOnSuccess) _notices?.Show(result.Message, UiNotifySeverities.Success);
            }
            else
            {
                _notices?.Show(result.Message, UiNotifySeverities.Error);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _notices?.Show($"{opName}失败：{ex.Message}", UiNotifySeverities.Error);
        }
        finally
        {
            SetBusy(false);
            OpGate.Release();
            RequestRender();
        }
    }

    // ---------------- 状态与渲染辅助 ----------------

    private static AdapterInfo? GetPrimaryAdapter()
    {
        lock (StateLock)
            return AdapterClassifier.ResolvePrimaryAdapter(_state.Adapters, _settings.PrimaryAdapterId);
    }

    private static AdapterInfo? GetPrimaryPhysicalAdapter()
    {
        lock (StateLock)
            return AdapterClassifier.ResolvePrimaryPhysicalAdapter(_state.Adapters, _settings.PreferredPhysicalAdapterId);
    }

    private static void ToggleOverlay(ActiveOverlay target)
    {
        lock (StateLock)
            _overlay = _overlay == target ? ActiveOverlay.None : target;
        RequestRender();
    }

    private static void UpdateSettings(Action<OptimizerSettings> mutate)
    {
        lock (StateLock)
        {
            mutate(_settings);
            _settings.Normalize();
            _store.Save(SettingsFile, _settings);
        }
        RequestRender();
    }

    private static void SaveSnapshot() => _store.Save(SnapshotFile, _snapshot);

    private static void SetBusy(bool busy)
    {
        lock (StateLock) _busy = busy;
        RequestRender();
    }

    private static void RequestRender()
    {
        if (Interlocked.Exchange(ref _renderQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            while (Interlocked.Exchange(ref _renderQueued, 0) != 0)
            {
                await RenderAsync();
            }
        });
    }

    private static async Task RenderAsync()
    {
        if (_host is null || !_host.IsConnected) return;
        await RenderGate.WaitAsync();
        try
        {
            SystemNetworkState state;
            OptimizerSettings settings;
            OptimizerSnapshot snapshot;
            ActiveOverlay overlay;
            bool busy;

            lock (StateLock)
            {
                state = _state;
                settings = _settings;
                snapshot = _snapshot;
                overlay = _overlay;
                busy = _busy;
            }

            var primary = AdapterClassifier.ResolvePrimaryAdapter(state.Adapters, settings.PrimaryAdapterId);
            var primaryPhys = AdapterClassifier.ResolvePrimaryPhysicalAdapter(state.Adapters, settings.PreferredPhysicalAdapterId);
            var schema = OptimizerUi.BuildSchema(
                state,
                primary,
                settings,
                snapshot,
                overlay,
                busy,
                _host.HasUiFeature,
                _host.HasHostFeature(HostFeatures.PickFiles),
                primaryPhys);

            await _host.SetSchemaAsync(MainMenuId, schema);
        }
        catch { }
        finally
        {
            RenderGate.Release();
        }
    }

    private static string? ParseString(JsonElement? el) =>
        el is { ValueKind: JsonValueKind.String } ? el.Value.GetString() : null;

    private static int? ParseInt(JsonElement? el)
    {
        if (el is not JsonElement v) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return (int)Math.Round(d);
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int s)) return s;
        return null;
    }

    private static bool? ParseBool(JsonElement? el)
    {
        if (el is not JsonElement v) return null;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out bool b)) return b;
        return null;
    }
}
