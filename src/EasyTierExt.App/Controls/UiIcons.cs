using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using ShapePath = Avalonia.Controls.Shapes.Path;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 声明式界面的内置线条图标（24×24 坐标、2px 圆头描边，按需缩放），名称见 <see cref="UiIconNames"/>。
/// 用矢量路径绘制，不依赖图标字体，三个平台显示一致。
/// </summary>
internal static class UiIcons
{
    private const string FileOutline = "M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z M14 3v5h5";

    private static readonly Dictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        [UiIconNames.Folder] = "M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z",
        [UiIconNames.File] = FileOutline,
        [UiIconNames.Document] = FileOutline + " M9 13h6 M9 17h4",
        [UiIconNames.Archive] = FileOutline + " M11 5h1 M11 8h1 M11 11h1 M10.5 14h2v3.5h-2z",
        [UiIconNames.Image] = "M5 4h14a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M3 16l5-5 5 5 2-2 6 6 M15 8.5h0.01",
        [UiIconNames.Video] = "M5 4h14a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M10 9l5 3-5 3z",
        [UiIconNames.Audio] = "M9 18V5l11-2v13 M9 18a3 3 0 1 1-6 0a3 3 0 1 1 6 0z M20 16a3 3 0 1 1-6 0a3 3 0 1 1 6 0z",
        [UiIconNames.Code] = FileOutline + " M10 12l-2 2.5 2 2.5 M14 12l2 2.5-2 2.5",
        [UiIconNames.Download] = "M12 4v11 M7 10l5 5 5-5 M5 20h14",
        [UiIconNames.Upload] = "M12 16V5 M7 10l5-5 5 5 M5 20h14",
        [UiIconNames.Refresh] = "M20 12a8 8 0 1 1-2.34-5.66 M20 4v5h-5",
        [UiIconNames.Plus] = "M12 5v14 M5 12h14",
        [UiIconNames.External] = "M14 4h6v6 M20 4l-9 9 M18 14v4a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4",
        [UiIconNames.ChevronRight] = "M9 6l6 6-6 6",
        [UiIconNames.ChevronDown] = "M6 9l6 6 6-6",
        [UiIconNames.Link] = "M10 14a4 4 0 0 0 5.66 0l3-3a4 4 0 0 0-5.66-5.66l-1 1 M14 10a4 4 0 0 0-5.66 0l-3 3a4 4 0 0 0 5.66 5.66l1-1",
        [UiIconNames.User] = "M12 4a4 4 0 1 1 0 8a4 4 0 1 1 0-8z M4 20a8 8 0 0 1 16 0",
        [UiIconNames.Play] = "M7 4l13 8-13 8z",
        [UiIconNames.Stop] = "M6 6h12v12H6z",
        [UiIconNames.Restart] = "M4 12a8 8 0 1 0 2.34-5.66 M4 4v5h5 M10.5 9.2l4.5 2.8-4.5 2.8z",
        [UiIconNames.Power] = "M12 3v8 M6.34 6.34a8 8 0 1 0 11.32 0",
        [UiIconNames.Unlink] = "M8 11.2a3.2 3.2 0 0 0 4.53 0l2.4-2.4a3.2 3.2 0 0 0-4.53-4.53l-0.8 0.8 M11.2 8a3.2 3.2 0 0 0-4.53 0l-2.4 2.4a3.2 3.2 0 0 0 4.53 4.53l0.8-0.8 M16 16l5 5 M21 16l-5 5",
        [UiIconNames.Mouse] = "M12 3a6 6 0 0 1 6 6v6a6 6 0 0 1-12 0V9a6 6 0 0 1 6-6z M12 7v4",
        [UiIconNames.Volume] = "M4 9h4l5-4v14l-5-4H4z M16.5 9a4 4 0 0 1 0 6 M19 6.5a7.5 7.5 0 0 1 0 11",
        [UiIconNames.More] ="M6 12h0.01 M12 12h0.01 M18 12h0.01",
        [UiIconNames.CheckCircle] = "M12 3a9 9 0 1 1 0 18a9 9 0 1 1 0-18z M8 12l3 3 5-6",
        [UiIconNames.Close] = "M6 6l12 12 M18 6L6 18",
        [UiIconNames.Check] = "M5 12.5l4.5 4.5L19 7",
        [UiIconNames.Warning] = "M12 3l10 18H2z M12 10v4 M12 17.5h0.01",
        [UiIconNames.FilePlus] = "M13 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h5 M13 3l6 6 M13 3v6h6 M19 13v8 M15 17h8",
        [UiIconNames.Settings] = "M4 7h9 M17 7h3 M15 5v4 M4 17h3 M11 17h9 M9 15v4",
        [UiIconNames.Copy] = "M9 9h10a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H9a1 1 0 0 1-1-1V10a1 1 0 0 1 1-1z M5 15H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v1",
        [UiIconNames.Trash] = "M4 7h16 M9 7V4h6v3 M6 7l1 13h10l1-13 M10 11v5 M14 11v5",
        [UiIconNames.Edit] = "M4 20h4L19 9l-4-4L4 16z M13 7l4 4",
        [UiIconNames.Monitor] = "M4 4h16a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1z M8 20h8 M12 16v4",
        [UiIconNames.Wifi] = "M1.42 9a16 16 0 0 1 21.16 0 M5 12.55a11 11 0 0 1 14 0 M8.53 16.11a6 6 0 0 1 6.95 0 M12 20h0.01",
        [UiIconNames.Globe] = "M12 3a9 9 0 1 1 0 18a9 9 0 1 1 0-18z M3 12h18 M12 3a13.5 13.5 0 0 1 0 18 M12 3a13.5 13.5 0 0 0 0 18",
        [UiIconNames.Lock] = "M6 11h12a1 1 0 0 1 1 1v8a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1v-8a1 1 0 0 1 1-1z M8 11V7a4 4 0 0 1 8 0v4",
        [UiIconNames.Cloud] = "M17.5 19H8a6 6 0 1 1 5.7-7.9h1.3a4 4 0 0 1 2.5 7.9z",
        [UiIconNames.Network] = "M9 3h6v5H9z M3 16h6v5H3z M15 16h6v5h-6z M12 8v4 M6 16v-4h12v4",
        [UiIconNames.Search] = "M11 4a7 7 0 1 0 0 14a7 7 0 1 0 0-14z M20 20l-3.9-3.9",
        [UiIconNames.WifiOff] = "M1.42 9a16 16 0 0 1 21.16 0 M5 12.55a11 11 0 0 1 14 0 M8.5 14.5l7 7 M15.5 14.5l-7 7"
    };

    private static readonly Dictionary<string, Geometry> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>是否为已知图标名。</summary>
    public static bool IsKnown(string? name) => name is not null && Paths.ContainsKey(name);

    /// <summary>创建颜色跟随 <paramref name="owner"/> 前景色（如按钮文字颜色，含悬停 / 禁用状态）的图标；未知名称返回 null。</summary>
    public static Control? CreateFollowingForeground(string? name, double size, Avalonia.Controls.Primitives.TemplatedControl owner)
    {
        var icon = Create(name, size, Brushes.White);
        if (icon is Viewbox { Child: Canvas canvas } && canvas.Children.Count > 0 && canvas.Children[0] is ShapePath path)
        {
            path.Bind(Shape.StrokeProperty, owner.GetObservable(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty));
        }
        return icon;
    }

    /// <summary>按钮内容设为“图标 + 文字”（图标颜色跟随按钮文字颜色）。</summary>
    public static void SetLabeledContent(Button button, string icon, string text)
    {
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
        if (CreateFollowingForeground(icon, 15, button) is { } glyph)
        {
            glyph.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            row.Children.Add(glyph);
        }
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        button.Content = row;
    }

    /// <summary>
    /// 只有图标的方形按钮（刷新、设置等），悬停提示与无障碍名称为 <paramref name="tip"/>；
    /// <paramref name="bordered"/> 为 true 时带普通按钮的背景与边框（与旁边的文字按钮并排时用）。
    /// </summary>
    public static Button IconButton(string name, string tip, bool bordered = true, double size = 34)
    {
        var btn = new Button
        {
            Width = size,
            Height = size,
            MinWidth = 0,
            Padding = new Avalonia.Thickness(0),
            CornerRadius = new Avalonia.CornerRadius(8),
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        if (!bordered)
        {
            btn.Background = Brushes.Transparent;
            btn.BorderThickness = new Avalonia.Thickness(0);
        }
        btn.Content = CreateFollowingForeground(name, 17, btn);
        ToolTip.SetTip(btn, tip);
        Avalonia.Automation.AutomationProperties.SetName(btn, tip);
        return btn;
    }

    /// <summary>创建图标控件；未知名称返回 null。</summary>
    public static Control? Create(string? name, double size, IBrush brush, double strokeThickness = 2)
    {
        if (name is null || !Paths.TryGetValue(name, out var data)) return null;
        if (!Cache.TryGetValue(name, out var geometry))
        {
            geometry = Geometry.Parse(data);
            Cache[name] = geometry;
        }
        var path = new ShapePath
        {
            Data = geometry,
            Stroke = brush,
            StrokeThickness = strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        var canvas = new Canvas { Width = 24, Height = 24, Children = { path } };
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Child = canvas,
            Tag = name
        };
    }
}
