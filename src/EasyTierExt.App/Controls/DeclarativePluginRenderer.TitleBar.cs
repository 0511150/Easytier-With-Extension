using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 顶栏小标签（<see cref="UiFeatures.TitleChips"/>）与图标开关（<see cref="UiFeatures.IconToggle"/>）。
/// <list type="bullet">
/// <item><c>layout: "title"</c> 的分组：主窗口（<see cref="TitleBarSupported"/>）把其中的 <c>chips</c> 与小控件（<see cref="UiFeatures.TitleControls"/>：
/// 图标开关、<c>icon_button</c>、<c>button</c>、<c>select</c>，3.0.8 起还有 <c>number</c>）分别放在标题旁（<see cref="TitleBarStatus"/>）
/// 和顶栏右侧（<see cref="TitleBarContent"/>）。没有顶栏的宿主按原顺序显示在页面顶部。</item>
/// <item>带 <c>icon</c> 的 <c>switch</c> / <c>checkbox</c> 显示为图标按钮，关闭时右下角带叉号；相邻的图标开关与紧挨在前面的 <c>segmented</c> 排成一行。</item>
/// </list>
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    /// <summary>宿主窗口有顶栏可放插件小标签（主窗口）；为 false 时 <c>title</c> 分组显示在页面顶部。</summary>
    public bool TitleBarSupported { get; init; }

    internal NetworkStatusButton? NetworkButton { get; init; }

    private void BindNetworkAction(string pluginId, string menuId, UiItem? action, Dictionary<string, JsonElement>? cachedValues)
    {
        if (NetworkButton is not { } button) return;
        button.SetAction(null, null);
        if (action is null) return;
        RegisterAnchor(action.Key, button);
        void Update(JsonElement value)
        {
            string? tip = action.Label;
            bool disabled = action.Disabled;
            if (value.ValueKind == JsonValueKind.Object)
            {
                tip = GetJsonString(value, "tooltip") ?? GetJsonString(value, "label") ?? tip;
                if (value.TryGetProperty("disabled", out var state)) disabled = state.ValueKind == JsonValueKind.True;
            }
            button.SetAction(disabled ? null : () => RaiseAsync(pluginId, menuId, action.Key, "click", null), tip);
        }
        _updaters[action.Key] = Update;
        Update(ResolveValue(action, cachedValues) ?? default);
    }

    /// <summary>本次渲染在顶栏右侧显示的操作控件。</summary>
    public Control? TitleBarContent { get; private set; }

    /// <summary>本次渲染在标题和组网状态旁显示的插件状态标签。</summary>
    public Control? TitleBarStatus { get; private set; }

    /// <summary>顶栏小标签之间的细竖线的 Tag（测试用）。</summary>
    internal const string TitleSeparatorTag = "title-separator";

    /// <summary>图标开关的 Tag（测试用）。</summary>
    internal const string IconToggleTag = "icon-toggle";

    /// <summary>图标开关关闭时的叉号的 Tag（测试用）。</summary>
    internal const string IconToggleCrossTag = "icon-toggle-cross";

    private static bool IsTitleSection(UiSection s) =>
        string.Equals(s.Layout, "title", StringComparison.OrdinalIgnoreCase) && s.Overlay is null && s.Items.All(i => i.Type != "viewport");

    /// <summary>顶栏里的控件高度（顶栏高 46）。</summary>
    internal const double TitleControlHeight = 30;

    /// <summary>可以放进顶栏的控件（<see cref="UiFeatures.TitleControls"/> / <see cref="UiFeatures.TitleRich"/>）。</summary>
    private static bool IsTitleControl(UiItem item) =>
        IsIconToggle(item) || item.Type is "icon_button" or "button" or "select" or "number" or "input" or "text"
            or "badge" or "status" or "switch" or "checkbox" or "segmented" or "link" or "divider" or "progress" or "tabs";

    /// <summary>顶栏中显式声明靠左（标题/状态胶囊旁）排布的控件或文字。</summary>
    private static bool IsLeftTitleItem(UiItem item) =>
        (string.Equals(item.Column, "left", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(item.Align, "left", StringComparison.OrdinalIgnoreCase)) && IsTitleControl(item);

    /// <summary>顶栏中显式声明靠右排布的 <c>chips</c>。</summary>
    private static bool IsRightTitleChips(UiItem item) =>
        item.Type == "chips" &&
        (string.Equals(item.Column, "right", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(item.Align, "right", StringComparison.OrdinalIgnoreCase));

    /// <summary>顶栏数字框的宽度（两位数加上光标的余量）。</summary>
    internal const double TitleNumberWidth = 52;

    /// <summary>
    /// 所有 <c>title</c> 分组里的 <c>chips</c> 与小控件按顺序排成一行：每组 <c>chips</c>、每段相邻的控件为一组，组之间（以及与宿主状态胶囊之间）用细竖线分隔；
    /// 空的一组连同竖线一起隐藏。其他类型的控件忽略。
    /// </summary>
    private Control CreateTitleChips(string pluginId, string menuId, IEnumerable<UiItem> items, Dictionary<string, JsonElement>? cachedValues, bool leadingSeparator)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal, LineSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var groups = new List<(Border Separator, Panel Chips)>();

        void Refresh()
        {
            bool any = false;
            foreach (var (sep, chips) in groups)
            {
                bool visible = chips.Children.Any(c => c.IsVisible);
                chips.IsVisible = visible;
                sep.IsVisible = visible && (any || leadingSeparator);
                any |= visible;
            }
            row.IsVisible = any;
        }

        Border NewSeparator() => new()
        {
            Width = 1,
            Height = 14,
            Margin = new Thickness(10, 0, 10, 0),
            Background = Brush(Color.FromArgb(255, 58, 58, 66)),
            VerticalAlignment = VerticalAlignment.Center,
            Tag = TitleSeparatorTag
        };

        WrapPanel? controls = null;
        foreach (var item in items)
        {
            if (item.Type == "divider")
            {
                controls = null;
                continue;
            }
            if (item.Type != "chips")
            {
                if (!IsTitleControl(item)) continue;
                if (controls is null)
                {
                    controls = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
                    var controlSep = NewSeparator();
                    groups.Add((controlSep, controls));
                    row.Children.Add(controlSep);
                    row.Children.Add(controls);
                }
                var createdControl = CreateTitleControl(pluginId, menuId, item, ResolveValue(item, cachedValues));
                createdControl.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Visual.IsVisibleProperty) Refresh();
                };
                controls.Children.Add(createdControl);
                continue;
            }
            controls = null;
            var sep = NewSeparator();
            var chips = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var plain = new UiItem { Key = item.Key, Type = "chips" };
            var created = CreateChips(plain, ResolveValue(item, cachedValues), pluginId: pluginId, menuId: menuId);
            // CreateChips 返回不带标题的 WrapPanel：把其中的标签挪到本行（保留它登记的刷新函数，刷新后同步竖线）
            if (created is WrapPanel source)
            {
                var update = _updaters[item.Key];
                void Sync()
                {
                    chips.Children.Clear();
                    var moved = source.Children.ToList();
                    source.Children.Clear();
                    foreach (var c in moved) chips.Children.Add(c);
                    Refresh();
                }
                Sync();
                _updaters[item.Key] = v =>
                {
                    update(v);
                    Sync();
                };
            }
            groups.Add((sep, chips));
            row.Children.Add(sep);
            row.Children.Add(chips);
        }
        Refresh();
        return row;
    }

    /// <summary>顶栏里的小控件：高 30，<c>select</c> / <c>number</c> 不显示标签（<c>label</c> 作悬停提示），按钮文字紧凑。</summary>
    private Control CreateTitleControl(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        Control control;
        switch (item.Type)
        {
            case "text":
            {
                var txt = new TextBlock
                {
                    Text = initial is { ValueKind: JsonValueKind.String } ? initial.Value.GetString() : item.Label,
                    FontSize = 12.5,
                    Foreground = Brush(item.Severity is null ? Color.FromArgb(255, 176, 176, 184) : SeverityColor(item.Severity)),
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (!string.IsNullOrWhiteSpace(item.Subtitle)) ToolTip.SetTip(txt, item.Subtitle);
                if (!string.IsNullOrEmpty(item.Key))
                {
                    _updaters[item.Key] = v =>
                    {
                        if (v.ValueKind == JsonValueKind.String) txt.Text = v.GetString() ?? string.Empty;
                        else if (v.ValueKind == JsonValueKind.Object)
                        {
                            if (v.TryGetProperty("text", out var tv) && tv.ValueKind == JsonValueKind.String) txt.Text = tv.GetString() ?? string.Empty;
                            if (v.TryGetProperty("severity", out var sv) && sv.ValueKind == JsonValueKind.String)
                                txt.Foreground = Brush(SeverityColor(sv.GetString()));
                        }
                    };
                }
                if (UiIcons.Create(item.Icon, 14, txt.Foreground) is { } txtIcon)
                {
                    txtIcon.VerticalAlignment = VerticalAlignment.Center;
                    var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
                    sp.Children.Add(txtIcon);
                    sp.Children.Add(txt);
                    control = sp;
                }
                else
                {
                    control = txt;
                }
                break;
            }
            case "badge":
            {
                var badge = CreateBadge(item, initial);
                badge.VerticalAlignment = VerticalAlignment.Center;
                control = badge;
                break;
            }
            case "status":
            {
                control = CreateInlineStatus(item, initial, 12.5);
                break;
            }
            case "switch" when !IsIconToggle(item):
            {
                var sw = CreateSwitch(pluginId, menuId, item, initial);
                sw.OnContent = null;
                sw.OffContent = null;
                sw.VerticalAlignment = VerticalAlignment.Center;
                if (!string.IsNullOrWhiteSpace(item.Label))
                {
                    ToolTip.SetTip(sw, item.Label);
                    var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    sp.Children.Add(new TextBlock { Text = item.Label, FontSize = 12.5, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center });
                    sp.Children.Add(sw);
                    control = sp;
                }
                else
                {
                    control = sw;
                }
                break;
            }
            case "checkbox" when !IsIconToggle(item):
            {
                var cb = new CheckBox
                {
                    Content = string.IsNullOrWhiteSpace(item.Label) ? null : new TextBlock { Text = item.Label, FontSize = 12.5, Foreground = Brush(TextNormal), VerticalAlignment = VerticalAlignment.Center },
                    IsChecked = initial?.ValueKind == JsonValueKind.True,
                    MinHeight = 0,
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = !item.Disabled
                };
                if (!string.IsNullOrWhiteSpace(item.Subtitle)) ToolTip.SetTip(cb, item.Subtitle);
                cb.Click += async (_, _) =>
                {
                    if (_suppressEvents) return;
                    await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(cb.IsChecked == true));
                };
                _updaters[item.Key] = v =>
                {
                    if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) cb.IsChecked = v.ValueKind == JsonValueKind.True;
                    else if (v.ValueKind == JsonValueKind.Object)
                    {
                        if (v.TryGetProperty("value", out var vv)) cb.IsChecked = vv.ValueKind == JsonValueKind.True;
                        if (v.TryGetProperty("disabled", out var dv)) cb.IsEnabled = dv.ValueKind != JsonValueKind.True;
                    }
                };
                control = cb;
                break;
            }
            case "segmented":
            {
                var seg = CreateSegmented(pluginId, menuId, item, initial, compact: true);
                if (seg is Panel sp)
                {
                    foreach (var b in sp.Children.OfType<Button>())
                    {
                        b.Height = TitleControlHeight;
                        b.FontSize = 12.5;
                    }
                }
                control = seg;
                break;
            }
            case "link":
            {
                var link = CreateLink(pluginId, menuId, item, initial);
                if (link is HyperlinkButton hb) hb.FontSize = 12.5;
                control = link;
                break;
            }
            case "progress":
            {
                var bar = new ProgressBar
                {
                    Minimum = 0,
                    Maximum = item.Max ?? 100,
                    Width = Math.Clamp(item.Width ?? 90, 48, 200),
                    Height = 6,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var pText = new TextBlock { FontSize = 11.5, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center };
                void UpdateProgress(JsonElement? v)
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
                    pText.Text = label ?? (value is >= 0 ? $"{value.Value / bar.Maximum * 100:0}%" : string.Empty);
                    pText.IsVisible = !string.IsNullOrEmpty(pText.Text);
                }
                UpdateProgress(initial);
                if (!string.IsNullOrEmpty(item.Key)) _updaters[item.Key] = v => UpdateProgress(v);
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(bar);
                sp.Children.Add(pText);
                control = sp;
                break;
            }
            case "tabs":
            {
                control = CreateInlineTabs(pluginId, menuId, item, initial, compact: true);
                break;
            }
            case "input":
                var input = CreateInput(pluginId, menuId, item, initial);
                input.Width = Math.Clamp(item.Width ?? 160, 64, 300);
                input.MinHeight = 0;
                input.Height = TitleControlHeight;
                input.FontSize = 12.5;
                input.VerticalContentAlignment = VerticalAlignment.Center;
                control = input;
                break;
            case "select":
                var combo = CreateSelect(pluginId, menuId, item, initial);
                combo.MinWidth = 0;
                if (item.Width is { } width) combo.Width = Math.Clamp(width, 48, 300);
                combo.MinHeight = 0;
                combo.Height = TitleControlHeight;
                combo.FontSize = 12.5;
                combo.Padding = new Thickness(10, 0, 6, 0);
                combo.VerticalContentAlignment = VerticalAlignment.Center;
                string? tip = !string.IsNullOrWhiteSpace(item.Label) ? item.Label : item.Placeholder;
                if (!string.IsNullOrWhiteSpace(tip))
                {
                    ToolTip.SetTip(combo, tip);
                    Avalonia.Automation.AutomationProperties.SetName(combo, tip);
                }
                control = combo;
                break;
            case "number":
                var number = CreateNumber(pluginId, menuId, item, initial);
                number.MinWidth = 0;
                number.MinHeight = 0;
                number.Width = TitleNumberWidth;
                number.Height = TitleControlHeight;
                number.FontSize = 12.5;
                number.Padding = new Thickness(8, 0);
                number.VerticalContentAlignment = VerticalAlignment.Center;
                number.HorizontalContentAlignment = HorizontalAlignment.Center;
                if (item.Step is null or >= 1 && (item.Min ?? 0) % 1 == 0) number.FormatString = "0";
                if (!string.IsNullOrWhiteSpace(item.Label))
                {
                    ToolTip.SetTip(number, item.Label);
                    Avalonia.Automation.AutomationProperties.SetName(number, item.Label);
                }
                if (string.IsNullOrWhiteSpace(item.Unit))
                {
                    control = number;
                    break;
                }
                var unit = new TextBlock
                {
                    Text = item.Unit,
                    FontSize = 12,
                    Foreground = Brush(TextSecondary),
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (!string.IsNullOrWhiteSpace(item.Label)) ToolTip.SetTip(unit, item.Label);
                control = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { number, unit } };
                break;
            case "icon_button":
                var iconButton = CreateIconButton(pluginId, menuId, item, initial);
                iconButton.Width = iconButton.Height = TitleControlHeight;
                control = iconButton;
                break;
            case "button":
                var button = CreateButton(pluginId, menuId, item, initial);
                button.Height = TitleControlHeight;
                button.MinHeight = 0;
                button.Padding = new Thickness(12, 0);
                button.FontSize = 12.5;
                button.VerticalContentAlignment = VerticalAlignment.Center;
                control = button;
                break;
            default:
                var toggle = CreateIconToggle(pluginId, menuId, item, initial);
                toggle.Width = toggle.Height = TitleControlHeight;
                control = toggle;
                break;
        }
        control.VerticalAlignment = VerticalAlignment.Center;
        var wrapped = WrapItem(item, control);
        RegisterAnchor(item.Key, wrapped);
        return wrapped;
    }

    // ---------------- 图标开关 ----------------

    private static bool IsIconToggle(UiItem item) => item.Type is "switch" or "checkbox" && UiIcons.IsKnown(item.Icon);

    private Button CreateIconToggle(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        bool on = initial?.ValueKind == JsonValueKind.True;
        var btn = new Button
        {
            Width = 34,
            Height = 34,
            MinWidth = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !item.Disabled,
            Tag = IconToggleTag
        };
        var host = new Grid { Width = 22, Height = 22 };
        var cross = new Canvas
        {
            Width = 9,
            Height = 9,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -2, -2),
            Tag = IconToggleCrossTag
        };
        foreach (var (a, b) in new[] { (new Point(1, 1), new Point(8, 8)), (new Point(8, 1), new Point(1, 8)) })
        {
            // 深色描边垫底，叉号压在图标上也看得清
            cross.Children.Add(new Line { StartPoint = a, EndPoint = b, Stroke = Brush(Color.FromArgb(255, 26, 26, 30)), StrokeThickness = 4, StrokeLineCap = PenLineCap.Round });
        }
        foreach (var (a, b) in new[] { (new Point(1, 1), new Point(8, 8)), (new Point(8, 1), new Point(1, 8)) })
        {
            cross.Children.Add(new Line { StartPoint = a, EndPoint = b, Stroke = Brush(ErrorColor), StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round });
        }
        btn.Content = host;

        void Apply(bool value)
        {
            on = value;
            host.Children.Clear();
            if (UiIcons.Create(item.Icon, 18, Brush(on ? Colors.White : TextSecondary)) is { } icon)
            {
                icon.HorizontalAlignment = HorizontalAlignment.Center;
                icon.VerticalAlignment = VerticalAlignment.Center;
                host.Children.Add(icon);
            }
            if (!on) host.Children.Add(cross);
            btn.Background = Brush(on ? Color.FromArgb(70, Accent.R, Accent.G, Accent.B) : ControlBackground);
            btn.BorderBrush = Brush(on ? AccentBorder : ControlBorder);
            string label = string.IsNullOrWhiteSpace(item.Label) ? item.Key : item.Label!;
            string tip = item.Disabled && !string.IsNullOrWhiteSpace(item.Subtitle) ? item.Subtitle! : (on ? Tr("关闭" + label, $"Turn off {label}") : Tr("开启" + label, $"Turn on {label}"));
            ToolTip.SetTip(btn, tip);
            Avalonia.Automation.AutomationProperties.SetName(btn, tip);
        }

        btn.Click += async (_, _) =>
        {
            if (_suppressEvents) return;
            Apply(!on);
            await RaiseAsync(pluginId, menuId, item.Key, "change", JsonSerializer.SerializeToElement(on));
        };
        Apply(on);
        _updaters[item.Key] = v => Apply(v.ValueKind == JsonValueKind.True);
        return btn;
    }

    /// <summary>
    /// 从 <paramref name="start"/> 起的一行图标开关（同一栏）：相邻的图标开关排在右侧，紧挨在前面的 <c>segmented</c> 放在左侧（选项紧凑排列）。
    /// 不是这种组合时返回 false。
    /// </summary>
    private bool TryCreateToggleRow(string pluginId, string menuId, IReadOnlyList<UiItem> items, int start, Dictionary<string, JsonElement>? cachedValues,
        out Control row, out int consumed)
    {
        row = null!;
        consumed = 0;
        string? column = items[start].Column;
        bool SameColumn(UiItem i) => string.Equals(i.Column, column, StringComparison.OrdinalIgnoreCase);
        int i = start;
        UiItem? segmented = null;
        if (items[i].Type == "segmented" && i + 1 < items.Count && IsIconToggle(items[i + 1]) && SameColumn(items[i + 1]))
        {
            segmented = items[i];
            i++;
        }
        int end = i;
        while (end < items.Count && IsIconToggle(items[end]) && SameColumn(items[end]) && !items[end].Primary) end++;
        if (end == i) return false;

        var toggles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        for (int k = i; k < end; k++) toggles.Children.Add(CreateItem(pluginId, menuId, items[k], ResolveValue(items[k], cachedValues)));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        if (segmented is not null)
        {
            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrWhiteSpace(segmented.Label))
            {
                left.Children.Add(new TextBlock { Text = segmented.Label, FontSize = 13, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center });
            }
            left.Children.Add(WrapItem(segmented, CreateSegmented(pluginId, menuId, segmented, ResolveValue(segmented, cachedValues), compact: true)));
            grid.Children.Add(left);
        }
        Grid.SetColumn(toggles, 2);
        grid.Children.Add(toggles);
        row = grid;
        consumed = end - start;
        return true;
    }
}
