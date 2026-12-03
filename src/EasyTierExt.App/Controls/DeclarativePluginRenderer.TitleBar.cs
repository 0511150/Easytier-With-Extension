using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 顶栏小标签（<see cref="UiFeatures.TitleChips"/>）与图标开关（<see cref="UiFeatures.IconToggle"/>）。
/// <list type="bullet">
/// <item><c>layout: "title"</c> 的分组只取其中的 <c>chips</c>：主窗口（<see cref="TitleBarSupported"/>）把它们放到顶栏页面标题右侧（<see cref="TitleBarContent"/>），
/// 多组之间用细竖线分隔；其他宿主窗口按一行小标签显示在页面顶部。</item>
/// <item>带 <c>icon</c> 的 <c>switch</c> / <c>checkbox</c> 显示为图标按钮，关闭时右下角带叉号；相邻的图标开关与紧挨在前面的 <c>segmented</c> 排成一行。</item>
/// </list>
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    /// <summary>宿主窗口有顶栏可放插件小标签（主窗口）；为 false 时 <c>title</c> 分组显示在页面顶部。</summary>
    public bool TitleBarSupported { get; init; }

    /// <summary>本次渲染要放进顶栏的小标签（没有 <c>title</c> 分组时为 null）。</summary>
    public Control? TitleBarContent { get; private set; }

    /// <summary>顶栏小标签之间的细竖线的 Tag（测试用）。</summary>
    internal const string TitleSeparatorTag = "title-separator";

    /// <summary>图标开关的 Tag（测试用）。</summary>
    internal const string IconToggleTag = "icon-toggle";

    /// <summary>图标开关关闭时的叉号的 Tag（测试用）。</summary>
    internal const string IconToggleCrossTag = "icon-toggle-cross";

    private static bool IsTitleSection(UiSection s) =>
        string.Equals(s.Layout, "title", StringComparison.OrdinalIgnoreCase) && s.Overlay is null && s.Items.All(i => i.Type != "viewport");

    /// <summary>所有 <c>title</c> 分组里的 <c>chips</c> 排成一行，组之间（以及与宿主状态胶囊之间）用细竖线分隔；空的一组连同竖线一起隐藏。</summary>
    private Control CreateTitleChips(string pluginId, string menuId, IEnumerable<UiSection> sections, Dictionary<string, JsonElement>? cachedValues, bool leadingSeparator)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var groups = new List<(Border Separator, Panel Chips)>();

        void Refresh()
        {
            bool any = false;
            foreach (var (sep, chips) in groups)
            {
                bool visible = chips.Children.Count > 0;
                chips.IsVisible = visible;
                sep.IsVisible = visible && (any || leadingSeparator);
                any |= visible;
            }
        }

        foreach (var item in sections.SelectMany(s => s.Items).Where(i => i.Type == "chips"))
        {
            var sep = new Border
            {
                Width = 1,
                Height = 14,
                Margin = new Thickness(10, 0, 10, 0),
                Background = Brush(Color.FromArgb(255, 58, 58, 66)),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = TitleSeparatorTag
            };
            var chips = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var plain = new UiItem { Key = item.Key, Type = "chips" };
            var created = CreateChips(plain, ResolveValue(item, cachedValues));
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
            string tip = item.Disabled && !string.IsNullOrWhiteSpace(item.Subtitle) ? item.Subtitle! : (on ? "关闭" : "开启") + label;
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
