using EasyTierExt.Contracts.Ipc;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Plugins;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 插件页面分离到独立窗口（侧栏右键“在新窗口中打开”）：每个插件菜单最多一个窗口，键为路由 <c>plugin:{id}:{menu}</c>。
/// 分离后点侧栏该项会切到它的窗口；插件的界面更新、值更新与通知都发到该窗口；关闭窗口即收回到主窗口。
/// </summary>
public sealed partial class MainWindow
{
    private readonly Dictionary<string, PluginPageWindow> _pluginWindows = new(StringComparer.Ordinal);

    /// <summary>
    /// Windows：去掉系统标题栏，顶栏与侧栏标题区可拖动，顶栏最右侧只有“最小化”（主窗口不提供最大化与关闭，从托盘退出；
    /// “在新窗口中打开”的插件窗口才有最小化 / 最大化 / 关闭三个按钮）。
    /// </summary>
    private void InitializeWindowChrome()
    {
        Controls.WindowChrome.ArrangeTitleTools(TopBarGrid, PluginTitleSlot, NotificationLayer);
        if (!Controls.WindowChrome.Enabled) return;
        Controls.WindowChrome.Apply(this, RootGrid);
        Controls.WindowChrome.MakeDragRegion(this, TopBar, maximize: false);
        Controls.WindowChrome.MakeDragRegion(this, SidebarHeader, maximize: false);
        var caption = Controls.WindowChrome.CreateCaptionButtons(this, minimizeOnly: true);
        Grid.SetColumn(caption, 3);
        TopBarGrid.Children.Add(caption);
        // 通知不盖住窗口按钮
        TopNotification.Margin = new Avalonia.Thickness(12, 0, 8, 0);
    }

    /// <summary>已分离的插件页面窗口（测试用）。</summary>
    internal IReadOnlyDictionary<string, PluginPageWindow> PluginWindows => _pluginWindows;

    private static string PluginRoute(string pluginId, string menuId) => $"plugin:{pluginId}:{menuId}";

    private string PluginPageTitle(string pluginId, string menuId)
    {
        var plugin = _pluginManager.GetInstalledPlugins().FirstOrDefault(p => p.Manifest.Id == pluginId);
        var menu = plugin?.Manifest.Menus.FirstOrDefault(m => m.Id == menuId);
        return plugin is not null && menu is not null ? PluginMenuTitles.Display(plugin.Manifest, menu) : menuId;
    }

    /// <summary>
    /// 在新窗口中打开插件页面；已分离时激活它的窗口。主窗口正在显示该页面时先切回“网络概览”，
    /// 画面（viewport）随页面移到新窗口。
    /// </summary>
    internal PluginPageWindow OpenPluginWindow(string pluginId, string menuId)
    {
        Dispatcher.UIThread.VerifyAccess();
        var route = PluginRoute(pluginId, menuId);
        if (_pluginWindows.TryGetValue(route, out var existing))
        {
            ActivatePluginWindow(existing);
            return existing;
        }

        _viewportController.SetPageDetached(pluginId, menuId, true);
        if (_activeRoute == route)
        {
            _activePluginRenderer?.CloseOverlaysSilently();
            NavigateTo("core:overview");
        }

        var window = new PluginPageWindow(pluginId, menuId, PluginPageTitle(pluginId, menuId),
            (pid, action) => _pluginManager.SendUiActionAsync(pid, action), _viewportController);
        window.NetworkButton.SetOnlineCount(_onlineNetworkCount);
        _pluginWindows[route] = window;
        window.Closed += (_, _) =>
        {
            if (_pluginWindows.TryGetValue(route, out var current) && ReferenceEquals(current, window))
            {
                _pluginWindows.Remove(route);
            }
        };
        window.Show();
        window.ShowSchema(_pluginManager.GetMenuSchema(pluginId, menuId), _pluginManager.GetMenuValues(pluginId, menuId));
        // 与切换页面一样：插件推送最新列表
        _ = _pluginManager.SendPageOpenedAsync(pluginId, menuId);
        return window;
    }

    /// <summary>收回到主窗口：关闭独立窗口并在主窗口显示该页面。</summary>
    internal void DockPluginWindow(string pluginId, string menuId)
    {
        var route = PluginRoute(pluginId, menuId);
        if (_pluginWindows.Remove(route, out var window))
        {
            window.Close();
        }
        NavigateTo(route);
        Activate();
    }

