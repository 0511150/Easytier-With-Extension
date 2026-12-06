using System.Text.Json;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.Contracts.Models;
using Path = Avalonia.Controls.Shapes.Path;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 声明式 UI 的 <c>screen_layout</c> 组件：多台设备的显示器排列画布（主程序 ≥ 1.4.0），格式见《插件开发规范》4.5 节。
/// 同一 group 的显示器整体拖动；拖动时边缘轻微吸附且不允许重叠，松手时若不与其他组相邻则自动贴到最近的边。
/// 拖动中与其他组相接的边显示绿色连接条（淡入），松手后停留片刻淡出。
/// 点击回传 <c>select</c>（value 为显示器 id），拖动结束回传 <c>move</c>（value 为 <c>{ group, dx, dy }</c>，单位与 x/y 相同），
/// 右键回传 <c>context</c>（value 为显示器 id，<see cref="UiFeatures.ScreenLayoutContext"/>）。
/// value 带 <c>pointer: { id, x, y }</c> 时在该显示器内的相对位置（0~1）画鼠标指针（<see cref="UiFeatures.ScreenLayoutPointer"/>），
/// 只有指针变化时只移动指针、不重建显示器矩形。
/// </summary>
internal sealed class ScreenLayoutView
{
    private const double MinAutoHeight = 260;
    private const double MaxAutoHeight = 460;
    private const double AutoHeightRatio = 0.42;
    private const double DragStartPixels = 4;
    private const double DotSpacing = 22;

    private static readonly Color CanvasBackground = Color.FromArgb(255, 30, 30, 34);
    private static readonly Color CanvasBorder = Color.FromArgb(255, 46, 46, 53);
    private static readonly Color DotColor = Color.FromArgb(255, 58, 58, 66);
    private static readonly Color TextPrimary = Color.FromArgb(255, 243, 244, 246);
    private static readonly Color TextSecondary = Color.FromArgb(255, 156, 163, 175);

    // 磁吸连接处：拖动中相接的边显示绿色条（淡入），松手后停留片刻淡出
    private static readonly Color EdgeColor = Color.FromArgb(255, 34, 197, 94);
    private const double EdgeThickness = 5;
    private static readonly TimeSpan EdgeFade = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan EdgeLinger = TimeSpan.FromMilliseconds(700);
    private readonly List<Border> _edgeBars = [];
    private int _edgeGeneration;

    private readonly Func<string, JsonElement, Task> _raise;
    private readonly Grid _host;
    private readonly Canvas _canvas;
    private readonly Path _dots;
    private readonly TextBlock _placeholder;
    private readonly Dictionary<string, Control> _tiles = new(StringComparer.Ordinal);

    private List<ScreenModel> _screens = [];
    private string? _selected;
    private ScreenLayoutPointer? _pointer;
    private Path? _pointerGlyph;
    private string? _lastRaw;
    private JsonElement? _pending;
    private DragState? _drag;
    private Cursor? _moveCursor;
    private Cursor? _handCursor;

    // 视图变换：画布坐标 = 偏移 + 布局坐标 × 比例
    private ScreenLayoutTransform _transform = new(0.1, 0, 0);

    public Control Root { get; }

    /// <param name="fill">位于填充分组：高度随可用空间撑满（不低于 <see cref="MinAutoHeight"/>），不按宽度计算。</param>
    public ScreenLayoutView(UiItem item, JsonElement? initial, Func<string, JsonElement, Task> raise, bool fill = false)
    {
        _raise = raise;
        _canvas = new Canvas();
        _dots = new Path { Fill = new SolidColorBrush(DotColor), IsHitTestVisible = false };
        _placeholder = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.Placeholder) ? Tr("暂无显示器", "No displays") : item.Placeholder,
            FontSize = 13,
            Foreground = new SolidColorBrush(TextSecondary),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        bool fixedHeight = !fill && item.Max is > 120;
        _host = new Grid { ClipToBounds = true };
        if (fill) _host.MinHeight = MinAutoHeight;
        else _host.Height = fixedHeight ? item.Max!.Value : MinAutoHeight;
        _host.Children.Add(_dots);
        _host.Children.Add(_canvas);
        _host.Children.Add(_placeholder);
        _host.SizeChanged += (_, _) =>
        {
            RebuildDots();
            if (_drag is null)
            {
                Fit();
                Redraw();
            }
        };

