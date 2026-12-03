using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using EasyTierExt.Contracts.Ipc;

namespace EasyTierExt.App.Controls;

/// <summary>
/// <c>ui.showScreenLabels</c>（<see cref="HostFeatures.ScreenLabels"/>）：在本机显示器上显示大号圆角标签（如“识别显示器”的编号），
/// 每个标签是一个无边框、置顶、不抢焦点的小窗口，到时自动关闭。同一插件的新请求替换旧标签。只能在界面线程调用。
/// </summary>
public static class ScreenLabelOverlay
{
    /// <summary>标签窗口的大小（与设备无关的像素）。</summary>
    public const double LabelWidth = 220;
    public const double LabelHeight = 190;

    private static readonly Dictionary<string, (List<Window> Windows, DispatcherTimer Timer)> Shown = new(StringComparer.Ordinal);

    /// <summary>当前为插件显示的标签窗口（测试用）。</summary>
    internal static IReadOnlyList<Window> WindowsOf(string pluginId) =>
        Shown.TryGetValue(pluginId, out var s) ? s.Windows : [];

    public static void Show(TopLevel owner, string pluginId, IReadOnlyList<UiScreenLabel> labels, int durationMs)
    {
        Clear(pluginId);
        if (labels.Count == 0) return;

        var screens = owner.Screens?.All ?? [];
        var windows = new List<Window>();
        foreach (var label in labels)
        {
            PixelRect? area = label is { X: { } x, Y: { } y, W: { } w, H: { } h }
                ? new PixelRect(x, y, w, h)
                : label.Display is { } d && d < screens.Count ? screens[d].Bounds : null;
            if (area is not { } rect) continue;

            double scaling = owner.Screens?.ScreenFromPoint(rect.Center)?.Scaling ?? 1;
            var window = CreateWindow(label);
            var size = new PixelSize((int)Math.Round(LabelWidth * scaling), (int)Math.Round(LabelHeight * scaling));
            window.Position = new PixelPoint(rect.Center.X - size.Width / 2, rect.Center.Y - size.Height / 2);
            window.Show();
            windows.Add(window);
        }
        if (windows.Count == 0) return;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };
        timer.Tick += (_, _) => Clear(pluginId);
        timer.Start();
        Shown[pluginId] = (windows, timer);
    }

    /// <summary>关闭插件当前显示的标签（插件退出时也调用）。</summary>
    public static void Clear(string pluginId)
    {
        if (!Shown.Remove(pluginId, out var shown)) return;
        shown.Timer.Stop();
        foreach (var w in shown.Windows)
        {
            try { w.Close(); } catch { }
        }
    }

    private static Window CreateWindow(UiScreenLabel label)
    {
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = label.Text,
            FontSize = label.Text.Length <= 3 ? 88 : 40,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = LabelWidth - 24
        });
        if (!string.IsNullOrWhiteSpace(label.Subtitle))
        {
            stack.Children.Add(new TextBlock
            {
                Text = label.Subtitle,
                FontSize = 15,
                Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = LabelWidth - 24
            });
        }
        return new Window
        {
            Width = LabelWidth,
            Height = LabelHeight,
            SystemDecorations = SystemDecorations.None,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Title = label.Text,
            Content = new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.FromArgb(235, 30, 30, 36)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(124, 92, 255)),
                BorderThickness = new Thickness(3),
                Child = stack
            }
        };
    }
}
