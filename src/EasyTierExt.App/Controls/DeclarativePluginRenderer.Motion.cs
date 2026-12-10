using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 显示切换与页面填充（主程序 <c>ui_features</c> 含 <c>visibility</c> / <c>section_fill</c> 时由插件启用）：
/// 设置了 <c>hidden</c> 的分组 / 控件包在 <see cref="RevealHost"/> 里，<c>"visible:&lt;id&gt;"</c> 切换时带高度与透明度过渡；
/// <c>fill: true</c> 的分组取页面剩余高度。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    /// <summary>本次渲染可切换显示的分组 / 控件（键为分组 id 或控件 key），供测试检查与结束动画。</summary>
    internal Dictionary<string, RevealHost> RevealHosts { get; } = new(StringComparer.Ordinal);

    /// <summary>本次 <see cref="Render"/> 的缓存值（<c>visible:</c> 初始状态从这里取）。</summary>
    private Dictionary<string, JsonElement>? _renderValues;

    /// <summary>立即结束所有进行中的展开 / 收起动画（测试用）。</summary>
    internal void FinishAnimations()
    {
        foreach (var host in RevealHosts.Values) host.FinishNow();
    }

    private void BeginRender(Dictionary<string, JsonElement>? cachedValues)
    {
        _renderValues = cachedValues;
        foreach (var host in RevealHosts.Values) host.FinishNow();
        RevealHosts.Clear();
    }

    /// <summary>初始显示状态：缓存的 <c>visible:&lt;id&gt;</c> 优先，其次 <c>hidden</c>。</summary>
    private bool InitialVisible(string id, bool? hidden)
    {
        if (_renderValues is not null && _renderValues.TryGetValue(UiVisibility.Key(id), out var cached)) return ParseVisible(cached) ?? hidden != true;
        return hidden != true;
    }

    /// <summary><c>visible:</c> 的值：bool，或 <c>{ visible: bool }</c>；其他格式返回 null（忽略）。</summary>
    private static bool? ParseVisible(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Object when v.TryGetProperty("visible", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False => p.ValueKind == JsonValueKind.True,
        _ => null
    };

    /// <summary>设置了 <c>hidden</c> 的元素包一层 <see cref="RevealHost"/> 并登记 <c>visible:&lt;id&gt;</c> 刷新；未设置时原样返回。</summary>
    private Control WithVisibility(string id, bool? hidden, Control content)
    {
        if (hidden is null || string.IsNullOrEmpty(id)) return content;
        var host = new RevealHost(content, InitialVisible(id, hidden)) { Tag = id };
        RevealHosts[id] = host;
        _updaters[UiVisibility.Key(id)] = v =>
        {
            if (ParseVisible(v) is { } visible) host.SetVisible(visible);
        };
        return host;
    }

    private Control WrapSection(UiSection section, Control card) => WithVisibility(section.Id, section.Hidden, card);

    private Control WrapItem(UiItem item, Control control) => WithVisibility(item.Key, item.Hidden, control);

    // ---------------- 页面填充（section_fill） ----------------

    private static Panel CreatePageStack(UiPageSchema schema) =>
        schema.Sections.Any(s => s.Fill && s.Items.All(i => i.Type != "viewport"))
            ? new FillStackPanel { Spacing = 14 }
            : new StackPanel { Spacing = 14 };

    private static ScrollViewer CreatePageScroller(Panel stack)
    {
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
        if (stack is FillStackPanel fill)
        {
            // 填充分组按“可见高度 - 其他分组高度”取剩余空间，需要知道滚动区的可见高度
            scroller.SizeChanged += (_, e) => fill.ViewportHeight = e.NewSize.Height;
        }
        return scroller;
    }

    private static void MarkFill(Panel stack, Control element)
    {
        if (stack is FillStackPanel fill) fill.FillChild ??= element;
    }

    /// <summary>
    /// 填充分组中，标题与前面的控件按内容高度排列，最后一个列表控件占满剩余高度。
    /// </summary>
    private Control CreateFillSection(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues) =>
        IsEdgeToEdgeSection(section)
            ? CreateFillSectionGrid(pluginId, menuId, section, cachedValues, edgeToEdge: true)
            : CreateFillSectionCard(pluginId, menuId, section, cachedValues);

    private Border CreateFillSectionCard(string pluginId, string menuId, UiSection section, Dictionary<string, JsonElement>? cachedValues)
    {
        if (IsBareNetworkConfig(section))
        {
            // 网络配置编辑器自己就是卡片：直接占满分组，内容在编辑器的标签页内滚动
            _fillDepth++;
            _fillTableAllowed = true;
            try
            {
                var only = section.Items[0];
                return new Border { Child = CreateItem(pluginId, menuId, only, ResolveValue(only, cachedValues)) };
            }
            finally
            {
                _fillDepth--;
                _fillTableAllowed = false;
            }
        }

        return new Border
        {
            Background = Brush(CardBackground),
            BorderBrush = Brush(CardBorder),
            BorderThickness = FillSectionBorderThickness(section),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18, 16, 18, 16),
            Child = CreateFillSectionGrid(pluginId, menuId, section, cachedValues, edgeToEdge: false)
        };
    }

    private Grid CreateFillSectionGrid(string pluginId, string menuId, UiSection section,
        Dictionary<string, JsonElement>? cachedValues, bool edgeToEdge)
    {
        var grid = new Grid { RowSpacing = 12 };
        int row = 0;
        void Add(Control c, bool star)
        {
            grid.RowDefinitions.Add(new RowDefinition(star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto));
            if (edgeToEdge)
                c.Margin = new Thickness(12, row == 0 ? 10 : 0, 12, star ? 8 : 0);
            Grid.SetRow(c, row++);
            grid.Children.Add(c);
        }

        if (HasRichTitle(section))
        {
            Add(CreateSectionTitle(pluginId, menuId, section, cachedValues), false);
        }
        else if (!string.IsNullOrWhiteSpace(section.Title))
        {
            Add(new TextBlock
            {
                Text = section.Title,
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextTitle),
                TextWrapping = TextWrapping.Wrap
            }, false);
        }

        if (HasTabs(section) && !string.Equals(section.Layout, "split", StringComparison.OrdinalIgnoreCase))
        {
            // 分组页签：当前页签的最后一个列表类控件取剩余高度（DeclarativePluginRenderer.Tabs.cs）
            Add(CreateTabbedBody(pluginId, menuId, section, cachedValues, fill: true), true);
            return grid;
        }

        _fillDepth++;
        try
        {
            if (string.Equals(section.Layout, "split", StringComparison.OrdinalIgnoreCase))
            {
                // 左右分栏占满分组：左栏最后一个控件（如选源卡片区）与右栏上部各自滚动
                Add(CreateSplitLayout(pluginId, menuId, section, cachedValues, fill: true), true);
            }
            else
            {
                // 撑满的是最后一个列表类控件（其后的按钮等按内容高度排在下面）；没有列表时为最后一个控件
                int star = section.Items.FindLastIndex(i => FillListTypes.Contains(i.Type));
                if (star < 0) star = section.Items.Count - 1;
                for (int i = 0; i < section.Items.Count; i++)
                {
                    var item = section.Items[i];
                    _fillTableAllowed = i == star;
                    var control = CreateItem(pluginId, menuId, item, ResolveValue(item, cachedValues));
                    if (i == star && item.Type is not ("table" or "screen_layout" or "canvas" or "network_config"))
                    {
                        // 表格自己虚拟化滚动；其他列表在分组内滚动，页面不随之变长
                        control = new ScrollViewer
                        {
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                            Content = control
                        };
                    }
                    Add(control, i == star);
                }
            }
        }
        finally
        {
            _fillDepth--;
            _fillTableAllowed = false;
        }

        return grid;
    }

    private static Thickness FillSectionBorderThickness(UiSection section) =>
        string.Equals(section.Layout, "flat", StringComparison.OrdinalIgnoreCase) ? default : new Thickness(1);

    private int _fillDepth;
    private bool _fillTableAllowed;

    /// <summary>填充分组里撑满剩余高度的列表类控件。</summary>
    private static readonly HashSet<string> FillListTypes = new(StringComparer.Ordinal) { "table", "card_list", "file_list", "item_list", "tile_grid", "screen_layout", "tree", "canvas", "network_config" };

    /// <summary>当前创建的表格是否位于填充分组的最后一项（改为虚拟化滚动、撑满剩余高度）。</summary>
    private bool InFillSlot => _fillDepth > 0 && _fillTableAllowed;
}

