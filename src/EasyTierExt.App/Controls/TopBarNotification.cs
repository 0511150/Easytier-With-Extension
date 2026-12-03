using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using EasyTierExt.Contracts.Ipc;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 主窗口顶栏的一行临时通知（类似手机通知）：浮在顶栏的空白区域上，不改变任何布局。
/// <list type="bullet">
/// <item>只占一行：文字超出可用宽度时省略号截断，悬停显示全文；左侧为按级别着色的圆点。</item>
/// <item>淡入 / 淡出 <see cref="FadeMs"/> 毫秒；到时自动消失，点击立即关闭。</item>
/// <item>新通知替换旧通知；同一来源连续相同内容只重新计时（不重新播放动画）。</item>
/// </list>
/// 插件通知（<c>ui.notify</c>）与主程序自身的临时提示都用它。只能在界面线程调用。
/// </summary>
public sealed class TopBarNotification : Border
{
    /// <summary>淡入 / 淡出时长（毫秒）。</summary>
    public const int FadeMs = 180;

    /// <summary>插件名称与文本之间的分隔。</summary>
    public const string SourceSeparator = " · ";

    private static readonly TransformOperations HiddenOffset = TransformOperations.Parse("translateY(-6px)");
    private static readonly TransformOperations ShownOffset = TransformOperations.Parse("none");

    private readonly Ellipse _dot;
    private readonly TextBlock _text;
    private readonly StackPanel _actions;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _collapseTimer;

    public TopBarNotification()
    {
        IsVisible = false;
        Opacity = 0;
        RenderTransform = HiddenOffset;
        Height = 32;
        MaxWidth = 560;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        Padding = new Thickness(12, 0, 14, 0);
        CornerRadius = new CornerRadius(16);
        // 比顶栏亮一档的底色 + 按级别着色的边框，一眼能看到
        Background = new SolidColorBrush(Color.Parse("#30303A"));
        BorderThickness = new Thickness(1.5);
        BoxShadow = BoxShadows.Parse("0 6 18 0 #99000000");
        Cursor = new Cursor(StandardCursorType.Hand);
        Transitions =
        [
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(FadeMs) },
            new TransformOperationsTransition { Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(FadeMs) }
        ];

        _dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _text = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.Medium,
            Foreground = new SolidColorBrush(Color.Parse("#F9FAFB")),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        // 通知按钮（ui.notify 的 actions）：文字右侧的小号文字按钮，点击后关闭通知
        _actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(10, 0, -6, 0), VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(_text, 1);
        Grid.SetColumn(_actions, 2);
        row.Children.Add(_dot);
        row.Children.Add(_text);
        row.Children.Add(_actions);
        Child = row;

