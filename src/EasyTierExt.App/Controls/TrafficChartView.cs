using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;
using Path = Avalonia.Controls.Shapes.Path;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 声明式 UI 的 <c>chart</c> 组件：平滑折线 + 渐变填充 + 均值虚线 + 悬停提示 + 底部统计。
/// 数据通过 item.value 下发，格式见《插件开发规范》4.3 节。
/// </summary>
internal sealed class TrafficChartView
{
    private const double PlotHeight = 210;

    private static readonly Color TextPrimary = Color.FromArgb(255, 243, 244, 246);
    private static readonly Color TextSecondary = Color.FromArgb(255, 156, 163, 175);
    private static readonly Color GridColor = Color.FromArgb(255, 58, 58, 66);
    private static readonly Color DividerColor = Color.FromArgb(255, 46, 46, 53);

    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly FlowPanel _legend;
    private readonly Canvas _plot;
    private readonly Canvas _overlay;
    private readonly Canvas _axis;
    private readonly Border _tooltip;
    private readonly StackPanel _tooltipStack;
    private readonly Grid _stats;
    private readonly Border _statsDivider;
    private readonly string _fallbackSubtitle;

    private ChartData _data = new();
    private double? _hoverX;

    public Control Root { get; }

    public TrafficChartView(UiItem item, JsonElement? initial, bool fill = false)
    {
        _fallbackSubtitle = item.Subtitle ?? string.Empty;

        var root = new Grid { RowSpacing = fill ? 6 : 10 };
        for (int i = 0; i < 5; i++) root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        // 标题与图例
        var titles = new StackPanel { Spacing = 4 };
        _title = new TextBlock { Text = item.Label, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Brush(TextPrimary) };
        _subtitle = new TextBlock { FontSize = 12.5, Foreground = Brush(TextSecondary), TextWrapping = TextWrapping.Wrap };
        titles.Children.Add(_title);
        titles.Children.Add(_subtitle);
        // 图例放不下时换到标题下方
        _legend = new FlowPanel { ColumnSpacing = 22, RowSpacing = 4 };
        root.Children.Add(new LabeledRow(titles, _legend) { LabelMinWidth = 160, MinRowHeight = 0, StackSpacing = 8 });

        // 绘图区：透明背景接收整块区域的指针事件；折线本身不参与命中测试，悬停时无需逐条计算曲线几何
        // 填充卡片先为图例、横轴和统计留足空间，绘图区随剩余高度伸缩。记录详情仍按固定高度排版。
        if (fill) root.RowDefinitions[1].Height = new GridLength(1, GridUnitType.Star);
        var plotHost = new Grid
        {
            Height = fill ? double.NaN : PlotHeight,
            MinHeight = fill ? 64 : 0,
            Background = Brushes.Transparent
        };
        _plot = new Canvas { IsHitTestVisible = false };
        _overlay = new Canvas { IsHitTestVisible = false };
        _tooltipStack = new StackPanel { Spacing = 4 };
        _tooltip = new Border
        {
            Background = Brush(Color.FromArgb(240, 38, 38, 44)),
            BorderBrush = Brush(Color.FromArgb(255, 58, 58, 66)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Child = _tooltipStack,
            IsVisible = false,
            IsHitTestVisible = false
        };
        plotHost.Children.Add(_plot);
        plotHost.Children.Add(_overlay);
        var tooltipCanvas = new Canvas { IsHitTestVisible = false };
        tooltipCanvas.Children.Add(_tooltip);
        plotHost.Children.Add(tooltipCanvas);
        plotHost.SizeChanged += (_, _) => Redraw();
        plotHost.PointerMoved += (_, e) =>
        {
            _hoverX = e.GetPosition(_plot).X;
            ShowHover(_hoverX.Value);
        };
        plotHost.PointerExited += (_, _) =>
        {
            _hoverX = null;
            HideHover();
        };
        Grid.SetRow(plotHost, 1);
        root.Children.Add(plotHost);

        // 横轴刻度
        _axis = new Canvas { Height = 16 };
        Grid.SetRow(_axis, 2);
        root.Children.Add(_axis);

        // 底部统计
        _statsDivider = new Border { Height = 1, Background = Brush(DividerColor), Margin = new Thickness(0, 4, 0, 0) };
        Grid.SetRow(_statsDivider, 3);
        root.Children.Add(_statsDivider);
        _stats = new Grid();
        Grid.SetRow(_stats, 4);
        root.Children.Add(_stats);

        Root = root;
        if (initial is { } v) Update(v);
        else Apply(new ChartData());
    }

    public void Update(JsonElement value) => Apply(ChartData.Parse(value));

    /// <summary>悬停提示框（测试用）。</summary>
    internal Border Tooltip => _tooltip;

    /// <summary>折线绘图区（测试用）。</summary>
    internal Canvas Plot => _plot;

    /// <summary>悬停时的竖线与数据点（测试用）。</summary>
    internal Canvas Overlay => _overlay;

    /// <summary>横轴刻度（测试用）。</summary>
    internal Canvas Axis => _axis;

    /// <summary>底部统计栏（测试用）。</summary>
    internal Grid Stats => _stats;

    /// <summary>图例（测试用）。</summary>
    internal FlowPanel Legend => _legend;

    /// <summary>副标题（测试用）。</summary>
    internal TextBlock Subtitle => _subtitle;

    private void Apply(ChartData data)
    {
        _data = data;
        _subtitle.Text = data.Subtitle ?? _fallbackSubtitle;
        _subtitle.IsVisible = !string.IsNullOrEmpty(_subtitle.Text);
        RebuildLegend();
        RebuildStats();
        Redraw();
    }

    private void RebuildLegend()
    {
        _legend.Children.Clear();
        foreach (var s in _data.Series)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (!string.IsNullOrEmpty(s.Icon))
                row.Children.Add(new TextBlock { Text = s.Icon, FontSize = 13, Foreground = Brush(s.Color), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = s.Name, FontSize = 13, Foreground = Brush(TextSecondary), VerticalAlignment = VerticalAlignment.Center });
            string value = s.Legend ?? (s.Points.Count > 0 ? _data.FormatY(s.Points[^1].Y) : "-");
            row.Children.Add(new TextBlock { Text = value, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Brush(TextPrimary), VerticalAlignment = VerticalAlignment.Center });
            _legend.Children.Add(row);
        }
    }