/// <summary>
/// 可动画显示 / 隐藏的容器：显示时高度从 0 展开、透明度渐入，隐藏时反向，结束后 <see cref="Visual.IsVisible"/> 为 false，不再占用空间。
/// 动画期间内容按完整高度排列并裁剪，不会因为空间不足而重新换行。
/// </summary>
internal sealed class RevealHost : Decorator
{
    /// <summary>展开 / 收起时长（150–200ms 的轻量过渡）。</summary>
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(180);

    private readonly Stopwatch _clock = new();
    private bool _animating;
    private int _generation;
    private double _progress;
    private double _from;
    private bool _target;

    public RevealHost(Control child, bool visible)
    {
        Child = child;
        _target = visible;
        _progress = visible ? 1 : 0;
        IsVisible = visible;
        Opacity = 1;
        ClipToBounds = true;
    }

    /// <summary>目标状态（动画进行中也已是新状态）。</summary>
    internal bool TargetVisible => _target;

    /// <summary>0 = 完全收起，1 = 完全展开。</summary>
    internal double Progress => _progress;

    internal bool Animating => _animating;

    public void SetVisible(bool visible)
    {
        if (visible == _target) return;
        _target = visible;
        // 不在界面上（如页面已切走）时直接到终态
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            FinishNow();
            return;
        }
        _from = _progress;
        IsVisible = true;
        _clock.Restart();
        _animating = true;
        int generation = ++_generation;
        Tick();
        // 按显示器刷新节奏逐帧推进（窗口最小化等不出帧时也在时长结束后由 FinishNow 兜底）
        void OnFrame(TimeSpan _)
        {
            if (generation != _generation || !_animating) return;
            Tick();
            if (_animating) top.RequestAnimationFrame(OnFrame);
        }
        top.RequestAnimationFrame(OnFrame);
        DispatcherTimer.RunOnce(() =>
        {
            if (generation == _generation && _animating) FinishNow();
        }, Duration + TimeSpan.FromMilliseconds(120));
    }

    internal void FinishNow()
    {
        _generation++;
        _animating = false;
        _progress = _target ? 1 : 0;
        Opacity = 1;
        IsVisible = _target;
        InvalidateMeasure();
    }

    private void Tick()
    {
        double t = Math.Clamp(_clock.Elapsed.TotalMilliseconds / Duration.TotalMilliseconds, 0, 1);
        double to = _target ? 1 : 0;
        // 展开先快后慢，收起先慢后快
        double eased = _target ? 1 - Math.Pow(1 - t, 3) : t * t * t;
        _progress = _from + (to - _from) * eased;
        Opacity = Math.Clamp(_progress, 0, 1);
        InvalidateMeasure();
        if (t >= 1) FinishNow();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is null) return default;
        if (_progress >= 1) return base.MeasureOverride(availableSize);
        Child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        var d = Child.DesiredSize;
        return new Size(d.Width, d.Height * Math.Clamp(_progress, 0, 1));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is null) return finalSize;
        if (_progress >= 1) return base.ArrangeOverride(finalSize);
        Child.Arrange(new Rect(0, 0, finalSize.Width, Math.Max(finalSize.Height, Child.DesiredSize.Height)));
        return finalSize;
    }
}

