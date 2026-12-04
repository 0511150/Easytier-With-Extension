using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Update;

namespace EasyTierExt.App;

/// <summary>
/// 软件版本与更新：左上角“with Extension · vX.Y.Z Update”。点版本号打开版本历史（窗口内浮层）：列出最近的 Release，
/// 可安装任一版本（包括旧版本，下载后重启），没有本平台包时打开该版本的 Release 页；打开时顺带检查更新。
/// 有新版本时版本号右侧出现“Update”，点它下载并重启；下载进度显示在“Update”处。
/// </summary>
public sealed partial class MainWindow
{
    private string? _updateLinkProgress;
    private Popup? _versionPopup;
    private CancellationTokenSource? _versionListCts;

    /// <summary>版本历史浮层（测试用）。</summary>
    internal Popup? VersionHistoryPopup => _versionPopup;

    /// <summary>版本列表的来源（测试用；缺省从 GitHub 获取）。</summary>
    internal Func<CancellationToken, Task<IReadOnlyList<ClientUpdateCheckResult>>>? ReleaseListLoader { get; set; }

    /// <summary>版本历史里“安装 / 更新”按钮的 Tag（测试用）。</summary>
    internal const string VersionInstallTag = "version-install";

    private void InitializeUpdateLink()
    {
        AppVersionLink.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(AppVersionLink).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            ShowVersionHistory();
        };
        AppUpdateLink.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(AppUpdateLink).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            await StartClientUpdateAsync();
        };
        RefreshUpdateUi();
    }

    /// <summary>测试用：设置检查结果并刷新。</summary>
    internal void SetLatestUpdateForTest(ClientUpdateCheckResult? result)
    {
        _latestUpdate = result;
        RefreshUpdateUi();
    }

    /// <summary>点“Update”：有本平台包时下载并重启，否则打开 Release 页。</summary>
    internal async Task StartClientUpdateAsync()
    {
        if (_latestUpdate is not { HasUpdate: true } latest || _applyingUpdate) return;
        if (string.IsNullOrWhiteSpace(latest.DownloadUrl))
        {
            PlatformShell.OpenUrl(latest.HtmlUrl);
            return;
        }
        await ApplyClientUpdateAndRestartAsync(latest);
    }

    /// <summary>下载更新时“Update”处显示进度（null 恢复）。</summary>
    private void SetUpdateLinkProgress(string? text)
    {
        _updateLinkProgress = text;
        RefreshUpdateUi();
    }

    /// <summary>刷新版本号与“Update”（检查 / 下载状态变化后调用）。</summary>
    private void RefreshUpdateUi()
    {
        string current = ClientUpdateService.GetCurrentVersion();
        AppVersionLink.Text = _checkingUpdate ? $"v{current} · 检查中" : $"v{current}";
        ToolTip.SetTip(AppVersionLink, "版本历史与检查更新");

        bool hasUpdate = _latestUpdate is { HasUpdate: true };
        AppUpdateLink.IsVisible = hasUpdate || _updateLinkProgress is not null;
        AppUpdateLink.Text = _updateLinkProgress ?? "Update";
        AppUpdateLink.Cursor = _applyingUpdate ? Cursor.Default : new Cursor(StandardCursorType.Hand);
        if (_latestUpdate is { HasUpdate: true } latest)
        {
            string action = string.IsNullOrWhiteSpace(latest.DownloadUrl) ? $"前往 Release v{latest.LatestVersion}" : $"更新至 v{latest.LatestVersion} 并重启";
            string notes = (latest.ReleaseNotes ?? "").Trim();
            if (notes.Length > 600) notes = notes[..600] + "…";
            ToolTip.SetTip(AppUpdateLink, notes.Length > 0 ? $"{action}\n\n{notes}" : action);
        }
    }

    private void NotifyUpdateCheckResult(ClientUpdateCheckResult res)
    {
        if (res.HasUpdate) ShowNotification($"发现新版本 v{res.LatestVersion}，点左上角 Update 更新", UiNotifySeverities.Info);
        else ShowNotification("已是最新版本", UiNotifySeverities.Success);
    }

    // ---------------- 版本历史 ----------------

    private static IBrush VBrush(byte r, byte g, byte b, byte a = 255) => new SolidColorBrush(Color.FromArgb(a, r, g, b));

    /// <summary>点版本号：打开 / 关闭版本历史浮层（锚在版本号下方，画在主窗口内）。</summary>
    internal void ShowVersionHistory()
    {
        if (_versionPopup is { IsOpen: true })
        {
            _versionPopup.IsOpen = false;
            return;
        }

        var list = new StackPanel { Spacing = 2 };
        var status = new TextBlock { Text = "正在获取版本列表...", FontSize = 12, Foreground = VBrush(142, 146, 159), Margin = new Thickness(8, 8) };
        list.Children.Add(status);

        var releasesBtn = UiIcons.IconButton(UiIconNames.External, "在浏览器中打开 Releases 页", bordered: false, size: 28);
        releasesBtn.Click += (_, _) => PlatformShell.OpenUrl(ClientUpdateService.ReleasesPageUrl);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(8, 0, 0, 6) };
        header.Children.Add(new TextBlock
        {
            Text = "版本历史", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = VBrush(243, 244, 246),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(releasesBtn, 1);
        header.Children.Add(releasesBtn);

        var card = new Border
        {
            Background = VBrush(34, 34, 38),
            BorderBrush = VBrush(58, 58, 66),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 12, 10, 10),
            Width = 380,
            Focusable = true,
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 32, Color = Color.FromArgb(150, 0, 0, 0) }),
            Child = new DockPanel
            {
                Children =
                {
                    header,
                    new ScrollViewer
                    {
                        Content = list,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                    }
                }
            }
        };
        DockPanel.SetDock(header, Dock.Top);

        var popup = new Popup
        {
            // 画在主窗口内（不是独立窗口），锚在版本号下方
            ShouldUseOverlayLayer = true,
            Child = new Border { Padding = new Thickness(0, 4, 12, 20), Child = card },
            IsLightDismissEnabled = true,
            OverlayDismissEventPassThrough = false,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            HorizontalOffset = 12,
            PlacementTarget = AppVersionLink
        };
        var cts = new CancellationTokenSource();
        card.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            popup.IsOpen = false;
        };
        popup.Opened += (_, _) =>
        {
            card.MaxHeight = Math.Max(240, ClientSize.Height * 0.75);
            card.Focus();
        };
        popup.Closed += (_, _) =>
        {
            cts.Cancel();
            RootGrid.Children.Remove(popup);
            if (ReferenceEquals(_versionPopup, popup)) _versionPopup = null;
        };
        Grid.SetColumnSpan(popup, 2);
        RootGrid.Children.Add(popup);
        _versionPopup = popup;
        _versionListCts?.Cancel();
        _versionListCts = cts;
        popup.IsOpen = true;
        _ = LoadVersionHistoryAsync(list, status, cts.Token);
    }

    private async Task LoadVersionHistoryAsync(StackPanel list, TextBlock status, CancellationToken ct)
    {
        _checkingUpdate = true;
        RefreshUpdateUi();
        try
        {
            var loader = ReleaseListLoader ?? (t => _updateService.ListReleasesAsync(ct: t));
            var releases = await loader(ct);
            if (ct.IsCancellationRequested) return;
            // 顺带检查更新：最新的正式版
            var latest = releases.FirstOrDefault(r => !r.Prerelease);
            if (latest is not null) _latestUpdate = latest;
            list.Children.Clear();
            if (releases.Count == 0)
            {
                status.Text = "暂无发布的版本";
                list.Children.Add(status);
                return;
            }
            foreach (var release in releases) list.Children.Add(CreateVersionRow(release, ReferenceEquals(release, latest)));
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            status.Text = $"获取版本列表失败：{ex.Message}";
            status.Foreground = VBrush(248, 113, 113);
            status.TextWrapping = TextWrapping.Wrap;
        }
        finally
        {
            _checkingUpdate = false;
            RefreshUpdateUi();
        }
    }

    private static Border VersionTag(string text, IBrush fg, IBrush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(6, 1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = fg }
    };

    /// <summary>一个版本：版本号与标签（当前 / 最新 / 预发布）、日期与说明首行；右侧“更新 / 安装”（没有本平台包时为打开 Release 页）。</summary>
    private Control CreateVersionRow(ClientUpdateCheckResult release, bool latest)
    {
        bool current = ClientUpdateService.IsCurrentRelease(release);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(new TextBlock
        {
            Text = $"v{release.LatestVersion}", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = VBrush(243, 244, 246),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (current) titleRow.Children.Add(VersionTag("当前", VBrush(74, 222, 128), VBrush(34, 197, 94, 40)));
        if (latest && !current) titleRow.Children.Add(VersionTag("最新", VBrush(196, 181, 253), VBrush(124, 92, 255, 50)));
        if (release.Prerelease) titleRow.Children.Add(VersionTag("预发布", VBrush(251, 191, 36), VBrush(245, 158, 11, 40)));

        string notes = (release.ReleaseNotes ?? string.Empty).Trim();
        string firstLine = notes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        string date = release.PublishedAt is { } p ? p.ToLocalTime().ToString("yyyy-MM-dd") : string.Empty;
        string sub = string.Join(" · ", new[] { date, firstLine.TrimStart('#', '-', '*', ' ') }.Where(s => s.Length > 0));

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(titleRow);
        if (sub.Length > 0)
        {
            info.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = VBrush(142, 146, 159), TextTrimming = TextTrimming.CharacterEllipsis });
        }

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(info);
        if (!current)
        {
            Control action;
            if (string.IsNullOrWhiteSpace(release.DownloadUrl))
            {
                var open = UiIcons.IconButton(UiIconNames.External, $"没有本平台的安装包，前往 v{release.LatestVersion} 的 Release 页", bordered: false, size: 28);
                open.Click += (_, _) => PlatformShell.OpenUrl(release.HtmlUrl);
                action = open;
            }
            else
            {
                bool newer = release.HasUpdate;
                var install = new Button
                {
                    Content = newer ? "更新" : "安装",
                    FontSize = 12,
                    Height = 28,
                    MinHeight = 0,
                    Padding = new Thickness(12, 0),
                    VerticalContentAlignment = VerticalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = VersionInstallTag,
                    IsEnabled = !_applyingUpdate
                };
                if (newer)
                {
                    install.Background = VBrush(124, 92, 255);
                    install.Foreground = Brushes.White;
                }
                ToolTip.SetTip(install, newer
                    ? $"下载 v{release.LatestVersion} 并重启"
                    : $"下载 v{release.LatestVersion} 并重启（回退到旧版本，之后的新功能与设置项不可用）");
                install.Click += async (_, _) =>
                {
                    if (_versionPopup is { } popup) popup.IsOpen = false;
                    await ApplyClientUpdateAndRestartAsync(release);
                };
                action = install;
            }
            Grid.SetColumn(action, 1);
            row.Children.Add(action);
        }

        var container = new Border
        {
            Padding = new Thickness(8, 7),
            CornerRadius = new CornerRadius(8),
            Background = current ? VBrush(255, 255, 255, 10) : Brushes.Transparent,
            Child = row
        };
        if (notes.Length > 0) ToolTip.SetTip(info, notes.Length > 600 ? notes[..600] + "…" : notes);
        return container;
    }
}