        // 背景画在圆角 Border 上并按圆角裁剪，显示器靠近边缘时不会盖住圆角
        var root = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(CanvasBackground),
            BorderBrush = new SolidColorBrush(CanvasBorder),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = _host
        };
        Root = root;
        if (!fixedHeight && !fill)
        {
            // 未指定 max 时高度随宽度变化，宽窗口下排列不至于太小
            root.SizeChanged += (_, e) =>
            {
                double h = Math.Clamp(e.NewSize.Width * AutoHeightRatio, MinAutoHeight, MaxAutoHeight);
                if (Math.Abs(_host.Height - h) > 1) _host.Height = h;
            };
        }

        if (initial is { } v) Update(v);
    }

    public void Update(JsonElement value)
    {
        // 拖动过程中先不刷新，松手后由插件按新位置重新下发
        if (_drag is not null)
        {
            _pending = value.Clone();
            return;
        }

        // 指针单独比较：只有指针变化时只移动指针（插件可能按十几赫兹刷新）
        var pointer = ParsePointer(value);
        string raw = StructureKey(value);
        // 指针出现 / 消失时矩形内的固定指针图标也要随之隐藏 / 显示，需要重建
        if (raw == _lastRaw && (pointer is null) == (_pointer is null))
        {
            if (pointer != _pointer)
            {
                _pointer = pointer;
                PlacePointer();
            }
            return;
        }
        _lastRaw = raw;

        (_screens, _selected) = Parse(value);
        _pointer = pointer;
        Fit();
        Redraw();
    }

    /// <summary>当前的指针位置（测试用）。</summary>
    internal ScreenLayoutPointer? Pointer => _pointer;

    /// <summary>指针图标在画布上的位置（指针热点，测试用）；没有显示指针时为 null。</summary>
    internal Point? PointerCanvasPosition =>
        _pointerGlyph is { IsVisible: true } g ? new Point(Canvas.GetLeft(g), Canvas.GetTop(g)) : null;

    /// <summary>当前的视图变换（测试用）。</summary>
    internal ScreenLayoutTransform Transform => _transform;

    /// <summary>当前选中的显示器 id（测试用）。</summary>
    internal string? SelectedId => _selected;

    /// <summary>显示器在画布上的矩形控件（测试用）。</summary>
    internal Control? GetTile(string id) => _tiles.TryGetValue(id, out var tile) ? tile : null;

    /// <summary>显示器当前的布局坐标（测试用）。</summary>
    internal (double X, double Y)? GetScreenPosition(string id) =>
        _screens.FirstOrDefault(s => s.Id == id) is { } s ? (s.X, s.Y) : null;

    /// <summary>是否正在拖动（测试用）。</summary>
    internal bool IsDragging => _drag is not null;

    // ---------------- 解析 ----------------

    /// <summary>除 <c>pointer</c> 以外的内容（selected 与 screens），用于判断是否需要重建矩形。</summary>
    private static string StructureKey(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) return v.GetRawText();
        string sel = v.TryGetProperty("selected", out var s) ? s.GetRawText() : string.Empty;
        string screens = v.TryGetProperty("screens", out var arr) ? arr.GetRawText() : string.Empty;
        return sel + "\u001f" + screens;
    }

    /// <summary>解析 <c>pointer: { id, x, y }</c>；x / y 截到 0~1，缺失或无效时为 null。</summary>
    internal static ScreenLayoutPointer? ParsePointer(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty("pointer", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        if (!p.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(id.GetString())) return null;
        if (!TryNum(p, "x", out double x) || !TryNum(p, "y", out double y)) return null;
        return new ScreenLayoutPointer(id.GetString()!, Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));

        static bool TryNum(JsonElement o, string k, out double d)
        {
            d = 0;
            return o.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out d) && double.IsFinite(d);
        }
    }

    private static (List<ScreenModel> Screens, string? Selected) Parse(JsonElement v)
    {
        var list = new List<ScreenModel>();
        string? selected = null;
        if (v.ValueKind != JsonValueKind.Object) return (list, selected);

        if (v.TryGetProperty("selected", out var sel) && sel.ValueKind == JsonValueKind.String) selected = sel.GetString();
        if (!v.TryGetProperty("screens", out var arr) || arr.ValueKind != JsonValueKind.Array) return (list, selected);

        foreach (var s in arr.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object) continue;
            var m = new ScreenModel
            {
                Id = Str(s, "id"),
                Number = Str(s, "number"),
                Title = Str(s, "title"),
                Subtitle = Str(s, "subtitle"),
                Tone = Str(s, "tone"),
                X = Num(s, "x"),
                Y = Num(s, "y"),
                W = Num(s, "w"),
                H = Num(s, "h"),
                Active = s.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True,
                Locked = s.TryGetProperty("locked", out var l) && l.ValueKind == JsonValueKind.True,
                Menu = s.TryGetProperty("menu", out var menu) && menu.ValueKind == JsonValueKind.Array && menu.GetArrayLength() > 0 ? menu.Clone() : null
            };
            m.Group = s.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() ?? m.Id : m.Id;
            if (string.IsNullOrEmpty(m.Id) || m.W <= 0 || m.H <= 0) continue;
            list.Add(m);
        }
        return (list, selected);

        static string Str(JsonElement o, string k) =>
            o.TryGetProperty(k, out var p) ? p.ValueKind switch
            {
                JsonValueKind.String => p.GetString() ?? string.Empty,
                JsonValueKind.Number => p.GetRawText(),
                _ => string.Empty
            } : string.Empty;

        static double Num(JsonElement o, string k) =>
            o.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d) && double.IsFinite(d) ? d : 0;
    }

    // ---------------- 绘制 ----------------

    private void Fit()
    {
        if (ScreenLayoutMath.Fit(_screens.Select(s => s.Box).ToList(), _host.Bounds.Width, _host.Bounds.Height) is { } t)
        {
            _transform = t;
        }
    }

    private void RebuildDots()
    {
        double w = _host.Bounds.Width, h = _host.Bounds.Height;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (double y = DotSpacing / 2; y < h; y += DotSpacing)
            {
                for (double x = DotSpacing / 2; x < w; x += DotSpacing)
                {
                    ctx.BeginFigure(new Point(x - 1, y - 1), isFilled: true);
                    ctx.LineTo(new Point(x + 1, y - 1));
                    ctx.LineTo(new Point(x + 1, y + 1));
                    ctx.LineTo(new Point(x - 1, y + 1));
                    ctx.EndFigure(isClosed: true);
                }
            }
        }
        _dots.Data = geometry;
    }

    private void Redraw()
    {
        _canvas.Children.Clear();
        _tiles.Clear();
        _placeholder.IsVisible = _screens.Count == 0;

        // 选中项最后绘制，保证粗边框不被相邻显示器遮住
        foreach (var s in _screens.OrderBy(s => s.Id == _selected ? 1 : 0))
        {
            var tile = CreateTile(s);
            _tiles[s.Id] = tile;
            _canvas.Children.Add(tile);
            PlaceTile(tile, s.X, s.Y);
        }

        // 连接处的绿色条画在矩形之上（松手后重绘时保留，由 ShowEdges 重新定位）
        foreach (var bar in _edgeBars) _canvas.Children.Add(bar);

        // 精确指针画在所有矩形之上
        _pointerGlyph = null;
        PlacePointer();
    }

    /// <summary>按 <see cref="_pointer"/> 放置指针图标（拖动中跟随所在组的位移）。</summary>
    private void PlacePointer()
    {
        var screen = _pointer is { } ptr ? _screens.FirstOrDefault(s => s.Id == ptr.Id) : null;
        if (screen is null || _pointer is not { } p)
        {
            if (_pointerGlyph is not null) _pointerGlyph.IsVisible = false;
            return;
        }

        double size = Math.Min(Math.Max(screen.W * _transform.Scale, 6), Math.Max(screen.H * _transform.Scale, 6));
        double glyphHeight = Math.Clamp(size * 0.13, 12, 22);
        if (_pointerGlyph is null || Math.Abs(_pointerGlyph.Tag is double h ? h - glyphHeight : 1) > 0.5)
        {
            if (_pointerGlyph is not null) _canvas.Children.Remove(_pointerGlyph);
            _pointerGlyph = CreateCursorGlyph(glyphHeight);
            _pointerGlyph.Tag = glyphHeight;
            _canvas.Children.Add(_pointerGlyph);
        }

        double dx = 0, dy = 0;
        if (_drag is { Moving: true } d && d.Group == screen.Group)
        {
            dx = d.Dx;
            dy = d.Dy;
        }
        var at = _transform.ToCanvas(screen.X + dx + p.X * screen.W, screen.Y + dy + p.Y * screen.H);
        Canvas.SetLeft(_pointerGlyph, at.X);
        Canvas.SetTop(_pointerGlyph, at.Y);
        _pointerGlyph.IsVisible = true;
    }

    /// <summary>当前显示的连接处绿色条（测试用）。</summary>
    internal IReadOnlyList<Border> EdgeBars => _edgeBars;

    /// <summary>
    /// 在相接的边上显示绿色条：新出现的条淡入，不再相接的条立即移除。
    /// <paramref name="lingerThenFade"/> 时（松手后）停留片刻再淡出移除。
    /// </summary>
    private void ShowEdges(IReadOnlyList<ScreenLayoutEdge> edges, bool lingerThenFade = false)
    {
        int generation = ++_edgeGeneration;
        while (_edgeBars.Count > edges.Count)
        {
            _canvas.Children.Remove(_edgeBars[^1]);
            _edgeBars.RemoveAt(_edgeBars.Count - 1);
        }
        for (int i = 0; i < edges.Count; i++)
        {
            if (i >= _edgeBars.Count)
            {
                var created = new Border
                {
                    Background = new SolidColorBrush(EdgeColor),
                    CornerRadius = new CornerRadius(EdgeThickness / 2),
                    IsHitTestVisible = false,
                    Opacity = 0,
                    Transitions = [new DoubleTransition { Property = Visual.OpacityProperty, Duration = EdgeFade }]
                };
                _edgeBars.Add(created);
                _canvas.Children.Add(created);
                // 加入画布后再改不透明度，才会播放淡入
                Dispatcher.UIThread.Post(() => { if (_edgeBars.Contains(created)) created.Opacity = 1; }, DispatcherPriority.Background);
            }
            var bar = _edgeBars[i];
            var e = edges[i];
            var p1 = _transform.ToCanvas(e.X1, e.Y1);
            var p2 = _transform.ToCanvas(e.X2, e.Y2);
            bool vertical = Math.Abs(e.X1 - e.X2) < 1e-9;
            bar.Width = vertical ? EdgeThickness : Math.Abs(p2.X - p1.X);
            bar.Height = vertical ? Math.Abs(p2.Y - p1.Y) : EdgeThickness;
            Canvas.SetLeft(bar, vertical ? p1.X - EdgeThickness / 2 : Math.Min(p1.X, p2.X));
            Canvas.SetTop(bar, vertical ? Math.Min(p1.Y, p2.Y) : p1.Y - EdgeThickness / 2);
        }

        if (lingerThenFade && _edgeBars.Count > 0)
        {
            After(EdgeLinger, () =>
            {
                if (generation != _edgeGeneration) return;
                foreach (var bar in _edgeBars) bar.Opacity = 0;
                After(EdgeFade, () =>
                {
                    if (generation != _edgeGeneration) return;
                    foreach (var bar in _edgeBars) _canvas.Children.Remove(bar);
                    _edgeBars.Clear();
                });
            });
        }

        static void After(TimeSpan delay, Action action) =>
            _ = Task.Delay(delay).ContinueWith(_ => Dispatcher.UIThread.Post(action), TaskScheduler.Default);
    }

    private void PlaceTile(Control tile, double x, double y)
    {
        var p = _transform.ToCanvas(x, y);
        Canvas.SetLeft(tile, p.X);
        Canvas.SetTop(tile, p.Y);
    }

    private Control CreateTile(ScreenModel s)
    {
        bool selected = s.Id == _selected;
        var (border, borderSelected, fill) = ToneColors(s.Tone);
        double scale = _transform.Scale;
        double w = Math.Max(s.W * scale, 6), h = Math.Max(s.H * scale, 6);
        double size = Math.Min(w, h);

        // 原版用带边框的 Grid；Avalonia 的 Grid 没有边框属性，改为 Border 包一层 Grid（子元素同样位于边框内侧）
        var content = new Grid();
        var tile = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(Math.Min(6, size / 6)),
            Background = new SolidColorBrush(fill),
            BorderBrush = new SolidColorBrush(selected ? borderSelected : border),
            BorderThickness = new Thickness(selected ? 3 : 1.5),
            Cursor = s.Locked ? HandCursor : MoveCursor,
            Child = content
        };

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 1,
            IsHitTestVisible = false
        };
        double maxTextWidth = Math.Max(w - 12, 10);
        if (!string.IsNullOrEmpty(s.Number) && size >= 22)
        {
            stack.Children.Add(Text(s.Number, Math.Clamp(size * 0.26, 11, 38), FontWeight.Bold, TextPrimary, maxTextWidth));
        }
        if (!string.IsNullOrEmpty(s.Title) && h >= 64 && w >= 70)
        {
            stack.Children.Add(Text(s.Title, Math.Clamp(size * 0.105, 10.5, 17), FontWeight.Normal, TextPrimary, maxTextWidth));
        }
        if (!string.IsNullOrEmpty(s.Subtitle) && h >= 92 && w >= 90)
        {
            stack.Children.Add(Text(s.Subtitle, Math.Clamp(size * 0.08, 9.5, 13), FontWeight.Normal, TextSecondary, maxTextWidth));
        }
        content.Children.Add(stack);

        // 有精确指针时不再画矩形内固定位置的指针图标
        if (s.Active && _pointer is null && size >= 48)
        {
            var cursor = CreateCursorGlyph(Math.Clamp(size * 0.13, 12, 26));
            cursor.HorizontalAlignment = HorizontalAlignment.Left;
            cursor.VerticalAlignment = VerticalAlignment.Top;
            cursor.Margin = new Thickness(Math.Min(w * 0.7, w - 24), Math.Min(h * 0.72, h - 28), 0, 0);
            content.Children.Add(cursor);
        }

        tile.PointerPressed += (_, e) => OnPointerPressed(tile, s, e);
        tile.PointerMoved += (_, e) => OnPointerMoved(e);
        tile.PointerReleased += (_, e) => OnPointerReleased(tile, e.Pointer, e);
        tile.PointerCaptureLost += (_, e) => OnPointerReleased(tile, e.Pointer, e);
        return tile;
    }

    private Cursor MoveCursor => _moveCursor ??= new Cursor(StandardCursorType.SizeAll);

    private Cursor HandCursor => _handCursor ??= new Cursor(StandardCursorType.Hand);

    private static TextBlock Text(string text, double size, FontWeight weight, Color color, double maxWidth) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = new SolidColorBrush(color),
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxWidth = maxWidth,
        IsHitTestVisible = false
    };

    private static Path CreateCursorGlyph(double height)
    {
        // 标准箭头光标轮廓（以 20 为高度绘制后缩放）
        double k = height / 20;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, 0), isFilled: true);
            foreach (var (x, y) in new[] { (0.0, 17.0), (4.6, 13.2), (7.6, 19.6), (10.4, 18.4), (7.5, 12.1), (13.0, 12.1) })
            {
                ctx.LineTo(new Point(x * k, y * k));
            }
            ctx.EndFigure(isClosed: true);
        }
        return new Path
        {
            Data = geometry,
            Fill = new SolidColorBrush(Color.FromArgb(255, 245, 245, 245)),
            Stroke = new SolidColorBrush(Color.FromArgb(255, 20, 20, 24)),
            StrokeThickness = 1.2,
            IsHitTestVisible = false
        };
    }

    private static (Color Border, Color BorderSelected, Color Fill) ToneColors(string tone) => tone switch
    {
        "self" => (Color.FromArgb(255, 59, 130, 246), Color.FromArgb(255, 96, 165, 250), Color.FromArgb(255, 36, 48, 74)),
        "offline" => (Color.FromArgb(255, 82, 86, 96), Color.FromArgb(255, 156, 163, 175), Color.FromArgb(255, 40, 41, 46)),
        _ => (Color.FromArgb(255, 20, 160, 140), Color.FromArgb(255, 45, 212, 191), Color.FromArgb(255, 30, 56, 54))
    };

    // ---------------- 右键菜单 ----------------

    /// <summary>在鼠标处弹出显示器的右键菜单，选中后回传 <c>menu</c>（value 为 <c>{ screen, item }</c>）。</summary>
    private void ShowMenu(Control tile, string screenId, JsonElement menuJson)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        foreach (var item in BuildMenuItems(menuJson, itemId =>
        {
            menu.Close();
            _ = _raise("menu", JsonSerializer.SerializeToElement(new { screen = screenId, item = itemId }));
        }))
        {
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) return;
        menu.Open(tile);
    }

    /// <summary>
    /// 把插件给的菜单项转成 Avalonia 控件：<c>{ separator: true }</c> 为分隔线；带 <c>items</c> 的为子菜单；
    /// <c>checked</c> 显示勾选；<c>disabled</c> 或缺少 id 的项不可点（用作标题行）。
    /// </summary>
    private static readonly Color MenuHeaderColor = Color.FromArgb(255, 176, 181, 192);

    /// <summary>
    /// 菜单的一行摘要（用作菜单按钮的文字）：标题行 + 当前勾选的项，如“新分享默认给：所有人”；
    /// 没有勾选项时返回 null。
    /// </summary>
    internal static string? MenuSummary(JsonElement? items)
    {
        if (items is not { ValueKind: JsonValueKind.Array } arr) return null;
        string? header = null, chosen = null;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            string? label = e.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            if (string.IsNullOrWhiteSpace(label)) continue;
            bool hasId = e.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String;
            if (!hasId && header is null && chosen is null) header = label.Trim();
            if (hasId && chosen is null && e.TryGetProperty("checked", out var c) && c.ValueKind == JsonValueKind.True)
                chosen = label.Trim().TrimEnd('…', '.', '。').Trim();
        }
        if (chosen is null) return null;
        return header is null ? chosen : $"{header.TrimEnd('：', ':')}：{chosen}";
    }

    internal static List<Control> BuildMenuItems(JsonElement items, Action<string> onClick, int depth = 0)
    {
        var result = new List<Control>();
        if (items.ValueKind != JsonValueKind.Array || depth > 3) return result;
        foreach (var e in items.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            if (e.TryGetProperty("separator", out var sep) && sep.ValueKind == JsonValueKind.True)
            {
                // 不在开头、不连续出现
                if (result.Count > 0 && result[^1] is not Separator) result.Add(new Separator());
                continue;
            }
            string label = e.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? string.Empty : string.Empty;
            if (label.Length == 0) continue;
            string? id = e.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            bool disabled = e.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True;
            var mi = new MenuItem { Header = label };
            if (e.TryGetProperty("checked", out var c) && c.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                mi.ToggleType = MenuItemToggleType.Radio;
                mi.IsChecked = c.ValueKind == JsonValueKind.True;
            }
            if (e.TryGetProperty("items", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in BuildMenuItems(children, onClick, depth + 1)) mi.Items.Add(child);
                mi.IsEnabled = !disabled && mi.Items.Count > 0;
            }
            else if (id is null || disabled)
            {
                mi.IsEnabled = false;
                if (id is null)
                {
                    // 标题行（如“新分享默认给”）：不可点，但文字保持清晰，不用禁用时的暗灰色
                    mi.Header = new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(MenuHeaderColor) };
                }
            }
            else
            {
                mi.Click += (_, args) =>
                {
                    args.Handled = true;
                    onClick(id);
                };
            }
            result.Add(mi);
        }
        while (result.Count > 0 && result[^1] is Separator) result.RemoveAt(result.Count - 1);
        return result;
    }

    // ---------------- 拖动 ----------------

    private void OnPointerPressed(Control tile, ScreenModel s, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_host);
        if (point.Properties.IsRightButtonPressed && _drag is null)
        {
            // 右键：选中；显示器带 menu 时在鼠标处弹出菜单，否则回传 context 由插件显示设置
            e.Handled = true;
            if (_selected != s.Id)
            {
                _selected = s.Id;
                Redraw();
            }
            if (s.Menu is { } menu)
            {
                ShowMenu(tile, s.Id, menu);
            }
            else
            {
                _ = _raise("context", JsonSerializer.SerializeToElement(s.Id));
            }
            return;
        }
        if (!point.Properties.IsLeftButtonPressed || _drag is not null) return;
        e.Pointer.Capture(tile);
        _drag = new DragState
        {
            ScreenId = s.Id,
            Group = s.Group,
            Start = point.Position,
            Movable = !s.Locked
        };
        e.Handled = true;
    }

    private void OnPointerMoved(PointerEventArgs e)
    {
        if (_drag is null || !_drag.Movable) return;
        var p = e.GetPosition(_host);
        double px = p.X - _drag.Start.X, py = p.Y - _drag.Start.Y;
        if (!_drag.Moving)
        {
            if (Math.Abs(px) < DragStartPixels && Math.Abs(py) < DragStartPixels) return;
            _drag.Moving = true;
        }

        var (mine, others) = Split(_drag.Group);
        var (ldx, ldy) = _transform.ToLayoutDelta(px, py);
        var (dx, dy) = ScreenLayoutMath.Constrain(mine, others, ldx, ldy, _transform.Scale);
        if (ScreenLayoutMath.Overlaps(mine, others, dx, dy))
        {
            (dx, dy) = (_drag.Dx, _drag.Dy);
        }
        _drag.Dx = dx;
        _drag.Dy = dy;
        foreach (var s in _screens.Where(s => s.Group == _drag.Group))
        {
            if (_tiles.TryGetValue(s.Id, out var tile)) PlaceTile(tile, s.X + dx, s.Y + dy);
        }
        ShowEdges(ScreenLayoutMath.SharedEdges(mine, others, dx, dy));
        PlacePointer();
        e.Handled = true;
    }

    private void OnPointerReleased(Control tile, IPointer pointer, RoutedEventArgs e)
    {
        var drag = _drag;
        if (drag is null) return;
        _drag = null;
        // 先清空拖动状态再释放捕获：释放触发的 PointerCaptureLost 会直接返回
        if (ReferenceEquals(pointer.Captured, tile)) pointer.Capture(null);
        _pending = null;
        e.Handled = true;

        if (!drag.Moving)
        {
            if (_selected != drag.ScreenId)
            {
                _selected = drag.ScreenId;
                Redraw();
            }
            _ = _raise("select", JsonSerializer.SerializeToElement(drag.ScreenId));
            return;
        }

        var (mine, others) = Split(drag.Group);
        var (dx, dy) = ScreenLayoutMath.Attach(mine, others, drag.Dx, drag.Dy);
        if (ScreenLayoutMath.Overlaps(mine, others, dx, dy)) (dx, dy) = (drag.Dx, drag.Dy);
        foreach (var s in _screens.Where(s => s.Group == drag.Group))
        {
            s.X += dx;
            s.Y += dy;
        }
        _selected = drag.ScreenId;
        _lastRaw = null;
        Fit();
        Redraw();
        // 松手后的连接处（含自动贴边后的新位置）：停留片刻再淡出
        var (placed, rest) = Split(drag.Group);
        ShowEdges(ScreenLayoutMath.SharedEdges(placed, rest, 0, 0), lingerThenFade: true);

        if (Math.Abs(dx) > 0.01 || Math.Abs(dy) > 0.01)
        {
            _ = _raise("move", JsonSerializer.SerializeToElement(new { group = drag.Group, dx = Math.Round(dx, 2), dy = Math.Round(dy, 2) }));
        }
        else
        {
            _ = _raise("select", JsonSerializer.SerializeToElement(drag.ScreenId));
        }
    }

    private (List<ScreenLayoutBox> Mine, List<ScreenLayoutBox> Others) Split(string group) =>
        (_screens.Where(s => s.Group == group).Select(s => s.Box).ToList(),
         _screens.Where(s => s.Group != group).Select(s => s.Box).ToList());

    private sealed class ScreenModel
    {
        public string Id { get; set; } = string.Empty;
        public string Group { get; set; } = string.Empty;
        public string Number { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Subtitle { get; set; } = string.Empty;
        public string Tone { get; set; } = string.Empty;
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }
        public bool Active { get; set; }
        public bool Locked { get; set; }

        /// <summary>右键菜单（<c>menu</c> 数组）；没有时右键回传 <c>context</c>。</summary>
        public JsonElement? Menu { get; set; }

        public ScreenLayoutBox Box => new(X, Y, W, H);
    }

    private sealed class DragState
    {
        public string ScreenId { get; init; } = string.Empty;
        public string Group { get; init; } = string.Empty;
        public Point Start { get; init; }
        public bool Movable { get; init; }
        public bool Moving { get; set; }
        public double Dx { get; set; }
        public double Dy { get; set; }
    }
}

