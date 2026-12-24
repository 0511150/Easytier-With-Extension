using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 声明式布局容器与内联页签（<see cref="UiFeatures.LayoutContainers"/> / <see cref="UiFeatures.TitleRich"/>）：
/// 支持 <c>row</c> / <c>column</c> / <c>grid</c> / <c>card</c> / <c>collapsible</c> / <c>spacer</c> 与独立 <c>tabs</c> 控件。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    /// <summary>独立页签控件（<c>type: "tabs"</c>）：可用于顶栏、行容器或分组内。</summary>
    private Control CreateInlineTabs(string pluginId, string menuId, UiItem item, JsonElement? initial, bool compact)
    {
        var entries = new List<(string Id, string Label)>();
        if (item.Tabs is { Count: > 0 })
        {
            foreach (var t in item.Tabs)
            {
                string id = t.Value.ValueKind == JsonValueKind.String ? (t.Value.GetString() ?? string.Empty) : t.Value.ToString();
                if (!string.IsNullOrEmpty(id)) entries.Add((id, t.Label));
            }
        }
        else if (item.Options is { Count: > 0 })
        {
            foreach (var o in item.Options)
            {
                string id = o.Value.ValueKind == JsonValueKind.String ? (o.Value.GetString() ?? string.Empty) : o.Value.ToString();
                if (!string.IsNullOrEmpty(id)) entries.Add((id, o.Label));
            }
        }

        var row = new FlowPanel
        {
            ColumnSpacing = compact ? 12 : 18,
            RowSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (entries.Count == 0) return row;

        string active = initial is { ValueKind: JsonValueKind.String } iv && !string.IsNullOrEmpty(iv.GetString())
            ? iv.GetString()!
            : (!string.IsNullOrWhiteSpace(item.ActiveTab) ? item.ActiveTab! : entries[0].Id);
        if (!entries.Any(e => string.Equals(e.Id, active, StringComparison.OrdinalIgnoreCase))) active = entries[0].Id;

        var visuals = new List<(string Id, TextBlock Text, Border Indicator)>();

        void Activate(string id)
        {
            if (!entries.Any(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))) return;
            active = id;
            foreach (var (tid, text, indicator) in visuals)
            {
                bool on = string.Equals(tid, id, StringComparison.OrdinalIgnoreCase);
                text.Foreground = Brush(on ? Color.FromArgb(255, 249, 250, 251) : TextSecondary);
                text.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
                indicator.Opacity = on ? 1 : 0;
            }
        }

        foreach (var (tid, label) in entries)
        {
            string capturedId = tid;
            var text = new TextBlock
            {
                Text = label,
                FontSize = compact ? 13 : 14,
                VerticalAlignment = VerticalAlignment.Center
            };
            var indicator = new Border
            {
                Height = compact ? 2 : 3,
                CornerRadius = new CornerRadius(1.5),
                Background = Brush(Accent)
            };
            var stack = new StackPanel { Spacing = compact ? 3 : 5 };
            stack.Children.Add(text);
            stack.Children.Add(indicator);
            var btn = new Button
            {
                Content = stack,
                Background = Brush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = compact ? new Thickness(4, 1, 4, 1) : new Thickness(4, 2, 4, 2),
                MinHeight = 0,
                MinWidth = 0,
                Cursor = new Cursor(StandardCursorType.Hand),
                IsEnabled = !item.Disabled,
                Tag = TabButtonTagPrefix + capturedId
            };
            btn.Click += async (_, _) =>
            {
                if (_suppressEvents || string.Equals(active, capturedId, StringComparison.OrdinalIgnoreCase)) return;
                Activate(capturedId);
                await RaiseAsync(pluginId, menuId, item.Key, "tab", JsonSerializer.SerializeToElement(capturedId));
            };
            visuals.Add((capturedId, text, indicator));
            row.Children.Add(btn);
        }

        Activate(active);
        if (!string.IsNullOrEmpty(item.Key))
        {
            _updaters[item.Key] = v =>
            {
                if (v.ValueKind == JsonValueKind.String && v.GetString() is { } id) Activate(id);
                else if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("active", out var av) && av.ValueKind == JsonValueKind.String && av.GetString() is { } aid)
                    Activate(aid);
            };
        }
        return row;
    }

    /// <summary>
    /// 水平行容器（<c>type: "row"</c> 或 <c>section.layout: "row"</c>）：
    /// 支持 <c>align: "left" | "center" | "right" | "between" | "stretch"</c>、子项 <c>column: "left" | "right"</c> 与 <c>type: "spacer"</c>。
    /// 宽度不足时自动换行，不会裁切内容。
    /// </summary>
    private Control CreateRowContainer(string pluginId, string menuId, UiItem item, Dictionary<string, JsonElement>? cachedValues) =>
        WithOptionalHeader(item, BuildHorizontalItems(pluginId, menuId, item.Items ?? [], item.Align, cachedValues));

    private Control BuildHorizontalItems(
        string pluginId,
        string menuId,
        IReadOnlyList<UiItem> children,
        string? align,
        Dictionary<string, JsonElement>? cachedValues)
    {
        if (children.Count == 0) return new StackPanel();

        bool hasSplitSides = children.Any(c =>
            c.Type == "spacer"
            || string.Equals(c.Column, "right", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Align, "right", StringComparison.OrdinalIgnoreCase));

        if (hasSplitSides || string.Equals(align, "between", StringComparison.OrdinalIgnoreCase))
        {
            var left = new FlowPanel { ColumnSpacing = 8, RowSpacing = 6 };
            var right = new FlowPanel { ColumnSpacing = 8, RowSpacing = 6, AlignRight = true };
            bool afterSpacer = false;
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (child.Type == "spacer")
                {
                    afterSpacer = true;
                    continue;
                }
                bool goRight = afterSpacer
                    || string.Equals(child.Column, "right", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(child.Align, "right", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(align, "between", StringComparison.OrdinalIgnoreCase) && !hasSplitSides && i == children.Count - 1 && children.Count > 1);
                var el = CreateInlineControl(pluginId, menuId, child, cachedValues);
                (goRight ? right : left).Children.Add(el);
            }
            return new LabeledRow(left, right) { LabelMinWidth = 100, MinRowHeight = 30, Spacing = 12, StackSpacing = 6 };
        }

        if (string.Equals(align, "stretch", StringComparison.OrdinalIgnoreCase))
        {
            var grid = new Grid { ColumnSpacing = 10 };
            for (int i = 0; i < children.Count; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                var el = CreateInlineControl(pluginId, menuId, children[i], cachedValues);
                el.HorizontalAlignment = HorizontalAlignment.Stretch;
                Grid.SetColumn(el, i);
                grid.Children.Add(el);
            }
            return grid;
        }

        if (string.Equals(align, "center", StringComparison.OrdinalIgnoreCase))
        {
            var panel = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                ItemSpacing = 8,
                LineSpacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            foreach (var child in children) panel.Children.Add(CreateInlineControl(pluginId, menuId, child, cachedValues));
            return panel;
        }

        var flow = new FlowPanel
        {
            ColumnSpacing = 8,
            RowSpacing = 6,
            AlignRight = string.Equals(align, "right", StringComparison.OrdinalIgnoreCase)
        };
        foreach (var child in children) flow.Children.Add(CreateInlineControl(pluginId, menuId, child, cachedValues));
        return flow;
    }

    /// <summary>行内紧凑控件：用于 <c>row</c> 容器、卡片标题行、页面标题行与紧凑工具栏。</summary>
    private Control CreateInlineControl(string pluginId, string menuId, UiItem item, Dictionary<string, JsonElement>? cachedValues)
    {
        var initial = ResolveValue(item, cachedValues);
        if (item.Type == "divider")
        {
            return new Border
            {
                Width = 1,
                Height = 16,
                Margin = new Thickness(4, 0, 4, 0),
                Background = Brush(Color.FromArgb(255, 58, 58, 66)),
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        if (item.Type == "chips")
        {
            var plain = new UiItem { Key = item.Key, Type = "chips" };
            return WrapItem(item, CreateChips(plain, initial, pluginId: pluginId, menuId: menuId));
        }
        if (IsTitleControl(item))
        {
            return CreateTitleControl(pluginId, menuId, item, initial);
        }
        return CreateItem(pluginId, menuId, item, initial);
    }

    /// <summary>垂直堆叠容器（<c>type: "column"</c> / <c>"stack"</c>）：适合放进 <c>row</c> 或 <c>grid</c>。</summary>
    private Control CreateColumnContainer(string pluginId, string menuId, UiItem item, Dictionary<string, JsonElement>? cachedValues)
    {
        var stack = CreateStackItems(pluginId, menuId, item.Items ?? [], cachedValues, 10);
        return WithOptionalHeader(item, stack);
    }

    /// <summary>自适应多列网格容器（<c>type: "grid"</c> 或 <c>section.layout: "grid"</c>）：<c>min</c> 为最小列宽（缺省 220），<c>max</c> 为最大列数。</summary>
    private Control CreateGridContainer(string pluginId, string menuId, UiItem item, Dictionary<string, JsonElement>? cachedValues)
    {
        var panel = new UniformWrapPanel
        {
            MinItemWidth = item.Min is > 0 ? Math.Clamp(item.Min.Value, 80, 600) : 220,
            ColumnSpacing = 12,
            RowSpacing = 12
        };
        if (item.Max is >= 1 and <= 12) panel.MaxColumns = (int)item.Max.Value;
        foreach (var child in item.Items ?? [])
        {
            panel.Children.Add(CreateItem(pluginId, menuId, child, ResolveValue(child, cachedValues)));
        }
        return WithOptionalHeader(item, panel);
    }

    /// <summary>嵌套子卡片容器（<c>type: "card"</c>）：带可选标题、图标与左侧 <c>severity</c> 彩色边。</summary>
    private Control CreateCardContainer(string pluginId, string menuId, UiItem item, Dictionary<string, JsonElement>? cachedValues)
    {
        var body = new StackPanel { Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(item.Label) || UiIcons.IsKnown(item.Icon))
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (UiIcons.Create(item.Icon, 16, Brush(item.Severity is null ? TextTitle : SeverityColor(item.Severity))) is { } ic)
            {
                ic.VerticalAlignment = VerticalAlignment.Center;
                head.Children.Add(ic);
            }
            if (!string.IsNullOrWhiteSpace(item.Label))
            {
                head.Children.Add(new TextBlock
                {
                    Text = item.Label,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush(TextTitle),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            body.Children.Add(head);
        }
        if (!string.IsNullOrWhiteSpace(item.Subtitle))
        {
            body.Children.Add(WrapText(item.Subtitle!, 12, TextSecondary));
        }
        var children = CreateStackItems(pluginId, menuId, item.Items ?? [], cachedValues, 10);
        if (children.Children.Count > 0) body.Children.Add(children);

        Control inner = body;
        if (!string.IsNullOrWhiteSpace(item.Severity))
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("4,*") };
            grid.Children.Add(new Border
            {
                Background = Brush(SeverityColor(item.Severity)),
                CornerRadius = new CornerRadius(7, 0, 0, 7)
            });
            var padded = new Border { Padding = new Thickness(14, 12, 14, 12), Child = body };
            Grid.SetColumn(padded, 1);
            grid.Children.Add(padded);
            inner = grid;
        }

        return new Border
        {
            Background = Brush(PaneBackground),
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = string.IsNullOrWhiteSpace(item.Severity) ? new Thickness(14, 12, 14, 12) : default,
            Child = inner
        };
    }

    /// <summary>可折叠面板容器（<c>type: "collapsible"</c> / <c>"expander"</c>）：点击标题栏展开或收起子控件，带过渡动画并回传 <c>toggle</c>。</summary>
    private Control CreateCollapsibleContainer(string pluginId, string menuId, UiItem item, Dictionary<string, JsonElement>? cachedValues)
    {
        var initial = ResolveValue(item, cachedValues);
        bool expanded = initial?.ValueKind == JsonValueKind.True;

        var chevronHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        void UpdateChevron() =>
            chevronHost.Content = UiIcons.Create(expanded ? UiIconNames.ChevronDown : UiIconNames.ChevronRight, 14, Brush(TextSecondary));
        UpdateChevron();

        var headLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        headLeft.Children.Add(chevronHost);
        if (UiIcons.Create(item.Icon, 16, Brush(TextTitle)) is { } icon)
        {
            icon.VerticalAlignment = VerticalAlignment.Center;
            headLeft.Children.Add(icon);
        }
        var titleBlock = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        titleBlock.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.Label) ? item.Key : item.Label,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush(TextTitle),
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(item.Subtitle))
        {
            titleBlock.Children.Add(WrapText(item.Subtitle!, 11.5, TextSecondary));
        }
        headLeft.Children.Add(titleBlock);

        var headerBtn = new Button
        {
            Content = headLeft,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        var bodyContent = new Border
        {
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 10, 12, 12),
            Child = CreateStackItems(pluginId, menuId, item.Items ?? [], cachedValues, 10)
        };
        var reveal = new RevealHost(bodyContent, expanded);
        if (!string.IsNullOrEmpty(item.Key)) RevealHosts[$"collapsible:{item.Key}"] = reveal;

        void SetExpanded(bool value, bool notify)
        {
            if (expanded == value) return;
            expanded = value;
            UpdateChevron();
            reveal.SetVisible(expanded);
            if (notify && !_suppressEvents && !string.IsNullOrEmpty(item.Key))
                _ = RaiseAsync(pluginId, menuId, item.Key, "toggle", JsonSerializer.SerializeToElement(expanded));
        }

        headerBtn.Click += (_, _) => SetExpanded(!expanded, notify: true);
        if (!string.IsNullOrEmpty(item.Key))
        {
            _updaters[item.Key] = v =>
            {
                if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) SetExpanded(v.ValueKind == JsonValueKind.True, notify: false);
            };
        }

        var stack = new StackPanel();
        stack.Children.Add(headerBtn);
        stack.Children.Add(reveal);
        return new Border
        {
            Background = Brush(PaneBackground),
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = stack
        };
    }

    private static void ApplyItemAlignment(Control control, string? align)
    {
        if (string.IsNullOrWhiteSpace(align)) return;
        control.HorizontalAlignment = align.ToLowerInvariant() switch
        {
            "left" => HorizontalAlignment.Left,
            "center" => HorizontalAlignment.Center,
            "right" => HorizontalAlignment.Right,
            "stretch" => HorizontalAlignment.Stretch,
            _ => control.HorizontalAlignment
        };
    }
}
