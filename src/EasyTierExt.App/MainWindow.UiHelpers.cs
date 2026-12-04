using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using EasyTierExt.App.Controls;
using EasyTierExt.HostCore.Configuration;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    #region UI Helpers

    private static IBrush RgbBrush(byte r, byte g, byte b) => new ImmutableSolidColorBrush(Color.FromRgb(r, g, b));

    private NetworkProfile GetSelectedProfile()
    {
        return _config.Networks.FirstOrDefault(n => n.NetworkId == _selectedNetworkId) ?? _config.Networks[0];
    }

    private Control CreateNetworkSelectorBar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        bar.Children.Add(new TextBlock
        {
            Text = "当前编辑网络:",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = RgbBrush(156, 163, 175)
        });
        bar.Children.Add(CreateNetworkSelectorCombo(id =>
        {
            _selectedNetworkId = id;
            RenderActiveRoute();
        }));
        return bar;
    }

    private ComboBox CreateNetworkSelectorCombo(Action<string> onChanged)
    {
        var combo = new ComboBox { MinWidth = 240 };
        int idx = 0;
        for (int i = 0; i < _config.Networks.Count; i++)
        {
            var n = _config.Networks[i];
            combo.Items.Add(new ComboBoxItem { Content = $"{n.DisplayName} ({n.NetworkName})", Tag = n.NetworkId });
            if (n.NetworkId == _selectedNetworkId) idx = i;
        }
        combo.SelectedIndex = idx;
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem item && item.Tag is string id && id != _selectedNetworkId)
            {
                onChanged(id);
            }
        };
        return combo;
    }

    /// <summary>深色卡片：标题 + 内容区（Child 为 StackPanel，调用方向其中追加内容）。</summary>
    private static Border CreateCard(string title)
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = RgbBrush(243, 244, 246),
            Margin = new Thickness(0, 0, 0, 2)
        });
        return new Border
        {
            Background = RgbBrush(34, 34, 38),
            BorderBrush = RgbBrush(46, 46, 53),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18, 16, 18, 16),
            Child = stack
        };
    }

    /// <summary>设置项行：左侧标题（可带一行灰色说明），右侧控件。</summary>
    private static Grid OptionRow(string label, Control control, string? description = null)
    {
        var row = new Grid { MinHeight = 36, ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tb = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13.5,
            Foreground = RgbBrush(229, 231, 235),
            TextWrapping = TextWrapping.Wrap
        };

        Control labelElement = tb;
        if (!string.IsNullOrWhiteSpace(description))
        {
            var labelStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            labelStack.Children.Add(tb);
            labelStack.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = RgbBrush(107, 114, 128)
            });
            labelElement = labelStack;
        }

        Grid.SetColumn(labelElement, 0);
        Grid.SetColumn(control, 1);
        row.Children.Add(labelElement);
        row.Children.Add(control);
        return row;
    }

    private static Border CreatePeerRow(string net, string host, string ip, string mode, string lat, string loss, string nat, bool isHeader, bool isSelf = false)
    {
        var g = new Grid();
        string[] cols = [net, host, ip, mode, lat, loss, nat];
        for (int i = 0; i < cols.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            IBrush fg = isHeader
                ? RgbBrush(156, 163, 175)
                : (isSelf
                    ? (i == 2
                        ? RgbBrush(56, 189, 248)
                        : (i is 1 or 3
                            ? RgbBrush(196, 181, 253)
                            : RgbBrush(243, 244, 246)))
                    : RgbBrush(229, 231, 235));
            var tb = new TextBlock
            {
                Text = cols[i],
                FontSize = isHeader ? 12 : 13,
                FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = fg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 6, 0)
            };
            ToolTip.SetTip(tb, cols[i]);
            Grid.SetColumn(tb, i);
            g.Children.Add(tb);
        }

        return new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            Margin = isSelf ? new Thickness(0, 2, 0, 4) : new Thickness(0),
            Background = isHeader
                ? RgbBrush(26, 26, 30)
                : (isSelf ? RgbBrush(38, 31, 61) : null),
            BorderBrush = isSelf ? RgbBrush(124, 92, 255) : RgbBrush(42, 42, 48),
            BorderThickness = isHeader
                ? new Thickness(0)
                : (isSelf ? new Thickness(3, 1, 1, 1) : new Thickness(0, 0, 0, 1)),
            CornerRadius = (isHeader || isSelf) ? new CornerRadius(6) : new CornerRadius(0),
            Child = g
        };
    }

    /// <summary>
    /// 提示与报错不弹窗：完整内容写入主程序日志（<see cref="ClientLog"/>），顶栏通知只显示一行精简版。
    /// </summary>
    private Task ShowMessageAsync(string title, string content, string severity = UiNotifySeverities.Error)
    {
        ClientLog.Write($"{title}：{content}");
        ShowNotification(NoticeText(title, ClientLog.Brief(content)), severity);
        return Task.CompletedTask;
    }

    /// <summary>操作失败：异常（含堆栈）写入日志，通知显示精简原因。</summary>
    private Task ShowErrorAsync(string title, Exception ex)
    {
        ClientLog.Write($"{title}：{ex}");
        ShowNotification(NoticeText(title, ClientLog.Brief(ex)), UiNotifySeverities.Error);
        return Task.CompletedTask;
    }

    private static string NoticeText(string title, string brief) => string.IsNullOrWhiteSpace(brief) ? title : $"{title}：{brief}";

    #endregion
}
