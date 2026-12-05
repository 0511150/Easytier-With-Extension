using EasyTierExt.HostCore.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Update;

namespace EasyTierExt.App;

/// <summary>
/// 客户端设置页的“EasyTier 核心”：显示当前核心版本，列出官方 Release（默认只列稳定版，可包含 Beta），安装任一版本。
/// 新版本在重新连接网络后生效；手动安装的版本记在配置里，主程序在线更新后启动时恢复。
/// </summary>
public sealed partial class MainWindow
{
    private readonly string _dataRootDir;
    private readonly CoreUpdateService _coreUpdateService = new();
    private IReadOnlyList<CoreRelease>? _coreReleases;
    private bool _installingCore;

    /// <summary>核心版本列表（测试用替换）。</summary>
    internal Func<CancellationToken, Task<IReadOnlyList<CoreRelease>>>? CoreReleaseLoader { get; set; }

    /// <summary>安装核心（测试用替换）。</summary>
    internal Func<CoreRelease, IProgress<double>, Task>? CoreInstaller { get; set; }

    /// <summary>读取当前核心版本（测试用替换）。</summary>
    internal Func<string?>? CoreVersionReader { get; set; }

    /// <summary>“安装”按钮的 Tag（测试用）。</summary>
    internal const string CoreInstallButtonTag = "core-install";

    /// <summary>核心版本下拉框的 Tag（测试用）。</summary>
    internal const string CoreVersionComboTag = "core-version";

    /// <summary>一键更新按钮、含 Beta 勾选框、版本号与状态文字的 Tag（测试用）。</summary>
    internal const string CoreUpdateButtonTag = "core-update";
    internal const string CoreBetaCheckTag = "core-beta";
    internal const string CoreVersionTextTag = "core-version-text";
    internal const string CoreStatusTextTag = "core-status";

    private string CoreExePath => Path.Combine(CoreDirectory, PlatformInfo.CoreExeName);

    private Task<string?> ReadCoreVersionAsync() =>
        CoreVersionReader is { } reader ? Task.FromResult(reader()) : Task.Run(() => CoreUpdateService.GetInstalledVersion(CoreExePath));

    private async Task RestoreCoreVersionAtStartupAsync()
    {
        if (string.IsNullOrWhiteSpace(_config.CoreVersion)) return;
        try
        {
            if (await Task.Run(() => CoreUpdateService.RestoreFromCache(_config.CoreVersion, CoreDirectory, _dataRootDir)))
            {
                ShowNotification($"已恢复 EasyTier 核心 {_config.CoreVersion}", UiNotifySeverities.Info);
            }
        }
        catch
        {
            // 恢复失败不影响启动：继续使用随主程序的核心
        }
    }

    /// <summary>比较核心版本号（如 2.6.4、2.7.0-rc1）：数字部分逐段比较，相同时正式版比预发布版新。</summary>
    internal static int CompareCoreVersions(string a, string b)
    {
        static (Version Num, string Pre) Parse(string v)
        {
            v = v.Trim().TrimStart('v', 'V');
            int dash = v.IndexOf('-');
            string num = dash < 0 ? v : v[..dash], pre = dash < 0 ? string.Empty : v[(dash + 1)..];
            var parts = num.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).Concat([0, 0, 0]).Take(4).ToArray();
            return (new Version(parts[0], parts[1], parts[2], parts[3]), pre);
        }
        var (an, ap) = Parse(a);
        var (bn, bp) = Parse(b);
        int c = an.CompareTo(bn);
        if (c != 0) return c;
        if (ap.Length == 0 || bp.Length == 0) return Math.Sign(bp.Length.CompareTo(ap.Length));
        return string.Compare(ap, bp, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 一张状态卡片：当前版本与是否最新，有新版本时右侧“更新到 vX”一键更新；
    /// 下面一行“其他版本”：选旧版或 Beta 安装（回退、试用）。
    /// </summary>
    private Control BuildCoreManagementSection()
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(SubTitle("EasyTier 核心"));

        // ---- 状态卡片 ----
        var iconHost = new ContentControl { Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Center };
        var versionText = new TextBlock { Text = "读取中…", FontSize = 17, FontWeight = FontWeight.SemiBold, Foreground = RgbBrush(243, 244, 246), Tag = CoreVersionTextTag };
        var statusText = new TextBlock { FontSize = 12.5, Foreground = RgbBrush(156, 163, 175), TextWrapping = TextWrapping.Wrap, Tag = CoreStatusTextTag };
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(versionText);
        texts.Children.Add(statusText);
        var refreshBtn = UiIcons.IconButton(UiIconNames.Refresh, "检查更新");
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
        var cardGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
        cardGrid.Children.Add(iconHost);
        Grid.SetColumn(texts, 1);
        cardGrid.Children.Add(texts);
        Grid.SetColumn(actions, 2);
        cardGrid.Children.Add(actions);
        stack.Children.Add(new Border
        {
            Background = RgbBrush(39, 39, 46),
            BorderBrush = RgbBrush(52, 52, 60),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12),
            Child = cardGrid
        });

