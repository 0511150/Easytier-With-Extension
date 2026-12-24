using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Plugins;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, Border> _navButtons = new(StringComparer.Ordinal);
    private readonly HashSet<string> _restartingPlugins = new(StringComparer.OrdinalIgnoreCase);
    private DeclarativePluginRenderer? _activePluginRenderer;

    #region Sidebar Navigation

    private void BuildStaticMenus()
    {
        AddNavButton(CoreMenuPanel, "core:overview", Tr("网络概览", "Overview"));
        AddNavButton(CoreMenuPanel, "core:quick", Tr("设置", "Settings"));
        AddNavButton(MarketMenuPanel, "market:main", Tr("插件中心", "Plugin Center"));
    }

    private void AddNavButton(StackPanel parent, string route, string title)
    {
        var border = CreateNavRow(title);
        border.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
            {
                NavigateTo(route);
            }
        };
        _navButtons[route] = border;
        parent.Children.Add(border);
    }

    /// <summary>导航项外观：左侧指示条（选中时紫色）+ 标题，结构供 <see cref="HighlightActiveNav"/> 使用。</summary>
    private static Border CreateNavRow(string title)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Background = Brushes.Transparent
        };

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var indicator = new Border
        {
            Width = 3,
            Height = 16,
            CornerRadius = new CornerRadius(2),
            Background = Brushes.Transparent,
            Tag = "indicator"
        };
        var text = new TextBlock
        {
            Text = title,
            FontSize = 13,
            Foreground = RgbBrush(209, 213, 219),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(indicator, 0);
        Grid.SetColumn(text, 1);
        row.Children.Add(indicator);
        row.Children.Add(text);
        border.Child = row;
        return border;
    }

    private void HighlightActiveNav()
    {
        foreach (var (route, border) in _navButtons)
        {
            bool active = route == _activeRoute;
            border.Background = active ? RgbBrush(37, 37, 43) : Brushes.Transparent;
            if (border.Child is Grid g && g.Children[0] is Border ind && g.Children[1] is TextBlock tb)
            {
                ind.Background = active ? RgbBrush(124, 92, 255) : Brushes.Transparent;
                tb.Foreground = active ? RgbBrush(243, 244, 246) : RgbBrush(185, 190, 200);
                tb.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }
    }

    internal void NavigateTo(string route)
    {
        // 页面已分离到独立窗口：提示已在新窗口打开，主窗口不变
        if (TryHandleDetached(route))
        {
            return;
        }
        _activeRoute = route;
        HighlightActiveNav();
        RenderActiveRoute();
        RefreshGlobalOverlay();

        // 打开页面就拿最新数据，不用再点刷新：插件页面通知插件推送，插件中心检查插件源与更新，概览刷新节点
        var parts = route.Split(':', 3);
        if (parts.Length == 3 && parts[0] == "plugin")
        {
            _ = _pluginManager.SendPageOpenedAsync(parts[1], parts[2]);
        }
        else if (route == MarketRoute)
        {
            RefreshMarketplaceOnOpen();
        }
        else if (route == "core:overview")
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_activeRoute == "core:overview") RefreshOverviewInPlace();
            });
        }
    }

    private int _onlineNetworkCount;

    private void UpdateNetworkIndicators(List<HostNetworkStatus> networks) =>
        UpdateNetworkIndicators(networks.Count(network => network.Running));

    internal void UpdateNetworkIndicators(int online)
    {
        _onlineNetworkCount = online;
        int visible = Math.Min(online, 4);
        while (SidebarNetworkDots.Children.Count > visible)
            SidebarNetworkDots.Children.RemoveAt(SidebarNetworkDots.Children.Count - 1);
        while (SidebarNetworkDots.Children.Count < visible)
            SidebarNetworkDots.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 8, Height = 8, Fill = RgbBrush(34, 197, 94)
            });

        string status = Tr($"在线网络: {online}", $"Online networks: {online}");
        ToolTip.SetTip(BrandNetworkRow, status);
        Avalonia.Automation.AutomationProperties.SetName(BrandNetworkRow, $"EasyTier · {status}");
    }

    #endregion

    #region Page Rendering

    private void RenderActiveRoute()
    {
        _logTextBox = null;
        _activePluginRenderer?.CloseOverlaysSilently();
        _activePluginRenderer = null;
        SetViewerLayout(false);

        if (_activeRoute != "core:overview")
        {
            _overviewScrollViewer = null;
            _overviewCoreInfoText = null;
            _overviewCardsPanel = null;
            _overviewFooterSummary = null;
            _overviewFooterTime = null;
            _overviewToggles.Clear();
            _overviewStatusTexts.Clear();
            _overviewLastRenderSig = string.Empty;
        }
        if (_activeRoute != "core:quick")
        {
            _runOnStartupSwitch = null;
            _globalSettingsHost = null;
            _startupSettingsHost = null;
        }

        if (!_activeRoute.StartsWith("plugin:", StringComparison.Ordinal))
        {
            _viewportController.HideAll();
        }

        // 顶栏小标签只属于当前插件页面；插件页面渲染时再放上
        PluginTitleSlot.HorizontalAlignment = HorizontalAlignment.Right;
        PluginTitleSlot.Child = null;
        PluginStatusSlot.Child = null;
        StatusPill.SetAction(null, null);
        try
        {
            if (_activeRoute == "core:overview")
            {
                PageTitleText.Text = Tr("网络概览", "Overview");
                RenderOverviewPage();
            }
            else if (_activeRoute == "core:quick")
            {
                PageTitleText.Text = Tr("设置", "Settings");
                RenderNetworkConfigPage();
            }
            else if (_activeRoute == "market:main")
            {
                PageTitleText.Text = Tr("插件中心", "Plugin Center");
                RenderMarketplacePage();
            }
            else if (_activeRoute.StartsWith("plugin:", StringComparison.Ordinal))
            {
                var parts = _activeRoute.Split(':', 3);
                if (parts.Length == 3)
                {
                    var plugin = _pluginManager.GetInstalledPlugins().FirstOrDefault(p => p.Manifest.Id == parts[1]);
                    var menu = plugin?.Manifest.Menus.FirstOrDefault(m => m.Id == parts[2]);
                    var menuTitle = plugin is not null && menu is not null ? PluginMenuTitles.Display(plugin.Manifest, menu) : parts[2];
                    PageTitleText.Text = menuTitle;
                    RenderPluginPage(parts[1], parts[2]);
                }
            }
        }
        catch (Exception ex)
        {
            StatusPill.SetAction(null, null);
            PluginTitleSlot.HorizontalAlignment = HorizontalAlignment.Right;
            PluginTitleSlot.Child = null;
            PluginStatusSlot.Child = null;
            SetViewerLayout(false);
            _viewportController.HideAll();
            ContentHost.Children.Clear();
            ContentHost.Children.Add(new TextBlock
            {
                Text = Tr($"页面渲染异常: {ex.Message}", $"Couldn't show this page: {ex.Message}"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = RgbBrush(248, 113, 113),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
    }

    private void RenderPluginPage(string pluginId, string menuId)
    {
        var schema = _pluginManager.GetMenuSchema(pluginId, menuId);
        if (schema is null)
        {
            _activePluginRenderer?.CloseOverlaysSilently();
            _activePluginRenderer = null;
            _viewportController.HideAll();
            PluginTitleSlot.HorizontalAlignment = HorizontalAlignment.Right;
            PluginTitleSlot.Child = null;
            PluginStatusSlot.Child = null;
            StatusPill.SetAction(null, null);
            SetViewerLayout(false);
            ContentHost.Children.Clear();
            ContentHost.Children.Add(CreatePluginPendingView(pluginId, menuId));
            return;
        }

        // 同一页面只有浮层分组变化（打开 / 关闭面板）时原地更新浮层，不重建页面，避免闪烁
        if (_activePluginRenderer is { } current &&
            current.TryUpdateOverlaysOnly(pluginId, menuId, schema, _pluginManager.GetMenuValues(pluginId, menuId)))
        {
            PluginTitleSlot.Child = current.TitleBarContent;
            PluginStatusSlot.Child = current.TitleBarStatus;
            return;
        }

        // 旧页面的浮层静默关闭（不回传 dismiss，插件仍认为面板开着时新页面会再次弹出）
        _activePluginRenderer?.CloseOverlaysSilently();
        ContentHost.Children.Clear();
        SetViewerLayout(DeclarativePluginRenderer.IsViewerPage(schema));
        var renderer = new DeclarativePluginRenderer(
            (pid, _, action) => _pluginManager.SendUiActionAsync(pid, action),
            _viewportController)
        {
            OverlayHost = ContentHost,
            ViewerWindowInsets = () => new Size(RootGrid.ColumnDefinitions[0].ActualWidth, TopBar.Bounds.Height),
            NetworkButton = StatusPill,
            TitleBarSupported = true
        };
        _activePluginRenderer = renderer;

        var element = renderer.Render(pluginId, menuId, schema, _pluginManager.GetMenuValues(pluginId, menuId));
        ContentHost.Children.Insert(0, element);
        PluginTitleSlot.Child = renderer.TitleBarContent;
        PluginStatusSlot.Child = renderer.TitleBarStatus;
    }

    private void SetViewerLayout(bool viewer)
    {
        var sidebar = RootGrid.ColumnDefinitions[0];
        sidebar.PropertyChanged -= OnViewerSidebarWidthChanged;
        ContentHost.Margin = viewer ? default : new Thickness(20);
        MinWidth = viewer ? ViewerMinimumWidth(sidebar.Width.Value) : 720;
        MinHeight = viewer ? 360 : 520;
        if (viewer)
            sidebar.PropertyChanged += OnViewerSidebarWidthChanged;
    }

    private void OnViewerSidebarWidthChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ColumnDefinition.WidthProperty && sender is ColumnDefinition sidebar)
            MinWidth = ViewerMinimumWidth(sidebar.Width.Value);
    }

    internal static double ViewerMinimumWidth(double sidebarWidth) => Math.Max(520, sidebarWidth + 360);

    /// <summary>插件运行后这么久还没发来界面，视为没有响应（页面给出“重新启动”）。</summary>
    internal static readonly TimeSpan PluginUiTimeout = TimeSpan.FromSeconds(15);

    /// <summary>插件页面按钮“重新启动”的 Tag（测试用）。</summary>
    internal const string PluginRestartButtonTag = "plugin-restart";

    /// <summary>侧栏右键菜单“重启插件”的 Tag（测试用）。</summary>
    internal const string SidebarRestartPluginMenuTag = "sidebar-restart-plugin";

    /// <summary>插件中心卡片“重启”按钮的 Tag（测试用）。</summary>
    internal const string MarketRestartPluginButtonTag = "market-restart-plugin";

    /// <summary>从界面重启指定插件（供侧栏右键菜单、插件中心与错误页共用）；同一插件并发点击自动防重入。</summary>
    internal async Task RestartPluginFromUiAsync(string pluginId, string? preferredMenuId = null)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || !_restartingPlugins.Add(pluginId))
        {
            return;
        }
        var displayName = PluginDisplayName(pluginId, pluginId);
        try
        {
            ShowNotification(Tr($"正在重启插件“{displayName}”…", $"Restarting \"{displayName}\"…"), UiNotifySeverities.Info, 2000);
            await _pluginManager.RestartPluginAsync(pluginId);
            ShowNotification(Tr($"已重启插件“{displayName}”", $"Restarted \"{displayName}\""), UiNotifySeverities.Success);
        }
        catch (Exception ex)
        {
            ShowNotification(Tr($"重启插件“{displayName}”失败：{ex.Message}", $"Couldn't restart \"{displayName}\": {ex.Message}"), UiNotifySeverities.Error);
        }
        finally
        {
            _restartingPlugins.Remove(pluginId);
        }

        if (_activeRoute.StartsWith($"plugin:{pluginId}:", StringComparison.Ordinal) &&
            _activeRoute.Split(':', 3) is [_, _, var activeMenuId])
        {
            RenderPluginPage(pluginId, activeMenuId);
        }
        else if (!string.IsNullOrWhiteSpace(preferredMenuId) && _activeRoute == $"plugin:{pluginId}:{preferredMenuId}")
        {
            RenderPluginPage(pluginId, preferredMenuId);
        }
    }

    /// <summary>
    /// 插件还没有界面时的页面：插件在运行且未超时时显示“正在等待”（超时后自动刷新）；
    /// 插件已退出 / 启动失败 / 长时间没有响应时显示原因和“重新启动”，不再一直停在“正在等待”。
    /// </summary>
    private Control CreatePluginPendingView(string pluginId, string menuId)
    {
        var panel = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (_pluginManager.IsPluginUpdating(pluginId))
        {
            panel.Children.Add(new TextBlock
            {
                Text = Tr("插件正在更新中，暂时不可用，请稍候...", "Plugin is updating and temporarily unavailable. Please wait..."),
                Foreground = RgbBrush(156, 163, 175),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return panel;
        }
        var running = _pluginManager.GetRunningDuration(pluginId);
        if (running is { } elapsed && elapsed < PluginUiTimeout)
        {
            panel.Children.Add(new TextBlock { Text = Tr("正在等待插件初始化界面...", "Waiting for the plugin to load its page..."), Foreground = RgbBrush(156, 163, 175) });
            string route = $"plugin:{pluginId}:{menuId}";
            DispatcherTimer.RunOnce(() =>
            {
                if (_activeRoute == route && _pluginManager.GetMenuSchema(pluginId, menuId) is null) RenderPluginPage(pluginId, menuId);
            }, PluginUiTimeout - elapsed + TimeSpan.FromMilliseconds(100));
            return panel;
        }

        string reason = running is not null ? Tr("插件长时间没有响应", "The plugin isn't responding") : _pluginManager.GetLastFailure(pluginId) ?? Tr("插件未运行", "The plugin isn't running");
        panel.Children.Add(new TextBlock
        {
            Text = reason,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 520,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = RgbBrush(248, 113, 113)
        });
        var restart = new Button { Content = Tr("重新启动", "Restart"), Tag = PluginRestartButtonTag, HorizontalAlignment = HorizontalAlignment.Center };
        restart.Click += async (_, _) =>
        {
            restart.IsEnabled = false;
            await RestartPluginFromUiAsync(pluginId, menuId);
        };
        panel.Children.Add(restart);
        return panel;
    }

    #endregion
}
