using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using EasyTierExt.App.Controls;
using EasyTierExt.HostCore.Configuration;
using static EasyTierExt.Contracts.Localization.Lang;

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
            Text = Tr("当前编辑网络:", "Editing network:"),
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
            combo.Items.Add(new ComboBoxItem { Content = n.Label, Tag = n.NetworkId });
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
    private static Grid OptionRow(string label, Control control, string? description = null) =>
        NetworkConfigForms.OptionRow(label, control, description);

    /// <summary>节点分组（一个网络）的 Tag（测试用）。</summary>
    internal const string PeerGroupTag = "peer-group";
    internal const string OverviewAddNetworkTag = "overview-add-network";

    /// <summary>一个网络的节点分组：主题色描边（分隔不同网络），组内行由 <see cref="CreatePeerRow"/> 生成。</summary>
    private static Border CreatePeerGroup(Control rows) => new()
    {
        Tag = PeerGroupTag,
        Margin = new Thickness(0, 4, 0, 6),
        BorderBrush = RgbBrush(124, 92, 255),
        BorderThickness = new Thickness(1.5),
        CornerRadius = new CornerRadius(8),
        ClipToBounds = true,
        Child = rows
    };

    private static Border CreatePeerRow(string net, string host, string ip, string mode, string lat, string loss, string nat, bool isHeader,
        bool isSelf = false, bool isFirstInGroup = false, bool isLastInGroup = false)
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

        if (isHeader)
        {
            return new Border { Padding = new Thickness(11, 7, 11, 7), Background = RgbBrush(26, 26, 30), CornerRadius = new CornerRadius(6), Child = g };
        }
        // 分组内的行：本机深色底，其他节点无底色；行之间是浅色主题色分隔线。
        // 首末行的圆角与分组描边内侧一致（8 - 1.5），否则底色的直角会露在圆角描边里
        const double inner = 6.5;
        return new Border
        {
            CornerRadius = new CornerRadius(isFirstInGroup ? inner : 0, isFirstInGroup ? inner : 0, isLastInGroup ? inner : 0, isLastInGroup ? inner : 0),
            Padding = new Thickness(10, 8, 10, 8),
            Background = isSelf ? RgbBrush(38, 31, 61) : null,
            BorderBrush = new ImmutableSolidColorBrush(Color.FromArgb(80, 124, 92, 255)),
            BorderThickness = isLastInGroup ? new Thickness(0) : new Thickness(0, 0, 0, 1),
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
