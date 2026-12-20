using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 任务类界面组件（主程序 <c>ui_features</c> 含 <c>item_list</c> / <c>activity</c> / <c>metrics</c> / <c>row_action_menu</c> /
/// <c>table_paging</c> / <c>table_row_detail</c> 时由插件启用）：紧凑列表、任务状态行、大号指标行、带菜单的行操作，
/// 以及可分页、可展开详情、可虚拟化滚动的表格。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private static readonly Color StripeBackground = Color.FromArgb(255, 30, 30, 35);
    private static readonly Color LinkColor = Color.FromArgb(255, 96, 165, 250);

    /// <summary>指标 / 列表状态文字的颜色：支持 #RRGGBB 十六进制色，以及 accent 蓝、success 绿、warning 橙、error 红、muted 灰，其余为标题色。</summary>
    private static Color MetricTone(string? tone)
    {
        if (!string.IsNullOrWhiteSpace(tone) && tone.TrimStart().StartsWith('#') && Color.TryParse(tone.Trim(), out var parsed))
        {
            return parsed;
        }
        return tone?.ToLowerInvariant() switch
        {
            UiTones.Accent or "info" => LinkColor,
            UiTones.Success => Color.FromArgb(255, 52, 211, 153),
            UiTones.Warning => WarningColor,
            UiTones.Error => ErrorColor,
            UiTones.Muted => TextSecondary,
            _ => TextTitle
        };
    }

    private static Control BuildDotControl(string dot, string? dotText)
    {
        var fill = Brush(MetricTone(dot));
        if (string.IsNullOrEmpty(dotText))
            return new Ellipse { Width = 8, Height = 8, Fill = fill, VerticalAlignment = VerticalAlignment.Center };
        IBrush fg = string.Equals(dot, UiTones.Error, StringComparison.OrdinalIgnoreCase)
            ? Brushes.White
            : Brush(Color.FromArgb(255, 17, 17, 22));
        return new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Background = fill,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = ItemListDotTextTag,
            Child = new TextBlock
            {
                Text = dotText,
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = fg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private void RaiseRow(string pluginId, string menuId, string key, string action, string? rowId, JsonElement? value) =>
        _ = _onUiAction(pluginId, menuId, new EventUiActionParams
        {
            MenuId = menuId,
            Key = key,
            Action = action,
            RowId = rowId,
            Value = value
        });

    // ---------------- 行操作按钮（style / menu） ----------------

    /// <summary>
    /// 行操作按钮：<c>accent</c> / <c>success</c> / <c>danger</c> 实心，<c>link</c> 为蓝色文字，<c>outline</c> 描边。
    /// 有菜单（行数据 <c>menus[id]</c> 优先，其次操作的 <c>menu</c>）时点击在按钮下方弹出，选中后回传菜单项 id 作为 value。
    /// </summary>
    private static Button CreateRowActionButton(UiRowAction act, string? style, JsonElement? menu, Action<JsonElement?> raise)
    {
        bool iconOnly = string.Equals(style, UiItemStyles.Icon, StringComparison.OrdinalIgnoreCase) && UiIcons.IsKnown(act.Icon);
        var btn = CreateActionButton(act.Label, iconOnly ? null : style, act.Icon);
        btn.Tag = act.Id;
        if (iconOnly)
        {
            // 只显示图标：文字作悬停提示
            btn.Content = UiIcons.CreateFollowingForeground(act.Icon, 16, btn);
            btn.Width = 32;
            btn.Padding = new Thickness(0);
            ToolTip.SetTip(btn, act.Label);
            Avalonia.Automation.AutomationProperties.SetName(btn, act.Label);
        }
        if (string.Equals(style, UiItemStyles.Link, StringComparison.OrdinalIgnoreCase))
        {
            // 列表里的文字链接用强调色、不加下划线（如“重新测速”）
            btn.Foreground = Brush(LinkColor);
            if (btn.Content is TextBlock tb) tb.TextDecorations = null;
            btn.Height = 30;
            btn.Padding = new Thickness(4, 0, 4, 0);
        }
        if (menu is { ValueKind: JsonValueKind.Array } items && items.GetArrayLength() > 0)
        {
            // 菜单挂在按钮上：左键点击与右键都在按钮下方弹出（轻量浮层，不占页面空间）
            var popup = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
            foreach (var mi in ScreenLayoutView.BuildMenuItems(items, id =>
            {
                popup.Close();
                raise(JsonSerializer.SerializeToElement(id));
            }))
            {
                popup.Items.Add(mi);
            }
            if (popup.Items.Count > 0)
            {
                btn.ContextMenu = popup;
                btn.Click += (_, _) => popup.Open(btn);
                return btn;
            }
        }
        btn.Click += (_, _) => raise(null);
        return btn;
    }

    private static JsonElement? RowMenu(UiRowAction act, Func<string, JsonElement?> getValue)
    {
        if (getValue("menus") is { ValueKind: JsonValueKind.Object } menus && menus.TryGetProperty(act.Id, out var own) && own.ValueKind == JsonValueKind.Array)
            return own;
        return act.Menu is { ValueKind: JsonValueKind.Array } m ? m : null;
    }

    // ---------------- 紧凑列表（item_list） ----------------

    /// <summary>勾选列列头的 Tag（测试用）。</summary>
    internal const string ItemListChecksHeaderTag = "item-list-checks-header";

    /// <summary>勾选列模式下标题后的文字链接（如“登录”）容器的 Tag（测试用）。</summary>
    internal const string ItemListTitleLinksTag = "item-list-title-links";

    /// <summary>行地址（<c>addr</c>）的 Tag（测试用）。</summary>
    internal const string ItemListAddressTag = "item-list-addr";

    /// <summary>带字母标记的行状态圆点（<c>dot_text</c>）的 Tag（测试用）。</summary>
    internal const string ItemListDotTextTag = "item-list-dot-text";

    /// <summary>列头按设备/分组筛选切换芯片的 Tag（测试用）。</summary>
    internal const string ItemListGroupFilterTag = "item-list-group-filter";

    /// <summary>可展开行的箭头与详情区的 Tag（测试用）。</summary>
    internal const string ItemListChevronTag = "item-list-chevron";
    internal const string ItemListDetailTag = "item-list-detail";

    private static bool HasPinnedListHeader(UiItem item) =>
        item.Type == "item_list" && item.Columns?.Any(c => !string.IsNullOrWhiteSpace(c.Key)) == true;

    private static double _addressWidth;

    /// <summary>地址列宽度：按 <c>255.255.255.255:65535</c> 在 12.5 号字下的宽度预留。</summary>
    private static double AddressWidth()
    {
        if (_addressWidth > 0) return _addressWidth;
        var probe = new TextBlock { Text = "255.255.255.255:65535", FontSize = 12.5 };
        probe.Measure(Size.Infinity);
        return _addressWidth = Math.Ceiling(probe.DesiredSize.Width) + 2;
    }

    /// <summary>
    /// 紧凑列表：每行一个圆角块，左侧状态圆点 + 标题，下方说明，右侧状态文字与行操作（<c>row_actions</c>，按 <c>when_key</c> 过滤）。
    /// value 为行数组 <c>[{ id, title, subtitle?, tip?, dot?, status?, addr?, menus?, ...条件字段 }]</c>（<c>tip</c>：说明的悬停提示，省略时为说明全文）；没有行时显示 <c>placeholder</c>（省略时什么都不显示）。
    /// 有勾选列时，带 <c>addr</c>（如 <c>10.10.0.9:65002</c>，主程序 3.0.0 起）的行在复选框右侧显示一个固定宽度、居中的地址（宽度按 <c>255.255.255.255:65535</c> 预留，3.0.2 起；之前在复选框左侧），空串只占位。
    /// </summary>
    private Control CreateItemList(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var actions = item.RowActions ?? [];
        var root = new StackPanel { Spacing = 8 };
        var placeholder = WrapText(item.Placeholder ?? string.Empty, 13, TextMuted);
        // inline_grid：单行，宽度够时两列（3.0.4 起）
        bool grid = string.Equals(item.Style, UiItemStyles.InlineGrid, StringComparison.OrdinalIgnoreCase);
        Panel listPanel = grid
            ? new UniformWrapPanel { MinItemWidth = 260, MaxColumns = 2, ColumnSpacing = 8, RowSpacing = 8 }
            : new StackPanel { Spacing = 8 };
        root.Children.Add(placeholder);
        root.Children.Add(listPanel);
        var cache = new Dictionary<string, (string Signature, Control Element)>(StringComparer.Ordinal);
        bool inline = grid || string.Equals(item.Style, UiItemStyles.Inline, StringComparison.OrdinalIgnoreCase);

        // 勾选列（item_list_checks）：列头一行（图标或徽标 + 勾选数量），各行按固定宽度显示复选框，行操作在最右侧（固定宽度），各行与列头天然对齐
        var checkColumns = item.Columns?.Where(c => !string.IsNullOrWhiteSpace(c.Key)).ToList() ?? [];
        const double CheckWidth = 36;
        const double ActionSpacing = 8;
        // 文字链接（style: "link"，如“登录”）紧跟在标题后面（3.0.0 起；之前在复选框左侧），其余行操作在最右侧的固定宽度槽里
        static bool IsLink(UiRowAction a) => string.Equals(a.Style, UiItemStyles.Link, StringComparison.OrdinalIgnoreCase);
        var slotActions = checkColumns.Count > 0 ? actions.Where(a => !IsLink(a)).ToList() : actions;
        // 行操作槽的宽度：图标按钮 32，文字按钮至少 72；各行与列头右侧都留这么宽，复选框才能对齐
        double actionSlot = slotActions.Count == 0 ? 0 : slotActions.Sum(a =>
            string.Equals(a.Style, UiItemStyles.Icon, StringComparison.OrdinalIgnoreCase) && UiIcons.IsKnown(a.Icon) ? 32.0 : 72.0) + (slotActions.Count - 1) * ActionSpacing;
        var countTexts = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        // 可展开的行（item_list_expand）：展开状态按行 id 保存，行数据更新、重建后保持
        var expandedIds = new HashSet<string>(StringComparer.Ordinal);
        // 按设备/分组筛选（在列头左侧以内联切换芯片呈现，不新增区域）
        var hiddenGroups = new HashSet<string>(StringComparer.Ordinal);
        string lastGroupFilterSig = string.Empty;
        JsonElement? lastAppliedValue = null;
        var groupFilterBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        var groupFilterScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Center,
            Content = groupFilterBar
        };
        bool pinned = InFillSlot && HasPinnedListHeader(item);
        Border? header = null;
        TextBlock Caption(string text) => new()
        {
            Text = text, FontSize = 12, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var summary = Caption("");
        summary.TextAlignment = TextAlignment.Left;
        var addrSpacer = new Border { Width = AddressWidth() + 10, IsVisible = false };
        if (checkColumns.Count > 0)
        {
            if (pinned)
            {
                addrSpacer.Padding = new Thickness(10, 0, 0, 0);
                addrSpacer.Child = Caption(Tr("地址", "Address"));
            }
            var badges = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var col in checkColumns)
            {
                string badgeText = string.IsNullOrWhiteSpace(col.Badge) ? (col.Label.Length > 0 ? col.Label[..1] : col.Key[..1]) : col.Badge!;
                Color bg = Color.TryParse(col.Color, out var parsed) ? parsed : Color.FromArgb(255, 75, 85, 99);
                Control badge = new Border
                {
                    Width = 24, Height = 20, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(bg),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new TextBlock { Text = badgeText, FontSize = badgeText.Length > 2 ? 9 : 10.5, FontWeight = FontWeight.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                };
                if (!string.IsNullOrWhiteSpace(col.Image))
                {
                    // 应用图标（base64 或 asset:id）；加载失败时保留文字徽标
                    var fallback = badge;
                    var host = new Panel { Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center };
                    var img = new Image { Width = 22, Height = 22, IsVisible = false };
                    RenderOptions.SetBitmapInterpolationMode(img, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
                    host.Children.Add(fallback);
                    host.Children.Add(img);
                    fallback.VerticalAlignment = VerticalAlignment.Center;
                    LoadImageInto(pluginId, col.Image!, 64, img, _ => { img.IsVisible = true; fallback.IsVisible = false; });
                    badge = host;
                }
                var count = new TextBlock { Text = "0", FontSize = 11, Foreground = Brush(TextSecondary), HorizontalAlignment = HorizontalAlignment.Center };
                countTexts[col.Key] = count;
                if (checkColumns.Count == 1)
                {
                    // 只有一列（如“接受”）：数量放在徽标左边，同一行、靠右（3.0.4 起；之前在徽标下方）
                    count.VerticalAlignment = VerticalAlignment.Center;
                    count.Margin = new Thickness(0, 0, 2, 0);
                    badges.Children.Add(count);
                    var single = new Panel { Width = CheckWidth, Background = Brushes.Transparent };
                    badge.VerticalAlignment = VerticalAlignment.Center;
                    single.Children.Add(badge);
                    ToolTip.SetTip(single, col.Label);
                    ToolTip.SetTip(count, col.Label);
                    badges.Children.Add(single);
                    continue;
                }
                if (pinned)
                {
                    badge = new Viewbox { Width = 18, Height = 18, Child = badge };
                    count.LineHeight = 13;
                }
                var cell = new StackPanel { Width = CheckWidth, Spacing = pinned ? 0 : 2, Background = Brushes.Transparent };
                cell.Children.Add(badge);
                cell.Children.Add(count);
                ToolTip.SetTip(cell, col.Label);
                badges.Children.Add(cell);
            }
            var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            if (pinned)
            {
                var headerLeft = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
                headerLeft.Children.Add(summary);
                Grid.SetColumn(groupFilterScroll, 1);
                headerLeft.Children.Add(groupFilterScroll);
                headerGrid.Children.Add(headerLeft);
            }
            else if (!string.IsNullOrWhiteSpace(item.Label))
            {
                headerGrid.Children.Add(new TextBlock { Text = item.Label, FontSize = 12.5, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center });
            }
            // 地址列在复选框右侧：有行带 addr 时列头留出同样宽度
            badges.Children.Add(addrSpacer);
            // 行的操作槽总有 6 的左边距（没有行操作时也有），列头留同样宽度才对齐
            badges.Children.Add(new Border
            {
                Width = actionSlot + 6,
                Child = pinned && actionSlot > 0 ? Caption(Tr("操作", "More")) : null
            });
            Grid.SetColumn(badges, 1);
            headerGrid.Children.Add(badges);
            // 与行的边框、内边距一致，列头才能与复选框对齐
            header = new Border
            {
                BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent,
                Padding = new Thickness(14, 0, 12, 0),
                Child = headerGrid,
                Tag = ItemListChecksHeaderTag
            };
            if (!pinned) root.Children.Insert(0, header);
        }

        Control BuildRow(JsonElement row, string id)
        {
            JsonElement? Get(string key) => row.TryGetProperty(key, out var v) ? v : null;

            var dotText = GetJsonString(row, "dot_text");
            bool hasDotText = !string.IsNullOrEmpty(dotText);
            Control? dotEl = GetJsonString(row, "dot") is { Length: > 0 } dot
                ? BuildDotControl(dot, dotText)
                : null;
            var titleText = new TextBlock
            {
                Text = GetJsonString(row, "title") ?? string.Empty,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            // 勾选列模式下的文字链接（如“登录”）紧跟在标题后面（靠左），不挤在复选框旁边
            var titleLinks = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0), Tag = ItemListTitleLinksTag
            };
            Control content;
            if (inline)
            {
                // 单行：圆点、标题、（链接、）说明在同一行，说明占剩余宽度并截断（完整文字在悬停提示里）
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*"), VerticalAlignment = VerticalAlignment.Center };
                if (dotEl is not null)
                {
                    dotEl.Margin = new Thickness(0, 0, 8, 0);
                    line.Children.Add(dotEl);
                }
                Grid.SetColumn(titleText, 1);
                line.Children.Add(titleText);
                Grid.SetColumn(titleLinks, 2);
                line.Children.Add(titleLinks);
                var groupLabel = GetJsonString(row, "group_label");
                var groupColor = GetJsonString(row, "group_color");
                var sub = GetJsonString(row, "subtitle");
                if (!string.IsNullOrEmpty(groupLabel) || !string.IsNullOrEmpty(sub))
                {
                    var subText = new TextBlock
                    {
                        FontSize = 12.5,
                        Foreground = Brush(TextSecondary),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(10, 0, 0, 0)
                    };
                    if (!string.IsNullOrEmpty(groupLabel))
                    {
                        subText.Inlines!.Add(new Run(groupLabel)
                        {
                            Foreground = Brush(MetricTone(groupColor)),
                            FontWeight = FontWeight.Medium
                        });
                        if (!string.IsNullOrEmpty(sub))
                        {
                            subText.Inlines.Add(new Run(" · " + sub));
                        }
                    }
                    else
                    {
                        subText.Text = sub!;
                    }
                    var fallbackTip = !string.IsNullOrEmpty(groupLabel) && !string.IsNullOrEmpty(sub)
                        ? $"{groupLabel} · {sub}"
                        : (groupLabel ?? sub ?? string.Empty);
                    ToolTip.SetTip(subText, GetJsonString(row, "tip") is { Length: > 0 } tip ? tip : fallbackTip);
                    Grid.SetColumn(subText, 3);
                    line.Children.Add(subText);
                }
                content = line;
            }
            else
            {
                var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                if (dotEl is not null) titleLine.Children.Add(dotEl);
                titleLine.Children.Add(titleText);
                titleLinks.Margin = new Thickness(0);
                titleLine.Children.Add(titleLinks);
                var stack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
                stack.Children.Add(titleLine);
                if (GetJsonString(row, "subtitle") is { Length: > 0 } subtitle)
                {
                    var subLine = new TextBlock
                    {
                        Text = subtitle,
                        FontSize = 12.5,
                        Foreground = Brush(TextSecondary),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        // 有圆点时与标题文字对齐（标题后的链接容器不算）
                        Margin = new Thickness(dotEl is not null ? (hasDotText ? 24 : 16) : 0, 0, 0, 0)
                    };
                    if (GetJsonString(row, "tip") is { Length: > 0 } tip) ToolTip.SetTip(subLine, tip);
                    stack.Children.Add(subLine);
                }
                content = stack;
            }

            var right = new FlowPanel { ColumnSpacing = 10, RowSpacing = 6, AlignRight = true };
            string statusText = string.Empty;
            string? tone = null;
            if (Get("status") is { } st)
            {
                if (st.ValueKind == JsonValueKind.Object)
                {
                    statusText = GetJsonString(st, "text") ?? string.Empty;
                    tone = GetJsonString(st, "tone");
                }
                else
                {
                    statusText = FormatJsonValue(st);
                }
            }
            if (statusText.Length > 0)
            {
                right.Children.Add(new TextBlock
                {
                    Text = statusText,
                    FontSize = 13,
                    Foreground = Brush(tone is null ? TextSecondary : MetricTone(tone)),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 260
                });
            }
            Panel actionsPanel = right;
            Panel? linksPanel = null;
            if (checkColumns.Count > 0)
            {
                // 状态文字（可选，靠右）｜各勾选列（固定宽度）｜地址（固定宽度）｜行操作（最右侧，固定宽度）
                var checkGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto"), VerticalAlignment = VerticalAlignment.Center };
                var lead = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                if (right.Children.Count > 0)
                {
                    var status = right.Children[0];
                    right.Children.Clear();
                    lead.Children.Add(status);
                }
                checkGrid.Children.Add(lead);
                linksPanel = titleLinks;
                if (Get("addr") is { ValueKind: JsonValueKind.String } addrEl)
                {
                    // 地址列：在复选框右侧，固定宽度（按最长的 IPv4:端口 预留），文字居中
                    var addr = addrEl.GetString() ?? string.Empty;
                    var addrText = new TextBlock
                    {
                        Text = addr,
                        FontSize = 12.5,
                        Foreground = Brush(TextSecondary),
                        TextAlignment = TextAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Width = AddressWidth(),
                        Margin = new Thickness(10, 0, 0, 0),
                        Tag = ItemListAddressTag
                    };
                    if (addr.Length > 0) ToolTip.SetTip(addrText, addr);
                    Grid.SetColumn(addrText, 2);
                    checkGrid.Children.Add(addrText);
                    addrSpacer.IsVisible = true;
                }
                var checks = new StackPanel { Orientation = Orientation.Horizontal };
                var rowChecks = Get("checks");
                var disabledChecks = Get("checks_disabled") is { ValueKind: JsonValueKind.Array } da
                    ? da.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal)
                    : [];
                foreach (var col in checkColumns)
                {
                    var cell = new Panel { Width = CheckWidth };
                    if (rowChecks is { ValueKind: JsonValueKind.Object } rc && rc.TryGetProperty(col.Key, out var cv) && cv.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        var box = new CheckBox
                        {
                            IsChecked = cv.ValueKind == JsonValueKind.True,
                            IsEnabled = !disabledChecks.Contains(col.Key),
                            MinWidth = 0, Padding = new Thickness(0),
                            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                            Tag = col.Key
                        };
                        ToolTip.SetTip(box, col.Label);
                        string colKey = col.Key;
                        box.IsCheckedChanged += (_, _) =>
                            RaiseRow(pluginId, menuId, item.Key, "check", id, JsonSerializer.SerializeToElement(new { column = colKey, @checked = box.IsChecked == true }));
                        cell.Children.Add(box);
                    }
                    checks.Children.Add(cell);
                }
                Grid.SetColumn(checks, 1);
                checkGrid.Children.Add(checks);
                // 行操作槽固定宽度、按钮靠右：各行的“⋯”对齐，列头右侧留同样宽度
                var acts = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = ActionSpacing, VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                var actsSlot = new Panel { Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                if (actionSlot > 0) actsSlot.Width = actionSlot;
                actsSlot.Children.Add(acts);
                Grid.SetColumn(actsSlot, 3);
                checkGrid.Children.Add(actsSlot);
                right.Children.Add(checkGrid);
                actionsPanel = acts;
            }
            foreach (var act in actions)
            {
                if (!RowActionVisible(act, Get)) continue;
                var btn = CreateRowActionButton(act, act.Style, RowMenu(act, Get),
                    value => RaiseRow(pluginId, menuId, item.Key, act.Id, id, value));
                if (!IsLink(act) && !string.Equals(act.Style, UiItemStyles.Icon, StringComparison.OrdinalIgnoreCase)) btn.MinWidth = 72;
                (linksPanel is not null && IsLink(act) ? linksPanel : actionsPanel).Children.Add(btn);
            }
            // 没有链接时不占位（标题与说明之间不多出空白）
            titleLinks.IsVisible = titleLinks.Children.Count > 0;

            var rowBorder = new Border
            {
                Background = Brush(PaneBackground),
                BorderBrush = Brush(PaneBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = inline ? new Thickness(14, 6, 12, 6) : new Thickness(14, 10, 12, 10),
                Tag = id,
                Child = new LabeledRow(content, right) { LabelMinWidth = 140, MinRowHeight = inline ? 30 : 36, Spacing = 12, StackSpacing = 8 }
            };
            if (item.Expandable && Get("detail") is { ValueKind: JsonValueKind.Array or JsonValueKind.String } detail)
            {
                MakeExpandable(rowBorder, content, detail, id);
            }
            return rowBorder;
        }

        // 行左侧加箭头，详情放在行内下方；点击行（不含按钮、复选框、输入框）展开 / 收起并回传 toggle
        void MakeExpandable(Border rowBorder, Control content, JsonElement detail, string id)
        {
            var chevron = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M 4.5,2.5 L 8,6 L 4.5,9.5"),
                Stroke = Brush(TextSecondary),
                StrokeThickness = 1.5,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                Width = 12, Height = 12, Stretch = Stretch.None,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Tag = ItemListChevronTag
            };
            if (content is Grid line && line.ColumnDefinitions.Count > 0)
            {
                // 单行：箭头放在圆点前面
                line.ColumnDefinitions.Insert(0, new ColumnDefinition(GridLength.Auto));
                foreach (var child in line.Children) Grid.SetColumn(child, Grid.GetColumn(child) + 1);
                line.Children.Add(chevron);
            }
            else if (content is StackPanel stack && stack.Children.Count > 0 && stack.Children[0] is StackPanel titleLine)
            {
                titleLine.Children.Insert(0, chevron);
            }

            var lines = new StackPanel { Spacing = 6 };
            if (detail.ValueKind == JsonValueKind.String)
            {
                lines.Children.Add(WrapText(detail.GetString() ?? string.Empty, 12.5, TextSecondary));
            }
            else
            {
                foreach (var entry in detail.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
                {
                    var one = new StackPanel { Spacing = 1 };
                    one.Children.Add(new TextBlock
                    {
                        Text = GetJsonString(entry, "title") ?? string.Empty, FontSize = 12.5, FontWeight = FontWeight.SemiBold,
                        Foreground = Brush(TextTitle), TextWrapping = TextWrapping.Wrap
                    });
                    if (GetJsonString(entry, "text") is { Length: > 0 } t) one.Children.Add(WrapText(t, 12, TextSecondary));
                    lines.Children.Add(one);
                }
            }
            var detailBox = new Border
            {
                BorderBrush = Brush(PaneBorder),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Margin = new Thickness(0, 8, 0, 0),
                Padding = new Thickness(18, 8, 4, 2),
                Child = lines,
                Tag = ItemListDetailTag
            };
            var header = rowBorder.Child!;
            rowBorder.Child = null;
            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(detailBox);
            rowBorder.Child = body;

            void Show(bool expanded)
            {
                detailBox.IsVisible = expanded;
                chevron.RenderTransform = expanded ? new RotateTransform(90) : null;
            }
            Show(expandedIds.Contains(id));
            rowBorder.Cursor = new Cursor(StandardCursorType.Hand);
            // 整行（不含详情区）都可以点：标题、说明与行内空白处
            // 在这一行上按下并松开左键才算点击（从别处拖过来松开不算）
            bool pressed = false;
            rowBorder.PointerPressed += (_, e) => pressed = e.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed;
            rowBorder.PointerReleased += (_, e) =>
            {
                if (!pressed || e.InitialPressMouseButton != MouseButton.Left) return;
                pressed = false;
                if (e.Source is Visual v && (v.FindAncestorOfType<Button>(true) is not null || v.FindAncestorOfType<ToggleButton>(true) is not null
                                              || v.FindAncestorOfType<TextBox>(true) is not null || v.GetSelfAndVisualAncestors().Contains(detailBox))) return;
                bool expanded = expandedIds.Add(id) || !expandedIds.Remove(id);
                Show(expanded);
                RaiseRow(pluginId, menuId, item.Key, "toggle", id, JsonSerializer.SerializeToElement(new { expanded }));
            };
        }

        void Apply(JsonElement? v)
        {
            lastAppliedValue = v?.Clone();
            JsonElement? list = v switch
            {
                { ValueKind: JsonValueKind.Array } arr => arr,
                { ValueKind: JsonValueKind.Object } obj when obj.TryGetProperty("rows", out var r) => r,
                _ => null
            };
            if (list is not { ValueKind: JsonValueKind.Array } rows) return;

            // 收集按行顺序出现的不重复设备/分组（用于列头内联筛选芯片）
            var groups = new List<(string Id, string Label, string? Color)>();
            var seenGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var gid = GetJsonString(row, "group_id");
                var glabel = GetJsonString(row, "group_label");
                if (!string.IsNullOrEmpty(gid) && !string.IsNullOrEmpty(glabel) && seenGroups.Add(gid))
                {
                    groups.Add((gid, glabel, GetJsonString(row, "group_color")));
                }
            }
            if (pinned)
            {
                string filterSig = string.Join('|', groups.Select(g => $"{g.Id}:{g.Label}:{g.Color}:{(hiddenGroups.Contains(g.Id) ? 0 : 1)}"));
                if (filterSig != lastGroupFilterSig)
                {
                    lastGroupFilterSig = filterSig;
                    groupFilterBar.Children.Clear();
                    groupFilterBar.IsVisible = groups.Count > 0;
                    foreach (var g in groups)
                    {
                        bool hidden = hiddenGroups.Contains(g.Id);
                        var c = MetricTone(g.Color);
                        var chipDot = new Ellipse
                        {
                            Width = 6, Height = 6,
                            Fill = Brush(c),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        var chipText = new TextBlock
                        {
                            Text = g.Label,
                            FontSize = 11.5,
                            FontWeight = hidden ? FontWeight.Normal : FontWeight.Medium,
                            Foreground = Brush(c),
                            TextDecorations = hidden ? TextDecorations.Strikethrough : null,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        var chipStack = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 4,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        chipStack.Children.Add(chipDot);
                        chipStack.Children.Add(chipText);
                        var chip = new Border
                        {
                            CornerRadius = new CornerRadius(10),
                            Padding = new Thickness(7, 2, 7, 2),
                            Background = new SolidColorBrush(hidden ? Color.FromArgb(18, 156, 163, 175) : Color.FromArgb(30, c.R, c.G, c.B)),
                            BorderBrush = new SolidColorBrush(hidden ? Color.FromArgb(60, 156, 163, 175) : Color.FromArgb(115, c.R, c.G, c.B)),
                            BorderThickness = new Thickness(1),
                            Opacity = hidden ? 0.45 : 1.0,
                            Cursor = new Cursor(StandardCursorType.Hand),
                            Child = chipStack,
                            Tag = ItemListGroupFilterTag
                        };
                        ToolTip.SetTip(chip, hidden
                            ? Tr($"已隐藏“{g.Label}”，点击显示", $"\"{g.Label}\" is hidden. Click to show")
                            : Tr($"点击隐藏“{g.Label}”", $"Click to hide \"{g.Label}\""));
                        string capturedId = g.Id;
                        chip.PointerPressed += (_, e) =>
                        {
                            if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) return;
                            if (!hiddenGroups.Add(capturedId)) hiddenGroups.Remove(capturedId);
                            Apply(lastAppliedValue);
                        };
                        groupFilterBar.Children.Add(chip);
                    }
                }
            }

            var wanted = new List<Control>();
            var kept = new HashSet<string>(StringComparer.Ordinal);
            var visibleRows = new List<JsonElement>();
            int index = 0;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                string id = GetJsonString(row, "id") ?? $"#{index}";
                index++;
                var gid = GetJsonString(row, "group_id");
                if (!string.IsNullOrEmpty(gid) && hiddenGroups.Contains(gid)) continue;
                if (!kept.Add(id)) continue;
                visibleRows.Add(row);
                string signature = row.GetRawText();
                if (!cache.TryGetValue(id, out var entry) || entry.Signature != signature)
                {
                    entry = (signature, BuildRow(row.Clone(), id));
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
            if (pinned)
            {
                summary.Text = addrSpacer.IsVisible
                    ? Tr($"服务名称 · {wanted.Count}", $"Services · {wanted.Count}")
                    : Tr($"名称 · {wanted.Count}", $"Name · {wanted.Count}");
            }
            listPanel.IsVisible = wanted.Count > 0;
            placeholder.IsVisible = wanted.Count == 0 && !string.IsNullOrWhiteSpace(item.Placeholder);

            // 列头的勾选数量（按当前显示的设备统计）
            foreach (var (key, text) in countTexts)
            {
                int n = visibleRows.Count(r => r.TryGetProperty("checks", out var c)
                                               && c.ValueKind == JsonValueKind.Object && c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True);
                text.Text = n.ToString();
            }
        }

        listPanel.IsVisible = false;
        placeholder.IsVisible = !string.IsNullOrWhiteSpace(item.Placeholder);
        Apply(initial ?? (item.Rows is { } r0 ? JsonSerializer.SerializeToElement(r0) : null));
        _updaters[item.Key] = v => Apply(v);
        if (!pinned || header is null) return WithOptionalHeader(item, root);

        var frame = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 5 };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = root
        };
        // Keep the checks aligned even when the platform reserves space for a scrollbar.
        void AlignHeader(object? sender, SizeChangedEventArgs args) =>
            header.Margin = new Thickness(0, 0, Math.Max(0, scroll.Bounds.Width - root.Bounds.Width), 0);
        scroll.SizeChanged += AlignHeader;
        root.SizeChanged += AlignHeader;
        Grid.SetRow(scroll, 1);
        frame.Children.Add(header);
        frame.Children.Add(scroll);
        return WithOptionalHeader(item, frame);
    }

    // ---------------- 任务状态行（activity） ----------------

    /// <summary>
    /// 任务状态行：左侧转圈（<c>busy</c>）或状态图标（<c>severity</c>），文字与说明，可选进度条（<c>progress</c> 0~100），右侧按钮（<c>actions: [{ id, label, style? }]</c>，
    /// 点击回传 <c>action: &lt;id&gt;</c>）。刷新值为 string（只换文字）或完整对象。
    /// </summary>
    private Control CreateActivity(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var spinner = new BusySpinner { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        var glyph = new TextBlock { FontSize = 15, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        var text = new TextBlock { FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Brush(TextTitle), TextWrapping = TextWrapping.Wrap };
        var sub = WrapText(string.Empty, 12, TextSecondary);
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, MinHeight = 5, MinWidth = 0, Margin = new Thickness(0, 6, 0, 0), IsVisible = false };
        var textStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(text);
        textStack.Children.Add(sub);
        textStack.Children.Add(bar);

        var left = new Grid { ColumnSpacing = 12 };
        left.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        left.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
        var indicator = new Panel { VerticalAlignment = VerticalAlignment.Center };
        indicator.Children.Add(spinner);
        indicator.Children.Add(glyph);
        left.Children.Add(indicator);
        Grid.SetColumn(textStack, 1);
        left.Children.Add(textStack);

        var buttons = new FlowPanel { ColumnSpacing = 8, RowSpacing = 8, AlignRight = true };
        string actionsSignature = string.Empty;

        void Apply(JsonElement? v)
        {
            if (v is { ValueKind: JsonValueKind.String } s)
            {
                text.Text = s.GetString();
                return;
            }
            if (v is not { ValueKind: JsonValueKind.Object } o) return;
            text.Text = GetJsonString(o, "text") ?? string.Empty;
            string? subText = GetJsonString(o, "sub");
            sub.Text = subText ?? string.Empty;
            sub.IsVisible = !string.IsNullOrEmpty(subText);

            bool busy = o.TryGetProperty("busy", out var b) && b.ValueKind == JsonValueKind.True;
            string? severity = GetJsonString(o, "severity");
            spinner.IsVisible = busy;
            glyph.IsVisible = !busy && severity is not null;
            if (glyph.IsVisible)
            {
                glyph.Text = AlertGlyph(severity);
                glyph.Foreground = Brush(AlertColor(severity));
            }
            indicator.IsVisible = spinner.IsVisible || glyph.IsVisible;

            if (o.TryGetProperty("progress", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double pv))
            {
                bar.IsVisible = true;
                bar.IsIndeterminate = pv < 0;
                if (pv >= 0) bar.Value = Math.Clamp(pv, 0, 100);
            }
            else
            {
                bar.IsVisible = false;
            }

            string signature = o.TryGetProperty("actions", out var acts) ? acts.GetRawText() : string.Empty;
            if (signature != actionsSignature)
            {
                actionsSignature = signature;
                buttons.Children.Clear();
                if (acts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in acts.EnumerateArray())
                    {
                        string? id = GetJsonString(a, "id");
                        string? label = GetJsonString(a, "label");
                        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(label)) continue;
                        var btn = CreateActionButton(label, GetJsonString(a, "style"), null);
                        btn.Tag = id;
                        btn.MinWidth = 64;
                        btn.IsEnabled = !(a.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True);
                        btn.Click += (_, _) => RaiseRow(pluginId, menuId, item.Key, id, null, null);
                        buttons.Children.Add(btn);
                    }
                }
            }
            buttons.IsVisible = buttons.Children.Count > 0;
        }

        Apply(initial);
        _updaters[item.Key] = v => Apply(v);
        return new Border
        {
            Background = Brush(PaneBackground),
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Child = new LabeledRow(left, buttons) { LabelMinWidth = 180, MinRowHeight = 36, Spacing = 12, StackSpacing = 10 }
        };
    }

    // ---------------- 大号指标行（metrics） ----------------

    /// <summary>
    /// 大号指标行：可选标题行（<c>severity</c> 圆点 + <c>title</c>，右侧文字操作 <c>actions</c>），下方等宽分列的指标
    /// <c>items: [{ label, value, unit?, tone? }]</c>（数字大号、单位小号），可选 <c>note</c> 小字说明。
    /// 指标数量与标签不变时原地更新文字（实时刷新不闪烁）。
    /// </summary>
    private Control CreateMetrics(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { FontSize = 13.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleLine.Children.Add(dot);
        titleLine.Children.Add(title);
        var links = new FlowPanel { ColumnSpacing = 8, RowSpacing = 4, AlignRight = true };
        var header = new LabeledRow(titleLine, links) { LabelMinWidth = 120, MinRowHeight = 24, Spacing = 12, StackSpacing = 4 };
        var cells = new UniformWrapPanel { MinItemWidth = 120, ColumnSpacing = 16, RowSpacing = 10 };
        var note = WrapText(string.Empty, 12, TextMuted);
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(header);
        stack.Children.Add(cells);
        stack.Children.Add(note);

        string cellsSignature = "\0";
        string linksSignature = "\0";
        var valueBlocks = new List<(TextBlock Value, TextBlock Unit)>();

        void Apply(JsonElement? v)
        {
            if (v is not { ValueKind: JsonValueKind.Object } o) return;
            string? titleText = GetJsonString(o, "title");
            string? severity = GetJsonString(o, "severity");
            title.Text = titleText ?? string.Empty;
            title.Foreground = Brush(severity is null ? TextTitle : MetricTone(severity == "info" ? UiTones.Accent : severity));
            dot.Fill = Brush(MetricTone(severity == "info" ? UiTones.Accent : severity));
            dot.IsVisible = severity is not null && !string.IsNullOrEmpty(titleText);

            string ls = o.TryGetProperty("actions", out var acts) ? acts.GetRawText() : string.Empty;
            if (ls != linksSignature)
            {
                linksSignature = ls;
                links.Children.Clear();
                if (acts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in acts.EnumerateArray())
                    {
                        string? id = GetJsonString(a, "id");
                        string? label = GetJsonString(a, "label");
                        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(label)) continue;
                        var btn = CreateActionButton(label, null, null, textButton: true);
                        btn.Tag = id;
                        btn.Foreground = Brush(LinkColor);
                        btn.Height = 26;
                        btn.Click += (_, _) => RaiseRow(pluginId, menuId, item.Key, id, null, null);
                        links.Children.Add(btn);
                    }
                }
            }
            header.IsVisible = !string.IsNullOrEmpty(titleText) || links.Children.Count > 0;

            var entries = new List<(string Label, string Value, string Unit, string? Tone)>();
            if (o.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in items.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    entries.Add((GetJsonString(e, "label") ?? string.Empty, GetJsonString(e, "value") ?? "-",
                        GetJsonString(e, "unit") ?? string.Empty, GetJsonString(e, "tone")));
                }
            }
            string cs = string.Join("\n", entries.Select(e => e.Label));
            if (cs != cellsSignature)
            {
                cellsSignature = cs;
                cells.Children.Clear();
                valueBlocks.Clear();
                foreach (var e in entries)
                {
                    var cell = new StackPanel { Spacing = 2 };
                    cell.Children.Add(new TextBlock { Text = e.Label, FontSize = 12, Foreground = Brush(TextSecondary), TextTrimming = TextTrimming.CharacterEllipsis });
                    var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                    var value = new TextBlock { FontSize = 26, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Bottom };
                    var unit = new TextBlock { FontSize = 12, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5) };
                    line.Children.Add(value);
                    line.Children.Add(unit);
                    cell.Children.Add(line);
                    cells.Children.Add(cell);
                    valueBlocks.Add((value, unit));
                }
            }
            for (int i = 0; i < entries.Count && i < valueBlocks.Count; i++)
            {
                valueBlocks[i].Value.Text = entries[i].Value;
                valueBlocks[i].Value.Foreground = Brush(MetricTone(entries[i].Tone));
                valueBlocks[i].Unit.Text = entries[i].Unit;
                valueBlocks[i].Unit.IsVisible = entries[i].Unit.Length > 0;
            }
            cells.IsVisible = entries.Count > 0;

            string? noteText = GetJsonString(o, "note");
            note.Text = noteText ?? string.Empty;
            note.IsVisible = !string.IsNullOrEmpty(noteText);
        }

        Apply(initial);
        _updaters[item.Key] = v => Apply(v);
        return new Border
        {
            Background = Brush(PaneBackground),
            BorderBrush = Brush(PaneBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 14),
            Child = stack
        };
    }

    // ---------------- 扩展表格（page_size / expandable / 行操作菜单 / 填充分组） ----------------

    /// <summary>需要扩展表格的情况：分页、可展开、行操作带菜单，或位于填充分组的最后一项。</summary>
    private bool NeedsRichTable(UiItem item) =>
        item.PageSize is > 0 || item.Expandable || InFillSlot ||
        (item.RowActions?.Any(a => a.Menu is { ValueKind: JsonValueKind.Array }) ?? false);

    /// <summary>每页 / 行数上限（防止插件下发的 page_size 过大）。</summary>
    private const int MaxPageSize = 200;

    /// <summary>
    /// 扩展表格：行间隔底色，点击可展开详情（<c>expandable</c>，行数据 <c>detail</c> 存在时展开，带过渡动画），
    /// <c>page_size</c> 分页；位于填充分组时改为撑满剩余高度的虚拟化滚动列表（只布局可见行）。
    /// </summary>
    private Control CreateRichTable(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        const double minColumnWidth = 96;
        var columns = item.Columns ?? [];
        var actions = item.RowActions ?? [];
        bool fill = InFillSlot;
        int pageSize = Math.Clamp(item.PageSize ?? 0, 0, MaxPageSize);
        double actionsWidth = actions.Count > 0 ? actions.Count * 72 + (actions.Count - 1) * 6 : 0;
        double chevronWidth = item.Expandable ? 22 : 0;
        double minTableWidth = columns.Count * minColumnWidth + actionsWidth + chevronWidth + 24;

        Grid ColumnsGrid()
        {
            var g = new Grid();
            foreach (var _ in columns) g.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
            if (actions.Count > 0) g.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(actionsWidth)));
            if (chevronWidth > 0) g.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(chevronWidth)));
            return g;
        }

        TextBlock Cell(string text, bool header) => new()
        {
            Text = text,
            FontSize = header ? 12 : 13,
            FontWeight = header ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = Brush(header ? TextSecondary : TextNormal),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0)
        };

        // 表头
        var headerGrid = ColumnsGrid();
        for (int c = 0; c < columns.Count; c++)
        {
            var h = Cell(columns[c].Label, true);
            Grid.SetColumn(h, c);
            headerGrid.Children.Add(h);
        }
        var headerBorder = new Border { Padding = new Thickness(12, 4, 12, 4), Child = headerGrid };

        var placeholder = WrapText(string.IsNullOrWhiteSpace(item.Placeholder) ? Tr("暂无数据", "No data") : item.Placeholder!, 13, TextMuted);
        placeholder.Margin = new Thickness(12, 8, 12, 8);

        // 行容器：填充分组用虚拟化列表，否则为普通纵向排列 + 分页
        var rowItems = new ObservableCollection<Control>();
        Control rowsHost;
        StackPanel? pagePanel = null;
        if (fill)
        {
            var list = new ItemsControl
            {
                ItemsSource = rowItems,
                ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
            };
            rowsHost = new ScrollViewer
            {
                Content = list,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
        }
        else
        {
            pagePanel = new StackPanel { Spacing = 0 };
            rowsHost = pagePanel;
        }

        var prev = new Button { Content = Tr("上一页", "Previous"), MinWidth = 0, Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        var next = new Button { Content = Tr("下一页", "Next"), MinWidth = 0, Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        var pageText = new TextBlock { FontSize = 12, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center };
        var pager = new FlowPanel { ColumnSpacing = 8, RowSpacing = 6, AlignRight = true, IsVisible = false, Margin = new Thickness(0, 6, 0, 0) };
        pager.Children.Add(pageText);
        pager.Children.Add(prev);
        pager.Children.Add(next);

        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        body.RowDefinitions.Add(new RowDefinition(fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto));
        body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        body.Children.Add(headerBorder);
        Grid.SetRow(placeholder, 1);
        body.Children.Add(placeholder);
        Grid.SetRow(rowsHost, 2);
        body.Children.Add(rowsHost);
        Grid.SetRow(pager, 3);
        body.Children.Add(pager);
        body.Width = minTableWidth;

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        };
        scroller.SizeChanged += (_, e) => body.Width = Math.Max(minTableWidth, e.NewSize.Width);

        var views = new Dictionary<string, TableRowView>(StringComparer.Ordinal);
        List<(string Id, JsonElement Row)> rows = [];
        int page = 0;

        TableRowView ViewFor(string id)
        {
            if (!views.TryGetValue(id, out var view))
            {
                view = new TableRowView(id, columns, actions, ColumnsGrid, Cell, chevronWidth > 0,
                    (action, value) => RaiseRow(pluginId, menuId, item.Key, action, id, value));
                views[id] = view;
            }
            return view;
        }

        void Show()
        {
            int pages = pageSize > 0 && !fill ? Math.Max(1, (rows.Count + pageSize - 1) / pageSize) : 1;
            page = Math.Clamp(page, 0, pages - 1);
            var shown = pageSize > 0 && !fill ? rows.Skip(page * pageSize).Take(pageSize).ToList() : rows;
            var wanted = new List<Control>(shown.Count);
            for (int i = 0; i < shown.Count; i++)
            {
                var view = ViewFor(shown[i].Id);
                view.Update(shown[i].Row, i % 2 == 0);
                wanted.Add(view.Root);
            }

            if (fill)
            {
                // 行控件就是列表项（虚拟化面板只布局可见的行）。只有新增 / 删除位于末尾、或原位替换时增量修改，
                // 保持滚动位置；顺序变化（如新记录插到最前）时整体替换
                var current = rowItems.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
                bool reorder = wanted.Select((c, i) => current.TryGetValue(c, out int at) && at != i).Any(moved => moved);
                if (reorder)
                {
                    rowItems.Clear();
                    foreach (var el in wanted) rowItems.Add(el);
                }
                else
                {
                    while (rowItems.Count > wanted.Count) rowItems.RemoveAt(rowItems.Count - 1);
                    for (int i = 0; i < wanted.Count; i++)
                    {
                        if (i >= rowItems.Count) rowItems.Add(wanted[i]);
                        else if (!ReferenceEquals(rowItems[i], wanted[i])) rowItems[i] = wanted[i];
                    }
                }
            }
            else
            {
                bool unchanged = pagePanel!.Children.Count == wanted.Count &&
                                 wanted.Select((e, i) => ReferenceEquals(pagePanel.Children[i], e)).All(same => same);
                if (!unchanged)
                {
                    pagePanel.Children.Clear();
                    foreach (var el in wanted)
                    {
                        DetachFromParent(el);
                        pagePanel.Children.Add(el);
                    }
                }
            }

            placeholder.IsVisible = rows.Count == 0;
            rowsHost.IsVisible = rows.Count > 0;
            pager.IsVisible = pages > 1;
            pageText.Text = Tr($"第 {page + 1} / {pages} 页 · 共 {rows.Count} 条", $"Page {page + 1} of {pages} · {rows.Count} " + (rows.Count == 1 ? "item" : "items"));
            prev.IsEnabled = page > 0;
            next.IsEnabled = page < pages - 1;
        }

        void Apply(JsonElement? v)
        {
            if (v is not { ValueKind: JsonValueKind.Array } arr) return;
            var list = new List<(string, JsonElement)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int index = 0;
            foreach (var r in arr.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;
                string id = r.TryGetProperty("row_id", out var rid) && rid.ValueKind != JsonValueKind.Null ? FormatJsonValue(rid) : $"#{index}";
                index++;
                if (!seen.Add(id)) continue;
                list.Add((id, r.Clone()));
            }
            rows = list;
            foreach (var stale in views.Keys.Where(k => !seen.Contains(k)).ToList()) views.Remove(stale);
            Show();
        }

        prev.Click += (_, _) => { page--; Show(); };
        next.Click += (_, _) => { page++; Show(); };

        Apply(initial ?? (item.Rows is { } r0 ? JsonSerializer.SerializeToElement(r0) : null));
        if (rows.Count == 0) Show();
        _updaters[item.Key] = v => Apply(v);
        return WithOptionalTableHeader(item, scroller);
    }

    /// <summary>扩展表格的一行：单元格与详情分别比较，只有变化的部分重建；详情展开 / 收起带过渡动画。</summary>
    internal sealed class TableRowView
    {
        private readonly string _id;
        private readonly IReadOnlyList<UiTableColumn> _columns;
        private readonly IReadOnlyList<UiRowAction> _actions;
        private readonly Func<Grid> _newGrid;
        private readonly Func<string, bool, TextBlock> _cell;
        private readonly bool _expandable;
        private readonly Action<string, JsonElement?> _raise;
        private readonly Border _rowBorder;
        private readonly Border _detailBox;
        private readonly RevealHost _detail;
        private readonly TextBlock? _chevron;
        private string? _cellsSignature;
        private string? _detailSignature;

        public StackPanel Root { get; }

        internal bool Expanded => _detail.TargetVisible;

        public TableRowView(string id, IReadOnlyList<UiTableColumn> columns, IReadOnlyList<UiRowAction> actions, Func<Grid> newGrid,
            Func<string, bool, TextBlock> cell, bool expandable, Action<string, JsonElement?> raise)
        {
            _id = id;
            _columns = columns;
            _actions = actions;
            _newGrid = newGrid;
            _cell = cell;
            _expandable = expandable;
            _raise = raise;
            _rowBorder = new Border { Padding = new Thickness(12, 0, 12, 0), MinHeight = 34, CornerRadius = new CornerRadius(4) };
            if (expandable)
            {
                _chevron = new TextBlock { Text = "⌄", FontSize = 13, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
                _rowBorder.Cursor = new Cursor(StandardCursorType.Hand);
                _rowBorder.PointerReleased += (_, e) =>
                {
                    if (e.InitialPressMouseButton is MouseButton.Right or MouseButton.Middle) return;
                    // 点击行内按钮时不切换展开
                    if (e.Source is Visual src && src.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
                    _raise("toggle", null);
                };
            }
            _detailBox = new Border
            {
                Background = Brush(PaneBackground),
                BorderBrush = Brush(PaneBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 4, 0, 6)
            };
            _detail = new RevealHost(_detailBox, false);
            Root = new StackPanel { Spacing = 0, Tag = id, Margin = new Thickness(0, 0, 0, 3) };
            Root.Children.Add(_rowBorder);
            Root.Children.Add(_detail);
        }

        public void Update(JsonElement row, bool stripe)
        {
            _rowBorder.Background = Brush(stripe ? StripeBackground : Colors.Transparent);
            string cellsSignature = string.Join("\u0001", _columns.SelectMany(c => new[] { c.Key, c.TooltipKey }).Select(k => k is not null && row.TryGetProperty(k, out var v) ? v.GetRawText() : string.Empty)) +
                                    "\u0002" + string.Join("\u0001", _actions.Select(a => RowActionVisible(a, k => row.TryGetProperty(k, out var v) ? v : null)
                                        ? a.Id + (RowMenu(a, k => row.TryGetProperty(k, out var v) ? v : null)?.GetRawText() ?? string.Empty) : string.Empty));
            if (cellsSignature != _cellsSignature)
            {
                _cellsSignature = cellsSignature;
                var grid = _newGrid();
                for (int c = 0; c < _columns.Count; c++)
                {
                    var tb = _cell(row.TryGetProperty(_columns[c].Key, out var cv) ? FormatJsonValue(cv) : "-", false);
                    if (_columns[c].TooltipKey is { } key && row.TryGetProperty(key, out var tooltip))
                        ToolTip.SetTip(tb, FormatJsonValue(tooltip));
                    else if ((tb.Text?.Length ?? 0) > 8) ToolTip.SetTip(tb, tb.Text);
                    tb.Margin = new Thickness(0, 8, 8, 8);
                    Grid.SetColumn(tb, c);
                    grid.Children.Add(tb);
                }
                int next = _columns.Count;
                if (_actions.Count > 0)
                {
                    var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    JsonElement? Get(string k) => row.TryGetProperty(k, out var v) ? v.Clone() : null;
                    foreach (var act in _actions)
                    {
                        if (!RowActionVisible(act, Get)) continue;
                        var btn = CreateRowActionButton(act, act.Style, RowMenu(act, Get), value => _raise(act.Id, value));
                        btn.Height = 28;
                        btn.FontSize = 12;
                        btn.Padding = new Thickness(10, 0, 10, 0);
                        btn.MaxWidth = 72;
                        panel.Children.Add(btn);
                    }
                    Grid.SetColumn(panel, next++);
                    grid.Children.Add(panel);
                }
                if (_chevron is not null)
                {
                    DetachFromParent(_chevron);
                    Grid.SetColumn(_chevron, next);
                    grid.Children.Add(_chevron);
                }
                _rowBorder.Child = grid;
            }

            JsonElement? detail = row.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.Object ? d : null;
            string detailSignature = detail?.GetRawText() ?? string.Empty;
            if (detailSignature != _detailSignature)
            {
                _detailSignature = detailSignature;
                if (detail is { } dv) _detailBox.Child = BuildDetail(dv);
                _detail.SetVisible(_expandable && detail is not null);
                if (_chevron is not null) _chevron.Text = detail is not null ? "⌃" : "⌄";
            }
        }

        private Control BuildDetail(JsonElement detail)
        {
            var stack = new StackPanel { Spacing = 10 };
            if (detail.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                var kv = new UniformWrapPanel { MinItemWidth = 150, ColumnSpacing = 16, RowSpacing = 10 };
                foreach (var (label, value, _, _) in ParseEntries(items))
                {
                    var cell = new StackPanel { Spacing = 2 };
                    cell.Children.Add(WrapText(label, 11.5, TextSecondary));
                    cell.Children.Add(SelectableText(value, 13, TextNormal));
                    kv.Children.Add(cell);
                }
                stack.Children.Add(kv);
            }
            if (detail.TryGetProperty("chart", out var chart) && chart.ValueKind == JsonValueKind.Object)
            {
                stack.Children.Add(new TrafficChartView(new UiItem { Key = _id + ":chart", Type = "chart" }, chart.Clone()).Root);
            }
            if (GetJsonString(detail, "note") is { Length: > 0 } note)
            {
                stack.Children.Add(WrapText(note, 12, TextMuted));
            }
            return stack;
        }
    }
}

/// <summary>转圈的加载指示（只在显示于界面上时转动）。</summary>
internal sealed class BusySpinner : Control
{
    private DispatcherTimer? _timer;
    private double _angle;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) =>
        {
            _angle = (_angle + 12) % 360;
            InvalidateVisual();
        });
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer?.Stop();
    }

    public override void Render(DrawingContext context)
    {
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 4) return;
        double r = size / 2 - 2;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        context.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(60, 96, 165, 250)), 2.5), center, r, r);
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            double a0 = _angle * Math.PI / 180, a1 = (_angle + 100) * Math.PI / 180;
            g.BeginFigure(new Point(center.X + r * Math.Cos(a0), center.Y + r * Math.Sin(a0)), false);
            g.ArcTo(new Point(center.X + r * Math.Cos(a1), center.Y + r * Math.Sin(a1)), new Size(r, r), 0, false, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(255, 96, 165, 250)), 2.5, lineCap: PenLineCap.Round), geo);
    }
}