    private static void ActivatePluginWindow(Window window)
    {
        try
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }
            window.Activate();
        }
        catch
        {
        }
    }

    /// <summary>已分离页面的提示（侧栏点击时，主窗口顶栏通知）。</summary>
    internal static string DetachedPageNotice => Tr("此插件当前已在新窗口打开", "This plugin is open in a separate window");

    /// <summary>
    /// 侧栏点击已分离的页面：不抢到前台打开它的窗口，只在主窗口顶栏提示，主窗口页面不变（要收回可右键“收回到主窗口”）。返回是否已处理。
    /// </summary>
    private bool TryHandleDetached(string route)
    {
        if (!_pluginWindows.ContainsKey(route))
        {
            return false;
        }
        ShowNotification(DetachedPageNotice, UiNotifySeverities.Info);
        return true;
    }

    private void UpdateDetachedSchema(string pluginId, string menuId, UiPageSchema schema)
    {
        if (_pluginWindows.TryGetValue(PluginRoute(pluginId, menuId), out var window))
        {
            window.ShowSchema(schema, _pluginManager.GetMenuValues(pluginId, menuId));
        }
    }

    private void ApplyDetachedValues(string pluginId, string menuId, Dictionary<string, JsonElement> values)
    {
        if (_pluginWindows.TryGetValue(PluginRoute(pluginId, menuId), out var window))
        {
            window.ApplyValues(values);
        }
    }

    /// <summary>插件的通知：页面已分离时显示在它的窗口顶栏，返回是否已显示。</summary>
    private bool TryShowDetachedNotification(string pluginId, string pluginName, string text, string severity, int durationMs)
    {
        var window = _pluginWindows.Values.FirstOrDefault(w => w.PluginId == pluginId);
        if (window is null)
        {
            return false;
        }
        window.Notification.Show("plugin:" + pluginId, pluginName, text, severity, TimeSpan.FromMilliseconds(durationMs));
        return true;
    }

    /// <summary>侧栏重建后：已不存在的菜单（插件停用 / 卸载）关闭其窗口，其余更新标题。</summary>
    private void SyncPluginWindows(IReadOnlyDictionary<string, string> titlesByKey)
    {
        foreach (var (route, window) in _pluginWindows.ToList())
        {
            var key = route["plugin:".Length..];
            if (titlesByKey.TryGetValue(key, out var title))
            {
                window.UpdateTitle(title);
            }
            else
            {
                window.Close();
            }
        }
    }

    /// <summary>插件停止或崩溃退出时关闭其全部独立页面窗口（不通知插件）。</summary>
    private void ClosePluginWindowsForPlugin(string pluginId)
    {
        foreach (var (route, window) in _pluginWindows.ToList())
        {
            if (!string.Equals(window.PluginId, pluginId, StringComparison.Ordinal))
            {
                continue;
            }
            _pluginWindows.Remove(route);
            try
            {
                window.Close();
            }
            catch
            {
            }
        }
    }

    /// <summary>退出时关闭全部插件窗口（画面槽位先挂回主窗口）。</summary>
    private void CloseAllPluginWindows()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(CloseAllPluginWindows);
            return;
        }
        foreach (var window in _pluginWindows.Values.ToList())
        {
            try
            {
                window.Close();
            }
            catch
            {
            }
        }
        _pluginWindows.Clear();
    }

    /// <summary>侧栏插件项右键菜单的第一项：在新窗口中打开 / 收回到主窗口（打开菜单时按当前状态更新）。</summary>
    private MenuItem BuildDetachMenuItem(string key)
    {
        var parts = key.Split(':', 2);
        var item = new MenuItem { Header = Tr("在新窗口中打开", "Open in new window") };
        if (parts.Length != 2)
        {
            item.IsEnabled = false;
            return item;
        }
        item.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_pluginWindows.ContainsKey("plugin:" + key))
            {
                DockPluginWindow(parts[0], parts[1]);
            }
            else
            {
                OpenPluginWindow(parts[0], parts[1]);
            }
        });
        return item;
    }

    private void RefreshDetachMenuItem(MenuItem item, string key) =>
        item.Header = _pluginWindows.ContainsKey("plugin:" + key) ? Tr("收回到主窗口", "Move back to main window") : Tr("在新窗口中打开", "Open in new window");
}
