using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// <c>canvas</c> 自绘画布（<see cref="UiFeatures.Canvas"/>）：插件给出逻辑坐标系（<c>width</c> × <c>height</c>）里的矢量形状，
/// 宿主等比缩放居中绘制，并把点击 / 拖动 / 右键菜单回传插件。格式见《插件开发规范》4.11 节：
/// <code>
/// { width, height, background?, max_height?, menu?,
///   shapes: [
///     { type: "rect",   id?, x, y, w, h, radius?, fill?, stroke?, stroke_width?, opacity?, dash?, tip?, draggable?, menu? },
///     { type: "circle", id?, x, y, r, ... },                                   // x, y 为圆心
///     { type: "line",   id?, points: [[x, y], ...] | x1, y1, x2, y2, stroke?, stroke_width?, dash?, arrow? },
///     { type: "text",   id?, x, y, text, size?, color?, align?: left|center|right, bold? },
///     { type: "image",  id?, x, y, w, h, src: base64 | "asset:id", radius?, opacity? } ] }
/// </code>
/// 事件（<c>key</c> 为控件 key）：点击带 id 的形状回传 <c>click</c>（row_id，value 为 <c>{ x, y }</c> 逻辑坐标）；点击空白处 row_id 为空；
/// <c>draggable</c> 的形状由宿主跟手拖动，松开后回传 <c>drag_end</c>（value 为新的 <c>{ x, y }</c>）；右键带 <c>menu</c> 的形状（或画布 <c>menu</c>）弹出菜单，
/// 选中后回传 <c>menu</c>（value 为菜单项 id）。最多 2000 个形状。
/// </summary>
internal sealed class PluginCanvasView : Control
{
    public const int MaxShapes = 2000;
    private const double DragThreshold = 3;

    private static readonly Color DefaultBackground = Color.FromArgb(255, 17, 17, 20);
    private static readonly Color DefaultStroke = Color.FromArgb(255, 156, 163, 175);
    private static readonly Color DefaultText = Color.FromArgb(255, 229, 231, 235);

    private readonly string _pluginId;
    private readonly bool _fill;
    private readonly Action<string, string?, JsonElement?> _raise;
    private readonly Dictionary<string, Bitmap?> _images = new(StringComparer.Ordinal);

    private List<CanvasShape> _shapes = [];
    private double _logicalWidth = 1000;
    private double _logicalHeight = 600;
    private double? _maxHeight;
    private Color _background = DefaultBackground;
    private JsonElement? _menu;

    private CanvasShape? _pressed;
    private Point _pressPoint;
    private Point _pressOrigin;
    private bool _dragging;
    private CanvasShape? _hover;

    public PluginCanvasView(string pluginId, bool fill, JsonElement? initial, Action<string, string?, JsonElement?> raise)
    {
        _pluginId = pluginId;
        _fill = fill;
        _raise = raise;
        ClipToBounds = true;
        Focusable = false;
        if (initial is { } v) Update(v);
    }

    /// <summary>当前形状（测试用）。</summary>
    internal IReadOnlyList<CanvasShape> Shapes => _shapes;

    /// <summary>已解码的图片数（测试用）。</summary>
    internal int LoadedImages => _images.Values.Count(b => b is not null);

    public void Update(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) return;
        _logicalWidth = Num(v, "width") is > 0 and var w ? w : 1000;
        _logicalHeight = Num(v, "height") is > 0 and var h ? h : 600;
        _maxHeight = Num(v, "max_height") is > 0 and var mh ? mh : null;
        _background = ParseColor(Str(v, "background")) ?? DefaultBackground;
        _menu = v.TryGetProperty("menu", out var m) && m.ValueKind == JsonValueKind.Array ? m.Clone() : null;

