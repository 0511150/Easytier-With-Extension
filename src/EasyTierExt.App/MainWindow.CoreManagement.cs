using EasyTierExt.HostCore.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 客户端设置页的“EasyTier 核心”：显示当前核心版本；点版本号列出官方 Release（默认只列稳定版，可显示 Beta），点一个版本直接安装。
/// 新版本在重新连接网络后生效；手动安装的版本记在配置里，主程序在线更新后启动时恢复。
/// </summary>
public sealed partial class MainWindow
{
    private readonly string _dataRootDir;
    private readonly CoreUpdateService _coreUpdateService = new();
    private IReadOnlyList<CoreRelease>? _coreReleases;
    private string? _cachedCoreVersion;
    private bool _coreVersionLoaded;
    private bool _installingCore;

    /// <summary>核心版本列表（测试用替换）。</summary>
    internal Func<CancellationToken, Task<IReadOnlyList<CoreRelease>>>? CoreReleaseLoader { get; set; }

    /// <summary>安装核心（测试用替换）。</summary>
    internal Func<CoreRelease, IProgress<double>, Task>? CoreInstaller { get; set; }

    /// <summary>恢复随包核心（测试用替换）。</summary>
    internal Func<bool>? BundledCoreRestorer { get; set; }

    /// <summary>读取当前核心版本（测试用替换）。</summary>
    internal Func<string?>? CoreVersionReader { get; set; }

    /// <summary>版本号按钮、版本列表浮层、列表中的版本行（后接版本标签）与“显示 Beta”开关的 Tag（测试用）。</summary>
    internal const string CoreVersionButtonTag = "core-version";
    internal const string CoreVersionsPopupTag = "core-versions";
    internal const string CoreVersionRowTagPrefix = "core-version-row:";
    internal const string CoreBetaToggleTag = "core-beta";
    internal const string CoreRestoreBundledButtonTag = "core-restore-bundled";

    /// <summary>一键更新按钮、版本号与状态文字的 Tag（测试用）。</summary>
    internal const string CoreUpdateButtonTag = "core-update";
    internal const string CoreVersionTextTag = "core-version-text";
    internal const string CoreStatusTextTag = "core-status";

    private string CoreExePath => Path.Combine(CoreDirectory, PlatformInfo.CoreExeName);

    private async Task<string?> ReadCoreVersionAsync(bool force = false)
    {
        if (CoreVersionReader is { } reader) return reader();
        if (!force && _coreVersionLoaded) return _cachedCoreVersion;
        var ver = await Task.Run(() => CoreUpdateService.GetInstalledVersion(CoreExePath));
        _cachedCoreVersion = ver;
        _coreVersionLoaded = true;
        return ver;
    }

    private async Task RestoreCoreVersionAtStartupAsync()
    {
        if (string.IsNullOrWhiteSpace(_config.CoreVersion)) return;
        try
        {
            var outcome = await Task.Run(() => CoreUpdateService.RestoreFromCache(
                _config.CoreVersion, CoreDirectory, _dataRootDir, _config.CoreVersionPinned));
            if (outcome.SupersededByBundled)
            {
                _config.CoreVersion = null;
                _config.CoreVersionPinned = false;
                _coreVersionLoaded = false;
                SaveConfig();
                return;
            }
            if (outcome.Restored)
            {
                _coreVersionLoaded = false;
                ShowNotification(Tr($"已恢复 EasyTier 核心 {_config.CoreVersion}", $"Restored EasyTier core {_config.CoreVersion}"), UiNotifySeverities.Info);
            }
        }
        catch
        {
            // 恢复失败不影响启动：继续使用随主程序的核心
        }
    }

    /// <summary>比较核心版本号（如 2.6.4、2.7.0-rc1）：数字部分逐段比较，相同时正式版比预发布版新。</summary>
    internal static int CompareCoreVersions(string a, string b) => CoreUpdateService.CompareVersions(a, b);

    /// <summary>
    /// 一行状态（与其他设置项同样式）：版本号（点击弹出版本列表，列表顶部可切换是否显示 Beta，点一个版本直接下载安装）、是否最新，
    /// 有新版本时右侧“更新到 vX”一键更新。
    /// </summary>
    private Control BuildCoreManagementSection()
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(SubTitle(Tr("EasyTier 核心", "EasyTier core")));

