using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

public sealed class NetworkStatusButton : Button
{
    private readonly Ellipse _dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _count = new() { FontSize = 12 };
    private static readonly IBrush OnlineBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush OfflineBrush = new SolidColorBrush(Color.Parse("#6B7280"));
    private readonly TextBlock _arrow = new() { Text = "▾", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private Func<Task>? _open;

    public NetworkStatusButton()
    {
        Background = new SolidColorBrush(Color.Parse("#232329"));
        Foreground = new SolidColorBrush(Color.Parse("#D1D5DB"));
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(10, 4);
        MinHeight = 0;
        VerticalAlignment = VerticalAlignment.Center;
        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _dot, _count, _arrow } };
        SetOnlineCount(0);
        SetAction(null, null);
        Click += async (_, _) => { if (_open is { } open) await open(); };
    }

    internal void SetOnlineCount(int count)
    {
        _count.Text = Tr($"在线网络: {count}", $"Online networks: {count}");
        _dot.Fill = count > 0 ? OnlineBrush : OfflineBrush;
        if (_open is null) AutomationProperties.SetName(this, _count.Text);
    }

    internal void SetAction(Func<Task>? open, string? hint)
    {
        _open = open;
        _arrow.IsVisible = Focusable = IsHitTestVisible = open is not null;
        Cursor = open is null ? null : new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, hint);
        AutomationProperties.SetName(this, open is null ? _count.Text : Tr("网络与设备配对", "Networks and device pairing"));
        AutomationProperties.SetHelpText(this, hint ?? string.Empty);
    }
}
