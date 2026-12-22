using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text.Json;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// <c>chips</c> 紧凑标签行（<see cref="UiFeatures.Chips"/>）：value 为 <c>[{ text, tip?, icon?, severity?, id?, pill?, disabled? }]</c>，
/// 每个标签宽度随文字，自动换行；<c>tip</c> 为悬停提示（完整说明）；<c>id</c> 非空且未禁用时可点击，回传 <c>action: "click"</c> + <c>row_id</c>。
/// 用 <c>ui.updateValues</c> 整体替换。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private Control CreateChips(UiItem item, JsonElement? initial, bool onVideo = false, string? pluginId = null, string? menuId = null)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        void Rebuild(JsonElement v)
        {
            panel.Children.Clear();
            foreach (var chip in BuildChipControls(pluginId, menuId, item.Key, v, onVideo))
                panel.Children.Add(chip);
            panel.IsVisible = panel.Children.Count > 0;
        }
        if (initial is { } init) Rebuild(init);
        else panel.IsVisible = false;
        _updaters[item.Key] = Rebuild;
        return WithOptionalHeader(item, panel);
    }

    private List<Control> BuildChipControls(string? pluginId, string? menuId, string itemKey, JsonElement v, bool onVideo = false)
    {
        var result = new List<Control>();
        if (v.ValueKind != JsonValueKind.Array) return result;
        foreach (var c in v.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) continue;
            string text = c.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            string? tip = c.TryGetProperty("tip", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
            string? icon = c.TryGetProperty("icon", out var ic) && ic.ValueKind == JsonValueKind.String ? ic.GetString() : null;
            string? severity = c.TryGetProperty("severity", out var sv) && sv.ValueKind == JsonValueKind.String ? sv.GetString() : null;
            string? id = c.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            bool pill = c.TryGetProperty("pill", out var pillEl) && pillEl.ValueKind == JsonValueKind.True;
            bool disabled = c.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True;
            var chip = CreateChip(text, tip, icon, severity, onVideo, pill, disabled);
            if (!string.IsNullOrEmpty(id) && !disabled && pluginId is not null && menuId is not null)
            {
                string capturedId = id;
                chip.Cursor = new Cursor(StandardCursorType.Hand);
                chip.PointerPressed += (_, e) =>
                {
                    if (_suppressEvents || !e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) return;
                    e.Handled = true;
                    RaiseRow(pluginId, menuId, itemKey, "click", capturedId, null);
                };
            }
            result.Add(chip);
        }
        return result;
    }


    /// <summary>
    /// <c>tile_grid</c> 缩略图网格（<see cref="UiFeatures.TileGrid"/>）：value 为
    /// <c>[{ id, image?, image_base64?, placeholder?, title?, subtitle?, selected?, chips: [chip], actions: [{ id, label, style?, disabled? }] }]</c>，
    /// 每格为缩略图（占满宽度、按图片比例）+ 标题 + 一行小标签 + 操作按钮；点按钮回传 <c>action: 操作 id</c> + <c>row_id</c>。
    /// 点缩略图等同第一个可用操作；<c>selectable</c> 时点格子选中（宿主立即高亮，回传 <c>select</c>）。
    /// <c>image</c> 可为 base64 或 <c>asset:id</c>；同一格图片不变时不重新解码。<c>min</c> 为最小格宽（自动列数），缺省固定两栏。
    /// </summary>
    private Control CreateTileGrid(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        // 缺省固定两栏：只有一格时也只占左栏，缩略图宽度占满单栏、高度按画面比例
        var panel = item.Min is > 0 and var min
            ? new UniformWrapPanel { MinItemWidth = Math.Clamp(min, 80, 600), ColumnSpacing = 12, RowSpacing = 12 }
            : new UniformWrapPanel { MinItemWidth = 220, FixedColumns = 2, ColumnSpacing = 12, RowSpacing = 12 };
        var placeholder = WrapText(string.IsNullOrWhiteSpace(item.Placeholder) ? Tr("暂无内容", "Nothing here yet") : item.Placeholder!, 13, TextMuted);
        var root = new StackPanel { Spacing = 0 };
        root.Children.Add(placeholder);
        root.Children.Add(panel);
        var bitmaps = new Dictionary<string, (string Source, Avalonia.Media.Imaging.Bitmap? Bitmap)>(StringComparer.Ordinal);
        var tiles = new List<(string Id, Border Tile)>();
        string? selectedId = null;

        void ApplySelection()
        {
            if (!item.Selectable) return;
            foreach (var (id, tile) in tiles)
            {
                bool on = id == selectedId;
                tile.BorderBrush = Brush(on ? Accent : PaneBorder);
                tile.BorderThickness = new Thickness(on ? 2 : 1);
                tile.Padding = new Thickness(on ? 7 : 8);
                tile.Background = Brush(on ? Color.FromArgb(255, 30, 41, 59) : PaneBackground);
            }
        }

        void Select(string id)
        {
            if (_suppressEvents || selectedId == id) return;
            selectedId = id;
            ApplySelection();
            RaiseRow(pluginId, menuId, item.Key, "select", id, null);
        }

        void Rebuild(JsonElement v)
        {
            panel.Children.Clear();
            tiles.Clear();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? marked = null;
            if (v.ValueKind == JsonValueKind.Array)
            {
                foreach (var tile in v.EnumerateArray())
                {
                    if (tile.ValueKind != JsonValueKind.Object) continue;
                    string id = Str(tile, "id") ?? string.Empty;
                    seen.Add(id);
                    if (tile.TryGetProperty("selected", out var s) && s.ValueKind == JsonValueKind.True) marked ??= id;
                    var border = CreateTile(pluginId, menuId, item, id, tile, bitmaps, item.Selectable ? Select : null);
                    tiles.Add((id, border));
                    panel.Children.Add(border);
                }
            }
            foreach (var stale in bitmaps.Keys.Where(k => !seen.Contains(k)).ToList()) bitmaps.Remove(stale);
            // 插件标了 selected 时以它为准；否则保留用户刚点的选中项（仍在列表中时）
            if (marked is not null) selectedId = marked;
            else if (selectedId is not null && !seen.Contains(selectedId)) selectedId = null;
            ApplySelection();
            placeholder.IsVisible = panel.Children.Count == 0;
        }

        Rebuild(initial ?? default);
        _updaters[item.Key] = Rebuild;
        return WithOptionalHeader(item, root);

        static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    /// <summary>格子标题的 Tag（测试用）。</summary>
    internal const string TileTitleTag = "tile-title";

    private Border CreateTile(string pluginId, string menuId, UiItem item, string id, JsonElement tile,
        Dictionary<string, (string Source, Avalonia.Media.Imaging.Bitmap? Bitmap)> bitmaps, Action<string>? select)
    {
        string key = item.Key;
        var stack = new StackPanel { Spacing = 8 };

        // 缩略图：占满宽度、按图片比例；没有图时显示占位文字（16:9）
        string? source = Str(tile, "image") ?? Str(tile, "image_base64");
        string? title = Str(tile, "title");
        string? subtitle = Str(tile, "subtitle");
        string placeholderText = Str(tile, "placeholder") ?? title ?? "";
        var fallback = new TextBlock
        {
            Text = placeholderText,
            FontSize = 11.5,
            Foreground = Brush(TextMuted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8)
        };
        var image = new Image { Stretch = Stretch.Uniform };
        var thumbGrid = new Grid();
        thumbGrid.Children.Add(fallback);
        thumbGrid.Children.Add(image);
        var box = new AspectBox
        {
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Child = new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = Brush(Color.FromArgb(255, 17, 17, 20)),
                ClipToBounds = true,
                Child = thumbGrid
            }
        };
        stack.Children.Add(box);
        if (!string.IsNullOrEmpty(source))
        {
            void Shown(Avalonia.Media.Imaging.Bitmap bmp)
            {
                if (bmp.Size.Height > 0) box.Aspect = bmp.Size.Width / bmp.Size.Height;
                fallback.IsVisible = false;
                if (bitmaps.TryGetValue(id, out var entry) && entry.Source == source) bitmaps[id] = (source, bmp);
            }
            if (!UiAssetRef.TryParse(source, out _) && bitmaps.TryGetValue(id, out var cached) && cached.Source == source && cached.Bitmap is { } bmp)
            {
                image.Source = bmp;
                Shown(bmp);
            }
            else
            {
                bitmaps[id] = (source!, null);
                LoadImageInto(pluginId, source!, 480, image, Shown);
            }
        }

        // 标题 / 副标题（单行，超出省略，悬停显示全文）
        if (!string.IsNullOrWhiteSpace(title))
        {
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = FontWeight.Medium,
                Foreground = Brush(TextNormal),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Tag = TileTitleTag
            });
        }
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = WrapText(subtitle!, 11, TextMuted);
            sub.TextWrapping = TextWrapping.NoWrap;
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            sub.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(sub);
        }

        // 一行小标签
        if (tile.TryGetProperty("chips", out var chips) && chips.ValueKind == JsonValueKind.Array)
        {
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
            foreach (var c in chips.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                wrap.Children.Add(CreateChip(Str(c, "text") ?? "", Str(c, "tip"), Str(c, "icon"), Str(c, "severity")));
            }
            if (wrap.Children.Count > 0) stack.Children.Add(wrap);
        }

        // 操作按钮（等宽排满一行）
        string? firstAction = null;
        if (tile.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array && actions.GetArrayLength() > 0)
        {
            var row = new UniformGrid { Rows = 1 };
            foreach (var a in actions.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                string actionId = Str(a, "id") ?? "";
                string label = Str(a, "label") ?? "";
                bool disabled = a.TryGetProperty("disabled", out var di) && di.ValueKind == JsonValueKind.True;
                var btn = CreateActionButton(label, Str(a, "style"), null);
                btn.HorizontalAlignment = HorizontalAlignment.Stretch;
                btn.HorizontalContentAlignment = HorizontalAlignment.Center;
                btn.Margin = new Thickness(row.Children.Count == 0 ? 0 : 4, 0, 0, 0);
                btn.IsEnabled = !disabled;
                btn.Click += (_, e) =>
                {
                    e.Handled = true;
                    RaiseRow(pluginId, menuId, key, actionId, id, null);
                };
                row.Children.Add(btn);
                if (!disabled) firstAction ??= actionId;
            }
            row.Columns = row.Children.Count;
            stack.Children.Add(row);
        }

        var border = new Border
        {
            Background = Brush(PaneBackground),
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Child = stack,
            Tag = id
        };
        string tip = string.Join("\n", new[] { title, subtitle }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (tip.Length > 0) ToolTip.SetTip(border, tip);

        if (select is not null)
        {
            // 可选中：点格子任意位置选中（按钮自己处理点击）
            border.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
            border.Tapped += (_, _) => select(id);
        }
        else if (firstAction is { } fa)
        {
            box.Tapped += (_, _) => RaiseRow(pluginId, menuId, key, fa, id, null);
        }
        else
        {
            box.Cursor = null;
        }
        return border;

        static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    private static Border CreateChip(string text, string? tip, string? icon, string? severity, bool onVideo = false, bool pill = false, bool disabled = false)
    {
        var color = SeverityColor(severity);
        var foreground = Brush(severity is null ? onVideo ? Colors.White : pill ? TextSecondary : TextNormal : color);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = pill ? 5 : 4, VerticalAlignment = VerticalAlignment.Center };
        if (pill && string.IsNullOrEmpty(icon))
        {
            row.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = Brush(color),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else if (UiIcons.Create(icon, 12, onVideo ? foreground : Brush(color)) is { } iconControl)
        {
            row.Children.Add(iconControl);
        }
        if (text.Length > 0)
        {
            row.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = pill ? 12 : 11.5,
                FontWeight = pill ? FontWeight.Medium : FontWeight.SemiBold,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        var chip = new Border
        {
            CornerRadius = new CornerRadius(pill ? 10 : 6),
            Padding = pill ? new Thickness(8, 3, 9, 3) : new Thickness(7, 2, 7, 2),
            MinHeight = pill ? 24 : 22,
            BorderThickness = new Thickness(1),
            Background = Brush(Color.FromArgb(pill ? (severity is null ? (byte)22 : (byte)32) : (severity is null ? (byte)20 : (byte)36), color.R, color.G, color.B)),
            BorderBrush = Brush(Color.FromArgb(pill ? (severity is null ? (byte)75 : (byte)115) : (severity is null ? (byte)70 : (byte)100), color.R, color.G, color.B)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = disabled ? 0.5 : 1.0,
            Child = row
        };
        if (onVideo)
        {
            chip.Background = null;
            chip.BorderBrush = null;
            chip.BorderThickness = default;
            chip.Padding = new Thickness(2, 0);
            row.Effect = new DropShadowDirectionEffect
            {
                Color = Colors.Black,
                BlurRadius = 4,
                ShadowDepth = 1,
                Opacity = 1
            };
        }
        if (!string.IsNullOrWhiteSpace(tip))
        {
            ToolTip.SetTip(chip, tip);
            ToolTip.SetShowOnDisabled(chip, true);
            Avalonia.Automation.AutomationProperties.SetName(chip, tip);
        }
        return chip;
    }
}
