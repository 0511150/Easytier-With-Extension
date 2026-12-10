using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 分离出来的插件页面窗口（侧栏右键“在新窗口中打开”）：顶栏（页面名称 + 一行临时通知）+ 插件页面，
/// 与主窗口里的页面相同（同一套声明式渲染、浮层画在本窗口内、viewport 画面跟随到本窗口）。
/// 有最小尺寸，页面不会被挤压；关闭窗口即收回到主窗口。
/// </summary>
public sealed class PluginPageWindow : Window
{
    /// <summary>最小尺寸（DIP）：插件页面的分栏、缩略图网格在此尺寸下不被挤压。</summary>
    public static readonly Size MinimumSize = new(900, 600);

    private static readonly Size DefaultSize = new(1100, 760);

    private readonly Func<string, EventUiActionParams, Task> _sendAction;
    private readonly ViewportHostController _viewport;
    private readonly Grid _contentHost;
    private readonly Border _titleBar;
    private readonly TextBlock _titleText;
    internal NetworkStatusButton NetworkButton { get; } = new();
    private readonly Border _titleSlot = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _statusSlot = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
    private DeclarativePluginRenderer? _renderer;

    internal PluginPageWindow(string pluginId, string menuId, string title,
        Func<string, EventUiActionParams, Task> sendAction, ViewportHostController viewport)
    {
        PluginId = pluginId;
        MenuId = menuId;
        _sendAction = sendAction;
        _viewport = viewport;

        Title = title;
        Width = DefaultSize.Width;
        Height = DefaultSize.Height;
        MinWidth = MinimumSize.Width;
        MinHeight = MinimumSize.Height;
        CanResize = true;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        RequestedThemeVariant = ThemeVariant.Dark;
        Background = new SolidColorBrush(Color.FromRgb(20, 20, 22));
        try
        {
            Icon = TrayIconService.CreateAppIcon();
        }
        catch
        {
            // 图标绘制失败不影响使用
        }

        _titleText = new TextBlock
        {
            Text = title,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(20, 0, 12, 0)
        };
        Notification = new TopBarNotification { Margin = new Thickness(12, 0, 16, 0) };
        var barGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,0,*,Auto") };
        Grid.SetColumn(NetworkButton, 1);
        Grid.SetColumn(_statusSlot, 2);
        Grid.SetColumn(_titleSlot, 3);
        var notificationLayer = new Panel { Children = { Notification } };
        Grid.SetColumn(notificationLayer, 2);
        Grid.SetColumnSpan(notificationLayer, 2);
        barGrid.Children.Add(NetworkButton);
        barGrid.Children.Add(_statusSlot);
        barGrid.Children.Add(_titleSlot);
        barGrid.Children.Add(_titleText);
        barGrid.Children.Add(notificationLayer);
        // Windows：顶栏兼作标题栏，窗口按钮在最右侧（与主窗口一致）
        var caption = WindowChrome.CreateCaptionButtons(this);
        Grid.SetColumn(caption, 4);
        barGrid.Children.Add(caption);
        WindowChrome.ArrangeTitleTools(barGrid, _statusSlot, _titleSlot, notificationLayer);
        _titleBar = new Border
        {
            MinHeight = 46,
            ZIndex = 1,
            Background = new SolidColorBrush(Color.FromRgb(22, 22, 25)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(40, 40, 46)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = barGrid
        };

        _contentHost = new Grid { Margin = new Thickness(20) };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(_contentHost, 1);
        root.Children.Add(_titleBar);
        root.Children.Add(_contentHost);
        Content = root;
        WindowChrome.Apply(this, root);
        WindowChrome.MakeDragRegion(this, _titleBar);

        // 换到缩放比例不同的屏幕：画面槽位按新的物理像素重新定位
        ScalingChanged += (_, _) => _viewport.RefreshSlot(PluginId, MenuId);
    }

    public string PluginId { get; }

    public string MenuId { get; }

    /// <summary>本窗口顶栏的一行临时通知（插件 ui.notify 在页面分离后显示在这里）。</summary>
    internal TopBarNotification Notification { get; }

    /// <summary>当前页面的渲染器（测试用）。</summary>
    internal DeclarativePluginRenderer? Renderer => _renderer;

    /// <summary>页面内容区（测试用）。</summary>
    internal Grid ContentHost => _contentHost;

    internal void UpdateTitle(string title)
    {
        Title = title;
        _titleText.Text = title;
    }

    /// <summary>
    /// 显示插件页面：只有浮层或控件值变化时原地更新（不闪烁），否则整页重建。还没有界面时显示等待文字。
    /// </summary>
    internal void ShowSchema(UiPageSchema? schema, Dictionary<string, JsonElement>? values)
    {
        if (schema is null)
        {
            SetContentLayout(false);
            _renderer?.CloseOverlaysSilently();
            _renderer = null;
            _titleSlot.Child = null;
            _statusSlot.Child = null;
            NetworkButton.SetAction(null, null);
            _contentHost.Children.Clear();
            _contentHost.Children.Add(new TextBlock
            {
                Text = Tr("正在等待插件初始化界面...", "Waiting for the plugin to load its page..."),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175))
            });
            return;
        }

        if (_renderer is { } current && current.TryUpdateOverlaysOnly(PluginId, MenuId, schema, values))
        {
            return;
        }

        _renderer?.CloseOverlaysSilently();
        _contentHost.Children.Clear();
        SetContentLayout(DeclarativePluginRenderer.IsViewerPage(schema), DeclarativePluginRenderer.IsEdgeToEdgePage(schema));
        var renderer = new DeclarativePluginRenderer((pid, _, action) => _sendAction(pid, action), _viewport)
        {
            NetworkButton = NetworkButton,
            TitleBarSupported = true,
            OverlayHost = _contentHost,
            ViewerWindowInsets = () => new Size(0, _titleBar.Bounds.Height)
        };
        _renderer = renderer;
        _contentHost.Children.Insert(0, renderer.Render(PluginId, MenuId, schema, values));
        _titleSlot.Child = renderer.TitleBarContent;
        _statusSlot.Child = renderer.TitleBarStatus;
    }

    private void SetContentLayout(bool viewer, bool edgeToEdge = false)
    {
        _contentHost.Margin = viewer || edgeToEdge ? default : new Thickness(20);
        MinWidth = viewer ? 360 : MinimumSize.Width;
        MinHeight = viewer ? 260 : MinimumSize.Height;
    }

    internal void ApplyValues(Dictionary<string, JsonElement> values) => _renderer?.ApplyValues(values);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
        {
            return;
        }
        // 浮层静默关闭；画面槽位在窗口销毁前挂回主窗口（否则插件的画面窗口会随本窗口一起销毁）
        _renderer?.CloseOverlaysSilently();
        _viewport.SetPageDetached(PluginId, MenuId, false);
    }
}
