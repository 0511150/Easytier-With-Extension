using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using EasyTierExt.HostCore.Configuration;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

internal static partial class NetworkConfigForms
{
    internal static IBrush RgbBrush(byte r, byte g, byte b) => new ImmutableSolidColorBrush(Color.FromRgb(r, g, b));

    /// <summary>TOML 编辑框与日志框的等宽字体（依次回退：Windows / macOS / Linux 常见等宽字体）。</summary>
    internal static readonly FontFamily MonospaceFont = new("Consolas, Menlo, Monaco, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono");

    /// <summary>设置项行：左侧标题（可带一行灰色说明），右侧控件。</summary>
    /// <param name="top">标题与控件顶端对齐：控件会变高（如列表输入）时标题对着第一行输入框。</param>
    internal static Grid OptionRow(string label, Control control, string? description = null, bool top = false)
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

        if (top)
        {
            // 标题第一行与输入框里的文字齐平
            labelElement.VerticalAlignment = VerticalAlignment.Top;
            labelElement.Margin = new Thickness(0, 7, 0, 0);
            control.VerticalAlignment = VerticalAlignment.Top;
        }
        Grid.SetColumn(labelElement, 0);
        Grid.SetColumn(control, 1);
        row.Children.Add(labelElement);
        row.Children.Add(control);
        return row;
    }

    /// <summary>DHCP 网段输入框的 Tag（测试用）。</summary>
    internal const string DhcpSubnetBoxTag = "dhcp-subnet";

    /// <summary>FEC 开关的 Tag（测试用）。</summary>
    internal const string FecSwitchTag = "fec-switch";

    // ================= 普通设置 =================

    /// <summary>
    /// 普通设置表单（Peer 地址、网络名称与密钥、节点名、地址、协议、联机兼容）：控件改动时用 <see cref="NetworkConfigToml.Apply"/> 改写 TOML。
    /// 配置有语法错误时表单无法同步，在下方显示红字提示。
    /// </summary>
    /// <param name="hostnameWatermark">节点名留空时的提示（核心默认用系统主机名）。</param>
    /// <param name="staticIpFallback">配置为 DHCP 时静态地址框预填的地址（上次用过的静态地址），为空时用默认值。</param>
    internal static StackPanel BuildGeneralForm(Func<string> get, Action<string> set, string hostnameWatermark, string? staticIpFallback = null)
    {
        var stack = new StackPanel { Spacing = 12 };

        // Peer：协议单独选，地址只写主机；不写端口用默认端口（wss 同时连 443）
        var peerBox = new TextBox { MinWidth = 236, MaxWidth = 436, Watermark = Tr("主机，多个用逗号分隔；不写端口用默认端口", "Hosts, comma-separated; default port if omitted") };
        var peerProtocolCombo = new ComboBox { MinWidth = 100, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (scheme, label) in PeerAddresses.Choices)
        {
            peerProtocolCombo.Items.Add(new ComboBoxItem { Content = label, Tag = scheme });
        }
        ToolTip.SetTip(peerProtocolCombo, Tr("连接 Peer 用的协议；地址里写了 协议:// 的条目按它自己的协议",
            "Protocol used to connect to peers; entries written as protocol:// use their own protocol"));
        var peerPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        peerPanel.Children.Add(peerProtocolCombo);
        peerPanel.Children.Add(peerBox);
        string PeerScheme() => (peerProtocolCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? PeerAddresses.Tcp;
        var nameBox = new TextBox { MinWidth = 320 };
        var secretBox = new TextBox { MinWidth = 320 };
        var hostBox = new TextBox { MinWidth = 320, Watermark = hostnameWatermark };

        var ipModeCombo = new ComboBox { MinWidth = 150 };
        ipModeCombo.Items.Add(new ComboBoxItem { Content = Tr("DHCP 自动获取", "DHCP (automatic)") });
        ipModeCombo.Items.Add(new ComboBoxItem { Content = Tr("静态 IPv4", "Static IPv4") });
        var safeFallback = string.IsNullOrEmpty(staticIpFallback) ||
                           NetworkConfigToml.ValidateStaticIpv4Error(staticIpFallback) is not null
            ? NetworkConfigToml.DefaultStaticIpv4
            : staticIpFallback;
        var staticIpBox = new TextBox
        {
            Text = NetworkConfigToml.DisplayIpv4(safeFallback),
            MinWidth = 162,
            Watermark = NetworkConfigToml.DisplayIpv4(NetworkConfigToml.DefaultStaticIpv4)
        };
        var defaultStaticIpTip = Tr(
            "静态虚拟 IPv4 地址（例如 10.10.10.1）；最后一位不能为 0 或 255。",
            "Static virtual IPv4 address (for example 10.10.10.1). The last octet cannot be 0 or 255.");
        ToolTip.SetTip(staticIpBox, defaultStaticIpTip);
        // DHCP 网段：只写前几段（10.10.10.x），留空用核心默认网段；网络里已有节点时核心跟随已有节点的网段
        var dhcpSubnetBox = new TextBox
        {
            MinWidth = 162,
            Watermark = Tr("网段，默认 ", "Subnet, default ") + NetworkConfigToml.DisplayDhcpSubnet(NetworkConfigToml.DefaultDhcpSubnet),
            Tag = DhcpSubnetBoxTag
        };
        ToolTip.SetTip(dhcpSubnetBox, Tr(
            "自动从这个网段分配地址，例如 10.10.10.x（10.10.10.1 ~ 10.10.10.254）。\n" +
            "网络里已有节点时沿用它们的网段。需要 EasyTier 2.7.1 及以上核心，旧核心从默认网段分配。",
            "Addresses are assigned from this subnet, e.g. 10.10.10.x (10.10.10.1 - 10.10.10.254).\n" +
            "If the network already has peers, their subnet is used. Needs EasyTier core 2.7.1 or later; older cores use the default subnet."));
        var addressPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        addressPanel.Children.Add(staticIpBox);
        addressPanel.Children.Add(dhcpSubnetBox);
        addressPanel.Children.Add(ipModeCombo);

        var protocolCombo = new ComboBox { MinWidth = 150 };
        protocolCombo.Items.Add(new ComboBoxItem { Content = "Default", Tag = NetworkFormValues.ProtocolDefault });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "KCP", Tag = NetworkFormValues.ProtocolKcp });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "QUIC", Tag = NetworkFormValues.ProtocolQuic });

        var fecSwitch = new ToggleSwitch { OnContent = Tr("开启", "On"), OffContent = Tr("关闭", "Off"), MinWidth = 0, Tag = FecSwitchTag };
        ToolTip.SetTip(fecSwitch, Tr(
            "开启 UDP 前向纠错（FEC），降低弱网丢包卡顿；根据所选协议自动启用对应 FEC 开关（需要 EasyTier 2.7.1 及以上核心）",
            "Enable UDP Forward Error Correction (FEC) to reduce packet-loss stuttering; automatically enables the matching FEC option for the selected protocol (needs EasyTier 2.7.1 or later)"));

        var compatSwitch = new ToggleSwitch { OnContent = Tr("开启", "On"), OffContent = Tr("关闭", "Off"), MinWidth = 0 };
        ToolTip.SetTip(compatSwitch, Tr("为子网代理和 KCP 代理开启用户网络栈，并绑定物理网卡",
            "Use the user-space network stack for subnet proxy and KCP proxy, and bind to the physical adapter"));

        stack.Children.Add(OptionRow(Tr("Peer 地址", "Peer addresses"), peerPanel));
        stack.Children.Add(OptionRow(Tr("网络名称", "Network name"), nameBox));
        stack.Children.Add(OptionRow(Tr("网络密钥", "Network secret"), secretBox));
        stack.Children.Add(OptionRow(Tr("节点名", "Hostname"), hostBox));
        stack.Children.Add(OptionRow(Tr("地址", "Address"), addressPanel));
        stack.Children.Add(OptionRow(Tr("协议", "Protocol"), protocolCombo));
        stack.Children.Add(OptionRow(Tr("前向纠错", "FEC"), fecSwitch));
        stack.Children.Add(OptionRow(Tr("联机兼容", "Gaming compatibility"), compatSwitch));

        var addressError = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = RgbBrush(248, 113, 113),
            IsVisible = false
        };
        stack.Children.Add(addressError);

        var tomlError = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = RgbBrush(248, 113, 113),
            IsVisible = false
        };
        stack.Children.Add(tomlError);

        NetworkFormValues ReadForm() => new()
        {
            Peers = PeerAddresses.Expand(PeerScheme(),
                (peerBox.Text ?? string.Empty).Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
            NetworkName = (nameBox.Text ?? string.Empty).Trim(),
            NetworkSecret = (secretBox.Text ?? string.Empty).Trim(),
            Hostname = (hostBox.Text ?? string.Empty).Trim(),
            Dhcp = ipModeCombo.SelectedIndex != 1,
            DhcpSubnet = NetworkConfigToml.NormalizeDhcpSubnet(dhcpSubnetBox.Text) ?? (dhcpSubnetBox.Text ?? string.Empty).Trim(),
            StaticIpv4 = NetworkConfigToml.NormalizeIpv4(staticIpBox.Text),
            Protocol = (protocolCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? NetworkFormValues.ProtocolDefault,
            Fec = fecSwitch.IsChecked == true,
            GameCompat = compatSwitch.IsChecked == true
        };

        void ShowTomlError(string? message)
        {
            tomlError.Text = message is null ? string.Empty : Tr($"配置文件有误，设置暂时无法同步，请在“文件编辑”中修正：{message}",
                $"The config file has errors, so settings can't sync. Fix it in \"Edit file\": {message}");
            tomlError.IsVisible = message is not null;
        }

        bool writingForm = false;

        void UpdateAddressBox()
        {
            bool isStatic = ipModeCombo.SelectedIndex == 1;
            staticIpBox.IsVisible = isStatic;
            dhcpSubnetBox.IsVisible = !isStatic;
            string? ipErr = isStatic
                ? NetworkConfigToml.ValidateStaticIpv4Error(staticIpBox.Text, compatSwitch.IsChecked == true)
                : null;
            MarkInvalid(staticIpBox, ipErr is not null);
            ToolTip.SetTip(staticIpBox, ipErr ?? defaultStaticIpTip);
            addressError.Text = ipErr ?? string.Empty;
            addressError.IsVisible = ipErr is not null;
        }

        void WriteForm(NetworkFormValues v)
        {
            writingForm = true;
            try
            {
                var (peerScheme, peerEntries) = PeerAddresses.Compact(v.Peers);
                peerProtocolCombo.SelectedIndex = Math.Max(0, PeerAddresses.Choices.ToList().FindIndex(c => c.Scheme == peerScheme));
                peerBox.Text = string.Join(", ", peerEntries);
                nameBox.Text = v.NetworkName;
                secretBox.Text = v.NetworkSecret;
                hostBox.Text = v.Hostname;
                ipModeCombo.SelectedIndex = v.Dhcp ? 0 : 1;
                if (!v.Dhcp || v.StaticIpv4.Length > 0) staticIpBox.Text = NetworkConfigToml.DisplayIpv4(v.StaticIpv4);
                // 输入中的网段（如 “10.10.”）与配置等价时不改写，免得打断输入
                if (NetworkConfigToml.NormalizeDhcpSubnet(dhcpSubnetBox.Text) != NetworkConfigToml.NormalizeDhcpSubnet(v.DhcpSubnet))
                    dhcpSubnetBox.Text = NetworkConfigToml.DisplayDhcpSubnet(v.DhcpSubnet);
                protocolCombo.SelectedIndex = v.Protocol switch
                {
                    NetworkFormValues.ProtocolKcp => 1,
                    NetworkFormValues.ProtocolQuic => 2,
                    _ => 0
                };
                fecSwitch.IsChecked = v.Fec;
                compatSwitch.IsChecked = v.GameCompat;
            }
            finally
            {
                writingForm = false;
            }
            UpdateAddressBox();
        }

        void OnFormChanged()
        {
            if (writingForm) return;
            UpdateAddressBox();
            try
            {
                set(NetworkConfigToml.Apply(get(), ReadForm()));
                ShowTomlError(null);
            }
            catch (FormatException ex)
            {
                ShowTomlError(ex.Message);
            }
        }

        try
        {
            WriteForm(NetworkConfigToml.Read(get()));
        }
        catch (FormatException ex)
        {
            ShowTomlError(ex.Message);
        }
        UpdateAddressBox();

        foreach (var box in new[] { peerBox, nameBox, secretBox, hostBox, staticIpBox, dhcpSubnetBox })
        {
            box.TextChanged += (_, _) => OnFormChanged();
        }
        ipModeCombo.SelectionChanged += (_, _) => OnFormChanged();
        protocolCombo.SelectionChanged += (_, _) => OnFormChanged();
        peerProtocolCombo.SelectionChanged += (_, _) => OnFormChanged();
        fecSwitch.IsCheckedChanged += (_, _) => OnFormChanged();
        compatSwitch.IsCheckedChanged += (_, _) => OnFormChanged();
        return stack;
    }

    // ================= 标签卡片 =================

    /// <summary>
    /// 带横向标签的卡片：顶部一行标签（选中的标签下方紫色指示条），中间为标签内容（在卡片内滚动），
    /// 底部保存栏固定显示（不需要保存的标签隐藏保存栏）。页面本身不滚动。
    /// </summary>
    /// <param name="selected">初始选中的标签标题（找不到时选第一个）。</param>
    /// <param name="selectedChanged">切换标签时回调（调用方记住当前标签，重建页面时保持）。</param>
    /// <param name="select">原地切换标签（不重建内容，未保存的修改保留）。</param>
    internal static Border CreateTabbedCard(List<(string Title, Control Content, bool Saves)> tabs, Control saveRow,
        string selected, Action<string> selectedChanged, out Action<string> select)
    {
        var tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(10, 0, 10, 0) };
        var contentHost = new Border();
        var saveHost = new Border
        {
            Child = saveRow,
            Padding = new Thickness(18, 10, 18, 14),
            BorderBrush = RgbBrush(46, 46, 53),
            BorderThickness = new Thickness(0, 1, 0, 0)
        };
        saveRow.Margin = new Thickness(0);
        var headers = new List<(Border Header, TextBlock Text, Border Indicator)>();

        void Select(int index)
        {
            var (title, content, saves) = tabs[index];
            selectedChanged(title);
            for (int i = 0; i < headers.Count; i++)
            {
                bool active = i == index;
                headers[i].Text.Foreground = active ? RgbBrush(243, 244, 246) : RgbBrush(156, 163, 175);
                headers[i].Text.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
                headers[i].Indicator.Background = active ? RgbBrush(124, 92, 255) : Brushes.Transparent;
            }
            if (content.Parent is Decorator d) d.Child = null;
            // 不保存的标签（运行日志、客户端设置）自己处理高度与滚动；其他标签的内容在卡片内滚动
            contentHost.Child = saves
                ? new ScrollViewer { Content = new Border { Padding = new Thickness(18, 14, 18, 16), Child = content } }
                : content;
            saveHost.IsVisible = saves;
        }

        for (int i = 0; i < tabs.Count; i++)
        {
            int index = i;
            var text = new TextBlock { Text = tabs[i].Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            var indicator = new Border { Height = 2, CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Bottom };
            var cell = new Grid();
            cell.Children.Add(new Border { Padding = new Thickness(14, 13, 14, 12), Child = text });
            cell.Children.Add(indicator);
            var header = new Border { Background = Brushes.Transparent, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Child = cell, Tag = "tab:" + tabs[i].Title };
            header.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) Select(index);
            };
            headers.Add((header, text, indicator));
            tabBar.Children.Add(header);
        }

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        var barHost = new Border
        {
            Child = tabBar,
            BorderBrush = RgbBrush(46, 46, 53),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        Grid.SetRow(contentHost, 1);
        Grid.SetRow(saveHost, 2);
        grid.Children.Add(barHost);
        grid.Children.Add(contentHost);
        grid.Children.Add(saveHost);
        Select(Math.Max(0, tabs.FindIndex(t => t.Title == selected)));
        select = title => { int i = tabs.FindIndex(t => t.Title == title); if (i >= 0) Select(i); };
        return new Border
        {
            Background = RgbBrush(34, 34, 38),
            BorderBrush = RgbBrush(46, 46, 53),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = grid
        };
    }

    /// <summary>运行日志框（只读、等宽、占满高度）。</summary>
    internal static TextBox CreateLogBox(string text)
    {
        var box = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = MonospaceFont,
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Top,
            Text = text
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        return box;
    }
}
