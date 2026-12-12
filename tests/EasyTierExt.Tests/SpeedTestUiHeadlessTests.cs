using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using PeerSpeedTest;
using PeerSpeedTest.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 任务类界面能力（visibility / item_list / activity / metrics / row_action_menu / table_paging / table_row_detail / section_fill）
/// 与对端测速新页面的无界面测试。
/// </summary>
public sealed class SpeedTestUiHeadlessTests
{
    private const string PluginId = "peer-speedtest";
    private const string MenuId = "main";

    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static Dictionary<string, JsonElement> Values(Dictionary<string, object?> values) =>
        values.ToDictionary(kv => kv.Key, kv => J(kv.Value));

    [AvaloniaFact]
    public void Visibility_AnimatesShowAndHide_ThenReleasesSpace()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900, 1200);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection { Id = "a", Title = "常显", Items = [new UiItem { Key = "t", Type = "text", Value = J("常显内容") }] },
                new UiSection
                {
                    Id = "b", Title = "可切换", Hidden = true,
                    Items = [new UiItem { Key = "inner", Type = "text", Hidden = false, Value = J("内部控件") }]
                },
                new UiSection { Id = "c", Title = "普通分组", Items = [] }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            // 只有设置了 hidden 的才包一层
            Assert.Equal(["b", "inner"], renderer.RevealHosts.Keys.Order());
            var host = renderer.RevealHosts["b"];
            Assert.False(host.IsVisible);
            Assert.Equal(0, host.Bounds.Height);

            renderer.ApplyValues(new() { ["visible:b"] = J(true) });
            Assert.True(host.Animating);
            Assert.True(host.IsVisible);
            Assert.True(host.Progress < 1);
            Layout(window);
            double partial = host.Bounds.Height;

            // 动画在 180ms 左右自然结束
            WaitUntil(() => !host.Animating, window);
            Layout(window);
            Assert.Equal(1, host.Progress);
            Assert.True(host.Bounds.Height > partial);
            Assert.True(host.Bounds.Height > 20);

            renderer.ApplyValues(new() { ["visible:b"] = J(false) });
            Assert.True(host.IsVisible); // 收起过程中仍可见
            WaitUntil(() => !host.Animating, window);
            Layout(window);
            Assert.False(host.IsVisible);

            // 控件级切换 + { visible } 对象格式；重复下发同一状态不重新开始动画
            renderer.ApplyValues(new() { ["visible:inner"] = J(new { visible = false }) });
            renderer.FinishAnimations();
            Assert.False(renderer.RevealHosts["inner"].IsVisible);
            renderer.ApplyValues(new() { ["visible:inner"] = J(false) });
            Assert.False(renderer.RevealHosts["inner"].Animating);

            // 重新渲染（切换页面后回来）按缓存的 visible: 值恢复，不播放动画
            var root2 = renderer.Render(PluginId, MenuId, schema, new() { ["visible:b"] = J(true) });
            window.Content = root2;
            Layout(window);
            Assert.True(renderer.RevealHosts["b"].IsVisible);
            Assert.False(renderer.RevealHosts["b"].Animating);
            Assert.Empty(actions);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ItemList_RowActionMenu_ReturnsSelectedItem()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900, 1200);
        using var _ = viewport;
        var menu = J(new object[] { new { label = "并发线程", disabled = true }, new { id = "1", label = "1 线程" }, new { id = "4", label = "4 线程", @checked = true } });
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s", Title = "网络测速",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "peers", Type = "item_list", Placeholder = "暂无节点",
                            RowActions =
                            [
                                new UiRowAction { Id = "test", Label = "测速", Style = UiItemStyles.Accent, WhenKey = "action", WhenEquals = J("test"), Menu = menu },
                                new UiRowAction { Id = "test", Label = "重新测速", Style = UiItemStyles.Link, WhenKey = "action", WhenEquals = J("retest") },
                                new UiRowAction { Id = "plain", Label = "详情" }
                            ]
                        }
                    ]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            Assert.Contains("暂无节点", Texts(root));
            renderer.ApplyValues(new()
            {
                ["peers"] = J(new object[]
                {
                    new { id = "p1", title = "OSAKASTAR", subtitle = "RELAY · 190 ms", dot = "success", action = "test" },
                    new
                    {
                        id = "p2", title = "DESKTOP", subtitle = "P2P · 3 ms", dot = "success", action = "retest", status = new { text = "↑ 18 Mbps", tone = "muted" },
                        menus = new Dictionary<string, object> { ["test"] = new object[] { new { id = "8", label = "8 线程" } } }
                    }
                })
            });
            Layout(window);
            Assert.False(Descendants<TextBlock>(root).First(x => x.Text == "暂无节点").IsVisible);
            var row1 = Descendants<Border>(root).Single(b => Equals(b.Tag, "p1"));
            var row2 = Descendants<Border>(root).Single(b => Equals(b.Tag, "p2"));
            Assert.Contains("RELAY · 190 ms", Texts(row1));
            Assert.Contains("↑ 18 Mbps", Texts(row2));

            // 带菜单的按钮：菜单挂在按钮上，选中后回传菜单项 id
            var test = Descendants<Button>(row1).Single(b => Equals(b.Tag, "test"));
            Assert.NotNull(test.ContextMenu);
            var items = test.ContextMenu!.Items.OfType<MenuItem>().ToList();
            Assert.False(items[0].IsEnabled);
            Assert.True(items[2].IsChecked);
            items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var a = Assert.Single(actions);
            Assert.Equal(("peers", "test", "p1", "1"), (a.Key, a.Action, a.RowId, a.Value?.GetString()));

            // 行数据 menus 覆盖操作自带的菜单
            var retest = Descendants<Button>(row2).Single(b => Equals(b.Tag, "test"));
            Assert.Contains("重新测速", Texts(retest));
            retest.ContextMenu!.Items.OfType<MenuItem>().Single().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal("8", actions[^1].Value?.GetString());

            // 没有菜单的按钮直接回传
            Descendants<Button>(row1).Single(b => Equals(b.Tag, "plain")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(("plain", "p1", null), (actions[^1].Action, actions[^1].RowId, actions[^1].Value));

            // 内容不变时复用行控件
            renderer.ApplyValues(new() { ["peers"] = J(new object[] { new { id = "p1", title = "OSAKASTAR", subtitle = "RELAY · 190 ms", dot = "success", action = "test" } }) });
            Layout(window);
            Assert.Same(row1, Descendants<Border>(root).Single(b => Equals(b.Tag, "p1")));
            Assert.DoesNotContain(Descendants<Border>(root), b => Equals(b.Tag, "p2"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void CardList_LegendSharesTitleRowWithClearButton()
    {
        var (window, viewport, renderer) = Create(new List<EventUiActionParams>(), 930, 480);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections = [new UiSection
            {
                Id = "history", Fill = true, Title = "Clipboard history",
                HeaderItems = [new UiItem { Key = "clear", Type = "button", Label = "Clear history" }],
                Items = [new UiItem { Key = "history", Type = "card_list" }]
            }]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            renderer.ApplyValues(new() { ["history"] = J(new
            {
                legend = new[] { new { label = "1 min" }, new { label = "10 min" }, new { label = "1 hour" } },
                cards = Array.Empty<object>()
            }) });
            Layout(window);
            var title = Descendants<TextBlock>(root).Single(t => t.Text == "Clipboard history");
            var clear = Descendants<Button>(root).Single(b => b.Content is TextBlock { Text: "Clear history" });
            Point Center(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), root)!.Value;
            foreach (var text in new[] { "1 min", "10 min", "1 hour" })
            {
                var label = Descendants<TextBlock>(root).Single(t => t.Text == text);
                Assert.InRange(Math.Abs(Center(title).Y - Center(label).Y), 0, 3);
                Assert.InRange(Center(label).X, Center(title).X, Center(clear).X);
                Assert.Same(title.FindAncestorOfType<ScrollViewer>(), label.FindAncestorOfType<ScrollViewer>());
            }
            Assert.InRange(Math.Abs(Center(clear).Y - Center(title).Y), 0, 3);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ItemList_FillPinsAppHeaderAndScrollsOnlyServices()
    {
        var (window, viewport, renderer) = Create(new List<EventUiActionParams>(), 940, 460);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections = [new UiSection
            {
                Id = "list", Fill = true,
                Items = [new UiItem
                {
                    Key = "rows", Type = "item_list", Style = UiItemStyles.Inline,
                    Columns = [new() { Key = "a", Label = "Alpha" }, new() { Key = "b", Label = "Beta" }],
                    RowActions = [new() { Id = "more", Label = "More", Icon = UiIconNames.More, Style = UiItemStyles.Icon }]
                }]
            }]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            void Rows(int n)
            {
                renderer.ApplyValues(new()
                {
                    ["rows"] = J(Enumerable.Range(0, n).Select(i => new
                    {
                        id = $"row{i}", title = $"Service {i}", addr = "10.0.0.1:65001", checks = new { a = true, b = false }
                    }).ToArray())
                });
                Layout(window);
            }
            Rows(30);
            var header = Descendants<Border>(root).Single(b => Equals(b.Tag, DeclarativePluginRenderer.ItemListChecksHeaderTag));
            var row = Descendants<Border>(root).Single(b => Equals(b.Tag, "row0"));
            var scroll = row.FindAncestorOfType<ScrollViewer>()!;
            Point Position(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width / 2, 0), root)!.Value;
            var top = Position(header).Y;
            var first = Position(row).Y;
            Assert.Contains("服务名称 · 30", Texts(header));
            Assert.True(header.Bounds.Height <= 38);
            scroll.Offset = new Vector(0, 140);
            Layout(window);
            Assert.True(Position(row).Y < first - 100);
            Assert.Equal(top, Position(header).Y);
            window.Width = 620;
            Layout(window);
            var count = Descendants<TextBlock>(header).Single(t => t.Text == "30");
            var check = Descendants<CheckBox>(row).Single(c => Equals(c.Tag, "a"));
            Assert.InRange(Math.Abs(Position(check).X - Position(count).X), 0, 1);
            Rows(2);
            Assert.Contains("服务名称 · 2", Texts(header));
            Assert.Equal(0, scroll.Offset.Y);
            Assert.InRange(Math.Abs(Position(check).X - Position(count).X), 0, 1);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ItemList_CheckColumns_HeaderCounts_AlignedChecks_AndIconActions()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900, 1200);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s", Title = "MCP",
                    Items =
                    [
                        new UiItem { Key = "add", Type = "icon_button", Label = "添加", Icon = UiIconNames.Plus, Style = UiItemStyles.Accent },
                        new UiItem
                        {
                            Key = "rows", Type = "item_list", Style = UiItemStyles.Inline,
                            Columns = [new UiTableColumn { Key = "a", Label = "应用甲", Badge = "A", Color = "#D97757" }, new UiTableColumn { Key = "b", Label = "应用乙" }],
                            RowActions =
                            [
                                new UiRowAction { Id = "go", Label = "执行", WhenKey = "go", WhenEquals = J(true) },
                                new UiRowAction { Id = "login", Label = "登录", Style = UiItemStyles.Link, WhenKey = "login", WhenEquals = J(true) },
                                new UiRowAction { Id = "more", Label = "更多", Icon = UiIconNames.More, Style = UiItemStyles.Icon, Menu = J(new object[] { new { id = "x", label = "删除" } }) }
                            ]
                        }
                    ]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            renderer.ApplyValues(new()
            {
                ["rows"] = J(new object[]
                {
                    new { id = "r1", title = "一", checks = new { a = true, b = false }, go = true },
                    new { id = "r2", title = "二", checks = new { a = true, b = true }, checks_disabled = new[] { "b" }, login = true },
                    new { id = "r3", title = "三" }
                })
            });
            Layout(window);
            // 列头：徽标与勾选数量
            var header = Descendants<Border>(root).Single(b => Equals(b.Tag, DeclarativePluginRenderer.ItemListChecksHeaderTag));
            Assert.Equal(["A", "2", "应", "1"], Texts(header).ToArray());

            var row1 = Descendants<Border>(root).Single(b => Equals(b.Tag, "r1"));
            var row2 = Descendants<Border>(root).Single(b => Equals(b.Tag, "r2"));
            var row3 = Descendants<Border>(root).Single(b => Equals(b.Tag, "r3"));
            Assert.Equal(2, Descendants<CheckBox>(row1).Count());
            Assert.Empty(Descendants<CheckBox>(row3)); // 没有 checks 的行不显示复选框
            Assert.False(Descendants<CheckBox>(row2).Single(c => Equals(c.Tag, "b")).IsEnabled);

            // 列对齐：不同行（行操作个数不同）的同一列复选框、与列头徽标水平位置相同；行操作在最右侧（勾选列之后），各行的“更多”也对齐
            double X(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width / 2, 0), root)!.Value.X;
            var a1 = Descendants<CheckBox>(row1).Single(c => Equals(c.Tag, "a"));
            var a2 = Descendants<CheckBox>(row2).Single(c => Equals(c.Tag, "a"));
            var badgeA = Descendants<TextBlock>(header).First(t => t.Text == "A");
            Assert.InRange(Math.Abs(X(a1) - X(a2)), 0, 1);
            Assert.InRange(Math.Abs(X(a1) - X(badgeA)), 0, 1);
            var more1 = Descendants<Button>(row1).Single(b => Equals(b.Tag, "more"));
            var more2 = Descendants<Button>(row2).Single(b => Equals(b.Tag, "more"));
            Assert.True(X(more1) > X(Descendants<CheckBox>(row1).Single(c => Equals(c.Tag, "b"))));
            Assert.InRange(Math.Abs(X(more1) - X(more2)), 0, 1);
            // 文字链接（如“登录”）在复选框左侧，不影响各行复选框与“⋯”的对齐
            var login2 = Descendants<Button>(row2).Single(b => Equals(b.Tag, "login"));
            Assert.True(X(login2) < X(a2));
            Assert.Empty(Descendants<Button>(row1).Where(b => Equals(b.Tag, "login")));

            // 勾选回传 check 事件
            Descendants<CheckBox>(row1).Single(c => Equals(c.Tag, "b")).IsChecked = true;
            var ev = Assert.Single(actions);
            Assert.Equal(("rows", "check", "r1"), (ev.Key, ev.Action, ev.RowId));
            Assert.Equal("b", ev.Value!.Value.GetProperty("column").GetString());
            Assert.True(ev.Value!.Value.GetProperty("checked").GetBoolean());

            // icon 样式的行操作只显示图标，文字在悬停提示里
            var more = Descendants<Button>(row1).Single(b => Equals(b.Tag, "more"));
            Assert.DoesNotContain("更多", Texts(more));
            Assert.Equal("更多", ToolTip.GetTip(more));
            // 强调色的图标按钮
            var add = Descendants<Button>(root).Single(b => Equals(ToolTip.GetTip(b), "添加"));
            Assert.DoesNotContain("添加", Texts(add));
            Assert.NotNull(add.Background);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ItemList_SingleCheckColumn_CountLeftOfBadge_OneLine()
    {
        var (window, viewport, renderer) = Create(new List<EventUiActionParams>(), 900, 600);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s", Title = "设备",
                    Items = [new UiItem { Key = "rows", Type = "item_list", Style = UiItemStyles.Inline, Columns = [new UiTableColumn { Key = "ok", Label = "接受", Badge = "接受", Color = "#22C55E" }] }]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            renderer.ApplyValues(new() { ["rows"] = J(new object[] { new { id = "d1", title = "Gaming", checks = new { ok = true } } }) });
            Layout(window);
            var header = Descendants<Border>(root).Single(b => Equals(b.Tag, DeclarativePluginRenderer.ItemListChecksHeaderTag));
            Assert.Equal(["1", "接受"], Texts(header).ToArray());
            Point P(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), root)!.Value;
            var count = Descendants<TextBlock>(header).Single(t => t.Text == "1");
            var badge = Descendants<TextBlock>(header).Single(t => t.Text == "接受");
            // 同一行，数量在徽标左边
            Assert.InRange(Math.Abs(P(count).Y - P(badge).Y), 0, 2);
            Assert.True(P(count).X < P(badge).X);
            // 徽标仍与复选框对齐
            var check = Descendants<CheckBox>(root).Single();
            Assert.InRange(Math.Abs(P(check).X - P(badge).X), 0, 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Activity_And_Metrics_UpdateInPlace_AndRaiseActions()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900, 1200);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s",
                    Items =
                    [
                        new UiItem { Key = "task", Type = "activity", Value = J(new { busy = true, text = "等待对端接受测速请求", sub = "连接建立后自动开始", actions = new object[] { new { id = "cancel", label = "取消" } } }) },
                        new UiItem { Key = "m", Type = "metrics", Value = J(new { items = new object[] { new { label = "实时上传", value = "42.8", unit = "Mbps", tone = "accent" } } }) }
                    ]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            Assert.True(Descendants<Control>(root).Single(c => c.GetType().Name == "BusySpinner").IsVisible);
            Assert.Contains("等待对端接受测速请求", Texts(root));
            FindButton(root, "取消").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(("task", "cancel"), (actions[^1].Key, actions[^1].Action));

            renderer.ApplyValues(new() { ["task"] = J(new { text = "上传阶段 · 9 / 15 秒", progress = 60, actions = new object[] { new { id = "stop", label = "停止" } } }) });
            Layout(window);
            Assert.False(Descendants<Control>(root).Single(c => c.GetType().Name == "BusySpinner").IsVisible);
            var bar = Descendants<ProgressBar>(root).Single(p => p.IsVisible);
            Assert.Equal(60, bar.Value);
            Assert.Contains("停止", Texts(root));
            Assert.DoesNotContain("取消", Texts(root));

            var value = Descendants<TextBlock>(root).Single(t => t.Text == "42.8");
            renderer.ApplyValues(new() { ["m"] = J(new { items = new object[] { new { label = "实时上传", value = "50", unit = "Mbps", tone = "accent" } } }) });
            Assert.Equal("50", value.Text); // 同一控件原地更新

            renderer.ApplyValues(new()
            {
                ["m"] = J(new
                {
                    title = "测速完成", severity = "success", actions = new object[] { new { id = "toggle_chart", label = "查看曲线 ⌄" } },
                    items = new object[] { new { label = "上传", value = "43", unit = "Mbps" }, new { label = "下载", value = "185", unit = "Mbps" }, new { label = "延迟", value = "134", unit = "ms" } },
                    note = "结果取每个方向最后 5 秒均值"
                })
            });
            Layout(window);
            Assert.Contains("测速完成", Texts(root));
            Assert.Contains("185", Texts(root));
            FindButton(root, "查看曲线 ⌄").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(("m", "toggle_chart"), (actions[^1].Key, actions[^1].Action));
        }
        finally
        {
            window.Close();
        }
    }

    private static UiItem HistoryTable(int? pageSize = 20) => new()
    {
        Key = "history", Type = "table", Expandable = true, PageSize = pageSize, Placeholder = "暂无测速记录",
        Columns = [new() { Key = "peer", Label = "节点" }, new() { Key = "up", Label = "↑ 上行" }, new() { Key = "down", Label = "↓ 下行" }]
    };

    private static object[] HistoryRows(int count, string? expanded = null, bool chart = false) => Enumerable.Range(0, count).Select(i => (object)new Dictionary<string, object?>
    {
        ["row_id"] = $"h{i}",
        ["peer"] = $"NODE-{i}",
        ["up"] = $"↑ {i} Mbps",
        ["down"] = "↓ 45 Mbps",
        ["detail"] = $"h{i}" == expanded
            ? new { items = new object[] { new { label = "并发线程", value = "4 线程" } }, note = chart ? "实际采样" : "无曲线数据（该记录未保存采样）", chart = chart ? UiGalleryWindow.SampleChart() : (JsonElement?)null }
            : null
    }).ToArray();

    [AvaloniaFact]
    public void RichTable_PagesRows_AndExpandsDetailOnRowClick()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900, 1600);
        using var _ = viewport;
        var schema = new UiPageSchema { Sections = [new UiSection { Id = "h", Title = "测速记录", Items = [HistoryTable()] }] };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            Assert.Contains("暂无测速记录", Texts(root));
            renderer.ApplyValues(new() { ["history"] = J(HistoryRows(45)) });
            Layout(window);
            Assert.Equal(20, RowRoots(root).Count);
            Assert.Contains("第 1 / 3 页 · 共 45 条", Texts(root));
            FindButton(root, "下一页").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert.Equal("h20", RowRoots(root)[0].Tag);
            FindButton(root, "上一页").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);

            // 点击行：回传 toggle（展开由插件决定）
            var row = RowRoots(root)[1];
            var rowBorder = (Border)row.Children[0];
            var center = rowBorder.TranslatePoint(new Point(40, rowBorder.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Assert.Equal(("history", "toggle", "h1"), (actions[^1].Key, actions[^1].Action, actions[^1].RowId));

            // 插件下发带 detail 的行：同一行控件展开详情（无曲线时只显示摘要与说明）
            renderer.ApplyValues(new() { ["history"] = J(HistoryRows(45, "h1")) });
            Layout(window);
            Assert.Same(row, RowRoots(root)[1]);
            var detailHost = row.Children.OfType<Control>().Single(c => c.GetType().Name == "RevealHost");
            Assert.True(detailHost.IsVisible);
            renderer.FinishAnimations();
            WaitUntil(() => Texts(row).Contains("无曲线数据（该记录未保存采样）"), window);

            // 有曲线时显示图表；收起后详情隐藏
            renderer.ApplyValues(new() { ["history"] = J(HistoryRows(45, "h1", chart: true)) });
            Layout(window);
            Assert.Contains("实际采样", Texts(row));
            renderer.ApplyValues(new() { ["history"] = J(HistoryRows(45)) });
            WaitUntil(() => !detailHost.IsVisible, window);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FillSection_TakesRemainingHeight_AndVirtualizesRows()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900, 900);
        using var _ = viewport;
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection { Id = "top", Title = "网络测速", Items = [new UiItem { Key = "t", Type = "text", Value = J("节点列表") }] },
                new UiSection { Id = "h", Title = "测速记录", Fill = true, Items = [HistoryTable()] }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            renderer.ApplyValues(new() { ["history"] = J(HistoryRows(200)) });
            Layout(window);
            var scroller = Assert.IsType<ScrollViewer>(root);
            var stack = Assert.IsType<FillStackPanel>(scroller.Content);
            var fill = stack.FillChild!;
            // 记录卡片占到可见区域底部，整页不需要滚动
            Assert.InRange(fill.Bounds.Bottom, scroller.Bounds.Height - 2, scroller.Bounds.Height + 2);
            Assert.True(fill.Bounds.Height >= FillStackPanel.MinFillHeight);
            // 填充分组里不分页，200 行只布局可见的一部分
            Assert.DoesNotContain(VisibleTexts(root), t => t.StartsWith("第 1 /", StringComparison.Ordinal));
            int realized = RowRoots(root).Count;
            Assert.InRange(realized, 5, 60);

            // 窗口变矮：记录区不小于最小高度，整页可滚动
            window.Height = 300;
            Layout(window);
            Assert.True(fill.Bounds.Height >= FillStackPanel.MinFillHeight - 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FillSection_CardList_ScrollsInsideCard_TopStaysVisible()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 900, 700);
        using var _ = viewport;
        var cards = Enumerable.Range(0, 40).Select(i => new { id = $"c{i}", text = $"第 {i} 条记录" }).ToArray();
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection { Id = "status", Compact = true, Items = [new UiItem { Key = "s", Type = "status", Label = "状态", Value = J("已共享 1 台") }] },
                new UiSection
                {
                    Id = "history", Title = "剪贴板历史", Fill = true,
                    Items = [new UiItem { Key = "history", Type = "card_list", Value = J(cards) }, new UiItem { Key = "btn_clear", Type = "button", Label = "清空历史" }]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            var scroller = Assert.IsType<ScrollViewer>(root);
            // 整页不滚动：内容高度等于可见高度
            Assert.InRange(scroller.Extent.Height, 0, scroller.Viewport.Height + 2);
            // 历史在卡片内滚动，“清空历史”按钮在可见区域内
            var inner = Descendants<ScrollViewer>(root).First(s => !ReferenceEquals(s, scroller) && s.Content is Control c && Texts(c).Any(t => t == "第 0 条记录"));
            Assert.True(inner.Extent.Height > inner.Viewport.Height + 50);
            var clear = Descendants<Button>(root).First(b => Texts(b).Contains("清空历史"));
            var p = clear.TranslatePoint(new Point(0, clear.Bounds.Height), scroller)!.Value;
            Assert.True(p.Y <= scroller.Bounds.Height + 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FillSection_Split_SourcePickerScrolls_PrimaryButtonVisible()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 1100, 700);
        using var _ = viewport;
        var sourceCards = Enumerable.Range(0, 24).Select(i => new UiSourceCard { Id = $"w{i}", Title = $"窗口 {i}" }).ToList();
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection { Id = "peers", Title = "正在共享的节点", Items = [new UiItem { Key = "t", Type = "text", Value = J("节点") }] },
                new UiSection
                {
                    Id = "share", Title = "屏幕共享", Layout = "split", Fill = true,
                    Items =
                    [
                        new UiItem { Key = "src", Type = "source_picker", Column = "left", ActiveTab = "window", Cards = sourceCards },
                        new UiItem { Key = "fps", Type = "status", Label = "帧率", Value = J("30") },
                        new UiItem { Key = "btn_share", Type = "button", Label = "开始共享", Primary = true }
                    ]
                }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);
            var scroller = Assert.IsType<ScrollViewer>(root);
            Assert.InRange(scroller.Extent.Height, 0, scroller.Viewport.Height + 2);
            var btn = Descendants<Button>(root).First(b => Texts(b).Contains("开始共享"));
            var p = btn.TranslatePoint(new Point(0, btn.Bounds.Height), scroller)!.Value;
            Assert.True(p.Y <= scroller.Bounds.Height + 1);
            // 选源卡片区在内部滚动
            var picker = Descendants<ScrollViewer>(root).First(s => s.Content is UniformWrapPanel);
            Assert.True(picker.Extent.Height > picker.Viewport.Height + 50);
        }
        finally
        {
            window.Close();
        }
    }

    public static IEnumerable<object[]> Phases() => Enum.GetValues<SpeedTestPhase>().Select(p => new object[] { p });

    [AvaloniaTheory]
    [MemberData(nameof(Phases))]
    public void SpeedTestPage_RendersEachState_AtEveryWidth(SpeedTestPhase phase)
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 1100, 1000);
        using var _ = viewport;
        var (m, _) = PeerSpeedTestUiTests.Machine(phase);
        var history = Enumerable.Range(0, 30).Select(i => new HistoryEntry { Id = $"h{i}", Hostname = "OSAKASTAR", Time = DateTime.Now, UpMbps = 18, DownMbps = 45 }).ToList();
        var model = PeerSpeedTestUiTests.Model(m, history: history);
        var root = renderer.Render(PluginId, MenuId, SpeedTestUi.BuildSchema(model, modern: true), null);
        window.Content = root;
        window.Show();
        try
        {
            renderer.ApplyValues(Values(SpeedTestUi.BuildValues(model, modern: true)));
            renderer.FinishAnimations();
            foreach (int width in new[] { 1100, 760, 420 })
            {
                window.Width = width;
                Layout(window);
                AssertPanelsDoNotOverflow(root);
            }

            bool Shown(string key) => renderer.RevealHosts[key].IsVisible;
            var vis = SpeedTestUi.Visibility(model);
            foreach (var (key, visible) in vis) Assert.Equal(visible, Shown(key));
            var texts = VisibleTexts(root);
            Assert.Contains("网络测速", texts);
            Assert.Contains("测速记录", texts);
            switch (phase)
            {
                case SpeedTestPhase.Idle:
                    Assert.Contains("单线程", texts);
                    Assert.Contains("多线程", texts);
                    Assert.DoesNotContain("停止", texts);
                    Assert.DoesNotContain("实时上传", texts);
                    break;
                case SpeedTestPhase.Pending:
                    Assert.Contains("等待对端接受测速请求", texts);
                    Assert.DoesNotContain("DESKTOP-PC", texts);
                    break;
                case SpeedTestPhase.Running:
                    Assert.Contains("实时上传", texts);
                    Assert.Contains("上传阶段 · 9 / 15 秒", texts);
                    Assert.Contains("停止", texts);
                    break;
                case SpeedTestPhase.Completed:
                    Assert.Contains("测速完成", texts);
                    Assert.Contains("查看曲线 ⌄", texts);
                    Assert.Contains("单线程", texts);
                    Assert.Contains("多线程", texts);
                    Assert.DoesNotContain("停止", texts);
                    break;
                case SpeedTestPhase.Failed:
                    Assert.Contains("测速失败", texts);
                    break;
                case SpeedTestPhase.Cancelled:
                    Assert.Contains("已取消测速", texts);
                    break;
            }
            Assert.Empty(actions);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SpeedTestChart_FitsViewportThroughoutTest()
    {
        // 1310 × 767 窗口扣除侧栏、标题和页边距。
        var (window, viewport, renderer) = Create([], 1112, 680);
        using var _ = viewport;
        var machine = new SpeedTestStateMachine();
        var peer = PeerSpeedTestUiTests.Peer();
        machine.Configure(PeerSpeedTestUiTests.TargetOf(peer));
        int run = machine.Start(1, DateTime.Now)!.Value;
        machine.Accept(run);
        SpeedPageModel Model() => PeerSpeedTestUiTests.Model(machine, peers: [peer]);
        window.Content = renderer.Render(PluginId, MenuId, SpeedTestUi.BuildSchema(Model(), modern: true), null);
        window.Show();
        try
        {
            double CheckChart()
            {
                renderer.ApplyValues(Values(SpeedTestUi.BuildValues(Model(), modern: true)));
                renderer.FinishAnimations();
                Layout(window);
                var host = renderer.RevealHosts[SpeedTestUi.KeyChart];
                var scroll = host.GetVisualAncestors().OfType<ScrollViewer>().First();
                Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1,
                    $"Chart {scroll.Extent.Height} exceeds viewport {scroll.Viewport.Height}");
                var grid = Assert.IsType<Grid>(host.Child);
                var plot = grid.Children[1];
                Assert.True(plot.Bounds.Height >= 64);
                var stats = grid.Children[4];
                Assert.True(stats.IsVisible && stats.Bounds.Bottom <= host.Bounds.Height + 1);
                Assert.True(stats.TranslatePoint(new Point(0, stats.Bounds.Height), window)!.Value.Y <= window.Bounds.Height + 1);
                return plot.Bounds.Height;
            }

            CheckChart();
            machine.SetPing(run, new PingResult(5, 5, 378, 70, 520, 266));
            machine.Advance(run, SpeedTestStage.Upload);
            machine.AddSample(run, SpeedTestStage.Upload, new SpeedSample(0.1, 24e6));
            var compact = CheckChart();
            window.Height = 900;
            Assert.True(CheckChart() > compact);
            window.Height = 680;
            machine.Advance(run, SpeedTestStage.Download);
            machine.AddSample(run, SpeedTestStage.Download, new SpeedSample(0.1, 32e6));
            CheckChart();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void SpeedTestPage_StateTransitions_OnlyToggleRegions_AndKeepUserExpandedChart()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 1000, 1000);
        using var _ = viewport;
        var machine = new SpeedTestStateMachine();
        bool? curve = null;
        SpeedPageModel Model() => PeerSpeedTestUiTests.Model(machine, curve: curve);
        var root = renderer.Render(PluginId, MenuId, SpeedTestUi.BuildSchema(Model(), modern: true), null);
        window.Content = root;
        window.Show();
        try
        {
            void Push()
            {
                renderer.ApplyValues(Values(SpeedTestUi.BuildValues(Model(), modern: true)));
                Layout(window);
            }

            Push();
            var chartHost = renderer.RevealHosts[SpeedTestUi.KeyChart];
            var consoleHost = renderer.RevealHosts[SpeedTestUi.SectionConsole];
            Assert.False(consoleHost.IsVisible);

            machine.Configure(PeerSpeedTestUiTests.TargetOf(PeerSpeedTestUiTests.Peer()));
            int runId = machine.Start(4, DateTime.Now)!.Value;
            Push();
            Assert.True(consoleHost.Animating); // 展开带过渡
            renderer.FinishAnimations();
            Assert.False(chartHost.IsVisible);

            machine.Accept(runId);
            machine.Advance(runId, SpeedTestStage.Upload);
            machine.AddSample(runId, SpeedTestStage.Upload, new SpeedSample(0.1, 10e6));
            Push();
            Assert.True(chartHost.TargetVisible);
            renderer.FinishAnimations();

            // 用户在测速中点了“查看 / 收起曲线”后再展开：完成后保持展开
            curve = true;
            machine.SetUpload(runId, new PhaseResult { AverageBps = 10e6 });
            machine.Advance(runId, SpeedTestStage.Download);
            machine.SetDownload(runId, new PhaseResult { AverageBps = 20e6 });
            machine.Complete(runId);
            Push();
            Assert.True(chartHost.IsVisible);
            Assert.False(chartHost.Animating);

            // 没有手动展开时完成后自动收起（带过渡）
            curve = null;
            Push();
            Assert.False(chartHost.TargetVisible);
            Assert.True(chartHost.Animating);
            renderer.FinishAnimations();
            Assert.False(chartHost.IsVisible);
            Assert.True(renderer.RevealHosts[SpeedTestUi.KeyMetrics].IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GalleryTaskSections_RenderWithoutOverflow()
    {
        var actions = new List<EventUiActionParams>();
        var (window, viewport, renderer) = Create(actions, 1100, 1400);
        using var _ = viewport;
        var root = renderer.Render(PluginId, MenuId, new UiPageSchema { Sections = [.. UiGalleryWindow.TaskSections()] }, null);
        window.Content = root;
        window.Show();
        try
        {
            foreach (int width in new[] { 1100, 760, 420 })
            {
                window.Width = width;
                Layout(window);
                AssertPanelsDoNotOverflow(root);
            }
            var texts = Texts(root).ToList();
            Assert.Contains("OSAKASTAR", texts);
            Assert.Contains("等待对端接受测速请求", texts);
            Assert.Contains("测速完成", texts);
            Assert.Contains("曲线为该次测速保存的实际采样（每 100 毫秒）", texts);
        }
        finally
        {
            window.Close();
        }
    }

    // ---------------- 工具 ----------------

    private static List<StackPanel> RowRoots(Visual root) =>
        Descendants<StackPanel>(root).Where(p => p.Tag is string id && id.StartsWith('h') && p.Children.Count == 2).ToList();

    private static (Window, ViewportHostController, DeclarativePluginRenderer) Create(List<EventUiActionParams> actions, double width, double height)
    {
        var window = new Window { Width = width, Height = height };
        var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((pluginId, _, action) =>
        {
            Assert.Equal(PluginId, pluginId);
            actions.Add(action);
            return Task.CompletedTask;
        }, viewport);
        return (window, viewport, renderer);
    }

    private static void Layout(Window window)
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static void WaitUntil(Func<bool> condition, Window window, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "等待超时");
            Thread.Sleep(15);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Layout(window);
        }
    }

    private static IEnumerable<T> Descendants<T>(Visual root) => root.GetVisualDescendants().OfType<T>();

    private static IEnumerable<string> Texts(Visual root) =>
        Descendants<TextBlock>(root).Select(t => t.Text ?? t.Inlines?.Text).OfType<string>();

    private static List<string> VisibleTexts(Visual root) =>
        Descendants<TextBlock>(root).Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? t.Inlines?.Text).OfType<string>().ToList();

    private static Button FindButton(Visual root, string text) =>
        Descendants<Button>(root).First(b => b.IsEffectivelyVisible && Descendants<TextBlock>(b).Any(t => t.Text == text));

    private static void AssertPanelsDoNotOverflow(Visual root)
    {
        foreach (var panel in Descendants<Panel>(root).Where(p => p is LabeledRow or FlowPanel))
        {
            if (!panel.IsEffectivelyVisible) continue;
            foreach (var child in panel.Children.Where(c => c.IsVisible))
            {
                Assert.True(child.Bounds.X >= -1, $"{panel.GetType().Name} 的子元素左侧越界：{child.Bounds}");
                Assert.True(child.Bounds.Right <= panel.Bounds.Width + 1,
                    $"{panel.GetType().Name} 的子元素超出面板宽度：{child.Bounds} / {panel.Bounds.Width}");
            }
        }
    }
}
