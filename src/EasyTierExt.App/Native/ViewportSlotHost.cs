using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Native;

/// <summary>
/// viewport 槽位在页面上的包装控件（同一槽位始终是同一个实例）：
/// 未弹出时承载真实画面元素（HWND 占位控件或 <see cref="SharedMemoryViewportControl"/>），
/// 弹出到独立窗口后改为显示占位卡片“画面已在独立窗口中显示”与“收回到页面”按钮，页面因此不必重新渲染。
/// </summary>
public sealed class ViewportSlotHost : Decorator
{
    internal static string PoppedOutText => Tr("画面已在独立窗口中显示", "Shown in a separate window");
    internal static string RestoreButtonText => Tr("收回到页面", "Bring back to page");

    private Control? _placeholder;
    private Button? _restoreButton;

    internal ViewportSlotHost(string pluginId, string menuId)
    {
        PluginId = pluginId;
        MenuId = menuId;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
    }

    public string PluginId { get; }

    public string MenuId { get; }

    /// <summary>画面当前是否在独立窗口中（页面上显示占位卡片）。</summary>
    public bool IsPoppedOut { get; private set; }

    /// <summary>用户点击占位卡片上的“收回到页面”。</summary>
    public event EventHandler? RestoreRequested;

    /// <summary>占位卡片上的“收回到页面”按钮（弹出过一次后才创建；测试用）。</summary>
    internal Button? RestoreButton => _restoreButton;

    /// <summary>承载真实画面元素（元素须已从原父级移除）。</summary>
    internal void ShowElement(Control element)
    {
        ArgumentNullException.ThrowIfNull(element);
        IsPoppedOut = false;
        if (!ReferenceEquals(Child, element))
        {
            Child = element;
        }
    }

    /// <summary>改为显示占位卡片；原来承载的画面元素随之从本控件移除。</summary>
    internal void ShowPlaceholder()
    {
        IsPoppedOut = true;
        Child = _placeholder ??= CreatePlaceholder();
    }

    /// <summary>不再承载任何内容（控制器释放时）。</summary>
    internal void Clear()
    {
        IsPoppedOut = false;
        Child = null;
    }

    private Control CreatePlaceholder()
    {
        _restoreButton = new Button
        {
            Content = RestoreButtonText,
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(16, 6, 16, 6),
            CornerRadius = new CornerRadius(6)
        };
        _restoreButton.Click += (_, e) =>
        {
            e.Handled = true;
            RestoreRequested?.Invoke(this, EventArgs.Empty);
        };

        var panel = new StackPanel
        {
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(new TextBlock
        {
            Text = PoppedOutText,
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(209, 213, 219)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        });
        panel.Children.Add(_restoreButton);

        return new Border
        {
            // 透明背景也参与命中测试：点击空白处不会穿透到页面其他元素
            Background = Brushes.Transparent,
            Padding = new Thickness(16),
            Child = panel
        };
    }
}
