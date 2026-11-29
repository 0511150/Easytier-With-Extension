using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, Border> _navButtons = new(StringComparer.Ordinal);
    private DeclarativePluginRenderer? _activePluginRenderer;

    #region Sidebar Navigation

    private void BuildStaticMenus()
    {
        AddNavButton(CoreMenuPanel, "core:overview", "网络概览");
        AddNavButton(CoreMenuPanel, "core:quick", "网络配置");
        AddNavButton(MarketMenuPanel, "market:main", "插件中心");
    }

    private void RebuildPluginMenus()
    {
        while (PluginMenuPanel.Children.Count > 1)
        {
            PluginMenuPanel.Children.RemoveAt(1);
        }
        foreach (var key in _navButtons.Keys.Where(k => k.StartsWith("plugin:", StringComparison.Ordinal)).ToList())
        {
            _navButtons.Remove(key);
        }

        foreach (var (pluginId, menu) in _pluginManager.GetActivePluginMenus())
        {
            AddNavButton(PluginMenuPanel, $"plugin:{pluginId}:{menu.Id}", menu.Title);
        }
        HighlightActiveNav();
    }

    private void AddNavButton(StackPanel parent, string route, string title)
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
        _activeRoute = route;
        HighlightActiveNav();
        RenderActiveRoute();

        var parts = route.Split(':', 3);
        if (parts.Length == 3 && parts[0] == "plugin")
        {
            _ = _pluginManager.SendPageOpenedAsync(parts[1], parts[2]);
        }
    }

    private void UpdateStatusPill(List<HostNetworkStatus> networks)
    {
        int online = networks.Count(n => n.Running);
        StatusPillText.Text = $"在线网络: {online}";
        StatusDot.Fill = online > 0 ? RgbBrush(34, 197, 94) : RgbBrush(107, 114, 128);
    }

    #endregion

    #region Page Rendering

    private void RenderActiveRoute()
    {
        _logTextBox = null;
        _activePluginRenderer = null;

        if (_activeRoute != "core:overview")
        {
            _overviewScrollViewer = null;
            _overviewCoreInfoText = null;
            _overviewPeerRowsPanel = null;
            _overviewToggles.Clear();
        }
        if (_activeRoute != "core:quick")
        {
            _runOnStartupSwitch = null;
            _globalSettingsHost = null;
        }

        if (!_activeRoute.StartsWith("plugin:", StringComparison.Ordinal))
        {
            _viewportController.HideAll();
        }

        try
        {
            if (_activeRoute == "core:overview")
            {
                PageTitleText.Text = "网络概览";
                RenderOverviewPage();
            }
            else if (_activeRoute == "core:quick")
            {
                PageTitleText.Text = "网络配置";
                RenderNetworkConfigPage();
            }
            else if (_activeRoute == "market:main")
            {
                PageTitleText.Text = "插件中心";
                RenderMarketplacePage();
            }
            else if (_activeRoute.StartsWith("plugin:", StringComparison.Ordinal))
            {
                var parts = _activeRoute.Split(':', 3);
                if (parts.Length == 3)
                {
                    var plugin = _pluginManager.GetInstalledPlugins().FirstOrDefault(p => p.Manifest.Id == parts[1]);
                    var menuTitle = plugin?.Manifest.Menus.FirstOrDefault(m => m.Id == parts[2])?.Title ?? parts[2];
                    PageTitleText.Text = menuTitle;
                    RenderPluginPage(parts[1], parts[2]);
                }
            }
        }
        catch (Exception ex)
        {
            _viewportController.HideAll();
            ContentHost.Children.Clear();
            ContentHost.Children.Add(new TextBlock
            {
                Text = $"页面渲染异常: {ex.Message}",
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
            _viewportController.HideAll();
            ContentHost.Children.Clear();
            ContentHost.Children.Add(new TextBlock
            {
                Text = "正在等待插件初始化界面...",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = RgbBrush(156, 163, 175)
            });
            return;
        }

        var renderer = new DeclarativePluginRenderer(
            (pid, _, action) => _pluginManager.SendUiActionAsync(pid, action),
            _viewportController);
        _activePluginRenderer = renderer;

        var element = renderer.Render(pluginId, menuId, schema, _pluginManager.GetMenuValues(pluginId, menuId));
        ContentHost.Children.Clear();
        ContentHost.Children.Add(element);
    }

    #endregion
}