        string? installed = null;
        bool loadingReleases = true;
        string Source() => string.IsNullOrWhiteSpace(_config.CoreVersion) ? "随主程序" : "手动安装";

        if (!CoreUpdateService.IsSupported)
        {
            actions.IsVisible = false;
            _ = ShowMacAsync();
            async Task ShowMacAsync()
            {
                installed = await ReadCoreVersionAsync();
                versionText.Text = installed is null ? "版本未知" : $"v{installed}";
                statusText.Text = "macOS 上核心随主程序一起更新";
                iconHost.Content = UiIcons.Create(UiIconNames.CheckCircle, 24, RgbBrush(52, 211, 153));
            }
            return stack;
        }

        // ---- 其他版本：下拉 + 含 Beta + 安装 ----
        var versionCombo = new ComboBox { MinWidth = 220, Tag = CoreVersionComboTag, VerticalAlignment = VerticalAlignment.Center };
        versionCombo.Items.Add(new ComboBoxItem { Content = "读取中…", IsEnabled = false });
        versionCombo.SelectedIndex = 0;
        var betaBox = new CheckBox { Content = "含 Beta", IsChecked = _config.CoreIncludeBeta, MinWidth = 0, Tag = CoreBetaCheckTag, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(betaBox, "列表里同时列出预发布版本");
        var installBtn = new Button { Content = "安装", Tag = CoreInstallButtonTag, IsEnabled = false, MinWidth = 88, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var picker = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        picker.Children.Add(betaBox);
        picker.Children.Add(versionCombo);
        picker.Children.Add(installBtn);
        // 新版本在网络重新连接后生效：安装完成的通知里会说明
        stack.Children.Add(OptionRow("其他版本", picker, "回退旧版本或试用 Beta"));

        CoreRelease? Selected() => (versionCombo.SelectedItem as ComboBoxItem)?.Tag as CoreRelease;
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
            versionText.Text = installed is null ? "版本未知" : $"EasyTier v{installed}";
            var target = UpdateTarget();
            updateBtn.IsVisible = target is not null;
            if (target is not null) updateBtn.Content = $"更新到 v{target.Version}";
            (string icon, IBrush brush, string text) = installed is null ? (UiIconNames.Warning, RgbBrush(251, 191, 36), "没能读取核心版本")
                : loadingReleases ? (UiIconNames.Refresh, RgbBrush(156, 163, 175), $"{Source()} · 正在检查更新…")
                : _coreReleases is null ? (UiIconNames.Warning, RgbBrush(251, 191, 36), $"{Source()} · 检查更新失败，点右侧按钮重试")
                : target is not null ? (UiIconNames.Download, RgbBrush(167, 139, 250), $"{Source()} · 有新版本 v{target.Version}")
                : (UiIconNames.CheckCircle, RgbBrush(52, 211, 153), $"{Source()} · 已是最新{(_config.CoreIncludeBeta ? "" : "稳定")}版本");
            iconHost.Content = UiIcons.Create(icon, 24, brush);
            statusText.Text = text;
        }

        void UpdateInstallButton()
        {
            if (_installingCore) return;
            var sel = Selected();
            bool same = sel is not null && IsInstalled(sel);
            installBtn.Content = same ? "当前版本" : "安装";
            installBtn.IsEnabled = sel is not null && !same;
        }

        void FillVersions(string? keepTag = null)
        {
            versionCombo.Items.Clear();
            var list = CoreUpdateService.ForChannel(_coreReleases ?? [], _config.CoreIncludeBeta);
            if (list.Count == 0)
            {
                versionCombo.Items.Add(new ComboBoxItem { Content = loadingReleases ? "读取中…" : _coreReleases is null ? "读取失败" : "没有可用版本", IsEnabled = false });
                versionCombo.SelectedIndex = 0;
            }
            else
            {
                var latestStable = list.FirstOrDefault(r => !r.Prerelease);
                foreach (var r in list)
                {
                    string label = $"v{r.Version}";
                    if (r.Prerelease) label += "  Beta";
                    else if (ReferenceEquals(r, latestStable)) label += "  最新稳定版";
                    if (IsInstalled(r)) label += "  · 当前";
                    versionCombo.Items.Add(new ComboBoxItem { Content = label, Tag = r });
                }
                // 默认选最新稳定版（含 Beta 时选列表第一个，即最新的版本）
                var pick = list.FirstOrDefault(r => r.Tag == keepTag) ?? (_config.CoreIncludeBeta ? list[0] : latestStable ?? list[0]);
                versionCombo.SelectedIndex = list.ToList().IndexOf(pick);
            }
            UpdateInstallButton();
            ShowStatus();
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
                    if (force) await ShowErrorAsync("读取 EasyTier 版本列表失败", ex);
                    else ClientLog.Write($"读取 EasyTier 版本列表失败：{ex}");
                }
                finally
                {
                    refreshBtn.IsEnabled = true;
                }
            }
            loadingReleases = false;
            FillVersions();
        }

        async Task InstallAsync(CoreRelease release, Button progressButton)
        {
            if (_installingCore) return;
            string? keep = Selected()?.Tag;
            _installingCore = true;
            installBtn.IsEnabled = updateBtn.IsEnabled = refreshBtn.IsEnabled = versionCombo.IsEnabled = betaBox.IsEnabled = false;
            progressButton.Content = "下载中…";
            statusText.Text = $"正在安装 v{release.Version}…";
            var progress = new Progress<double>(p => Dispatcher.UIThread.Post(() => { if (_installingCore) progressButton.Content = $"下载中 {p:0}%"; }));
            try
            {
                await (CoreInstaller is { } installer
                    ? installer(release, progress)
                    : Task.Run(() => _coreUpdateService.InstallAsync(release, CoreDirectory, _dataRootDir, _config.GithubMirrorPrefix, progress)));
                _config.CoreVersion = release.Tag;
                _configStore.Save(_config);
                if (OperatingSystem.IsLinux() && CoreVersionReader is null)
                {
                    // 新文件没有之前设置的 cap_net_admin：按“免重复授权”重新设置
                    try { await EasyTierExt.HostCore.Core.CorePrivilegeSetup.PrepareAtStartupAsync(_config.PersistentPrivilege, CoreDirectory); } catch { }
                }
                ShowNotification($"已安装 EasyTier 核心 v{release.Version}，重新连接网络后生效", UiNotifySeverities.Success);
            }
            catch (Exception ex)
            {
                await ShowErrorAsync("安装 EasyTier 核心失败", ex);
            }
            finally
            {
                _installingCore = false;
                updateBtn.IsEnabled = refreshBtn.IsEnabled = versionCombo.IsEnabled = betaBox.IsEnabled = true;
                installed = await ReadCoreVersionAsync();
                FillVersions(keep);
            }
        }

        betaBox.IsCheckedChanged += (_, _) =>
        {
            _config.CoreIncludeBeta = betaBox.IsChecked == true;
            _configStore.Save(_config);
            FillVersions();
        };
        versionCombo.SelectionChanged += (_, _) => UpdateInstallButton();
        refreshBtn.Click += async (_, _) => await LoadReleasesAsync(force: true);
        installBtn.Click += async (_, _) => { if (Selected() is { } r) await InstallAsync(r, installBtn); };
        updateBtn.Click += async (_, _) => { if (UpdateTarget() is { } r) await InstallAsync(r, updateBtn); };

        _ = InitAsync();
        async Task InitAsync()
        {
            installed = await ReadCoreVersionAsync();
            ShowStatus();
            await LoadReleasesAsync(force: false);
        }
        return stack;
    }
}
