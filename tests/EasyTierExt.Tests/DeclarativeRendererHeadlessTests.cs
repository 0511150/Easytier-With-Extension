using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 声明式渲染器无界面测试：用覆盖全部控件类型的 Schema 渲染、刷新，在 420 / 760 / 1100 宽度下检查响应式布局规则，
/// 并验证 event.uiAction 的回传语义与响应式面板（LabeledRow / UniformWrapPanel / FlowPanel / ResponsiveSplit）的算法。
/// </summary>
public sealed class DeclarativeRendererHeadlessTests
{
    private const string PluginId = "test.plugin";
    private const string MenuId = "main";
    private const string LongCellText = "这是一段很长很长的单元格内容，用来检查省略号与悬停提示";

    // 1×1 PNG
    private const string TinyPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static readonly int[] Widths = [1100, 760, 420];

    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static UiSelectOption O<T>(string label, T value) => new() { Label = label, Value = J(value) };

    // ---------------- 整页渲染 ----------------

    [AvaloniaFact]
    public void Render_AllControlTypes_AdaptsToEveryWidth()
    {
        var actions = new List<EventUiActionParams>();
        var window = CreateWindow(1100);
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = CreateRenderer(actions, viewport);
        var root = renderer.Render(PluginId, MenuId, BuildFullSchema(), null);
        Assert.IsType<ScrollViewer>(root);

        window.Content = root;
        window.Show();
        try
        {
            foreach (int width in Widths)
            {
                window.Width = width;
                Layout(window);
                Assert.InRange(root.Bounds.Width, width - 1, width + 1);

                AssertPanelsDoNotOverflow(root);

                var segRow = FindRow(root, "分段选择");
                var split = Descendants<ResponsiveSplit>(root).Single();
                var buttonGroup = (FlowPanel)FindRow(root, "按钮组").Children[1];
                var keyValue = Descendants<UniformWrapPanel>(root).Single(p => p.MinItemWidth == 200);
                var (scroller, table) = FindTable(root);
                const double minTableWidth = 5 * 96 + (2 * 64 + 6) + 20;

                if (width == 420)
                {
                    // 放不下时标签在上、控件占满整行
                    Assert.False(segRow.IsInline);
                    var label = segRow.Children[0];
                    var control = segRow.Children[1];
                    Assert.True(control.Bounds.Y >= label.Bounds.Bottom);
                    Assert.InRange(control.Bounds.Width, segRow.Bounds.Width - 0.5, segRow.Bounds.Width + 0.5);

                    // split 在 760 以下上下堆叠（左栏在上）
                    Assert.False(split.IsTwoColumns);
                    Assert.True(split.Children[1].Bounds.Y >= split.Children[0].Bounds.Bottom);

                    // 按钮组放不下时换行
                    Assert.True(buttonGroup.LineCount > 1);
                    Assert.Equal(1, keyValue.Columns);

                    // 表格总宽度不够：内容保持最小列宽，横向滚动
                    Assert.Equal(minTableWidth, table.Width);
                    Assert.True(scroller.Bounds.Width < minTableWidth);
                    Assert.True(scroller.Extent.Width > scroller.Viewport.Width);
                }
                else if (width == 760)
                {
                    Assert.True(segRow.IsInline);
                    // 卡片内边距之后可用宽度不足 760，分栏仍为上下堆叠
                    Assert.True(split.Bounds.Width < 760);
                    Assert.False(split.IsTwoColumns);
                }
                else
                {
                    Assert.True(segRow.IsInline);
                    var control = segRow.Children[1];
                    Assert.InRange(control.Bounds.Right, segRow.Bounds.Width - 0.5, segRow.Bounds.Width + 0.5);
                    Assert.True(split.IsTwoColumns);
                    Assert.Equal(split.Children[0].Bounds.Height, split.Children[1].Bounds.Height);
                    Assert.Equal(1, buttonGroup.LineCount);
                    Assert.Equal(4, keyValue.Columns);

                    // 宽度足够：表格铺满可见宽度
                    Assert.InRange(table.Width, scroller.Bounds.Width - 0.5, scroller.Bounds.Width + 0.5);
                    Assert.True(table.Width >= minTableWidth);
                }

                // 表头与各行列宽一致，操作列固定宽度
                var grids = Descendants<Grid>(table).Where(g => g.ColumnDefinitions.Count == 6).ToList();
                Assert.Equal(3, grids.Count);
                foreach (var g in grids)
                {
                    Assert.Equal(134, g.ColumnDefinitions[5].ActualWidth, 1);
                    Assert.Equal(grids[0].ColumnDefinitions[0].ActualWidth, g.ColumnDefinitions[0].ActualWidth, 1);
                }
            }

            // 单元格省略并悬停显示全文
            var (_, tableStack) = FindTable(root);
            var longCell = Descendants<TextBlock>(tableStack).Single(t => t.Text == LongCellText);
            Assert.Equal(TextTrimming.CharacterEllipsis, longCell.TextTrimming);
            Assert.Equal(LongCellText, ToolTip.GetTip(longCell));

            // when_key / when_equals：第二行不显示“踢出”
            Assert.Equal(3, Descendants<Button>(tableStack).Count());

            // 未识别的类型按 status 显示
            Assert.Contains(Texts(root), t => t == "未来控件的值");
            Assert.Empty(actions);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ApplyValues_UpdatesEveryControlWithoutRaisingEvents()
    {
        var actions = new List<EventUiActionParams>();
        var window = CreateWindow(1100);
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = CreateRenderer(actions, viewport);
        var root = renderer.Render(PluginId, MenuId, BuildFullSchema(), null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);

            var manyCards = Enumerable.Range(0, 60)
                .Select(i => new Dictionary<string, object?> { ["id"] = $"n{i}", ["title"] = $"卡片 {i}", ["accent"] = "#10B981", ["deletable"] = i % 2 == 0 })
                .ToList();

            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["tb_status"] = J("已连接 3 个节点"),
                ["sw"] = J(true),
                ["cb"] = J(true),
                ["sel"] = J("b"),
                ["seg"] = J("s3"),
                ["radio"] = J("r2"),
                ["chk"] = J(new[] { "c1", "c3" }),
                ["inp"] = J("新文本"),
                ["pwd"] = J("secret"),
                ["area"] = J("多行\n文本"),
                ["num"] = J(42),
                ["sld"] = J(55),
                ["src"] = J(new { active_tab = "fullscreen", selected_id = "s2", cards = new[] { new { id = "s2", title = "屏幕 2" } } }),
                ["btn"] = J(new { label = "已更新", disabled = true, danger = true }),
                ["bg"] = J(new { disabled = new[] { "b2" } }),
                ["lnk"] = J("新链接文字"),
                ["st"] = J("新状态"),
                ["txt"] = J("新说明"),
                ["al"] = J(new { title = "新标题", message = "新内容", severity = "error", visible = false }),
                ["bd"] = J(new { text = "离线", severity = "error" }),
                ["pg"] = J(new { value = -1, text = "加载中" }),
                ["kv"] = J(new[] { new { label = "名称", value = "节点 A" } }),
                ["stats"] = J(new[] { new { label = "延迟", value = "12 ms", sub = "平均", severity = "success" } }),
                ["img"] = J(TinyPng),
                ["tbl"] = J(new[] { new Dictionary<string, object?> { ["row_id"] = "x", ["name"] = "新行" } }),
                ["chart"] = J(ChartValue(3)),
                ["cards"] = J(new { cards = manyCards, legend = new[] { new { label = "新", color = "#10B981" } } }),
                ["screens"] = J(ScreenValue("pc|D2")),
                ["future_widget"] = J("新值"),
                ["missing_key"] = J(1)
            });
            Layout(window);

            // 刷新不回传事件
            Assert.Empty(actions);

            Assert.True(((ToggleSwitch)FindRow(root, "开关").Children[1]).IsChecked);
            Assert.True(Descendants<CheckBox>(root).Single(c => c.Content is TextBlock { Text: "复选框" }).IsChecked);
            Assert.Equal(1, ((ComboBox)FindRow(root, "下拉选择").Children[1]).SelectedIndex);
            Assert.Equal("新文本", ((TextBox)FindRow(root, "单行文本").Children[1]).Text);
            Assert.Equal("secret", ((TextBox)FindRow(root, "密码").Children[1]).Text);
            Assert.Equal(42m, ((NumericUpDown)FindRow(root, "数字").Children[1]).Value);
            Assert.Equal(55, Descendants<Slider>(FindRow(root, "滑块")).Single().Value);
            Assert.True(Descendants<RadioButton>(FindRow(root, "单选")).Single(r => (string?)r.Content == "选项二").IsChecked);
            var checklist = Descendants<CheckBox>(FindRow(root, "多选")).ToList();
            Assert.Equal(new[] { true, false, true, false }, checklist.Select(c => c.IsChecked == true));

            var updatedButton = FindButton(root, "已更新");
            Assert.False(updatedButton.IsEnabled);
            var groupButtons = Descendants<Button>(FindRow(root, "按钮组")).ToList();
            Assert.Equal(new[] { true, false, true, true, true, true }, groupButtons.Select(b => b.IsEnabled));

            Assert.Contains(Texts(root), t => t == "已连接 3 个节点");
            Assert.Contains(Texts(root), t => t == "新链接文字");
            Assert.Contains(Texts(root), t => t == "新状态");
            Assert.Contains(Texts(root), t => t == "新说明");
            Assert.Contains(Texts(root), t => t == "离线");
            Assert.Contains(Texts(root), t => t == "加载中");
            Assert.Contains(Texts(root), t => t == "节点 A");
            Assert.Contains(Texts(root), t => t == "新行");
            Assert.Contains(Texts(root), t => t == "新值");
            Assert.Contains(Texts(root), t => t == "屏幕 2");

            var progress = Descendants<ProgressBar>(root).Single();
            Assert.True(progress.IsIndeterminate);

            // 提示条 visible = false 时隐藏
            Assert.DoesNotContain(Descendants<TextBlock>(root), t => t.Inlines?.Text?.Contains("新内容") == true && t.IsEffectivelyVisible);

            // 卡片列表一次显示 50 张，其余“显示更多”
            Assert.Contains(Texts(root), t => t == "显示更多（还有 10 条）");
            FindButton(root, "显示更多（还有 10 条）").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert.Contains(Texts(root), t => t == "卡片 59");

            // 布局刷新后仍不越界
            foreach (int width in Widths)
            {
                window.Width = width;
                Layout(window);
                AssertPanelsDoNotOverflow(root);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task UserActions_RaiseUiActionsWithOriginalSemantics()
    {
        var actions = new List<EventUiActionParams>();
        var window = CreateWindow(1100);
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = CreateRenderer(actions, viewport);
        var root = renderer.Render(PluginId, MenuId, BuildFullSchema(), null);
        window.Content = root;
        window.Show();
        try
        {
            Layout(window);

            EventUiActionParams Last()
            {
                var a = actions[^1];
                Assert.Equal(MenuId, a.MenuId);
                return a;
            }

            Click(FindButton(root, "普通按钮"));
            Assert.Equal(("btn", "click"), (Last().Key, Last().Action));
            Assert.Null(Last().Value);

            Click(Descendants<Button>(FindRow(root, "按钮组")).ElementAt(1));
            Assert.Equal(("bg", "click", "\"b2\""), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            Click(Descendants<Button>(FindRow(root, "分段选择")).ElementAt(1));
            Assert.Equal(("seg", "change", "\"s2\""), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            ((ToggleSwitch)FindRow(root, "开关").Children[1]).IsChecked = true;
            Assert.Equal(("sw", "change", "true"), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            ((ComboBox)FindRow(root, "下拉选择").Children[1]).SelectedIndex = 2;
            Assert.Equal(("sel", "change", "\"c\""), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            var checkBoxes = Descendants<CheckBox>(FindRow(root, "多选")).ToList();
            checkBoxes[1].IsChecked = true;
            Click(checkBoxes[1]);
            Assert.Equal(("chk", "change", "[\"c2\"]"), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            var input = (TextBox)FindRow(root, "单行文本").Children[1];
            input.Text = "abc";
            input.RaiseEvent(new RoutedEventArgs(InputElement.LostFocusEvent));
            Assert.Equal(("inp", "change", "\"abc\""), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            ((NumericUpDown)FindRow(root, "数字").Children[1]).Value = 7;
            Assert.Equal(("num", "change", "7"), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            Descendants<RadioButton>(FindRow(root, "单选")).Single(r => (string?)r.Content == "选项三").IsChecked = true;
            Assert.Equal(("radio", "change", "\"r3\""), (Last().Key, Last().Action, Last().Value?.GetRawText()));

            var (_, table) = FindTable(root);
            Click(FindButton(table, "踢出"));
            Assert.Equal(("tbl", "kick", "r1"), (Last().Key, Last().Action, Last().RowId));

            Click(FindButton(root, "删除"));
            Assert.Equal(("cards", "delete", "c1"), (Last().Key, Last().Action, Last().RowId));

            Click(FindButton(root, "屏幕"));
            Assert.Equal(("src", "tab", "\"fullscreen\""), (Last().Key, Last().Action, Last().Value?.GetRawText()));
            Click(Descendants<Button>(root).First(b => ToolTip.GetTip(b) as string == "刷新"));
            Assert.Equal(("src", "refresh"), (Last().Key, Last().Action));

            Click(FindButton(root, "本地链接"));
            Assert.Equal(("lnk_local", "click"), (Last().Key, Last().Action));

            // 滑块拖动停止 250ms 后才回传
            int before = actions.Count;
            Descendants<Slider>(FindRow(root, "滑块")).Single().Value = 35;
            Assert.Equal(before, actions.Count);
            await Task.Delay(600);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(("sld", "change", "35"), (Last().Key, Last().Action, Last().Value?.GetRawText()));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PointerAndKeyboard_FollowOriginalCommitRules()
    {
        var actions = new List<EventUiActionParams>();
        var window = CreateWindow(760);
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = CreateRenderer(actions, viewport);
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "main",
                    Items =
                    [
                        new UiItem { Key = "num", Type = "number", Label = "数字", Min = 0, Max = 1000, Value = J(5) },
                        new UiItem
                        {
                            Key = "src",
                            Type = "source_picker",
                            Cards = [new UiSourceCard { Id = "w0", Title = "记事本" }, new UiSourceCard { Id = "w1", Title = "浏览器" }]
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

            // 数字框手动输入：输入过程中不回传，回车确认后回传一次
            var number = (NumericUpDown)FindRow(root, "数字").Children[1];
            var inner = Descendants<TextBox>(number).Single();
            inner.Focus();
            inner.SelectAll();
            window.KeyTextInput("123");
            Layout(window);
            Assert.Empty(actions);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Layout(window);
            var sent = Assert.Single(actions);
            Assert.Equal(("num", "change", "123"), (sent.Key, sent.Action, sent.Value?.GetRawText()));

            // 点击缩略图卡片回传 select
            var card = Descendants<Border>(root).First(b => ToolTip.GetTip(b) as string == "浏览器");
            var center = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Layout(window);
            Assert.Equal(("src", "select", "\"w1\""), (actions[^1].Key, actions[^1].Action, actions[^1].Value?.GetRawText()));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Render_ViewportSection_FillsRemainingHeight()
    {
        var window = CreateWindow(760);
        window.Height = 720;
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = CreateRenderer([], viewport);
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "toolbar",
                    Compact = true,
                    Items =
                    [
                        new UiItem { Key = "status", Type = "status", Value = J("等待连接") },
                        new UiItem { Key = "exit", Type = "button", Label = "断开并返回", Danger = true }
                    ]
                },
                new UiSection { Id = "view", Title = "远程画面", Items = [new UiItem { Key = "canvas", Type = "viewport" }] }
            ]
        };
        var root = renderer.Render(PluginId, MenuId, schema, null);
        var grid = Assert.IsType<Grid>(root);
        Assert.Equal(2, grid.RowDefinitions.Count);
        Assert.True(grid.RowDefinitions[1].Height.IsStar);

        window.Content = root;
        window.Show();
        try
        {
            foreach (int width in Widths)
            {
                window.Width = width;
                Layout(window);
                var slot = Descendants<Border>(root).First(b => b.MinHeight == 360);
                Assert.True(slot.Bounds.Height >= 360);
                Assert.True(slot.ClipToBounds);
                Assert.NotNull(slot.Child);
                Assert.InRange(slot.Child!.Bounds.Width, slot.Bounds.Width - 0.5, slot.Bounds.Width + 0.5);
                AssertPanelsDoNotOverflow(root);
            }
        }
        finally
        {
            window.Close();
        }
    }

    // ---------------- 响应式面板算法 ----------------

    [AvaloniaFact]
    public void LabeledRow_StacksWhenControlDoesNotFit()
    {
        var label = new Border { Width = 100, Height = 20 };
        var control = new Border { MinWidth = 300, Height = 30 };
        var row = new LabeledRow(label, control) { StretchControl = true };
        var changes = new List<bool>();
        row.InlineChanged += changes.Add;

        MeasureArrange(row, 1100);
        Assert.True(row.IsInline);
        Assert.Equal(800, control.Bounds.X, 1);
        Assert.Equal(36, row.Bounds.Height, 1);

        // 420 - 16 - 120 = 284 < 300：标签在上，控件占满整行
        MeasureArrange(row, 420);
        Assert.False(row.IsInline);
        Assert.Equal(0, control.Bounds.X);
        Assert.Equal(26, control.Bounds.Y, 1);
        Assert.Equal(420, control.Bounds.Width, 1);
        Assert.Equal(new[] { true, false }, changes);

        // 无限宽度：按自然宽度左右排列，尺寸有限
        row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.Equal(416, row.DesiredSize.Width, 1);

        var stacked = new LabeledRow(new Border { Width = 100, Height = 20 }, new Border { Width = 50, Height = 30 }) { AlwaysStacked = true };
        MeasureArrange(stacked, 1100);
        Assert.False(stacked.IsInline);

        // 可伸缩控件（状态文字）：至少 160px，房间足够时与标签同行
        var flexible = new LabeledRow(new Border { Width = 100, Height = 20 }, new Border { MinWidth = 600, Height = 30 }) { FlexibleMinWidth = 160 };
        MeasureArrange(flexible, 420);
        Assert.True(flexible.IsInline);
        MeasureArrange(flexible, 250);
        Assert.False(flexible.IsInline);

        // 没有标签时上下排列不留间距
        var noLabel = new LabeledRow(new StackPanel(), new Border { MinWidth = 300, Height = 30 }) { StretchControl = true };
        MeasureArrange(noLabel, 200);
        Assert.Equal(30, noLabel.Bounds.Height, 1);
    }

    [AvaloniaFact]
    public void UniformWrapPanel_ComputesBalancedColumns()
    {
        var panel = new UniformWrapPanel { MinItemWidth = 76, ColumnSpacing = 8, RowSpacing = 8 };
        for (int i = 0; i < 5; i++) panel.Children.Add(new Border { Height = 30 });

        MeasureArrange(panel, 420);
        Assert.Equal(5, panel.Columns);
        Assert.Equal(30, panel.Bounds.Height, 1);

        // 300px 放 3 列 → 两行，均分为 3 + 2
        MeasureArrange(panel, 300);
        Assert.Equal(3, panel.Columns);
        Assert.Equal(38, panel.Children[3].Bounds.Y, 1);
        Assert.Equal(68, panel.Bounds.Height, 1);

        // 4 + 1 的排法会被均分为 3 + 2
        MeasureArrange(panel, 4 * 76 + 3 * 8 + 10);
        Assert.Equal(3, panel.Columns);

        MeasureArrange(panel, 100);
        Assert.Equal(1, panel.Columns);

        panel.MaxColumns = 2;
        MeasureArrange(panel, 1100);
        Assert.Equal(2, panel.Columns);

        panel.MaxColumns = int.MaxValue;
        panel.Children[4].IsVisible = false;
        panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.Equal(4, panel.Columns);
        Assert.Equal(4 * 76 + 3 * 8, panel.DesiredSize.Width, 1);
    }

    [AvaloniaFact]
    public void FlowPanel_WrapsAndAlignsRight()
    {
        var panel = new FlowPanel { ColumnSpacing = 8, RowSpacing = 8, AlignRight = true };
        for (int i = 0; i < 4; i++) panel.Children.Add(new Border { Width = 100, Height = 30 });

        MeasureArrange(panel, 1100);
        Assert.Equal(1, panel.LineCount);
        Assert.Equal(1100 - 424, panel.Children[0].Bounds.X, 1);

        MeasureArrange(panel, 420);
        Assert.Equal(2, panel.LineCount);
        Assert.Equal(38, panel.Children[3].Bounds.Y, 1);
        Assert.Equal(320, panel.Children[3].Bounds.X, 1);

        // 单项超宽时截断到整行宽度
        var wide = new FlowPanel();
        wide.Children.Add(new FixedSizeControl(500, 20));
        MeasureArrange(wide, 200);
        Assert.True(wide.Children[0].Bounds.Width <= 200.5);

        panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.Equal(1, panel.LineCount);
        Assert.Equal(424, panel.DesiredSize.Width, 1);
    }

    [AvaloniaFact]
    public void ResponsiveSplit_StacksBelowBreakpoint()
    {
        var left = new Border { MinHeight = 50 };
        var right = new Border { MinHeight = 80 };
        var split = new ResponsiveSplit(left, right);

        MeasureArrange(split, 759);
        Assert.False(split.IsTwoColumns);
        Assert.Equal(70, right.Bounds.Y, 1);
        Assert.Equal(150, split.Bounds.Height, 1);

        MeasureArrange(split, 760);
        Assert.True(split.IsTwoColumns);
        Assert.Equal(740 * 1.45 / 2.45, left.Bounds.Width, 1);
        Assert.Equal(left.Bounds.Width + 20, right.Bounds.X, 1);
        Assert.Equal(80, left.Bounds.Height, 1);

        MeasureArrange(split, 420);
        Assert.False(split.IsTwoColumns);

        split.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(split.IsTwoColumns);
        Assert.Equal(760, split.DesiredSize.Width, 1);
    }

    // ---------------- Schema ----------------

    private static object ChartValue(int points) => new
    {
        subtitle = "对端 A（10.126.126.2） · 延迟 12.3 ms",
        x_max = 15,
        x_unit = "s",
        y_format = "bps",
        series = new object[]
        {
            new { name = "上传", icon = "↑", color = "#3B82F6", mark = 95000000, legend = "95.0 Mbps", points = Enumerable.Range(1, points).Select(i => new double[] { i * 0.5, i * 1_000_000 }).ToArray() },
            new { name = "下载", icon = "↓", color = "#9CA3AF", points = Array.Empty<double[]>() }
        },
        stats = new[]
        {
            new { label = "已发送", value = "77 MB", weight = 1 },
            new { label = "已接收", value = "49 MB", weight = 1 },
            new { label = "后 5 秒均值", value = "↑ 39 Mbps  ↓ 61 Mbps", weight = 2 }
        }
    };

    private static object ScreenValue(string selected) => new
    {
        selected,
        screens = new object[]
        {
            new { id = "pc|D1", group = "pc", x = 0, y = 0, w = 2560, h = 1440, number = "1", title = "主电脑", subtitle = "本机 · 2560 × 1440", tone = "self", active = true },
            new { id = "pc|D2", group = "pc", x = 2560, y = -240, w = 1080, h = 1920, number = "2", title = "主电脑", subtitle = "1080 × 1920", tone = "self", active = false },
            new { id = "nb|D1", group = "nb", x = -1920, y = 360, w = 1920, h = 1080, number = "3", title = "笔记本", subtitle = "1920 × 1080", tone = "peer", active = false }
        }
    };

    private static UiPageSchema BuildFullSchema() => new()
    {
        Sections =
        [
            new UiSection
            {
                Id = "toolbar",
                Title = "工具栏",
                Compact = true,
                Items =
                [
                    new UiItem { Key = "tb_status", Type = "status", Value = J("等待连接") },
                    new UiItem { Key = "tb_start", Type = "button", Label = "开始" },
                    new UiItem { Key = "tb_stop", Type = "button", Label = "断开并返回", Danger = true },
                    new UiItem { Key = "tb_disabled", Type = "button", Label = "对方未开启被控", Disabled = true }
                ]
            },
            new UiSection
            {
                Id = "split",
                Title = "左右分栏",
                Layout = "split",
                Items =
                [
                    new UiItem { Key = "split_name", Type = "input", Label = "名称", Column = "left", Placeholder = "输入名称" },
                    new UiItem { Key = "split_note", Type = "textarea", Label = "备注", Column = "left" },
                    new UiItem { Key = "split_mode", Type = "select", Label = "模式", Column = "right", Value = J("a"), Options = [O("模式 A", "a"), O("模式 B", "b")] },
                    new UiItem { Key = "split_port", Type = "number", Label = "端口", Column = "right", Min = 1, Max = 65535, Value = J(11010) },
                    new UiItem { Key = "split_go", Type = "button", Label = "开始", Primary = true }
                ]
            },
            new UiSection
            {
                Id = "inputs",
                Title = "输入类",
                Items =
                [
                    new UiItem { Key = "sw", Type = "switch", Label = "开关", Subtitle = "说明文字", Value = J(false) },
                    new UiItem { Key = "cb", Type = "checkbox", Label = "复选框", Subtitle = "复选框说明", Value = J(false) },
                    new UiItem { Key = "sel", Type = "select", Label = "下拉选择", Value = J("a"), Options = [O("选项 A", "a"), O("选项 B", "b"), O("选项 C", "c")] },
                    new UiItem { Key = "seg", Type = "segmented", Label = "分段选择", Value = J("s1"), Options = [O("一", "s1"), O("二", "s2"), O("三", "s3"), O("四", "s4"), O("五", "s5")] },
                    new UiItem { Key = "radio", Type = "radio", Label = "单选", Value = J("r1"), Options = [O("选项一", "r1"), O("选项二", "r2"), O("选项三", "r3")] },
                    new UiItem { Key = "chk", Type = "checklist", Label = "多选", Value = J(Array.Empty<string>()), Options = [O("甲", "c1"), O("乙", "c2"), O("丙", "c3"), O("丁", "c4")] },
                    new UiItem { Key = "inp", Type = "input", Label = "单行文本", Placeholder = "请输入" },
                    new UiItem { Key = "pwd", Type = "password", Label = "密码" },
                    new UiItem { Key = "area", Type = "textarea", Label = "多行文本", Placeholder = "多行内容" },
                    new UiItem { Key = "num", Type = "number", Label = "数字", Min = 0, Max = 100, Step = 1, Value = J(5) },
                    new UiItem { Key = "sld", Type = "slider", Label = "滑块", Min = 0, Max = 100, Step = 5, Unit = "%", Value = J(20) },
                    new UiItem
                    {
                        Key = "src",
                        Type = "source_picker",
                        ActiveTab = "window",
                        Value = J("w1"),
                        Cards =
                        [
                            new UiSourceCard { Id = "w0", Title = "记事本", Subtitle = "进程: notepad.exe", ThumbnailBase64 = TinyPng },
                            new UiSourceCard { Id = "w1", Title = "浏览器" },
                            new UiSourceCard { Id = "w2", Title = "一个标题非常非常长的窗口名称用于检查省略" }
                        ]
                    }
                ]
            },
            new UiSection
            {
                Id = "buttons",
                Title = "按钮类",
                Items =
                [
                    new UiItem { Key = "btn", Type = "button", Label = "普通按钮" },
                    new UiItem { Key = "btn_danger", Type = "button", Label = "危险按钮", Danger = true },
                    new UiItem { Key = "bg", Type = "button_group", Label = "按钮组", Options = [O("第一个按钮", "b1"), O("第二个按钮", "b2"), O("第三个按钮", "b3"), O("第四个按钮", "b4"), O("第五个按钮", "b5"), O("第六个按钮", "b6")] },
                    new UiItem { Key = "lnk", Type = "link", Label = "链接", Url = "https://example.com/docs", Value = J("查看文档") },
                    new UiItem { Key = "lnk_local", Type = "link", Label = "无地址链接", Value = J("本地链接") },
                    new UiItem { Key = "primary", Type = "button", Label = "主操作", Primary = true }
                ]
            },
            new UiSection
            {
                Id = "display",
                Title = "展示类",
                Items =
                [
                    new UiItem { Key = "st", Type = "status", Label = "状态", Value = J("这是一段比较长的状态文字，在窄窗口下会自动换行而不是被裁切") },
                    new UiItem { Key = "txt", Type = "text", Label = "说明", Value = J("大段说明文字，可以选中复制。") },
                    new UiItem { Key = "al", Type = "alert", Label = "注意", Severity = "warning", Value = J("提示条内容") },
                    new UiItem { Key = "bd", Type = "badge", Label = "徽标", Severity = "success", Value = J("在线") },
                    new UiItem { Key = "pg", Type = "progress", Label = "进度", Value = J(30) },
                    new UiItem
                    {
                        Key = "kv",
                        Type = "key_value",
                        Label = "键值",
                        Value = J(new[] { new { label = "IP", value = "10.0.0.1" }, new { label = "延迟", value = "12 ms" }, new { label = "协议", value = "udp" }, new { label = "版本", value = "2.6.4" } })
                    },
                    new UiItem
                    {
                        Key = "stats",
                        Type = "stats",
                        Value = J(Enumerable.Range(1, 6).Select(i => new { label = $"指标 {i}", value = $"{i * 10}", sub = "单位", severity = i == 1 ? "error" : null }).ToArray())
                    },
                    new UiItem { Key = "img", Type = "image", Label = "图片", Value = J(TinyPng), Max = 120 },
                    new UiItem { Key = "div", Type = "divider" },
                    new UiItem
                    {
                        Key = "tbl",
                        Type = "table",
                        Subtitle = "在线节点",
                        Columns = [new UiTableColumn { Key = "name", Label = "名称" }, new UiTableColumn { Key = "ip", Label = "IP" }, new UiTableColumn { Key = "latency", Label = "延迟" }, new UiTableColumn { Key = "proto", Label = "协议" }, new UiTableColumn { Key = "note", Label = "备注" }],
                        RowActions =
                        [
                            new UiRowAction { Id = "connect", Label = "连接" },
                            new UiRowAction { Id = "kick", Label = "踢出", WhenKey = "kickable", WhenEquals = J(true) }
                        ],
                        Value = J(new[]
                        {
                            new Dictionary<string, object?> { ["row_id"] = "r1", ["name"] = "节点一", ["ip"] = "10.0.0.2", ["latency"] = 12.5, ["proto"] = "udp", ["note"] = LongCellText, ["kickable"] = true },
                            new Dictionary<string, object?> { ["row_id"] = "r2", ["name"] = "节点二", ["ip"] = "10.0.0.3", ["latency"] = 30, ["proto"] = "tcp", ["kickable"] = false }
                        })
                    },
                    new UiItem { Key = "chart", Type = "chart", Label = "图表", Value = J(ChartValue(10)) },
                    new UiItem
                    {
                        Key = "cards",
                        Type = "card_list",
                        Label = "卡片列表",
                        RowActions = [new UiRowAction { Id = "delete", Label = "删除", WhenKey = "deletable", WhenEquals = J(true) }],
                        Value = J(new
                        {
                            legend = new[] { new { label = "1 分钟内", color = "#10B981" }, new { label = "更早", color = "#6B7280" } },
                            cards = new object[]
                            {
                                new { id = "c1", accent = "#10B981", title = "文本 · 42 字", tag = "重连合并", subtitle = "来自 laptop · 14:03:22", text = "卡片正文，可选中复制", deletable = true },
                                new { id = "c2", accent = "#FF6B7280", title = "图片", image_base64 = TinyPng, deletable = false }
                            }
                        })
                    },
                    new UiItem { Key = "screens", Type = "screen_layout", Label = "屏幕排列", Value = J(ScreenValue("pc|D1")) },
                    new UiItem { Key = "future_widget", Type = "future_widget", Label = "未来控件", Value = J("未来控件的值") }
                ]
            }
        ]
    };

    // ---------------- 工具方法 ----------------

    private static DeclarativePluginRenderer CreateRenderer(List<EventUiActionParams> actions, ViewportHostController viewport) =>
        new((pluginId, _, action) =>
        {
            Assert.Equal(PluginId, pluginId);
            actions.Add(action);
            return Task.CompletedTask;
        }, viewport);

    private static Window CreateWindow(double width) => new() { Width = width, Height = 900 };

    private static void Layout(Window window)
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    private static void MeasureArrange(Control control, double width)
    {
        control.Measure(new Size(width, double.PositiveInfinity));
        control.Arrange(new Rect(0, 0, width, control.DesiredSize.Height));
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static IEnumerable<T> Descendants<T>(Visual root) => root.GetVisualDescendants().OfType<T>();

    private static IEnumerable<string> Texts(Visual root) =>
        Descendants<TextBlock>(root).Select(t => t.Text ?? t.Inlines?.Text).OfType<string>();

    private static LabeledRow FindRow(Visual root, string label) =>
        Descendants<LabeledRow>(root).First(r =>
            r.Children[0].GetVisualDescendants().Prepend(r.Children[0]).OfType<TextBlock>().Any(t => t.Text == label));

    private static Button FindButton(Visual root, string text) =>
        Descendants<Button>(root).First(b => b.Content switch
        {
            string s => s == text,
            TextBlock tb => tb.Text == text,
            Panel p => p.Children.OfType<TextBlock>().Any(tb => tb.Text == text),
            _ => false
        });

    private static (ScrollViewer Scroller, StackPanel Table) FindTable(Visual root)
    {
        // 表格的横向滚动区：内容是设置了固定宽度的 StackPanel
        var scroller = Descendants<ScrollViewer>(root).Single(s => s.Content is StackPanel { Width: var w } && !double.IsNaN(w));
        return (scroller, (StackPanel)scroller.Content!);
    }

    /// <summary>响应式面板的子元素都必须落在面板宽度之内（允许 1px 布局取整误差；表格横向滚动区不使用这些面板）。</summary>
    private static void AssertPanelsDoNotOverflow(Visual root)
    {
        foreach (var panel in Descendants<Panel>(root).Where(p => p is LabeledRow or UniformWrapPanel or FlowPanel or ResponsiveSplit))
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

    /// <summary>不论可用空间多大都报告固定期望尺寸的控件，用于检查超宽子项的截断。</summary>
    private sealed class FixedSizeControl(double width, double height) : Control
    {
        protected override Size MeasureOverride(Size availableSize) => new(width, height);
    }

    [Fact]
    public void ButtonFill_StyleAndDangerPrecedence()
    {
        // danger: true 始终红色（旧插件只设 danger）
        Assert.Equal(Color.FromArgb(255, 220, 38, 38), DeclarativePluginRenderer.ButtonFill(true, UiItemStyles.Success, false));
        Assert.Equal(DeclarativePluginRenderer.SuccessButtonColor, DeclarativePluginRenderer.ButtonFill(false, UiItemStyles.Success, false));
        Assert.Equal(Color.FromArgb(255, 220, 38, 38), DeclarativePluginRenderer.ButtonFill(false, UiItemStyles.Danger, false));
        Assert.Equal(Color.FromArgb(255, 59, 130, 246), DeclarativePluginRenderer.ButtonFill(false, UiItemStyles.Accent, false));
        Assert.Equal(Color.FromArgb(255, 59, 130, 246), DeclarativePluginRenderer.ButtonFill(false, null, true));
        Assert.Equal(Color.FromArgb(255, 59, 130, 246), DeclarativePluginRenderer.ButtonFill(false, "unknown", true));
        Assert.Null(DeclarativePluginRenderer.ButtonFill(false, null, false));
        Assert.Null(DeclarativePluginRenderer.ButtonFill(false, "unknown", false));
    }
}