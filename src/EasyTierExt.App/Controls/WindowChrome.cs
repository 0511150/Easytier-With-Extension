using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Path = Avalonia.Controls.Shapes.Path;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// Windows 上去掉系统标题栏：页面顶栏兼作标题栏（可拖动、双击最大化），最小化 / 最大化 / 关闭按钮画在顶栏最右侧。
/// macOS / Linux 保留系统标题栏（红绿灯与窗口管理器的标题栏由系统处理）。
/// </summary>
internal static class WindowChrome
{
    /// <summary>顶栏兼作标题栏（当前只在 Windows 上）。</summary>
    public static bool Enabled { get; set; } = OperatingSystem.IsWindows();

    private static readonly IBrush HoverBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
    private static readonly IBrush CloseHoverBrush = new SolidColorBrush(Color.FromRgb(232, 17, 35));
    private static readonly IBrush GlyphBrush = new SolidColorBrush(Color.FromRgb(209, 213, 219));

    /// <summary>
    /// 扩展客户区到整个窗口（不画系统标题栏，保留边框缩放与阴影）；最大化时按 <see cref="Window.OffScreenMargin"/> 内缩 <paramref name="root"/>，
    /// 内容不会伸出屏幕。
    /// </summary>
    public static void Apply(Window window, Control root)
    {
        if (!Enabled) return;
        window.ExtendClientAreaToDecorationsHint = true;
        window.ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
        window.ExtendClientAreaTitleBarHeightHint = -1;
        void UpdateMargin() => root.Margin = window.WindowState == WindowState.Maximized ? window.OffScreenMargin : default;
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty || e.Property == Window.OffScreenMarginProperty) UpdateMargin();
        };
    }

    /// <summary>
    /// 让 <paramref name="region"/> 可拖动窗口、双击最大化 / 还原（<paramref name="maximize"/> 为 false 时双击不处理）。点在按钮、输入框等可交互控件上时不处理。
    /// </summary>
    public static void MakeDragRegion(Window window, Control region, bool maximize = true)
    {
        if (!Enabled) return;
        region.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(region).Properties.IsLeftButtonPressed || IsInteractive(e.Source)) return;
            if (e.ClickCount == 2)
            {
                if (!maximize) return;
                ToggleMaximize(window);
                e.Handled = true;
                return;
            }
            window.BeginMoveDrag(e);
        };
    }

    private static bool IsInteractive(object? source)
    {
        for (var c = source as StyledElement; c is not null; c = c.Parent)
        {
            if (c is Button or TextBox or ComboBox or ToggleSwitch or CheckBox or Border { Tag: CaptionTag }) return true;
            // 可点的文字（如版本号、Update 链接）
            if (c is TextBlock { Cursor: not null } link && link.Cursor != Cursor.Default) return true;
        }
        return false;
    }

    // Use the full title-bar width for tools on narrow windows. This also keeps the
    // network button and window controls reachable when the sidebar is widened.
    public static void ArrangeTitleTools(Grid grid, Border status, Border slot, Panel notificationLayer)
    {
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        status.ClipToBounds = true;
        slot.HorizontalAlignment = HorizontalAlignment.Right;
        slot.Margin = new Thickness(12, 4, 12, 4);
        void Arrange()
        {
            bool hasTools = slot.Child is not null;
            bool hasStatus = status.Child is { IsVisible: true };
            bool narrow = hasTools && grid.Bounds.Width < 650;
            bool shareRow = hasTools && !narrow;
            grid.ColumnDefinitions[2].Width = shareRow ? GridLength.Auto : new GridLength(0);
            status.MaxWidth = shareRow ? grid.Bounds.Width * 0.55 : double.PositiveInfinity;
            Grid.SetColumnSpan(status, shareRow ? 1 : 2);
            Grid.SetRow(slot, narrow ? 1 : 0);
            Grid.SetColumn(slot, narrow ? 0 : 3);
            Grid.SetColumnSpan(slot, narrow ? grid.ColumnDefinitions.Count : 1);
            slot.IsVisible = hasTools;
            // A transient notice sits just below a busy title bar so actions stay clickable.
            notificationLayer.RenderTransform = hasStatus || (hasTools && !narrow)
                ? new TranslateTransform(0, grid.Bounds.Height - grid.RowDefinitions[0].ActualHeight / 2 + 19)
                : null;
        }
        grid.SizeChanged += (_, _) => Arrange();
        slot.PropertyChanged += (_, e) => { if (e.Property == Border.ChildProperty) Arrange(); };
        Control? currentStatus = status.Child;
        void OnStatusVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.IsVisibleProperty) Arrange();
        }
        if (currentStatus is not null) currentStatus.PropertyChanged += OnStatusVisibilityChanged;
        status.PropertyChanged += (_, e) =>
        {
            if (e.Property != Border.ChildProperty) return;
            if (currentStatus is not null) currentStatus.PropertyChanged -= OnStatusVisibilityChanged;
            currentStatus = status.Child;
            if (currentStatus is not null) currentStatus.PropertyChanged += OnStatusVisibilityChanged;
            Arrange();
        };
        Arrange();
    }

    public static void ToggleMaximize(Window window) =>
        window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>
    /// 顶栏右侧的最小化 / 最大化（还原）/ 关闭按钮，高度与顶栏一致；<paramref name="minimizeOnly"/> 时只有最小化（主窗口：关闭从托盘退出）。
    /// 未启用时返回不可见的空面板。
    /// </summary>
    public static Control CreateCaptionButtons(Window window, double height = 46, bool minimizeOnly = false)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Stretch, IsVisible = Enabled };
        if (!Enabled) return panel;

        var maxGlyph = new Path { Stroke = GlyphBrush, StrokeThickness = 1, Width = 10, Height = 10, Stretch = Stretch.None };
        void UpdateMaxGlyph() => maxGlyph.Data = Geometry.Parse(window.WindowState == WindowState.Maximized
            ? "M2.5,0.5 H9.5 V7.5 M0.5,2.5 H7.5 V9.5 H0.5 Z"
            : "M0.5,0.5 H9.5 V9.5 H0.5 Z");
        UpdateMaxGlyph();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty) UpdateMaxGlyph();
        };

        panel.Children.Add(new Border
        {
            Width = 1,
            Height = 14,
            Background = new SolidColorBrush(Color.FromRgb(58, 58, 66)),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Tag = CaptionSeparatorTag
        });
        panel.Children.Add(CaptionButton(new Path { Data = Geometry.Parse("M0,0.5 H10"), Stroke = GlyphBrush, StrokeThickness = 1, Width = 10, Height = 1 },
            Tr("最小化", "Minimize"), HoverBrush, height, () => window.WindowState = WindowState.Minimized));
        if (minimizeOnly) return panel;
        var max = CaptionButton(maxGlyph, Tr("最大化", "Maximize"), HoverBrush, height, () => ToggleMaximize(window));
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty)
                ToolTip.SetTip(max, window.WindowState == WindowState.Maximized ? Tr("还原", "Restore") : Tr("最大化", "Maximize"));
        };
        panel.Children.Add(max);
        panel.Children.Add(CaptionButton(new Path { Data = Geometry.Parse("M0,0 L10,10 M10,0 L0,10"), Stroke = GlyphBrush, StrokeThickness = 1, Width = 10, Height = 10 },
            Tr("关闭", "Close"), CloseHoverBrush, height, window.Close));
        return panel;
    }

    /// <summary>标题栏按钮：用 Border 自绘（悬停底色由自己控制，不受按钮主题样式影响），松开时在按钮内才执行。</summary>
    private static Border CaptionButton(Control glyph, string tip, IBrush hover, double height, Action click)
    {
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var btn = new Border
        {
            Width = 46,
            Height = height,
            Background = Brushes.Transparent,
            Child = glyph,
            Tag = CaptionTag
        };
        ToolTip.SetTip(btn, tip);
        Avalonia.Automation.AutomationProperties.SetName(btn, tip);
        btn.PointerEntered += (_, _) => btn.Background = hover;
        btn.PointerExited += (_, _) => btn.Background = Brushes.Transparent;
        btn.PointerPressed += (_, e) => e.Handled = true; // 不触发顶栏拖动
        btn.PointerReleased += (_, e) =>
        {
            e.Handled = true;
            if (e.InitialPressMouseButton == MouseButton.Left && new Rect(btn.Bounds.Size).Contains(e.GetPosition(btn))) click();
        };
        return btn;
    }

    internal const string CaptionTag = "window-caption-button";
    internal const string CaptionSeparatorTag = "window-caption-separator";
}
