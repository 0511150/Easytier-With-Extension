using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using EasyTierExt.Contracts.Models;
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

    /// <summary>Peer 地址旁协议下拉框的 Tag（测试用）。</summary>
    internal const string PeerProtocolComboTag = "peer-protocol-combo";

    /// <summary>Peer 地址主机输入框的 Tag（测试用）。</summary>
    internal const string PeerHostBoxTag = "peer-host-box";

    /// <summary>Peer 地址“+”添加按钮的 Tag（测试用）。</summary>
    internal const string PeerAddButtonTag = "peer-add-button";

    /// <summary>Peer 地址删除按钮的 Tag（测试用）。</summary>
    internal const string PeerDeleteButtonTag = "peer-delete-button";

    /// <summary>无 Peer 时“服务器模式”状态徽标的 Tag（测试用）。</summary>
    internal const string ServerModeBadgeTag = "server-mode-badge";

    /// <summary>服务器模式下“监听端口”设置行的 Tag（测试用）。</summary>
    internal const string ServerListenerRowTag = "server-listener-row";

    /// <summary>服务器模式下监听协议下拉框的 Tag（测试用）。</summary>
    internal const string ListenerProtocolComboTag = "listener-protocol-combo";

    /// <summary>服务器模式下监听端口输入框的 Tag（测试用）。</summary>
    internal const string ListenerPortBoxTag = "listener-port-box";

    /// <summary>服务器模式下监听端口“+”添加按钮的 Tag（测试用）。</summary>
    internal const string ListenerAddButtonTag = "listener-add-button";

    /// <summary>服务器模式下监听端口删除按钮的 Tag（测试用）。</summary>
    internal const string ListenerDeleteButtonTag = "listener-delete-button";

    /// <summary>普通设置中独立“协议”下拉框的 Tag（测试用）。</summary>
    internal const string ProtocolComboTag = "protocol-combo";

    /// <summary>FEC 开关的 Tag（测试用）。</summary>
    internal const string FecSwitchTag = "fec-switch";

    /// <summary>切换标签时同步当前 TOML（例如普通设置服务器模式与高级设置监听地址互通）。</summary>
    internal static readonly ConditionalWeakTable<Control, Action> TabActivatedHooks = new();

    private sealed class PeerRowState(string scheme, string entry)
    {
        public string Scheme { get; set; } = scheme;
        public string Entry { get; set; } = entry;
    }

    private sealed class ListenerRowState(string scheme, string portText)
    {
        public string Scheme { get; set; } = scheme;
        public string PortText { get; set; } = portText;
    }

    private static Button CreatePlusButton(string tip, string tag)
    {
        var icon = UiIcons.Create(UiIconNames.Plus, 15, RgbBrush(229, 231, 235));
        var b = new Button
        {
            Content = (object?)icon ?? "+",
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = tag
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    // ================= 普通设置 =================

    /// <summary>
    /// 普通设置表单（Peer 地址 / 服务器监听端口、网络名称与密钥、节点名、地址、协议、前向纠错、联机兼容）：
    /// 控件改动时用 <see cref="NetworkConfigToml.Apply"/> 改写 TOML；删空所有 Peer 后自动进入服务器模式。
    /// 配置有语法错误时表单无法同步，在下方显示红字提示。
    /// </summary>
    /// <param name="hostnameWatermark">节点名留空时的提示（核心默认用系统主机名）。</param>
    /// <param name="staticIpFallback">配置为 DHCP 时静态地址框预填的地址（上次用过的静态地址），为空时用默认值。</param>
    internal static StackPanel BuildGeneralForm(Func<string> get, Action<string> set, string hostnameWatermark, string? staticIpFallback = null)
    {
        var stack = new StackPanel { Spacing = 12 };

        // Peer 多行编辑器：可“+”添加多条，也可逐条删空；删到 0 条自动进入服务器模式
        var peerRows = new List<PeerRowState>();
        var peersHost = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };

        // 服务器模式简化监听端口：选协议即开放默认端口，也可填写固定端口
        var listenerRows = new List<ListenerRowState>();
        var listenersHost = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        bool autoAddedDefaultListener = false;

        var nameBox = new TextBox { MinWidth = 320 };
        var secretBox = new TextBox { MinWidth = 320 };
        var hostBox = new TextBox { MinWidth = 320, Watermark = hostnameWatermark };

        var ipModeCombo = new ComboBox { MinWidth = 150 };
        ipModeCombo.Items.Add(new ComboBoxItem { Content = Tr("DHCP 自动获取", "DHCP (automatic)") });
        ipModeCombo.Items.Add(new ComboBoxItem { Content = Tr("静态 IPv4 (/24)", "Static IPv4 (/24)") });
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

        var protocolCombo = new ComboBox { MinWidth = 150, Tag = ProtocolComboTag };
        protocolCombo.Items.Add(new ComboBoxItem { Content = "UDP", Tag = NetworkFormValues.ProtocolUdp });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "KCP", Tag = NetworkFormValues.ProtocolKcp });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "QUIC", Tag = NetworkFormValues.ProtocolQuic });
        ToolTip.SetTip(protocolCombo, Tr(
            "节点间传输协议：UDP、KCP 或 QUIC；与上方 Peer 地址的连接协议相互独立",
            "Transport protocol between peers: UDP, KCP, or QUIC; separate from the Peer address protocol above"));

        var fecSwitch = new ToggleSwitch { OnContent = Tr("开启", "On"), OffContent = Tr("关闭", "Off"), MinWidth = 0, Tag = FecSwitchTag };
        ToolTip.SetTip(fecSwitch, Tr(
            "开启 UDP 前向纠错（FEC），降低弱网丢包卡顿；根据所选协议（UDP / KCP / QUIC）自动启用对应 FEC 开关（需要 EasyTier 2.7.1 及以上核心）",
            "Enable UDP Forward Error Correction (FEC) to reduce packet-loss stuttering; automatically enables the matching FEC option for the selected protocol (UDP / KCP / QUIC; needs EasyTier 2.7.1 or later)"));

        var compatSwitch = new ToggleSwitch { OnContent = Tr("开启", "On"), OffContent = Tr("关闭", "Off"), MinWidth = 0 };
        ToolTip.SetTip(compatSwitch, Tr("为子网代理和 KCP 代理开启用户网络栈，并绑定物理网卡",
            "Use the user-space network stack for subnet proxy and KCP proxy, and bind to the physical adapter"));

        var serverListenerRow = OptionRow(
            Tr("监听端口", "Listening ports"),
            listenersHost,
            Tr("服务器模式：选协议即开放默认端口，也可填固定端口", "Server mode: pick a protocol for its default port, or enter a fixed port"),
            top: true);
        serverListenerRow.Tag = ServerListenerRowTag;
        serverListenerRow.IsVisible = false;

        stack.Children.Add(OptionRow(Tr("Peer 地址", "Peer addresses"), peersHost, top: true));
        stack.Children.Add(serverListenerRow);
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
            Peers = PeerAddresses.ExpandRows(peerRows.Select(r => (r.Scheme, r.Entry))),
            NetworkName = (nameBox.Text ?? string.Empty).Trim(),
            NetworkSecret = (secretBox.Text ?? string.Empty).Trim(),
            Hostname = (hostBox.Text ?? string.Empty).Trim(),
            Dhcp = ipModeCombo.SelectedIndex != 1,
            DhcpSubnet = NetworkConfigToml.NormalizeDhcpSubnet(dhcpSubnetBox.Text) ?? (dhcpSubnetBox.Text ?? string.Empty).Trim(),
            StaticIpv4 = NetworkConfigToml.NormalizeIpv4(staticIpBox.Text),
            Protocol = NetworkFormValues.NormalizeProtocol((protocolCombo.SelectedItem as ComboBoxItem)?.Tag as string),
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

        void ApplyListenersToToml()
        {
            if (writingForm) return;
            try
            {
                var urls = new List<string>();
                foreach (var r in listenerRows)
                {
                    if (ListenerAddresses.FormatRow(r.Scheme, r.PortText) is { } url)
                        urls.Add(url);
                }
                set(AdvancedNetworkConfig.SetList(get(), "listeners", urls, keepEmpty: true));
                ShowTomlError(null);
            }
            catch (FormatException ex)
            {
                ShowTomlError(ex.Message);
            }
        }

        void UpdateServerModeVisibility()
        {
            bool serverMode = peerRows.Count == 0;
            serverListenerRow.IsVisible = serverMode;
            if (!serverMode) ForgetInvalid(listenersHost);
        }

        void LoadListenersFromToml()
        {
            listenerRows.Clear();
            try
            {
                foreach (var r in ListenerAddresses.ParseRows(AdvancedNetworkConfig.GetList(get(), "listeners")))
                    listenerRows.Add(new ListenerRowState(r.Scheme, r.PortText));
            }
            catch (FormatException)
            {
                // 配置语法有误时保持空列表，由 tomlError 提示
            }
        }

        void RebuildListenersUi(bool focusLastPort = false)
        {
            ForgetInvalid(listenersHost);
            listenersHost.Children.Clear();

            var defaultPortTip = Tr(
                "留空自动开放该协议的默认端口，也可输入固定端口（1–65535，如 11010）",
                "Leave blank to open this protocol's default port, or enter a fixed port (1–65535, e.g. 11010)");

            void AddNewListenerRow()
            {
                autoAddedDefaultListener = false;
                var next = ListenerAddresses.NextSuggestedScheme(listenerRows.Select(r => r.Scheme));
                listenerRows.Add(new ListenerRowState(next, string.Empty));
                RebuildListenersUi(focusLastPort: true);
                ApplyListenersToToml();
            }

            if (listenerRows.Count == 0)
            {
                var emptyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                emptyRow.Children.Add(MutedText(Tr("未开放监听端口", "No listening ports")));
                var addBtn = CreatePlusButton(Tr("添加监听端口", "Add listening port"), ListenerAddButtonTag);
                addBtn.Click += (_, _) => AddNewListenerRow();
                emptyRow.Children.Add(addBtn);
                listenersHost.Children.Add(emptyRow);
                return;
            }

            TextBox? lastPortBox = null;
            for (int i = 0; i < listenerRows.Count; i++)
            {
                var rowState = listenerRows[i];
                var schemeCombo = new ComboBox { MinWidth = 100, VerticalAlignment = VerticalAlignment.Center, Tag = ListenerProtocolComboTag };
                foreach (var (scheme, label) in ListenerAddresses.Choices)
                    schemeCombo.Items.Add(new ComboBoxItem { Content = label, Tag = scheme });
                schemeCombo.SelectedIndex = Math.Max(0, ListenerAddresses.Choices.ToList().FindIndex(c => c.Scheme == ListenerAddresses.NormalizeScheme(rowState.Scheme)));
                ToolTip.SetTip(schemeCombo, Tr(
                    "服务器监听协议；右侧端口留空时自动开放该协议的默认端口",
                    "Server listening protocol; leave the port blank to open this protocol's default port"));

                var portBox = new TextBox
                {
                    Width = 220,
                    Text = rowState.PortText,
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = ListenerPortBoxTag
                };
                lastPortBox = portBox;

                void UpdateWatermark()
                {
                    var dp = ListenerAddresses.DefaultPort(rowState.Scheme);
                    portBox.Watermark = dp is { } p ? Tr($"默认 {p}", $"Default {p}") : Tr("端口", "Port");
                }

                void ValidatePortBox()
                {
                    bool invalid = ListenerAddresses.FormatRow(rowState.Scheme, rowState.PortText) is null;
                    MarkInvalid(portBox, invalid);
                    ToolTip.SetTip(portBox, invalid
                        ? Tr("端口格式无效，请输入 1–65535（留空使用协议默认端口）", "Invalid port. Enter 1–65535 (or leave blank for the default port)")
                        : defaultPortTip);
                }

                UpdateWatermark();
                ValidatePortBox();

                schemeCombo.SelectionChanged += (_, _) =>
                {
                    if (writingForm) return;
                    var nextScheme = (schemeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? PeerAddresses.Tcp;
                    if (nextScheme == rowState.Scheme) return;
                    rowState.Scheme = nextScheme;
                    autoAddedDefaultListener = false;
                    UpdateWatermark();
                    ValidatePortBox();
                    ApplyListenersToToml();
                };
                portBox.TextChanged += (_, _) =>
                {
                    if (writingForm) return;
                    var nextPort = portBox.Text ?? string.Empty;
                    if (nextPort == rowState.PortText) return;
                    rowState.PortText = nextPort;
                    autoAddedDefaultListener = false;
                    ValidatePortBox();
                    ApplyListenersToToml();
                };

                var delBtn = IconButton(UiIcons.Create(UiIconNames.Trash, 15, RgbBrush(248, 113, 113)), Tr("删除", "Delete"));
                delBtn.Tag = ListenerDeleteButtonTag;
                delBtn.Click += (_, _) =>
                {
                    autoAddedDefaultListener = false;
                    listenerRows.Remove(rowState);
                    RebuildListenersUi();
                    ApplyListenersToToml();
                };

                var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                rowPanel.Children.Add(schemeCombo);
                rowPanel.Children.Add(portBox);
                rowPanel.Children.Add(delBtn);
                if (i == 0)
                {
                    var addBtn = CreatePlusButton(Tr("添加监听端口", "Add listening port"), ListenerAddButtonTag);
                    addBtn.Click += (_, _) => AddNewListenerRow();
                    rowPanel.Children.Add(addBtn);
                }
                listenersHost.Children.Add(rowPanel);
            }

            if (focusLastPort) lastPortBox?.Focus();
        }

        void RebuildPeersUi(bool focusLastHost = false)
        {
            ForgetInvalid(peersHost);
            peersHost.Children.Clear();

            void AddPeerRow()
            {
                bool wasServerMode = peerRows.Count == 0;
                string scheme = peerRows.Count > 0 ? peerRows[^1].Scheme : PeerAddresses.Tcp;
                peerRows.Add(new PeerRowState(scheme, string.Empty));
                if (wasServerMode && autoAddedDefaultListener)
                {
                    listenerRows.Clear();
                    autoAddedDefaultListener = false;
                    ApplyListenersToToml();
                }
                UpdateServerModeVisibility();
                RebuildPeersUi(focusLastHost: true);
            }

            if (peerRows.Count == 0)
            {
                var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                var badge = new Border
                {
                    Background = RgbBrush(45, 36, 72),
                    BorderBrush = RgbBrush(124, 92, 255),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 5),
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = ServerModeBadgeTag,
                    Child = new TextBlock
                    {
                        Text = Tr("服务器模式", "Server mode"),
                        FontSize = 12.5,
                        FontWeight = FontWeight.Medium,
                        Foreground = RgbBrush(216, 180, 254),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                ToolTip.SetTip(badge, Tr("当前无 Peer 地址，已自动切换为服务器模式；点击 + 可重新添加 Peer",
                    "No peer addresses configured; switched to server mode. Click + to add a peer again"));
                var addBtn = CreatePlusButton(Tr("添加 Peer 地址", "Add peer address"), PeerAddButtonTag);
                addBtn.Click += (_, _) => AddPeerRow();
                modeRow.Children.Add(badge);
                modeRow.Children.Add(addBtn);
                peersHost.Children.Add(modeRow);
                return;
            }

            TextBox? lastHostBox = null;
            for (int i = 0; i < peerRows.Count; i++)
            {
                var rowState = peerRows[i];
                var peerProtocolCombo = new ComboBox { MinWidth = 100, VerticalAlignment = VerticalAlignment.Center, Tag = PeerProtocolComboTag };
                foreach (var (scheme, label) in PeerAddresses.Choices)
                    peerProtocolCombo.Items.Add(new ComboBoxItem { Content = label, Tag = scheme });
                peerProtocolCombo.SelectedIndex = Math.Max(0, PeerAddresses.Choices.ToList().FindIndex(c => c.Scheme == rowState.Scheme));
                ToolTip.SetTip(peerProtocolCombo, Tr("连接 Peer 用的协议；地址里写了 协议:// 的条目按它自己的协议",
                    "Protocol used to connect to peers; entries written as protocol:// use their own protocol"));

                var peerBox = new TextBox
                {
                    Width = 220,
                    Text = rowState.Entry,
                    Watermark = Tr("主机，不写端口用默认端口", "Host; default port if omitted"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Tag = PeerHostBoxTag
                };
                lastHostBox = peerBox;

                peerProtocolCombo.SelectionChanged += (_, _) =>
                {
                    if (writingForm) return;
                    var nextScheme = (peerProtocolCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? PeerAddresses.Tcp;
                    if (nextScheme == rowState.Scheme) return;
                    rowState.Scheme = nextScheme;
                    OnFormChanged();
                };
                peerBox.TextChanged += (_, _) =>
                {
                    if (writingForm) return;
                    var nextEntry = peerBox.Text ?? string.Empty;
                    if (nextEntry == rowState.Entry) return;
                    rowState.Entry = nextEntry;
                    OnFormChanged();
                };

                var delBtn = IconButton(UiIcons.Create(UiIconNames.Trash, 15, RgbBrush(248, 113, 113)), Tr("删除", "Delete"));
                delBtn.Tag = PeerDeleteButtonTag;
                delBtn.Click += (_, _) =>
                {
                    peerRows.Remove(rowState);
                    if (peerRows.Count == 0)
                    {
                        LoadListenersFromToml();
                        if (listenerRows.Count == 0)
                        {
                            listenerRows.Add(new ListenerRowState(PeerAddresses.Tcp, string.Empty));
                            autoAddedDefaultListener = true;
                        }
                        else
                        {
                            autoAddedDefaultListener = false;
                        }
                        UpdateServerModeVisibility();
                        RebuildPeersUi();
                        RebuildListenersUi();
                        OnFormChanged();
                        if (autoAddedDefaultListener) ApplyListenersToToml();
                        return;
                    }
                    UpdateServerModeVisibility();
                    RebuildPeersUi();
                    OnFormChanged();
                };

                var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                rowPanel.Children.Add(peerProtocolCombo);
                rowPanel.Children.Add(peerBox);
                rowPanel.Children.Add(delBtn);
                if (i == 0)
                {
                    var addBtn = CreatePlusButton(Tr("添加 Peer 地址", "Add peer address"), PeerAddButtonTag);
                    addBtn.Click += (_, _) => AddPeerRow();
                    rowPanel.Children.Add(addBtn);
                }
                peersHost.Children.Add(rowPanel);
            }

            if (focusLastHost) lastHostBox?.Focus();
        }

        void SyncListenersFromToml()
        {
            if (peerRows.Count != 0) return;
            var currentUrls = listenerRows
                .Select(r => ListenerAddresses.FormatRow(r.Scheme, r.PortText))
                .Where(u => u is not null)
                .Cast<string>()
                .ToList();
            List<string> tomlUrls;
            try { tomlUrls = AdvancedNetworkConfig.GetList(get(), "listeners"); }
            catch (FormatException) { return; }
            if (currentUrls.SequenceEqual(tomlUrls, StringComparer.Ordinal)) return;

            writingForm = true;
            try
            {
                autoAddedDefaultListener = false;
                LoadListenersFromToml();
                RebuildListenersUi();
            }
            finally
            {
                writingForm = false;
            }
        }

        void WriteForm(NetworkFormValues v)
        {
            writingForm = true;
            try
            {
                peerRows.Clear();
                foreach (var (scheme, entry) in PeerAddresses.SplitRows(v.Peers))
                    peerRows.Add(new PeerRowState(scheme, entry));
                autoAddedDefaultListener = false;
                LoadListenersFromToml();
                UpdateServerModeVisibility();
                RebuildPeersUi();
                if (peerRows.Count == 0) RebuildListenersUi();

                nameBox.Text = v.NetworkName;
                secretBox.Text = v.NetworkSecret;
                hostBox.Text = v.Hostname;
                ipModeCombo.SelectedIndex = v.Dhcp ? 0 : 1;
                if (!v.Dhcp || v.StaticIpv4.Length > 0) staticIpBox.Text = NetworkConfigToml.DisplayIpv4(v.StaticIpv4);
                // 输入中的网段（如 “10.10.”）与配置等价时不改写，免得打断输入
                if (NetworkConfigToml.NormalizeDhcpSubnet(dhcpSubnetBox.Text) != NetworkConfigToml.NormalizeDhcpSubnet(v.DhcpSubnet))
                    dhcpSubnetBox.Text = NetworkConfigToml.DisplayDhcpSubnet(v.DhcpSubnet);
                protocolCombo.SelectedIndex = NetworkFormValues.NormalizeProtocol(v.Protocol) switch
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

        try
        {
            WriteForm(NetworkConfigToml.Read(get()));
        }
        catch (FormatException ex)
        {
            ShowTomlError(ex.Message);
        }
        UpdateAddressBox();

        foreach (var box in new[] { nameBox, secretBox, hostBox, staticIpBox, dhcpSubnetBox })
        {
            box.TextChanged += (_, _) => OnFormChanged();
        }
        ipModeCombo.SelectionChanged += (_, _) => OnFormChanged();
        protocolCombo.SelectionChanged += (_, _) => OnFormChanged();
        fecSwitch.IsCheckedChanged += (_, _) => OnFormChanged();
        compatSwitch.IsCheckedChanged += (_, _) => OnFormChanged();
        TabActivatedHooks.AddOrUpdate(stack, SyncListenersFromToml);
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
        string selected, Action<string> selectedChanged, out Action<string> select) =>
        CreateTabbedCard(tabs, saveRow, selected, selectedChanged, out select, out _, externalHeader: false);

    internal static Border CreateTabbedCard(List<(string Title, Control Content, bool Saves)> tabs, Control saveRow,
        string selected, Action<string> selectedChanged, out Action<string> select, out Control tabBarControl, bool externalHeader)
    {
        var tabBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = externalHeader ? 2 : 4,
            Margin = externalHeader ? new Thickness(0) : new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        tabBarControl = tabBar;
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
            if (TabActivatedHooks.TryGetValue(content, out var hook)) hook();
            foreach (var desc in content.GetLogicalDescendants().OfType<Control>())
                if (TabActivatedHooks.TryGetValue(desc, out var childHook)) childHook();
            // 不保存的标签（运行日志、客户端设置）自己处理高度与滚动；其他标签的内容在卡片内滚动
            contentHost.Child = saves
                ? new ScrollViewer { Content = new Border { Padding = new Thickness(18, 14, 18, 16), Child = content } }
                : content;
            saveHost.IsVisible = saves;
        }

        for (int i = 0; i < tabs.Count; i++)
        {
            int index = i;
            var text = new TextBlock { Text = tabs[i].Title, FontSize = externalHeader ? 13.5 : 14, VerticalAlignment = VerticalAlignment.Center };
            var indicator = new Border { Height = 2, CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Bottom };
            var cell = new Grid();
            cell.Children.Add(new Border { Padding = externalHeader ? new Thickness(10, 8, 10, 8) : new Thickness(14, 13, 14, 12), Child = text });
            cell.Children.Add(indicator);
            var header = new Border { Background = Brushes.Transparent, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Child = cell, Tag = "tab:" + tabs[i].Title };
            header.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) Select(index);
            };
            headers.Add((header, text, indicator));
            tabBar.Children.Add(header);
        }

        var grid = externalHeader
            ? new Grid { RowDefinitions = new RowDefinitions("*,Auto") }
            : new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        if (externalHeader)
        {
            Grid.SetRow(contentHost, 0);
            Grid.SetRow(saveHost, 1);
            grid.Children.Add(contentHost);
            grid.Children.Add(saveHost);
        }
        else
        {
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
        }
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
