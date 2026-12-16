using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 深色模态对话框（替代 WinUI ContentDialog）：消息、确认与自定义内容三种用法。
/// owner 不可见（如程序驻留托盘）时以独立窗口显示。
/// </summary>
public static class AppDialogs
{
    private static readonly IBrush DialogBackground = new SolidColorBrush(Color.FromRgb(32, 32, 36));
    private static readonly IBrush DialogBorder = new SolidColorBrush(Color.FromRgb(52, 52, 60));
    private static readonly IBrush TitleBrush = new SolidColorBrush(Color.FromRgb(243, 244, 246));
    private static readonly IBrush BodyBrush = new SolidColorBrush(Color.FromRgb(209, 213, 219));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.FromRgb(59, 130, 246));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
    private static readonly IBrush ButtonBrush = new SolidColorBrush(Color.FromRgb(46, 46, 54));

    public static Task ShowMessageAsync(Window? owner, string title, string message) =>
        ShowCustomAsync(owner, title, CreateMessageText(message), primaryText: null, closeText: Tr("确定", "OK"));

    public static Task<bool> ShowConfirmAsync(
        Window? owner,
        string title,
        string message,
        string? primaryText = null,
        string? closeText = null,
        bool danger = false) =>
        ShowCustomAsync(owner, title, CreateMessageText(message), primaryText ?? Tr("确定", "OK"), closeText, danger: danger);

    /// <summary>
    /// 显示自定义内容的对话框。点击主按钮时若提供了 <paramref name="onPrimary"/>，其返回 false 则保持对话框打开（用于校验输入）。
    /// 返回 true 表示以主按钮关闭。
    /// </summary>
    public static async Task<bool> ShowCustomAsync(
        Window? owner,
        string title,
        Control content,
        string? primaryText,
        string? closeText = null,
        Func<Task<bool>>? onPrimary = null,
        bool danger = false,
        double width = 460)
    {
        bool result = false;
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = TitleBrush,
            TextWrapping = TextWrapping.Wrap
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = string.IsNullOrEmpty(primaryText) ? HorizontalAlignment.Center : HorizontalAlignment.Right,
            Spacing = 8
        };

        Action? closeDialog = null;

        if (!string.IsNullOrEmpty(primaryText))
        {
            var primary = new Button
            {
                Content = primaryText,
                MinWidth = 96,
                Background = danger ? DangerBrush : AccentBrush,
                Foreground = Brushes.White,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                IsDefault = true
            };
            primary.Click += async (_, _) =>
            {
                if (onPrimary is not null)
                {
                    primary.IsEnabled = false;
                    bool ok;
                    try
                    {
                        ok = await onPrimary();
                    }
                    finally
                    {
                        primary.IsEnabled = true;
                    }
                    if (!ok)
                    {
                        return;
                    }
                }
                result = true;
                closeDialog?.Invoke();
            };
            buttons.Children.Add(primary);
        }

        var close = new Button
        {
            Content = closeText ?? Tr("取消", "Cancel"),
            MinWidth = 96,
            Background = string.IsNullOrEmpty(primaryText) ? AccentBrush : ButtonBrush,
            Foreground = string.IsNullOrEmpty(primaryText) ? Brushes.White : BodyBrush,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            IsCancel = true
        };
        close.Click += (_, _) => closeDialog?.Invoke();
        buttons.Children.Add(close);

        var body = new ScrollViewer
        {
            Content = content,
            MaxHeight = 560,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var layout = new DockPanel { Margin = new Thickness(24, 20, 24, 20), LastChildFill = true };
        DockPanel.SetDock(titleBlock, Dock.Top);
        titleBlock.Margin = new Thickness(0, 0, 0, 14);
        DockPanel.SetDock(buttons, Dock.Bottom);
        buttons.Margin = new Thickness(0, 20, 0, 0);
        layout.Children.Add(titleBlock);
        layout.Children.Add(buttons);
        layout.Children.Add(body);

        // 优先在主窗口 OverlayLayer 内以模态遮罩弹出，不创建额外系统窗口打断用户
        if (owner is { IsVisible: true } && OverlayLayer.GetOverlayLayer(owner) is { } overlayLayer)
        {
            var tcs = new TaskCompletionSource();
            var card = new Border
            {
                Width = Math.Min(width, Math.Max(300, owner.ClientSize.Width - 32)),
                MaxHeight = Math.Max(240, owner.ClientSize.Height - 40),
                Background = DialogBackground,
                BorderBrush = DialogBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 12, Blur = 36, Color = Color.FromArgb(170, 0, 0, 0) }),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = true,
                Child = layout
            };
            var backdrop = new Grid
            {
                Background = new SolidColorBrush(Color.FromArgb(145, 0, 0, 0)),
                Children = { card }
            };
            void CloseOverlay()
            {
                if (!tcs.Task.IsCompleted)
                {
                    overlayLayer.Children.Remove(backdrop);
                    tcs.TrySetResult();
                }
            }
            closeDialog = CloseOverlay;
            card.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    CloseOverlay();
                    e.Handled = true;
                }
            };
            overlayLayer.Children.Add(backdrop);
            card.Focus();
            await tcs.Task;
            return result;
        }

        // 仅在窗口不可见（如程序驻留托盘）时回退为独立窗口
        var dialog = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 760,
            CanResize = false,
            ShowInTaskbar = owner is null || !owner.IsVisible,
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            RequestedThemeVariant = ThemeVariant.Dark,
            Background = DialogBackground,
            Content = new Border
            {
                BorderBrush = DialogBorder,
                BorderThickness = new Thickness(1),
                Child = layout
            }
        };
        if ((owner?.Icon ?? TryCreateAppIcon()) is { } icon)
        {
            dialog.Icon = icon;
        }
        closeDialog = dialog.Close;
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                dialog.Close();
                e.Handled = true;
            }
        };

        var closed = new TaskCompletionSource();
        dialog.Closed += (_, _) => closed.TrySetResult();
        dialog.Show();
        await closed.Task;
        return result;
    }

    private static WindowIcon? TryCreateAppIcon()
    {
        try
        {
            return Native.TrayIconService.CreateAppIcon();
        }
        catch
        {
            return null;
        }
    }

    private static Control CreateMessageText(string message) => new SelectableTextBlock
    {
        Text = message,
        FontSize = 14,
        Foreground = BodyBrush,
        TextWrapping = TextWrapping.Wrap
    };
}
