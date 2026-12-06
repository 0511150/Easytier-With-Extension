using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// <c>tree</c> 树形列表（<see cref="UiFeatures.Tree"/>）：value 为节点数组
/// <c>[{ id, title, subtitle?, icon?, status?, tone?, expanded?, selected?, children?: [...], actions?: [{ id, label?, icon?, style? }], menu?: [{ id, label, danger? }] }]</c>。
/// 展开 / 收起由宿主处理（保留用户的展开状态）并回传 <c>toggle</c>（row_id，value 为是否展开）；点击行选中并回传 <c>select</c>；
/// 行按钮回传其 id；“更多”菜单回传 <c>menu</c>（value 为菜单项 id）。最多显示 2000 个节点、12 层。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private const int TreeMaxNodes = 2000;
    private const int TreeMaxDepth = 12;

    /// <summary>树节点行的 Tag 前缀（测试用，后接节点 id）。</summary>
    internal const string TreeRowTagPrefix = "tree-row:";

    /// <summary>树节点展开按钮的 Tag（测试用）。</summary>
    internal const string TreeToggleTag = "tree-toggle";

    private Control CreateTree(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var rows = new StackPanel { Spacing = 2 };
        var placeholder = WrapText(string.IsNullOrWhiteSpace(item.Placeholder) ? Tr("暂无内容", "Nothing here yet") : item.Placeholder!, 13, TextMuted);
        placeholder.Margin = new Thickness(4);
        var root = new StackPanel { Spacing = 0 };
        root.Children.Add(placeholder);
        root.Children.Add(rows);

        var expanded = new Dictionary<string, bool>(StringComparer.Ordinal);
        var rowBorders = new Dictionary<string, Border>(StringComparer.Ordinal);
        string? selectedId = null;
        JsonElement current = default;

        void ApplySelection()
        {
            foreach (var (id, border) in rowBorders)
            {
                bool on = id == selectedId;
                border.Background = Brush(on ? Color.FromArgb(255, 30, 41, 59) : Colors.Transparent);
                border.BorderBrush = Brush(on ? Color.FromArgb(160, Accent.R, Accent.G, Accent.B) : Colors.Transparent);
            }
        }

        void Rebuild()
        {
            rows.Children.Clear();
            rowBorders.Clear();
            int count = 0;
            if (current.ValueKind == JsonValueKind.Array) AddNodes(current, 0, ref count);
            placeholder.IsVisible = rows.Children.Count == 0;
            ApplySelection();
        }

        void AddNodes(JsonElement nodes, int depth, ref int count)
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (count >= TreeMaxNodes) return;
                if (node.ValueKind != JsonValueKind.Object) continue;
                string id = Str(node, "id") ?? string.Empty;
                if (id.Length == 0) continue;
                count++;
                bool hasChildren = node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array && children.GetArrayLength() > 0 && depth + 1 < TreeMaxDepth;
                if (!expanded.ContainsKey(id)) expanded[id] = node.TryGetProperty("expanded", out var ex) && ex.ValueKind == JsonValueKind.True;
                var row = CreateTreeRow(pluginId, menuId, item.Key, node, id, depth, hasChildren, expanded[id], () =>
                {
                    if (_suppressEvents) return;
                    bool now = !expanded[id];
                    expanded[id] = now;
                    Rebuild();
                    RaiseRow(pluginId, menuId, item.Key, "toggle", id, JsonSerializer.SerializeToElement(now));
                }, () =>
                {
                    if (_suppressEvents) return;
                    selectedId = id;
                    ApplySelection();
                    RaiseRow(pluginId, menuId, item.Key, "select", id, null);
                });
                rowBorders[id] = row;
                rows.Children.Add(row);
                if (hasChildren && expanded[id]) AddNodes(children, depth + 1, ref count);
            }
        }

        void Update(JsonElement v)
        {
            current = v.ValueKind == JsonValueKind.Array ? v.Clone() : default;
            if (FindSelected(current) is { } marked) selectedId = marked;
            Rebuild();
        }

        Update(initial ?? default);
        _updaters[item.Key] = Update;
        return WithOptionalHeader(item, root);

        static string? FindSelected(JsonElement nodes)
        {
            if (nodes.ValueKind != JsonValueKind.Array) return null;
            foreach (var n in nodes.EnumerateArray())
            {
                if (n.ValueKind != JsonValueKind.Object) continue;
                if (n.TryGetProperty("selected", out var s) && s.ValueKind == JsonValueKind.True) return Str(n, "id");
                if (n.TryGetProperty("children", out var c) && FindSelected(c) is { } inner) return inner;
            }
            return null;
        }

        static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    private Border CreateTreeRow(string pluginId, string menuId, string key, JsonElement node, string id, int depth, bool hasChildren, bool isExpanded,
        Action toggle, Action select)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 6 };

        // 缩进 + 展开按钮
        Control chevron;
        if (hasChildren)
        {
            var btn = UiIcons.IconButton(isExpanded ? UiIconNames.ChevronDown : UiIconNames.ChevronRight, isExpanded ? Tr("收起", "Collapse") : Tr("展开", "Expand"), bordered: false, size: 24);
            btn.Tag = TreeToggleTag;
            btn.Click += (_, e) =>
            {
                e.Handled = true;
                toggle();
            };
            chevron = btn;
        }
        else
        {
            chevron = new Border { Width = 24, Height = 24 };
        }
        chevron.Margin = new Thickness(depth * 18, 0, 0, 0);
        grid.Children.Add(chevron);

        if (UiIcons.Create(Str(node, "icon"), 16, Brush(TreeTone(Str(node, "tone")) ?? TextSecondary)) is { } icon)
        {
            icon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);
        }

        var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = Str(node, "title") ?? id,
            FontSize = 13.5,
            Foreground = Brush(TextNormal),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        if (Str(node, "subtitle") is { Length: > 0 } subtitle)
        {
            texts.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11.5,
                Foreground = Brush(TextMuted),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
        }
        Grid.SetColumn(texts, 2);
        grid.Children.Add(texts);

        if (Str(node, "status") is { Length: > 0 } status)
        {
            var tone = Str(node, "tone");
            var statusText = new TextBlock
            {
                Text = status,
                FontSize = 12,
                Foreground = Brush(TreeTone(tone) ?? TextSecondary),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(statusText, 3);
            grid.Children.Add(statusText);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (node.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in actions.EnumerateArray().Take(4))
            {
                if (a.ValueKind != JsonValueKind.Object || Str(a, "id") is not { Length: > 0 } actionId) continue;
                string label = Str(a, "label") ?? actionId;
                Button btn = UiIcons.IsKnown(Str(a, "icon"))
                    ? UiIcons.IconButton(Str(a, "icon")!, label, bordered: false, size: 28)
                    : CreateActionButton(label, Str(a, "style"), null);
                if (btn.Content is TextBlock)
                {
                    btn.Height = 28;
                    btn.Padding = new Thickness(10, 0, 10, 0);
                    btn.FontSize = 12;
                }
                btn.Click += (_, e) =>
                {
                    e.Handled = true;
                    RaiseRow(pluginId, menuId, key, actionId, id, null);
                };
                buttons.Children.Add(btn);
            }
        }
        if (node.TryGetProperty("menu", out var menu) && menu.ValueKind == JsonValueKind.Array && menu.GetArrayLength() > 0)
        {
            var more = UiIcons.IconButton(UiIconNames.More, Tr("更多", "More"), bordered: false, size: 28);
            var popup = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
            foreach (var mi in ScreenLayoutView.BuildMenuItems(menu, itemId =>
            {
                popup.Close();
                RaiseRow(pluginId, menuId, key, "menu", id, JsonSerializer.SerializeToElement(itemId));
            }))
            {
                popup.Items.Add(mi);
            }
            more.ContextMenu = popup;
            more.Click += (_, e) =>
            {
                e.Handled = true;
                popup.Open(more);
            };
            buttons.Children.Add(more);
        }
        if (buttons.Children.Count > 0)
        {
            Grid.SetColumn(buttons, 4);
            grid.Children.Add(buttons);
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush(Colors.Transparent),
            Background = Brush(Colors.Transparent),
            Padding = new Thickness(4, 4, 6, 4),
            MinHeight = 34,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid,
            Tag = TreeRowTagPrefix + id
        };
        border.Tapped += (_, _) => select();
        border.DoubleTapped += (_, _) =>
        {
            if (hasChildren) toggle();
        };
        return border;

        static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    /// <summary><c>canvas</c> 自绘画布（<see cref="PluginCanvasView"/>）；在填充分组里占满剩余高度。</summary>
    private Control CreateCanvas(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var view = new PluginCanvasView(pluginId, InFillSlot, initial, (action, rowId, value) =>
        {
            if (!_suppressEvents) RaiseRow(pluginId, menuId, item.Key, action, rowId, value);
        });
        _updaters[item.Key] = view.Update;
        return WithOptionalHeader(item, view);
    }

    /// <summary>tone / severity 的颜色；缺省返回 null。</summary>
    private static Color? TreeTone(string? tone) => string.IsNullOrWhiteSpace(tone) ? null : ToneColor(tone);
}
