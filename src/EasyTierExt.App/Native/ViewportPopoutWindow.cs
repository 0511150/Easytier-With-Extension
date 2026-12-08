using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Native;

/// <summary>
/// viewport 画面的独立窗口：顶层窗口、不设 Owner（主窗口隐藏到托盘时它仍显示），黑色背景，可缩放与最大化。
/// 由 <see cref="ViewportHostController"/> 创建并把槽位的真实画面元素移入；关闭窗口即收回到页面。
/// </summary>
public sealed class ViewportPopoutWindow : Window
{
    internal static string DefaultTitle => Tr("画面", "Video");

    internal ViewportPopoutWindow(string pluginId, string menuId, string? title, Size initialSize)
    {
        PluginId = pluginId;
        MenuId = menuId;
        Title = NormalizeTitle(title);
        Width = initialSize.Width;
        Height = initialSize.Height;
        MinWidth = ViewportGeometry.PopoutMinSize.Width;
        MinHeight = ViewportGeometry.PopoutMinSize.Height;
        CanResize = true;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.Black;
        try
        {
            Icon = TrayIconService.CreateAppIcon();
        }
        catch
        {
            // 图标绘制失败不影响使用
        }
    }

    public string PluginId { get; }

    public string MenuId { get; }

    /// <summary>当前承载的画面元素。</summary>
    internal Control? Element => Content as Control;

    /// <summary>放入画面元素（元素须已从原父级移除）。</summary>
    internal void SetElement(Control element)
    {
        ArgumentNullException.ThrowIfNull(element);
        Content = element;
    }

    /// <summary>取出画面元素（收回到页面前调用，元素随即离开本窗口的可视树）。</summary>
    internal Control? TakeElement()
    {
        var element = Content as Control;
        Content = null;
        return element;
    }

    internal void UpdateTitle(string? title) => Title = NormalizeTitle(title);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // shared_memory 模式：窗口打开后键盘输入直接交给画面（远控时不必先点一下画面）；
        // HWND 模式的插件窗口在被点击时自行获取焦点
        if (Element is SharedMemoryViewportControl surface)
        {
            surface.Focus();
        }
        else if (Element is Panel panel && panel.Children.OfType<SharedMemoryViewportControl>().FirstOrDefault() is { } nested)
        {
            nested.Focus();
        }
    }

    internal static string NormalizeTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? DefaultTitle : title;
}
