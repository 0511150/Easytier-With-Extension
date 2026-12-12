using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using Xunit;
using Path = Avalonia.Controls.Shapes.Path;

namespace EasyTierExt.Tests;

/// <summary>
/// chart（TrafficChartView）、screen_layout（ScreenLayoutView）与控件预览窗口的无界面测试，
/// 以及屏幕排列纯计算（适配缩放、坐标换算、吸附、推开、贴边）的单元测试。
/// </summary>
public sealed class ChartAndLayoutHeadlessTests
{
    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);

    // ======================= chart =======================

    [AvaloniaFact]
    public void Chart_SampleData_MeasuresAndArrangesWithoutWindow()
    {
        var chart = new TrafficChartView(new UiItem { Key = "cht", Type = "chart", Label = "速率曲线" }, UiGalleryWindow.SampleChart());
        foreach (double width in new[] { 1000.0, 640, 420, 260 })
        {
            MeasureArrange(chart.Root, width);
            Assert.True(chart.Root.DesiredSize.Height >= 210, "绘图区固定 210 高");
            Assert.InRange(chart.Plot.Bounds.Width, width - 0.5, width + 0.5);
            // 5 条网格线 + 2 条均值线 + 2 个系列各一条填充、一条折线
            Assert.Equal(7, chart.Plot.Children.OfType<Line>().Count());
            Assert.Equal(4, chart.Plot.Children.OfType<Path>().Count());
        }

        // 刷新后再次布局不抛异常
        chart.Update(UiGalleryWindow.SampleChart());
        MeasureArrange(chart.Root, 700);
        Assert.Equal(4, chart.Plot.Children.OfType<Path>().Count());
    }

    [AvaloniaFact]
    public void Chart_MalformedValues_DoNotThrow()
    {
        var chart = new TrafficChartView(new UiItem { Key = "cht", Type = "chart", Label = "图表", Subtitle = "缺省副标题" }, null);
        MeasureArrange(chart.Root, 600);
        Assert.Equal("缺省副标题", chart.Subtitle.Text);
        Assert.False(chart.Stats.IsVisible);

        var values = new[]
        {
            J(42),
            J("文本"),
            J(Array.Empty<int>()),
            J(new { series = "x", stats = 5, x_max = "15" }),
            J(new { series = new object[] { 1, "a", new { points = new object[] { "坏点", new[] { 1.0 }, new object[] { "1", 2 }, new[] { 2.0, -5 } } } } }),
            J(new { x_max = 0, series = new[] { new { name = "单点", points = new[] { new[] { 0.0, 0 } } } }, stats = new object[] { 1, new { label = "空" } } }),
            J(new { series = new[] { new { name = "全零", points = new[] { new[] { 0.0, 0 }, new[] { 0.0, 0 } } } } })
        };
        foreach (var value in values)
        {
            chart.Update(value);
            MeasureArrange(chart.Root, 600);
            MeasureArrange(chart.Root, 300);
        }
        Assert.Equal("缺省副标题", chart.Subtitle.Text);
    }

    [AvaloniaFact]
    public void Chart_InWindow_DrawsLegendAxisAndWeightedStats()
    {
        var chart = new TrafficChartView(new UiItem { Key = "cht", Type = "chart", Label = "速率" }, J(SampleValue()));
        var window = new Window { Width = 900, Height = 600, Content = chart.Root };
        window.Show();
        try
        {
            Layout(window);
            Assert.Equal("对端 A（10.126.126.2）", chart.Subtitle.Text);

            // 图例：指定 legend 时照抄；省略时显示最后一个点（按 UiNumberFormat）；无数据显示 -
            var legend = Texts(chart.Legend).ToList();
            Assert.Contains("↑", legend);
            Assert.Contains("上传", legend);
            Assert.Contains("95.0 Mbps", legend);
            Assert.Contains("1.0 Mbps", legend);
            Assert.Contains("-", legend);

            // 5 条网格线 + 1 条均值线；两个有数据的系列各一条填充、一条折线
            Assert.Equal(6, chart.Plot.Children.OfType<Line>().Count());
            var paths = chart.Plot.Children.OfType<Path>().ToList();
            Assert.Equal(4, paths.Count);
            Assert.Equal(Color.FromRgb(59, 130, 246), Assert.IsType<SolidColorBrush>(paths[1].Stroke).Color);
            // 未指定颜色时使用调色板第 2 色
            Assert.Equal(Color.FromRgb(156, 163, 175), Assert.IsType<SolidColorBrush>(paths[3].Stroke).Color);

            // 横轴：x_max = 5 → 步长 1
            Assert.Equal(new[] { "0s", "1s", "2s", "3s", "4s", "5s" }, Texts(chart.Axis));
            foreach (var label in chart.Axis.Children)
            {
                Assert.InRange(label.Bounds.X, -0.5, chart.Axis.Bounds.Width - label.Bounds.Width + 0.5);
            }

            // 统计栏：单行，按 weight 1:1:2 分配宽度
            var cells = chart.Stats.Children.Cast<Control>().ToList();
            Assert.Equal(3, cells.Count);
            Assert.All(cells, c => Assert.Equal(cells[0].Bounds.Y, c.Bounds.Y));
            double total = chart.Stats.Bounds.Width;
            Assert.InRange(cells[0].Bounds.Width, total / 4 - 1, total / 4 + 1);
            Assert.InRange(cells[1].Bounds.Width, total / 4 - 1, total / 4 + 1);
            Assert.InRange(cells[2].Bounds.Width, total / 2 - 1, total / 2 + 1);

            // 刷新数据后图例与统计重建
            chart.Update(J(new { series = new[] { new { name = "仅一项", points = new[] { new[] { 1.0, 2048 } } } }, y_format = "Bps" }));
            Layout(window);
            Assert.Contains("2.0 KB/s", Texts(chart.Legend));
            Assert.False(chart.Stats.IsVisible);
            Assert.Empty(chart.Stats.Children);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Chart_StatsValues_ShrinkUniformlyWhenColumnTooNarrow()
    {
        const string longValue = "↑ 39 Mbps  ↓ 61 Mbps · ↑ 39 Mbps  ↓ 61 Mbps · ↑ 39 Mbps  ↓ 61 Mbps";
        var value = J(new
        {
            series = Array.Empty<object>(),
            stats = new object[]
            {
                new { label = "已发送", value = "77 MB" },
                new { label = "后 5 秒均值", value = longValue, weight = 2 }
            }
        });
        var chart = new TrafficChartView(new UiItem { Key = "cht", Type = "chart", Label = "速率" }, value);
        var window = new Window { Width = 320, Height = 600, Content = chart.Root };
        window.Show();
        try
        {
            Layout(window);
            var cells = chart.Stats.Children.OfType<Border>().ToList();
            Assert.Equal(2, cells.Count);
            Assert.Equal(cells[0].Bounds.Y, cells[1].Bounds.Y);

            var box = Descendants<Viewbox>(cells[1]).Single();
            var text = Assert.IsType<TextBlock>(box.Child);
            Assert.Equal(longValue, text.Text);
            Assert.Equal(TextWrapping.NoWrap, text.TextWrapping);

            double available = cells[1].Bounds.Width - cells[1].Padding.Left - cells[1].Padding.Right - cells[1].BorderThickness.Left;
            double natural = text.DesiredSize.Width;
            Assert.True(natural > available, $"测试数据应超出栏宽：{natural} / {available}");
            // 等比缩小到栏宽以内（宽高同比例；允许 1 像素布局取整误差）
            Assert.True(box.Bounds.Width <= available + 1.5, $"数值超出栏宽：{box.Bounds.Width} / {available}");
            double ratioW = box.Bounds.Width / natural;
            double ratioH = box.Bounds.Height / text.DesiredSize.Height;
            Assert.InRange(ratioW, 0.01, 0.999);
            Assert.InRange(ratioH, ratioW - 0.02, ratioW + 0.02);

            // 栏宽足够时不放大
            window.Width = 1600;
            Layout(window);
            Assert.InRange(box.Bounds.Width, text.DesiredSize.Width - 0.5, text.DesiredSize.Width + 0.5);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Chart_Hover_ShowsTooltipWithUiNumberFormat()
    {
        var chart = new TrafficChartView(new UiItem { Key = "cht", Type = "chart", Label = "速率" }, J(SampleValue()));
        var window = new Window { Width = 800, Height = 600, Content = chart.Root };
        window.Show();
        try
        {
            Layout(window);
            Assert.False(chart.Tooltip.IsVisible);

            // 指向 x = 1.5s：上传 3,456,000 bps → 3.5 Mbps；下载 300,000 bps → 300 Kbps
            double w = chart.Plot.Bounds.Width;
            var point = chart.Plot.TranslatePoint(new Point(1.5 / 5 * w, 100), window)!.Value;
            window.MouseMove(point);
            Layout(window);

            Assert.True(chart.Tooltip.IsVisible);
            var tips = Texts(chart.Tooltip).ToList();
            Assert.Equal("1.5s", tips[0]);
            Assert.Equal(new[] { "1.5s", "上传", "3.5 Mbps", "下载", "300 Kbps" }, tips);
            // 竖线 + 每个系列一个圆点
            Assert.Single(chart.Overlay.Children.OfType<Line>());
            Assert.Equal(2, chart.Overlay.Children.OfType<Ellipse>().Count());
            // 提示框完整显示在绘图区内
            Assert.True(Canvas.GetLeft(chart.Tooltip) >= 0);
            Assert.True(Canvas.GetLeft(chart.Tooltip) + chart.Tooltip.DesiredSize.Width <= w + 0.5);

            // 数据实时刷新时保持悬停提示
            chart.Update(J(SampleValue(scale: 3)));
            Layout(window);
            Assert.True(chart.Tooltip.IsVisible);
            Assert.Contains("10 Mbps", Texts(chart.Tooltip));

            // 靠近右边缘时提示框翻到竖线左侧
            point = chart.Plot.TranslatePoint(new Point(w - 1, 100), window)!.Value;
            window.MouseMove(point);
            Layout(window);
            Assert.Equal("5.0s", Texts(chart.Tooltip).First());
            Assert.True(Canvas.GetLeft(chart.Tooltip) + chart.Tooltip.DesiredSize.Width <= w - 13);

            // 移出绘图区后隐藏
            var plotHost = (Grid)chart.Plot.Parent!;
            Assert.True(plotHost.IsPointerOver);
            window.MouseMove(new Point(5, 590));
            Layout(window);
            Assert.False(plotHost.IsPointerOver);
            Assert.False(chart.Tooltip.IsVisible);
            Assert.Empty(chart.Overlay.Children);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>x 为 0.5 ~ 5 秒的 10 个点；上传 y = i × 1,152,000，下载 y = i × 100,000。</summary>
    private static object SampleValue(int scale = 1) => new
    {
        subtitle = "对端 A（10.126.126.2）",
        x_max = 5,
        x_unit = "s",
        y_format = "bps",
        series = new object[]
        {
            new { name = "上传", icon = "↑", color = "#3B82F6", mark = 5_000_000, legend = "95.0 Mbps", points = Enumerable.Range(1, 10).Select(i => new double[] { i * 0.5, i * 1_152_000 * scale }).ToArray() },
            new { name = "下载", icon = "↓", points = Enumerable.Range(1, 10).Select(i => new double[] { i * 0.5, i * 100_000 }).ToArray() },
            new { name = "丢包", points = Array.Empty<double[]>() }
        },
        stats = new[]
        {
            new { label = "已发送", value = "77 MB", weight = 1 },
            new { label = "已接收", value = "49 MB", weight = 1 },
            new { label = "后 5 秒均值", value = "↑ 39 Mbps  ↓ 61 Mbps", weight = 2 }
        }
    };

    // ======================= screen_layout：纯计算 =======================

    private static ScreenLayoutBox B(double x, double y, double w, double h) => new(x, y, w, h);

    [Fact]
    public void LayoutMath_Fit_ScalesUniformlyAndCenters()
    {
        var boxes = new[] { B(-1920, 360, 1920, 1080), B(0, 0, 2560, 1440), B(2560, -240, 1080, 1920) };
        var t = ScreenLayoutMath.Fit(boxes, 800, 336)!.Value;

        double bw = 3640 + 1920, bh = 1680 + 240;
        double expected = Math.Min((800 - 48) * 0.86 / bw, (336 - 48) * 0.86 / bh);
        Assert.Equal(expected, t.Scale, 9);

        // 内容外接矩形在画布内居中
        var topLeft = t.ToCanvas(-1920, -240);
        var bottomRight = t.ToCanvas(3640, 1680);
        Assert.Equal(topLeft.X, 800 - bottomRight.X, 6);
        Assert.Equal(topLeft.Y, 336 - bottomRight.Y, 6);
        Assert.True(topLeft.X >= 24 && topLeft.Y >= 24);

        // 退化情况：保持原变换
        Assert.Null(ScreenLayoutMath.Fit([], 800, 336));
        Assert.Null(ScreenLayoutMath.Fit(boxes, 0, 336));
        Assert.Null(ScreenLayoutMath.Fit(boxes, 800, -1));

        // 极窄画布按最小可用尺寸 40 计算，不会出现负比例
        var tiny = ScreenLayoutMath.Fit([B(0, 0, 100, 100)], 10, 10)!.Value;
        Assert.Equal(40 * 0.86 / 100, tiny.Scale, 9);
    }

    [Fact]
    public void LayoutMath_Transform_ConvertsBetweenLayoutAndCanvas()
    {
        var t = new ScreenLayoutTransform(0.125, 40, -12);
        var p = t.ToCanvas(800, 400);
        Assert.Equal(new Point(140, 38), p);
        Assert.Equal((800.0, 400.0), t.ToLayout(p));
        Assert.Equal((80.0, -24.0), t.ToLayoutDelta(10, -3));
    }

    [Fact]
    public void LayoutMath_Constrain_SnapsToNearbyEdgesAndAlignment()
    {
        var mine = new[] { B(0, 0, 100, 100) };

        // 右边缘距离 5（阈值 10 像素 / 比例 1）→ 贴上
        Assert.Equal((5.0, 0.0), ScreenLayoutMath.Constrain(mine, [B(105, 20, 100, 100)], 0, 0, 1));
        // 并排时顶边也吸附对齐
        Assert.Equal((5.0, 4.0), ScreenLayoutMath.Constrain(mine, [B(105, 4, 100, 100)], 0, 0, 1));
        // 上下堆叠：底边贴上、左边缘对齐
        Assert.Equal((-3.0, 6.0), ScreenLayoutMath.Constrain(mine, [B(-3, 106, 100, 100)], 0, 0, 1));
        // 超出阈值不吸附
        Assert.Equal((0.0, 0.0), ScreenLayoutMath.Constrain(mine, [B(130, 50, 100, 100)], 0, 0, 1));
        // 阈值按画布像素计算：比例 0.1 时 10 像素 = 100 布局单位
        Assert.Equal((80.0, 0.0), ScreenLayoutMath.Constrain(mine, [B(180, 0, 100, 100)], 0, 0, 0.1));
        // 已有位移时以移动后的位置计算
        Assert.Equal((105.0, 0.0), ScreenLayoutMath.Constrain(mine, [B(205, 50, 100, 100)], 98, 0, 1));
        // 没有其他矩形时原样返回
        Assert.Equal((12.5, -7.0), ScreenLayoutMath.Constrain(mine, [], 12.5, -7, 1));
    }

    [Fact]
    public void LayoutMath_Constrain_PushesOutOfOverlapAlongShallowestAxis()
    {
        var mine = new[] { B(0, 0, 100, 100) };
        var others = new[] { B(50, 0, 100, 100) };

        var (dx, dy) = ScreenLayoutMath.Constrain(mine, others, 0, 0, 1);
        Assert.Equal((-50.0, 0.0), (dx, dy));
        Assert.False(ScreenLayoutMath.Overlaps(mine, others, dx, dy));
        Assert.True(ScreenLayoutMath.Touching(mine, others, dx, dy));

        // 纵向穿透更浅时沿纵向推开
        (dx, dy) = ScreenLayoutMath.Constrain(mine, [B(0, 70, 100, 100)], 0, 0, 1);
        Assert.Equal((0.0, -30.0), (dx, dy));

        // 组内多个矩形一起参与判断
        var group = new[] { B(0, 0, 100, 100), B(100, 0, 100, 100) };
        (dx, dy) = ScreenLayoutMath.Constrain(group, [B(180, 40, 100, 100)], 0, 0, 0.5);
        Assert.False(ScreenLayoutMath.Overlaps(group, [B(180, 40, 100, 100)], dx, dy));
    }

    [Fact]
    public void LayoutMath_OverlapsAndTouching_UseHalfUnitTolerance()
    {
        var mine = new[] { B(0, 0, 100, 100) };
        Assert.False(ScreenLayoutMath.Overlaps(mine, [B(100, 0, 100, 100)], 0, 0));
        Assert.False(ScreenLayoutMath.Overlaps(mine, [B(99.6, 0, 100, 100)], 0, 0));
        Assert.True(ScreenLayoutMath.Overlaps(mine, [B(99, 0, 100, 100)], 0, 0));
        Assert.True(ScreenLayoutMath.Overlaps(mine, [B(200, 0, 100, 100)], 150, 0));

        Assert.True(ScreenLayoutMath.Touching(mine, [B(100, 50, 100, 100)], 0, 0));
        Assert.True(ScreenLayoutMath.Touching(mine, [B(100.9, 50, 100, 100)], 0, 0));
        Assert.False(ScreenLayoutMath.Touching(mine, [B(102, 50, 100, 100)], 0, 0));
        // 只有角点相接不算相邻
        Assert.False(ScreenLayoutMath.Touching(mine, [B(100, 100, 100, 100)], 0, 0));
        Assert.True(ScreenLayoutMath.Touching(mine, [B(20, 100, 100, 100)], 0, 0));
    }

    [Fact]
    public void LayoutMath_Attach_SnapsDetachedGroupToClosestFreeEdge()
    {
        var mine = new[] { B(0, 0, 100, 100) };

        // 与 b 的左边最近：右移 200 贴上
        Assert.Equal((200.0, 0.0), ScreenLayoutMath.Attach(mine, [B(300, 0, 100, 100)], 0, 0));
        // 错开过多时同时调整到至少重叠较短边的 30%：放到 b 上方（230, 300）比放到左侧（200, 330）更近
        Assert.Equal((230.0, 300.0), ScreenLayoutMath.Attach(mine, [B(300, 400, 100, 100)], 0, 0));
        // 已经相接时不动
        Assert.Equal((0.0, 0.0), ScreenLayoutMath.Attach(mine, [B(100, 20, 100, 100)], 0, 0));
        // 没有其他组时不动
        Assert.Equal((7.0, 9.0), ScreenLayoutMath.Attach(mine, [], 7, 9));

        // 会与其他矩形重叠的候选位置被跳过：B1 左侧被 B2 占着，贴到 B2 左侧
        var others = new[] { B(300, 0, 100, 100), B(200, 0, 100, 100) };
        var (dx, dy) = ScreenLayoutMath.Attach(mine, others, -100, 0);
        Assert.Equal((100.0, 0.0), (dx, dy));
        Assert.False(ScreenLayoutMath.Overlaps(mine, others, dx, dy));
        Assert.True(ScreenLayoutMath.Touching(mine, others, dx, dy));
    }

    [Fact]
    public void LayoutMath_AlignInto_RequiresThirtyPercentOverlap()
    {
        Assert.Equal(0, ScreenLayoutMath.AlignInto(0, 100, 0, 100));
        Assert.Equal(0, ScreenLayoutMath.AlignInto(-70, 100, 0, 100));
        Assert.Equal(10, ScreenLayoutMath.AlignInto(-80, 100, 0, 100));
        Assert.Equal(-10, ScreenLayoutMath.AlignInto(80, 100, 0, 100));
        // 以较短者为准：50 的 30% = 15
        Assert.Equal(100 - 15 - 500.0, ScreenLayoutMath.AlignInto(500, 50, 0, 100), 9);
        Assert.Equal(15 - (-200 + 50.0), ScreenLayoutMath.AlignInto(-200, 50, 0, 100), 9);
    }

    // ======================= screen_layout：控件 =======================

    private static object ScreenValue(string selected, bool lockNotebook = false, double notebookY = 360) => new
    {
        selected,
        screens = new object[]
        {
            new { id = "pc|D1", group = "pc", x = 0, y = 0, w = 2560, h = 1440, number = "1", title = "主电脑", subtitle = "本机 · 2560 × 1440", tone = "self", active = true },
            new { id = "pc|D2", group = "pc", x = 2560, y = -240, w = 1080, h = 1920, number = "2", title = "主电脑", subtitle = "1080 × 1920", tone = "self", active = false },
            new { id = "nb|D1", group = "nb", x = -1920, y = notebookY, w = 1920, h = 1080, number = "3", title = "笔记本", subtitle = "1920 × 1080", tone = "peer", active = false, locked = lockNotebook }
        }
    };

    private sealed class Harness
    {
        public required ScreenLayoutView View { get; init; }
        public required Window Window { get; init; }
        public required List<(string Action, string Value)> Raised { get; init; }

        public Grid Host => (Grid)((Border)View.Root).Child!;

        public Point Center(string id)
        {
            var tile = View.GetTile(id)!;
            return tile.TranslatePoint(new Point(tile.Bounds.Width / 2, tile.Bounds.Height / 2), Window)!.Value;
        }
    }

    private static Harness ShowLayout(object value, double width = 800, UiItem? item = null)
    {
        var window = new Window { Width = width, Height = 700 };
        var raised = new List<(string Action, string Value)>();
        var view = new ScreenLayoutView(item ?? new UiItem { Key = "scr", Type = "screen_layout" }, J(value), (action, v) =>
        {
            raised.Add((action, v.GetRawText()));
            return Task.CompletedTask;
        });
        var harness = new Harness { View = view, Window = window, Raised = raised };
        window.Content = new StackPanel { Children = { view.Root } };
        window.Show();
        Layout(window);
        return harness;
    }

    [AvaloniaFact]
    public void ScreenLayout_FitsTilesAndFollowsAutoHeight()
    {
        var h = ShowLayout(ScreenValue("pc|D1"));
        try
        {
            // 未指定 max：高度 = 宽度 × 0.42，限制在 260 ~ 460
            Assert.InRange(h.Host.Bounds.Height, 800 * 0.42 - 2, 800 * 0.42 + 1);

            var t = h.View.Transform;
            var expected = ScreenLayoutMath.Fit(
                [B(0, 0, 2560, 1440), B(2560, -240, 1080, 1920), B(-1920, 360, 1920, 1080)],
                h.Host.Bounds.Width, h.Host.Bounds.Height)!.Value;
            Assert.Equal(expected.Scale, t.Scale, 9);

            foreach (var (id, x, y, w, hh) in new[] { ("pc|D1", 0.0, 0.0, 2560.0, 1440.0), ("pc|D2", 2560.0, -240.0, 1080.0, 1920.0), ("nb|D1", -1920.0, 360.0, 1920.0, 1080.0) })
            {
                var tile = h.View.GetTile(id)!;
                var p = t.ToCanvas(x, y);
                // 布局取整：允许 1 像素误差
                Assert.InRange(tile.Bounds.X, p.X - 1, p.X + 1);
                Assert.InRange(tile.Bounds.Y, p.Y - 1, p.Y + 1);
                Assert.InRange(tile.Bounds.Width, w * t.Scale - 1, w * t.Scale + 1);
                Assert.InRange(tile.Bounds.Height, hh * t.Scale - 1, hh * t.Scale + 1);
                Assert.True(tile.Bounds.X >= 0 && tile.Bounds.Right <= h.Host.Bounds.Width);
            }

            // 选中项加粗边框并最后绘制；可拖动的矩形显示移动指针
            var selected = Assert.IsType<Border>(h.View.GetTile("pc|D1"));
            Assert.Equal(new Thickness(3), selected.BorderThickness);
            Assert.Equal(new Thickness(1.5), ((Border)h.View.GetTile("nb|D1")!).BorderThickness);
            var canvas = (Canvas)h.Host.Children[1];
            Assert.Same(selected, canvas.Children.OfType<Border>().Last(c => !h.View.EdgeBars.Contains(c)));
            Assert.NotNull(selected.Cursor);
            Assert.Contains("1", Texts(selected));
            Assert.Contains("主电脑", Texts(selected));

            // 宽度变化：重新适配，高度跟随（上限 460）
            h.Window.Width = 1400;
            Layout(h.Window);
            Assert.InRange(h.Host.Bounds.Height, 459, 461);
            Assert.True(h.View.Transform.Scale > t.Scale);
            h.Window.Width = 420;
            Layout(h.Window);
            Assert.InRange(h.Host.Bounds.Height, 259, 261);
        }
        finally
        {
            h.Window.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenLayout_FixedHeightAndPlaceholder()
    {
        var item = new UiItem { Key = "scr", Type = "screen_layout", Max = 300, Placeholder = "没有在线设备" };
        var h = ShowLayout(new { screens = Array.Empty<object>() }, 900, item);
        try
        {
            Assert.Equal(300, h.Host.Bounds.Height, 3);
            var placeholder = Descendants<TextBlock>(h.Host).Single(t => t.Text == "没有在线设备");
            Assert.True(placeholder.IsVisible);

            // 无效矩形（缺 id、宽高为 0）被忽略
            h.View.Update(J(new { screens = new object[] { new { id = "", w = 10, h = 10 }, new { id = "a", w = 0, h = 10 }, 5, new { id = "ok", x = 0, y = 0, w = 100, h = 50 } } }));
            Layout(h.Window);
            Assert.False(placeholder.IsVisible);
            Assert.NotNull(h.View.GetTile("ok"));
            Assert.Null(h.View.GetTile("a"));

            h.Window.Width = 500;
            Layout(h.Window);
            Assert.Equal(300, h.Host.Bounds.Height, 3);
        }
        finally
        {
            h.Window.Close();
        }

        var view = new ScreenLayoutView(new UiItem { Key = "scr", Type = "screen_layout" }, null, (_, _) => Task.CompletedTask);
        MeasureArrange(view.Root, 600);
        Assert.Contains("暂无显示器", Texts(view.Root));
    }

    [AvaloniaFact]
    public void ScreenLayout_Click_RaisesSelect()
    {
        var h = ShowLayout(ScreenValue("pc|D1"));
        try
        {
            var p = h.Center("nb|D1");
            h.Window.MouseDown(p, MouseButton.Left);
            h.Window.MouseUp(p, MouseButton.Left);
            Layout(h.Window);

            Assert.Equal(new[] { ("select", "\"nb|D1\"") }, h.Raised);
            Assert.Equal("nb|D1", h.View.SelectedId);
            Assert.Equal(new Thickness(3), ((Border)h.View.GetTile("nb|D1")!).BorderThickness);
            Assert.False(h.View.IsDragging);

            // 小于 4 像素的抖动仍算点击
            p = h.Center("pc|D2");
            h.Window.MouseDown(p, MouseButton.Left);
            h.Window.MouseMove(p + new Point(2, 3));
            h.Window.MouseUp(p + new Point(2, 3), MouseButton.Left);
            Layout(h.Window);
            Assert.Equal(("select", "\"pc|D2\""), h.Raised[^1]);

            // 右键：选中并回传 context（不回传 select，不开始拖动）
            p = h.Center("nb|D1");
            h.Window.MouseDown(p, MouseButton.Right);
            h.Window.MouseMove(p + new Point(30, 0));
            h.Window.MouseUp(p + new Point(30, 0), MouseButton.Right);
            Layout(h.Window);
            Assert.Equal(3, h.Raised.Count);
            Assert.Equal(("context", "\"nb|D1\""), h.Raised[^1]);
            Assert.Equal("nb|D1", h.View.SelectedId);
            Assert.False(h.View.IsDragging);
            Assert.Equal(((double)-1920, (double)360), h.View.GetScreenPosition("nb|D1"));
        }
        finally
        {
            h.Window.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenLayout_MenuItems_BuildSubmenus_ChecksAndClicks()
    {
        var clicked = new List<string>();
        var items = ScreenLayoutView.BuildMenuItems(J(new object[]
        {
            new { separator = true },
            new { label = "1 · 本机", disabled = true },
            new { separator = true },
            new { separator = true },
            new { id = "scale:auto", label = "跟随系统", @checked = true },
            new { label = "按比例", @checked = false, items = new object[] { new { id = "scale:125", label = "125%", @checked = false } } },
            new { id = "no-label" },
            new { separator = true }
        }), clicked.Add);

        // 开头、连续与结尾的分隔线被去掉，缺少 label 的项跳过
        Assert.Equal(4, items.Count);
        var header = Assert.IsType<MenuItem>(items[0]);
        Assert.False(header.IsEnabled);
        Assert.IsType<Separator>(items[1]);
        var auto = Assert.IsType<MenuItem>(items[2]);
        Assert.True(auto.IsChecked);
        Assert.Equal(MenuItemToggleType.Radio, auto.ToggleType);
        var sub = Assert.IsType<MenuItem>(items[3]);
        var child = Assert.IsType<MenuItem>(Assert.Single(sub.Items));
        Assert.False(child.IsChecked);

        auto.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        child.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        header.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(new[] { "scale:auto", "scale:125" }, clicked);
    }

    [AvaloniaFact]
    public void ScreenLayout_RightClickOnScreenWithMenu_OpensMenuInsteadOfContext()
    {
        var value = new
        {
            selected = "pc|D1",
            screens = new object[]
            {
                new { id = "pc|D1", group = "pc", x = 0, y = 0, w = 1920, h = 1080, number = "1", title = "台式机", tone = "self",
                      menu = new object[] { new { id = "scale:auto", label = "跟随系统", @checked = true } } },
                new { id = "nb|D1", group = "nb", x = -1920, y = 0, w = 1920, h = 1080, number = "2", title = "笔记本", tone = "peer" }
            }
        };
        var h = ShowLayout(value);
        try
        {
            var p = h.Center("pc|D1");
            h.Window.MouseDown(p, MouseButton.Right);
            h.Window.MouseUp(p, MouseButton.Right);
            Layout(h.Window);
            Assert.Empty(h.Raised);

            // 没有 menu 的显示器仍回传 context
            p = h.Center("nb|D1");
            h.Window.MouseDown(p, MouseButton.Right);
            h.Window.MouseUp(p, MouseButton.Right);
            Layout(h.Window);
            Assert.Equal(("context", "\"nb|D1\""), Assert.Single(h.Raised));
        }
        finally
        {
            h.Window.Close();
        }
    }

    [Fact]
    public void ScreenLayout_ParsePointer_ClampsAndRejectsInvalid()
    {
        Assert.Equal(new ScreenLayoutPointer("a|1", 0.25, 1), ScreenLayoutView.ParsePointer(J(new { pointer = new { id = "a|1", x = 0.25, y = 1.7 } })));
        Assert.Equal(new ScreenLayoutPointer("a|1", 0, 0.5), ScreenLayoutView.ParsePointer(J(new { pointer = new { id = "a|1", x = -3, y = 0.5 } })));
        Assert.Null(ScreenLayoutView.ParsePointer(J(new { screens = Array.Empty<object>() })));
        Assert.Null(ScreenLayoutView.ParsePointer(J(new { pointer = (object?)null })));
        Assert.Null(ScreenLayoutView.ParsePointer(J(new { pointer = new { id = "", x = 0.1, y = 0.1 } })));
        Assert.Null(ScreenLayoutView.ParsePointer(J(new { pointer = new { id = "a|1", x = "0.1", y = 0.1 } })));
        Assert.Null(ScreenLayoutView.ParsePointer(J(new { pointer = new { id = "a|1", x = 0.1 } })));
    }

    [AvaloniaFact]
    public void ScreenLayout_Pointer_DrawnAtExactPosition_AndMovesWithoutRebuild()
    {
        var raw = J(ScreenValue("pc|D1"));
        var value = new { selected = raw.GetProperty("selected").GetString(), screens = raw.GetProperty("screens") };
        var h = ShowLayout(new { value.selected, value.screens, pointer = new { id = "pc|D1", x = 0.5, y = 0.25 } });
        try
        {
            var t = h.View.Transform;
            var at = h.View.PointerCanvasPosition;
            Assert.NotNull(at);
            var expected = t.ToCanvas(0 + 0.5 * 2560, 0 + 0.25 * 1440);
            Assert.Equal(expected.X, at!.Value.X, 3);
            Assert.Equal(expected.Y, at.Value.Y, 3);

            // 只有指针变化：矩形不重建，只移动指针
            var tile = h.View.GetTile("pc|D1");
            h.View.Update(J(new { value.selected, value.screens, pointer = new { id = "nb|D1", x = 1, y = 1 } }));
            Assert.Same(tile, h.View.GetTile("pc|D1"));
            expected = t.ToCanvas(-1920 + 1920, 360 + 1080);
            Assert.Equal(expected.X, h.View.PointerCanvasPosition!.Value.X, 3);
            Assert.Equal(expected.Y, h.View.PointerCanvasPosition!.Value.Y, 3);

            // 指针所在显示器不存在或去掉指针：不显示
            h.View.Update(J(new { value.selected, value.screens, pointer = new { id = "zz|1", x = 0.5, y = 0.5 } }));
            Assert.Null(h.View.PointerCanvasPosition);
            h.View.Update(J(value));
            Assert.Null(h.View.Pointer);
            Assert.Null(h.View.PointerCanvasPosition);
        }
        finally
        {
            h.Window.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenLayout_Drag_RaisesMoveWithLayoutDelta()
    {
        var h = ShowLayout(ScreenValue("pc|D1"));
        try
        {
            double scale = h.View.Transform.Scale;
            var p = h.Center("nb|D1");
            h.Window.MouseDown(p, MouseButton.Left);
            h.Window.MouseMove(p + new Point(0, 50));
            Assert.True(h.View.IsDragging);
            // 拖动中整组跟随
            var t = h.View.Transform;
            Assert.Equal(t.ToCanvas(-1920, 360 + 50 / scale).Y, Canvas.GetTop(h.View.GetTile("nb|D1")!), 6);
            Assert.Equal(t.ToCanvas(-1920, 360).X, Canvas.GetLeft(h.View.GetTile("nb|D1")!), 6);

            // 拖动过程中下发的 value 不重绘，松手后丢弃
            h.View.Update(J(ScreenValue("pc|D2", notebookY: 0)));
            h.Window.MouseMove(p + new Point(0, 100));
            h.Window.MouseUp(p + new Point(0, 100), MouseButton.Left);
            Layout(h.Window);

            var (action, value) = Assert.Single(h.Raised);
            Assert.Equal("move", action);
            using var doc = JsonDocument.Parse(value);
            Assert.Equal("nb", doc.RootElement.GetProperty("group").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("dx").GetDouble());
            double dy = doc.RootElement.GetProperty("dy").GetDouble();
            Assert.Equal(Math.Round(100 / scale, 2), dy, 2);

            // 主程序先按新位置显示，并选中被拖动的显示器
            var pos = h.View.GetScreenPosition("nb|D1")!.Value;
            Assert.Equal(-1920, pos.X);
            Assert.Equal(360 + dy, pos.Y, 1);
            Assert.Equal("nb|D1", h.View.SelectedId);
            Assert.False(h.View.IsDragging);

            // 插件随后下发完整 value：照常刷新
            h.View.Update(J(ScreenValue("pc|D1", notebookY: 500)));
            Layout(h.Window);
            Assert.Equal((-1920.0, 500.0), h.View.GetScreenPosition("nb|D1"));
            Assert.Equal("pc|D1", h.View.SelectedId);
        }
        finally
        {
            h.Window.Close();
        }
    }

    [Fact]
    public void LayoutMath_SharedEdges_AreTheTouchingParts()
    {
        var mine = B(0, 0, 100, 100);
        Assert.Equal(new ScreenLayoutEdge(100, 30, 100, 100), ScreenLayoutMath.SharedEdge(mine, B(100, 30, 50, 200)));
        Assert.Equal(new ScreenLayoutEdge(20, -10, 100, -10), ScreenLayoutMath.SharedEdge(mine with { Y = -10 }, B(20, -60, 200, 50)));
        Assert.Null(ScreenLayoutMath.SharedEdge(mine, B(100, 100, 50, 50)));
        Assert.Null(ScreenLayoutMath.SharedEdge(mine, B(110, 0, 50, 50)));
    }

    [AvaloniaFact]
    public void ScreenLayout_EdgeMenuUsesActualPairAndAxis()
    {
        object Screen(int n, int x, int y) => new { id = $"dev{n}|D", number = n.ToString(), x, y, w = 100, h = 100, edge_scaling = true };
        var h = ShowLayout(new { screens = new[] { Screen(1, 0, 0), Screen(2, -100, 0), Screen(3, 0, 100) } });
        try
        {
            Assert.Equal(2, h.View.EdgeBars.Count);
            foreach (var bar in h.View.EdgeBars)
            {
                bool vertical = bar.Width < bar.Height;
                Assert.Equal(6.25, Math.Min(bar.Width, bar.Height));
                Assert.True(bar.IsHitTestVisible);
                var point = bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2), h.Window)!.Value;
                h.Window.MouseDown(point, MouseButton.Right);
                h.Window.MouseUp(point, MouseButton.Right);
                Layout(h.Window);
                var menu = bar.ContextMenu!;
                Assert.True(menu.IsOpen);
                var items = menu.Items.Cast<MenuItem>().ToArray();
                Assert.Equal(2, items.Length);
                string other = vertical ? "2" : "3";
                string dimension = vertical ? "高度" : "宽度";
                Assert.Equal($"{other} 跟随 1 的{dimension}缩放", items[0].Header);
                Assert.Equal($"1 跟随 {other} 的{dimension}缩放", items[1].Header);
                items[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                var ev = h.Raised.Last();
                Assert.Equal("edge_scale", ev.Action);
                using var msg = JsonDocument.Parse(ev.Value);
                Assert.Equal($"dev{other}|D", msg.RootElement.GetProperty("follower").GetString());
                Assert.Equal("dev1|D", msg.RootElement.GetProperty("leader").GetString());
                Assert.Equal(vertical ? "height" : "width", msg.RootElement.GetProperty("axis").GetString());
            }
        }
        finally { h.Window.Close(); }
    }

    [AvaloniaFact]
    public void ScreenLayout_Drag_KeepsGreenBarWhenConnected()
    {
        var h = ShowLayout(ScreenValue("pc|D1"));
        try
        {
            Assert.Equal(6.25, Assert.Single(h.View.EdgeBars).Width);
            // 笔记本（-1920, 360）的右边贴着台式机（0, 0, 2560x1440）的左边：拖动中连接处显示绿色竖条
            var p = h.Center("nb|D1");
            h.Window.MouseDown(p, MouseButton.Left);
            h.Window.MouseMove(p + new Point(0, 20));
            Layout(h.Window);
            var bar = Assert.Single(h.View.EdgeBars);
            var t = h.View.Transform;
            Assert.Equal(t.ToCanvas(0, 0).X, Canvas.GetLeft(bar) + bar.Width / 2, 1);
            Assert.True(bar.Height > bar.Width * 10);
            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                for (int i = 0; i < 15; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Thread.Sleep(20);
                }
                Directory.CreateDirectory(shots);
                h.Window.CaptureRenderedFrame()?.Save(System.IO.Path.Combine(shots, "screen-layout-snap-edge.png"));
            }

            // 拖离到不相接：连接条消失
            h.Window.MouseMove(p + new Point(-200, 20));
            Layout(h.Window);
            Assert.Empty(h.View.EdgeBars);

            // 拖回贴住并松手：连接条仍在，调整窗口后仍常驻
            h.Window.MouseMove(p + new Point(0, 20));
            h.Window.MouseUp(p + new Point(0, 20), MouseButton.Left);
            Layout(h.Window);
            Assert.Single(h.View.EdgeBars);
            h.Window.Width = 950;
            Layout(h.Window);
            Assert.Equal(6.25, Assert.Single(h.View.EdgeBars).Width);
        }
        finally
        {
            h.Window.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenLayout_DragIntoOtherGroup_IsPushedBackWithoutOverlap()
    {
        var h = ShowLayout(ScreenValue("pc|D1"));
        try
        {
            var p = h.Center("nb|D1");
            h.Window.MouseDown(p, MouseButton.Left);
            h.Window.MouseMove(p + new Point(50, 0));
            h.Window.MouseMove(p + new Point(100, 0));
            // 不允许重叠：笔记本停在主电脑左边
            var nb = h.View.GetTile("nb|D1")!;
            var pc = h.View.GetTile("pc|D1")!;
            Assert.True(Canvas.GetLeft(nb) + nb.Bounds.Width <= Canvas.GetLeft(pc) + 0.5);
            h.Window.MouseUp(p + new Point(100, 0), MouseButton.Left);
            Layout(h.Window);

            // 位置没变：回传 select 而不是 move
            Assert.Equal(new[] { ("select", "\"nb|D1\"") }, h.Raised);
            Assert.Equal((-1920.0, 360.0), h.View.GetScreenPosition("nb|D1"));
        }
        finally
        {
            h.Window.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenLayout_DetachedGroup_AttachesToNearestEdgeOnRelease()
    {
        var h = ShowLayout(ScreenValue("pc|D1"));
        try
        {
            double scale = h.View.Transform.Scale;
            var p = h.Center("pc|D2");
            // 把主电脑整组往右下拖开 60 像素，与笔记本分离
            h.Window.MouseDown(p, MouseButton.Left);
            h.Window.MouseMove(p + new Point(30, 20));
            h.Window.MouseMove(p + new Point(60, 40));
            h.Window.MouseUp(p + new Point(60, 40), MouseButton.Left);
            Layout(h.Window);

            var (action, value) = Assert.Single(h.Raised);
            Assert.Equal("move", action);
            using var doc = JsonDocument.Parse(value);
            Assert.Equal("pc", doc.RootElement.GetProperty("group").GetString());
            double dx = doc.RootElement.GetProperty("dx").GetDouble();
            double dy = doc.RootElement.GetProperty("dy").GetDouble();
            // 横向贴回笔记本右边（dx = 0），纵向保留拖动距离
            Assert.Equal(0, dx, 2);
            Assert.Equal(Math.Round(40 / scale, 2), dy, 2);

            var mine = new[] { B(0, dy, 2560, 1440), B(2560, -240 + dy, 1080, 1920) };
            var others = new[] { B(-1920, 360, 1920, 1080) };
            Assert.True(ScreenLayoutMath.Touching(mine, others, 0, 0));
            Assert.False(ScreenLayoutMath.Overlaps(mine, others, 0, 0));
            Assert.Equal("pc|D2", h.View.SelectedId);
        }
        finally
        {
            h.Window.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenLayout_LockedTile_OnlySelects()
    {
        var h = ShowLayout(ScreenValue("pc|D1", lockNotebook: true));
        try
        {
            var p = h.Center("nb|D1");
            var before = h.View.GetTile("nb|D1")!.Bounds;
            h.Window.MouseDown(p, MouseButton.Left);
            h.Window.MouseMove(p + new Point(-60, 30));
            Assert.Equal(before, h.View.GetTile("nb|D1")!.Bounds);
            h.Window.MouseUp(p + new Point(-60, 30), MouseButton.Left);
            Layout(h.Window);

            Assert.Equal(new[] { ("select", "\"nb|D1\"") }, h.Raised);
            Assert.Equal((-1920.0, 360.0), h.View.GetScreenPosition("nb|D1"));
        }
        finally
        {
            h.Window.Close();
        }
    }

    [AvaloniaFact]
    public void ScreenLayout_SameValue_DoesNotRedraw()
    {
        var h = ShowLayout(ScreenValue("pc|D1"));
        try
        {
            var tile = h.View.GetTile("pc|D1");
            h.View.Update(J(ScreenValue("pc|D1")));
            Layout(h.Window);
            Assert.Same(tile, h.View.GetTile("pc|D1"));

            h.View.Update(J(ScreenValue("pc|D2")));
            Layout(h.Window);
            Assert.NotSame(tile, h.View.GetTile("pc|D1"));
            Assert.Equal("pc|D2", h.View.SelectedId);
        }
        finally
        {
            h.Window.Close();
        }
    }

    // ======================= 控件预览窗口 =======================

    [AvaloniaFact]
    public void UiGallery_RendersSampleSchemaAndEchoesActions()
    {
        var window = new UiGalleryWindow { Height = 7000 };
        window.Show();
        try
        {
            Layout(window);
            Assert.Equal("EasyTier with Extension - 控件预览", window.Title);
            Assert.Equal(1100, window.Width);

            var texts = Texts(window).ToList();
            Assert.Contains("速率曲线 chart", texts);
            Assert.Contains("屏幕排列 screen_layout", texts);
            Assert.Contains("DESKTOP-WORKSTATION-01（10.126.126.2） · 延迟 12.3 ms · 抖动 0.8 ms", texts);
            Assert.Contains("后 5 秒均值", texts);

            // 示例 Schema 覆盖全部控件类型
            var types = UiGalleryWindow.BuildSchema().Sections.SelectMany(s => s.Items).Select(i => i.Type).ToHashSet();
            foreach (var type in new[] { "status", "button", "source_picker", "segmented", "switch", "select", "input", "password", "number", "slider", "checkbox", "radio", "checklist", "textarea", "button_group", "link", "text", "alert", "badge", "divider", "progress", "key_value", "stats", "image", "table", "chart", "card_list", "screen_layout" })
            {
                Assert.Contains(type, types);
            }

            // 点击屏幕排列中的显示器：最近操作显示在顶部状态栏
            var macTile = Descendants<Border>(window).First(b => b.Parent is Canvas && Texts(b).Contains("MacBook"));
            macTile.BringIntoView();
            Layout(window);
            var center = macTile.TranslatePoint(new Point(macTile.Bounds.Width / 2, macTile.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Layout(window);
            Assert.Contains("scr · select · \"mac:1\"", Texts(window));

            // 各种宽度下都能布局
            foreach (int width in new[] { 760, 420, 1100 })
            {
                window.Width = width;
                Layout(window);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void UiGallery_SamplePng_IsWellFormed()
    {
        var png = UiGalleryWindow.SamplePng();
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);

        var chunks = new List<(string Type, byte[] Data)>();
        int offset = 8;
        while (offset < png.Length)
        {
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            string type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            chunks.Add((type, png[(offset + 8)..(offset + 8 + length)]));
            offset += 12 + length;
        }
        Assert.Equal(png.Length, offset);
        Assert.Equal(new[] { "IHDR", "IDAT", "IEND" }, chunks.Select(c => c.Type));

        var ihdr = chunks[0].Data;
        Assert.Equal(96, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(ihdr));
        Assert.Equal(54, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(ihdr.AsSpan(4)));
        Assert.Equal(8, ihdr[8]);
        Assert.Equal(2, ihdr[9]);

        using var z = new System.IO.Compression.ZLibStream(new MemoryStream(chunks[1].Data), System.IO.Compression.CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        Assert.Equal((96 * 3 + 1) * 54, raw.Length);
    }

    // ======================= 辅助 =======================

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

    private static IEnumerable<T> Descendants<T>(Visual root) => root.GetVisualDescendants().OfType<T>();

    private static IEnumerable<string> Texts(Visual root) =>
        Descendants<TextBlock>(root).Select(t => t.Text ?? t.Inlines?.Text).OfType<string>();
}
