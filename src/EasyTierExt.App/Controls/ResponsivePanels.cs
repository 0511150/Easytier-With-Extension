using Avalonia;
using Avalonia.Controls;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 标签 + 控件的一行：宽度足够时左右排列，不足时自动改为标签在上、控件占满整行，保证任何宽度下都不裁切。
/// 子元素固定为 [0] 标签、[1] 控件。
/// </summary>
internal sealed class LabeledRow : Panel
{
    public double Spacing { get; set; } = 16;
    public double StackSpacing { get; set; } = 6;
    public double MinRowHeight { get; set; } = 36;
    /// <summary>左右排列时标签至少保留的宽度。</summary>
    public double LabelMinWidth { get; set; } = 120;
    /// <summary>控件在上下排列时是否拉伸到整行。</summary>
    public bool StretchControl { get; set; }
    /// <summary>
    /// 可伸缩控件（如会换行的状态文字）：左右排列时最少占用的宽度。为 0 时控件必须按其自然宽度完整显示，
    /// 放不下就改为上下排列。
    /// </summary>
    public double FlexibleMinWidth { get; set; }
    /// <summary>始终上下排列。</summary>
    public bool AlwaysStacked { get; set; }

    private bool _inline;
    private bool? _arrangedInline;
    private double _controlWidth;

    /// <summary>左右排列 / 上下排列切换时触发（参数为是否左右排列）。</summary>
    public event Action<bool>? InlineChanged;

    public LabeledRow(Control label, Control control)
    {
        Children.Add(label);
        Children.Add(control);
    }

    /// <summary>最近一次测量的结果是否为左右排列。</summary>
    internal bool IsInline => _inline;

    private Control Label => Children[0];
    private Control Control => Children[1];

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = availableSize.Width;
        Control.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double natural = Control.DesiredSize.Width;

        if (double.IsInfinity(w))
        {
            Label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _inline = !AlwaysStacked;
            _controlWidth = natural;
            return _inline
                ? new Size(Label.DesiredSize.Width + Spacing + natural, Math.Max(MinRowHeight, Math.Max(Label.DesiredSize.Height, Control.DesiredSize.Height)))
                : new Size(Math.Max(Label.DesiredSize.Width, natural), Label.DesiredSize.Height + StackSpacing + Control.DesiredSize.Height);
        }

        double room = w - Spacing - LabelMinWidth;
        double controlWidth = FlexibleMinWidth > 0
            ? Math.Min(natural, Math.Max(FlexibleMinWidth, room))
            : natural;
        _inline = !AlwaysStacked && controlWidth <= room + 0.5 && controlWidth > 0;

        if (_inline)
        {
            _controlWidth = controlWidth;
            Control.Measure(new Size(controlWidth, double.PositiveInfinity));
            Label.Measure(new Size(Math.Max(0, w - Spacing - controlWidth), double.PositiveInfinity));
            double h = Math.Max(MinRowHeight, Math.Max(Label.DesiredSize.Height, Control.DesiredSize.Height));
            return new Size(w, h);
        }

        _controlWidth = StretchControl ? w : Math.Min(natural, w);
        Label.Measure(new Size(w, double.PositiveInfinity));
        Control.Measure(new Size(_controlWidth, double.PositiveInfinity));
        bool hasLabel = Label.DesiredSize.Height > 0;
        return new Size(w, Label.DesiredSize.Height + (hasLabel ? StackSpacing : 0) + Control.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_arrangedInline != _inline)
        {
            _arrangedInline = _inline;
            InlineChanged?.Invoke(_inline);
        }

        double w = finalSize.Width;
        if (_inline)
        {
            double h = finalSize.Height;
            double cw = Math.Max(0, Math.Min(_controlWidth, w));
            double lw = Math.Max(0, w - Spacing - cw);
            Label.Arrange(new Rect(0, (h - Label.DesiredSize.Height) / 2, lw, Label.DesiredSize.Height));
            Control.Arrange(new Rect(w - cw, (h - Control.DesiredSize.Height) / 2, cw, Control.DesiredSize.Height));
        }
        else
        {
            double lh = Label.DesiredSize.Height;
            Label.Arrange(new Rect(0, 0, w, lh));
            double top = lh > 0 ? lh + StackSpacing : 0;
            Control.Arrange(new Rect(0, top, Math.Max(0, Math.Min(_controlWidth, w)), Control.DesiredSize.Height));
        }
        return finalSize;
    }
}

