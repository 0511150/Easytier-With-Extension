using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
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
    private readonly ScaleTransform _scale = new();
    private static readonly IBrush Rest = new SolidColorBrush(Color.Parse("#232329"));
    private static readonly IBrush Hover = new SolidColorBrush(Color.Parse("#3B3B46"));
    private static readonly IBrush Pressed = new SolidColorBrush(Color.Parse("#494653"));

    public NetworkStatusButton()
    {
        Background = Rest;
        var duration = TimeSpan.FromMilliseconds(110);
        Transitions = new Transitions { new BrushTransition { Property = BackgroundProperty, Duration = duration } };
        _scale.Transitions = new Transitions
        {
            new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = duration, Easing = new CubicEaseOut() },
            new DoubleTransition { Property = ScaleTransform.ScaleYProperty, Duration = duration, Easing = new CubicEaseOut() }
        };
        RenderTransformOrigin = RelativePoint.Center;
        RenderTransform = _scale;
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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsPointerOverProperty && change.Property != IsPressedProperty &&
            change.Property != IsEffectivelyEnabledProperty && change.Property != IsVisibleProperty) return;
        bool active = IsVisible && IsEffectivelyEnabled;
        bool pressed = active && IsPressed;
        Background = pressed ? Pressed : active && IsPointerOver ? Hover : Rest;
        _scale.ScaleX = _scale.ScaleY = pressed ? 0.95 : 1;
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