        // ---- 状态行：与上面的设置项同样式（左侧标题 + 灰色说明，右侧按钮） ----
        var iconHost = new ContentControl { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };
        var versionText = new TextBlock { Text = Tr("读取中…", "Loading…"), FontSize = 13.5, Foreground = RgbBrush(229, 231, 235), Tag = CoreVersionTextTag, VerticalAlignment = VerticalAlignment.Center };
        var versionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        versionRow.Children.Add(versionText);
        if (UiIcons.Create(UiIconNames.ChevronDown, 12, RgbBrush(156, 163, 175)) is { } chevron)
        {
            chevron.VerticalAlignment = VerticalAlignment.Center;
            versionRow.Children.Add(chevron);
        }
        // 版本号本身是按钮：点击弹出版本列表（切换版本、显示 Beta）
        var versionButton = new Button
        {
            Tag = CoreVersionButtonTag,
            Content = versionRow,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 0),
            Margin = new Thickness(-4, 0, 0, 0),
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(versionButton, Tr("切换版本（回退旧版本或试用 Beta）", "Switch version (roll back or try a beta)"));
        var statusText = new TextBlock { FontSize = 12, Foreground = RgbBrush(107, 114, 128), TextWrapping = TextWrapping.Wrap, Tag = CoreStatusTextTag, VerticalAlignment = VerticalAlignment.Center };
        var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
        statusRow.Children.Add(iconHost);
        Grid.SetColumn(statusText, 1);
        statusRow.Children.Add(statusText);
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(versionButton);
        texts.Children.Add(statusRow);
        var refreshContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (UiIcons.Create(UiIconNames.Refresh, 14, RgbBrush(229, 231, 235)) is { } refreshIcon)
        {
            refreshIcon.VerticalAlignment = VerticalAlignment.Center;
            refreshContent.Children.Add(refreshIcon);
        }
        refreshContent.Children.Add(new TextBlock { Text = Tr("检查更新", "Check for updates"), VerticalAlignment = VerticalAlignment.Center });
        var refreshBtn = new Button { Content = refreshContent, VerticalAlignment = VerticalAlignment.Center };
        var updateBtn = new Button
        {
            Tag = CoreUpdateButtonTag,
            IsVisible = false,
            MinWidth = 120,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = RgbBrush(124, 92, 255),
            Foreground = Brushes.White
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(refreshBtn);
        actions.Children.Add(updateBtn);
        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16, MinHeight = 36 };
        rowGrid.Children.Add(texts);
        Grid.SetColumn(actions, 1);
        rowGrid.Children.Add(actions);
        stack.Children.Add(rowGrid);

        string? installed = null;
        bool loadingReleases = true;
        string Source() => string.IsNullOrWhiteSpace(_config.CoreVersion) ? Tr("随主程序", "Bundled with the app") : Tr("手动安装", "Installed manually");

        if (!CoreUpdateService.IsSupported)
        {
            actions.IsVisible = false;
            versionButton.IsEnabled = false;
            _ = ShowMacAsync();
            async Task ShowMacAsync()
            {
                installed = await ReadCoreVersionAsync();
                versionText.Text = installed is null ? Tr("版本未知", "Unknown version") : $"v{installed}";
                statusText.Text = Tr("macOS 上核心随主程序一起更新", "On macOS the core updates together with the app");
                iconHost.Content = UiIcons.Create(UiIconNames.CheckCircle, 14, RgbBrush(52, 211, 153));
            }
            return stack;
        }

        bool IsInstalled(CoreRelease r) => installed is not null && string.Equals(r.Version, installed, StringComparison.OrdinalIgnoreCase);

        // 有新版本：所选通道里最新的一个比当前版本新
        CoreRelease? UpdateTarget()
        {
            if (installed is null || _coreReleases is not { Count: > 0 } all) return null;
            var latest = CoreUpdateService.ForChannel(all, _config.CoreIncludeBeta).FirstOrDefault();
            return latest is not null && CompareCoreVersions(latest.Version, installed) > 0 ? latest : null;
        }