/// <summary>等宽网格：按可用宽度自动决定列数（每项不小于 MinItemWidth），放不下就换行。</summary>
internal sealed class UniformWrapPanel : Panel
{
    public double MinItemWidth { get; set; } = 80;
    public int MaxColumns { get; set; } = int.MaxValue;

    /// <summary>
    /// 固定列数（0 = 按宽度自动）：子项少于列数时也按这个列数排（如只有一格时只占左半边），
    /// 宽度不够每列 <see cref="MinItemWidth"/> 时减少列数。
    /// </summary>
    public int FixedColumns { get; set; }

    public double ColumnSpacing { get; set; } = 8;
    public double RowSpacing { get; set; } = 8;

    private int _columns = 1;
    private double _itemWidth;
    private readonly List<double> _rowHeights = [];

    /// <summary>最近一次测量得到的列数。</summary>
    internal int Columns => _columns;

    private int VisibleCount => Children.Count(c => c.IsVisible);

    protected override Size MeasureOverride(Size availableSize)
    {
        int n = VisibleCount;
        _rowHeights.Clear();
        if (n == 0) return new Size(0, 0);

        int maxCols = Math.Max(1, Math.Min(n, MaxColumns));
        if (double.IsInfinity(availableSize.Width))
        {
            _columns = maxCols;
            _itemWidth = MinItemWidth;
        }
        else if (FixedColumns > 0)
        {
            int fit = (int)Math.Floor((availableSize.Width + ColumnSpacing) / (MinItemWidth + ColumnSpacing));
            _columns = Math.Clamp(fit, 1, FixedColumns);
            _itemWidth = Math.Max(0, (availableSize.Width - (_columns - 1) * ColumnSpacing) / _columns);
        }
        else
        {
            _columns = (int)Math.Floor((availableSize.Width + ColumnSpacing) / (MinItemWidth + ColumnSpacing));
            _columns = Math.Clamp(_columns, 1, maxCols);
            // 行数不变时尽量均分，避免出现 4 + 1 这种最后一行只剩一个的排法
            int rows = (int)Math.Ceiling(n / (double)_columns);
            _columns = (int)Math.Ceiling(n / (double)rows);
            _itemWidth = Math.Max(0, (availableSize.Width - (_columns - 1) * ColumnSpacing) / _columns);
        }

        int index = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            child.Measure(new Size(_itemWidth, double.PositiveInfinity));
            int row = index / _columns;
            if (row >= _rowHeights.Count) _rowHeights.Add(0);
            _rowHeights[row] = Math.Max(_rowHeights[row], child.DesiredSize.Height);
            index++;
        }

        double width = double.IsInfinity(availableSize.Width) ? _columns * _itemWidth + (_columns - 1) * ColumnSpacing : availableSize.Width;
        double height = _rowHeights.Sum() + Math.Max(0, _rowHeights.Count - 1) * RowSpacing;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int index = 0;
        double y = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            int row = index / _columns, col = index % _columns;
            if (row >= _rowHeights.Count)
            {
                // 测量之后新增的子项：等待下一轮测量
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }
            if (col == 0 && row > 0) y += _rowHeights[row - 1] + RowSpacing;
            child.Arrange(new Rect(col * (_itemWidth + ColumnSpacing), y, _itemWidth, _rowHeights[row]));
            index++;
        }
        return finalSize;
    }
}

/// <summary>流式排列：子项保持自然宽度，一行放不下时换到下一行（单项超宽时截断到整行宽度）。</summary>
internal sealed class FlowPanel : Panel
{
    public double ColumnSpacing { get; set; } = 8;
    public double RowSpacing { get; set; } = 8;
    /// <summary>每行内容靠右对齐（用于工具栏按钮）。</summary>
    public bool AlignRight { get; set; }

    private readonly List<(List<Control> Items, double Width, double Height)> _lines = [];

    /// <summary>最近一次测量得到的行数。</summary>
    internal int LineCount => _lines.Count;

