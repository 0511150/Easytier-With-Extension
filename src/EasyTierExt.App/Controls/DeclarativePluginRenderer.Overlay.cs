using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Text.Json;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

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

    /// <summary><c>layout: "split"</c> 浮层的最大宽度。</summary>
    internal const double OverlaySplitMaxWidth = 980;

    private readonly Dictionary<string, Control> _anchors = new(StringComparer.Ordinal);

    /// <summary>当前页面的浮层（键为分组 id），供测试检查。</summary>
    internal Dictionary<string, Popup> Overlays { get; } = new(StringComparer.Ordinal);

    /// <summary>浮层底部按钮行的 Tag：固定在浮层底部，不随内容滚动。</summary>
    internal const string OverlayButtonRowTag = "overlay-button-row";

    /// <summary>浮层内容滚动区的 Tag（测试用）。</summary>
    internal const string OverlayScrollTag = "overlay-scroll";

    /// <summary>表单类浮层右上角关闭按钮的 Tag（测试用）。</summary>
    internal const string OverlayCloseButtonTag = "overlay-close";

    /// <summary>
    /// 浮层是否包含用户输入或文件选择控件（如添加服务器、分享文件）：
    /// 这类浮层关闭轻触消失（IsLightDismissEnabled = false），避免点“选择文件”弹出系统对话框、
    /// 切到其他窗口复制内容或误触浮层外部时导致表单意外关闭丢失。
    /// </summary>
    internal static bool IsFormOverlay(UiSection section) =>
        section.Items.Any(i => i.Type is "input" or "password" or "textarea" or "number" or "file_drop");

    /// <summary>滚动条占用的宽度：内容右侧留出，滚动条画在卡片的右内边距里。</summary>
    private const double OverlayScrollGutter = 14;

    /// <summary>为 true 时浮层关闭不回传 dismiss（重新渲染时关闭旧浮层）。</summary>
    private bool _closingOverlaysForRender;

    private void RegisterAnchor(string key, Control control)
    {
        if (!string.IsNullOrEmpty(key)) _anchors.TryAdd(key, control);
    }

    /// <summary>
    /// 浮层挂在这个面板上（主窗口的页面容器，Popup 不占布局空间）；设置后插件只增删 / 修改浮层分组时
    /// 可用 <see cref="TryUpdateOverlaysOnly"/> 原地更新浮层，不重建页面（避免闪烁）。未设置时浮层挂在页面根部。
    /// </summary>
    public Panel? OverlayHost { get; set; }

    /// <summary>上次渲染的页面（插件 / 菜单）与非浮层分组的 JSON。</summary>
    private string? _renderedPage;
    private string? _renderedBaseJson;
    private readonly Dictionary<string, string> _overlayJson = new(StringComparer.Ordinal);
    private string _renderedPluginId = string.Empty;
    private string _renderedMenuId = string.Empty;
    private Control? _renderedPageContent;

    private void BeginOverlays()
    {
        _anchors.Clear();
        CloseOverlaysSilently();
        _overlayJson.Clear();
    }

    /// <summary>关闭当前所有浮层，不回传 dismiss（页面被替换或重新渲染时）。</summary>
    public void CloseOverlaysSilently()
    {
        _closingOverlaysForRender = true;
        try
        {
            foreach (var popup in Overlays.Values)
            {
                popup.IsOpen = false;
                (popup.Parent as Panel)?.Children.Remove(popup);
            }
        }
        finally
        {
            _closingOverlaysForRender = false;
        }
        Overlays.Clear();
    }

    /// <summary>记下本次渲染的页面，供 <see cref="TryUpdateOverlaysOnly"/> 比较。</summary>
    private void RememberRenderedPage(string pluginId, string menuId, UiPageSchema schema, Control pageContent)
    {
        _renderedPluginId = pluginId;
        _renderedMenuId = menuId;
        _renderedPage = pluginId + "\n" + menuId;
        _renderedBaseJson = BaseJson(schema);
        _renderedValues = BaseValues(schema);
        _renderedPageContent = pageContent;
        foreach (var s in schema.Sections.Where(IsOverlaySection)) _overlayJson[s.Id] = JsonSerializer.Serialize(s);
    }

    private static bool IsOverlaySection(UiSection s) => s.Overlay is not null && s.Items.All(i => i.Type != "viewport");

    /// <summary>非浮层分组的结构 JSON（不含控件的 <c>value</c>：值变化用 <see cref="ApplyValues"/> 原地更新）。</summary>
    private static string BaseJson(UiPageSchema schema)
    {
        static void StripItemValues(System.Text.Json.Nodes.JsonArray? items)
        {
            if (items is null) return;
            foreach (var item in items.OfType<System.Text.Json.Nodes.JsonObject>())
            {
                item.Remove("value");
                if (item["items"] is System.Text.Json.Nodes.JsonArray nested) StripItemValues(nested);
            }
        }
        var node = JsonSerializer.SerializeToNode(schema.Sections.Where(s => !IsOverlaySection(s)).ToList())!.AsArray();
        foreach (var section in node.OfType<System.Text.Json.Nodes.JsonObject>())
        {
            StripItemValues(section["items"] as System.Text.Json.Nodes.JsonArray);
            StripItemValues(section["header_items"] as System.Text.Json.Nodes.JsonArray);
        }
        var action = JsonSerializer.SerializeToNode(schema.NetworkAction)?.AsObject();
        action?.Remove("value");
        string baseJson = node.ToJsonString() + action?.ToJsonString();
        return schema.FileDrop is null ? baseJson : baseJson + "\n" + JsonSerializer.Serialize(schema.FileDrop);
    }

    /// <summary>非浮层控件的初始值（key → JSON），用于原地更新时找出变化的值。</summary>
    private static Dictionary<string, string> BaseValues(UiPageSchema schema)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        void Collect(IEnumerable<UiItem> items)
        {
            foreach (var i in items)
            {
                if (i.Value is { } v && !string.IsNullOrEmpty(i.Key)) values[i.Key] = v.GetRawText();
                if (i.Items is { Count: > 0 }) Collect(i.Items);
            }
        }
        if (schema.NetworkAction is { Value: { } value } action)
            values[action.Key] = value.GetRawText();
        foreach (var s in schema.Sections.Where(s => !IsOverlaySection(s)))
        {
            Collect(s.Items);
            if (s.HeaderItems is { Count: > 0 }) Collect(s.HeaderItems);
        }
        return values;
    }

    private Dictionary<string, string> _renderedValues = new(StringComparer.Ordinal);

    /// <summary>
    /// 同一页面的新 Schema 只有浮层分组不同（打开 / 关闭 / 修改面板）时原地增删浮层，页面其余部分不动，返回 true；
    /// 否则返回 false（调用方整页重建）。
    /// </summary>
    public bool TryUpdateOverlaysOnly(string pluginId, string menuId, UiPageSchema schema, Dictionary<string, JsonElement>? cachedValues)
    {
        if (OverlayHost is null || _renderedPageContent is null || _renderedPage != pluginId + "\n" + menuId) return false;
        if (BaseJson(schema) != _renderedBaseJson) return false;

        // 结构相同、只有控件的值不同：原地更新这些值（缓存的最新值优先，与整页重建时一致）
        var newValues = BaseValues(schema);
        var changedValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, json) in newValues)
        {
            if (_renderedValues.TryGetValue(key, out var old) && old == json) continue;
            if (cachedValues is not null && cachedValues.ContainsKey(key)) continue;
            changedValues[key] = JsonDocument.Parse(json).RootElement.Clone();
        }
        _renderedValues = newValues;
        if (changedValues.Count > 0) ApplyValues(changedValues);

        var next = schema.Sections.Where(IsOverlaySection).ToList();
        var nextIds = next.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        _closingOverlaysForRender = true;
        try
        {
            foreach (var id in Overlays.Keys.ToList())
            {
                bool changed = !nextIds.Contains(id) ||
                               JsonSerializer.Serialize(next.First(s => s.Id == id)) != _overlayJson.GetValueOrDefault(id);
                if (!changed) continue;
                var popup = Overlays[id];
                popup.IsOpen = false;
                OverlayHost.Children.Remove(popup);
                Overlays.Remove(id);
                _overlayJson.Remove(id);
            }
        }
        finally
        {
            _closingOverlaysForRender = false;
        }

        var previous = _renderValues;
        _renderValues = cachedValues;
        try
        {
            foreach (var section in next.Where(s => !Overlays.ContainsKey(s.Id)))
            {
                var card = CreateOverlaySectionCard(pluginId, menuId, section, cachedValues);
                var popup = CreateOverlay(pluginId, menuId, section, card, OverlayHost, _renderedPageContent);
                OverlayHost.Children.Add(popup);
                Overlays[section.Id] = popup;
                _overlayJson[section.Id] = JsonSerializer.Serialize(section);
                popup.IsOpen = true;
            }
        }
        finally
        {
            _renderValues = previous;
        }
        return true;
    }

    /// <summary>
    /// 把浮层挂到 <see cref="OverlayHost"/> 或页面根部（Popup 本身不占布局空间），页面显示后打开。
    /// 挂在页面根部且没有浮层时原样返回页面。
    /// </summary>
    private Control AttachOverlays(string pluginId, string menuId, Control page, Control pageContent, List<(UiSection Section, Border Card)> overlays)
    {
        if (OverlayHost is { } host)
        {
            foreach (var (section, card) in overlays)
            {
                var popup = CreateOverlay(pluginId, menuId, section, card, host, pageContent);
                host.Children.Add(popup);
                Overlays[section.Id] = popup;
            }
            if (overlays.Count > 0)
            {
                var popups = Overlays.Values.ToList();
                page.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
                {
                    foreach (var popup in popups)
                    {
                        if (popup.Tag is not "closed" && popup.Parent is not null) popup.IsOpen = true;
                    }
                }, DispatcherPriority.Loaded);
            }
            return page;
        }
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
        PageFileDrop = null;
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

    /// <summary>左右分栏的浮层（如选源 + 设置）。</summary>
    private static bool IsSplitOverlay(UiSection section) =>
        section.Overlay is not null && string.Equals(section.Layout, "split", StringComparison.OrdinalIgnoreCase) && section.Items.All(i => i.Type != "viewport");

    /// <summary>
    /// 浮层卡片。左右分栏的浮层按“填充”布局：卡片不超过最大高度，左栏最后一个控件（如选源缩略图）在栏内滚动，
    /// 右栏（设置）不随之滚动；内容不高时卡片按内容收缩。其他浮层整体滚动。
    /// </summary>
    private Border CreateOverlaySectionCard(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues) =>
        IsSplitOverlay(section)
            ? CreateFillSectionCard(pluginId, menuId, section, cachedValues)
            : CreateSectionCard(pluginId, menuId, section, cachedValues, out _);

    /// <summary>强制确认型窗口内模态浮层：带半透明遮罩拦截底层点击，禁止轻触或 Esc 关闭，底部按钮居中，必须点确认才关闭。</summary>
    internal static bool IsModalOverlay(UiSection section) =>
        section.Overlay is not null && string.Equals(section.Layout, "modal", StringComparison.OrdinalIgnoreCase);

    private Popup CreateOverlay(string pluginId, string menuId, UiSection section, Border card, Control root, Control pageContent)
    {
        bool isModal = IsModalOverlay(section);
        bool isForm = !isModal && IsFormOverlay(section);
        Popup? popup = null;
        // 卡片换成浮层样式：更明显的边框、圆角与投影，内容过高时滚动
        StyleOverlayCard(card);
        if (IsSplitOverlay(section) && card.Child is Grid fillGrid)
        {
            // 分栏浮层：两栏各自滚动（见 CreateOverlaySectionCard），卡片整体不滚动
            foreach (var split in fillGrid.Children.OfType<ResponsiveSplit>()) split.ShrinkToContent = true;
        }
        else
        {
            var content = card.Child;
            card.Child = null; // 先从卡片上取下，再放进滚动区
            // 标题与底部按钮行固定，中间内容滚动（3.0.2 起；之前整体滚动，按钮会滚出视野）
            Control? header = null, footer = null;
            if (content is StackPanel stack && stack.Children.Count > 1)
            {
                if (Equals(stack.Children[^1].Tag, OverlayButtonRowTag))
                {
                    footer = stack.Children[^1];
                    stack.Children.RemoveAt(stack.Children.Count - 1);
                }
                if ((HasRichTitle(section) || !string.IsNullOrWhiteSpace(section.Title)) && stack.Children.Count > 1)
                {
                    header = stack.Children[0];
                    stack.Children.RemoveAt(0);
                }
            }
            if (isForm)
            {
                var closeBtn = new Button
                {
                    Tag = OverlayCloseButtonTag,
                    Content = UiIcons.Create(UiIconNames.Close, 14, Brush(TextSecondary)),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(6),
                    MinWidth = 28,
                    MinHeight = 28,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                ToolTip.SetTip(closeBtn, Tr("关闭", "Close"));
                closeBtn.Click += (_, _) => { if (popup is not null) popup.IsOpen = false; };
                if (header is not null)
                {
                    var headerBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    header.VerticalAlignment = VerticalAlignment.Center;
                    headerBar.Children.Add(header);
                    Grid.SetColumn(closeBtn, 1);
                    headerBar.Children.Add(closeBtn);
                    header = headerBar;
                }
                else
                {
                    header = closeBtn;
                }
            }
            // 滚动条画在卡片右侧内边距里，不压住靠右的输入框与按钮
            var scroller = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 0, -OverlayScrollGutter, 0),
                Content = new Border { Padding = new Thickness(0, 0, OverlayScrollGutter, 0), Child = content },
                Tag = OverlayScrollTag
            };
            var dock = new DockPanel { LastChildFill = true };
            if (header is not null)
            {
                header.Margin = new Thickness(header.Margin.Left, header.Margin.Top, header.Margin.Right, 12);
                DockPanel.SetDock(header, Dock.Top);
                dock.Children.Add(header);
            }
            if (footer is not null)
            {
                footer.Margin = new Thickness(0, 14, 0, 0);
                if (isModal) footer.HorizontalAlignment = HorizontalAlignment.Center;
                DockPanel.SetDock(footer, Dock.Bottom);
                dock.Children.Add(footer);
            }
            dock.Children.Add(scroller);
            card.Child = dock;
        }
        card.Focusable = true;

        bool anchored = !isModal && !string.IsNullOrEmpty(section.Overlay) && _anchors.TryGetValue(section.Overlay, out _);
        Control popupChild;
        Grid? modalBackdrop = null;
        if (isModal)
        {
            card.HorizontalAlignment = HorizontalAlignment.Center;
            card.VerticalAlignment = VerticalAlignment.Center;
            modalBackdrop = new Grid
            {
                Background = Brush(Color.FromArgb(145, 0, 0, 0)),
                Children = { card }
            };
            popupChild = modalBackdrop;
        }
        else
        {
            popupChild = new Border { Padding = new Thickness(12, 4, 12, 20), Child = card };
        }
        popup = new Popup
        {
            // 画在主窗口内（不是独立的置顶小窗口），不会盖住其他程序
            ShouldUseOverlayLayer = true,
            Child = popupChild,
            // 模态/表单类浮层禁用轻触关闭
            IsLightDismissEnabled = !isForm && !isModal,
            // 点浮层外只关闭浮层，不同时点到下面的控件（如再次点打开它的按钮）
            OverlayDismissEventPassThrough = false,
            Placement = anchored ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.Center,
            PlacementTarget = anchored ? _anchors[section.Overlay!] : (isModal ? (TopLevel.GetTopLevel(root) as Control ?? root) : root),
            HorizontalOffset = anchored ? 12 : 0,
            Tag = section.Id
        };

        void Size()
        {
            var topLevel = TopLevel.GetTopLevel(root);
            double pageWidth = pageContent.Bounds.Width > 0 ? pageContent.Bounds.Width : root.Bounds.Width;
            double max = string.Equals(section.Layout, "split", StringComparison.OrdinalIgnoreCase)
                ? OverlaySplitMaxWidth
                : isModal ? 420 : OverlayMaxWidth;
            card.Width = Math.Max(280, Math.Min(max, pageWidth - 24));
            double height = topLevel?.ClientSize.Height ?? 800;
            card.MaxHeight = Math.Max(240, height * (max > OverlayMaxWidth ? 0.85 : 0.7));
            if (modalBackdrop is not null && topLevel is not null)
            {
                modalBackdrop.Width = Math.Max(320, topLevel.ClientSize.Width);
                modalBackdrop.Height = Math.Max(240, topLevel.ClientSize.Height);
            }
        }

        popup.Opened += (_, _) =>
        {
            Size();
            card.Focus();
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || isModal) return;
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