/// <summary>屏幕排列上的精确鼠标位置：显示器 id 与在该显示器内的相对位置（0~1）。</summary>
internal readonly record struct ScreenLayoutPointer(string Id, double X, double Y);

/// <summary>两块显示器相接的一段边（布局坐标，竖边 X1 == X2，横边 Y1 == Y2）。</summary>
internal readonly record struct ScreenLayoutEdge(double X1, double Y1, double X2, double Y2);

/// <summary>屏幕排列中的一个矩形（布局单位）。</summary>
internal readonly record struct ScreenLayoutBox(double X, double Y, double W, double H);

/// <summary>屏幕排列的视图变换：画布坐标 = 偏移 + 布局坐标 × 比例。</summary>
internal readonly record struct ScreenLayoutTransform(double Scale, double OffsetX, double OffsetY)
{
    /// <summary>布局坐标 → 画布坐标（与设备无关的像素）。</summary>
    public Point ToCanvas(double x, double y) => new(OffsetX + x * Scale, OffsetY + y * Scale);

    /// <summary>画布坐标 → 布局坐标。</summary>
    public (double X, double Y) ToLayout(Point canvas) => ((canvas.X - OffsetX) / Scale, (canvas.Y - OffsetY) / Scale);

    /// <summary>画布上的位移（像素）→ 布局单位的位移。</summary>
    public (double Dx, double Dy) ToLayoutDelta(double px, double py) => (px / Scale, py / Scale);
}