    protected override Size MeasureOverride(Size availableSize)
    {
        _lines.Clear();
        double maxW = availableSize.Width;
        var line = new List<Control>();
        double lineW = 0, lineH = 0, totalW = 0;

        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            child.Measure(new Size(maxW, double.PositiveInfinity));
            double cw = Math.Min(child.DesiredSize.Width, maxW);
            double next = line.Count == 0 ? cw : lineW + ColumnSpacing + cw;
            if (line.Count > 0 && next > maxW + 0.5)
            {
                _lines.Add((line, lineW, lineH));
                totalW = Math.Max(totalW, lineW);
                line = [];
                lineW = cw;
                lineH = child.DesiredSize.Height;
            }
            else
            {
                lineW = next;
                lineH = Math.Max(lineH, child.DesiredSize.Height);
            }
            line.Add(child);
        }
        if (line.Count > 0)
        {
            _lines.Add((line, lineW, lineH));
            totalW = Math.Max(totalW, lineW);
        }

        double height = _lines.Sum(l => l.Height) + Math.Max(0, _lines.Count - 1) * RowSpacing;
        return new Size(totalW, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (var (items, width, height) in _lines)
        {
            double x = AlignRight ? Math.Max(0, finalSize.Width - width) : 0;
            foreach (var child in items)
            {
                double cw = Math.Min(child.DesiredSize.Width, finalSize.Width);
                child.Arrange(new Rect(x, y + (height - child.DesiredSize.Height) / 2, cw, child.DesiredSize.Height));
                x += cw + ColumnSpacing;
            }
            y += height + RowSpacing;
        }
        return finalSize;
    }
}

/// <summary>左右分栏：宽度不小于 Breakpoint 时按比例分两列（两列等高），否则上下堆叠。子元素固定为 [0] 左、[1] 右。</summary>
internal sealed class ResponsiveSplit : Panel
{
    public double Breakpoint { get; set; } = 760;
    public double LeftRatio { get; set; } = 1.45;
    public double RightRatio { get; set; } = 1.0;
    public double Spacing { get; set; } = 20;

    /// <summary>两列时按可用高度测量两栏（填充分组里占满高度，栏内自行滚动）；高度不限时同普通布局。</summary>
    public bool FillHeight { get; set; }

    /// <summary>
    /// 与 <see cref="FillHeight"/> 同用（分栏浮层）：内容放得下时按内容高度，不占满可用高度；放不下时同 <see cref="FillHeight"/>。
    /// 上下堆叠时右栏按内容高度，左栏取剩余高度（栏内滚动）。
    /// </summary>
    public bool ShrinkToContent { get; set; }

    private bool _twoColumns;
    private double _leftWidth;

    public ResponsiveSplit(Control left, Control right)
    {
        Children.Add(left);
        Children.Add(right);
    }

    /// <summary>最近一次测量是否为左右两列。</summary>
    internal bool IsTwoColumns => _twoColumns;

