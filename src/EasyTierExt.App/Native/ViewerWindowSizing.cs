using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace EasyTierExt.App.Native;

internal sealed class ViewerWindowSizing
{
    private static readonly ConditionalWeakTable<Window, ViewerWindowSizing> Windows = new();
    private string? _session;
    private bool _handled;
    private Control? _pendingView;

    private ViewerWindowSizing(Window window)
    {
        window.Resized += (_, e) =>
        {
            if (_session is not null && e.Reason == WindowResizeReason.User)
                _handled = true;
        };
    }

    public static void Apply(Window window, string session, PixelSize? video, Control view, Func<Size> getInsets)
    {
        var state = Windows.GetValue(window, static window => new ViewerWindowSizing(window));
        if (state._session != session)
        {
            state._session = session;
            state._handled = false;
            state._pendingView = null;
        }
        if (state._handled || state._pendingView == view || video is not { } frame)
            return;

        state._pendingView = view;
        Dispatcher.UIThread.Post(() =>
        {
            if (state._session != session || state._pendingView != view)
                return;

            state._pendingView = null;
            if (state._handled || TopLevel.GetTopLevel(view) != window)
                return;

            state._handled = true;
            if (window.WindowState == WindowState.Normal)
                Resize(window, frame, getInsets);
        }, DispatcherPriority.Loaded);
    }

    private static void Resize(Window window, PixelSize frame, Func<Size> getInsets)
    {
        window.UpdateLayout();
        var insets = getInsets();
        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        var frameSize = window.FrameSize ?? window.ClientSize;
        double frameWidth = Math.Max(0, frameSize.Width - window.ClientSize.Width);
        double frameHeight = Math.Max(0, frameSize.Height - window.ClientSize.Height);
        var available = screen is null
            ? new Size(double.PositiveInfinity, double.PositiveInfinity)
            : new Size(screen.WorkingArea.Width / screen.Scaling - frameWidth, screen.WorkingArea.Height / screen.Scaling - frameHeight);
        var size = ViewportGeometry.ComputeViewerWindowSize(frame.Width, frame.Height, insets,
            new Size(window.MinWidth, window.MinHeight), available);
        window.Width = size.Width;
        window.Height = size.Height;
        window.UpdateLayout();

        // 顶栏在目标宽度下可能换行。宽度保持不变，按此时的顶栏高度校准画面。
        var arrangedInsets = getInsets();
        var height = ViewportGeometry.CalibrateViewerHeight(frame.Width, frame.Height, size.Width,
            arrangedInsets, window.MinHeight, available.Height);
        if (arrangedInsets != insets)
        {
            size = new Size(size.Width, height);
            window.Height = size.Height;
        }

        if (screen is not null && window.IsVisible)
        {
            var area = screen.WorkingArea;
            int outerWidth = (int)Math.Ceiling((size.Width + frameWidth) * screen.Scaling);
            int outerHeight = (int)Math.Ceiling((size.Height + frameHeight) * screen.Scaling);
            window.Position = new PixelPoint(
                Math.Clamp(window.Position.X, area.X, Math.Max(area.X, area.Right - outerWidth)),
                Math.Clamp(window.Position.Y, area.Y, Math.Max(area.Y, area.Bottom - outerHeight)));
        }
    }
}