/// <summary>
/// 屏幕排列的纯计算：适配缩放、拖动吸附与推开、松手贴边、重叠与相接判定。
/// 参数里的 mine 为正在拖动的组，others 为其余矩形；dx / dy 为该组相对原位置的位移（布局单位）。
/// </summary>
internal static class ScreenLayoutMath
{
    /// <summary>拖动时的吸附距离（画布像素）。</summary>
    public const double SnapPixels = 10;

    /// <summary>判定两条边相接的容差（布局单位）。</summary>
    public const double Touch = 0.5;

    /// <summary>适配时四周留白（像素）。</summary>
    public const double FitPadding = 24;

    /// <summary>适配时内容占可用区域的比例。</summary>
    public const double FitRatio = 0.86;

    /// <summary>把全部矩形等比缩放并居中到 width × height 的画布；画布或矩形为空时返回 null（保持原变换）。</summary>
    public static ScreenLayoutTransform? Fit(IReadOnlyList<ScreenLayoutBox> boxes, double width, double height)
    {
        if (width <= 0 || height <= 0 || boxes.Count == 0) return null;

        double minX = boxes.Min(s => s.X), minY = boxes.Min(s => s.Y);
        double maxX = boxes.Max(s => s.X + s.W), maxY = boxes.Max(s => s.Y + s.H);
        double bw = Math.Max(maxX - minX, 1), bh = Math.Max(maxY - minY, 1);

        double availW = Math.Max(width - 2 * FitPadding, 40) * FitRatio;
        double availH = Math.Max(height - 2 * FitPadding, 40) * FitRatio;
        double scale = Math.Min(availW / bw, availH / bh);
        return new ScreenLayoutTransform(
            scale,
            (width - bw * scale) / 2 - minX * scale,
            (height - bh * scale) / 2 - minY * scale);
    }