        void ShowStatus()
        {
            if (_installingCore) return;
            versionText.Text = installed is null ? Tr("版本未知", "Unknown version") : $"EasyTier v{installed}";
            var target = UpdateTarget();
            updateBtn.IsVisible = target is not null;
            if (target is not null) updateBtn.Content = Tr($"更新到 v{target.Version}", $"Update to v{target.Version}");
            (string icon, IBrush brush, string text) = installed is null ? (UiIconNames.Warning, RgbBrush(251, 191, 36), Tr("没能读取核心版本", "Couldn't read the core version"))
                : loadingReleases ? (UiIconNames.Refresh, RgbBrush(156, 163, 175), Tr($"{Source()} · 正在检查更新…", $"{Source()} · Checking for updates…"))
                : _coreReleases is null ? (UiIconNames.Warning, RgbBrush(251, 191, 36), Tr($"{Source()} · 检查更新失败，点右侧按钮重试", $"{Source()} · Update check failed. Click the button on the right to try again"))
                : target is not null ? (UiIconNames.Download, RgbBrush(167, 139, 250), Tr($"{Source()} · 有新版本 v{target.Version}", $"{Source()} · New version v{target.Version} available"))
                : (UiIconNames.CheckCircle, RgbBrush(52, 211, 153), Tr($"{Source()} · 已是最新{(_config.CoreIncludeBeta ? "" : "稳定")}版本",
                    _config.CoreIncludeBeta ? $"{Source()} · Up to date" : $"{Source()} · Latest stable version"));
            iconHost.Content = UiIcons.Create(icon, 14, brush);
            statusText.Text = text;
        }

