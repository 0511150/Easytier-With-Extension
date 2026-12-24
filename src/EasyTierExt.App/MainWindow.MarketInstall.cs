using EasyTierExt.HostCore.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 插件中心的安装 / 更新任务：任务属于主窗口而不是页面，切到其他页面时继续下载；
/// 回到插件中心时卡片按任务状态显示（按钮“下载中 N%”、描述下方的进度条）。“全部更新”同时更新所有有新版本的插件（最多 <see cref="MarketUpdateConcurrency"/> 个并行）。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>进行中的安装 / 更新（键为插件 id，只在界面线程读写）。</summary>
    private readonly Dictionary<string, MarketInstallJob> _marketJobs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前插件中心页面上各任务对应的按钮与进度条（页面重建时清空）。</summary>
    private readonly Dictionary<string, List<(Button Button, ProgressBar Bar)>> _marketJobViews = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>“全部更新”同时进行的插件数：各插件的下载、校验与替换互不相关（临时文件与安装目录各自独立）。</summary>
    internal const int MarketUpdateConcurrency = 4;

    /// <summary>
    /// 并行更新时，“停止旧版本 → 替换目录 → 重新扫描 → 启动”这一段逐个进行（下载与校验仍并行），
    /// 免得重新扫描读到另一个插件替换到一半的目录。
    /// </summary>
    private readonly SemaphoreSlim _marketReplaceGate = new(1, 1);

    private Button? _marketUpdateAllButton;
    private bool _marketUpdatingAll;
    private int _marketUpdateAllDone;
    private int _marketUpdateAllTotal;

    /// <summary>测试用：替换实际的下载与安装（参数为条目与进度）。</summary>
    internal Func<SourcedRegistryPlugin, IProgress<double>, Task<(PluginManifest Manifest, RegistryPluginEntry? RefreshedEntry)>>? MarketInstallOverride { get; set; }

    internal sealed class MarketInstallJob
    {
        public double Percent { get; set; }
        public string Text { get; set; } = Tr("准备下载...", "Preparing...");

        /// <summary>“全部更新”中排队等待的插件（不显示进度条）。</summary>
        public bool Waiting { get; init; }
    }

    /// <summary>进行中的任务（测试用）。</summary>
    internal IReadOnlyDictionary<string, MarketInstallJob> MarketJobs => _marketJobs;

    /// <summary>所有插件源里已安装、本平台有包且有新版本的插件（同一插件官方源优先）。</summary>
    internal List<SourcedRegistryPlugin> MarketUpdatableItems()
    {
        var installed = _pluginManager.GetInstalledPlugins();
        var result = new List<SourcedRegistryPlugin>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _cachedOfficialItems.Concat(CurrentThirdPartyItems()))
        {
            // 官方源优先：同一 ID 只要出现在官方源中就先占位，即使当前无新版也不允许第三方源在“全部更新”中覆盖
            if (!seen.Add(item.Entry.Id)) continue;
            var inst = installed.FirstOrDefault(i => string.Equals(i.Manifest.Id, item.Entry.Id, StringComparison.OrdinalIgnoreCase));
            if (inst is null || item.Entry.ResolvePackageWithRid(_marketplace.Rid) is null) continue;
            if (!MarketplaceService.IsUpdateAvailable(inst.Manifest.Version, item.Entry.Version)) continue;
            result.Add(item);
        }
        return result;
    }

    /// <summary>“全部更新”按钮：没有可更新的插件时隐藏；更新中显示进度。</summary>
    private Button CreateMarketUpdateAllButton()
    {
        var button = new Button { MinWidth = 120, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        MarketApplyAccent(button);
        button.Click += async (_, _) => await MarketUpdateAllAsync();
        _marketUpdateAllButton = button;
        RefreshMarketUpdateAllButton();
        return button;
    }

    private void RefreshMarketUpdateAllButton()
    {
        if (_marketUpdateAllButton is not { } button) return;
        if (_marketUpdatingAll)
        {
            button.IsVisible = true;
            button.IsEnabled = false;
            button.Content = Tr($"更新中 {_marketUpdateAllDone}/{_marketUpdateAllTotal}", $"Updating {_marketUpdateAllDone}/{_marketUpdateAllTotal}");
            return;
        }
        int count = MarketUpdatableItems().Count(i => !_marketJobs.ContainsKey(i.Entry.Id));
        button.IsVisible = count > 0;
        button.IsEnabled = count > 0;
        button.Content = Tr($"全部更新 ({count})", $"Update all ({count})");
    }

    /// <summary>并行更新所有有新版本的插件（最多 <see cref="MarketUpdateConcurrency"/> 个同时进行，其余排队）；失败的在最后汇总提示，不打断其余插件。</summary>
    internal async Task MarketUpdateAllAsync()
    {
        if (_marketUpdatingAll) return;
        var allCandidates = MarketUpdatableItems().Where(i => !_marketJobs.ContainsKey(i.Entry.Id)).ToList();
        if (allCandidates.Count == 0) return;

        string currentHostVersion = ClientUpdateService.GetCurrentVersion();
        var blockedByHost = allCandidates.Where(i => !MarketplaceService.IsHostVersionSatisfied(i.Entry.MinHostVersion, currentHostVersion)).ToList();
        var targets = allCandidates.Where(i => MarketplaceService.IsHostVersionSatisfied(i.Entry.MinHostVersion, currentHostVersion)).ToList();
        if (targets.Count == 0)
        {
            var required = blockedByHost.Select(i => i.Entry.MinHostVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
            ShowNotification(Tr(
                $"有 {blockedByHost.Count} 个插件更新需要主程序 v{required} 或更高版本，请先更新主程序",
                $"{blockedByHost.Count} plugin update(s) require app v{required} or later. Please update the app first"),
                UiNotifySeverities.Warning);
            if (_latestUpdate is { HasUpdate: true })
                await StartClientUpdateAsync();
            else
                await CheckForClientUpdateAsync(manual: true);
            return;
        }
        _marketUpdatingAll = true;
        _marketUpdateAllDone = 0;
        _marketUpdateAllTotal = targets.Count;
        var failures = new List<string>();
        try
        {
            // 先把所有待更新的插件标成“等待更新”，切页面回来也能看到
            foreach (var item in targets) _marketJobs[item.Entry.Id] = new MarketInstallJob { Text = Tr("等待更新", "Waiting"), Waiting = true };
            MarketRerenderIfActive();
            RefreshMarketUpdateAllButton();
            // 都在界面线程上继续（await 回到界面线程），计数与失败列表不需要加锁
            using var gate = new SemaphoreSlim(MarketUpdateConcurrency);
            async Task UpdateOneAsync(SourcedRegistryPlugin item)
            {
                await gate.WaitAsync();
                try
                {
                    _marketJobs.Remove(item.Entry.Id);
                    var error = await MarketInstallAsync(item, showErrorDialog: false);
                    if (error is not null) failures.Add($"{item.Entry.Name}：{error}");
                }
                finally
                {
                    gate.Release();
                    _marketUpdateAllDone++;
                    RefreshMarketUpdateAllButton();
                }
            }
            await Task.WhenAll(targets.Select(UpdateOneAsync));
        }
        finally
        {
            foreach (var item in targets)
            {
                if (_marketJobs.TryGetValue(item.Entry.Id, out var job) && job.Waiting) _marketJobs.Remove(item.Entry.Id);
            }
            _marketUpdatingAll = false;
            ObserveVersions();
            RefreshMarketUpdateAllButton();
            MarketRerenderIfActive();
        }

        int ok = targets.Count - failures.Count;
        if (failures.Count == 0 && blockedByHost.Count == 0)
        {
            ShowNotification(Tr($"已更新 {ok} 个插件", ok == 1 ? "Updated 1 plugin" : $"Updated {ok} plugins"), UiNotifySeverities.Success);
        }
        else if (failures.Count == 0 && blockedByHost.Count > 0)
        {
            var required = blockedByHost.Select(i => i.Entry.MinHostVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
            ShowNotification(Tr(
                $"已更新 {ok} 个插件；另有 {blockedByHost.Count} 个插件需要主程序 v{required} 或更高版本，请先更新主程序",
                $"Updated {ok} plugin(s); {blockedByHost.Count} more require app v{required} or later. Please update the app first"),
                UiNotifySeverities.Warning);
        }
        else
        {
            // 完整原因已写入日志（MarketInstallAsync），通知只说数量
            ShowNotification(Tr($"{failures.Count} 个插件更新失败，详见日志",
                failures.Count == 1 ? "1 plugin failed to update. See the log for details" : $"{failures.Count} plugins failed to update. See the log for details"),
                UiNotifySeverities.Error);
        }
    }

    /// <summary>
    /// 安装或更新一个插件（与页面无关：切到其他页面时继续）。成功返回 null，失败返回原因
    /// （<paramref name="showErrorDialog"/> 为 true 时同时弹出提示）。同一插件已有任务时直接返回。
    /// </summary>
    private async Task<string?> MarketInstallAsync(SourcedRegistryPlugin item, bool showErrorDialog, RegistryPluginEntry? pinnedVersion = null)
    {
        var entry = item.Entry;
        if (pinnedVersion is not null)
        {
            // 指定版本（版本历史）：只装这个版本，SHA256 不符时不换用插件源里的新条目
            item = new SourcedRegistryPlugin { Entry = pinnedVersion, SourceId = item.SourceId, SourceName = item.SourceName, SourceUrl = item.SourceUrl, IsOfficial = item.IsOfficial };
        }
        if (_marketJobs.ContainsKey(entry.Id)) return null;
        var inst = _pluginManager.GetInstalledPlugins().FirstOrDefault(i => string.Equals(i.Manifest.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
        bool isUpdate = inst is not null;
        var job = new MarketInstallJob();
        _marketJobs[entry.Id] = job;
        UpdateMarketJobView(entry.Id);
        RefreshMarketUpdateAllButton();

        var progress = new Progress<double>(pct => Dispatcher.UIThread.Post(() =>
        {
            if (!_marketJobs.TryGetValue(entry.Id, out var current) || !ReferenceEquals(current, job)) return;
            job.Percent = Math.Clamp(pct, 0, 100);
            job.Text = job.Percent >= 100 ? Tr("安装中...", "Installing...") : Tr($"下载中 {(int)job.Percent}%", $"Downloading {(int)job.Percent}%");
            UpdateMarketJobView(entry.Id);
        }));

        bool wasRunning = inst?.Running == true;
        PluginManifest? manifest = null;
        bool holdsReplaceGate = false;
        // 选择更新后立刻阻断使用并停止旧进程，禁止在更新期间运行或被自动拉起，避免占用 DLL/文件导致更新失败
        _pluginManager.SetPluginUpdating(entry.Id, true);
        try
        {
            if (isUpdate)
            {
                await _pluginManager.StopPluginAsync(entry.Id);
            }

            async Task StopBeforeReplaceAsync(PluginManifest m)
            {
                if (!holdsReplaceGate)
                {
                    await _marketReplaceGate.WaitAsync().ConfigureAwait(false);
                    holdsReplaceGate = true;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    job.Text = Tr("安装中...", "Installing...");
                    UpdateMarketJobView(entry.Id);
                });
                await _pluginManager.StopPluginAsync(m.Id);
            }
            var (installedManifest, refreshedEntry) = MarketInstallOverride is { } install
                ? await install(item, progress)
                : pinnedVersion is not null
                    ? (await _marketplace.InstallFromRegistryAsync(pinnedVersion, item.SourceUrl, _config.GithubMirrorPrefix, progress,
                        beforeReplace: StopBeforeReplaceAsync), (RegistryPluginEntry?)null)
                    : await _marketplace.InstallFromRegistryWithRefreshAsync(entry, item.SourceUrl, _config.GithubMirrorPrefix, progress,
                        beforeReplace: StopBeforeReplaceAsync);
            manifest = installedManifest;
            // 文件替换已完成，解除更新阻断以便启动新版本
            _pluginManager.SetPluginUpdating(entry.Id, false);
            // 新安装的插件启用并启动；更新保持原来的启用状态，用户停用过的插件更新后不会自己运行
            bool enable = inst is null || inst.Enabled;
            _pluginStates[manifest.Id] = enable;
            _configStore.SavePluginStates(_pluginStates);
            _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
            ObserveVersions();
            if (enable)
            {
                try
                {
                    await _pluginManager.StartPluginAsync(manifest.Id);
                }
                catch (Exception startEx)
                {
                    if (!isUpdate)
                    {
                        _pluginStates[manifest.Id] = false;
                        _configStore.SavePluginStates(_pluginStates);
                        _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
                        ObserveVersions();
                    }
                    ReleaseReplaceGate();
                    _marketJobs.Remove(entry.Id);
                    RebuildPluginMenus();
                    MarketRerenderIfActive();
                    RefreshMarketUpdateAllButton();
                    var startFailTitle = isUpdate
                        ? Tr($"已更新 {manifest.Name}，但启动失败", $"Updated {manifest.DisplayName}, but it failed to start")
                        : Tr($"已安装 {manifest.Name}，但启动失败", $"Installed {manifest.DisplayName}, but it failed to start");
                    if (showErrorDialog)
                        await ShowErrorAsync(startFailTitle, startEx);
                    else
                        ClientLog.Write($"{startFailTitle}：{startEx}");
                    if (refreshedEntry is not null)
                    {
                        _ = LoadMarketplaceRegistryAsync();
                    }
                    return ClientLog.Brief(startEx);
                }
            }
            ReleaseReplaceGate();
            _marketJobs.Remove(entry.Id);
            RebuildPluginMenus();
            MarketRerenderIfActive();
            if (!_marketUpdatingAll)
            {
                ShowNotification(pinnedVersion is not null
                    ? Tr($"已安装 {manifest.Name} v{manifest.Version}", $"Installed {manifest.DisplayName} v{manifest.Version}")
                    : isUpdate ? Tr($"已更新 {manifest.Name}", $"Updated {manifest.DisplayName}") : Tr($"已安装 {manifest.Name}", $"Installed {manifest.DisplayName}"),
                    UiNotifySeverities.Success);
            }
            if (refreshedEntry is not null)
            {
                // 缓存的插件源列表已过期：后台重新读取，之后其他插件的安装 / 更新按最新的包校验
                _ = LoadMarketplaceRegistryAsync();
            }
            return null;
        }
        catch (Exception ex)
        {
            _pluginManager.SetPluginUpdating(entry.Id, false);
            _marketJobs.Remove(entry.Id);
            if (manifest is null && wasRunning)
            {
                // 更新失败：恢复运行更新前的版本
                try { await _pluginManager.StartPluginAsync(entry.Id); } catch { }
            }
            ReleaseReplaceGate();
            if (manifest is not null) RebuildPluginMenus();
            MarketRerenderIfActive();
            RefreshMarketUpdateAllButton();
            var failTitle = $"{(isUpdate ? "更新" : "安装")} {entry.Name} 失败";
            if (showErrorDialog)
                await ShowErrorAsync(Tr(failTitle, isUpdate ? $"Couldn't update {entry.DisplayName}" : $"Couldn't install {entry.DisplayName}"), ex);
            else ClientLog.Write($"{failTitle}：{ex}");
            return ClientLog.Brief(ex);
        }

        void ReleaseReplaceGate()
        {
            if (!holdsReplaceGate) return;
            holdsReplaceGate = false;
            _marketReplaceGate.Release();
        }
    }

    /// <summary>把任务状态写到当前页面上的按钮与进度条（不在插件中心时什么也不做）。</summary>
    private void UpdateMarketJobView(string pluginId)
    {
        if (!_marketJobs.TryGetValue(pluginId, out var job) || !_marketJobViews.TryGetValue(pluginId, out var views)) return;
        foreach (var view in views)
        {
            view.Button.Content = job.Text;
            view.Button.IsEnabled = false;
            view.Bar.IsVisible = !job.Waiting;
            view.Bar.IsIndeterminate = job.Percent <= 0;
            view.Bar.Value = job.Percent;
        }
    }
}