    /// <summary>拖动中的位置修正：先轻微吸附到附近的边，再把重叠部分推开。</summary>
    public static (double Dx, double Dy) Constrain(IReadOnlyList<ScreenLayoutBox> mine, IReadOnlyList<ScreenLayoutBox> others, double dx, double dy, double scale)
    {
        if (others.Count == 0) return (dx, dy);

        double thr = SnapPixels / scale;
        double? snapX = null, snapY = null;
        foreach (var a in mine)
        {
            double ax = a.X + dx, ay = a.Y + dy, ar = ax + a.W, ab = ay + a.H;
            foreach (var b in others)
            {
                double br = b.X + b.W, bb = b.Y + b.H;
                bool yOverlapNear = ay < bb + thr && b.Y < ab + thr;
                bool xOverlapNear = ax < br + thr && b.X < ar + thr;
                bool sideBySide = Math.Abs(ax - br) < thr || Math.Abs(ar - b.X) < thr;
                bool stacked = Math.Abs(ay - bb) < thr || Math.Abs(ab - b.Y) < thr;

                if (yOverlapNear)
                {
                    Consider(ref snapX, br - ax, thr);
                    Consider(ref snapX, b.X - ar, thr);
                }
                if (xOverlapNear)
                {
                    Consider(ref snapY, bb - ay, thr);
                    Consider(ref snapY, b.Y - ab, thr);
                }
                if (sideBySide && yOverlapNear)
                {
                    Consider(ref snapY, b.Y - ay, thr);
                    Consider(ref snapY, bb - ab, thr);
                }
                if (stacked && xOverlapNear)
                {
                    Consider(ref snapX, b.X - ax, thr);
                    Consider(ref snapX, br - ar, thr);
                }
            }
        }
        dx += snapX ?? 0;
        dy += snapY ?? 0;

        // 把重叠推开：每次沿穿透最浅的方向移出
        for (int iter = 0; iter < 12; iter++)
        {
            bool pushed = false;
            foreach (var a in mine)
            {
                double ax = a.X + dx, ay = a.Y + dy, ar = ax + a.W, ab = ay + a.H;
                foreach (var b in others)
                {
                    double br = b.X + b.W, bb = b.Y + b.H;
                    if (Math.Min(ar, br) - Math.Max(ax, b.X) <= Touch || Math.Min(ab, bb) - Math.Max(ay, b.Y) <= Touch) continue;

                    double right = br - ax, left = ar - b.X, down = bb - ay, up = ab - b.Y;
                    double min = Math.Min(Math.Min(right, left), Math.Min(down, up));
                    if (min == right) dx += right;
                    else if (min == left) dx -= left;
                    else if (min == down) dy += down;
                    else dy -= up;
                    pushed = true;
                    break;
                }
                if (pushed) break;
            }
            if (!pushed) break;
        }
        return (dx, dy);
    }

