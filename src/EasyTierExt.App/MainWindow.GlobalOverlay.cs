using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App;

/// <summary>
/// 全局浮层（<see cref="UiSection.Global"/>）：插件页面里标记为 global 的浮层分组（如对端请求连接的同意 / 拒绝），
/// 用户不在该插件页面时也弹出（位置与顶栏通知相同，从顶栏向下展开），不跳转、不推动页面内容；在该插件页面时由页面自己的浮层显示，这里跳过。
/// 多个插件同时有全局浮层时竖排在同一弹层里。点浮层外不关闭，只能用分组内按钮处理（插件随后不再提交该分组即消失）。
/// </summary>
public sealed partial class MainWindow
{
    private readonly Dictionary<(string PluginId, string MenuId), List<UiSection>> _globalSections = [];
    private readonly Dictionary<(string PluginId, string MenuId), DeclarativePluginRenderer> _globalRenderers = [];
    private Popup? _globalPopup;
    private StackPanel? _globalStack;

    /// <summary>全局浮层弹层（测试用）。</summary>
    internal Popup? GlobalOverlayPopup => _globalPopup;

    /// <summary>插件提交新页面后更新它的全局浮层分组（界面线程）。</summary>
    private void UpdateGlobalSections(string pluginId, string menuId, UiPageSchema schema)
    {
        var global = schema.Sections.Where(s => s.Global && s.Overlay is not null).ToList();
        bool had = _globalSections.Remove((pluginId, menuId));
        if (global.Count > 0) _globalSections[(pluginId, menuId)] = global;
        else if (!had) return;
        RefreshGlobalOverlay();
    }

    /// <summary>插件停止：收起它的全局浮层（界面线程）。</summary>
    private void RemoveGlobalSections(string pluginId)
    {
        var keys = _globalSections.Keys.Where(k => k.PluginId == pluginId).ToList();
        if (keys.Count == 0) return;
        foreach (var key in keys) _globalSections.Remove(key);
        RefreshGlobalOverlay();
    }

    /// <summary>值更新同步到全局浮层（倒计时文字等）。</summary>
    private void ApplyGlobalValues(string pluginId, string menuId, Dictionary<string, JsonElement> values)
    {
        if (_globalRenderers.TryGetValue((pluginId, menuId), out var renderer)) renderer.ApplyValues(values);
    }

    /// <summary>按当前页面与各插件的全局分组重建弹层（切换页面后也调用）。</summary>
    private void RefreshGlobalOverlay()
    {
        _globalRenderers.Clear();
        var shown = _globalSections.Where(kv => _activeRoute != $"plugin:{kv.Key.PluginId}:{kv.Key.MenuId}").ToList();
        if (shown.Count == 0)
        {
            if (_globalPopup is not null)
            {
                _globalPopup.IsOpen = false;
                _globalStack!.Children.Clear();
            }
            return;
        }

        EnsureGlobalPopup();
        _globalStack!.Children.Clear();
        foreach (var ((pluginId, menuId), sections) in shown)
        {
            var renderer = new DeclarativePluginRenderer(
                (pid, _, action) => _pluginManager.SendUiActionAsync(pid, action),
                _viewportController);
            _globalStack.Children.Add(renderer.RenderGlobalCards(pluginId, menuId, sections, _pluginManager.GetMenuValues(pluginId, menuId)));
            _globalRenderers[(pluginId, menuId)] = renderer;
        }
        double height = ClientSize.Height > 0 ? ClientSize.Height : 800;
        ((ScrollViewer)((Border)_globalPopup!.Child!).Child!).MaxHeight = Math.Max(240, height * 0.75);
        _globalPopup!.IsOpen = true;
    }

    private void EnsureGlobalPopup()
    {
        if (_globalPopup is not null) return;
        _globalStack = new StackPanel { Spacing = 10 };
        _globalPopup = new Popup
        {
            // 画在主窗口内（不是独立的置顶小窗口），不会盖住其他程序
            ShouldUseOverlayLayer = true,
            Child = new Border
            {
                Padding = new Thickness(0, 0, 12, 12),
                Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = _globalStack
                }
            },
            IsLightDismissEnabled = false,
            // 与顶栏通知同一个位置：像手机通知一样从顶栏向下展开
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.TopLeft,
            PlacementGravity = Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.BottomRight,
            PlacementTarget = NotificationAnchor
        };
        RootGrid.Children.Add(_globalPopup);
    }
}
