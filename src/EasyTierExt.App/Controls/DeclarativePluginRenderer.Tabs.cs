using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 分组页签（<see cref="UiFeatures.SectionTabs"/>）：分组 <c>tabs</c> 在标题下显示一行页签，带 <c>tab</c> 的控件只在所属页签显示。
/// 不带 <c>tab</c> 的控件始终显示：位于第一个页签控件之前的排在页签行上方，其余排在页签内容下方（如底部的“取消 | 分享”）。
/// 点击页签由宿主立即切换并回传 <c>{ key: 分组 id, action: "tab", value: 页签 id }</c>；插件可用 <c>"tab:&lt;分组 id&gt;"</c> 切换，
/// 用 <c>"tab_badge:&lt;分组 id&gt;:&lt;页签 id&gt;"</c> 更新计数小标签。重新渲染时保留用户最后选的页签。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    /// <summary>页签按钮的 Tag 前缀（测试用，后接页签 id）。</summary>
    internal const string TabButtonTagPrefix = "section-tab:";

    /// <summary>页签内容面板的 Tag 前缀（测试用，后接页签 id）。</summary>
    internal const string TabPanelTagPrefix = "section-tab-panel:";

    /// <summary>用户 / 插件最后切换到的页签（按宿主会话 <see cref="EasyTierExt.App.Native.ViewportHostController"/> 隔离，键为“插件/菜单/分组”），跨渲染器重建与窗口分离/收回时沿用，互不串扰不同窗口实例。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EasyTierExt.App.Native.ViewportHostController, System.Collections.Concurrent.ConcurrentDictionary<string, string>> ActiveTabsBySession = new();

    private System.Collections.Concurrent.ConcurrentDictionary<string, string> ActiveTabs =>
        ActiveTabsBySession.GetValue(_viewportController, static _ => new(StringComparer.Ordinal));

    /// <summary>插件停止时清理其记住的页签状态。</summary>
    internal static void ClearPluginTabs(EasyTierExt.App.Native.ViewportHostController viewportController, string pluginId)
    {
        if (!ActiveTabsBySession.TryGetValue(viewportController, out var tabs)) return;
        string prefix = pluginId + "/";
        foreach (var key in tabs.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                tabs.TryRemove(key, out _);
            }
        }
    }

    private static bool HasTabs(UiSection section) => section.Tabs is { Count: > 0 } && !string.IsNullOrEmpty(section.Id);

    /// <summary>带页签的分组内容：上方常显控件、页签行、页签内容、下方常显控件。<paramref name="fill"/> 时页签内容取剩余高度。</summary>
    private Control CreateTabbedBody(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues, bool fill)
    {
        var tabs = section.Tabs!.Where(t => !string.IsNullOrEmpty(t.Id)).GroupBy(t => t.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var tabIds = tabs.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        bool InTab(UiItem i) => i.Tab is { } t && tabIds.Contains(t);

        int firstTabbed = section.Items.FindIndex(InTab);
        var above = new List<UiItem>();
        var below = new List<UiItem>();
        for (int i = 0; i < section.Items.Count; i++)
        {
            var item = section.Items[i];
            if (InTab(item)) continue;
            (firstTabbed < 0 || i < firstTabbed ? above : below).Add(item);
        }

        string stateKey = $"{pluginId}/{menuId}/{section.Id}";
        // 插件在 schema 里给出 active_tab 时以它为准（插件自己记录页签）；否则沿用用户最后选的页签
        string? active = section.ActiveTab is { } explicitTab && tabIds.Contains(explicitTab) ? explicitTab : null;
        if (active is null && ActiveTabs.TryGetValue(stateKey, out var remembered)) active = remembered;
        if (active is null && cachedValues is not null && cachedValues.TryGetValue(UiTabsKey.Key(section.Id), out var cached) && cached.ValueKind == JsonValueKind.String)
        {
            active = cached.GetString();
        }
        if (active is null || !tabIds.Contains(active)) active = tabs[0].Id;

        // 页签行之前的图标按钮（如“刷新”）放在页签行右侧
        var tabRowButtons = above.Where(i => i.Type == "icon_button").ToList();
        above = above.Where(i => i.Type != "icon_button").ToList();

        // 页签行
        var tabRow = new FlowPanel { ColumnSpacing = 18, RowSpacing = 4 };
        var visuals = new List<(string Id, TextBlock Text, Border Indicator, Control? Icon)>();
        var panels = new Dictionary<string, Control>(StringComparer.Ordinal);

        void Activate(string id)
        {
            if (!tabIds.Contains(id)) return;
            active = id;
            ActiveTabs[stateKey] = id;
            foreach (var (tid, text, indicator, _) in visuals)
            {
                bool on = tid == id;
                text.Foreground = Brush(on ? Color.FromArgb(255, 249, 250, 251) : TextSecondary);
                text.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
                indicator.Opacity = on ? 1 : 0;
            }
            foreach (var (tid, panel) in panels) panel.IsVisible = tid == id;
        }

        foreach (var tab in tabs)
        {
            string id = tab.Id;
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var icon = UiIcons.Create(tab.Icon, 14, Brush(TextSecondary));
            if (icon is not null) head.Children.Add(icon);
            var text = new TextBlock { Text = tab.Label, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(text);
            var badgeText = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brush(Colors.White), VerticalAlignment = VerticalAlignment.Center };
            var badge = new Border
            {
                CornerRadius = new CornerRadius(8),
                MinWidth = 18,
                Padding = new Thickness(5, 0, 5, 1),
                Background = Brush(Accent),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeText
            };
            void SetBadge(string? value)
            {
                badgeText.Text = value ?? string.Empty;
                badge.IsVisible = !string.IsNullOrEmpty(value);
            }
            SetBadge(tab.Badge);
            if (cachedValues is not null && cachedValues.TryGetValue(UiTabsKey.BadgeKey(section.Id, id), out var cb)) SetBadge(FormatBadge(cb));
            _updaters[UiTabsKey.BadgeKey(section.Id, id)] = v => SetBadge(FormatBadge(v));
            head.Children.Add(badge);

            var indicator = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = Brush(Accent) };
            var stack = new StackPanel { Spacing = 5 };
            stack.Children.Add(head);
            stack.Children.Add(indicator);
            var button = new Button
            {
                Content = stack,
                Background = Brush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 2),
                Tag = TabButtonTagPrefix + id
            };
            button.Click += async (_, _) =>
            {
                if (_suppressEvents || active == id) return;
                Activate(id);
                await RaiseAsync(pluginId, menuId, section.Id, "tab", JsonSerializer.SerializeToElement(id));
            };
            visuals.Add((id, text, indicator, icon));
            tabRow.Children.Add(button);
        }

        // 每个页签一块内容
        var content = new Grid();
        foreach (var tab in tabs)
        {
            var items = section.Items.Where(i => i.Tab == tab.Id).ToList();
            Control panel = fill ? CreateFillItems(pluginId, menuId, items, cachedValues) : CreateStackItems(pluginId, menuId, items, cachedValues, 12);
            panel.Tag = TabPanelTagPrefix + tab.Id;
            panels[tab.Id] = panel;
            content.Children.Add(panel);
        }

        _updaters[UiTabsKey.Key(section.Id)] = v =>
        {
            if (v.ValueKind == JsonValueKind.String && v.GetString() is { } id) Activate(id);
        };
        Activate(active);

        var body = new Grid { RowSpacing = 12 };
        void Add(Control c, bool star)
        {
            body.RowDefinitions.Add(new RowDefinition(star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto));
            Grid.SetRow(c, body.RowDefinitions.Count - 1);
            body.Children.Add(c);
        }
        if (above.Count > 0) Add(CreateStackItems(pluginId, menuId, above, cachedValues, 12), false);
        if (tabRowButtons.Count > 0)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            foreach (var b in tabRowButtons) buttons.Children.Add(CreateIconButton(pluginId, menuId, b, ResolveValue(b, cachedValues)));
            Add(new LabeledRow(tabRow, buttons) { LabelMinWidth = 100, MinRowHeight = 32, Spacing = 12 }, false);
        }
        else
        {
            Add(tabRow, false);
        }
        Add(content, fill);
        if (below.Count > 0) Add(CreateStackItems(pluginId, menuId, below, cachedValues, 12), false);
        return body;

        static string? FormatBadge(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.TryGetInt64(out var n) && n == 0 ? null : v.ToString(),
            _ => null
        };
    }

    /// <summary>按内容高度排列的一组控件，相邻的按钮排成一行。</summary>
    private StackPanel CreateStackItems(string pluginId, string menuId, List<UiItem> items, Dictionary<string, JsonElement>? cachedValues, double spacing)
    {
        var stack = new StackPanel { Spacing = spacing };
        for (int i = 0; i < items.Count; i++)
        {
            if (TryCreateToggleRow(pluginId, menuId, items, i, cachedValues, out var toggleRow, out int used))
            {
                stack.Children.Add(toggleRow);
                i += used - 1;
                continue;
            }
            int end = i;
            while (end < items.Count && IsPlainButton(items[end], cachedValues)) end++;
            if (end - i >= 2)
            {
                stack.Children.Add(CreateButtonRow(pluginId, menuId, items.GetRange(i, end - i), cachedValues));
                i = end - 1;
                continue;
            }
            var item = items[i];
            stack.Children.Add(CreateItem(pluginId, menuId, item, ResolveValue(item, cachedValues)));
        }
        return stack;
    }

    /// <summary>填充分组里的一组控件：最后一个列表类控件取剩余高度（表格虚拟化，其他列表在内部滚动）。</summary>
    private Grid CreateFillItems(string pluginId, string menuId, List<UiItem> items, Dictionary<string, JsonElement>? cachedValues)
    {
        var grid = new Grid { RowSpacing = 12 };
        int star = items.FindLastIndex(i => FillListTypes.Contains(i.Type));
        if (star < 0) star = items.Count - 1;
        _fillDepth++;
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                _fillTableAllowed = i == star;
                var control = CreateItem(pluginId, menuId, item, ResolveValue(item, cachedValues));
                if (i == star && !HasPinnedListHeader(item) && item.Type is not ("table" or "screen_layout" or "canvas"))
                {
                    control = new ScrollViewer
                    {
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = control
                    };
                }
                grid.RowDefinitions.Add(new RowDefinition(i == star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto));
                Grid.SetRow(control, i);
                grid.Children.Add(control);
            }
        }
        finally
        {
            _fillDepth--;
            _fillTableAllowed = false;
        }
        return grid;
    }
}