/// <summary>
/// 页面分组的纵向排列：<see cref="FillChild"/> 之外的分组按内容高度排列，填充分组取剩余可见高度（至少 <see cref="MinFillHeight"/>），
/// 内容更高时整页滚动。
/// </summary>
internal sealed class FillStackPanel : Panel
{
    public const double MinFillHeight = 280;

    private double _viewportHeight;

    public double Spacing { get; set; } = 14;

    /// <summary>填充分组（未设置时等同普通 StackPanel）。</summary>
    public Control? FillChild { get; set; }

    /// <summary>外层滚动区的可见高度。</summary>
    public double ViewportHeight
    {
        get => _viewportHeight;
        set
        {
            if (Math.Abs(_viewportHeight - value) < 0.5) return;
            _viewportHeight = value;
            InvalidateMeasure();
        }
    }

    private double FillHeight(double othersHeight) =>
        Math.Max(MinFillHeight, (_viewportHeight > 0 ? _viewportHeight : 0) - othersHeight);

    protected override Size MeasureOverride(Size availableSize)
    {
        var inf = new Size(availableSize.Width, double.PositiveInfinity);
        double width = 0, others = 0;
        int visible = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            visible++;
            if (ReferenceEquals(child, FillChild)) continue;
            child.Measure(inf);
            others += child.DesiredSize.Height;
            width = Math.Max(width, child.DesiredSize.Width);
        }
        others += Math.Max(0, visible - 1) * Spacing;

        double fill = 0;
        if (FillChild is { IsVisible: true } f && Children.Contains(f))
        {
            double target = FillHeight(others);
            f.Measure(new Size(availableSize.Width, target));
            fill = Math.Max(f.DesiredSize.Height, target);
            width = Math.Max(width, f.DesiredSize.Width);
        }
        return new Size(width, others + fill);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double others = Children.Where(c => c.IsVisible && !ReferenceEquals(c, FillChild)).Sum(c => c.DesiredSize.Height);
        int visible = Children.Count(c => c.IsVisible);
        others += Math.Max(0, visible - 1) * Spacing;

        double y = 0;
        bool first = true;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            if (!first) y += Spacing;
            first = false;
            double h = child.DesiredSize.Height;
            if (ReferenceEquals(child, FillChild)) h = Math.Max(h, FillHeight(others));
            child.Arrange(new Rect(0, y, finalSize.Width, h));
            y += h;
        }
        return new Size(finalSize.Width, Math.Max(finalSize.Height, y));
    }
}
