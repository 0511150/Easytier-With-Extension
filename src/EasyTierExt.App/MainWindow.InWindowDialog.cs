using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 画在主窗口内的确认框（不弹出新窗口）：半透明遮罩 + 居中卡片；点遮罩、按 Esc 或“取消”为取消。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>窗口内确认框的遮罩、确认与取消按钮的 Tag（测试用）。</summary>
    internal const string InWindowDialogTag = "in-window-dialog";
    internal const string InWindowDialogConfirmTag = "in-window-dialog-confirm";
    internal const string InWindowDialogCancelTag = "in-window-dialog-cancel";

    /// <summary>在主窗口内显示确认框；确认返回 true。</summary>
    internal Task<bool> ConfirmInWindowAsync(string title, string message, string primaryText, bool danger = false)
    {
        var done = new TaskCompletionSource<bool>();
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (UiIcons.Create(UiIconNames.Warning, 22, danger ? RgbBrush(248, 113, 113) : RgbBrush(251, 191, 36)) is { } icon)
        {
            icon.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(icon);
        }
        header.Children.Add(new TextBlock
        {
            Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = RgbBrush(243, 244, 246),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
        });

        var cancel = new Button
        {
            Tag = InWindowDialogCancelTag, MinWidth = 88, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        UiIcons.SetLabeledContent(cancel, UiIconNames.Close, Tr("取消", "Cancel"));
        var confirm = new Button
        {
            Tag = InWindowDialogConfirmTag, MinWidth = 88, HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = danger ? RgbBrush(220, 38, 38) : RgbBrush(124, 92, 255), Foreground = Brushes.White
        };
        UiIcons.SetLabeledContent(confirm, UiIconNames.Check, primaryText);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);

        var body = new StackPanel { Spacing = 14 };
        body.Children.Add(header);
        body.Children.Add(new TextBlock { Text = message, FontSize = 13, Foreground = RgbBrush(209, 213, 219), TextWrapping = TextWrapping.Wrap, LineHeight = 20 });
        body.Children.Add(buttons);

        var card = new Border
        {
            Width = 440,
            MaxWidth = 440,
            Background = RgbBrush(32, 32, 36),
            BorderBrush = RgbBrush(58, 58, 66),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = true,
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 32, Color = Color.FromArgb(150, 0, 0, 0) }),
            Child = body
        };
        var layer = new Grid
        {
            Tag = InWindowDialogTag,
            Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
            ZIndex = 1000,
            Children = { card }
        };
        Grid.SetColumnSpan(layer, 2);

        void Close(bool result)
        {
            if (done.Task.IsCompleted) return;
            RootGrid.Children.Remove(layer);
            done.TrySetResult(result);
        }

        confirm.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        // 点卡片外的遮罩视为取消
        layer.PointerPressed += (_, e) =>
        {
            if (e.Source is Visual v && (ReferenceEquals(v, card) || card.IsVisualAncestorOf(v))) return;
            Close(false);
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close(false);
        };
        RootGrid.Children.Add(layer);
        card.Focus();
        return done.Task;
    }
}