        async Task LoadReleasesAsync(bool force)
        {
            if (_coreReleases is null || force)
            {
                refreshBtn.IsEnabled = false;
                loadingReleases = true;
                ShowStatus();
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    _coreReleases = await (CoreReleaseLoader ?? _coreUpdateService.ListReleasesAsync)(cts.Token);
                }
                catch (Exception ex)
                {
                    if (force) await ShowErrorAsync(Tr("读取 EasyTier 版本列表失败", "Couldn't load the EasyTier version list"), ex);
                    else ClientLog.Write($"读取 EasyTier 版本列表失败：{ex}");
                }
                finally
                {
                    refreshBtn.IsEnabled = true;
                }
            }
            loadingReleases = false;
            ShowStatus();
            _coreVersionsRefill?.Invoke();
        }

        void EnsureCoreDirectoryWritableIfUnix()
        {
            if (OperatingSystem.IsWindows()) return;
            var checkDir = Directory.Exists(CoreDirectory)
                ? CoreDirectory
                : (Path.GetDirectoryName(CoreDirectory) ?? CoreDirectory);
            ClientUpdateService.EnsureUpdateTargetWritable(checkDir);
        }

        // 安装一个版本：进度显示在“更新到”按钮上（从版本列表安装时显示在状态文字里）
        async Task InstallAsync(CoreRelease release, Button? progressButton, bool pinVersion)
        {
            if (_installingCore) return;
            _installingCore = true;
            updateBtn.IsEnabled = refreshBtn.IsEnabled = versionButton.IsEnabled = false;
            string installing = Tr($"正在安装 v{release.Version}…", $"Installing v{release.Version}…");
            if (progressButton is not null) progressButton.Content = Tr("下载中…", "Downloading…");
            statusText.Text = installing;
            var progress = new Progress<double>(p => Dispatcher.UIThread.Post(() =>
            {
                if (!_installingCore) return;
                if (progressButton is not null) progressButton.Content = Tr($"下载中 {p:0}%", $"Downloading {p:0}%");
                else statusText.Text = Tr($"{installing} 下载中 {p:0}%", $"{installing} Downloading {p:0}%");
            }));
            try
            {
                if (CoreInstaller is null && !OperatingSystem.IsWindows())
                {
                    EnsureCoreDirectoryWritableIfUnix();
                }
                bool snapshotBundled = string.IsNullOrWhiteSpace(_config.CoreVersion);
                await (CoreInstaller is { } installer
                    ? installer(release, progress)
                    : Task.Run(() => _coreUpdateService.InstallAsync(
                        release, CoreDirectory, _dataRootDir, _config.GithubMirrorPrefix, progress, snapshotCurrentAsBundled: snapshotBundled)));
                _config.CoreVersion = release.Tag;
                _config.CoreVersionPinned = pinVersion;
                SaveConfig();
                _coreVersionLoaded = false;
                if (OperatingSystem.IsLinux() && CoreVersionReader is null)
                {
                    // 新文件没有之前设置的 cap_net_admin：按“免重复授权”重新设置，并刷新启动方式
                    try { await EasyTierExt.HostCore.Core.CorePrivilegeSetup.PrepareAtStartupAsync(_config.PersistentPrivilege, CoreDirectory); } catch { }
                    _etManager.RefreshCoreProcessHost();
                }
                ShowNotification(Tr($"已安装 EasyTier 核心 v{release.Version}，重新连接网络后生效", $"Installed EasyTier core v{release.Version}. It takes effect after you reconnect the network"), UiNotifySeverities.Success);
            }
            catch (Exception ex)
            {
                await ShowErrorAsync(Tr("安装 EasyTier 核心失败", "Couldn't install the EasyTier core"), ex);
            }
            finally
            {
                _installingCore = false;
                updateBtn.IsEnabled = refreshBtn.IsEnabled = versionButton.IsEnabled = true;
                installed = await ReadCoreVersionAsync(force: true);
                ShowStatus();
            }
        }

        async Task RestoreBundledAsync()
        {
            if (_installingCore) return;
            _installingCore = true;
            updateBtn.IsEnabled = refreshBtn.IsEnabled = versionButton.IsEnabled = false;
            statusText.Text = Tr("正在恢复随包版本…", "Restoring bundled version…");
            try
            {
                if (BundledCoreRestorer is null && CoreInstaller is null && !OperatingSystem.IsWindows())
                {
                    EnsureCoreDirectoryWritableIfUnix();
                }
                bool restored = BundledCoreRestorer is { } restorer
                    ? restorer()
                    : await Task.Run(() => CoreUpdateService.RestoreBundled(CoreDirectory, _dataRootDir));
                _config.CoreVersion = null;
                _config.CoreVersionPinned = false;
                SaveConfig();
                _coreVersionLoaded = false;
                if (restored)
                {
                    if (OperatingSystem.IsLinux() && CoreVersionReader is null)
                    {
                        try { await EasyTierExt.HostCore.Core.CorePrivilegeSetup.PrepareAtStartupAsync(_config.PersistentPrivilege, CoreDirectory); } catch { }
                        _etManager.RefreshCoreProcessHost();
                    }
                    ShowNotification(Tr("已恢复随主程序的核心版本，重新连接网络后生效", "Restored the core version bundled with the app. It takes effect after you reconnect the network"), UiNotifySeverities.Success);
                }
                else
                {
                    ShowNotification(Tr("已取消手动核心版本锁定，下次更新主程序后将使用随包核心", "Cleared the manual core version lock. The bundled core will be used after the next app update"), UiNotifySeverities.Info);
                }
            }
            catch (Exception ex)
            {
                await ShowErrorAsync(Tr("恢复随包核心失败", "Couldn't restore the bundled core"), ex);
            }
            finally
            {
                _installingCore = false;
                updateBtn.IsEnabled = refreshBtn.IsEnabled = versionButton.IsEnabled = true;
                installed = await ReadCoreVersionAsync(force: true);
                ShowStatus();
            }
        }

        bool ShouldPinSelection(CoreRelease selected)
        {
            var latestInChannel = CoreUpdateService.ForChannel(_coreReleases ?? [], _config.CoreIncludeBeta).FirstOrDefault();
            var latestStable = (_coreReleases ?? []).FirstOrDefault(r => !r.Prerelease);
            if (latestStable is not null && CompareCoreVersions(selected.Version, latestStable.Version) < 0) return true;
            if (installed is not null && CompareCoreVersions(selected.Version, installed) < 0) return true;
            if (latestInChannel is not null && !string.Equals(selected.Tag, latestInChannel.Tag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        refreshBtn.Click += async (_, _) => await LoadReleasesAsync(force: true);
        updateBtn.Click += async (_, _) => { if (UpdateTarget() is { } r) await InstallAsync(r, updateBtn, pinVersion: false); };
        versionButton.Click += (_, _) => ShowCoreVersionsPopup(versionButton, () => installed, () => loadingReleases,
            r => { _ = InstallAsync(r, UpdateTarget() == r ? updateBtn : null, pinVersion: ShouldPinSelection(r)); },
            () => { _ = RestoreBundledAsync(); }, ShowStatus);

        _ = InitAsync();
        async Task InitAsync()
        {
            installed = await ReadCoreVersionAsync();
            ShowStatus();
            await LoadReleasesAsync(force: false);
        }
        return stack;
    }

    /// <summary>版本列表浮层（测试用）。</summary>
    internal Popup? CoreVersionsPopup => _coreVersionsPopup;

    private Popup? _coreVersionsPopup;

    /// <summary>版本列表打开时重新填充（读完版本列表后调用）。</summary>
    private Action? _coreVersionsRefill;

    /// <summary>
    /// 版本列表浮层（画在主窗口内，锚在版本号下方）：顶部“显示 Beta”开关，下面每个版本一行，点击即下载安装（当前版本不可点）。
    /// </summary>
    private void ShowCoreVersionsPopup(Control anchor, Func<string?> installed, Func<bool> loading, Action<CoreRelease> install, Action restoreBundled, Action statusChanged)
    {
        _coreVersionsPopup?.Close();

        var betaToggle = new ToggleButton
        {
            Tag = CoreBetaToggleTag,
            IsChecked = _config.CoreIncludeBeta,
            Padding = new Thickness(8, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        void SyncBetaContent() => UiIcons.SetLabeledContent(betaToggle, betaToggle.IsChecked == true ? UiIconNames.Check : UiIconNames.Plus, Tr("显示 Beta", "Show beta"));
        SyncBetaContent();
        ToolTip.SetTip(betaToggle, Tr("列表里同时列出预发布版本", "Also list pre-release versions"));

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(8, 0, 0, 8) };
        header.Children.Add(new TextBlock
        {
            Text = Tr("EasyTier 核心版本", "EasyTier core versions"), FontSize = 14, FontWeight = FontWeight.SemiBold,
            Foreground = RgbBrush(243, 244, 246), VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(betaToggle, 1);
        header.Children.Add(betaToggle);

        var restoreBtn = new Button
        {
            Tag = CoreRestoreBundledButtonTag,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(4, 0, 4, 8),
            Padding = new Thickness(10, 7),
            CornerRadius = new CornerRadius(8),
            IsVisible = !string.IsNullOrWhiteSpace(_config.CoreVersion)
        };
        UiIcons.SetLabeledContent(restoreBtn, UiIconNames.Refresh, Tr("恢复随包版本", "Use bundled version"));
        ToolTip.SetTip(restoreBtn, Tr("切回随主程序附带的核心版本", "Switch back to the core version bundled with the app"));

        var list = new StackPanel { Spacing = 2 };
        Popup? popup = null;
        restoreBtn.Click += (_, _) =>
        {
            popup?.Close();
            restoreBundled();
        };

        void Fill()
        {
            restoreBtn.IsVisible = !string.IsNullOrWhiteSpace(_config.CoreVersion);
            list.Children.Clear();
            var releases = CoreUpdateService.ForChannel(_coreReleases ?? [], _config.CoreIncludeBeta);
            if (releases.Count == 0)
            {
                list.Children.Add(new TextBlock
                {
                    Text = loading() ? Tr("读取中…", "Loading…")
                        : _coreReleases is null ? Tr("读取失败，点卡片右侧的按钮重试", "Couldn't load. Click the button on the right of the card to try again")
                        : Tr("没有可用版本", "No versions available"),
                    Foreground = RgbBrush(156, 163, 175), Margin = new Thickness(8, 6)
                });
                return;
            }
            var latestStable = releases.FirstOrDefault(r => !r.Prerelease);
            foreach (var r in releases)
            {
                bool current = installed() is { } v && string.Equals(r.Version, v, StringComparison.OrdinalIgnoreCase);
                list.Children.Add(CoreVersionRow(r, current, ReferenceEquals(r, latestStable), () =>
                {
                    popup?.Close();
                    install(r);
                }));
            }
        }

        betaToggle.IsCheckedChanged += (_, _) =>
        {
            _config.CoreIncludeBeta = betaToggle.IsChecked == true;
            SaveConfig();
            SyncBetaContent();
            Fill();
            statusChanged();
        };
        Fill();

        var card = new Border
        {
            Background = RgbBrush(34, 34, 38),
            BorderBrush = RgbBrush(58, 58, 66),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 12, 10, 10),
            Width = 360,
            Focusable = true,
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 32, Color = Color.FromArgb(150, 0, 0, 0) }),
            Child = new DockPanel
            {
                Children =
                {
                    header,
                    restoreBtn,
                    new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
                }
            }
        };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(restoreBtn, Dock.Top);

        popup = new Popup
        {
            ShouldUseOverlayLayer = true,
            Child = new Border { Padding = new Thickness(0, 4, 12, 20), Child = card },
            IsLightDismissEnabled = true,
            OverlayDismissEventPassThrough = false,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            PlacementTarget = anchor,
            Tag = CoreVersionsPopupTag
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            popup.IsOpen = false;
        };
        popup.Opened += (_, _) =>
        {
            card.MaxHeight = Math.Max(240, ClientSize.Height * 0.6);
            card.Focus();
        };
        popup.Closed += (_, _) =>
        {
            RootGrid.Children.Remove(popup);
            if (ReferenceEquals(_coreVersionsPopup, popup))
            {
                _coreVersionsPopup = null;
                _coreVersionsRefill = null;
            }
        };
        Grid.SetColumnSpan(popup, 2);
        RootGrid.Children.Add(popup);
        _coreVersionsPopup = popup;
        _coreVersionsRefill = Fill;
        popup.IsOpen = true;
    }

    /// <summary>版本列表中的一行：版本号与标签（Beta / 最新稳定版 / 当前）、发布日期；点击安装，当前版本不可点。</summary>
    private Button CoreVersionRow(CoreRelease r, bool current, bool latestStable, Action onClick)
    {
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        title.Children.Add(new TextBlock { Text = $"v{r.Version}", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = RgbBrush(243, 244, 246), VerticalAlignment = VerticalAlignment.Center });
        if (current) title.Children.Add(MarketVersionTagChip(Tr("当前", "Current"), RgbBrush(74, 222, 128), new SolidColorBrush(Color.FromArgb(40, 34, 197, 94))));
        if (CoreUpdateService.IsRecommendedBeta(r)) title.Children.Add(MarketVersionTagChip(Tr("推荐 Beta", "Recommended Beta"), RgbBrush(251, 191, 36), new SolidColorBrush(Color.FromArgb(55, 251, 191, 36))));
        else if (r.Prerelease) title.Children.Add(MarketVersionTagChip("Beta", RgbBrush(251, 191, 36), new SolidColorBrush(Color.FromArgb(40, 251, 191, 36))));
        else if (latestStable) title.Children.Add(MarketVersionTagChip(Tr("最新稳定版", "Latest stable"), RgbBrush(196, 181, 253), new SolidColorBrush(Color.FromArgb(50, 124, 92, 255))));

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(title);
        var right = current
            ? new TextBlock { Text = Tr("正在使用", "In use"), FontSize = 11.5, Foreground = RgbBrush(142, 146, 159), VerticalAlignment = VerticalAlignment.Center }
            : new TextBlock { Text = Tr("安装", "Install"), FontSize = 12, Foreground = RgbBrush(167, 139, 250), VerticalAlignment = VerticalAlignment.Center };
        if (!current && r.PublishedAt is { } published)
        {
            right.Text = Tr($"{published.ToLocalTime():yyyy-MM-dd} · 安装", $"{published.ToLocalTime():yyyy-MM-dd} · Install");
        }
        Grid.SetColumn(right, 1);
        row.Children.Add(right);

        var button = new Button
        {
            Tag = CoreVersionRowTagPrefix + r.Tag,
            Content = row,
            IsEnabled = !current,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 7),
            CornerRadius = new CornerRadius(8)
        };
        if (!current) ToolTip.SetTip(button, Tr($"下载并安装 v{r.Version}（重新连接网络后生效）", $"Download and install v{r.Version} (takes effect after you reconnect the network)"));
        button.Click += (_, _) => onClick();
        return button;
    }
}
