using EasyTierExt.HostCore.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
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

    private Control BuildCoreManagementSection()
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(SubTitle("EasyTier 核心"));

        var currentText = MutedText("读取中…");
        stack.Children.Add(OptionRow("当前版本", currentText));
        string? installed = null;
        void ShowCurrent() => currentText.Text = installed is null
            ? "未知"
            : $"v{installed}（{(string.IsNullOrWhiteSpace(_config.CoreVersion) ? "随主程序" : "手动安装")}）";

        if (!CoreUpdateService.IsSupported)
        {
            stack.Children.Add(MutedText("macOS 上核心随主程序一起更新。"));
            _ = LoadCurrentAsync();
            return stack;
        }

        var betaSwitch = new ToggleSwitch { IsChecked = _config.CoreIncludeBeta, OnContent = "开启", OffContent = "关闭", MinWidth = 0 };
        stack.Children.Add(OptionRow("包含 Beta 版本", betaSwitch, "默认只列出稳定版"));

        var versionCombo = new ComboBox { MinWidth = 200, Tag = CoreVersionComboTag, VerticalAlignment = VerticalAlignment.Center };
        versionCombo.Items.Add(new ComboBoxItem { Content = "读取中…", IsEnabled = false });
        versionCombo.SelectedIndex = 0;
        var installBtn = new Button { Content = "安装", Tag = CoreInstallButtonTag, IsEnabled = false, MinWidth = 72, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var refreshBtn = UiIcons.IconButton(UiIconNames.Refresh, "重新读取版本列表");
        refreshBtn.VerticalAlignment = VerticalAlignment.Center;
        var picker = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        picker.Children.Add(versionCombo);
        picker.Children.Add(installBtn);
        picker.Children.Add(refreshBtn);
        stack.Children.Add(OptionRow("安装版本", picker, "默认最新稳定版；正在运行的网络重新连接后换成新版本"));

        CoreRelease? Selected() => (versionCombo.SelectedItem as ComboBoxItem)?.Tag as CoreRelease;

        void UpdateInstallButton()
        {
            if (_installingCore) return;
            var sel = Selected();
            bool same = sel is not null && installed is not null && string.Equals(sel.Version, installed, StringComparison.OrdinalIgnoreCase);
            installBtn.Content = same ? "已安装" : "安装";
            installBtn.IsEnabled = sel is not null && !same;
        }

        void FillVersions(string? keepTag = null)
        {
            versionCombo.Items.Clear();
            var list = CoreUpdateService.ForChannel(_coreReleases ?? [], _config.CoreIncludeBeta);
            if (list.Count == 0)
            {
                versionCombo.Items.Add(new ComboBoxItem { Content = _coreReleases is null ? "读取失败" : "没有可用版本", IsEnabled = false });
                versionCombo.SelectedIndex = 0;
                UpdateInstallButton();
                return;
            }
            var latestStable = list.FirstOrDefault(r => !r.Prerelease);
            foreach (var r in list)
            {
                string label = $"v{r.Version}";
                if (r.Prerelease) label += "  Beta";
                else if (ReferenceEquals(r, latestStable)) label += "  最新稳定版";
                if (installed is not null && string.Equals(r.Version, installed, StringComparison.OrdinalIgnoreCase)) label += "  · 当前";
                versionCombo.Items.Add(new ComboBoxItem { Content = label, Tag = r });
            }
            // 默认选最新稳定版（开启 Beta 时选列表第一个，即最新的版本）
            var pick = list.FirstOrDefault(r => r.Tag == keepTag) ?? (_config.CoreIncludeBeta ? list[0] : latestStable ?? list[0]);
            versionCombo.SelectedIndex = list.ToList().IndexOf(pick);
            UpdateInstallButton();
        }

        async Task LoadReleasesAsync(bool force)
        {
            if (_coreReleases is null || force)
            {
                refreshBtn.IsEnabled = false;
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
            FillVersions();
        }

        async Task LoadCurrentAsync()
        {
            installed = await ReadCoreVersionAsync();
            ShowCurrent();
        }

        betaSwitch.IsCheckedChanged += (_, _) =>
        {
            _config.CoreIncludeBeta = betaSwitch.IsChecked == true;
            _configStore.Save(_config);
            FillVersions();
        };
        versionCombo.SelectionChanged += (_, _) => UpdateInstallButton();
        refreshBtn.Click += async (_, _) => await LoadReleasesAsync(force: true);
        installBtn.Click += async (_, _) =>
        {
            if (Selected() is not { } release || _installingCore) return;
            string? keep = release.Tag;
            _installingCore = true;
            installBtn.IsEnabled = false;
            versionCombo.IsEnabled = false;
            installBtn.Content = "下载中";
            var progress = new Progress<double>(p => Dispatcher.UIThread.Post(() => { if (_installingCore) installBtn.Content = $"{p:0}%"; }));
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
                versionCombo.IsEnabled = true;
                await LoadCurrentAsync();
                FillVersions(keep);
            }
        };

        _ = InitAsync();
        async Task InitAsync()
        {
            await LoadCurrentAsync();
            await LoadReleasesAsync(force: false);
        }
        return stack;
    }
}
