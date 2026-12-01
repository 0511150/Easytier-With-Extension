using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text.Json;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// <c>chips</c> 紧凑标签行（<see cref="UiFeatures.Chips"/>）：value 为 <c>[{ text, tip?, icon?, severity? }]</c>，
/// 每个标签宽度随文字，自动换行；<c>tip</c> 为悬停提示（完整说明）。用 <c>ui.updateValues</c> 整体替换。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private Control CreateChips(UiItem item, JsonElement? initial)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        void Rebuild(JsonElement v)
        {
            panel.Children.Clear();
            if (v.ValueKind != JsonValueKind.Array) return;
            foreach (var c in v.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                string text = c.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                string? tip = c.TryGetProperty("tip", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
                string? icon = c.TryGetProperty("icon", out var ic) && ic.ValueKind == JsonValueKind.String ? ic.GetString() : null;
                string? severity = c.TryGetProperty("severity", out var sv) && sv.ValueKind == JsonValueKind.String ? sv.GetString() : null;
                panel.Children.Add(CreateChip(text, tip, icon, severity));
            }
        }
        if (initial is { } init) Rebuild(init);
        _updaters[item.Key] = Rebuild;
        return WithOptionalHeader(item, panel);
    }

    /// <summary>
    /// <c>tile_grid</c> 缩略图网格（<see cref="UiFeatures.TileGrid"/>）：value 为
    /// <c>[{ id, image_base64?, placeholder?, chips: [chip], actions: [{ id, label, style?, disabled? }] }]</c>，
    /// 每格为缩略图（占满宽度、按图片比例）+ 一行小标签 + 操作按钮；点按钮回传 <c>action: 操作 id</c> + <c>row_id</c>，
    /// 点缩略图等同第一个可用操作。同一格图片不变时不重新解码。
    /// </summary>
    private Control CreateTileGrid(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        // 固定两栏：只有一格时也只占左栏，缩略图宽度占满单栏、高度按画面比例
        var panel = new UniformWrapPanel { MinItemWidth = 220, FixedColumns = 2, ColumnSpacing = 12, RowSpacing = 12 };
        var placeholder = WrapText(string.IsNullOrWhiteSpace(item.Placeholder) ? "暂无内容" : item.Placeholder!, 13, TextMuted);
        var root = new StackPanel { Spacing = 0 };
        root.Children.Add(placeholder);
        root.Children.Add(panel);
        var bitmaps = new Dictionary<string, (string Base64, Avalonia.Media.Imaging.Bitmap? Bitmap)>(StringComparer.Ordinal);

        void Rebuild(JsonElement v)
        {
            panel.Children.Clear();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (v.ValueKind == JsonValueKind.Array)
            {
                foreach (var tile in v.EnumerateArray())
                {
                    if (tile.ValueKind != JsonValueKind.Object) continue;
                    string id = Str(tile, "id") ?? string.Empty;
                    seen.Add(id);
                    panel.Children.Add(CreateTile(pluginId, menuId, item.Key, id, tile, bitmaps));
                }
            }
            foreach (var stale in bitmaps.Keys.Where(k => !seen.Contains(k)).ToList()) bitmaps.Remove(stale);
            placeholder.IsVisible = panel.Children.Count == 0;
        }

        Rebuild(initial ?? default);
        _updaters[item.Key] = Rebuild;
        return WithOptionalHeader(item, root);

        static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    private Border CreateTile(string pluginId, string menuId, string key, string id, JsonElement tile,
        Dictionary<string, (string Base64, Avalonia.Media.Imaging.Bitmap? Bitmap)> bitmaps)
    {
        var stack = new StackPanel { Spacing = 8 };

        // 缩略图：占满宽度、按图片比例；没有图时显示占位文字（16:9）
        string? b64 = tile.TryGetProperty("image_base64", out var ib) && ib.ValueKind == JsonValueKind.String ? ib.GetString() : null;
        string placeholderText = tile.TryGetProperty("placeholder", out var ph) && ph.ValueKind == JsonValueKind.String ? ph.GetString() ?? "" : "";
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
        if (!string.IsNullOrEmpty(b64))
        {
            if (bitmaps.TryGetValue(id, out var cached) && cached.Base64 == b64 && cached.Bitmap is { } bmp)
            {
                image.Source = bmp;
                if (bmp.Size.Height > 0) box.Aspect = bmp.Size.Width / bmp.Size.Height;
                fallback.IsVisible = false;
            }
            else
            {
                bitmaps[id] = (b64!, null);
                _ = LoadTileImageAsync(image, fallback, box, b64!, id, bitmaps);
            }
        }

        // 一行小标签
        if (tile.TryGetProperty("chips", out var chips) && chips.ValueKind == JsonValueKind.Array)
        {
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
            foreach (var c in chips.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                string text = c.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                string? tip = c.TryGetProperty("tip", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
                string? icon = c.TryGetProperty("icon", out var ic) && ic.ValueKind == JsonValueKind.String ? ic.GetString() : null;
                string? severity = c.TryGetProperty("severity", out var sv) && sv.ValueKind == JsonValueKind.String ? sv.GetString() : null;
                wrap.Children.Add(CreateChip(text, tip, icon, severity));
            }
            stack.Children.Add(wrap);
        }

        // 操作按钮（等宽排满一行）
        string? firstAction = null;
        if (tile.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array && actions.GetArrayLength() > 0)
        {
            var row = new UniformGrid { Rows = 1 };
            foreach (var a in actions.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                string actionId = a.TryGetProperty("id", out var ai) && ai.ValueKind == JsonValueKind.String ? ai.GetString() ?? "" : "";
                string label = a.TryGetProperty("label", out var al) && al.ValueKind == JsonValueKind.String ? al.GetString() ?? "" : "";
                string? style = a.TryGetProperty("style", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                bool disabled = a.TryGetProperty("disabled", out var di) && di.ValueKind == JsonValueKind.True;
                var btn = CreateActionButton(label, style, null);
                btn.HorizontalAlignment = HorizontalAlignment.Stretch;
                btn.HorizontalContentAlignment = HorizontalAlignment.Center;
                btn.Margin = new Thickness(row.Children.Count == 0 ? 0 : 4, 0, 0, 0);
                btn.IsEnabled = !disabled;
                btn.Click += (_, _) => RaiseRow(pluginId, menuId, key, actionId, id, null);
                row.Children.Add(btn);
                if (!disabled) firstAction ??= actionId;
            }
            row.Columns = row.Children.Count;
            stack.Children.Add(row);
        }
        if (firstAction is { } fa)
        {
            box.Tapped += (_, _) => RaiseRow(pluginId, menuId, key, fa, id, null);
        }
        else
        {
            box.Cursor = null;
        }

        return new Border
        {
            Background = Brush(PaneBackground),
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Child = stack,
            Tag = id
        };
    }

    private static async Task LoadTileImageAsync(Image image, TextBlock fallback, AspectBox box, string base64, string id,
        Dictionary<string, (string Base64, Avalonia.Media.Imaging.Bitmap? Bitmap)> bitmaps)
    {
        try
        {
            var bmp = await Task.Run(() => DecodeBitmap(base64, 480)).ConfigureAwait(false);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (bitmaps.TryGetValue(id, out var entry) && entry.Base64 == base64) bitmaps[id] = (base64, bmp);
                image.Source = bmp;
                if (bmp.Size.Height > 0) box.Aspect = bmp.Size.Width / bmp.Size.Height;
                fallback.IsVisible = false;
            });
        }
        catch
        {
        }
    }

    private static Border CreateChip(string text, string? tip, string? icon, string? severity)
    {
        var color = SeverityColor(severity);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (UiIcons.Create(icon, 12, Brush(color)) is { } iconControl) row.Children.Add(iconControl);
        if (text.Length > 0)
        {
            row.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(severity is null ? TextNormal : color),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        var chip = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            MinHeight = 22,
            BorderThickness = new Thickness(1),
            Background = Brush(Color.FromArgb(severity is null ? (byte)20 : (byte)36, color.R, color.G, color.B)),
            BorderBrush = Brush(Color.FromArgb(severity is null ? (byte)70 : (byte)100, color.R, color.G, color.B)),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = row
        };
        if (!string.IsNullOrWhiteSpace(tip))
        {
            ToolTip.SetTip(chip, tip);
            Avalonia.Automation.AutomationProperties.SetName(chip, tip);
        }
        return chip;
    }
}
