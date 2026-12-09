using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

public sealed class NetworkStatusButton : Button
{
    private Func<Task>? _open;

    public NetworkStatusButton()
    {
        Background = new SolidColorBrush(Color.Parse("#232329"));
        Foreground = new SolidColorBrush(Color.Parse("#D1D5DB"));
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(10, 4);
        MinHeight = 0;
        VerticalAlignment = VerticalAlignment.Center;
        FontSize = 12;
        Cursor = new Cursor(StandardCursorType.Hand);
        SetAction(null, null);
        Click += async (_, _) => { if (_open is { } open) await open(); };
    }

    internal void SetAction(Func<Task>? open, string? hint)
    {
        _open = open;
        IsVisible = Focusable = IsHitTestVisible = open is not null;
        string label = Tr("配对设备", "Pair devices");
        Content = label;
        ToolTip.SetTip(this, hint);
        AutomationProperties.SetName(this, label);
        AutomationProperties.SetHelpText(this, hint ?? string.Empty);
    }
}