    /// <summary>松手时若与其他组都不相邻，贴到移动距离最短且不重叠的一条边上。</summary>
    public static (double Dx, double Dy) Attach(IReadOnlyList<ScreenLayoutBox> mine, IReadOnlyList<ScreenLayoutBox> others, double dx, double dy)
    {
        if (others.Count == 0 || Touching(mine, others, dx, dy)) return (dx, dy);

        double bestCost = double.MaxValue;
        (double, double)? best = null;
        foreach (var a in mine)
        {
            double ax = a.X + dx, ay = a.Y + dy;
            foreach (var b in others)
            {
                double ty = AlignInto(ay, a.H, b.Y, b.H);
                double tx = AlignInto(ax, a.W, b.X, b.W);
                var candidates = new[]
                {
                    (b.X + b.W - ax, ty),   // 放在 b 右侧
                    (b.X - (ax + a.W), ty), // 放在 b 左侧
                    (tx, b.Y + b.H - ay),   // 放在 b 下方
                    (tx, b.Y - (ay + a.H))  // 放在 b 上方
                };
                foreach (var (cx, cy) in candidates)
                {
                    double cost = Math.Sqrt(cx * cx + cy * cy);
                    if (cost < bestCost && !Overlaps(mine, others, dx + cx, dy + cy))
                    {
                        bestCost = cost;
                        best = (dx + cx, dy + cy);
                    }
                }
            }
        }
        return best ?? (dx, dy);
    }

