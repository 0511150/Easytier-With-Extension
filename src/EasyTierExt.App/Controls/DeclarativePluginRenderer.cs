using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 把插件提交的声明式 Schema 渲染为 Avalonia 界面。所有控件都按可用宽度自适应：
/// 标签与控件放不下时自动上下排列，按钮组与卡片自动换行，表格过宽时横向滚动，任何窗口宽度下都不裁切内容。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private static readonly Color CardBackground = Color.FromArgb(255, 34, 34, 38);
    private static readonly Color CardBorder = Color.FromArgb(255, 46, 46, 53);
    private static readonly Color PaneBackground = Color.FromArgb(255, 26, 26, 30);
    private static readonly Color PaneBorder = Color.FromArgb(255, 42, 42, 50);
    private static readonly Color TextTitle = Color.FromArgb(255, 243, 244, 246);
    private static readonly Color TextNormal = Color.FromArgb(255, 229, 231, 235);
    private static readonly Color TextBody = Color.FromArgb(255, 209, 213, 219);
    private static readonly Color TextSecondary = Color.FromArgb(255, 156, 163, 175);
    private static readonly Color TextMuted = Color.FromArgb(255, 107, 114, 128);
    private static readonly Color Accent = Color.FromArgb(255, 59, 130, 246);
    private static readonly Color AccentBorder = Color.FromArgb(255, 96, 165, 250);
    private static readonly Color DangerColor = Color.FromArgb(255, 220, 38, 38);
    private static readonly Color ControlBackground = Color.FromArgb(255, 42, 42, 48);
    private static readonly Color ControlBorder = Color.FromArgb(255, 58, 58, 68);
    private static readonly Color SuccessColor = Color.FromArgb(255, 16, 185, 129);
    /// <summary>style: success 按钮底色（比 <see cref="SuccessColor"/> 深一些，白字更清楚）。</summary>
    internal static readonly Color SuccessButtonColor = Color.FromArgb(255, 5, 150, 105);
    private static readonly Color WarningColor = Color.FromArgb(255, 245, 158, 11);
    private static readonly Color ErrorColor = Color.FromArgb(255, 239, 68, 68);

    private readonly Func<string, string, EventUiActionParams, Task> _onUiAction;
    private readonly ViewportHostController _viewportController;
    private readonly Dictionary<string, Action<JsonElement>> _updaters = new(StringComparer.Ordinal);
    private bool _suppressEvents;

    internal Func<Size>? ViewerWindowInsets { get; init; }

    internal static bool IsViewerPage(UiPageSchema schema) => schema.Sections.Any(IsViewerSection);

    private static bool IsViewerSection(UiSection section) =>
        string.Equals(section.Layout, "viewer", StringComparison.OrdinalIgnoreCase)
        && section.Items.Any(item => item.Type == "viewport");

    public DeclarativePluginRenderer(
        Func<string, string, EventUiActionParams, Task> onUiAction,
        ViewportHostController viewportController)
    {
        _onUiAction = onUiAction;
        _viewportController = viewportController;
    }

    public Control Render(
        string pluginId,
        string menuId,
        UiPageSchema schema,
        Dictionary<string, JsonElement>? cachedValues)
    {
        _updaters.Clear();
        DropZones.Clear();
        TitleBarContent = null;
        TitleBarStatus = null;
        PageFileDrop = null;
        BeginRender(cachedValues);
        BeginOverlays();

        var rootGrid = new Grid { RowSpacing = IsViewerPage(schema) ? 0 : 12 };
        // 有 fill 分组时为 FillStackPanel（DeclarativePluginRenderer.Motion.cs）
        var normalStack = CreatePageStack(schema);
        bool hasViewport = false;
        Control? viewportSectionElement = null;
        var overlaySections = new List<(UiSection Section, Border Card)>();

        // 顶栏小标签与小控件（title_chips / title_controls）：主窗口放进顶栏，其他窗口显示在页面顶部
        BindNetworkAction(pluginId, menuId, schema.NetworkAction, cachedValues);
        var titleSections = schema.Sections.Where(IsTitleSection).ToList();
        if (titleSections.Count > 0)
        {
            var items = titleSections.SelectMany(section => section.Items).ToList();
            if (TitleBarSupported)
            {
                var status = items.Where(item => (item.Type == "chips" && !IsRightTitleChips(item)) || IsLeftTitleItem(item)).ToList();
                if (status.Count > 0)
                    TitleBarStatus = CreateTitleChips(pluginId, menuId, status, cachedValues, leadingSeparator: true);
                var tools = items.Where(item => IsRightTitleChips(item) || (!IsLeftTitleItem(item) && IsTitleControl(item))).ToList();
                if (tools.Count > 0)
                    TitleBarContent = CreateTitleChips(pluginId, menuId, tools, cachedValues, leadingSeparator: false);
            }
            else
            {
                normalStack.Children.Add(CreateTitleChips(pluginId, menuId, items, cachedValues, leadingSeparator: false));
            }
        }

        foreach (var section in schema.Sections)
        {
            if (IsTitleSection(section)) continue;
            if (section.Overlay is not null && section.Items.All(i => i.Type != "viewport"))
            {
                // 浮层分组（DeclarativePluginRenderer.Overlay.cs）：不占页面位置，页面建好后弹出
                overlaySections.Add((section, CreateOverlaySectionCard(pluginId, menuId, section, cachedValues)));
                continue;
            }
            bool fill = section.Fill && section.Items.All(i => i.Type != "viewport");
            bool containsViewport = false;
            var card = fill
                ? CreateFillSectionCard(pluginId, menuId, section, cachedValues)
                : CreateSectionCard(pluginId, menuId, section, cachedValues, out containsViewport);
            if (containsViewport)
            {
                hasViewport = true;
                viewportSectionElement = card;
            }
            else
            {
                var element = WrapSection(section, card);
                normalStack.Children.Add(element);
                if (fill) MarkFill(normalStack, element);
            }
        }

        RememberRenderedPage(pluginId, menuId, schema, normalStack);
        Control page;
        if (!hasViewport)
        {
            _viewportController.HideAll();
            page = CreatePageScroller(normalStack);
        }
        else
        {
            rootGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            rootGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));

            if (normalStack.Children.Count > 0)
            {
                Grid.SetRow(normalStack, 0);
                rootGrid.Children.Add(normalStack);
            }

            if (viewportSectionElement is not null)
            {
                Grid.SetRow(viewportSectionElement, 1);
                rootGrid.Children.Add(viewportSectionElement);
            }

            page = rootGrid;
        }

        page = AttachPageFileDrop(pluginId, menuId, schema.FileDrop, page);
        return AttachOverlays(pluginId, menuId, page, normalStack, overlaySections);
    }

    public void ApplyValues(Dictionary<string, JsonElement> values)
    {
        _suppressEvents = true;
        try
        {
            foreach (var (key, value) in values)
            {
                if (_updaters.TryGetValue(key, out var updater))
                {
                    updater(value);
                }
            }
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    // ---------------- 分组卡片 ----------------

    private Border CreateSectionCard(
        string pluginId,
        string menuId,
        UiSection section,
        Dictionary<string, JsonElement>? cachedValues,
        out bool containsViewport)
    {
        containsViewport = section.Items.Any(i => i.Type == "viewport");

        if (!containsViewport && string.Equals(section.Layout, "header", StringComparison.OrdinalIgnoreCase))
        {
            return CreatePageHeader(pluginId, menuId, section, cachedValues);
        }

        if (containsViewport && IsViewerSection(section))
        {
            return new Border { Child = CreateViewportSection(pluginId, menuId, section, cachedValues) };
        }

        if (IsBareNetworkConfig(section))
        {
            // 网络配置编辑器自己就是带标签的卡片（DeclarativePluginRenderer.NetworkConfig.cs）
            var only = section.Items[0];
            return new Border { Child = CreateItem(pluginId, menuId, only, ResolveValue(only, cachedValues)) };
        }

        bool flat = string.Equals(section.Layout, "flat", StringComparison.OrdinalIgnoreCase);
        var card = new Border
        {
            Background = flat ? Brushes.Transparent : Brush(CardBackground),
            BorderBrush = flat ? Brushes.Transparent : Brush(CardBorder),
            BorderThickness = flat ? default : new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = flat ? default : (section.Compact ? new Thickness(14, 10, 14, 10) : new Thickness(18, 16, 18, 16))
        };

        if (containsViewport)
        {
            card.Child = CreateViewportSection(pluginId, menuId, section, cachedValues);
            return card;
        }

        var stack = new StackPanel { Spacing = section.Compact ? 8 : 12 };
        if (HasRichTitle(section))
        {
            stack.Children.Add(CreateSectionTitle(pluginId, menuId, section, cachedValues));
        }
        else if (!string.IsNullOrWhiteSpace(section.Title))
        {
            stack.Children.Add(new TextBlock
            {
                Text = section.Title,
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle),
                Margin = new Thickness(0, 0, 0, 2),
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (HasTabs(section) && !string.Equals(section.Layout, "split", StringComparison.OrdinalIgnoreCase))
        {
            // 分组页签（DeclarativePluginRenderer.Tabs.cs；分栏时由 CreateSplitLayout 放在左栏）
            stack.Children.Add(CreateTabbedBody(pluginId, menuId, section, cachedValues, fill: false));
        }
        else if (section.Compact)
        {
            stack.Children.Add(CreateCompactToolbar(pluginId, menuId, section, cachedValues));
        }
        else if (string.Equals(section.Layout, "row", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(section.Layout, "toolbar", StringComparison.OrdinalIgnoreCase))
        {
            stack.Children.Add(BuildHorizontalItems(pluginId, menuId, section.Items, null, cachedValues));
        }
        else if (string.Equals(section.Layout, "grid", StringComparison.OrdinalIgnoreCase))
        {
            var gridPanel = new UniformWrapPanel { MinItemWidth = 220, ColumnSpacing = 12, RowSpacing = 12 };
            foreach (var item in section.Items)
            {
                gridPanel.Children.Add(CreateItem(pluginId, menuId, item, ResolveValue(item, cachedValues)));
            }
            stack.Children.Add(gridPanel);
        }
        else if (string.Equals(section.Layout, "split", StringComparison.OrdinalIgnoreCase))
        {
            stack.Children.Add(CreateSplitLayout(pluginId, menuId, section, cachedValues));
        }
        else
        {
            for (int i = 0; i < section.Items.Count; i++)
            {
                // 图标开关（与前面的 segmented）排成一行
                if (TryCreateToggleRow(pluginId, menuId, section.Items, i, cachedValues, out var toggleRow, out int used))
                {
                    stack.Children.Add(toggleRow);
                    i += used - 1;
                    continue;
                }
                // 相邻的按钮排成一行（如浮层底部的“取消 | 分享”），不再一个按钮一行
                int end = i;
                while (end < section.Items.Count && IsPlainButton(section.Items[end], cachedValues)) end++;
                if (end - i >= 2)
                {
                    stack.Children.Add(CreateButtonRow(pluginId, menuId, section.Items.GetRange(i, end - i), cachedValues));
                    i = end - 1;
                    continue;
                }
                var item = section.Items[i];
                stack.Children.Add(CreateItem(pluginId, menuId, item, ResolveValue(item, cachedValues)));
            }
        }

        card.Child = stack;
        return card;
    }

    /// <summary>
    /// 只有按钮本身的条目：按钮文字就是 label（没有另外的说明文字）。这样的按钮不再在左侧重复显示一遍同样的文字。
    /// </summary>
    private bool IsPlainButton(UiItem item, Dictionary<string, JsonElement>? cachedValues) =>
        item.Type == "button" && !HasDistinctLabel(item, ResolveValue(item, cachedValues));

    /// <summary>按钮文字由 value 给出且与 label 不同，或有副标题：label 是说明，按“说明 + 按钮”一行显示。</summary>
    private static bool HasDistinctLabel(UiItem item, JsonElement? initial) =>
        !string.IsNullOrWhiteSpace(item.Subtitle) ||
        (!string.IsNullOrWhiteSpace(item.Label) && initial is { ValueKind: JsonValueKind.String } s && s.GetString() != item.Label);

    /// <summary>
    /// 一行按钮：含主按钮时等宽铺满（如“取消 | 分享”），否则靠右排列。
    /// </summary>
    private Control CreateButtonRow(string pluginId, string menuId, List<UiItem> items, Dictionary<string, JsonElement>? cachedValues)
    {
        if (items.Any(i => i.Primary))
        {
            var grid = new Grid { ColumnSpacing = 10 };
            for (int c = 0; c < items.Count; c++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                var el = CreateItem(pluginId, menuId, items[c], ResolveValue(items[c], cachedValues));
                el.HorizontalAlignment = HorizontalAlignment.Stretch;
                if (el is Button b && !items[c].Primary)
                {
                    // 与主按钮同高同形状
                    b.Height = 40;
                    b.CornerRadius = new CornerRadius(8);
                    b.FontSize = 14;
                    b.HorizontalContentAlignment = HorizontalAlignment.Center;
                    b.VerticalContentAlignment = VerticalAlignment.Center;
                }
                Grid.SetColumn(el, c);
                grid.Children.Add(el);
            }
            grid.Tag = OverlayButtonRowTag;
            return grid;
        }

        var row = new FlowPanel { ColumnSpacing = 8, RowSpacing = 8, AlignRight = true, Tag = OverlayButtonRowTag };
        foreach (var item in items)
        {
            row.Children.Add(CreateItem(pluginId, menuId, item, ResolveValue(item, cachedValues)));
        }
        return row;
    }

    /// <summary>画面区域居中提示层的 Tag（测试用）。</summary>
    internal const string ViewportMessageTag = "viewport-message";

    /// <summary>画面上的小标签层的 Tag（测试用）。</summary>
    internal const string ViewportOverlayTag = "viewport-overlay";

    private Control CreateViewportSection(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues)
    {
        bool viewer = IsViewerSection(section);
        var vpGrid = new Grid { RowSpacing = 10 };
        bool hasTitle = !string.IsNullOrWhiteSpace(section.Title);
        if (hasTitle)
        {
            vpGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var titleBlock = new TextBlock
            {
                Text = section.Title,
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle)
            };
            vpGrid.Children.Add(titleBlock);
        }
        vpGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));

        // 槽位的包装控件由 ViewportHostController 创建且同一槽位始终是同一个实例：未弹出时承载画面
        // （Windows 跟随它定位原生子窗口，其他平台在其中绘制共享内存帧），弹出到独立窗口后显示“收回到页面”占位卡片。
        // 这里只负责把它放进布局并保留原版的深色背景、圆角与最小高度
        var vp = _viewportController.CreateViewportElement(pluginId, menuId);
        DetachFromParent(vp);
        vp.HorizontalAlignment = HorizontalAlignment.Stretch;
        vp.VerticalAlignment = VerticalAlignment.Stretch;
        var vpBackground = Color.FromArgb(255, 13, 13, 15);

        // 居中提示（viewport_message）：深色底 + 居中文字盖住画面区域，原生画面暂时隐藏
        var messageText = new TextBlock
        {
            FontSize = 14,
            Foreground = Brush(TextBody),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 520,
            LineHeight = 22
        };
        var messageLayer = new Border
        {
            Background = Brush(vpBackground),
            Padding = new Thickness(24),
            IsVisible = false,
            Child = messageText,
            Tag = ViewportMessageTag
        };
        var layers = new Grid();
        layers.Children.Add(vp);
        layers.Children.Add(messageLayer);

        Border? aboveHost = null;
        ViewportStatusLayer? statusLayer = null;
        var overlayItems = section.Items.Where(i => i.Type == "chips" && string.Equals(i.Style, UiItemStyles.Overlay, StringComparison.OrdinalIgnoreCase)).ToList();
        if (overlayItems.Count > 0)
        {
            var overlay = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
            foreach (var oi in overlayItems) overlay.Children.Add(CreateChips(oi, ResolveValue(oi, cachedValues), onVideo: viewer));
            var overlayHost = new Border
            {
                Child = overlay,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Tag = ViewportOverlayTag
            };
            Action place;
            if (viewer)
            {
                overlayHost.IsHitTestVisible = false;
                overlayHost.ClipToBounds = true;
                var viewerStatus = statusLayer = new ViewportStatusLayer(overlayHost);
                layers.Children.Add(viewerStatus);
                place = () => viewerStatus.SetNativePopup(_viewportController.GetSlotMode(pluginId, menuId) == ViewportHostMode.Hwnd);
            }
            else
            {
                // 旧 schema 的小标签在 HWND 模式下排在独立的一行。
                var above = aboveHost = new Border();
                place = () =>
                {
                    bool native = _viewportController.GetSlotMode(pluginId, menuId) == ViewportHostMode.Hwnd;
                    if (native ? ReferenceEquals(above.Child, overlayHost) : ReferenceEquals(overlayHost.Parent, layers)) return;
                    DetachFromParent(overlayHost);
                    overlayHost.Opacity = native ? 1 : 0.67;
                    overlayHost.IsHitTestVisible = native;
                    overlayHost.Margin = native ? default : new Thickness(10);
                    above.Margin = native ? new Thickness(0, 0, 0, 8) : default;
                    if (native) above.Child = overlayHost;
                    else layers.Children.Add(overlayHost);
                };
            }
            place();
            void OnModeChanged(string p, string m)
            {
                if (p == pluginId && m == menuId) place();
            }
            // 页面在可视树上时才跟随嵌入方式变化（页面重建后旧的布局不再订阅）
            layers.AttachedToVisualTree += (_, _) =>
            {
                _viewportController.SlotModeChanged -= OnModeChanged;
                _viewportController.SlotModeChanged += OnModeChanged;
                place();
            };
            layers.DetachedFromVisualTree += (_, _) => _viewportController.SlotModeChanged -= OnModeChanged;
        }

        var viewportItem = section.Items.FirstOrDefault(i => i.Type == "viewport");
        if (viewportItem is not null)
        {
            string? session = viewer ? ReadViewerSession(viewportItem.Value ?? default) : null;
            PixelSize? frameSize = null;
            void ApplyWindowSize()
            {
                if (session is not null && ViewerWindowInsets is { } getInsets && TopLevel.GetTopLevel(layers) is Window window)
                    ViewerWindowSizing.Apply(window, session, frameSize, layers, getInsets);
            }

            if (session is not null)
                layers.AttachedToVisualTree += (_, _) => ApplyWindowSize();

            void ApplyMessage(JsonElement v)
            {
                if (session is not null)
                {
                    if (ReadViewerSession(v) != session)
                        return;

                    if (v.TryGetProperty("width", out var width) && width.ValueKind == JsonValueKind.Number
                        && width.TryGetInt32(out int w) && w > 0
                        && v.TryGetProperty("height", out var height) && height.ValueKind == JsonValueKind.Number
                        && height.TryGetInt32(out int h) && h > 0)
                    {
                    {
                        frameSize = new PixelSize(w, h);
                        statusLayer?.SetFrameSize(frameSize);
                    }
                    }
                    ApplyWindowSize();
                }
                string? message = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString(),
                    JsonValueKind.Object when v.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String => m.GetString(),
                    _ => null
                };
                bool show = !string.IsNullOrWhiteSpace(message);
                messageText.Text = show ? message!.Trim() : string.Empty;
                messageLayer.IsVisible = show;
                _viewportController.SetNativeSuppressed(pluginId, menuId, show);
            }
            var initial = ResolveValue(viewportItem, cachedValues) ?? default;
            ApplyMessage(session is not null && ReadViewerSession(initial) != session ? viewportItem.Value!.Value : initial);
            if (!string.IsNullOrEmpty(viewportItem.Key)) _updaters[viewportItem.Key] = ApplyMessage;
        }

        var vpBorder = new Border
        {
            Background = Brush(vpBackground),
            CornerRadius = new CornerRadius(viewer ? 0 : 6),
            MinHeight = viewer ? 0 : 360,
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = layers
        };
        Control body = vpBorder;
        if (aboveHost is not null)
        {
            // 小标签排在画面上方时用的一行（叠在画面上时为空、不占高度）
            var withAbove = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            withAbove.Children.Add(aboveHost);
            Grid.SetRow(vpBorder, 1);
            withAbove.Children.Add(vpBorder);
            body = withAbove;
        }
        Grid.SetRow(body, hasTitle ? 1 : 0);
        vpGrid.Children.Add(body);
        return vpGrid;
    }

    private static string? ReadViewerSession(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("session", out var session)
            && session.ValueKind == JsonValueKind.String ? session.GetString() : null;

    /// <summary>槽位包装控件可能被上一次渲染的页面持有（控制器复用同一个控件），放进新布局前先从旧父元素取下。</summary>
    private static void DetachFromParent(Control control)
    {
        switch (control.Parent)
        {
            case Decorator decorator when ReferenceEquals(decorator.Child, control):
                decorator.Child = null;
                break;
            case Panel panel:
                panel.Children.Remove(control);
                break;
            case ContentControl contentControl when ReferenceEquals(contentControl.Content, control):
                contentControl.Content = null;
                break;
        }
    }

    /// <summary>
    /// 紧凑工具栏：左侧状态文字，右侧按钮；放不下时按钮换到下一行。
    /// <c>column: "left"</c> 的 <c>icon_button</c>（如刷新，主程序 3.0.4 起）紧跟在状态文字右边，不放到右侧。
    /// </summary>
    private Control CreateCompactToolbar(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues)
    {
        var statusStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var buttons = new FlowPanel { ColumnSpacing = 8, RowSpacing = 8 };
        StackPanel? leftButtons = null;

        foreach (var item in section.Items)
        {
            var initial = ResolveValue(item, cachedValues);
            bool explicitLeft = string.Equals(item.Column, "left", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(item.Align, "left", StringComparison.OrdinalIgnoreCase);
            bool explicitRight = string.Equals(item.Column, "right", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(item.Align, "right", StringComparison.OrdinalIgnoreCase);
            if (item.Type == "status")
            {
                var tb = WrapText(FormatJsonValue(initial), 13, TextBody);
                _updaters[item.Key] = v => tb.Text = FormatJsonValue(v);
                (explicitRight ? (Panel)buttons : statusStack).Children.Add(tb);
            }
            else if (explicitLeft && item.Type != "status")
            {
                leftButtons ??= new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                leftButtons.Children.Add(item.Type == "icon_button"
                    ? CreateIconButton(pluginId, menuId, item, initial)
                    : CreateInlineControl(pluginId, menuId, item, cachedValues));
            }
            else if (item.Type == "button")
            {
                buttons.Children.Add(CreateButton(pluginId, menuId, item, initial));
            }
            else if (item.Type == "icon_button")
            {
                // 图标按钮（设置、刷新等）与文字按钮排在同一行右侧；不带文字标签，文字只作悬停提示
                buttons.Children.Add(CreateIconButton(pluginId, menuId, item, initial));
            }
            else if (item.Type == "select" && string.IsNullOrWhiteSpace(item.Label))
            {
                // 不带标签的下拉框（如观看页的码率）与按钮排在同一行，不单独占一行
                var select = CreateSelect(pluginId, menuId, item, initial);
                select.MinWidth = item.Width is > 0 ? 0 : 110;
                select.VerticalAlignment = VerticalAlignment.Center;
                if (!string.IsNullOrWhiteSpace(item.Placeholder)) ToolTip.SetTip(select, item.Placeholder);
                buttons.Children.Add(select);
            }
            else if (item.Type == "input" && string.IsNullOrWhiteSpace(item.Label) && item.Width is > 0)
            {
                // 不带标签、指定了宽度的输入框（如搜索）与按钮排在同一行
                var input = CreateInput(pluginId, menuId, item, initial);
                input.VerticalAlignment = VerticalAlignment.Center;
                buttons.Children.Add(input);
            }
            else if (explicitRight)
            {
                buttons.Children.Add(CreateInlineControl(pluginId, menuId, item, cachedValues));
            }
            else
            {
                statusStack.Children.Add(CreateItem(pluginId, menuId, item, initial));
            }
        }

        if (leftButtons is null) return new LabeledRow(statusStack, buttons) { LabelMinWidth = 160, MinRowHeight = 32 };
        // 状态文字后面紧跟左侧按钮（文字较长时截断，按钮不被挤走）
        var left = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto"), VerticalAlignment = VerticalAlignment.Center };
        foreach (var tb in statusStack.Children.OfType<TextBlock>()) { tb.TextWrapping = TextWrapping.NoWrap; tb.TextTrimming = TextTrimming.CharacterEllipsis; }
        left.Children.Add(statusStack);
        leftButtons.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(leftButtons, 1);
        left.Children.Add(leftButtons);
        return new LabeledRow(left, buttons) { LabelMinWidth = 160, MinRowHeight = 32 };
    }

    /// <summary>左右分栏：宽屏左右排列，窄屏上下堆叠；右栏 primary 按钮固定在底部。</summary>
    /// <remarks>
    /// <paramref name="fill"/>（分组 <c>fill</c>）：两列时占满分组高度，左栏最后一个控件取剩余高度（如选源卡片区内部滚动），
    /// 右栏上部内容过高时滚动，primary 按钮始终可见。
    /// </remarks>
    private Control CreateSplitLayout(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues, bool fill = false)
    {
        Panel leftStack = fill ? new Grid { RowSpacing = 12 } : new StackPanel { Spacing = 12 };
        var rightTopStack = new StackPanel { Spacing = 14 };
        var rightBottomStack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 16, 0, 0) };
        static bool IsLeft(UiItem i) => string.Equals(i.Column, "left", StringComparison.OrdinalIgnoreCase);
        var items = section.Items;
        if (HasTabs(section))
        {
            // 分栏 + 页签：页签只作用于左栏（如选源：程序 / 屏幕两组缩略图），右栏常显
            var tabbedLeft = CreateTabbedBody(pluginId, menuId,
                new UiSection { Id = section.Id, Tabs = section.Tabs, ActiveTab = section.ActiveTab, Items = items.Where(IsLeft).ToList() },
                cachedValues, fill);
            if (leftStack is Grid lg) lg.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
            leftStack.Children.Add(tabbedLeft);
            items = items.Where(i => !IsLeft(i)).ToList();
        }
        int lastLeft = items.FindLastIndex(IsLeft);

        for (int index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!IsLeft(item) && !item.Primary && TryCreateToggleRow(pluginId, menuId, items, index, cachedValues, out var toggleRow, out int used))
            {
                rightTopStack.Children.Add(toggleRow);
                index += used - 1;
                continue;
            }
            var el = CreateItem(pluginId, menuId, item, ResolveValue(item, cachedValues));
            if (IsLeft(item))
            {
                if (leftStack is Grid g)
                {
                    g.RowDefinitions.Add(new RowDefinition(index == lastLeft ? new GridLength(1, GridUnitType.Star) : GridLength.Auto));
                    Grid.SetRow(el, g.RowDefinitions.Count - 1);
                }
                leftStack.Children.Add(el);
            }
            else if (item.Primary)
            {
                rightBottomStack.Children.Add(el);
            }
            else
            {
                rightTopStack.Children.Add(el);
            }
        }

        var leftPane = new Border
        {
            Background = Brush(PaneBackground),
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            Child = leftStack
        };

        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
        rightGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        Control rightTop = fill
            ? new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = rightTopStack }
            : rightTopStack;
        Grid.SetRow(rightTop, 0);
        Grid.SetRow(rightBottomStack, 1);
        rightGrid.Children.Add(rightTop);
        rightGrid.Children.Add(rightBottomStack);

        return new ResponsiveSplit(leftPane, rightGrid) { FillHeight = fill };
    }

    // ---------------- 控件分发 ----------------

    /// <summary>设置了 <c>hidden</c> 的控件包一层可动画显示切换的容器（DeclarativePluginRenderer.Motion.cs）。</summary>
    private Control CreateItem(string pluginId, string menuId, UiItem item, JsonElement? initial, FlowPanel? legend = null)
    {
        var core = CreateItemCore(pluginId, menuId, item, initial, legend);
        if (item.Type is not ("row" or "column" or "stack" or "grid")) ApplyItemAlignment(core, item.Align);
        var control = WrapItem(item, core);
        RegisterAnchor(item.Key, control);
        return control;
    }

    private Control CreateItemCore(string pluginId, string menuId, UiItem item, JsonElement? initial, FlowPanel? legend = null) => item.Type switch
    {
        "row" => CreateRowContainer(pluginId, menuId, item, _renderValues),
        "column" or "stack" => CreateColumnContainer(pluginId, menuId, item, _renderValues),
        "grid" => CreateGridContainer(pluginId, menuId, item, _renderValues),
        "card" => CreateCardContainer(pluginId, menuId, item, _renderValues),
        "collapsible" or "expander" => CreateCollapsibleContainer(pluginId, menuId, item, _renderValues),
        "spacer" => new Border { MinWidth = 8, Background = Brushes.Transparent },
        "tabs" => WithOptionalHeader(item, CreateInlineTabs(pluginId, menuId, item, initial, compact: false)),
        "table" when NeedsRichTable(item) => CreateRichTable(pluginId, menuId, item, initial),
        "table" => CreateTable(pluginId, menuId, item, initial),
        "item_list" => CreateItemList(pluginId, menuId, item, initial),
        "activity" => CreateActivity(pluginId, menuId, item, initial),
        "metrics" => CreateMetrics(pluginId, menuId, item, initial),
        "chart" => CreateChart(item, initial),
        "screen_layout" => CreateScreenLayout(pluginId, menuId, item, initial),
        "source_picker" => CreateSourcePicker(pluginId, menuId, item, initial),
        "text" => CreateText(item, initial),
        "alert" => CreateAlert(item, initial),
        "divider" => new Border { Height = 1, Background = Brush(CardBorder), Margin = new Thickness(0, 2, 0, 2) },
        "image" => CreateImage(pluginId, item, initial),
        "tree" => CreateTree(pluginId, menuId, item, initial),
        "canvas" => CreateCanvas(pluginId, menuId, item, initial),
        "key_value" => CreateKeyValue(item, initial),
        "stats" => CreateStats(item, initial),
        "chips" => CreateChips(item, initial, pluginId: pluginId, menuId: menuId),
        "tile_grid" => CreateTileGrid(pluginId, menuId, item, initial),
        "switch" or "checkbox" when IsIconToggle(item) => CreateIconToggle(pluginId, menuId, item, initial),
        "checkbox" => CreateCheckBox(pluginId, menuId, item, initial),
        "card_list" => CreateCardList(pluginId, menuId, item, initial, legend),
        "file_list" => CreateFileList(pluginId, menuId, item, initial),
        "file_browser" => CreateFileBrowser(pluginId, menuId, item, initial),
        "drop_zone" => CreateDropZone(pluginId, menuId, item, initial),
        "path" => CreatePathBar(pluginId, menuId, item, initial),
        "network_config" => CreateNetworkConfig(pluginId, menuId, item, initial),
        "button" when item.Primary => CreateButton(pluginId, menuId, item, initial),
        _ => CreateOptionRow(pluginId, menuId, item, initial)
    };

    /// <summary>标签 + 控件的一行，宽度不足时自动上下排列。</summary>
    private Control CreateOptionRow(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        TextBlock? statusText = null;
        bool stretch = true;
        double flexible = 0;
        bool alwaysStacked = item.Stacked;

        Control control;
        switch (item.Type)
        {
            case "switch":
                control = CreateSwitch(pluginId, menuId, item, initial);
                stretch = false;
                break;
            case "select":
                control = CreateSelect(pluginId, menuId, item, initial);
                break;
            case "segmented":
                control = CreateSegmented(pluginId, menuId, item, initial);
                break;
            case "input":
                control = CreateInput(pluginId, menuId, item, initial);
                break;
            case "password":
                control = CreatePassword(pluginId, menuId, item, initial);
                break;
            case "textarea":
                control = CreateTextArea(pluginId, menuId, item, initial);
                alwaysStacked = true;
                break;
            case "number":
                control = CreateNumber(pluginId, menuId, item, initial);
                break;
            case "slider":
                control = CreateSlider(pluginId, menuId, item, initial);
                break;
            case "radio":
                control = CreateRadio(pluginId, menuId, item, initial);
                break;
            case "checklist":
                control = CreateChecklist(pluginId, menuId, item, initial);
                alwaysStacked = true;
                break;
            case "button_group":
                control = CreateButtonGroup(pluginId, menuId, item);
                break;
            case "button":
                control = CreateButton(pluginId, menuId, item, initial);
                stretch = false;
                if (!HasDistinctLabel(item, initial))
                {
                    // 按钮文字就是 label：只显示按钮，不在左侧再写一遍同样的文字
                    control.HorizontalAlignment = item.Primary ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
                    return control;
                }
                break;
            case "icon_button":
                // 只有图标：label 是悬停提示，不再在左侧显示成一行文字标签
                var iconBtn = CreateIconButton(pluginId, menuId, item, initial);
                iconBtn.HorizontalAlignment = HorizontalAlignment.Left;
                return iconBtn;
            case "link":
                control = CreateLink(pluginId, menuId, item, initial);
                stretch = false;
                break;
            case "badge":
                control = CreateBadge(item, initial);
                stretch = false;
                break;
            case "progress":
                control = CreateProgress(item, initial);
                break;
            default:
                statusText = CreateStatusText(item, initial);
                control = statusText;
                flexible = 160;
                break;
        }

        var row = new LabeledRow(CreateLabel(item), control)
        {
            StretchControl = stretch,
            FlexibleMinWidth = flexible,
            AlwaysStacked = alwaysStacked
        };
        if (statusText is not null)
        {
            // 状态文字与标签同行时右对齐，换到下一行时左对齐
            row.InlineChanged += inline => statusText.TextAlignment = inline ? TextAlignment.Right : TextAlignment.Left;
        }
        return row;
    }

    private static Control CreateLabel(UiItem item)
    {
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(item.Label))
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.Label,
                FontSize = 13.5,
                FontWeight = item.Stacked ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = Brush(TextNormal),
                TextWrapping = TextWrapping.Wrap
            });
        }
        if (!string.IsNullOrWhiteSpace(item.Subtitle))
        {
            stack.Children.Add(WrapText(item.Subtitle!, 11.5, TextSecondary));
        }
        return stack;
    }

    // ---------------- 输入类控件 ----------------

    private ToggleSwitch CreateSwitch(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var toggle = new ToggleSwitch
        {
            IsChecked = initial?.ValueKind == JsonValueKind.True,
            OnContent = Tr("开启", "On"),
            OffContent = Tr("关闭", "Off"),
            MinWidth = 0,
            IsEnabled = !item.Disabled
        };
        toggle.IsCheckedChanged += async (_, _) =>
        {
            if (_suppressEvents) return;
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(toggle.IsChecked == true));
        };
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                toggle.IsChecked = v.ValueKind == JsonValueKind.True;
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                if (v.TryGetProperty("value", out var vv) && vv.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    toggle.IsChecked = vv.ValueKind == JsonValueKind.True;
                if (v.TryGetProperty("disabled", out var dv))
                    toggle.IsEnabled = dv.ValueKind != JsonValueKind.True;
            }
        };
        return toggle;
    }

    private ComboBox CreateSelect(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var combo = new ComboBox
        {
            MinWidth = item.Width is > 0 ? 0 : 160,
            MaxWidth = item.Stacked ? double.PositiveInfinity : 380,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !item.Disabled
        };
        if (item.Width is > 0 and var width) combo.Width = width;
        var options = (item.Options ?? []).ToList();
        bool toned = false;

        void PopulateOptions(List<UiSelectOption> list)
        {
            options = list;
            toned = options.Any(o => !string.IsNullOrEmpty(o.Tone));
            combo.Items.Clear();
            foreach (var opt in options)
            {
                // 选项带颜色（tone）时下拉项与选中后的文字都用该颜色，如“本机 / 组网”按颜色区分
                if (toned) combo.Items.Add(new ComboBoxItem
                {
                    Content = opt.Label,
                    Padding = new Thickness(10, 5),
                    MinHeight = 32,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Foreground = string.IsNullOrEmpty(opt.Tone) ? Brush(TextTitle) : Brush(MetricTone(opt.Tone))
                });
                else combo.Items.Add(opt.Label);
            }
        }
        void ApplyTone()
        {
            if (!toned) return;
            var tone = combo.SelectedIndex >= 0 && combo.SelectedIndex < options.Count ? options[combo.SelectedIndex].Tone : null;
            combo.Foreground = string.IsNullOrEmpty(tone) ? Brush(TextTitle) : Brush(MetricTone(tone));
        }

        void SelectByJson(JsonElement? val)
        {
            if (val is null) return;
            var targetRaw = val.Value.ToString();
            for (int i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].Value.ToString(), targetRaw, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    break;
                }
            }
        }

        PopulateOptions(options);
        SelectByJson(initial);
        ApplyTone();
        combo.SelectionChanged += async (_, _) =>
        {
            ApplyTone();
            if (_suppressEvents || combo.SelectedIndex < 0 || combo.SelectedIndex >= options.Count) return;
            await RaiseAsync(pluginId, menuId, item.Key, "change", options[combo.SelectedIndex].Value.Clone());
        };
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.Object && (v.TryGetProperty("options", out _) || v.TryGetProperty("value", out _) || v.TryGetProperty("disabled", out _)))
            {
                JsonElement? currentVal = combo.SelectedIndex >= 0 && combo.SelectedIndex < options.Count ? options[combo.SelectedIndex].Value : null;
                if (v.TryGetProperty("options", out var optsEl) && optsEl.ValueKind == JsonValueKind.Array)
                {
                    var next = optsEl.Deserialize<List<UiSelectOption>>() ?? [];
                    PopulateOptions(next);
                }
                if (v.TryGetProperty("value", out var valEl)) SelectByJson(valEl);
                else if (currentVal is not null) SelectByJson(currentVal);
                if (v.TryGetProperty("disabled", out var disEl)) combo.IsEnabled = disEl.ValueKind != JsonValueKind.True;
                ApplyTone();
                return;
            }
            SelectByJson(v);
        };
        return combo;
    }

    private TextBox CreateInput(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        bool isSearch = string.Equals(item.Style, UiItemStyles.Search, StringComparison.OrdinalIgnoreCase);
        var tb = new TextBox
        {
            MinWidth = item.Width is > 0 ? 0 : 220,
            Width = item.Width is > 0 ? item.Width.Value : double.NaN,
            Text = FormatJsonValue(initial),
            Watermark = item.Placeholder ?? string.Empty,
            IsEnabled = !item.Disabled
        };
        if (isSearch && UiIcons.Create(UiIconNames.Search, 14, Brush(TextMuted)) is { } searchIcon)
        {
            searchIcon.Margin = new Thickness(8, 0, 0, 0);
            searchIcon.VerticalAlignment = VerticalAlignment.Center;
            tb.InnerLeftContent = searchIcon;
        }
        DispatcherTimer? debounce = null;
        if (isSearch)
        {
            debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            debounce.Tick += async (_, _) =>
            {
                debounce.Stop();
                if (_suppressEvents) return;
                await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(tb.Text ?? string.Empty));
            };
            tb.TextChanged += (_, _) =>
            {
                if (_suppressEvents) return;
                debounce.Stop();
                debounce.Start();
            };
        }
        tb.LostFocus += async (_, _) =>
        {
            debounce?.Stop();
            if (_suppressEvents) return;
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(tb.Text ?? string.Empty));
        };
        // 回车也提交（如工具栏里的搜索框，不必先点别处）
        tb.KeyDown += async (_, e) =>
        {
            if (_suppressEvents || e.Key != Avalonia.Input.Key.Enter) return;
            debounce?.Stop();
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(tb.Text ?? string.Empty));
        };
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.Object)
            {
                if (v.TryGetProperty("value", out var vv)) tb.Text = FormatJsonValue(vv);
                if (v.TryGetProperty("disabled", out var dv)) tb.IsEnabled = dv.ValueKind != JsonValueKind.True;
            }
            else
            {
                tb.Text = FormatJsonValue(v);
            }
        };
        return tb;
    }

    private TextBox CreatePassword(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var pb = new TextBox
        {
            MinWidth = 220,
            PasswordChar = '●',
            Text = FormatJsonValue(initial),
            Watermark = item.Placeholder ?? string.Empty,
            IsEnabled = !item.Disabled
        };
        // 与原版密码框一致：输入内容后右侧显示“查看密码”按钮
        pb.Classes.Add("revealPasswordButton");
        pb.LostFocus += async (_, _) =>
        {
            if (_suppressEvents) return;
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(pb.Text ?? string.Empty));
        };
        _updaters[item.Key] = v => pb.Text = FormatJsonValue(v);
        return pb;
    }

    private TextBox CreateTextArea(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var tb = new TextBox
        {
            Text = FormatJsonValue(initial),
            Watermark = item.Placeholder ?? string.Empty,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 88,
            MaxHeight = 260,
            IsEnabled = !item.Disabled
        };
        ScrollViewer.SetVerticalScrollBarVisibility(tb, ScrollBarVisibility.Auto);
        tb.LostFocus += async (_, _) =>
        {
            if (_suppressEvents) return;
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(tb.Text ?? string.Empty));
        };
        _updaters[item.Key] = v => tb.Text = FormatJsonValue(v);
        return tb;
    }

    private NumericUpDown CreateNumber(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        double val = initial?.ValueKind == JsonValueKind.Number && initial.Value.TryGetDouble(out var d) ? d : 0;
        double min = item.Min ?? 0;
        double max = Math.Max(min, item.Max ?? 1_000_000);
        var nb = new NumericUpDown
        {
            MinWidth = 160,
            Minimum = ToDecimal(min),
            Maximum = ToDecimal(max),
            Value = ToDecimal(Math.Clamp(val, min, max)),
            Increment = item.Step is > 0 ? ToDecimal(item.Step.Value) : 1m,
            // 与原版一致：输入超出范围时取最小 / 最大值
            ClipValueToMinMax = true,
            // 不显示上下调节按钮（3.0.4 起），直接输入；键盘上下键与滚轮仍可调节
            ShowButtonSpinner = false,
            IsEnabled = !item.Disabled
        };

        // 与原版数字框一致：点击 / 键盘 / 滚轮调节立即回传；手动输入在回车或失去焦点时才回传，避免逐字发送中间值
        double? pending = null;
        async void Flush()
        {
            if (pending is not { } send) return;
            pending = null;
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(send));
        }

        nb.ValueChanged += (_, args) =>
        {
            if (_suppressEvents || args.NewValue is not { } newValue) return;
            // 回传的值总在 min~max 之内（输入框本身只在提交文字时截断）
            pending = Math.Clamp((double)newValue, min, max);
            if (!nb.IsKeyboardFocusWithin) Flush();
        };
        nb.AddHandler(Spinner.SpinEvent, (_, _) => Dispatcher.UIThread.Post(Flush), RoutingStrategies.Bubble, handledEventsToo: true);
        nb.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) Dispatcher.UIThread.Post(Flush);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        nb.LostFocus += (_, _) => Dispatcher.UIThread.Post(Flush);

        _updaters[item.Key] = v =>
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var num)) return;
            // 插件下发的新值会覆盖输入框里尚未确认的内容（原版数字框同样以新值为准）
            pending = null;
            nb.Value = ToDecimal(num);
        };
        return nb;
    }

    private Control CreateSlider(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        double min = item.Min ?? 0;
        double max = Math.Max(min, item.Max ?? 100);
        double step = item.Step is > 0 ? item.Step.Value : 1;
        double val = initial?.ValueKind == JsonValueKind.Number && initial.Value.TryGetDouble(out var d) ? d : min;

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            SmallChange = step,
            Value = Math.Clamp(val, min, max),
            MinWidth = 160,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !item.Disabled
        };
        var valueText = new TextBlock
        {
            MinWidth = 56,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush(TextNormal),
            FontSize = 13
        };
        void UpdateText() => valueText.Text = $"{slider.Value:0.##}{(string.IsNullOrEmpty(item.Unit) ? "" : " " + item.Unit)}";
        UpdateText();

        // 拖动过程中只刷新数字，停下 250ms 后再通知插件，避免一次拖动产生大量事件
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(slider.Value));
        };
        slider.ValueChanged += (_, _) =>
        {
            UpdateText();
            if (_suppressEvents) return;
            timer.Stop();
            timer.Start();
        };
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var num)) slider.Value = num;
        };

        var grid = new Grid { ColumnSpacing = 10, MinWidth = 240 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.Children.Add(slider);
        Grid.SetColumn(valueText, 1);
        grid.Children.Add(valueText);
        return grid;
    }

    private Control CreateCheckBox(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var cb = new CheckBox
        {
            Content = WrapText(item.Label, 13.5, TextNormal),
            IsChecked = initial?.ValueKind == JsonValueKind.True,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !item.Disabled
        };
        cb.Click += async (_, _) =>
        {
            if (_suppressEvents) return;
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(cb.IsChecked == true));
        };
        _updaters[item.Key] = v => cb.IsChecked = v.ValueKind == JsonValueKind.True;

        if (string.IsNullOrWhiteSpace(item.Subtitle)) return cb;
        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(cb);
        var sub = WrapText(item.Subtitle!, 11.5, TextSecondary);
        sub.Margin = new Thickness(28, -4, 0, 0);
        stack.Children.Add(sub);
        return stack;
    }

    private Control CreateRadio(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var options = item.Options ?? [];
        var panel = new FlowPanel { ColumnSpacing = 16, RowSpacing = 4 };
        string group = $"{item.Key}_{Guid.NewGuid():N}";
        var radios = new List<RadioButton>();
        // 设置初始选中项也会触发选中事件，控件加载完成前的事件一律忽略
        bool ready = false;
        panel.Loaded += (_, _) => ready = true;

        void Select(JsonElement? v)
        {
            string? raw = v?.ToString();
            for (int i = 0; i < options.Count; i++)
                radios[i].IsChecked = raw is not null && string.Equals(options[i].Value.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var opt in options)
        {
            var rb = new RadioButton { Content = opt.Label, GroupName = group, MinWidth = 0, IsEnabled = !item.Disabled };
            rb.IsCheckedChanged += async (_, _) =>
            {
                if (rb.IsChecked != true || _suppressEvents || !ready) return;
                await RaiseAsync(pluginId, menuId, item.Key, "change", opt.Value.Clone());
            };
            radios.Add(rb);
            panel.Children.Add(rb);
        }
        Select(initial);
        _updaters[item.Key] = v => Select(v);
        return panel;
    }

    private Control CreateChecklist(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var options = item.Options ?? [];
        var panel = new UniformWrapPanel { MinItemWidth = 150, ColumnSpacing = 12, RowSpacing = 2 };
        var boxes = new List<CheckBox>();

        void Apply(JsonElement? v)
        {
            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (v is { ValueKind: JsonValueKind.Array } arr)
                foreach (var e in arr.EnumerateArray()) selected.Add(e.ToString());
            for (int i = 0; i < options.Count; i++) boxes[i].IsChecked = selected.Contains(options[i].Value.ToString());
        }

        foreach (var opt in options)
        {
            var cb = new CheckBox
            {
                Content = WrapText(opt.Label, 13, TextNormal),
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsEnabled = !item.Disabled
            };
            cb.Click += async (_, _) =>
            {
                if (_suppressEvents) return;
                var values = options.Where((_, i) => boxes[i].IsChecked == true).Select(o => o.Value.Clone()).ToList();
                await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(values));
            };
            boxes.Add(cb);
            panel.Children.Add(cb);
        }
        Apply(initial);
        _updaters[item.Key] = v => Apply(v);
        return panel;
    }

    private Control CreateSegmented(string pluginId, string menuId, UiItem item, JsonElement? initial, bool compact = false)
    {
        var options = item.Options ?? [];
        // 每项至少 76px，放不下时自动折成多行，而不是被裁切；与图标开关同一行时紧凑排列（每项 44px、一行）
        var panel = compact
            ? new UniformWrapPanel { MinItemWidth = 44, ColumnSpacing = 4, RowSpacing = 4, FixedColumns = Math.Max(1, options.Count), VerticalAlignment = VerticalAlignment.Center }
            : new UniformWrapPanel { MinItemWidth = 76, ColumnSpacing = 8, RowSpacing = 8 };
        var buttons = new List<Button>(options.Count);

        void ApplyVisuals(JsonElement? selectedVal)
        {
            string? targetRaw = selectedVal?.ToString();
            for (int i = 0; i < options.Count; i++)
            {
                bool active = targetRaw is not null &&
                              string.Equals(options[i].Value.ToString(), targetRaw, StringComparison.OrdinalIgnoreCase);
                var b = buttons[i];
                b.Background = Brush(active ? Accent : ControlBackground);
                b.BorderBrush = Brush(active ? AccentBorder : ControlBorder);
                b.Foreground = Brush(active ? Colors.White : TextBody);
                b.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }

        foreach (var opt in options)
        {
            var btn = new Button
            {
                Content = new TextBlock { Text = opt.Label, TextTrimming = TextTrimming.CharacterEllipsis },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Height = 34,
                MinWidth = compact ? 44 : 0,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                FontSize = 13,
                BorderThickness = new Thickness(1),
                IsEnabled = !item.Disabled
            };
            ToolTip.SetTip(btn, opt.Label);
            btn.Click += async (_, _) =>
            {
                if (_suppressEvents) return;
                ApplyVisuals(opt.Value);
                await RaiseAsync(pluginId, menuId, item.Key, "change", opt.Value.Clone());
            };
            panel.Children.Add(btn);
            buttons.Add(btn);
        }

        ApplyVisuals(initial);
        _updaters[item.Key] = v => ApplyVisuals(v);
        return panel;
    }

    // ---------------- 按钮与链接 ----------------

    private Button CreateButton(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var label = new TextBlock
        {
            Text = initial is { ValueKind: JsonValueKind.String } s ? s.GetString() : item.Label,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var btn = new Button { Content = label, IsEnabled = !item.Disabled, MinWidth = 0 };
        // 按钮图标（section_header）：图标在文字前，颜色跟随按钮文字
        if (UiIcons.IsKnown(item.Icon))
        {
            btn.Content = null; // 文字先从按钮上取下，再放进图标 + 文字的面板
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(UiIcons.CreateFollowingForeground(item.Icon, 15, btn)!);
            content.Children.Add(label);
            label.VerticalAlignment = VerticalAlignment.Center;
            btn.Content = content;
        }

        if (item.Primary)
        {
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btn.HorizontalContentAlignment = HorizontalAlignment.Center;
            btn.VerticalContentAlignment = VerticalAlignment.Center;
            btn.Height = 40;
            btn.CornerRadius = new CornerRadius(8);
            btn.FontSize = 14;
            btn.FontWeight = FontWeight.SemiBold;
        }

        bool danger = item.Danger;
        string? style = item.Style;
        void ApplyButtonTheme()
        {
            if (ButtonFill(danger, style, item.Primary) is { } fill)
            {
                btn.Background = Brush(fill);
                btn.Foreground = Brush(Colors.White);
                btn.ClearValue(TemplatedControl.BorderBrushProperty);
                btn.ClearValue(TemplatedControl.BorderThicknessProperty);
            }
            else if (string.Equals(style, UiItemStyles.Outline, StringComparison.OrdinalIgnoreCase))
            {
                btn.Background = Brushes.Transparent;
                btn.BorderBrush = Brush(OutlineBorder);
                btn.BorderThickness = new Thickness(1);
                btn.Foreground = Brush(TextNormal);
            }
            else if (string.Equals(style, UiItemStyles.Ghost, StringComparison.OrdinalIgnoreCase))
            {
                btn.Background = Brushes.Transparent;
                btn.BorderBrush = Brushes.Transparent;
                btn.BorderThickness = new Thickness(0);
                btn.Foreground = Brush(TextNormal);
            }
            else
            {
                btn.ClearValue(TemplatedControl.BackgroundProperty);
                btn.ClearValue(TemplatedControl.ForegroundProperty);
                btn.ClearValue(TemplatedControl.BorderBrushProperty);
                btn.ClearValue(TemplatedControl.BorderThicknessProperty);
            }
        }

        ApplyButtonTheme();
        if (!item.Primary) KeepButtonWidth(pluginId, menuId, item.Key, btn);

        ContextMenu? popupMenu = null;
        void ApplyMenu(JsonElement? menuEl)
        {
            if (menuEl is { ValueKind: JsonValueKind.Array } arr && arr.GetArrayLength() > 0)
            {
                var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
                foreach (var mi in ScreenLayoutView.BuildMenuItems(arr, itemId =>
                {
                    menu.Close();
                    _ = RaiseAsync(pluginId, menuId, item.Key, "menu", JsonSerializer.SerializeToElement(itemId));
                }))
                {
                    menu.Items.Add(mi);
                }
                popupMenu = menu;
                btn.ContextMenu = menu;
            }
            else
            {
                popupMenu = null;
                btn.ContextMenu = null;
            }
        }
        ApplyMenu(item.Menu);

        btn.Click += async (_, _) =>
        {
            if (popupMenu is not null)
            {
                popupMenu.Open(btn);
                return;
            }
            await RaiseAsync(pluginId, menuId, item.Key, "click", null);
        };
        RegisterAnchor(item.Key, btn);
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.String)
            {
                label.Text = v.GetString() ?? item.Label;
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                if (v.TryGetProperty("label", out var lbl) && lbl.ValueKind == JsonValueKind.String)
                    label.Text = lbl.GetString() ?? item.Label;
                if (v.TryGetProperty("disabled", out var dis))
                    btn.IsEnabled = dis.ValueKind != JsonValueKind.True;
                bool restyle = false;
                if (v.TryGetProperty("danger", out var dng))
                {
                    danger = dng.ValueKind == JsonValueKind.True;
                    restyle = true;
                }
                if (v.TryGetProperty("style", out var sty))
                {
                    style = sty.ValueKind == JsonValueKind.String ? sty.GetString() : null;
                    restyle = true;
                }
                if (v.TryGetProperty("menu", out var menuProp)) ApplyMenu(menuProp);
                if (restyle) ApplyButtonTheme();
            }
        };
        if (initial is { ValueKind: JsonValueKind.Object } initObj) _updaters[item.Key](initObj);
        return btn;
    }

    /// <summary>各按钮出现过的最大宽度（键为插件 / 页面 / 按钮 key，跨页面重建保留，只在界面线程读写）。</summary>
    private static readonly Dictionary<string, double> ButtonWidths = new(StringComparer.Ordinal);

    /// <summary>
    /// 按钮文字变化（如“分享文件”↔“收起”“下载中 45%”）时宽度只增不减，旁边的按钮不会因此左右移动；
    /// 文字居中。页面重建后同一按钮沿用之前的宽度。
    /// </summary>
    private static void KeepButtonWidth(string pluginId, string menuId, string key, Button btn)
    {
        string id = $"{pluginId}\n{menuId}\n{key}";
        btn.HorizontalContentAlignment = HorizontalAlignment.Center;
        if (ButtonWidths.TryGetValue(id, out var known)) btn.MinWidth = known;
        btn.SizeChanged += (_, e) =>
        {
            double w = Math.Ceiling(e.NewSize.Width);
            if (btn.HorizontalAlignment == HorizontalAlignment.Stretch || w <= 0 || w > 360) return;
            if (ButtonWidths.TryGetValue(id, out var max) && max >= w) return;
            ButtonWidths[id] = w;
            btn.MinWidth = w;
        };
    }

    /// <summary>
    /// 按钮底色：<c>danger: true</c> 红色优先（旧插件只设 danger）；其次 <c>style</c>（success 绿色 / accent 蓝色 / danger 红色）；
    /// 再次 primary 蓝色；都没有时为 null（主题默认样式）。未知的 style 按未设置处理。
    /// </summary>
    internal static Color? ButtonFill(bool danger, string? style, bool primary)
    {
        if (danger) return DangerColor;
        return style switch
        {
            UiItemStyles.Success => SuccessButtonColor,
            UiItemStyles.Accent => Accent,
            UiItemStyles.Danger => DangerColor,
            _ => primary ? Accent : null
        };
    }

    private Control CreateButtonGroup(string pluginId, string menuId, UiItem item)
    {
        var panel = new FlowPanel { ColumnSpacing = 8, RowSpacing = 8 };
        var buttons = new List<Button>();
        foreach (var opt in item.Options ?? [])
        {
            var btn = new Button
            {
                Content = new TextBlock { Text = opt.Label, TextTrimming = TextTrimming.CharacterEllipsis },
                MinWidth = 0,
                IsEnabled = !item.Disabled
            };
            btn.Click += async (_, _) => await RaiseAsync(pluginId, menuId, item.Key, "click", opt.Value.Clone());
            buttons.Add(btn);
            panel.Children.Add(btn);
        }
        _updaters[item.Key] = v =>
        {
            // { "disabled": true } 或 { "disabled": ["value1", ...] }
            if (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty("disabled", out var dis)) return;
            var options = item.Options ?? [];
            for (int i = 0; i < buttons.Count; i++)
            {
                bool off = dis.ValueKind == JsonValueKind.True ||
                           (dis.ValueKind == JsonValueKind.Array && dis.EnumerateArray().Any(e => e.ToString() == options[i].Value.ToString()));
                buttons[i].IsEnabled = !off;
            }
        };
        return panel;
    }

    private Control CreateLink(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        string text = initial is { ValueKind: JsonValueKind.String } s ? s.GetString() ?? item.Url ?? Tr("打开", "Open") : item.Url ?? Tr("打开", "Open");
        var label = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
        var link = new HyperlinkButton { Content = label, Padding = new Thickness(0), MinWidth = 0, IsEnabled = !item.Disabled };
        if (!string.IsNullOrWhiteSpace(item.Url)) ToolTip.SetTip(link, item.Url);
        link.Click += async (_, _) =>
        {
            // 只打开 http/https 地址，防止插件借此启动本地程序
            if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                PlatformShell.OpenUrl(uri.AbsoluteUri);
            }
            await RaiseAsync(pluginId, menuId, item.Key, "click", null);
        };
        _updaters[item.Key] = v => label.Text = FormatJsonValue(v);
        return link;
    }

    // ---------------- 展示类控件 ----------------

    private TextBlock CreateStatusText(UiItem item, JsonElement? initial)
    {
        var tb = WrapText(FormatJsonValue(initial), 13.5, TextSecondary);
        tb.VerticalAlignment = VerticalAlignment.Center;
        _updaters[item.Key] = v => tb.Text = FormatJsonValue(v);
        return tb;
    }

    private Control CreateText(UiItem item, JsonElement? initial)
    {
        var stack = new StackPanel { Spacing = 4 };
        Color textColor = item.Severity is null ? TextSecondary : SeverityColor(item.Severity);
        if (!string.IsNullOrWhiteSpace(item.Label))
        {
            var titleText = new TextBlock
            {
                Text = item.Label,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(item.Severity is null ? TextNormal : textColor),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (UiIcons.Create(item.Icon, 15, Brush(item.Severity is null ? TextNormal : textColor)) is { } icon)
            {
                icon.VerticalAlignment = VerticalAlignment.Center;
                stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { icon, titleText } });
            }
            else
            {
                stack.Children.Add(titleText);
            }
        }
        string initialBody = initial is null ? item.Subtitle ?? string.Empty : FormatJsonValue(initial);
        var body = SelectableText(initialBody, 13, textColor);
        body.LineHeight = 20;
        body.IsVisible = !string.IsNullOrEmpty(initialBody) || string.IsNullOrWhiteSpace(item.Label);
        stack.Children.Add(body);
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.Object)
            {
                if (v.TryGetProperty("text", out var tv))
                {
                    body.Text = FormatJsonValue(tv);
                    body.IsVisible = !string.IsNullOrEmpty(body.Text) || string.IsNullOrWhiteSpace(item.Label);
                }
                if (v.TryGetProperty("severity", out var sv) && sv.ValueKind == JsonValueKind.String)
                    body.Foreground = Brush(SeverityColor(sv.GetString()));
            }
            else
            {
                body.Text = FormatJsonValue(v);
                body.IsVisible = !string.IsNullOrEmpty(body.Text) || string.IsNullOrWhiteSpace(item.Label);
            }
        };
        return stack;
    }

    /// <summary>提示条（原版 InfoBar 的自绘版本）：按 severity 着色的图标、标题与内容，内容自动换行。</summary>
    private Control CreateAlert(UiItem item, JsonElement? initial)
    {
        string? title = item.Label;
        string? message = initial is { ValueKind: JsonValueKind.String } s ? s.GetString() : item.Subtitle;
        string? severity = item.Severity;

        var glyph = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            Foreground = Brush(Color.FromArgb(255, 17, 17, 20)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var icon = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
            Child = glyph
        };
        var text = new TextBlock
        {
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            LineHeight = 20
        };
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var bar = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            MinHeight = 46,
            Child = grid
        };

        void Refresh()
        {
            var c = AlertColor(severity);
            bar.Background = Brush(Color.FromArgb(36, c.R, c.G, c.B));
            bar.BorderBrush = Brush(Color.FromArgb(90, c.R, c.G, c.B));
            icon.Background = Brush(c);
            glyph.Text = AlertGlyph(severity);

            // 标题加粗，内容紧随其后，放不下时自然换行
            var inlines = new InlineCollection();
            if (!string.IsNullOrEmpty(title))
            {
                inlines.Add(new Run(title) { FontWeight = FontWeight.SemiBold, Foreground = Brush(TextTitle) });
            }
            if (!string.IsNullOrEmpty(message))
            {
                inlines.Add(new Run(inlines.Count > 0 ? "  " + message : message) { Foreground = Brush(TextBody) });
            }
            text.Inlines = inlines;
        }

        void Apply(JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.String)
            {
                message = v.GetString();
                Refresh();
                return;
            }
            if (v.ValueKind != JsonValueKind.Object) return;
            if (v.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) title = t.GetString();
            if (v.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
            if (v.TryGetProperty("severity", out var sev) && sev.ValueKind == JsonValueKind.String) severity = sev.GetString();
            if (v.TryGetProperty("visible", out var vis)) bar.IsVisible = vis.ValueKind != JsonValueKind.False;
            Refresh();
        }

        Refresh();
        if (initial is { ValueKind: JsonValueKind.Object } o) Apply(o);
        _updaters[item.Key] = Apply;
        return bar;
    }

    private Control CreateBadge(UiItem item, JsonElement? initial)
    {
        var text = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var pill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 3, 10, 3),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = text
        };
        void Apply(string? label, string? severity)
        {
            var c = SeverityColor(severity);
            text.Text = label ?? string.Empty;
            text.Foreground = Brush(c);
            pill.Background = Brush(Color.FromArgb(40, c.R, c.G, c.B));
            pill.BorderBrush = Brush(Color.FromArgb(110, c.R, c.G, c.B));
        }
        void Update(JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.Object)
            {
                Apply(v.TryGetProperty("text", out var t) ? t.ToString() : text.Text,
                      v.TryGetProperty("severity", out var s) ? s.GetString() : item.Severity);
                // { visible: false } 隐藏徽标（如“0 个待下载”时）
                if (v.TryGetProperty("visible", out var vis)) pill.IsVisible = vis.ValueKind != JsonValueKind.False;
            }
            else
            {
                Apply(FormatJsonValue(v), item.Severity);
            }
        }
        if (initial is { } init) Update(init);
        else Apply(item.Placeholder ?? "-", item.Severity);
        _updaters[item.Key] = Update;
        return pill;
    }

    private Control CreateProgress(UiItem item, JsonElement? initial)
    {
        var bar = new ProgressBar { Minimum = 0, Maximum = item.Max ?? 100, VerticalAlignment = VerticalAlignment.Center, MinWidth = 120 };
        var text = new TextBlock { FontSize = 12.5, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center, MinWidth = 40, TextAlignment = TextAlignment.Right };
        void Update(JsonElement? v)
        {
            double? value = null;
            string? label = null;
            if (v is { ValueKind: JsonValueKind.Number } n) value = n.GetDouble();
            else if (v is { ValueKind: JsonValueKind.Object } o)
            {
                if (o.TryGetProperty("value", out var pv) && pv.ValueKind == JsonValueKind.Number) value = pv.GetDouble();
                if (o.TryGetProperty("text", out var pt) && pt.ValueKind == JsonValueKind.String) label = pt.GetString();
            }
            bar.IsIndeterminate = value is null or < 0;
            if (value is >= 0) bar.Value = Math.Min(value.Value, bar.Maximum);
            text.Text = label ?? (value is >= 0 ? $"{value.Value / bar.Maximum * 100:0}%" : string.Empty);
        }
        Update(initial);
        _updaters[item.Key] = v => Update(v);

        var grid = new Grid { ColumnSpacing = 10, MinWidth = 220 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.Children.Add(bar);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private Control CreateImage(string pluginId, UiItem item, JsonElement? initial)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            MaxHeight = item.Max ?? 240,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        void Load(JsonElement? v)
        {
            // base64 或 asset:id；连续刷新时只显示最后一次下发的图片
            if (v is not { ValueKind: JsonValueKind.String } s || string.IsNullOrWhiteSpace(s.GetString())) return;
            LoadImageInto(pluginId, s.GetString()!, 0, image);
        }
        Load(initial);
        _updaters[item.Key] = v => Load(v);
        return new LabeledRow(CreateLabel(item), image) { AlwaysStacked = true, StretchControl = true };
    }

    private Control CreateKeyValue(UiItem item, JsonElement? initial)
    {
        var panel = new UniformWrapPanel { MinItemWidth = 200, ColumnSpacing = 16, RowSpacing = 12 };
        void Rebuild(JsonElement? v)
        {
            panel.Children.Clear();
            foreach (var (label, value, _, _) in ParseEntries(v))
            {
                var cell = new StackPanel { Spacing = 2 };
                cell.Children.Add(WrapText(label, 12, TextSecondary));
                cell.Children.Add(SelectableText(value, 13.5, TextNormal));
                panel.Children.Add(cell);
            }
        }
        Rebuild(initial);
        _updaters[item.Key] = v => Rebuild(v);
        return WithOptionalHeader(item, panel);
    }

    private Control CreateStats(UiItem item, JsonElement? initial)
    {
        var panel = new UniformWrapPanel { MinItemWidth = 150, ColumnSpacing = 10, RowSpacing = 10 };
        void Rebuild(JsonElement? v)
        {
            panel.Children.Clear();
            foreach (var (label, value, sub, severity) in ParseEntries(v))
            {
                var cell = new StackPanel { Spacing = 4 };
                cell.Children.Add(WrapText(label, 12, TextSecondary));
                cell.Children.Add(new TextBlock
                {
                    Text = value,
                    FontSize = 20,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush(severity is null ? TextTitle : SeverityColor(severity)),
                    TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrEmpty(sub)) cell.Children.Add(WrapText(sub, 11.5, TextMuted));
                panel.Children.Add(new Border
                {
                    Background = Brush(PaneBackground),
                    BorderBrush = Brush(PaneBorder),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(14, 12, 14, 12),
                    Child = cell
                });
            }
        }
        Rebuild(initial);
        _updaters[item.Key] = v => Rebuild(v);
        return WithOptionalHeader(item, panel);
    }

    private static FlowPanel NewCardLegend() => new()
    {
        ColumnSpacing = 14, RowSpacing = 6, IsVisible = false, VerticalAlignment = VerticalAlignment.Center
    };

    private static Control WithOptionalHeader(UiItem item, Control content)
    {
        if (string.IsNullOrWhiteSpace(item.Label) && string.IsNullOrWhiteSpace(item.Subtitle)) return content;
        return new LabeledRow(CreateLabel(item), content) { AlwaysStacked = true, StretchControl = true, StackSpacing = 8 };
    }

    private static IEnumerable<(string Label, string Value, string? Sub, string? Severity)> ParseEntries(JsonElement? v)
    {
        if (v is not { ValueKind: JsonValueKind.Array } arr) yield break;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            yield return (
                e.TryGetProperty("label", out var l) ? FormatJsonValue(l) : string.Empty,
                e.TryGetProperty("value", out var val) ? FormatJsonValue(val) : "-",
                e.TryGetProperty("sub", out var s) ? FormatJsonValue(s) : null,
                e.TryGetProperty("severity", out var sev) && sev.ValueKind == JsonValueKind.String ? sev.GetString() : null);
        }
    }

    private Control CreateChart(UiItem item, JsonElement? initial)
    {
        var chart = new TrafficChartView(item, initial, fill: InFillSlot);
        _updaters[item.Key] = v => chart.Update(v);
        return chart.Root;
    }

    private Control CreateScreenLayout(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        // 在填充分组（fill）里占满剩余高度，像设计工具的画布一样随窗口上下撑满
        var view = new ScreenLayoutView(item, initial, (action, value) => RaiseAsync(pluginId, menuId, item.Key, action, value), fill: InFillSlot);
        _updaters[item.Key] = v => view.Update(v);
        return WithOptionalHeader(item, view.Root);
    }

    // ---------------- 视觉源选择器 ----------------

    private Control CreateSourcePicker(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        // 填充分组（fill）里：页签行固定，卡片区占满剩余高度并在内部滚动；否则卡片区最高 370
        bool fillHeight = _fillDepth > 0;
        Panel root = fillHeight ? new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12 } : new StackPanel { Spacing = 12 };

        string activeTab = string.IsNullOrWhiteSpace(item.ActiveTab) ? "window" : item.ActiveTab!;
        string? selectedId = initial is { ValueKind: JsonValueKind.String } sel ? sel.GetString() : null;
        var currentCards = item.Cards ?? [];

        var tabs = item.Tabs is { Count: > 0 }
            ? item.Tabs
            :
            [
                new UiSelectOption { Label = Tr("程序", "App"), Value = JsonSerializer.SerializeToElement("window") },
                new UiSelectOption { Label = Tr("屏幕", "Screen"), Value = JsonSerializer.SerializeToElement("fullscreen") }
            ];

        var tabPanel = new FlowPanel { ColumnSpacing = 18, RowSpacing = 4 };
        var tabVisuals = new List<(string Val, TextBlock Text, Border Indicator)>();

        void UpdateTabVisuals()
        {
            foreach (var (val, text, indicator) in tabVisuals)
            {
                bool active = string.Equals(val, activeTab, StringComparison.OrdinalIgnoreCase);
                text.Foreground = Brush(active ? Color.FromArgb(255, 249, 250, 251) : TextSecondary);
                text.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
                indicator.IsVisible = active;
            }
        }

        foreach (var t in tabs)
        {
            string tabVal = t.Value.ValueKind == JsonValueKind.String ? (t.Value.GetString() ?? "window") : t.Value.ToString();
            var tabStack = new StackPanel { Spacing = 5 };
            var tabText = new TextBlock { Text = t.Label, FontSize = 14 };
            var indicator = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = Brush(Accent) };
            tabStack.Children.Add(tabText);
            tabStack.Children.Add(indicator);

            var tabBtn = new Button
            {
                Content = tabStack,
                Background = Brush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 2)
            };
            tabBtn.Click += async (_, _) =>
            {
                if (_suppressEvents) return;
                activeTab = tabVal;
                UpdateTabVisuals();
                await RaiseAsync(pluginId, menuId, item.Key, "tab", t.Value.Clone());
            };
            tabVisuals.Add((tabVal, tabText, indicator));
            tabPanel.Children.Add(tabBtn);
        }
        UpdateTabVisuals();

        var refreshBtn = UiIcons.IconButton(UiIconNames.Refresh, Tr("刷新", "Refresh"), bordered: false, size: 32);
        refreshBtn.Click += async (_, _) => await RaiseAsync(pluginId, menuId, item.Key, "refresh", null);
        root.Children.Add(new LabeledRow(tabPanel, refreshBtn) { LabelMinWidth = 100, MinRowHeight = 32, Spacing = 12 });

        // 卡片每张至少 150px，列数随宽度自动调整
        var cardPanel = new UniformWrapPanel { MinItemWidth = 150, ColumnSpacing = 12, RowSpacing = 12 };
        var cardScroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = fillHeight ? double.PositiveInfinity : 370,
            MinHeight = fillHeight ? 160 : 200,
            Content = cardPanel
        };
        Grid.SetRow(cardScroller, 1);
        root.Children.Add(cardScroller);

        var cardVisuals = new List<(string Id, Border CardBorder, TextBlock TitleText)>();

        void UpdateSelectionVisuals()
        {
            foreach (var (cid, border, titleTb) in cardVisuals)
            {
                bool isSel = string.Equals(cid, selectedId, StringComparison.OrdinalIgnoreCase);
                border.BorderBrush = Brush(isSel ? Accent : Color.FromArgb(255, 52, 52, 61));
                border.BorderThickness = new Thickness(isSel ? 2 : 1);
                border.Background = Brush(isSel ? Color.FromArgb(255, 30, 41, 59) : Color.FromArgb(255, 34, 34, 40));
                titleTb.Foreground = Brush(isSel ? Colors.White : TextBody);
            }
        }

        void RebuildCards(List<UiSourceCard> cards)
        {
            cardPanel.Children.Clear();
            cardVisuals.Clear();

            if (cards.Count == 0)
            {
                var empty = WrapText(Tr("暂无可捕获的窗口，请打开目标程序后点击右上角“刷新”", "No windows to capture. Open the app you want, then click \"Refresh\" at the top right"), 13, TextMuted);
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                empty.TextAlignment = TextAlignment.Center;
                empty.Margin = new Thickness(12, 60, 12, 60);
                cardPanel.MaxColumns = 1;
                cardPanel.Children.Add(empty);
                return;
            }
            cardPanel.MaxColumns = int.MaxValue;

            foreach (var card in cards)
            {
                var cardBorder = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(6), BorderThickness = new Thickness(1) };
                ToolTip.SetTip(cardBorder, string.IsNullOrWhiteSpace(card.Subtitle) ? card.Title : $"{card.Title}\n{card.Subtitle}");

                var cardStack = new StackPanel { Spacing = 6 };
                var thumbGrid = new Grid();
                var fallbackLabel = new TextBlock
                {
                    Text = card.Title,
                    FontSize = 11.5,
                    Foreground = Brush(TextMuted),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(8),
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 2
                };
                var img = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                thumbGrid.Children.Add(fallbackLabel);
                thumbGrid.Children.Add(img);
                // 缩略图占满卡片宽度，高度按图片比例（没有图时 16:9），不留黑边
                var thumbBox = new AspectBox
                {
                    Child = new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Background = Brush(Color.FromArgb(255, 17, 17, 20)),
                        ClipToBounds = true,
                        Child = thumbGrid
                    }
                };
                cardStack.Children.Add(thumbBox);

                if (!string.IsNullOrWhiteSpace(card.ThumbnailBase64))
                {
                    LoadThumbnail(pluginId, img, fallbackLabel, card.ThumbnailBase64!, thumbBox);
                }

                var titleTb = new TextBlock
                {
                    Text = card.Title,
                    FontSize = 12.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1
                };
                cardStack.Children.Add(titleTb);
                cardBorder.Child = cardStack;

                cardBorder.Tapped += async (_, _) =>
                {
                    if (_suppressEvents) return;
                    selectedId = card.Id;
                    UpdateSelectionVisuals();
                    await RaiseAsync(pluginId, menuId, item.Key, "select", JsonSerializer.SerializeToElement(card.Id));
                };

                cardPanel.Children.Add(cardBorder);
                cardVisuals.Add((card.Id, cardBorder, titleTb));
            }

            UpdateSelectionVisuals();
        }

        RebuildCards(currentCards);

        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.String)
            {
                selectedId = v.GetString();
                UpdateSelectionVisuals();
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                var state = v.Deserialize<UiSourcePickerState>();
                if (state is null) return;
                if (!string.IsNullOrWhiteSpace(state.ActiveTab))
                {
                    activeTab = state.ActiveTab!;
                    UpdateTabVisuals();
                }
                if (state.SelectedId is not null) selectedId = state.SelectedId;
                if (state.Cards is not null) RebuildCards(state.Cards);
                else UpdateSelectionVisuals();
            }
        };

        return root;
    }

    /// <summary>在后台线程解码缩略图（宽 480 像素，base64 或 asset:id），完成后回到界面线程显示并隐藏占位文字。</summary>
    private static void LoadThumbnail(string pluginId, Image image, TextBlock? fallbackLabel, string source, AspectBox? box = null) =>
        LoadImageInto(pluginId, source, 480, image, bmp =>
        {
            if (box is not null && bmp.Size.Height > 0) box.Aspect = bmp.Size.Width / bmp.Size.Height;
            if (fallbackLabel is not null) fallbackLabel.IsVisible = false;
        });

    private static Bitmap DecodeBitmap(string base64, int? decodeWidth)
    {
        byte[] bytes = Convert.FromBase64String(base64);
        using var ms = new MemoryStream(bytes);
        return decodeWidth is int width ? Bitmap.DecodeToWidth(ms, width) : new Bitmap(ms);
    }

    // ---------------- 卡片列表 ----------------

    private const int CardListPageSize = 50;

    /// <summary>
    /// 卡片列表（主程序 ≥ 1.4.0）：每张卡片左侧有一条 accent 色边，包含标题、标签、说明、正文预览、缩略图与操作按钮。
    /// 刷新时按卡片 id 复用未变化的卡片；一次显示 50 张，其余点击“显示更多”展开，数量再多也不卡顿。
    /// value 为卡片数组，或 { cards: [...], legend: [{ label, color }] }。
    /// </summary>
    private Control CreateCardList(string pluginId, string menuId, UiItem item, JsonElement? initial, FlowPanel? headerLegend)
    {
        var actions = item.RowActions ?? [];
        var root = new StackPanel { Spacing = 10 };
        var legendPanel = headerLegend ?? NewCardLegend();
        var placeholder = WrapText(string.IsNullOrWhiteSpace(item.Placeholder) ? Tr("暂无内容", "Nothing here yet") : item.Placeholder!, 13, TextMuted);
        placeholder.Margin = new Thickness(4, 4, 4, 4);
        var listPanel = new StackPanel { Spacing = 8 };
        var moreText = new TextBlock { FontSize = 13 };
        var moreButton = new Button
        {
            Content = moreText,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsVisible = false
        };
        if (headerLegend is null) root.Children.Add(legendPanel);
        root.Children.Add(placeholder);
        root.Children.Add(listPanel);
        root.Children.Add(moreButton);

        var cache = new Dictionary<string, (string Signature, Control Element)>(StringComparer.Ordinal);
        List<JsonElement> cards = [];
        int visibleCount = CardListPageSize;
        string legendSignature = string.Empty;

        Control BuildCard(JsonElement card, string id)
        {
            Color accent = ParseColor(GetJsonString(card, "accent")) ?? TextMuted;
            var content = new StackPanel { Spacing = 4 };

            var header = new FlowPanel { ColumnSpacing = 8, RowSpacing = 4 };
            if (GetJsonString(card, "title") is { Length: > 0 } title)
            {
                header.Children.Add(new TextBlock
                {
                    Text = title,
                    FontSize = 13.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush(TextTitle),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            if (GetJsonString(card, "tag") is { Length: > 0 } tag)
            {
                header.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(8, 1, 8, 2),
                    Background = Brush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
                    BorderBrush = Brush(Color.FromArgb(110, accent.R, accent.G, accent.B)),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = tag, FontSize = 11.5, Foreground = Brush(accent) }
                });
            }
            if (header.Children.Count > 0) content.Children.Add(header);

            if (GetJsonString(card, "subtitle") is { Length: > 0 } subtitle)
            {
                content.Children.Add(WrapText(subtitle, 11.5, TextSecondary));
            }
            string? cardAction = string.IsNullOrWhiteSpace(item.CardAction) ? null : item.CardAction;
            if (GetJsonString(card, "text") is { Length: > 0 } text)
            {
                TextBlock textBlock = cardAction is not null
                    ? new TextBlock()
                    : new SelectableTextBlock();
                textBlock.Text = text;
                textBlock.FontSize = 13;
                textBlock.Foreground = Brush(TextBody);
                textBlock.TextWrapping = TextWrapping.Wrap;
                textBlock.TextTrimming = TextTrimming.CharacterEllipsis;
                textBlock.MaxLines = item.Max is >= 1 ? (int)item.Max.Value : 4;
                textBlock.Margin = new Thickness(0, content.Children.Count > 0 ? 2 : 0, 0, 0);
                content.Children.Add(textBlock);
            }
            if ((GetJsonString(card, "image") ?? GetJsonString(card, "image_base64")) is { Length: > 0 } imageSource)
            {
                var img = new Image { Stretch = Stretch.Uniform, MaxHeight = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, content.Children.Count > 0 ? 4 : 0, 0, 0) };
                LoadThumbnail(pluginId, img, null, imageSource);
                content.Children.Add(img);
            }

            var buttons = new FlowPanel { ColumnSpacing = 6, RowSpacing = 6, AlignRight = true };
            foreach (var act in actions)
            {
                if (!RowActionVisible(act, key => card.TryGetProperty(key, out var v) ? v : null)) continue;
                var btn = new Button
                {
                    Content = new TextBlock { Text = act.Label, TextTrimming = TextTrimming.CharacterEllipsis },
                    Padding = new Thickness(10, 4, 10, 4),
                    FontSize = 12,
                    MinWidth = 0,
                    Tag = act.Id
                };
                if (string.Equals(act.Style, UiItemStyles.Icon, StringComparison.OrdinalIgnoreCase) && UiIcons.IsKnown(act.Icon))
                {
                    // 只显示图标（2.2.8 起）：文字作悬停提示
                    btn.Content = UiIcons.CreateFollowingForeground(act.Icon, 15, btn);
                    btn.Width = 30;
                    btn.Height = 28;
                    btn.Padding = new Thickness(0);
                    btn.HorizontalContentAlignment = HorizontalAlignment.Center;
                    btn.VerticalContentAlignment = VerticalAlignment.Center;
                    ToolTip.SetTip(btn, act.Label);
                    Avalonia.Automation.AutomationProperties.SetName(btn, act.Label);
                }
                btn.Click += async (_, _) => await _onUiAction(pluginId, menuId, new EventUiActionParams
                {
                    MenuId = menuId,
                    Key = item.Key,
                    Action = act.Id,
                    RowId = id
                });
                buttons.Children.Add(btn);
            }

            var body = new LabeledRow(content, buttons)
            {
                LabelMinWidth = 200,
                MinRowHeight = 0,
                Spacing = 12,
                StackSpacing = 8,
                Margin = new Thickness(12, 10, 12, 10)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(4)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
            grid.Children.Add(new Border { Background = Brush(accent), CornerRadius = new CornerRadius(7, 0, 0, 7) });
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);

            var border = new Border
            {
                Background = Brush(PaneBackground),
                BorderBrush = Brush(PaneBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Child = grid
            };
            if (cardAction is not null)
            {
                border.Cursor = new Cursor(StandardCursorType.Hand);
                bool pressed = false;
                static bool IsInsideButton(object? source, Visual stopAt)
                {
                    for (var v = source as Visual; v is not null && !ReferenceEquals(v, stopAt); v = v.GetVisualParent())
                    {
                        if (v is Button) return true;
                    }
                    return false;
                }
                border.PointerEntered += (_, _) =>
                {
                    if (!pressed)
                    {
                        border.Background = Brush(CardBackground);
                        border.BorderBrush = Brush(ControlBorder);
                    }
                };
                border.PointerExited += (_, _) =>
                {
                    pressed = false;
                    border.Background = Brush(PaneBackground);
                    border.BorderBrush = Brush(PaneBorder);
                };
                border.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed || IsInsideButton(e.Source, border)) return;
                    pressed = true;
                    border.Background = Brush(ControlBackground);
                    border.BorderBrush = Brush(AccentBorder);
                };
                border.PointerReleased += async (_, e) =>
                {
                    if (!pressed) return;
                    pressed = false;
                    bool over = border.IsPointerOver;
                    border.Background = Brush(over ? CardBackground : PaneBackground);
                    border.BorderBrush = Brush(over ? ControlBorder : PaneBorder);
                    if (!over || e.InitialPressMouseButton != MouseButton.Left || IsInsideButton(e.Source, border)) return;
                    await _onUiAction(pluginId, menuId, new EventUiActionParams
                    {
                        MenuId = menuId,
                        Key = item.Key,
                        Action = cardAction,
                        RowId = id
                    });
                };
            }
            return border;
        }

        void RenderCards()
        {
            var wanted = new List<Control>();
            var kept = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < cards.Count && wanted.Count < visibleCount; i++)
            {
                string id = GetJsonString(cards[i], "id") ?? $"#{i}";
                if (!kept.Add(id)) continue; // 重复 id 只显示第一张
                string signature = cards[i].GetRawText();
                if (!cache.TryGetValue(id, out var entry) || entry.Signature != signature)
                {
                    entry = (signature, BuildCard(cards[i], id));
                    cache[id] = entry;
                }
                wanted.Add(entry.Element);
            }
            foreach (var stale in cache.Keys.Where(k => !kept.Contains(k)).ToList()) cache.Remove(stale);

            bool unchanged = listPanel.Children.Count == wanted.Count &&
                             wanted.Select((e, i) => ReferenceEquals(listPanel.Children[i], e)).All(same => same);
            if (!unchanged)
            {
                listPanel.Children.Clear();
                foreach (var el in wanted) listPanel.Children.Add(el);
            }

            int rest = cards.Count - wanted.Count;
            placeholder.IsVisible = cards.Count == 0;
            moreButton.IsVisible = rest > 0;
            moreText.Text = Tr($"显示更多（还有 {rest} 条）", $"Show more ({rest} more)");
        }

        void RenderLegend(JsonElement? legend)
        {
            string signature = legend?.GetRawText() ?? string.Empty;
            if (signature == legendSignature) return;
            legendSignature = signature;
            legendPanel.Children.Clear();
            if (legend is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    var entry = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    entry.Children.Add(new Border
                    {
                        Width = 4,
                        Height = 14,
                        CornerRadius = new CornerRadius(2),
                        VerticalAlignment = VerticalAlignment.Center,
                        Background = Brush(ParseColor(GetJsonString(e, "color")) ?? TextMuted)
                    });
                    entry.Children.Add(new TextBlock
                    {
                        Text = GetJsonString(e, "label") ?? string.Empty,
                        FontSize = 12,
                        Foreground = Brush(TextSecondary),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    legendPanel.Children.Add(entry);
                }
            }
            legendPanel.IsVisible = legendPanel.Children.Count > 0;
        }

        void Apply(JsonElement? v)
        {
            JsonElement? list = null;
            if (v is { ValueKind: JsonValueKind.Array } arr)
            {
                list = arr;
            }
            else if (v is { ValueKind: JsonValueKind.Object } obj)
            {
                if (obj.TryGetProperty("cards", out var c)) list = c;
                if (obj.TryGetProperty("legend", out var l)) RenderLegend(l);
            }
            if (list is { ValueKind: JsonValueKind.Array } cardsArr)
            {
                cards = cardsArr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone()).ToList();
            }
            RenderCards();
        }

        moreButton.Click += (_, _) =>
        {
            visibleCount += CardListPageSize;
            RenderCards();
        };

        Apply(initial);
        _updaters[item.Key] = v => Apply(v);
        return WithOptionalHeader(item, root);
    }

    /// <summary>行操作的 when_key / when_equals 条件：未设置时总是显示。</summary>
    private static bool RowActionVisible(UiRowAction act, Func<string, JsonElement?> getValue)
    {
        if (string.IsNullOrWhiteSpace(act.WhenKey) || act.WhenEquals is null) return true;
        return getValue(act.WhenKey) is { } actual &&
               string.Equals(actual.ToString(), act.WhenEquals.Value.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetJsonString(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null
            ? FormatJsonValue(v)
            : null;

    /// <summary>解析 #RRGGBB 或 #AARRGGBB。</summary>
    private static Color? ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex.Trim().TrimStart('#');
        if (!uint.TryParse(s, NumberStyles.HexNumber, null, out uint v)) return null;
        return s.Length switch
        {
            6 => Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v),
            8 => Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v),
            _ => null
        };
    }

    // ---------------- 表格 ----------------

    /// <summary>表格铺满可见宽度、从不左右滚动：操作列固定宽度，数据列平分剩余宽度，单元格过长时省略并在悬停时显示全文。</summary>
    private Control CreateTable(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var columns = item.Columns ?? [];
        var actions = item.RowActions ?? [];
        // 操作列固定宽度：各行按钮数量不同（受 when_key 控制）时，数据列仍与表头对齐。
        // 按钮按文字估算宽度（如“取消共享”四个字不再被截成“取消共…”），至少 64
        static double ActionWidth(string label) => Math.Max(64, label.Sum(ch => ch < 0x2E80 ? 7.5 : 13) + 20);
        double actionsWidth = actions.Count > 0 ? actions.Sum(a => ActionWidth(a.Label)) + (actions.Count - 1) * 6 : 0;
        var container = new StackPanel { Spacing = 6, Width = actionsWidth + 20 };
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = container
        };
        // 表头和各行用同一宽度分列（否则各自按内容分列而错位）：固定为可见宽度
        scroller.SizeChanged += (_, e) => container.Width = e.NewSize.Width;

        TextBlock Cell(string text, bool header)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = header ? 12 : 13,
                FontWeight = header ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = Brush(header ? TextSecondary : TextNormal),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0)
            };
            if (!header && text.Length > 8) ToolTip.SetTip(tb, text);
            return tb;
        }

        void RebuildRows(List<Dictionary<string, JsonElement>>? rows)
        {
            container.Children.Clear();

            var header = new Grid();
            for (int c = 0; c < columns.Count; c++)
            {
                header.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                var hText = Cell(columns[c].Label, true);
                Grid.SetColumn(hText, c);
                header.Children.Add(hText);
            }
            if (actions.Count > 0)
            {
                header.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(actionsWidth)));
                var opText = Cell(Tr("操作", "Actions"), true);
                Grid.SetColumn(opText, columns.Count);
                header.Children.Add(opText);
            }
            container.Children.Add(new Border
            {
                Padding = new Thickness(10, 6, 10, 6),
                Background = Brush(PaneBackground),
                CornerRadius = new CornerRadius(4),
                Child = header
            });

            if (rows is null || rows.Count == 0)
            {
                container.Children.Add(new TextBlock
                {
                    // 未指定时沿用旧版默认文字，保持已发布插件的显示不变
                    Text = string.IsNullOrWhiteSpace(item.Placeholder) ? Tr("暂无发现组网内同插件在线节点", "No online peers with this plugin found on the network") : item.Placeholder,
                    FontSize = 13,
                    Margin = new Thickness(10, 8, 10, 4),
                    Foreground = Brush(TextMuted),
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var row in rows)
            {
                var rowGrid = new Grid();
                for (int c = 0; c < columns.Count; c++)
                {
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                    var cell = Cell(row.TryGetValue(columns[c].Key, out var cellVal) ? FormatJsonValue(cellVal) : "-", false);
                    if (columns[c].TooltipKey is { } key && row.TryGetValue(key, out var detail))
                        ToolTip.SetTip(cell, FormatJsonValue(detail));
                    Grid.SetColumn(cell, c);
                    rowGrid.Children.Add(cell);
                }

                if (actions.Count > 0)
                {
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(actionsWidth)));
                    var actPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    string? rowId = row.TryGetValue("row_id", out var rid) ? FormatJsonValue(rid) : null;

                    foreach (var act in actions)
                    {
                        if (!RowActionVisible(act, key => row.TryGetValue(key, out var v) ? v : null)) continue;

                        var btn = new Button
                        {
                            Content = new TextBlock { Text = act.Label, TextTrimming = TextTrimming.CharacterEllipsis },
                            Padding = new Thickness(8, 4, 8, 4),
                            FontSize = 12,
                            MinWidth = 0,
                            MaxWidth = ActionWidth(act.Label)
                        };
                        ToolTip.SetTip(btn, act.Label);
                        btn.Click += async (_, _) => await _onUiAction(pluginId, menuId, new EventUiActionParams
                        {
                            MenuId = menuId,
                            Key = item.Key,
                            Action = act.Id,
                            RowId = rowId
                        });
                        actPanel.Children.Add(btn);
                    }
                    Grid.SetColumn(actPanel, columns.Count);
                    rowGrid.Children.Add(actPanel);
                }
                container.Children.Add(new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    BorderBrush = Brush(Color.FromArgb(255, 42, 42, 48)),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Child = rowGrid
                });
            }
        }

        List<Dictionary<string, JsonElement>>? initialRows = item.Rows;
        if (initial?.ValueKind == JsonValueKind.Array)
        {
            initialRows = initial.Value.Deserialize<List<Dictionary<string, JsonElement>>>();
        }
        RebuildRows(initialRows);

        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.Array)
            {
                RebuildRows(v.Deserialize<List<Dictionary<string, JsonElement>>>());
            }
        };

        return WithOptionalTableHeader(item, scroller);
    }

    private static Control WithOptionalTableHeader(UiItem item, Control table) =>
        string.IsNullOrWhiteSpace(item.Subtitle)
            ? table
            : new LabeledRow(WrapText(item.Subtitle!, 12, TextSecondary), table) { AlwaysStacked = true, StretchControl = true };

    // ---------------- 工具方法 ----------------

    private Task RaiseAsync(string pluginId, string menuId, string key, string action, JsonElement? value) =>
        _onUiAction(pluginId, menuId, new EventUiActionParams
        {
            MenuId = menuId,
            Key = key,
            Action = action,
            Value = value
        });

    /// <summary>NumericUpDown 使用 decimal：超出 decimal 范围或非有限值时取边界。</summary>
    private static decimal ToDecimal(double value)
    {
        if (double.IsNaN(value)) return 0m;
        if (value >= (double)decimal.MaxValue) return decimal.MaxValue;
        if (value <= (double)decimal.MinValue) return decimal.MinValue;
        return (decimal)value;
    }

    /// <summary>提示条颜色：与原版 InfoBar 的四种 severity 对应，未识别时按“信息”处理。</summary>
    private static Color AlertColor(string? severity) => severity?.ToLowerInvariant() switch
    {
        "success" => SuccessColor,
        "warning" => WarningColor,
        "error" => ErrorColor,
        _ => Accent
    };

    private static string AlertGlyph(string? severity) => severity?.ToLowerInvariant() switch
    {
        "success" => "✓",
        "warning" => "!",
        "error" => "✕",
        _ => "i"
    };

    private static Color SeverityColor(string? severity) => severity?.ToLowerInvariant() switch
    {
        "success" => SuccessColor,
        "warning" => WarningColor,
        "error" => ErrorColor,
        "info" => Accent,
        _ => TextSecondary
    };

    private static TextBlock WrapText(string text, double size, Color color) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Brush(color),
        TextWrapping = TextWrapping.Wrap
    };

    /// <summary>可选中复制的换行文字（原版 TextBlock.IsTextSelectionEnabled）。</summary>
    private static SelectableTextBlock SelectableText(string text, double size, Color color) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Brush(color),
        TextWrapping = TextWrapping.Wrap
    };

    private static SolidColorBrush Brush(Color c) => new(c);

    private static JsonElement? ResolveValue(UiItem item, Dictionary<string, JsonElement>? cachedValues)
    {
        if (cachedValues is not null && cachedValues.TryGetValue(item.Key, out var cached))
        {
            return cached;
        }
        return item.Value;
    }

    private static string FormatJsonValue(JsonElement? el)
    {
        if (el is null) return string.Empty;
        return el.Value.ValueKind switch
        {
            JsonValueKind.String => el.Value.GetString() ?? string.Empty,
            JsonValueKind.True => Tr("是", "Yes"),
            JsonValueKind.False => Tr("否", "No"),
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => el.Value.ToString()
        };
    }
}
