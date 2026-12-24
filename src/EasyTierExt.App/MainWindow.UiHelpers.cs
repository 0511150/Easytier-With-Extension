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
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        bar.Children.Add(new TextBlock
        {
            Text = Tr("当前编辑网络:", "Editing network:"),
            FontSize = 12.5,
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
        var combo = new ComboBox
        {
            MinWidth = 170,
            Height = 30,
            MinHeight = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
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
    internal const string OverviewRefreshTag = "overview-refresh";
    internal const string OverviewNetworkCardTag = "overview-network-card";
    internal const string OverviewPeerRowTag = "overview-peer-row";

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