    /// <summary>沿一个轴平移多少，能让 [start, start+len] 与 [bStart, bStart+bLen] 至少重叠两者较短者的 30%。</summary>
    public static double AlignInto(double start, double len, double bStart, double bLen)
    {
        double need = Math.Min(len, bLen) * 0.3;
        if (start + len < bStart + need) return bStart + need - (start + len);
        if (start > bStart + bLen - need) return bStart + bLen - need - start;
        return 0;
    }

    /// <summary>移动后的组是否与任一其他矩形有一条边相接（且相接部分有实际长度）。</summary>
    public static bool Touching(IReadOnlyList<ScreenLayoutBox> mine, IReadOnlyList<ScreenLayoutBox> others, double dx, double dy)
    {
        foreach (var a in mine)
        {
            double ax = a.X + dx, ay = a.Y + dy, ar = ax + a.W, ab = ay + a.H;
            foreach (var b in others)
            {
                double br = b.X + b.W, bb = b.Y + b.H;
                bool yOverlap = Math.Min(ab, bb) - Math.Max(ay, b.Y) > Touch;
                bool xOverlap = Math.Min(ar, br) - Math.Max(ax, b.X) > Touch;
                if (yOverlap && (Math.Abs(ar - b.X) <= Touch * 2 || Math.Abs(ax - br) <= Touch * 2)) return true;
                if (xOverlap && (Math.Abs(ab - b.Y) <= Touch * 2 || Math.Abs(ay - bb) <= Touch * 2)) return true;
            }
        }
        return false;
    }