        var shapes = new List<CanvasShape>();
        if (v.TryGetProperty("shapes", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in arr.EnumerateArray())
            {
                if (shapes.Count >= MaxShapes) break;
                if (CanvasShape.Parse(s) is { } shape) shapes.Add(shape);
            }
        }
        // 正在拖动的形状保持跟手位置，不被刷新拉回
        if (_dragging && _pressed?.Id is { } dragId && shapes.FirstOrDefault(s => s.Id == dragId) is { } same)
        {
            same.X = _pressed.X;
            same.Y = _pressed.Y;
            _pressed = same;
        }
        _shapes = shapes;
        _hover = null;
        LoadImages();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void LoadImages()
    {
        var wanted = _shapes.Where(s => s.Type == "image" && !string.IsNullOrEmpty(s.Src)).Select(s => s.Src!).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _images.Keys.Where(k => !wanted.Contains(k)).ToList()) _images.Remove(stale);
        foreach (var src in wanted)
        {
            if (_images.ContainsKey(src)) continue;
            _images[src] = null;
            Load(src);
            if (UiAssetRef.TryParse(src, out var assetId))
            {
                PluginAssetStore.Shared.Bind(_pluginId, assetId, this, ReloadAssets);
            }
        }
    }

    private void ReloadAssets()
    {
        foreach (var src in _images.Keys.Where(k => UiAssetRef.TryParse(k, out _)).ToList()) Load(src);
    }

    private void Load(string src)
    {
        var task = DeclarativePluginRenderer.LoadImageSourceAsync(_pluginId, src, 0);
        void Apply(Bitmap? bmp)
        {
            if (!_images.ContainsKey(src)) return;
            _images[src] = bmp;
            InvalidateVisual();
        }
        if (task.IsCompleted)
        {
            Apply(task.IsCompletedSuccessfully ? task.Result : null);
            return;
        }
        task.ContinueWith(t =>
        {
            var bmp = t.IsCompletedSuccessfully ? t.Result : null;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => Apply(bmp));
        }, TaskScheduler.Default);
    }

    // ---------------- 布局与坐标 ----------------

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 480 : availableSize.Width;
        double natural = w * _logicalHeight / _logicalWidth;
        if (_fill && !double.IsInfinity(availableSize.Height)) return new Size(w, Math.Max(160, availableSize.Height));
        double max = _maxHeight ?? 560;
        return new Size(w, Math.Clamp(natural, 120, Math.Max(120, max)));
    }

    /// <summary>逻辑坐标到控件坐标的缩放与偏移（等比缩放、居中）。</summary>
    internal (double Scale, double OffsetX, double OffsetY) Transform()
    {
        var b = Bounds;
        double s = Math.Min(b.Width / _logicalWidth, b.Height / _logicalHeight);
        if (s <= 0 || double.IsNaN(s)) s = 1;
        return (s, (b.Width - _logicalWidth * s) / 2, (b.Height - _logicalHeight * s) / 2);
    }

    internal Point ToLogical(Point p)
    {
        var (s, ox, oy) = Transform();
        return new Point((p.X - ox) / s, (p.Y - oy) / s);
    }

    // ---------------- 绘制 ----------------

    public override void Render(DrawingContext context)
    {
        var b = new Rect(Bounds.Size);
        context.DrawRectangle(new SolidColorBrush(_background), null, b, 6, 6);
        var (s, ox, oy) = Transform();
        using var _ = context.PushTransform(Matrix.CreateScale(s, s) * Matrix.CreateTranslation(ox, oy));
        foreach (var shape in _shapes) DrawShape(context, shape, s);
    }

    private void DrawShape(DrawingContext ctx, CanvasShape sh, double scale)
    {
        using var _ = ctx.PushOpacity(Math.Clamp(sh.Opacity, 0, 1));
        IBrush? fill = sh.Fill is { } f ? new SolidColorBrush(f) : null;
        IPen? pen = sh.Stroke is { } st || sh.Type == "line"
            ? new Pen(new SolidColorBrush(sh.Stroke ?? DefaultStroke), sh.StrokeWidth, sh.Dash is { Count: > 0 } d ? new DashStyle(d.Select(x => x / Math.Max(0.1, sh.StrokeWidth)), 0) : null, PenLineCap.Round, PenLineJoin.Round)
            : null;
        bool hovered = ReferenceEquals(sh, _hover) && sh.Interactive;

        switch (sh.Type)
        {
            case "rect":
                ctx.DrawRectangle(fill, pen, new Rect(sh.X, sh.Y, sh.W, sh.H), sh.Radius, sh.Radius);
                if (hovered) ctx.DrawRectangle(null, new Pen(Brushes.White, 1.5 / scale), new Rect(sh.X, sh.Y, sh.W, sh.H).Inflate(2 / scale), sh.Radius, sh.Radius);
                break;
            case "circle":
                ctx.DrawEllipse(fill, pen, new Point(sh.X, sh.Y), sh.R, sh.R);
                if (hovered) ctx.DrawEllipse(null, new Pen(Brushes.White, 1.5 / scale), new Point(sh.X, sh.Y), sh.R + 2 / scale, sh.R + 2 / scale);
                break;
            case "line":
                if (sh.Points.Count < 2 || pen is null) break;
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    g.BeginFigure(sh.Points[0], false);
                    for (int i = 1; i < sh.Points.Count; i++) g.LineTo(sh.Points[i]);
                    g.EndFigure(false);
                }
                ctx.DrawGeometry(null, pen, geo);
                if (sh.Arrow) DrawArrow(ctx, sh.Points[^2], sh.Points[^1], sh.Stroke ?? DefaultStroke, sh.StrokeWidth);
                break;
            case "text":
                var ft = sh.Format();
                ctx.DrawText(ft, sh.TextOrigin(ft));
                break;
            case "image":
                var rect = new Rect(sh.X, sh.Y, sh.W, sh.H);
                if (sh.Src is { } src && _images.TryGetValue(src, out var bmp) && bmp is not null)
                {
                    using (ctx.PushClip(new RoundedRect(rect, sh.Radius)))
                    {
                        ctx.DrawImage(bmp, new Rect(bmp.Size), rect);
                    }
                }
                else
                {
                    ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(255, 34, 34, 40)), null, rect, sh.Radius, sh.Radius);
                }
                if (pen is not null) ctx.DrawRectangle(null, pen, rect, sh.Radius, sh.Radius);
                if (hovered) ctx.DrawRectangle(null, new Pen(Brushes.White, 1.5 / scale), rect.Inflate(2 / scale), sh.Radius, sh.Radius);
                break;
        }
    }

    private static void DrawArrow(DrawingContext ctx, Point from, Point to, Color color, double width)
    {
        var dir = to - from;
        double len = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
        if (len < 0.001) return;
        var u = new Vector(dir.X / len, dir.Y / len);
        double size = Math.Max(6, width * 3.5);
        var basePt = to - u * size;
        var n = new Vector(-u.Y, u.X) * (size * 0.55);
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(to, true);
            g.LineTo(basePt + n);
            g.LineTo(basePt - n);
            g.EndFigure(true);
        }
        ctx.DrawGeometry(new SolidColorBrush(color), null, geo);
    }

    // ---------------- 交互 ----------------

    /// <summary>逻辑坐标处最上层的可交互形状（带 id）。</summary>
    internal CanvasShape? HitTestShape(Point logical)
    {
        double tolerance = 5 / Transform().Scale;
        for (int i = _shapes.Count - 1; i >= 0; i--)
        {
            var sh = _shapes[i];
            if (sh.Interactive && sh.Contains(logical, tolerance)) return sh;
        }
        return null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        if (_pressed is { Draggable: true } drag && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var delta = pos - _pressPoint;
            if (!_dragging && Math.Abs(delta.X) + Math.Abs(delta.Y) >= DragThreshold) _dragging = true;
            if (_dragging)
            {
                double s = Transform().Scale;
                drag.MoveTo(_pressOrigin.X + delta.X / s, _pressOrigin.Y + delta.Y / s, _logicalWidth, _logicalHeight);
                InvalidateVisual();
            }
            return;
        }

        var hit = HitTestShape(ToLogical(pos));
        if (!ReferenceEquals(hit, _hover))
        {
            _hover = hit;
            Cursor = hit is null ? Cursor.Default : new Cursor(hit.Draggable ? StandardCursorType.SizeAll : StandardCursorType.Hand);
            ToolTip.SetTip(this, hit?.Tip);
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover is not null && !_dragging)
        {
            _hover = null;
            ToolTip.SetTip(this, null);
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        var logical = ToLogical(point.Position);
        var hit = HitTestShape(logical);
        if (point.Properties.IsRightButtonPressed)
        {
            var menu = hit is not null ? hit.Menu : _menu;
            if (menu is { } items) OpenMenu(items, hit?.Id);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        _pressed = hit;
        _pressPoint = point.Position;
        _pressOrigin = hit is null ? default : new Point(hit.X, hit.Y);
        _dragging = false;
        if (hit?.Draggable == true) e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        var pressed = _pressed;
        bool dragged = _dragging;
        _pressed = null;
        _dragging = false;
        e.Pointer.Capture(null);
        if (dragged && pressed is not null)
        {
            _raise("drag_end", pressed.Id, JsonSerializer.SerializeToElement(new { x = Math.Round(pressed.X, 2), y = Math.Round(pressed.Y, 2) }));
            return;
        }
        var logical = ToLogical(e.GetPosition(this));
        if (pressed is not null && !ReferenceEquals(HitTestShape(logical), pressed)) return;
        _raise("click", pressed?.Id, JsonSerializer.SerializeToElement(new { x = Math.Round(logical.X, 2), y = Math.Round(logical.Y, 2) }));
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    private void OpenMenu(JsonElement items, string? shapeId)
    {
        var popup = new ContextMenu { Placement = PlacementMode.Pointer };
        foreach (var mi in ScreenLayoutView.BuildMenuItems(items, id =>
        {
            popup.Close();
            _raise("menu", shapeId, JsonSerializer.SerializeToElement(id));
        }))
        {
            popup.Items.Add(mi);
        }
        if (popup.Items.Count > 0) popup.Open(this);
    }

    // ---------------- 形状 ----------------

    internal sealed class CanvasShape
    {
        public string Type { get; init; } = "rect";
        public string? Id { get; init; }
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; init; }
        public double H { get; init; }
        public double R { get; init; }
        public double Radius { get; init; }
        public List<Point> Points { get; private set; } = [];
        public Color? Fill { get; init; }
        public Color? Stroke { get; init; }
        public double StrokeWidth { get; init; } = 1.5;
        public List<double>? Dash { get; init; }
        public bool Arrow { get; init; }
        public double Opacity { get; init; } = 1;
        public string? Text { get; init; }
        public double Size { get; init; } = 14;
        public Color? Color { get; init; }
        public string Align { get; init; } = "left";
        public bool Bold { get; init; }
        public string? Src { get; init; }
        public string? Tip { get; init; }
        public bool Draggable { get; init; }
        public JsonElement? Menu { get; init; }

        public bool Interactive => !string.IsNullOrEmpty(Id);

        public static CanvasShape? Parse(JsonElement s)
        {
            if (s.ValueKind != JsonValueKind.Object) return null;
            string type = (Str(s, "type") ?? "").ToLowerInvariant();
            if (type is not ("rect" or "circle" or "line" or "text" or "image")) return null;
            var shape = new CanvasShape
            {
                Type = type,
                Id = Str(s, "id") is { Length: > 0 } id ? id : null,
                X = Num(s, "x") ?? 0,
                Y = Num(s, "y") ?? 0,
                W = Math.Max(0, Num(s, "w") ?? 0),
                H = Math.Max(0, Num(s, "h") ?? 0),
                R = Math.Max(0, Num(s, "r") ?? 0),
                Radius = Math.Max(0, Num(s, "radius") ?? 0),
                Fill = ParseColor(Str(s, "fill")),
                Stroke = ParseColor(Str(s, "stroke")),
                StrokeWidth = Math.Clamp(Num(s, "stroke_width") ?? 1.5, 0.1, 40),
                Dash = s.TryGetProperty("dash", out var d) && d.ValueKind == JsonValueKind.Array
                    ? d.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => Math.Max(0.1, x.GetDouble())).Take(8).ToList()
                    : null,
                Arrow = s.TryGetProperty("arrow", out var a) && a.ValueKind == JsonValueKind.True,
                Opacity = Num(s, "opacity") ?? 1,
                Text = Str(s, "text"),
                Size = Math.Clamp(Num(s, "size") ?? 14, 4, 200),
                Color = ParseColor(Str(s, "color")),
                Align = Str(s, "align") is "center" or "right" ? Str(s, "align")! : "left",
                Bold = s.TryGetProperty("bold", out var bo) && bo.ValueKind == JsonValueKind.True,
                Src = Str(s, "src"),
                Tip = Str(s, "tip"),
                Draggable = s.TryGetProperty("draggable", out var dr) && dr.ValueKind == JsonValueKind.True,
                Menu = s.TryGetProperty("menu", out var m) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() > 0 ? m.Clone() : null
            };
            if (type == "line")
            {
                var pts = new List<Point>();
                if (s.TryGetProperty("points", out var pa) && pa.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pa.EnumerateArray().Take(1000))
                    {
                        if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2 && p[0].ValueKind == JsonValueKind.Number && p[1].ValueKind == JsonValueKind.Number)
                            pts.Add(new Point(p[0].GetDouble(), p[1].GetDouble()));
                    }
                }
                else if (Num(s, "x1") is { } x1 && Num(s, "y1") is { } y1 && Num(s, "x2") is { } x2 && Num(s, "y2") is { } y2)
                {
                    pts.Add(new Point(x1, y1));
                    pts.Add(new Point(x2, y2));
                }
                shape.Points = pts;
                if (pts.Count > 0)
                {
                    shape.X = pts[0].X;
                    shape.Y = pts[0].Y;
                }
            }
            return shape;
        }

        /// <summary>拖动到新位置（限制在画布范围内；线条整体平移）。</summary>
        public void MoveTo(double x, double y, double maxW, double maxH)
        {
            double nx = Math.Clamp(x, -W / 2, maxW - W / 2);
            double ny = Math.Clamp(y, -H / 2, maxH - H / 2);
            if (Type == "line")
            {
                var d = new Vector(nx - X, ny - Y);
                Points = Points.Select(p => p + d).ToList();
            }
            X = nx;
            Y = ny;
        }

        public FormattedText Format() => new(
            Text ?? string.Empty,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, Bold ? FontWeight.SemiBold : FontWeight.Normal),
            Size,
            new SolidColorBrush(Color ?? DefaultText));

        /// <summary>文字左上角：x 为对齐点（left / center / right），y 为文字垂直中心。</summary>
        public Point TextOrigin(FormattedText ft)
        {
            double left = Align switch
            {
                "center" => X - ft.Width / 2,
                "right" => X - ft.Width,
                _ => X
            };
            return new Point(left, Y - ft.Height / 2);
        }

        public bool Contains(Point p, double tolerance)
        {
            switch (Type)
            {
                case "rect":
                case "image":
                    return new Rect(X, Y, W, H).Inflate(tolerance / 2).Contains(p);
                case "circle":
                    double dx = p.X - X, dy = p.Y - Y;
                    return dx * dx + dy * dy <= (R + tolerance / 2) * (R + tolerance / 2);
                case "text":
                    var ft = Format();
                    return new Rect(TextOrigin(ft), new Size(ft.Width, ft.Height)).Inflate(tolerance / 2).Contains(p);
                case "line":
                    double limit = Math.Max(tolerance, StrokeWidth / 2 + tolerance / 2);
                    for (int i = 1; i < Points.Count; i++)
                    {
                        if (DistanceToSegment(p, Points[i - 1], Points[i]) <= limit) return true;
                    }
                    return false;
            }
            return false;
        }

        private static double DistanceToSegment(Point p, Point a, Point b)
        {
            var ab = b - a;
            double len2 = ab.X * ab.X + ab.Y * ab.Y;
            double t = len2 <= 0 ? 0 : Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / len2, 0, 1);
            var c = new Point(a.X + ab.X * t, a.Y + ab.Y * t);
            return Math.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y));
        }
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static double? Num(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static Color? ParseColor(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Avalonia.Media.Color.TryParse(value.Trim(), out var c) ? c : null;
}
