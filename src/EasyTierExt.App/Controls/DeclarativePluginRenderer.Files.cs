using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 文件类界面组件（主程序 <c>ui_features</c> 含 <c>section_header</c> / <c>file_list</c> / <c>drop_zone</c> / <c>path_bar</c> 时由插件启用）：
/// 页面标题行、卡片标题行操作区、图标按钮、文件列表、拖放区与路径行。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    private static readonly Color RowDivider = Color.FromArgb(255, 46, 46, 53);
    private static readonly Color IconTileBackground = Color.FromArgb(255, 18, 18, 21);
    private static readonly Color DropZoneBackground = Color.FromArgb(255, 15, 15, 17);
    private static readonly Color DropZoneHover = Color.FromArgb(255, 20, 20, 24);
    private static readonly Color OutlineBorder = Color.FromArgb(255, 75, 75, 86);

    /// <summary>拖放一次最多回传的路径数（防止拖入整个磁盘的文件时消息过大）。</summary>
    internal const int MaxDroppedPaths = 1000;

    // ---------------- 页面标题行（layout: "header"） ----------------

    /// <summary>
    /// 页面标题行：不画卡片，图标 + 大号标题，<c>status</c> / <c>badge</c> 紧跟标题（<c>column: "right"</c> 的靠右），
    /// 下方一条分隔线，其余控件依次排在分隔线下方。
    /// </summary>
    private Border CreatePageHeader(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues)
    {
        var left = new FlowPanel { ColumnSpacing = 10, RowSpacing = 6 };
        var right = new FlowPanel { ColumnSpacing = 12, RowSpacing = 6, AlignRight = true };
        if (UiIcons.Create(section.Icon, 20, Brush(TextTitle)) is { } icon) left.Children.Add(icon);
        if (!string.IsNullOrWhiteSpace(section.Title))
        {
            left.Children.Add(new TextBlock
            {
                Text = section.Title,
                FontSize = 18,
                FontWeight = FontWeight.Bold,
                Foreground = Brush(TextTitle),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        var below = new List<Control>();
        foreach (var item in section.Items)
        {
            var initial = ResolveValue(item, cachedValues);
            bool toLeft = string.Equals(item.Column, "left", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(item.Align, "left", StringComparison.OrdinalIgnoreCase);
            bool toRight = string.Equals(item.Column, "right", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(item.Align, "right", StringComparison.OrdinalIgnoreCase);
            switch (item.Type)
            {
                case "status":
                    (toRight ? right : left).Children.Add(WrapItem(item, CreateInlineStatus(item, initial, toRight ? 13.5 : 13)));
                    break;
                case "badge":
                    var badge = CreateBadge(item, initial);
                    badge.VerticalAlignment = VerticalAlignment.Center;
                    (toRight ? right : left).Children.Add(WrapItem(item, badge));
                    break;
                case "icon_button":
                    (toLeft ? left : right).Children.Add(WrapItem(item, CreateIconButton(pluginId, menuId, item, initial)));
                    break;
                case "button" or "link" or "select" or "input" or "number" or "switch" or "checkbox" or "segmented" or "tabs" or "text" or "chips" or "divider" when toLeft || toRight:
                    (toLeft ? left : right).Children.Add(CreateInlineControl(pluginId, menuId, item, cachedValues));
                    break;
                default:
                    below.Add(CreateItem(pluginId, menuId, item, initial));
                    break;
            }
        }

        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(new LabeledRow(left, right) { LabelMinWidth = 160, MinRowHeight = 36, Spacing = 16, StackSpacing = 4 });
        stack.Children.Add(new Border { Height = 1, Background = Brush(CardBorder) });
        foreach (var c in below) stack.Children.Add(c);
        return new Border { Padding = new Thickness(2, 0, 2, 2), Child = stack, Classes = { "page-header" } };
    }

    /// <summary>行内状态：可选图标（按 severity 着色）+ 文字；刷新值为 string 或 <c>{ text, severity, icon }</c>。</summary>
    private Control CreateInlineStatus(UiItem item, JsonElement? initial, double fontSize)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var iconHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock
        {
            FontSize = fontSize,
            Foreground = Brush(item.Severity is null && string.IsNullOrEmpty(item.Icon) ? TextSecondary : TextBody),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        panel.Children.Add(iconHost);
        panel.Children.Add(text);

        string? iconName = item.Icon;
        string? severity = item.Severity;
        void Refresh()
        {
            iconHost.Content = UiIcons.Create(iconName, fontSize + 1, Brush(severity is null ? TextSecondary : SeverityColor(severity)));
            iconHost.IsVisible = iconHost.Content is not null;
        }

        void Apply(JsonElement? v)
        {
            if (v is { ValueKind: JsonValueKind.Object } o)
            {
                if (o.TryGetProperty("text", out var t)) text.Text = FormatJsonValue(t);
                if (o.TryGetProperty("severity", out var s)) severity = s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                if (o.TryGetProperty("icon", out var i)) iconName = i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                if (o.TryGetProperty("visible", out var vis)) panel.IsVisible = vis.ValueKind != JsonValueKind.False;
                Refresh();
            }
            else
            {
                text.Text = FormatJsonValue(v);
            }
        }

        Refresh();
        Apply(initial);
        _updaters[item.Key] = v => Apply(v);
        return panel;
    }

    // ---------------- 卡片标题行（icon / header_items） ----------------

    private static bool HasRichTitle(UiSection section) =>
        UiIcons.IsKnown(section.Icon) || section.HeaderItems is { Count: > 0 };

    /// <summary>卡片标题行：图标 + 标题 + 徽标 / 状态，右侧按钮与图标按钮；宽度不足时按钮换到标题下方。</summary>
    private Control CreateSectionTitle(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues, FlowPanel? legend = null)
    {
        var left = new FlowPanel { ColumnSpacing = 10, RowSpacing = 6 };
        var right = new FlowPanel { ColumnSpacing = 8, RowSpacing = 8, AlignRight = true };
        if (UiIcons.Create(section.Icon, 18, Brush(TextTitle)) is { } icon) left.Children.Add(icon);
        if (!string.IsNullOrWhiteSpace(section.Title))
        {
            left.Children.Add(new TextBlock
            {
                Text = section.Title,
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        if (legend is not null) left.Children.Add(legend);
        foreach (var item in section.HeaderItems ?? [])
        {
            var initial = ResolveValue(item, cachedValues);
            bool explicitLeft = string.Equals(item.Column, "left", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(item.Align, "left", StringComparison.OrdinalIgnoreCase);
            bool explicitRight = string.Equals(item.Column, "right", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(item.Align, "right", StringComparison.OrdinalIgnoreCase);
            FlowPanel Target(bool defaultRight) => explicitLeft ? left : (explicitRight ? right : (defaultRight ? right : left));
            switch (item.Type)
            {
                case "badge":
                    var badge = CreateBadge(item, initial);
                    badge.VerticalAlignment = VerticalAlignment.Center;
                    Target(defaultRight: false).Children.Add(WrapItem(item, badge));
                    break;
                case "status":
                    Target(defaultRight: false).Children.Add(WrapItem(item, CreateInlineStatus(item, initial, 12.5)));
                    break;
                case "chips":
                {
                    var chipHost = Target(defaultRight: false);
                    // 胶囊标签直接流入标题行（与标题同行、宽度不足时自然换行），避免整块被挤到下一行
                    var owned = new List<Control>();
                    var capturedItem = item;
                    void RebuildHeaderChips(JsonElement v)
                    {
                        int insertAt = owned.Count > 0 ? chipHost.Children.IndexOf(owned[0]) : chipHost.Children.Count;
                        if (insertAt < 0) insertAt = chipHost.Children.Count;
                        foreach (var old in owned) chipHost.Children.Remove(old);
                        owned.Clear();
                        foreach (var chip in BuildChipControls(pluginId, menuId, capturedItem.Key, v))
                        {
                            owned.Add(chip);
                            chipHost.Children.Insert(insertAt++, chip);
                        }
                    }
                    if (initial is { } init) RebuildHeaderChips(init);
                    _updaters[item.Key] = RebuildHeaderChips;
                    break;
                }
                case "icon_button":
                    Target(defaultRight: true).Children.Add(WrapItem(item, CreateIconButton(pluginId, menuId, item, initial)));
                    break;
                case "button":
                    var btn = CreateButton(pluginId, menuId, item, initial);
                    btn.Height = 34;
                    btn.Padding = new Thickness(14, 0, 14, 0);
                    btn.CornerRadius = new CornerRadius(8);
                    btn.VerticalContentAlignment = VerticalAlignment.Center;
                    Target(defaultRight: true).Children.Add(WrapItem(item, btn));
                    break;
                case "link":
                    Target(defaultRight: true).Children.Add(WrapItem(item, CreateLink(pluginId, menuId, item, initial)));
                    break;
                default:
                    if (IsTitleControl(item))
                        Target(defaultRight: item.Type is not "text").Children.Add(CreateInlineControl(pluginId, menuId, item, cachedValues));
                    break;
            }
        }

        return new LabeledRow(left, right) { LabelMinWidth = 160, MinRowHeight = 34, Spacing = 12, StackSpacing = 10 };
    }

    // ---------------- 图标按钮 ----------------

    /// <summary>
    /// 只有图标的按钮（如“刷新”）：<c>label</c> 作为悬停提示，<c>severity</c>（success / warning / error / info）给图标着色；
    /// <c>style: "accent"</c> 时为蓝底白色图标（主要操作，如“添加”，主程序 2.2.5 起）；
    /// 点击回传 <c>click</c>，刷新值为 <c>{ disabled, icon, label, severity }</c>（任选，原地更新，不重建页面）。
    /// </summary>
    private Button CreateIconButton(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var btn = new Button
        {
            Width = 34,
            Height = 34,
            MinWidth = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !item.Disabled
        };
        string? label = item.Label;
        string? icon = item.Icon;
        bool busy = false, disabled = item.Disabled;
        void SetIcon(string? name)
        {
            icon = name;
            if (busy) return;
            btn.Content = UiIcons.CreateFollowingForeground(name, 18, btn)
                          ?? new TextBlock { Text = string.IsNullOrEmpty(label) ? "?" : label[..1] };
        }
        // busy：图标换成转圈并暂不可点（主程序 3.0.5 起），结束后恢复图标
        void SetBusy(bool on)
        {
            if (busy == on) return;
            busy = on;
            btn.IsEnabled = !busy && !disabled;
            if (busy) btn.Content = new BusySpinner { Width = 18, Height = 18 };
            else SetIcon(icon);
        }
        bool accent = string.Equals(item.Style, UiItemStyles.Accent, StringComparison.OrdinalIgnoreCase);
        if (accent && ButtonFill(false, UiItemStyles.Accent, false) is { } fill) btn.Background = Brush(fill);
        void SetSeverity(string? severity) => btn.Foreground = accent ? Brush(Colors.White) : Brush(string.IsNullOrEmpty(severity) ? TextBody : SeverityColor(severity));
        void SetLabel(string? text)
        {
            label = text;
            ToolTip.SetTip(btn, string.IsNullOrWhiteSpace(text) ? null : text);
            ToolTip.SetShowOnDisabled(btn, true);
            Avalonia.Automation.AutomationProperties.SetName(btn, text ?? string.Empty);
        }
        SetLabel(label);
        SetIcon(item.Icon);
        SetSeverity(item.Severity);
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
        RegisterAnchor(item.Key, btn); // 浮层（overlay）可锚定在图标按钮下方
        _updaters[item.Key] = v =>
        {
            if (v.ValueKind != JsonValueKind.Object) return;
            if (v.TryGetProperty("disabled", out var dis))
            {
                disabled = dis.ValueKind == JsonValueKind.True;
                btn.IsEnabled = !busy && !disabled;
                btn.Opacity = disabled ? 0.38 : 1.0;
            }
            if (v.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String) SetLabel(l.GetString());
            if (v.TryGetProperty("icon", out var ic) && ic.ValueKind == JsonValueKind.String) SetIcon(ic.GetString());
            if (v.TryGetProperty("severity", out var sv)) SetSeverity(sv.ValueKind == JsonValueKind.String ? sv.GetString() : null);
            if (v.TryGetProperty("busy", out var bz)) SetBusy(bz.ValueKind == JsonValueKind.True);
            if (v.TryGetProperty("menu", out var menuProp)) ApplyMenu(menuProp);
        };
        btn.IsEnabled = !disabled;
        btn.Opacity = disabled ? 0.38 : 1.0;
        if (initial is { ValueKind: JsonValueKind.Object } o) _updaters[item.Key](o);
        return btn;
    }

    // ---------------- 行操作按钮 ----------------

    /// <summary>
    /// 文件列表 / 路径行的操作按钮：<c>accent</c> / <c>success</c> / <c>danger</c> 实心，<c>outline</c> 描边，<c>link</c> 下划线文字，
    /// <paramref name="textButton"/> 为透明底文字按钮（路径行靠右的操作），其余为主题默认样式。
    /// </summary>
    private static Button CreateActionButton(string label, string? style, string? icon, bool textButton = false)
    {
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var btn = new Button
        {
            MinWidth = 0,
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(8),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };

        if (string.Equals(style, UiItemStyles.Link, StringComparison.OrdinalIgnoreCase))
        {
            text.TextDecorations = TextDecorations.Underline;
            btn.Background = Brushes.Transparent;
            btn.BorderThickness = new Thickness(0);
            btn.Padding = new Thickness(2, 0, 2, 0);
            btn.Height = double.NaN;
            btn.Foreground = Brush(TextNormal);
            btn.Cursor = new Cursor(StandardCursorType.Hand);
        }
        else if (textButton)
        {
            btn.Background = Brushes.Transparent;
            btn.BorderThickness = new Thickness(0);
            btn.Padding = new Thickness(6, 0, 6, 0);
            btn.Foreground = Brush(TextBody);
        }
        else if (string.Equals(style, UiItemStyles.Outline, StringComparison.OrdinalIgnoreCase))
        {
            btn.Background = Brushes.Transparent;
            btn.BorderBrush = Brush(OutlineBorder);
            btn.BorderThickness = new Thickness(1);
            btn.Foreground = Brush(TextNormal);
        }
        else if (ButtonFill(false, style, false) is { } fill)
        {
            btn.Background = Brush(fill);
            btn.Foreground = Brush(Colors.White);
            btn.BorderThickness = new Thickness(0);
        }

        if (UiIcons.IsKnown(icon))
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            var glyph = UiIcons.CreateFollowingForeground(icon, 13, btn)!;
            bool after = string.Equals(icon, UiIconNames.External, StringComparison.OrdinalIgnoreCase);
            if (!after) content.Children.Add(glyph);
            content.Children.Add(text);
            if (after) content.Children.Add(glyph);
            btn.Content = content;
        }
        else
        {
            btn.Content = text;
        }
        ToolTip.SetTip(btn, label);
        return btn;
    }

    /// <summary>“⋯”菜单按钮：点击时在按钮下方弹出插件给的菜单（格式同 <c>screen_layout</c> 的 <c>menu</c>）。</summary>
    private static Button CreateMenuButton(Func<JsonElement?> getMenu, Action<string> onSelect, string? tip = null)
    {
        var btn = new Button
        {
            Width = 32,
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Brush(TextSecondary),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        btn.Content = UiIcons.CreateFollowingForeground(UiIconNames.More, 18, btn);
        ToolTip.SetTip(btn, tip ?? Tr("更多操作", "More actions"));
        btn.Click += (_, _) =>
        {
            if (getMenu() is not { ValueKind: JsonValueKind.Array } menuJson) return;
            var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
            foreach (var mi in ScreenLayoutView.BuildMenuItems(menuJson, id =>
            {
                menu.Close();
                onSelect(id);
            }))
            {
                menu.Items.Add(mi);
            }
            if (menu.Items.Count > 0) menu.Open(btn);
        };
        return btn;
    }

    private static Color ToneColor(string? tone) => tone?.ToLowerInvariant() switch
    {
        UiTones.Success => Color.FromArgb(255, 34, 197, 94),
        UiTones.Accent or "info" => AccentBorder,
        UiTones.Warning => WarningColor,
        UiTones.Error => ErrorColor,
        _ => TextBody
    };

    // ---------------- 文件列表（file_list） ----------------

    /// <summary>
    /// 文件列表：每行左侧按类型的图标方块、文件名（粗体）与说明，右侧状态文字、操作按钮与“⋯”菜单，可带进度条。
    /// value 为行数组（或 <c>{ rows }</c>），每行 <c>{ id, icon?, title, subtitle?, status?, progress?, actions?, menu? }</c>；
    /// 按 id 复用行控件、原地更新文字与进度，刷新时不会打断正在点击的按钮。
    /// </summary>
    private Control CreateFileList(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var root = new StackPanel { Spacing = 0 };
        var placeholder = WrapText(item.Placeholder ?? string.Empty, 13, TextMuted);
        placeholder.Margin = new Thickness(2, 10, 2, 10);
        var listPanel = new StackPanel { Spacing = 0 };
        Control listContainer = item.Style == UiItemStyles.NoBottomBorder
            ? listPanel
            : new Border
            {
                BorderBrush = Brush(RowDivider),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = listPanel
            };
        root.Children.Add(placeholder);
        root.Children.Add(listContainer);

        var views = new Dictionary<string, FileRowView>(StringComparer.Ordinal);

        void Raise(string action, string rowId) =>
            _ = _onUiAction(pluginId, menuId, new EventUiActionParams
            {
                MenuId = menuId,
                Key = item.Key,
                Action = action,
                RowId = rowId
            });

        void Apply(JsonElement? v)
        {
            JsonElement? list = v switch
            {
                { ValueKind: JsonValueKind.Array } arr => arr,
                { ValueKind: JsonValueKind.Object } obj when obj.TryGetProperty("rows", out var r) => r,
                _ => null
            };
            if (list is not { ValueKind: JsonValueKind.Array } rows) return;

            var wanted = new List<Control>();
            var kept = new HashSet<string>(StringComparer.Ordinal);
            int index = 0;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                string id = GetJsonString(row, "id") ?? $"#{index}";
                index++;
                if (!kept.Add(id)) continue;
                if (!views.TryGetValue(id, out var view))
                {
                    view = new FileRowView(id, Raise);
                    views[id] = view;
                }
                view.Update(row);
                wanted.Add(view.Root);
            }
            foreach (var stale in views.Keys.Where(k => !kept.Contains(k)).ToList()) views.Remove(stale);

            bool unchanged = listPanel.Children.Count == wanted.Count &&
                             wanted.Select((e, i) => ReferenceEquals(listPanel.Children[i], e)).All(same => same);
            if (!unchanged)
            {
                listPanel.Children.Clear();
                foreach (var el in wanted) listPanel.Children.Add(el);
            }
            listContainer.IsVisible = wanted.Count > 0;
            placeholder.IsVisible = wanted.Count == 0 && !string.IsNullOrWhiteSpace(item.Placeholder);
        }

        listContainer.IsVisible = false;
        placeholder.IsVisible = !string.IsNullOrWhiteSpace(item.Placeholder);
        Apply(initial);
        _updaters[item.Key] = v => Apply(v);
        return WithOptionalHeader(item, root);
    }

    /// <summary>文件列表的一行：控件只在第一次出现时创建，之后原地更新。</summary>
    internal sealed class FileRowView
    {
        private readonly string _id;
        private readonly Action<string, string> _raise;
        private readonly Border _iconTile;
        private readonly TextBlock _title;
        private readonly TextBlock _subtitle;
        private readonly TextBlock _status;
        private readonly ProgressBar _progress;
        private readonly FlowPanel _right;
        private string? _iconName;
        private string? _actionsSignature;
        private JsonElement? _menu;

        public Border Root { get; }

        public FileRowView(string id, Action<string, string> raise)
        {
            _id = id;
            _raise = raise;
            _iconTile = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(8),
                Background = Brush(IconTileBackground),
                VerticalAlignment = VerticalAlignment.Center
            };
            _title = new TextBlock
            {
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            _subtitle = new TextBlock
            {
                FontSize = 12.5,
                Foreground = Brush(TextSecondary),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            _progress = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Height = 4,
                MinHeight = 4,
                MinWidth = 0,
                Margin = new Thickness(0, 4, 0, 0),
                IsVisible = false
            };
            _status = new TextBlock
            {
                FontSize = 13,
                MaxWidth = 260,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _right = new FlowPanel { ColumnSpacing = 10, RowSpacing = 6, AlignRight = true };
            _right.Children.Add(_status);

            var content = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(_title);
            content.Children.Add(_subtitle);
            content.Children.Add(_progress);

            var body = new LabeledRow(content, _right) { LabelMinWidth = 140, MinRowHeight = 40, Spacing = 12, StackSpacing = 8 };
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
            grid.Children.Add(_iconTile);
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);

            Root = new Border
            {
                BorderBrush = Brush(RowDivider),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 12, 0, 12),
                Child = grid,
                Tag = id
            };
        }

        internal string Id => _id;
        internal TextBlock Title => _title;
        internal TextBlock Subtitle => _subtitle;
        internal TextBlock Status => _status;
        internal ProgressBar Progress => _progress;
        internal string? IconName => _iconName;

        public void Update(JsonElement row)
        {
            string title = GetJsonString(row, "title") ?? string.Empty;
            _title.Text = title;
            ToolTip.SetTip(_title, title.Length > 0 ? title : null);

            string? subtitle = GetJsonString(row, "subtitle");
            _subtitle.Text = subtitle ?? string.Empty;
            _subtitle.IsVisible = !string.IsNullOrEmpty(subtitle);

            string icon = GetJsonString(row, "icon") is { Length: > 0 } i && UiIcons.IsKnown(i) ? i : UiFileKinds.ForFileName(title);
            if (icon != _iconName)
            {
                _iconName = icon;
                var glyph = UiIcons.Create(icon, 20, Brush(TextBody), 1.8)!;
                glyph.HorizontalAlignment = HorizontalAlignment.Center;
                _iconTile.Child = glyph;
            }

            // status：string，或 { text, tone }
            string statusText = string.Empty;
            string? tone = null;
            if (row.TryGetProperty("status", out var st))
            {
                if (st.ValueKind == JsonValueKind.Object)
                {
                    statusText = GetJsonString(st, "text") ?? string.Empty;
                    tone = GetJsonString(st, "tone");
                }
                else if (st.ValueKind != JsonValueKind.Null)
                {
                    statusText = FormatJsonValue(st);
                }
            }
            _status.Text = statusText;
            _status.Foreground = Brush(ToneColor(tone));
            _status.FontSize = tone is UiTones.Success ? 12.5 : 13;
            _status.IsVisible = statusText.Length > 0;
            ToolTip.SetTip(_status, statusText.Length > 12 ? statusText : null);

            // progress：0~100；负数为不确定进度；缺省或 null 时不显示
            if (row.TryGetProperty("progress", out var pg) && pg.ValueKind == JsonValueKind.Number && pg.TryGetDouble(out double p))
            {
                _progress.IsVisible = true;
                _progress.IsIndeterminate = p < 0;
                if (p >= 0) _progress.Value = Math.Clamp(p, 0, 100);
            }
            else
            {
                _progress.IsVisible = false;
                _progress.IsIndeterminate = false;
            }

            string signature = (row.TryGetProperty("actions", out var acts) ? acts.GetRawText() : string.Empty) + "\n" +
                               (row.TryGetProperty("menu", out var menu) ? menu.GetRawText() : string.Empty);
            _menu = row.TryGetProperty("menu", out var m) && m.ValueKind == JsonValueKind.Array ? m.Clone() : null;
            if (signature != _actionsSignature)
            {
                _actionsSignature = signature;
                RebuildActions(row.TryGetProperty("actions", out var a) ? a : default);
            }
        }

        private void RebuildActions(JsonElement actions)
        {
            while (_right.Children.Count > 1) _right.Children.RemoveAt(_right.Children.Count - 1);
            if (actions.ValueKind == JsonValueKind.Array)
            {
                foreach (var act in actions.EnumerateArray())
                {
                    if (act.ValueKind != JsonValueKind.Object) continue;
                    string? id = GetJsonString(act, "id");
                    string? label = GetJsonString(act, "label");
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(label)) continue;
                    var btn = CreateActionButton(label, GetJsonString(act, "style"), GetJsonString(act, "icon"));
                    btn.IsEnabled = !(act.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True);
                    btn.Tag = id;
                    btn.Click += (_, _) => _raise(id, _id);
                    _right.Children.Add(btn);
                }
            }
            if (_menu is { } menu && menu.GetArrayLength() > 0)
            {
                _right.Children.Add(CreateMenuButton(() => _menu, itemId => _raise(itemId, _id)));
            }
        }
    }

    // ---------------- 拖放区（drop_zone） ----------------

    /// <summary>当前页面的拖放区（每次 <see cref="Render"/> 时清空），供测试模拟拖入文件。</summary>
    internal List<DropZoneView> DropZones { get; } = [];

    private Control CreateDropZone(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        var zone = new DropZoneView(item, (action, value) => RaiseAsync(pluginId, menuId, item.Key, action, value));
        DropZones.Add(zone);
        _updaters[item.Key] = v => zone.Apply(v);
        if (initial is { } init) zone.Apply(init);
        return zone.Root;
    }

    /// <summary>
    /// 拖放区：点击回传 <c>pick</c>；从系统拖入文件回传 <c>drop</c>（value 为本地路径数组）；可选“⋯”菜单回传 <c>menu</c>（value 为菜单项 id）。
    /// 刷新值为 string（主文字）或 <c>{ text, subtitle, disabled, menu }</c>。
    /// </summary>
    internal sealed class DropZoneView
    {
        private readonly Func<string, JsonElement?, Task> _raise;
        private readonly TextBlock _text;
        private readonly TextBlock _subtitle;
        private bool _hover;
        private bool _dragging;
        private bool _disabled;
        private JsonElement? _menu;

        public Border Zone { get; }
        public Control Root { get; }
        internal Button? MenuButton { get; }
        internal bool IsDragHighlighted => _dragging;

        public DropZoneView(UiItem item, Func<string, JsonElement?, Task> raise)
        {
            _raise = raise;
            _disabled = item.Disabled;
            _menu = item.Menu is { ValueKind: JsonValueKind.Array } m ? m.Clone() : null;

            _text = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Label) ? Tr("将文件拖到这里，或点击选择文件", "Drop files here, or click to choose") : item.Label,
                FontSize = 14.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _subtitle = new TextBlock
            {
                Text = item.Subtitle ?? string.Empty,
                FontSize = 12.5,
                Foreground = Brush(TextSecondary),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                IsVisible = !string.IsNullOrWhiteSpace(item.Subtitle)
            };
            var stack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            if (UiIcons.Create(string.IsNullOrEmpty(item.Icon) ? UiIconNames.FilePlus : item.Icon, 30, Brush(TextBody), 1.8) is { } icon)
            {
                icon.HorizontalAlignment = HorizontalAlignment.Center;
                stack.Children.Add(icon);
            }
            stack.Children.Add(_text);
            stack.Children.Add(_subtitle);

            Zone = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1.5),
                MinHeight = 150,
                Padding = new Thickness(20, 24, 20, 24),
                Child = stack,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            DragDrop.SetAllowDrop(Zone, true);
            Zone.AddHandler(DragDrop.DragEnterEvent, OnDragOver);
            Zone.AddHandler(DragDrop.DragOverEvent, OnDragOver);
            Zone.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDragHighlight(false));
            Zone.AddHandler(DragDrop.DropEvent, OnDrop);
            Zone.PointerEntered += (_, _) => { _hover = true; Refresh(); };
            Zone.PointerExited += (_, _) => { _hover = false; Refresh(); };
            Zone.Tapped += (_, e) =>
            {
                e.Handled = true;
                if (!_disabled) _ = _raise("pick", null);
            };

            if (_menu is not null)
            {
                // 菜单按钮：直接显示当前选择（如“新分享默认给：所有人 ⌄”），没有勾选项时退回 “⋯”
                MenuButton = new Button
                {
                    Height = 34,
                    MinWidth = 46,
                    Padding = new Thickness(16, 0, 14, 0),
                    CornerRadius = new CornerRadius(17),
                    Background = Brush(Color.FromArgb(255, 34, 34, 40)),
                    BorderBrush = Brush(ControlBorder),
                    BorderThickness = new Thickness(1),
                    Foreground = Brush(TextTitle),
                    FontSize = 13.5,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, -17),
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                _menuFallbackTip = string.IsNullOrWhiteSpace(item.Placeholder) ? Tr("更多设置", "More settings") : item.Placeholder;
                UpdateMenuButton();
                var menuBtn = MenuButton;
                MenuButton.Click += (_, _) =>
                {
                    if (_menu is not { ValueKind: JsonValueKind.Array } menuJson) return;
                    var menu = new ContextMenu { Placement = PlacementMode.Bottom };
                    foreach (var mi in ScreenLayoutView.BuildMenuItems(menuJson, id =>
                    {
                        menu.Close();
                        _ = _raise("menu", JsonSerializer.SerializeToElement(id));
                    }))
                    {
                        menu.Items.Add(mi);
                    }
                    if (menu.Items.Count > 0) menu.Open(menuBtn);
                };
                var grid = new Grid { Margin = new Thickness(0, 0, 0, 17) };
                grid.Children.Add(Zone);
                grid.Children.Add(MenuButton);
                Root = grid;
            }
            else
            {
                Root = Zone;
            }
            Refresh();
        }

        public void Apply(JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.String)
            {
                _text.Text = v.GetString() ?? string.Empty;
                return;
            }
            if (v.ValueKind != JsonValueKind.Object) return;
            if (v.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) _text.Text = t.GetString() ?? string.Empty;
            if (v.TryGetProperty("subtitle", out var s))
            {
                _subtitle.Text = s.ValueKind == JsonValueKind.String ? s.GetString() ?? string.Empty : string.Empty;
                _subtitle.IsVisible = _subtitle.Text.Length > 0;
            }
            if (v.TryGetProperty("disabled", out var d)) _disabled = d.ValueKind == JsonValueKind.True;
            if (v.TryGetProperty("menu", out var m) && m.ValueKind == JsonValueKind.Array)
            {
                _menu = m.Clone();
                UpdateMenuButton();
            }
            Refresh();
        }

        private string _menuFallbackTip = Tr("更多设置", "More settings");

        /// <summary>菜单按钮的内容：菜单有勾选项时为“标题：当前项 ⌄”，否则为 “⋯” 图标。</summary>
        private void UpdateMenuButton()
        {
            if (MenuButton is not { } btn) return;
            if (ScreenLayoutView.MenuSummary(_menu) is { } summary)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new TextBlock { Text = summary, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Text = "⌄", FontSize = 14, Margin = new Thickness(0, -6, 0, 0), Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center });
                btn.Content = row;
                btn.Padding = new Thickness(16, 0, 14, 0);
                ToolTip.SetTip(btn, null);
            }
            else
            {
                btn.Content = UiIcons.CreateFollowingForeground(UiIconNames.More, 18, btn);
                btn.Padding = new Thickness(0);
                ToolTip.SetTip(btn, _menuFallbackTip);
            }
        }

        internal string? MenuButtonText =>
            MenuButton?.Content is StackPanel { Children: [TextBlock t, ..] } ? t.Text : null;

        private void OnDragOver(object? sender, DragEventArgs e)
        {
            bool files = !_disabled && e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            SetDragHighlight(files);
        }

        private void OnDrop(object? sender, DragEventArgs e)
        {
            e.Handled = true;
            SetDragHighlight(false);
            if (_disabled) return;
            var items = e.DataTransfer.TryGetFiles() ?? [];
            _ = DeliverPathsAsync(items.Select(f => f.TryGetLocalPath()).OfType<string>());
        }

        /// <summary>把拖入的本地路径回传给插件：去重、去空，最多 <see cref="MaxDroppedPaths"/> 个；没有本地路径（如部分沙盒来源）时不回传。</summary>
        internal Task DeliverPathsAsync(IEnumerable<string> paths)
        {
            var list = NormalizeDroppedPaths(paths);
            return list.Count == 0 ? Task.CompletedTask : _raise("drop", JsonSerializer.SerializeToElement(list));
        }

        internal void SetDragHighlight(bool on)
        {
            _dragging = on;
            Refresh();
        }

        private void Refresh()
        {
            Zone.Opacity = _disabled ? 0.55 : 1;
            Zone.Cursor = _disabled ? Cursor.Default : new Cursor(StandardCursorType.Hand);
            if (_dragging)
            {
                Zone.Background = Brush(Color.FromArgb(40, Accent.R, Accent.G, Accent.B));
                Zone.BorderBrush = Brush(Accent);
            }
            else
            {
                Zone.Background = Brush(_hover && !_disabled ? DropZoneHover : DropZoneBackground);
                Zone.BorderBrush = Brush(_hover && !_disabled ? ControlBorder : Colors.Transparent);
            }
        }
    }

    // ---------------- 整页文件拖放（file_drop） ----------------

    /// <summary>当前页面的整页文件拖放覆盖层（每次 <see cref="Render"/> 时清空），供测试检查与模拟拖入。</summary>
    internal PageFileDropView? PageFileDrop { get; private set; }

    private static List<string> NormalizeDroppedPaths(IEnumerable<string> paths) =>
        paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).Take(MaxDroppedPaths).ToList();

    private Control AttachPageFileDrop(string pluginId, string menuId, UiFileDrop? spec, Control page)
    {
        if (spec is null || string.IsNullOrWhiteSpace(spec.Key)) return page;
        var view = new PageFileDropView(spec, paths => RaiseAsync(pluginId, menuId, spec.Key, "drop", JsonSerializer.SerializeToElement(paths)));
        PageFileDrop = view;
        var container = new Grid { Background = Brushes.Transparent };
        container.Children.Add(page);
        container.Children.Add(view.Overlay);
        view.AttachTo(container);
        return container;
    }

    /// <summary>
    /// 整页文件拖放覆盖层：平时隐藏；检测到系统拖动文件进入插件区域时，铺满整个插件区域并接受松开拖放；
    /// 拖出区域、取消拖动或完成拖放后自动隐藏。非文件拖动（如拖拽文本）不拦截。
    /// </summary>
    internal sealed class PageFileDropView
    {
        private readonly Func<List<string>, Task> _deliver;
        private bool _pendingLeave;

        public Border Overlay { get; }
        public Border InnerZone { get; }
        public bool IsActive => Overlay.IsVisible;

        public PageFileDropView(UiFileDrop spec, Func<List<string>, Task> deliver)
        {
            _deliver = deliver;
            var stack = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (UiIcons.Create(string.IsNullOrEmpty(spec.Icon) ? UiIconNames.FilePlus : spec.Icon, 30, Brush(TextBody), 1.8) is { } icon)
            {
                icon.HorizontalAlignment = HorizontalAlignment.Center;
                stack.Children.Add(icon);
            }
            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(spec.Label) ? "将文件拖到这里" : spec.Label,
                FontSize = 14.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            if (!string.IsNullOrWhiteSpace(spec.Subtitle))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = spec.Subtitle,
                    FontSize = 12.5,
                    Foreground = Brush(TextSecondary),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }

            InnerZone = new Border
            {
                Background = Brush(DropZoneBackground),
                CornerRadius = new CornerRadius(10),
                BorderBrush = Brush(Colors.Transparent),
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(20, 24, 20, 24),
                Child = stack,
                IsHitTestVisible = false
            };

            Overlay = new Border
            {
                Background = Brush(CardBackground),
                BorderBrush = Brush(ControlBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 16, 18, 16),
                Child = InnerZone,
                IsVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            DragDrop.SetAllowDrop(Overlay, true);
        }

        public void AttachTo(Control container)
        {
            DragDrop.SetAllowDrop(container, true);
            container.AddHandler(DragDrop.DragEnterEvent, OnDragOver);
            container.AddHandler(DragDrop.DragOverEvent, OnDragOver);
            container.AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
            container.AddHandler(DragDrop.DropEvent, OnDrop);
            container.DetachedFromVisualTree += (_, _) =>
            {
                _pendingLeave = false;
                SetActive(false);
            };
        }

        private void OnDragOver(object? sender, DragEventArgs e)
        {
            if (!e.DataTransfer.Contains(DataFormat.File)) return;
            _pendingLeave = false;
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            SetActive(true);
        }

        private void OnDragLeave(object? sender, DragEventArgs e)
        {
            if (!IsActive) return;
            _pendingLeave = true;
            // 覆盖层弹出时原底层控件会触发 DragLeave，紧接着同一帧同步触发覆盖层的 DragEnter；
            // 推迟到下一帧检查，避免覆盖层闪烁，同时保证真正拖出区域或 Esc 取消时可靠收起。
            Dispatcher.UIThread.Post(() =>
            {
                if (_pendingLeave) SetActive(false);
            }, DispatcherPriority.Background);
        }

        private void OnDrop(object? sender, DragEventArgs e)
        {
            _pendingLeave = false;
            bool hasFiles = e.DataTransfer.Contains(DataFormat.File);
            SetActive(false);
            if (!hasFiles) return;
            e.Handled = true;
            var items = e.DataTransfer.TryGetFiles() ?? [];
            _ = DeliverPathsAsync(items.Select(f => f.TryGetLocalPath()).OfType<string>());
        }

        internal void SetActive(bool active) => Overlay.IsVisible = active;

        internal Task DeliverPathsAsync(IEnumerable<string> paths)
        {
            var list = NormalizeDroppedPaths(paths);
            return list.Count == 0 ? Task.CompletedTask : _deliver(list);
        }
    }

    // ---------------- 路径行（path） ----------------

    /// <summary>
    /// 路径行：图标 + “标签：” + 路径（过长时省略、悬停显示全文），<c>row_actions</c> 中 <c>style: "link"</c> 的紧跟路径显示为下划线链接，
    /// 其余靠右显示为文字按钮；点击回传 action id，value 为当前路径。刷新值为 string 路径。
    /// </summary>
    private Control CreatePathBar(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        string path = initial is { } init ? FormatJsonValue(init) : string.Empty;
        var pathText = new TextBlock
        {
            FontSize = 13,
            Foreground = Brush(TextBody),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        void SetPath(string p)
        {
            path = p;
            pathText.Text = p;
            ToolTip.SetTip(pathText, string.IsNullOrEmpty(p) ? null : p);
        }
        SetPath(path);

        var left = new TrimRow { Spacing = 6 };
        if (UiIcons.Create(string.IsNullOrEmpty(item.Icon) ? UiIconNames.Folder : item.Icon, 16, Brush(TextSecondary)) is { } icon)
        {
            left.Children.Add(icon);
        }
        if (!string.IsNullOrWhiteSpace(item.Label))
        {
            left.Children.Add(new TextBlock
            {
                Text = item.Label.TrimEnd('：', ':') + "：",
                FontSize = 13,
                Foreground = Brush(TextSecondary),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        left.FlexibleIndex = left.Children.Count;
        left.Children.Add(pathText);

        var right = new FlowPanel { ColumnSpacing = 6, RowSpacing = 6, AlignRight = true };
        foreach (var act in item.RowActions ?? [])
        {
            if (string.IsNullOrEmpty(act.Id) || string.IsNullOrEmpty(act.Label)) continue;
            bool link = string.Equals(act.Style, UiItemStyles.Link, StringComparison.OrdinalIgnoreCase);
            var btn = CreateActionButton(act.Label, act.Style, act.Icon, textButton: !link);
            btn.Tag = act.Id;
            btn.IsEnabled = !item.Disabled;
            string actionId = act.Id;
            btn.Click += async (_, _) => await RaiseAsync(pluginId, menuId, item.Key, actionId, JsonSerializer.SerializeToElement(path));
            if (link)
            {
                btn.Margin = new Thickness(4, 0, 0, 0);
                left.Children.Add(btn);
            }
            else
            {
                right.Children.Add(btn);
            }
        }

        _updaters[item.Key] = v =>
        {
            if (v.ValueKind == JsonValueKind.String) SetPath(v.GetString() ?? string.Empty);
            else if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String) SetPath(p.GetString() ?? string.Empty);
        };
        var row = new LabeledRow(left, right) { LabelMinWidth = 180, MinRowHeight = 30, Spacing = 12, StackSpacing = 6 };
        if (item.Style != UiItemStyles.TopDivider) return row;

        return new Border
        {
            BorderBrush = Brush(RowDivider),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 12, 0, 0),
            Child = row
        };
    }
}

/// <summary>横向排列一行子项，其中一项（<see cref="FlexibleIndex"/>）在放不下时收缩（配合省略号），其余保持自然宽度。</summary>
internal sealed class TrimRow : Panel
{
    public double Spacing { get; set; } = 6;
    public int FlexibleIndex { get; set; } = -1;

    private double _flexWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        double fixedWidth = 0, height = 0;
        int visible = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            var c = Children[i];
            if (!c.IsVisible) continue;
            visible++;
            if (i == FlexibleIndex) continue;
            c.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            fixedWidth += c.DesiredSize.Width;
            height = Math.Max(height, c.DesiredSize.Height);
        }
        double spacing = Math.Max(0, visible - 1) * Spacing;
        double flex = 0;
        if (FlexibleIndex >= 0 && FlexibleIndex < Children.Count && Children[FlexibleIndex].IsVisible)
        {
            var c = Children[FlexibleIndex];
            c.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            double natural = c.DesiredSize.Width;
            double room = double.IsInfinity(availableSize.Width) ? natural : Math.Max(0, availableSize.Width - fixedWidth - spacing);
            flex = Math.Min(natural, room);
            c.Measure(new Size(flex, availableSize.Height));
            height = Math.Max(height, c.DesiredSize.Height);
        }
        _flexWidth = flex;
        return new Size(fixedWidth + spacing + flex, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            var c = Children[i];
            if (!c.IsVisible) continue;
            double w = i == FlexibleIndex ? _flexWidth : c.DesiredSize.Width;
            c.Arrange(new Rect(x, (finalSize.Height - c.DesiredSize.Height) / 2, w, c.DesiredSize.Height));
            x += w + Spacing;
        }
        return finalSize;
    }
}