    /// <summary>移动后的组与其他矩形相接的边（布局坐标的线段，长度为相接部分），用于标出磁吸连接处。</summary>
    public static List<ScreenLayoutEdge> SharedEdges(IReadOnlyList<ScreenLayoutBox> mine, IReadOnlyList<ScreenLayoutBox> others, double dx, double dy)
    {
        var edges = new List<ScreenLayoutEdge>();
        foreach (var a in mine)
        {
            double ax = a.X + dx, ay = a.Y + dy, ar = ax + a.W, ab = ay + a.H;
            foreach (var b in others)
            {
                double br = b.X + b.W, bb = b.Y + b.H;
                double y1 = Math.Max(ay, b.Y), y2 = Math.Min(ab, bb);
                if (y2 - y1 > Touch)
                {
                    if (Math.Abs(ar - b.X) <= Touch * 2) edges.Add(new(b.X, y1, b.X, y2));
                    else if (Math.Abs(ax - br) <= Touch * 2) edges.Add(new(br, y1, br, y2));
                }
                double x1 = Math.Max(ax, b.X), x2 = Math.Min(ar, br);
                if (x2 - x1 > Touch)
                {
                    if (Math.Abs(ab - b.Y) <= Touch * 2) edges.Add(new(x1, b.Y, x2, b.Y));
                    else if (Math.Abs(ay - bb) <= Touch * 2) edges.Add(new(x1, bb, x2, bb));
                }
            }
        }
        return edges;
    }

    /// <summary>移动后的组是否与任一其他矩形重叠（只相接不算重叠）。</summary>
    public static bool Overlaps(IReadOnlyList<ScreenLayoutBox> mine, IReadOnlyList<ScreenLayoutBox> others, double dx, double dy)
    {
        foreach (var a in mine)
        {
            double ax = a.X + dx, ay = a.Y + dy;
            foreach (var b in others)
            {
                if (Math.Min(ax + a.W, b.X + b.W) - Math.Max(ax, b.X) > Touch &&
                    Math.Min(ay + a.H, b.Y + b.H) - Math.Max(ay, b.Y) > Touch) return true;
            }
        }
        return false;
    }

    private static void Consider(ref double? best, double delta, double threshold)
    {
        if (Math.Abs(delta) <= threshold && (best is null || Math.Abs(delta) < Math.Abs(best.Value))) best = delta;
    }
}
