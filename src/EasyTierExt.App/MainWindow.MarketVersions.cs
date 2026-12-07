using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 插件历史版本（插件源 2.2.2 起带 <c>history</c>）：插件中心卡片上点版本号，在窗口内浮层列出该插件的各个版本，
/// 可安装任一版本（包括回退到旧版本）。安装走与“安装 / 更新”相同的后台任务（进度显示在卡片上）。
/// </summary>
public sealed partial class MainWindow
{
    private Popup? _pluginVersionsPopup;

    /// <summary>插件版本历史浮层（测试用）。</summary>
    internal Popup? PluginVersionsPopup => _pluginVersionsPopup;

    /// <summary>插件源里的全部插件（测试用）。</summary>
    internal IEnumerable<SourcedRegistryPlugin> MarketItemsForTest => _cachedOfficialItems.Concat(CurrentThirdPartyItems());

    /// <summary>直接设置第三方插件源的加载结果（测试用）。</summary>
    internal void SetThirdPartyItemsForTest(List<SourcedRegistryPlugin> items) => _cachedThirdPartyItems = items;

    /// <summary>已安装的插件（测试用）。</summary>
    internal InstalledPluginInfo? InstalledForTest(string id) =>
        _pluginManager.GetInstalledPlugins().FirstOrDefault(i => string.Equals(i.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>版本历史里“安装 / 更新”按钮的 Tag（测试用）。</summary>
    internal const string PluginVersionInstallTag = "plugin-version-install";

    /// <summary>卡片的版本号可点（有历史版本时）：带下划线、手形光标，点击打开版本历史。</summary>
    private void MarketAttachVersionHistory(TextBlock versionText, SourcedRegistryPlugin item, InstalledPluginInfo? inst)
    {
        if (item.Entry.History is not { Count: > 0 }) return;
        foreach (var run in versionText.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Where(r => r.Text?.StartsWith('v') == true))
        {
            run.TextDecorations ??= TextDecorations.Underline;
        }
        versionText.Cursor = new Cursor(StandardCursorType.Hand);
        versionText.Background = Brushes.Transparent;
        ToolTip.SetTip(versionText, Tr("历史版本", "Version history"));
        versionText.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(versionText).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            MarketShowVersions(item, inst, versionText);
        };
    }

    internal void MarketShowVersions(SourcedRegistryPlugin item, InstalledPluginInfo? inst, Control anchor)
    {
        if (_pluginVersionsPopup is { IsOpen: true })
        {
            _pluginVersionsPopup.IsOpen = false;
            return;
        }

        var list = new StackPanel { Spacing = 2 };
        var versions = item.Entry.AllVersions();
        for (int i = 0; i < versions.Count; i++)
        {
            list.Children.Add(MarketCreateVersionRow(item, inst, versions[i], latest: i == 0));
        }

        var card = new Border
        {
            Background = MarketBrush(34, 34, 38),
            BorderBrush = MarketBrush(58, 58, 66),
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
                    new TextBlock
                    {
                        Text = Tr($"{item.Entry.Name} · 历史版本", $"{item.Entry.DisplayName} · Version history"), FontSize = 14, FontWeight = FontWeight.SemiBold,
                        Foreground = MarketBrush(243, 244, 246), Margin = new Thickness(8, 0, 0, 8), [DockPanel.DockProperty] = Dock.Top
                    },
                    new ScrollViewer
                    {
                        Content = list,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                    }
                }
            }
        };

