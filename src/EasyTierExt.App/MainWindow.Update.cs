using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App.Native;
using EasyTierExt.HostCore.Update;

namespace EasyTierExt.App;

/// <summary>
/// 软件版本与更新：左上角“with Extension · vX.Y.Z”中的版本号是链接，点击在下方弹出浮层
/// （当前 / 最新版本、检查更新、更新并重启或前往 Release、更新说明），不占页面位置；顶栏“发现新版本”胶囊也打开它。
/// 下载更新时版本号链接显示进度，浮层关闭后也能看到。
/// </summary>
public sealed partial class MainWindow
{
    private Popup? _updatePopup;
    private Border? _updateCard;
    private string? _updateLinkProgress;

    private void InitializeUpdateLink()
    {
        AppVersionLink.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(AppVersionLink).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            ToggleUpdatePopup();
        };
        UpdateBannerPill.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            OpenUpdatePopup();
        };
        RefreshUpdateUi();
    }

    /// <summary>浮层（测试用）。</summary>
    internal Popup? UpdatePopup => _updatePopup;

    internal void OpenUpdatePopup()
    {
        EnsureUpdatePopup();
        RefreshUpdateUi();
        _updatePopup!.IsOpen = true;
    }

    private void ToggleUpdatePopup()
    {
        if (_updatePopup is { IsOpen: true })
        {
            _updatePopup.IsOpen = false;
            return;
        }
        OpenUpdatePopup();
    }

    private void EnsureUpdatePopup()
    {
        if (_updatePopup is not null) return;
        _updateCard = new Border
        {
            Width = 400,
            Background = RgbBrush(30, 30, 36),
            BorderBrush = RgbBrush(58, 58, 68),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 14, 16, 16),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 32, Color = Color.FromArgb(150, 0, 0, 0) }),
            Focusable = true
        };
        _updatePopup = new Popup
        {
            Child = new Border { Padding = new Thickness(0, 4, 20, 20), Child = _updateCard },
            IsLightDismissEnabled = true,
            OverlayDismissEventPassThrough = false,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            PlacementTarget = AppVersionLink,
            VerticalOffset = 4
        };
        _updateCard.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            _updatePopup.IsOpen = false;
        };
        _updatePopup.Opened += (_, _) => _updateCard.Focus();
        AppVersionRow.Children.Add(_updatePopup);
    }

    /// <summary>下载更新时版本号链接显示进度（null 恢复版本号）。</summary>
    private void SetUpdateLinkProgress(string? text)
    {
        _updateLinkProgress = text;
        RefreshUpdateLink();
    }

    /// <summary>刷新版本号链接与浮层内容（检查 / 下载状态变化后调用）。</summary>
    private void RefreshUpdateUi()
    {
        RefreshUpdateLink();
        if (_updateCard is not null) _updateCard.Child = BuildUpdateCardContent();
    }

    private void RefreshUpdateLink()
    {
        string current = ClientUpdateService.GetCurrentVersion();
        bool hasUpdate = _latestUpdate is { HasUpdate: true };
        AppVersionLink.Text = _updateLinkProgress is { } p
            ? $"v{current} · {p}"
            : hasUpdate ? $"v{current} · 有新版本" : $"v{current}";
        AppVersionLink.Foreground = hasUpdate ? RgbBrush(196, 181, 253) : RgbBrush(167, 139, 250);
        ToolTip.SetTip(AppVersionLink, hasUpdate ? $"发现新版本 v{_latestUpdate!.LatestVersion}，点击查看" : "软件版本与更新");
    }

    private Control BuildUpdateCardContent()
    {
        string current = ClientUpdateService.GetCurrentVersion();
        var stack = new StackPanel { Spacing = 10 };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock { Text = "软件版本与更新", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = RgbBrush(243, 244, 246) });
        titleRow.Children.Add(new TextBlock { Text = "GitHub", FontSize = 12, Foreground = RgbBrush(107, 114, 128), VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(titleRow);

        bool hasUpdate = _latestUpdate is { HasUpdate: true };
        string summary = _checkingUpdate
            ? $"当前 v{current} · 正在检查…"
            : !string.IsNullOrWhiteSpace(_updateStatusSummary) ? _updateStatusSummary : $"当前 v{current}";
        stack.Children.Add(new TextBlock
        {
            Text = summary,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = hasUpdate ? RgbBrush(196, 181, 253) : RgbBrush(156, 163, 175)
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var checkBtn = new Button
        {
            Content = _checkingUpdate ? "检查中..." : "检查更新",
            IsEnabled = !_checkingUpdate && !_applyingUpdate
        };
        checkBtn.Click += async (_, _) => await CheckForClientUpdateAsync(manual: true);
        buttons.Children.Add(checkBtn);

        if (_latestUpdate is { HasUpdate: true } latest)
        {
            if (!string.IsNullOrWhiteSpace(latest.DownloadUrl))
            {
                var applyBtn = new Button
                {
                    Content = _applyingUpdate ? (_updateLinkProgress ?? "正在更新...") : $"更新至 v{latest.LatestVersion} 并重启",
                    IsEnabled = !_applyingUpdate,
                    Background = RgbBrush(124, 92, 255),
                    Foreground = Brushes.White
                };
                applyBtn.Click += async (_, _) => await ApplyClientUpdateAndRestartAsync(applyBtn);
                buttons.Children.Add(applyBtn);
            }
            else
            {
                var openReleaseBtn = new Button
                {
                    Content = $"前往 Release v{latest.LatestVersion}",
                    Background = RgbBrush(124, 92, 255),
                    Foreground = Brushes.White
                };
                openReleaseBtn.Click += (_, _) => PlatformShell.OpenUrl(latest.HtmlUrl);
                buttons.Children.Add(openReleaseBtn);
            }
        }
        stack.Children.Add(buttons);

        if (_latestUpdate is { HasUpdate: true } notes && !string.IsNullOrWhiteSpace(notes.ReleaseNotes))
        {
            stack.Children.Add(new Border
            {
                Background = RgbBrush(22, 22, 27),
                BorderBrush = RgbBrush(55, 50, 82),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Child = new ScrollViewer
                {
                    MaxHeight = 260,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = new SelectableTextBlock
                    {
                        Text = $"v{notes.LatestVersion} 更新说明：\n{notes.ReleaseNotes}",
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = RgbBrush(209, 213, 219)
                    }
                }
            });
        }
        return stack;
    }
}
