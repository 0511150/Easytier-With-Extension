using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Text.Json;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 浮层分组（主程序 <c>ui_features</c> 含 <c>overlay</c>，分组设置 <see cref="UiSection.Overlay"/>）：
/// 分组不放进页面，而是弹出为一层覆盖在页面上方的卡片（锚点控件下方右对齐，没有锚点时居中），不推动其他内容。
/// 点击浮层外或按 Esc 关闭并回传 <c>{ key: 分组 id, action: "dismiss" }</c>；重新渲染页面时旧浮层静默关闭。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    /// <summary>浮层卡片的最大宽度。</summary>
    internal const double OverlayMaxWidth = 640;

    private readonly Dictionary<string, Control> _anchors = new(StringComparer.Ordinal);

    /// <summary>当前页面的浮层（键为分组 id），供测试检查。</summary>
    internal Dictionary<string, Popup> Overlays { get; } = new(StringComparer.Ordinal);

    /// <summary>为 true 时浮层关闭不回传 dismiss（重新渲染时关闭旧浮层）。</summary>
    private bool _closingOverlaysForRender;

    private void RegisterAnchor(string key, Control control)
    {
        if (!string.IsNullOrEmpty(key)) _anchors.TryAdd(key, control);
    }

    private void BeginOverlays()
    {
        _anchors.Clear();
        _closingOverlaysForRender = true;
        try
        {
            foreach (var popup in Overlays.Values) popup.IsOpen = false;
        }
        finally
        {
            _closingOverlaysForRender = false;
        }
        Overlays.Clear();
    }

    /// <summary>把浮层挂到页面根部（Popup 本身不占布局空间），页面显示后打开。没有浮层时原样返回页面。</summary>
    private Control AttachOverlays(string pluginId, string menuId, Control page, Control pageContent, List<(UiSection Section, Border Card)> overlays)
    {
        if (overlays.Count == 0) return page;
        var root = new Grid();
        root.Children.Add(page);
        foreach (var (section, card) in overlays)
        {
            var popup = CreateOverlay(pluginId, menuId, section, card, root, pageContent);
            root.Children.Add(popup);
            Overlays[section.Id] = popup;
        }
        root.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            foreach (var popup in root.Children.OfType<Popup>())
            {
                if (popup.Tag is not "closed") popup.IsOpen = true;
            }
        }, DispatcherPriority.Loaded);
        return root;
    }

    /// <summary>
    /// 全局浮层（<see cref="UiSection.Global"/>）：只渲染这些分组的卡片（浮层样式，竖排），由主窗口放进覆盖在任意页面上的弹层。
    /// 值更新照常通过 <see cref="ApplyValues"/>，按钮照常回传给插件。
    /// </summary>
    public Control RenderGlobalCards(string pluginId, string menuId, IReadOnlyList<UiSection> sections, Dictionary<string, JsonElement>? cachedValues)
    {
        _updaters.Clear();
        DropZones.Clear();
        BeginRender(cachedValues);
        BeginOverlays();
        var stack = new StackPanel { Spacing = 12 };
        foreach (var section in sections)
        {
            var card = CreateSectionCard(pluginId, menuId, section, cachedValues, out _);
            StyleOverlayCard(card);
            card.Width = OverlayMaxWidth - 120;
            stack.Children.Add(card);
        }
        return stack;
    }

    private void StyleOverlayCard(Border card)
    {
        card.CornerRadius = new CornerRadius(12);
        card.BorderBrush = Brush(ControlBorder);
        card.BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 32, Color = Color.FromArgb(150, 0, 0, 0) });
    }

    private Popup CreateOverlay(string pluginId, string menuId, UiSection section, Border card, Control root, Control pageContent)
    {
        // 卡片换成浮层样式：更明显的边框、圆角与投影，内容过高时滚动
        StyleOverlayCard(card);
        var content = card.Child;
        card.Child = null; // 先从卡片上取下，再放进滚动区
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = content
        };
        card.Child = scroller;
        card.Focusable = true;

        bool anchored = !string.IsNullOrEmpty(section.Overlay) && _anchors.TryGetValue(section.Overlay, out _);
        var popup = new Popup
        {
            Child = new Border { Padding = new Thickness(12, 4, 12, 20), Child = card },
            IsLightDismissEnabled = true,
            // 点浮层外只关闭浮层，不同时点到下面的控件（如再次点打开它的按钮）
            OverlayDismissEventPassThrough = false,
            Placement = anchored ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.Center,
            PlacementTarget = anchored ? _anchors[section.Overlay!] : root,
            HorizontalOffset = anchored ? 12 : 0,
            Tag = section.Id
        };

        void Size()
        {
            double pageWidth = pageContent.Bounds.Width > 0 ? pageContent.Bounds.Width : root.Bounds.Width;
            card.Width = Math.Max(280, Math.Min(OverlayMaxWidth, pageWidth - 24));
            double height = TopLevel.GetTopLevel(root)?.ClientSize.Height ?? 800;
            card.MaxHeight = Math.Max(240, height * 0.7);
        }

        popup.Opened += (_, _) =>
        {
            Size();
            card.Focus();
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            popup.IsOpen = false;
        };
        popup.Closed += (_, _) =>
        {
            popup.Tag = "closed";
            if (_closingOverlaysForRender) return;
            _ = RaiseAsync(pluginId, menuId, section.Id, UiOverlay.DismissAction, null);
        };
        return popup;
    }
}