    private void RebuildStats()
    {
        _stats.Children.Clear();
        _stats.ColumnDefinitions.Clear();
        bool any = _data.Stats.Count > 0;
        _stats.IsVisible = _statsDivider.IsVisible = any;

        // 单行按 weight 分栏（默认等分）；数值不换行，栏宽不够时整体等比缩小
        for (int i = 0; i < _data.Stats.Count; i++)
        {
            var (label, value, weight) = _data.Stats[i];
            _stats.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(weight, GridUnitType.Star)));
            var cell = new StackPanel { Spacing = 6 };
            cell.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = Brush(TextSecondary), TextTrimming = TextTrimming.CharacterEllipsis });
            cell.Children.Add(new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = Brush(TextPrimary), TextWrapping = TextWrapping.NoWrap }
            });
            // 原版把内边距放在 StackPanel 上；Avalonia 的 StackPanel 没有 Padding，改由外层 Border 提供，效果相同
            var border = new Border
            {
                Child = cell,
                Padding = new Thickness(i == 0 ? 0 : 16, 6, 12, 2),
                BorderBrush = Brush(DividerColor),
                BorderThickness = new Thickness(i == 0 ? 0 : 1, 0, 0, 0)
            };
            Grid.SetColumn(border, i);
            _stats.Children.Add(border);
        }
    }

    private (double W, double H, double XMax, double YMax) Scale()
    {
        double w = _plot.Bounds.Width;
        double xMax = _data.XMax ?? Math.Max(1, _data.Series.SelectMany(s => s.Points).Select(p => p.X).DefaultIfEmpty(1).Max());
        if (_data.IsCategory) xMax = _data.CategoryCount;
        double yMax;
        if (_data.YMax is { } fixedMax) yMax = fixedMax;
        else
        {
            yMax = _data.Series.SelectMany(s => s.Points.Select(p => p.Y).Append(s.Mark ?? 0)).DefaultIfEmpty(0).Max();
            yMax = yMax <= 0 ? 1 : yMax * 1.15;
        }
        return (w, Math.Max(0, _plot.Bounds.Height - 6), xMax, yMax);
    }

    /// <summary>数据 x 对应的横坐标：分类图（柱状 / x_labels）取分类中心，否则按 0 ~ x_max 线性映射。</summary>
    private double PlotX(double x, double w, double xMax) =>
        _data.IsCategory ? (Math.Round(x) + 0.5) / _data.CategoryCount * w : x / xMax * w;

    private double PlotY(double y, double h, double yMax) => 3 + h - Math.Min(y, yMax) / yMax * h;

    private void Redraw()
    {
        _plot.Children.Clear();
        _axis.Children.Clear();
        HideHover();
        var (w, h, xMax, yMax) = Scale();
        if (w <= 0) return;

        // 横向虚线网格
        for (int i = 0; i <= 4; i++)
        {
            double y = 3 + h * i / 4;
            _plot.Children.Add(new Line
            {
                StartPoint = new Point(0, y),
                EndPoint = new Point(w, y),
                Stroke = Brush(GridColor),
                StrokeThickness = 1,
                StrokeDashArray = new AvaloniaList<double> { 4, 4 }
            });
        }

        foreach (var s in _data.Series)
        {
            if (s.Mark is { } mark && mark > 0)
            {
                double my = 3 + h - mark / yMax * h;
                _plot.Children.Add(new Line
                {
                    StartPoint = new Point(0, my),
                    EndPoint = new Point(w, my),
                    Stroke = Brush(s.Color),
                    StrokeThickness = 1.5,
                    StrokeDashArray = new AvaloniaList<double> { 1, 2.5 },
                    Opacity = 0.9
                });
            }

            if (s.Points.Count == 0) continue;
            double baseline = 3 + h;
            if (s.Kind == "bar")
            {
                DrawBars(s, w, h, yMax, baseline);
                continue;
            }
            var pts = s.Points.Select(p => new Point(PlotX(p.X, w, xMax), PlotY(p.Y, h, yMax))).ToList();

            var fillGeo = new StreamGeometry();
            using (var ctx = fillGeo.Open())
            {
                ctx.BeginFigure(new Point(pts[0].X, baseline), isFilled: true);
                ctx.LineTo(pts[0]);
                AppendSmooth(ctx, pts, 3, baseline);
                ctx.LineTo(new Point(pts[^1].X, baseline));
                ctx.EndFigure(isClosed: true);
            }
            // 渐变按路径外接矩形纵向从上到下（与原版 RelativeToBoundingBox 一致）
            var gradient = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative)
            };
            gradient.GradientStops.Add(new GradientStop(WithAlpha(s.Color, s.Kind == "area" ? (byte)130 : (byte)70), 0));
            gradient.GradientStops.Add(new GradientStop(WithAlpha(s.Color, 0), 1));
            _plot.Children.Add(new Path { Data = fillGeo, Fill = gradient });

            var lineGeo = new StreamGeometry();
            using (var ctx = lineGeo.Open())
            {
                ctx.BeginFigure(pts[0], isFilled: false);
                AppendSmooth(ctx, pts, 3, baseline);
                ctx.EndFigure(isClosed: false);
            }
            _plot.Children.Add(new Path { Data = lineGeo, Stroke = Brush(s.Color), StrokeThickness = 2, StrokeJoin = PenLineJoin.Round });
        }

        if (_data.IsCategory)
        {
            DrawCategoryAxis(w);
            if (_hoverX is { } chx) ShowHover(chx);
            return;
        }

        // 横轴刻度：按相对时间 0 ~ x_max
        double step = NiceStep(xMax);
        for (double x = 0; x <= xMax + 1e-9; x += step)
        {
            var label = new TextBlock
            {
                Text = $"{x.ToString("0.##", CultureInfo.InvariantCulture)}{_data.XUnit}",
                FontSize = 11,
                Foreground = Brush(TextSecondary)
            };
            _axis.Children.Add(label);
            label.Measure(Size.Infinity);
            double left = x / xMax * w - label.DesiredSize.Width / 2;
            Canvas.SetLeft(label, Math.Clamp(left, 0, Math.Max(0, w - label.DesiredSize.Width)));
        }

        // 数据实时刷新时保持悬停提示
        if (_hoverX is { } hx) ShowHover(hx);
    }

    /// <summary>柱状序列：每个分类内各柱状序列并排，顶部小圆角。</summary>
    private void DrawBars(ChartSeries s, double w, double h, double yMax, double baseline)
    {
        var bars = _data.Series.Where(x => x.Kind == "bar").ToList();
        int index = bars.IndexOf(s);
        double slot = w / _data.CategoryCount;
        double group = slot * 0.7;
        double barW = group / bars.Count;
        foreach (var p in s.Points)
        {
            double top = PlotY(p.Y, h, yMax);
            double height = Math.Max(0, baseline - top);
            if (height <= 0) continue;
            double left = (Math.Round(p.X) + 0.5) * slot - group / 2 + index * barW;
            var rect = new Rectangle
            {
                Width = Math.Max(1, barW - (bars.Count > 1 ? 2 : 0)),
                Height = height,
                RadiusX = 3,
                RadiusY = 3,
                Fill = Brush(s.Color)
            };
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, top);
            _plot.Children.Add(rect);
        }
    }

    /// <summary>分类横轴：每个分类一个标签，放不下时隔几个显示一个。</summary>
    private void DrawCategoryAxis(double w)
    {
        int n = _data.CategoryCount;
        int every = Math.Max(1, (int)Math.Ceiling(n / Math.Max(1, w / 56)));
        for (int i = 0; i < n; i += every)
        {
            var label = new TextBlock { Text = _data.CategoryLabel(i), FontSize = 11, Foreground = Brush(TextSecondary) };
            _axis.Children.Add(label);
            label.Measure(Size.Infinity);
            double left = (i + 0.5) / n * w - label.DesiredSize.Width / 2;
            Canvas.SetLeft(label, Math.Clamp(left, 0, Math.Max(0, w - label.DesiredSize.Width)));
        }
    }

    /// <summary>Catmull-Rom 转三次贝塞尔，控制点限制在绘图区内，避免曲线越过基线。</summary>
    private static void AppendSmooth(StreamGeometryContext ctx, List<Point> pts, double top, double bottom)
    {
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var p0 = pts[Math.Max(0, i - 1)];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = pts[Math.Min(pts.Count - 1, i + 2)];
            var c1 = new Point(p1.X + (p2.X - p0.X) / 6, Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6, top, bottom));
            var c2 = new Point(p2.X - (p3.X - p1.X) / 6, Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6, top, bottom));
            ctx.CubicBezierTo(c1, c2, p2);
        }
    }

    private void ShowHover(double px)
    {
        var (w, h, xMax, yMax) = Scale();
        var withPoints = _data.Series.Where(s => s.Points.Count > 0).ToList();
        if (w <= 0 || withPoints.Count == 0)
        {
            HideHover();
            return;
        }

        double x = _data.IsCategory
            ? Math.Clamp(Math.Floor(px / w * _data.CategoryCount), 0, _data.CategoryCount - 1)
            : Math.Clamp(px / w * xMax, 0, xMax);
        _overlay.Children.Clear();
        _tooltipStack.Children.Clear();

        double lineX = 0;
        bool first = true;
        foreach (var s in withPoints)
        {
            var nearest = s.Points.MinBy(p => Math.Abs(p.X - x))!;
            if (first)
            {
                lineX = PlotX(_data.IsCategory ? x : nearest.X, w, xMax);
                _tooltipStack.Children.Add(new TextBlock
                {
                    Text = _data.IsCategory ? _data.CategoryLabel((int)x) : $"{nearest.X.ToString("0.0", CultureInfo.InvariantCulture)}{_data.XUnit}",
                    FontSize = 12.5,
                    Foreground = Brush(TextSecondary)
                });
                first = false;
            }
            if (_data.IsCategory && Math.Round(nearest.X) != x) continue;
            if (s.Kind != "bar")
            {
                double cy = PlotY(nearest.Y, h, yMax);
                var dot = new Ellipse { Width = 8, Height = 8, Fill = Brush(s.Color), Stroke = Brush(Color.FromArgb(255, 34, 34, 38)), StrokeThickness = 1.5 };
                Canvas.SetLeft(dot, PlotX(nearest.X, w, xMax) - 4);
                Canvas.SetTop(dot, cy - 4);
                _overlay.Children.Add(dot);
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Brush(s.Color), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = s.Name, FontSize = 13, Foreground = Brush(TextPrimary) });
            row.Children.Add(new TextBlock { Text = _data.FormatY(nearest.Y), FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brush(TextPrimary) });
            _tooltipStack.Children.Add(row);
        }

        _overlay.Children.Insert(0, new Line
        {
            StartPoint = new Point(lineX, 0),
            EndPoint = new Point(lineX, _plot.Bounds.Height),
            Stroke = Brush(Color.FromArgb(120, 156, 163, 175)),
            StrokeThickness = 1
        });

        _tooltip.IsVisible = true;
        _tooltip.Measure(Size.Infinity);
        double tw = _tooltip.DesiredSize.Width;
        double left = lineX + 14 + tw > w ? lineX - 14 - tw : lineX + 14;
        Canvas.SetLeft(_tooltip, Math.Max(0, left));
        Canvas.SetTop(_tooltip, Math.Clamp(_plot.Bounds.Height - _tooltip.DesiredSize.Height, 0, 8));
    }

    private void HideHover()
    {
        _overlay.Children.Clear();
        _tooltip.IsVisible = false;
    }

    private static double NiceStep(double max)
    {
        foreach (var step in new[] { 1.0, 2, 5, 10, 15, 30, 60, 120, 300, 600 })
        {
            if (max / step <= 8) return step;
        }
        return Math.Ceiling(max / 8);
    }

    private static SolidColorBrush Brush(Color c) => new(c);

    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private sealed record ChartPoint(double X, double Y);

    private sealed class ChartSeries
    {
        public string Name { get; init; } = string.Empty;
        public string? Icon { get; init; }
        public Color Color { get; init; }
        public double? Mark { get; init; }
        public string? Legend { get; init; }
        /// <summary>line（缺省）/ area / bar。</summary>
        public string Kind { get; init; } = "line";
        public List<ChartPoint> Points { get; init; } = [];
    }

    private sealed class ChartData
    {
        private static readonly Color[] Palette =
        [
            Color.FromArgb(255, 59, 130, 246),
            Color.FromArgb(255, 156, 163, 175),
            Color.FromArgb(255, 16, 185, 129),
            Color.FromArgb(255, 245, 158, 11)
        ];

        public string? Subtitle { get; private init; }
        public double? XMax { get; private init; }
        public string XUnit { get; private init; } = string.Empty;
        public string YFormat { get; private init; } = "number";
        public string YUnit { get; private init; } = string.Empty;
        public List<ChartSeries> Series { get; private init; } = [];
        public List<(string Label, string Value, double Weight)> Stats { get; private init; } = [];
        public List<string>? XLabels { get; private init; }
        public double? YMax { get; private init; }

        /// <summary>分类横轴：有柱状序列或给了 x_labels。</summary>
        public bool IsCategory => XLabels is { Count: > 0 } || Series.Any(s => s.Kind == "bar");

        public int CategoryCount => Math.Clamp(XLabels is { Count: > 0 } labels
            ? labels.Count
            : (int)Math.Round(Series.SelectMany(s => s.Points).Select(p => p.X).DefaultIfEmpty(0).Max()) + 1, 1, 500);

        public string CategoryLabel(int i) => XLabels is { } l && i >= 0 && i < l.Count ? l[i] : i.ToString(CultureInfo.InvariantCulture);

        public static ChartData Parse(JsonElement v)
        {
            if (v.ValueKind != JsonValueKind.Object) return new ChartData();
            var series = new List<ChartSeries>();
            if (v.TryGetProperty("series", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var s in arr.EnumerateArray())
                {
                    var points = new List<ChartPoint>();
                    if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("points", out var pa) && pa.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in pa.EnumerateArray())
                        {
                            if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2 &&
                                p[0].ValueKind == JsonValueKind.Number && p[1].ValueKind == JsonValueKind.Number &&
                                p[0].TryGetDouble(out var px) && p[1].TryGetDouble(out var py))
                            {
                                points.Add(new ChartPoint(px, Math.Max(0, py)));
                            }
                        }
                    }
                    series.Add(new ChartSeries
                    {
                        Name = Str(s, "name") ?? Tr($"系列 {idx + 1}", $"Series {idx + 1}"),
                        Icon = Str(s, "icon"),
                        Color = ParseColor(Str(s, "color")) ?? Palette[idx % Palette.Length],
                        Mark = Num(s, "mark"),
                        Legend = Str(s, "legend"),
                        Kind = Str(s, "kind") is "area" or "bar" ? Str(s, "kind")! : "line",
                        Points = points
                    });
                    idx++;
                }
            }

            var stats = new List<(string, string, double)>();
            if (v.TryGetProperty("stats", out var st) && st.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in st.EnumerateArray())
                    stats.Add((Str(s, "label") ?? string.Empty, Str(s, "value") ?? "-", Num(s, "weight") is double wt && wt > 0 ? wt : 1));
            }

            return new ChartData
            {
                Subtitle = Str(v, "subtitle"),
                XMax = Num(v, "x_max") is double xm && xm > 0 ? xm : null,
                XUnit = Str(v, "x_unit") ?? string.Empty,
                YFormat = Str(v, "y_format") ?? "number",
                YUnit = Str(v, "y_unit") ?? string.Empty,
                Series = series,
                Stats = stats,
                XLabels = v.TryGetProperty("x_labels", out var xl) && xl.ValueKind == JsonValueKind.Array
                    ? xl.EnumerateArray().Take(500).Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.ToString()).ToList()
                    : null,
                YMax = Num(v, "y_max") is double ym && ym > 0 ? ym : null
            };
        }

        public string FormatY(double y) => YFormat switch
        {
            "bps" => UiNumberFormat.Scaled(y, 1000, ["bps", "Kbps", "Mbps", "Gbps"]),
            "Bps" => UiNumberFormat.Scaled(y, 1024, ["B/s", "KB/s", "MB/s", "GB/s"]),
            _ => $"{UiNumberFormat.Number(y)} {YUnit}".TrimEnd()
        };

        // 非对象元素（插件下发了错误格式）按缺省字段处理，不抛异常
        private static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        private static double? Num(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;

        private static Color? ParseColor(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;
            var s = hex.Trim().TrimStart('#');
            if (s.Length == 6) s = "FF" + s;
            return s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb)
                ? Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb)
                : null;
        }
    }
}
