using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.HostCore.Configuration;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 文件编辑：直接编辑网络的 EasyTier 配置文件（TOML）的独立窗口。保存时先交给调用方校验并保存，失败时窗口保持打开并显示原因。
/// </summary>
public sealed class TomlEditorWindow : Window
{
    public static readonly Size MinimumSize = new(640, 460);

    private readonly Func<string, Task<string?>> _save;
    private readonly TextBox _editor;
    private readonly TextBlock _error;
    private readonly Button _saveButton;

    /// <param name="save">保存回调：成功返回 null，失败返回原因（窗口保持打开）。</param>
    internal TomlEditorWindow(string title, string toml, Func<string, Task<string?>> save)
    {
        _save = save;
        Title = Tr($"文件编辑 · {title}", $"Edit file · {title}");
        Width = 860;
        Height = 680;
        MinWidth = MinimumSize.Width;
        MinHeight = MinimumSize.Height;
        CanResize = true;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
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

        var titleText = new TextBlock
        {
            Text = Title,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(243, 244, 246)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(20, 0, 12, 0)
        };
        var barGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        barGrid.Children.Add(titleText);
        var caption = WindowChrome.CreateCaptionButtons(this);
        Grid.SetColumn(caption, 1);
        barGrid.Children.Add(caption);
        var bar = new Border
        {
            Height = 46,
            Background = new SolidColorBrush(Color.FromRgb(22, 22, 25)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(40, 40, 46)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = barGrid
        };

        var tip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        tip.Children.Add(new TextBlock
        {
            Text = Tr("直接编辑 EasyTier 的配置文件（TOML），也可以在官方配置生成器里调整后粘贴到这里：",
                "Edit the EasyTier config file (TOML) directly, or adjust it in the official config generator and paste it here:"),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175))
        });
        var link = new HyperlinkButton { Content = Tr("配置生成器", "Config generator"), Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        link.Click += (_, _) => PlatformShell.OpenUrl(NetworkConfigToml.AssistantUrl);
        ToolTip.SetTip(link, NetworkConfigToml.AssistantUrl);
        tip.Children.Add(link);

        _editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            FontFamily = new FontFamily("Consolas, Menlo, Monaco, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono"),
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            Text = toml
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_editor, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(_editor, ScrollBarVisibility.Auto);

        _error = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 120,
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            IsVisible = false
        };

        _saveButton = new Button
        {
            Content = Tr("保存", "Save"),
            MinWidth = 96,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Color.FromRgb(124, 92, 255)),
            Foreground = Brushes.White
        };
        _saveButton.Click += async (_, _) => await SaveAsync();
        var cancel = new Button { Content = Tr("取消", "Cancel"), MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(_saveButton);

        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(20, 14, 20, 18) };
        Grid.SetRow(_editor, 1);
        Grid.SetRow(_error, 2);
        Grid.SetRow(buttons, 3);
        body.Children.Add(tip);
        body.Children.Add(_editor);
        body.Children.Add(_error);
        body.Children.Add(buttons);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(body, 1);
        root.Children.Add(bar);
        root.Children.Add(body);
        Content = root;
        WindowChrome.Apply(this, root);
        WindowChrome.MakeDragRegion(this, bar);

        KeyDown += async (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                await SaveAsync();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
        Opened += (_, _) => _editor.Focus();
    }

    /// <summary>编辑框（测试用）。</summary>
    internal TextBox Editor => _editor;

    /// <summary>错误提示（测试用）。</summary>
    internal TextBlock ErrorText => _error;

    /// <summary>保存：交给调用方校验并保存，成功后关闭窗口。</summary>
    internal async Task SaveAsync()
    {
        if (!_saveButton.IsEnabled) return;
        _saveButton.IsEnabled = false;
        try
        {
            var toml = (_editor.Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            var error = await _save(toml);
            _error.Text = error is null ? string.Empty : Tr($"未保存：{error}", $"Not saved: {error}");
            _error.IsVisible = error is not null;
            if (error is null) Close();
        }
        finally
        {
            _saveButton.IsEnabled = true;
        }
    }
}
