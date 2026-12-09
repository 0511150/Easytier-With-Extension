using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Media;
using Avalonia.VisualTree;
using EasyTierExt.App.Native;

namespace EasyTierExt.App.Controls;

// Status always measures to zero so a change in the labels cannot resize the video.
internal sealed class ViewportStatusLayer : Panel
{
    private readonly Control _status;
    private readonly Popup _popup;
    private PixelSize? _frameSize;
    private bool _nativePopupRequested;
    private bool _useNativePopup;

    public ViewportStatusLayer(Control status)
    {
        IsHitTestVisible = false;
        _status = status;
        _popup = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = PopupAnchor.TopLeft,
            PlacementGravity = PopupGravity.BottomRight,
            PlacementConstraintAdjustment = default,
            TakesFocusFromNativeControl = false,
            WindowManagerAddShadowHint = false,
            IsHitTestVisible = false
        };
        _popup.Opened += (_, _) => EnableMousePassThrough();
        Children.Add(_status);
    }

    public void SetFrameSize(PixelSize? size)
    {
        if (_frameSize == size) return;
        _frameSize = size;
        InvalidateMeasure();
    }

    public void SetNativePopup(bool useNativePopup)
    {
        _nativePopupRequested = useNativePopup;
        UpdatePresentation();
    }

    private void UpdatePresentation()
    {
        bool useNativePopup = _nativePopupRequested && OperatingSystem.IsWindows()
            && TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.HandleDescriptor == "HWND";
        if (_useNativePopup == useNativePopup) return;
        _useNativePopup = useNativePopup;
        if (useNativePopup)
        {
            Children.Remove(_status);
            _popup.Child = _status;
            Children.Add(_popup);
        }
        else
        {
            _popup.IsOpen = false;
            _popup.Child = null;
            Children.Remove(_popup);
            Children.Add(_status);
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!_useNativePopup)
            _status.Measure(StatusBounds(availableSize).Size);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var bounds = StatusBounds(finalSize);
        if (_useNativePopup)
        {
            _popup.HorizontalOffset = bounds.X;
            _popup.VerticalOffset = bounds.Y;
            _popup.MaxWidth = bounds.Width;
            _popup.MaxHeight = bounds.Height;
            _popup.IsOpen = bounds.Width > 0 && bounds.Height > 0 && this.IsAttachedToVisualTree();
        }
        else
        {
            _status.Measure(bounds.Size);
            _status.Arrange(bounds);
        }
        return finalSize;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdatePresentation();
        InvalidateArrange();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _popup.IsOpen = false;
        base.OnDetachedFromVisualTree(e);
    }

    private Rect StatusBounds(Size availableSize)
    {
        var picture = _frameSize is { } frame && double.IsFinite(availableSize.Width) && double.IsFinite(availableSize.Height)
            ? ViewportGeometry.FitImage(availableSize, frame.Width, frame.Height)
            : new Rect(availableSize);
        double insetX = Math.Min(10, picture.Width / 2);
        double insetY = Math.Min(8, picture.Height / 2);
        return new Rect(picture.X + insetX, picture.Y + insetY, picture.Width - 2 * insetX, picture.Height - 2 * insetY);
    }

    private void EnableMousePassThrough()
    {
        if (TopLevel.GetTopLevel(_status) is not PopupRoot root
            || root.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return;
        root.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        root.TransparencyBackgroundFallback = Brushes.Transparent;
        root.Background = Brushes.Transparent;

        const int extendedStyleIndex = -20;
        const int transparent = 0x20;
        const int layered = 0x80000;
        const int noActivate = 0x08000000;
        const uint alphaFlag = 2;
        const uint keepPositionAndSize = 0x0001 | 0x0002;
        const uint preserveFocus = 0x0010;
        int style = GetWindowLong(hwnd, extendedStyleIndex);
        SetWindowLong(hwnd, extendedStyleIndex, style | transparent | layered | noActivate);
        if ((style & layered) == 0)
            SetLayeredWindowAttributes(hwnd, 0, 255, alphaFlag);
        // Avalonia's native popups are topmost by default. This one only belongs above its owner.
        SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, keepPositionAndSize | preserveFocus);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