    protected override Size MeasureOverride(Size availableSize)
    {
        var left = Children[0];
        var right = Children[1];
        double w = double.IsInfinity(availableSize.Width) ? Breakpoint : availableSize.Width;
        _twoColumns = w >= Breakpoint;
        if (_twoColumns)
        {
            _leftWidth = (w - Spacing) * LeftRatio / (LeftRatio + RightRatio);
            double rightWidth = w - Spacing - _leftWidth;
            bool fixedHeight = FillHeight && !double.IsInfinity(availableSize.Height);
            double h = fixedHeight ? availableSize.Height : double.PositiveInfinity;
            if (fixedHeight && ShrinkToContent)
            {
                left.Measure(new Size(_leftWidth, double.PositiveInfinity));
                right.Measure(new Size(rightWidth, double.PositiveInfinity));
                double natural = Math.Max(left.DesiredSize.Height, right.DesiredSize.Height);
                if (natural <= h) return new Size(w, natural);
            }
            left.Measure(new Size(_leftWidth, h));
            right.Measure(new Size(rightWidth, h));
            return new Size(w, fixedHeight ? h : Math.Max(left.DesiredSize.Height, right.DesiredSize.Height));
        }

        right.Measure(new Size(w, double.PositiveInfinity));
        left.Measure(new Size(w, double.PositiveInfinity));
        double total = left.DesiredSize.Height + Spacing + right.DesiredSize.Height;
        if (FillHeight && ShrinkToContent && !double.IsInfinity(availableSize.Height) && total > availableSize.Height)
        {
            // 上下堆叠放不下：右栏按内容高度，左栏取剩余高度（栏内滚动）
            left.Measure(new Size(w, Math.Max(120, availableSize.Height - Spacing - right.DesiredSize.Height)));
            return new Size(w, Math.Min(availableSize.Height, left.DesiredSize.Height + Spacing + right.DesiredSize.Height));
        }
        return new Size(w, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var left = Children[0];
        var right = Children[1];
        if (_twoColumns)
        {
            double h = finalSize.Height;
            left.Arrange(new Rect(0, 0, _leftWidth, h));
            right.Arrange(new Rect(_leftWidth + Spacing, 0, Math.Max(0, finalSize.Width - _leftWidth - Spacing), h));
        }
        else
        {
            left.Arrange(new Rect(0, 0, finalSize.Width, left.DesiredSize.Height));
            right.Arrange(new Rect(0, left.DesiredSize.Height + Spacing, finalSize.Width, right.DesiredSize.Height));
        }
        return finalSize;
    }
}

/// <summary>
/// 按宽高比占位的容器：宽度占满可用宽度，高度 = 宽度 ÷ <see cref="Aspect"/>（缩略图按原图比例显示，不留黑边）。
/// 可用宽度无限时按 <see cref="FallbackWidth"/>。
/// </summary>
internal sealed class AspectBox : Decorator
{
    private double _aspect = 16.0 / 9.0;

    /// <summary>宽 / 高，默认 16:9；图片加载后设为图片的比例。</summary>
    public double Aspect
    {
        get => _aspect;
        set
        {
            double v = double.IsFinite(value) && value > 0.2 && value < 8 ? value : 16.0 / 9.0;
            if (Math.Abs(v - _aspect) < 0.001) return;
            _aspect = v;
            InvalidateMeasure();
        }
    }

    public double FallbackWidth { get; set; } = 240;

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsFinite(availableSize.Width) ? availableSize.Width : FallbackWidth;
        var size = new Size(w, w / _aspect);
        Child?.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(finalSize));
        return finalSize;
    }
}

/// <summary>
/// 单行排列：子项保持自然宽度从左到右排，放不下的子项（及其后的子项）不显示，从不换行。
/// 第一个子项（如名称）始终显示，超宽时截断到整行宽度。隐藏的子项仍参与行高测量，调整宽度时行高保持稳定。
/// </summary>
internal sealed class SingleLineOverflowPanel : Panel
{
    public SingleLineOverflowPanel() => ClipToBounds = true;

    public double Spacing { get; set; } = 6;

    /// <summary>最近一次测量中显示出来的子项数（含第一个）。</summary>
    internal int ShownCount { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxW = availableSize.Width, x = 0, h = 0;
        ShownCount = 0;
        bool full = false;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            bool first = ShownCount == 0 && x == 0;
            child.Measure(new Size(first ? maxW : double.PositiveInfinity, availableSize.Height));
            h = Math.Max(h, child.DesiredSize.Height);
            if (full) continue;
            double cw = first ? Math.Min(child.DesiredSize.Width, maxW) : child.DesiredSize.Width;
            double next = first ? cw : x + Spacing + cw;
            if (!first && next > maxW + 0.5)
            {
                full = true;
                continue;
            }
            x = next;
            ShownCount++;
        }
        return new Size(x, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        int shown = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            if (shown >= ShownCount)
            {
                // 放不下：排到面板外并裁掉（不占位、不可点）
                child.Arrange(new Rect(finalSize.Width + 10000, 0, child.DesiredSize.Width, child.DesiredSize.Height));
                continue;
            }
            double cw = shown == 0 ? Math.Min(child.DesiredSize.Width, finalSize.Width) : child.DesiredSize.Width;
            child.Arrange(new Rect(x, (finalSize.Height - child.DesiredSize.Height) / 2, cw, child.DesiredSize.Height));
            x += cw + Spacing;
            shown++;
        }
        return finalSize;
    }
}