        var popup = new Popup
        {
            // 画在主窗口内，锚在版本号下方
            ShouldUseOverlayLayer = true,
            Child = new Border { Padding = new Thickness(0, 4, 12, 20), Child = card },
            IsLightDismissEnabled = true,
            OverlayDismissEventPassThrough = false,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            PlacementTarget = anchor
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            popup.IsOpen = false;
        };
        popup.Opened += (_, _) =>
        {
            card.MaxHeight = Math.Max(240, ClientSize.Height * 0.7);
            card.Focus();
        };
        popup.Closed += (_, _) =>
        {
            RootGrid.Children.Remove(popup);
            if (ReferenceEquals(_pluginVersionsPopup, popup)) _pluginVersionsPopup = null;
        };
        // 挂在主窗口根部：插件中心页面重绘时浮层不随之销毁
        Grid.SetColumnSpan(popup, 2);
        RootGrid.Children.Add(popup);
        _pluginVersionsPopup = popup;
        popup.IsOpen = true;
    }

    private static Border MarketVersionTagChip(string text, IBrush fg, IBrush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(6, 1),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = fg }
    };

    /// <summary>一个版本：版本号与标签（已安装 / 最新）、日期；右侧“更新 / 安装”，不能安装时为灰色并说明原因。</summary>
    private Control MarketCreateVersionRow(SourcedRegistryPlugin item, InstalledPluginInfo? inst, RegistryPluginEntry version, bool latest)
    {
        string? installedVersion = inst?.Manifest.Version;
        bool installed = installedVersion is { Length: > 0 } &&
                         !MarketplaceService.IsUpdateAvailable(installedVersion, version.Version) &&
                         !MarketplaceService.IsUpdateAvailable(version.Version, installedVersion);

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        title.Children.Add(new TextBlock
        {
            Text = $"v{version.Version}", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = MarketBrush(243, 244, 246),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (installed) title.Children.Add(MarketVersionTagChip(Tr("已安装", "Installed"), MarketBrush(74, 222, 128), MarketBrush(34, 197, 94, 40)));
        if (latest && !installed) title.Children.Add(MarketVersionTagChip(Tr("最新", "Latest"),MarketBrush(196, 181, 253), MarketBrush(124, 92, 255, 50)));

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(title);
        string date = DateTimeOffset.TryParse(version.PublishedAt, out var published) ? published.ToLocalTime().ToString("yyyy-MM-dd") : string.Empty;
        string host = ClientUpdateService.GetCurrentVersion();
        bool hostOk = MarketplaceService.IsHostVersionSatisfied(version.MinHostVersion, host);
        string sub = string.Join(" · ", new[] { date, hostOk ? string.Empty : Tr($"需要主程序 {version.MinHostVersion}", $"Requires app {version.MinHostVersion}") }.Where(s => s.Length > 0));
        if (sub.Length > 0)
        {
            info.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = hostOk ? MarketBrush(142, 146, 159) : MarketBrush(251, 191, 36) });
        }

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(info);
        if (!installed)
        {
            bool newer = installedVersion is null || MarketplaceService.IsUpdateAvailable(installedVersion, version.Version);
            bool supported = version.ResolvePackage(_marketplace.Rid) is not null;
            bool busy = _marketJobs.ContainsKey(item.Entry.Id);
            var button = new Button
            {
                Content = installedVersion is null ? Tr("安装", "Install") : newer ? Tr("更新", "Update") : Tr("安装", "Install"),
                FontSize = 12,
                Height = 28,
                MinHeight = 0,
                Padding = new Thickness(12, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = PluginVersionInstallTag,
                IsEnabled = supported && hostOk && !busy
            };
            if (newer && button.IsEnabled) MarketApplyAccent(button);
            ToolTip.SetTip(button,
                !supported ? MarketplaceService.UnsupportedPlatformMessage(_marketplace.Rid)
                : !hostOk ? Tr($"需要主程序 {version.MinHostVersion} 或更高版本（当前 {host}）", $"Requires app {version.MinHostVersion} or later (current: {host})")
                : busy ? Tr("正在安装该插件", "This plugin is being installed")
                : newer ? Tr($"安装 v{version.Version}", $"Install v{version.Version}")
                : Tr($"回退到 v{version.Version}（之后版本的新功能不可用）", $"Roll back to v{version.Version} (features from later versions won't be available)"));
            ToolTip.SetShowOnDisabled(button, true);
            button.Click += (_, _) =>
            {
                if (_pluginVersionsPopup is { } popup) popup.IsOpen = false;
                _ = MarketInstallAsync(item, showErrorDialog: true, pinnedVersion: version);
            };
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
        }

        return new Border
        {
            Padding = new Thickness(8, 7),
            CornerRadius = new CornerRadius(8),
            Background = installed ? MarketBrush(255, 255, 255, 10) : Brushes.Transparent,
            Child = row
        };
    }
}