        _hideTimer = new DispatcherTimer();
        _hideTimer.Tick += (_, _) => Dismiss();
        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FadeMs) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            IsVisible = false;
        };

        PointerPressed += (_, e) =>
        {
            Dismiss();
            e.Handled = true;
        };
        ApplySeverity(UiNotifySeverities.Info);
    }

    /// <summary>通知是否在显示（含淡入过程；开始淡出后为 false）。</summary>
    public bool IsShowing { get; private set; }

    /// <summary>当前通知的来源（插件 id 等，主程序自身为 null）。</summary>
    public string? SourceKey { get; private set; }

    /// <summary>当前显示的完整文字（含插件名称前缀）。</summary>
    public string DisplayText => _text.Text ?? string.Empty;

    /// <summary>当前级别（<see cref="UiNotifySeverities"/>）。</summary>
    public string Severity { get; private set; } = UiNotifySeverities.Info;

    /// <summary>当前通知的显示时长。</summary>
    public TimeSpan Duration => _hideTimer.Interval;

    /// <summary>文字控件（测试检查单行截断用）。</summary>
    internal TextBlock TextBlock => _text;

    /// <summary>左侧级别圆点（测试检查颜色用）。</summary>
    internal Ellipse Dot => _dot;

    /// <summary>通知按钮的 Tag（测试用）。</summary>
    internal const string ActionButtonTag = "notify-action";

    /// <summary>当前通知的按钮（测试用）。</summary>
    internal IEnumerable<Button> ActionButtons => _actions.Children.OfType<Button>();

    /// <summary>显示一条通知。</summary>
    /// <param name="sourceKey">来源标识（同一来源连续相同内容只重新计时），主程序自身可传 null。</param>
    /// <param name="sourceName">显示在文字前的来源名称（如插件名称），为空时不加前缀。</param>
    /// <param name="text">一行文字（调用方已去掉换行与控制字符）。</param>
    /// <param name="severity">级别，未知取值按 info。</param>
    /// <param name="duration">显示时长。</param>
    public void Show(string? sourceKey, string? sourceName, string text, string? severity, TimeSpan duration) =>
        Show(sourceKey, sourceName, text, severity, duration, null, null);

    /// <summary>显示一条带按钮的通知：点击按钮后关闭通知并调用 <paramref name="onAction"/>（按钮 id）。</summary>
    public void Show(string? sourceKey, string? sourceName, string text, string? severity, TimeSpan duration,
        IReadOnlyList<UiNotifyAction>? actions, Action<string>? onAction)
    {
        string display = FormatText(sourceName, text);
        string level = UiNotifySeverities.Normalize(severity);
        bool hasActions = actions is { Count: > 0 } && onAction is not null;
        bool same = IsShowing && SourceKey == sourceKey && DisplayText == display && Severity == level && !hasActions && _actions.Children.Count == 0;

        _hideTimer.Stop();
        _hideTimer.Interval = duration > TimeSpan.Zero ? duration : TimeSpan.FromMilliseconds(UiNotifyParams.DefaultDurationMs);
        _hideTimer.Start();
        if (same) return;

        _actions.Children.Clear();
        if (hasActions)
        {
            foreach (var a in actions!)
            {
                string id = a.Id;
                var btn = new Button
                {
                    Content = a.Label,
                    FontSize = 12.5,
                    Padding = new Thickness(10, 2, 10, 2),
                    MinHeight = 24,
                    CornerRadius = new CornerRadius(12),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(Color.FromArgb(0x40, 0x7C, 0x5C, 0xFF)),
                    Foreground = new SolidColorBrush(Color.Parse("#E9E4FF")),
                    Tag = ActionButtonTag
                };
                btn.Click += (_, e) =>
                {
                    e.Handled = true;
                    Dismiss();
                    onAction!(id);
                };
                _actions.Children.Add(btn);
            }
        }
        _actions.IsVisible = _actions.Children.Count > 0;

        SourceKey = sourceKey;
        Severity = level;
        _text.Text = display;
        ToolTip.SetTip(this, display);
        ApplySeverity(level);

        if (!IsShowing)
        {
            _collapseTimer.Stop();
            IsShowing = true;
            IsVisible = true;
            Opacity = 1;
            RenderTransform = ShownOffset;
        }
    }

    /// <summary>关闭当前通知（淡出后隐藏）；没有通知时不做任何事。</summary>
    public void Dismiss()
    {
        _hideTimer.Stop();
        if (!IsShowing) return;
        IsShowing = false;
        ToolTip.SetTip(this, null);
        Opacity = 0;
        RenderTransform = HiddenOffset;
        _collapseTimer.Stop();
        _collapseTimer.Start();
    }

    /// <summary>显示文字：有来源名称时为“名称 · 文本”。</summary>
    public static string FormatText(string? sourceName, string text) =>
        string.IsNullOrWhiteSpace(sourceName) ? text : sourceName.Trim() + SourceSeparator + text;

    /// <summary>级别对应的圆点颜色。</summary>
    public static Color SeverityColor(string? severity) => UiNotifySeverities.Normalize(severity) switch
    {
        UiNotifySeverities.Success => Color.Parse("#34D399"),
        UiNotifySeverities.Warning => Color.Parse("#FBBF24"),
        UiNotifySeverities.Error => Color.Parse("#F87171"),
        _ => Color.Parse("#60A5FA")
    };

    private void ApplySeverity(string severity)
    {
        var color = SeverityColor(severity);
        _dot.Fill = new SolidColorBrush(color);
        BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, color.R, color.G, color.B));
    }
}
