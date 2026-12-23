using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.LogicalTree;
using Avalonia.Media.Immutable;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 网络配置表单，主程序网络配置页与插件声明式控件 <c>network_config</c> 共用：普通设置、高级设置（含访问控制、端口转发）
/// （参照官方配置生成器的表单）与带横向标签的卡片。每个控件直接改写一份 TOML，未识别的内容与注释原样保留；保存由调用方完成。
/// </summary>
internal static partial class NetworkConfigForms
{
    private const double AdvancedControlWidth = 436;

    // 标签标题同时用作标签键（"tab:" + 标题）；语言在启动时确定，同一进程内取值不变
    internal static string TabGeneral => Tr("普通设置", "General");
    internal static string TabAdvanced => Tr("高级设置", "Advanced");
    internal static string TabLogs => Tr("运行日志", "Logs");
    internal static string AclSectionTitle => Tr("访问控制", "Access control");
    internal static string PortForwardSectionTitle => Tr("端口转发", "Port forwarding");

    /// <summary>
    /// “高级设置”标签的内容：功能开关与各项设置，下面依次是访问控制、端口转发。<paramref name="get"/> / <paramref name="set"/> 读写页面当前的 TOML。
    /// </summary>
    /// <param name="owner">规则编辑对话框的所属窗口。</param>
    /// <param name="devNameWatermark">“TUN 接口名称”留空时的提示（默认网卡名）。</param>
    /// <param name="header">排在最前面的控件（主程序的“完全信任该网络”，不写入 TOML）。</param>
    internal static Control BuildAdvancedTab(Func<string> get, Action<string> set, Func<Window?> owner, string devNameWatermark, Control? header = null)
    {
        try
        {
            var stack = (StackPanel)BuildAdvancedSettings(get, set, devNameWatermark);
            if (header is not null) stack.Children.Insert(0, header);
            stack.Children.Add(Divider());
            stack.Children.Add(SubTitle(AclSectionTitle));
            stack.Children.Add(BuildAccessControl(get, set, owner));
            stack.Children.Add(Divider());
            stack.Children.Add(SubTitle(PortForwardSectionTitle));
            stack.Children.Add(BuildPortForwards(get, set));
            return stack;
        }
        catch (FormatException ex)
        {
            // 配置文件本身有误：表单无法读取，提示到文件编辑里修正
            return MutedText(Tr($"配置文件有误，请先在“文件编辑”中修正：{ex.Message}",
                $"The config file has errors. Fix it in \"Edit file\" first: {ex.Message}"));
        }
    }
    // ================= 高级设置 =================

    private static Control BuildAdvancedSettings(Func<string> get, Action<string> set, string devNameWatermark)
    {
        var stack = new StackPanel { Spacing = 10 };

        // 功能开关：三列勾选框，悬停显示说明
        stack.Children.Add(SubTitle(Tr("功能开关", "Features")));
        var flags = new Avalonia.Controls.Primitives.UniformGrid { Columns = 3 };
        foreach (var flag in AdvancedNetworkConfig.Flags)
        {
            var box = new CheckBox
            {
                Content = flag.Label,
                IsChecked = AdvancedNetworkConfig.GetFlag(get(), flag),
                MinWidth = 0,
                Margin = new Thickness(0, 0, 8, 0),
                Tag = flag.Key
            };
            ToolTip.SetTip(box, flag.Tip);
            box.IsCheckedChanged += (_, _) => set(AdvancedNetworkConfig.SetFlag(get(), flag, box.IsChecked == true));
            flags.Children.Add(box);
        }
        stack.Children.Add(flags);

        var rowsStart = Divider();
        stack.Children.Add(rowsStart);
        stack.Children.Add(TopRow(Tr("子网代理 CIDR", "Subnet proxy CIDR"),
            CreateListEditor(AdvancedNetworkConfig.GetProxyNetworks(get()), Tr("如 192.168.1.0/24，映射写 网段->网段", "e.g. 192.168.1.0/24; to map, write subnet->subnet"),
                list => set(AdvancedNetworkConfig.SetProxyNetworks(get(), list)), IsProxyNetwork),
            Tr("把本机所在的局域网共享给虚拟网络中的其他节点", "Share this device's LAN with other peers on the virtual network")));
        var listenersEditor = CreateListEditor(AdvancedNetworkConfig.GetList(get(), "listeners"), Tr("如 tcp://0.0.0.0:11010", "e.g. tcp://0.0.0.0:11010"),
            list => set(AdvancedNetworkConfig.SetList(get(), "listeners", list, keepEmpty: true)), IsListenerUrl, out var syncListenersEditor);
        stack.Children.Add(TopRow(Tr("监听地址", "Listeners"),
            listenersEditor,
            Tr("其他节点可以连接的地址；不填表示不监听，只主动连接 Peer", "Addresses other peers can connect to. Leave empty to not listen and only connect to peers")));
        TabActivatedHooks.AddOrUpdate(stack, () =>
        {
            try { syncListenersEditor(AdvancedNetworkConfig.GetList(get(), "listeners")); }
            catch (FormatException) { }
        });
        stack.Children.Add(TopRow(Tr("监听映射", "Mapped listeners"),
            CreateListEditor(AdvancedNetworkConfig.GetList(get(), "mapped_listeners"), Tr("如 tcp://1.2.3.4:11010", "e.g. tcp://1.2.3.4:11010"),
                list => set(AdvancedNetworkConfig.SetList(get(), "mapped_listeners", list)), IsListenerUrl),
            Tr("手动指定监听地址的公网地址，其他节点用它连接本机", "Public addresses of the listeners; other peers use them to reach this device")));
        stack.Children.Add(TopRow(Tr("出口节点", "Exit nodes"),
            CreateListEditor(AdvancedNetworkConfig.GetList(get(), "exit_nodes"), Tr("出口节点的虚拟 IP", "Virtual IP of the exit node"),
                list => set(AdvancedNetworkConfig.SetList(get(), "exit_nodes", list)), v => IPAddress.TryParse(v, out _)),
            Tr("经这些节点访问外网，排在前面的优先", "Reach the internet through these peers; earlier ones take priority")));

        stack.Children.Add(TopRow(Tr("TUN 接口名称", "TUN interface name"), CreateTextField(
            AdvancedNetworkConfig.GetString(get(), "flags", "dev_name"), devNameWatermark,
            v => AdvancedNetworkConfig.SetString(get(), "flags", "dev_name", v), set)));
        stack.Children.Add(TopRow("MTU", CreateTextField(
            AdvancedNetworkConfig.GetNumber(get(), "flags", "mtu"), Tr("默认 1380（加密时 1360）", "Default 1380 (1360 with encryption)"),
            v => AdvancedNetworkConfig.SetNumber(get(), "flags", "mtu", v), set)));
        stack.Children.Add(TopRow(Tr("实例接收限速", "Receive rate limit"), CreateTextField(
            AdvancedNetworkConfig.GetRecvLimitMbps(get()), Tr("不限", "Unlimited"),
            v => AdvancedNetworkConfig.SetRecvLimitMbps(get(), v), set, unit: "Mbit/s"),
            Tr("限制本网络的总入站速率", "Limit the total inbound rate of this network")));

        // 点击开启类：开关打开后显示设置项（EasyTier 2.7.1 起 [vpn_portal_config] 使用 enabled + wireguard_listen）
        var portal = AdvancedNetworkConfig.GetVpnPortal(get());
        var listenBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(portal?.Listen) ? AdvancedNetworkConfig.DefaultVpnPortalListen : portal.Value.Listen,
            Watermark = Tr("WireGuard 监听地址，如 0.0.0.0:11013", "WireGuard listener, e.g. 0.0.0.0:11013")
        };
        ToolTip.SetTip(listenBox, Tr("WireGuard 服务监听的地址与端口", "Address and port the WireGuard server listens on"));
        void WritePortal(bool on)
        {
            bool valid = AdvancedNetworkConfig.IsSocketAddress(listenBox.Text);
            MarkInvalid(listenBox, on && !valid);
            if (!on) set(AdvancedNetworkConfig.SetVpnPortal(get(), null));
            else if (valid) set(AdvancedNetworkConfig.SetVpnPortal(get(), (string.Empty, listenBox.Text!.Trim())));
        }
        var portalSwitch = CreateOptionalSwitch(portal is not null, listenBox, WritePortal);
        listenBox.TextChanged += (_, _) => { if (portalSwitch.IsChecked == true) WritePortal(true); };
        stack.Children.Add(OptionalRow("VPN Portal", Tr("允许 WireGuard 客户端接入虚拟网络", "Let WireGuard clients join the virtual network"), portalSwitch, listenBox));

        var whitelistBox = new TextBox { Text = AdvancedNetworkConfig.GetString(get(), "flags", "relay_network_whitelist"), Watermark = Tr("网络名，空格分隔，支持 *", "Network names, space-separated, * allowed") };
        if (string.IsNullOrEmpty(whitelistBox.Text)) whitelistBox.Text = "*";
        void WriteWhitelist(bool on) => set(on
            ? AdvancedNetworkConfig.SetString(get(), "flags", "relay_network_whitelist", string.IsNullOrWhiteSpace(whitelistBox.Text) ? " " : whitelistBox.Text)
            : AdvancedNetworkConfig.Remove(get(), "flags", "relay_network_whitelist"));
        var whitelistSwitch = CreateOptionalSwitch(AdvancedNetworkConfig.Has(get(), "flags", "relay_network_whitelist"), whitelistBox, WriteWhitelist);
        whitelistBox.TextChanged += (_, _) => { if (whitelistSwitch.IsChecked == true) WriteWhitelist(true); };
        stack.Children.Add(OptionalRow(Tr("网络白名单", "Relay network whitelist"), Tr("只为这些网络中转流量；不开启时为所有网络中转", "Relay traffic only for these networks. When off, traffic is relayed for all networks"), whitelistSwitch, whitelistBox));

        var routes = CreateListEditor(AdvancedNetworkConfig.GetList(get(), "routes"), Tr("如 192.168.0.0/16", "e.g. 192.168.0.0/16"),
            list => set(AdvancedNetworkConfig.SetList(get(), "routes", list, keepEmpty: true)), IsCidr);
        var routesSwitch = CreateOptionalSwitch(AdvancedNetworkConfig.Has(get(), "", "routes"), routes,
            on => set(on ? AdvancedNetworkConfig.SetList(get(), "routes", ListEditorValues(routes), keepEmpty: true) : AdvancedNetworkConfig.Remove(get(), "", "routes")));
        stack.Children.Add(OptionalRow(Tr("自定义路由", "Custom routes"), Tr("手动指定路由网段，会停用子网代理与其他节点传播的路由", "Set routed subnets manually. This disables routes from subnet proxies and other peers"), routesSwitch, routes));

        var socksPort = AdvancedNetworkConfig.GetSocks5Port(get());
        var socksBox = new TextBox { Text = (socksPort ?? AdvancedNetworkConfig.DefaultSocks5Port).ToString(), Watermark = Tr("端口", "Port") };
        void WriteSocks(bool on)
        {
            bool ok = int.TryParse(socksBox.Text, out var p) && p is > 0 and < 65536;
            MarkInvalid(socksBox, on && !ok);
            if (!on) set(AdvancedNetworkConfig.SetSocks5Port(get(), null));
            else if (ok) set(AdvancedNetworkConfig.SetSocks5Port(get(), p));
        }
        var socksSwitch = CreateOptionalSwitch(socksPort is not null, socksBox, WriteSocks);
        socksBox.TextChanged += (_, _) => { if (socksSwitch.IsChecked == true) WriteSocks(true); };
        stack.Children.Add(OptionalRow(Tr("socks5 服务器", "SOCKS5 server"), Tr("本机开一个 socks5 代理，经它访问虚拟网络", "Run a SOCKS5 proxy on this device to reach the virtual network"), socksSwitch, socksBox));

        // 功能开关之后的各项之间加细线，一眼看清左侧标题对应哪个控件
        int first = stack.Children.IndexOf(rowsStart) + 1;
        for (int i = stack.Children.Count - 1; i > first; i--)
        {
            stack.Children.Insert(i, new Border { Height = 1, Background = RgbBrush(38, 38, 44), Tag = RowSeparatorTag });
        }
        return stack;
    }

    /// <summary>高级设置里各项之间的细线（测试用）。</summary>
    internal const string RowSeparatorTag = "row-separator";

    private static Grid TopRow(string label, Control control, string? description = null) => OptionRow(label, control, description, top: true);

    // ================= 端口转发 =================

    private static Control BuildPortForwards(Func<string> get, Action<string> set)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(MutedText(Tr("把本机端口转发到虚拟网络中的地址，如本机 UDP 0.0.0.0:12345 转发到 10.126.126.1:23456",
            "Forward a local port to an address on the virtual network, e.g. local UDP 0.0.0.0:12345 to 10.126.126.1:23456")));
        var rows = new StackPanel { Spacing = 8 };
        var entries = new List<(ComboBox Proto, TextBox Bind, TextBox Dst)>();

        void Write()
        {
            foreach (var (_, b, d) in entries)
            {
                MarkInvalid(b, b.Text?.Length > 0 && !AdvancedNetworkConfig.IsSocketAddress(b.Text));
                MarkInvalid(d, d.Text?.Length > 0 && !AdvancedNetworkConfig.IsSocketAddress(d.Text));
            }
            // 地址不完整或格式不对的条目暂不写入（红框提示）
            set(AdvancedNetworkConfig.SetPortForwards(get(), entries
                .Where(e => AdvancedNetworkConfig.IsSocketAddress(e.Bind.Text) && AdvancedNetworkConfig.IsSocketAddress(e.Dst.Text))
                .Select(e => new PortForwardEntry(e.Proto.SelectedIndex == 1 ? "udp" : "tcp", e.Bind.Text!, e.Dst.Text!))));
        }

        void AddRow(PortForwardEntry entry)
        {
            var proto = new ComboBox { Width = 86, VerticalAlignment = VerticalAlignment.Center };
            proto.Items.Add(new ComboBoxItem { Content = "TCP" });
            proto.Items.Add(new ComboBoxItem { Content = "UDP" });
            proto.SelectedIndex = entry.Proto == "udp" ? 1 : 0;
            var bind = new TextBox { Text = entry.Bind, Watermark = Tr("本机地址，如 0.0.0.0:12345", "Local address, e.g. 0.0.0.0:12345") };
            var dst = new TextBox { Text = entry.Destination, Watermark = Tr("目标地址，如 10.126.126.1:23456", "Destination, e.g. 10.126.126.1:23456") };
            var remove = IconButton(UiIcons.Create(UiIconNames.Trash, 15, RgbBrush(248, 113, 113)), Tr("删除", "Delete"));
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,*,Auto"), ColumnSpacing = 8 };
            var arrow = new TextBlock { Text = "→", VerticalAlignment = VerticalAlignment.Center, Foreground = RgbBrush(156, 163, 175) };
            Grid.SetColumn(bind, 1);
            Grid.SetColumn(arrow, 2);
            Grid.SetColumn(dst, 3);
            Grid.SetColumn(remove, 4);
            row.Children.Add(proto);
            row.Children.Add(bind);
            row.Children.Add(arrow);
            row.Children.Add(dst);
            row.Children.Add(remove);
            var item = (proto, bind, dst);
            entries.Add(item);
            rows.Children.Add(row);
            proto.SelectionChanged += (_, _) => Write();
            bind.TextChanged += (_, _) => Write();
            dst.TextChanged += (_, _) => Write();
            remove.Click += (_, _) =>
            {
                entries.Remove(item);
                rows.Children.Remove(row);
                ForgetInvalid(row);
                Write();
            };
        }

        foreach (var e in AdvancedNetworkConfig.GetPortForwards(get())) AddRow(e);
        stack.Children.Add(rows);
        var add = new Button { Content = Tr("+ 添加端口转发", "+ Add port forward") };
        add.Click += (_, _) => AddRow(new PortForwardEntry("tcp", "0.0.0.0:", ""));
        stack.Children.Add(add);
        return stack;
    }

    // ================= 访问控制 =================

    private static Control BuildAccessControl(Func<string> get, Action<string> set, Func<Window?> owner)
    {
        var chains = AdvancedNetworkConfig.GetAclChains(get());
        var root = new StackPanel { Spacing = 10 };
        var list = new StackPanel { Spacing = 12 };

        void Save() => set(AdvancedNetworkConfig.SetAclChains(get(), chains));

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(MutedText(Tr("访问控制列表：限制节点之间的通信。规则按从上到下的顺序匹配，没有匹配的规则时按默认动作处理",
            "Access control list: limit traffic between peers. Rules are matched from top to bottom; if none match, the default action applies")));
        var addChain = new Button { Content = Tr("+ 添加规则链", "+ Add chain") };
        var menu = new MenuFlyout();
        foreach (var (type, label) in AdvancedNetworkConfig.ChainTypes)
        {
            var mi = new MenuItem { Header = label };
            mi.Click += (_, _) =>
            {
                chains.Add(new AclChain { Name = UniqueChainName(chains, type), ChainType = type });
                Save();
                Rebuild();
            };
            menu.Items.Add(mi);
        }
        addChain.Flyout = menu;
        Grid.SetColumn(addChain, 1);
        header.Children.Add(addChain);
        root.Children.Add(header);
        root.Children.Add(list);

        void Rebuild()
        {
            list.Children.Clear();
            if (chains.Count == 0)
            {
                list.Children.Add(MutedText(Tr("还没有规则链，所有通信都允许", "No chains yet. All traffic is allowed")));
                return;
            }
            for (int i = 0; i < chains.Count; i++)
            {
                list.Children.Add(BuildChainCard(chains, i, Save, Rebuild, owner));
            }
        }

        Rebuild();

        // 访问控制分组（声明分组 + 节点所属分组，对应 [acl.acl_v1.group]）
        var groups = AdvancedNetworkConfig.GetAclGroups(get());
        var declares = groups.Declares.ToList();
        var members = groups.Members.ToList();
        void SaveGroups() => set(AdvancedNetworkConfig.SetAclGroups(get(), new AclGroupConfig(declares, members)));

        var groupBox = new StackPanel { Spacing = 10 };
        var declareHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        declareHeader.Children.Add(MutedText(Tr("声明分组：在网络中定义分组名称与密钥，供规则按分组匹配",
            "Declared groups: define group identities and secrets in the network for rules to match")));
        var addGroup = new Button { Content = Tr("+ 添加分组", "+ Add group") };
        Grid.SetColumn(addGroup, 1);
        declareHeader.Children.Add(addGroup);
        groupBox.Children.Add(declareHeader);

        var declareRows = new StackPanel { Spacing = 8 };
        void RebuildDeclares()
        {
            declareRows.Children.Clear();
            for (int i = 0; i < declares.Count; i++)
            {
                int idx = i;
                var d = declares[i];
                var gName = new TextBox { Text = d.GroupName, Watermark = Tr("分组名称", "Group name") };
                var gSecret = new TextBox { Text = d.GroupSecret, Watermark = Tr("分组密钥", "Group secret") };
                var delBtn = IconButton(UiIcons.Create(UiIconNames.Trash, 15, RgbBrush(248, 113, 113)), Tr("删除", "Delete"));
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), ColumnSpacing = 8 };
                Grid.SetColumn(gSecret, 1);
                Grid.SetColumn(delBtn, 2);
                row.Children.Add(gName);
                row.Children.Add(gSecret);
                row.Children.Add(delBtn);
                gName.TextChanged += (_, _) => { declares[idx] = declares[idx] with { GroupName = gName.Text ?? string.Empty }; SaveGroups(); };
                gSecret.TextChanged += (_, _) => { declares[idx] = declares[idx] with { GroupSecret = gSecret.Text ?? string.Empty }; SaveGroups(); };
                delBtn.Click += (_, _) => { declares.RemoveAt(idx); SaveGroups(); RebuildDeclares(); };
                declareRows.Children.Add(row);
            }
        }
        addGroup.Click += (_, _) => { declares.Add(new AclGroupDeclare("", "")); RebuildDeclares(); };
        RebuildDeclares();
        groupBox.Children.Add(declareRows);

        groupBox.Children.Add(TopRow(Tr("节点所属分组", "Node memberships"),
            CreateListEditor(members, Tr("输入分组名后点添加", "Enter a group name and click Add"),
                list => { members = [.. list]; SaveGroups(); }),
            Tr("当前节点加入的分组名称", "Group names this node belongs to")));

        root.Children.Add(new Border
        {
            Background = RgbBrush(24, 24, 28),
            BorderBrush = RgbBrush(46, 46, 53),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            Child = groupBox
        });
        return root;
    }

    private static string UniqueChainName(List<AclChain> chains, string type)
    {
        for (int n = 1; ; n++)
        {
            var name = n == 1 ? type : $"{type} {n}";
            if (chains.All(c => c.Name != name)) return name;
        }
    }

    private static Control BuildChainCard(List<AclChain> chains, int index, Action save, Action rebuild, Func<Window?> owner)
    {
        var chain = chains[index];
        var nameBox = new TextBox { Text = chain.Name, Watermark = Tr("规则链名称", "Chain name"), MinWidth = 160 };
        nameBox.TextChanged += (_, _) =>
        {
            chains[index] = chains[index] with { Name = (nameBox.Text ?? string.Empty).Trim() };
            save();
        };
        var typeCombo = new ComboBox { MinWidth = 96, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (_, label) in AdvancedNetworkConfig.ChainTypes) typeCombo.Items.Add(new ComboBoxItem { Content = label });
        typeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(AdvancedNetworkConfig.ChainTypes, t => t.Type == chain.ChainType));
        typeCombo.SelectionChanged += (_, _) =>
        {
            chains[index] = chains[index] with { ChainType = AdvancedNetworkConfig.ChainTypes[Math.Max(0, typeCombo.SelectedIndex)].Type };
            save();
        };
        ToolTip.SetTip(typeCombo, Tr("入站：发给本机的流量；出站：本机发出的流量；转发：经本机子网代理的流量",
            "Inbound: traffic to this device. Outbound: traffic from this device. Forward: traffic through this device's subnet proxy"));
        var defaultCombo = ActionCombo(chain.DefaultAction);
        defaultCombo.SelectionChanged += (_, _) =>
        {
            chains[index] = chains[index] with { DefaultAction = defaultCombo.SelectedIndex == 1 ? AdvancedNetworkConfig.AclDrop : AdvancedNetworkConfig.AclAllow };
            save();
        };
        ToolTip.SetTip(defaultCombo, Tr("没有匹配的规则时的动作", "Action when no rule matches"));
        var enabled = new ToggleSwitch { IsChecked = chain.Enabled, OnContent = Tr("启用", "Enabled"), OffContent = Tr("停用", "Disabled"), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        enabled.IsCheckedChanged += (_, _) =>
        {
            chains[index] = chains[index] with { Enabled = enabled.IsChecked == true };
            save();
        };
        var remove = IconButton(UiIcons.Create(UiIconNames.Trash, 15, RgbBrush(248, 113, 113)), Tr("删除规则链", "Delete chain"));
        remove.Click += (_, _) =>
        {
            chains.RemoveAt(index);
            save();
            rebuild();
        };

        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        top.Children.Add(nameBox);
        top.Children.Add(typeCombo);
        top.Children.Add(new TextBlock { Text = Tr("默认", "Default"), VerticalAlignment = VerticalAlignment.Center, Foreground = RgbBrush(156, 163, 175) });
        top.Children.Add(defaultCombo);
        top.Children.Add(enabled);
        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        topRow.Children.Add(top);
        Grid.SetColumn(remove, 1);
        topRow.Children.Add(remove);

        var rules = new StackPanel { Spacing = 0 };
        if (chain.Rules.Count > 0)
        {
            rules.Children.Add(RuleRow("", Tr("规则名称", "Rule name"), Tr("匹配", "Match"), Tr("动作", "Action"), null, isHeader: true));
        }
        for (int r = 0; r < chain.Rules.Count; r++)
        {
            int ri = r;
            var rule = chain.Rules[r];
            var check = new CheckBox { IsChecked = rule.Enabled, MinWidth = 0 };
            ToolTip.SetTip(check, Tr("启用这条规则", "Enable this rule"));
            check.IsCheckedChanged += (_, _) =>
            {
                var updated = chains[index].Rules.ToList();
                updated[ri] = updated[ri] with { Enabled = check.IsChecked == true };
                chains[index] = chains[index] with { Rules = updated };
                save();
            };
            var edit = IconButton(UiIcons.Create(UiIconNames.Edit, 14, RgbBrush(209, 213, 219)), Tr("编辑", "Edit"));
            edit.Click += async (_, _) =>
            {
                if (await EditAclRuleAsync(owner(), chains[index].Rules[ri]) is { } changed)
                {
                    var updated = chains[index].Rules.ToList();
                    updated[ri] = changed;
                    chains[index] = chains[index] with { Rules = updated };
                    save();
                    rebuild();
                }
            };
            var del = IconButton(UiIcons.Create(UiIconNames.Trash, 14, RgbBrush(248, 113, 113)), Tr("删除", "Delete"));
            del.Click += (_, _) =>
            {
                var updated = chains[index].Rules.ToList();
                updated.RemoveAt(ri);
                chains[index] = chains[index] with { Rules = updated };
                save();
                rebuild();
            };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            actions.Children.Add(edit);
            actions.Children.Add(del);
            rules.Children.Add(RuleRow(check, rule.Name, AdvancedNetworkConfig.DescribeMatch(rule),
                rule.Action == AdvancedNetworkConfig.AclDrop ? Tr("丢弃", "Drop") : Tr("允许", "Allow"), actions, isHeader: false,
                drop: rule.Action == AdvancedNetworkConfig.AclDrop));
        }

        var addRule = new Button { Content = Tr("+ 添加规则", "+ Add rule") };
        addRule.Click += async (_, _) =>
        {
            int number = chains[index].Rules.Count + 1;
            if (await EditAclRuleAsync(owner(), new AclRule { Name = Tr($"规则 {number}", $"Rule {number}") }) is { } created)
            {
                chains[index] = chains[index] with { Rules = [.. chains[index].Rules, created] };
                save();
                rebuild();
            }
        };

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(topRow);
        stack.Children.Add(rules);
        stack.Children.Add(addRule);
        return new Border
        {
            Background = RgbBrush(24, 24, 28),
            BorderBrush = RgbBrush(46, 46, 53),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Child = stack
        };
    }

    private static Control RuleRow(object first, string name, string match, string action, Control? actions, bool isHeader, bool drop = false)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("36,2*,4*,64,72"), MinHeight = isHeader ? 26 : 34 };
        IBrush fg = isHeader ? RgbBrush(156, 163, 175) : RgbBrush(229, 231, 235);
        double size = isHeader ? 12 : 13;
        Control firstCell = first as Control ?? new TextBlock { Text = first as string ?? string.Empty };
        firstCell.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(firstCell);
        var cells = new[] { name, match, action };
        for (int i = 0; i < cells.Length; i++)
        {
            var tb = new TextBlock
            {
                Text = cells[i],
                FontSize = size,
                Foreground = !isHeader && i == 2 ? (drop ? RgbBrush(248, 113, 113) : RgbBrush(74, 222, 128)) : fg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            if (!isHeader) ToolTip.SetTip(tb, cells[i]);
            Grid.SetColumn(tb, i + 1);
            g.Children.Add(tb);
        }
        if (actions is not null)
        {
            actions.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(actions, 4);
            g.Children.Add(actions);
        }
        return new Border
        {
            Padding = new Thickness(8, 2, 6, 2),
            Background = isHeader ? RgbBrush(30, 30, 35) : null,
            BorderBrush = RgbBrush(42, 42, 48),
            BorderThickness = isHeader ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            CornerRadius = isHeader ? new CornerRadius(6) : new CornerRadius(0),
            Child = g
        };
    }

    private static ComboBox ActionCombo(string action)
    {
        var combo = new ComboBox { MinWidth = 86, VerticalAlignment = VerticalAlignment.Center };
        combo.Items.Add(new ComboBoxItem { Content = Tr("允许", "Allow") });
        combo.Items.Add(new ComboBoxItem { Content = Tr("丢弃", "Drop") });
        combo.SelectedIndex = action == AdvancedNetworkConfig.AclDrop ? 1 : 0;
        return combo;
    }

    /// <summary>编辑规则的对话框；取消时返回 null。</summary>
    private static async Task<AclRule?> EditAclRuleAsync(Window? owner, AclRule rule)
    {
        var name = new TextBox { Text = rule.Name, Watermark = Tr("规则名称", "Rule name") };
        var enabled = new CheckBox { Content = Tr("启用", "Enable"), IsChecked = rule.Enabled, MinWidth = 0 };
        var description = new TextBox { Text = rule.Description, Watermark = Tr("描述（可不填）", "Description (optional)") };
        var action = ActionCombo(rule.Action);
        var protocol = new ComboBox { MinWidth = 120 };
        foreach (var (_, label) in AdvancedNetworkConfig.Protocols) protocol.Items.Add(new ComboBoxItem { Content = label });
        protocol.SelectedIndex = Math.Max(0, Array.FindIndex(AdvancedNetworkConfig.Protocols, p => p.Value == rule.Protocol));
        var srcIps = new TextBox { Text = string.Join(", ", rule.SourceIps), Watermark = Tr("如 10.126.126.0/24，留空为任意", "e.g. 10.126.126.0/24; empty means any") };
        var dstIps = new TextBox { Text = string.Join(", ", rule.DestinationIps), Watermark = Tr("如 10.126.126.2/32，留空为任意", "e.g. 10.126.126.2/32; empty means any") };
        var srcPorts = new TextBox { Text = string.Join(", ", rule.SourcePorts), Watermark = Tr("如 80, 1000-2000", "e.g. 80, 1000-2000") };
        var dstPorts = new TextBox { Text = string.Join(", ", rule.Ports), Watermark = Tr("如 80, 1000-2000", "e.g. 80, 1000-2000") };
        var error = new TextBlock { Foreground = RgbBrush(248, 113, 113), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        Control Field(string label, Control c)
        {
            var s = new StackPanel { Spacing = 4 };
            s.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = RgbBrush(209, 213, 219) });
            s.Children.Add(c);
            return s;
        }
        Grid Pair(Control a, Control b)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
            Grid.SetColumn(b, 1);
            g.Children.Add(a);
            g.Children.Add(b);
            return g;
        }

        var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        nameRow.Children.Add(Field(Tr("规则名称", "Rule name"), name));
        enabled.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(enabled, 1);
        nameRow.Children.Add(enabled);
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(nameRow);
        content.Children.Add(Field(Tr("描述", "Description"), description));
        content.Children.Add(Pair(Field(Tr("动作", "Action"), action), Field(Tr("协议", "Protocol"), protocol)));
        content.Children.Add(Field(Tr("来源 IP", "Source IP"), srcIps));
        content.Children.Add(Field(Tr("目的 IP", "Destination IP"), dstIps));
        content.Children.Add(Pair(Field(Tr("来源端口", "Source ports"), srcPorts), Field(Tr("目的端口", "Destination ports"), dstPorts)));
        content.Children.Add(error);

        AclRule? result = null;
        bool ok = await AppDialogs.ShowCustomAsync(owner, Tr("编辑规则", "Edit rule"), content, Tr("保存", "Save"), onPrimary: () =>
        {
            string? problem =
                string.IsNullOrWhiteSpace(name.Text) ? Tr("请填写规则名称", "Enter a rule name")
                : AdvancedNetworkConfig.SplitList(srcIps.Text).FirstOrDefault(v => !IsCidrOrIp(v)) is { } badSrc ? Tr($"来源 IP 格式不对：{badSrc}", $"Invalid source IP: {badSrc}")
                : AdvancedNetworkConfig.SplitList(dstIps.Text).FirstOrDefault(v => !IsCidrOrIp(v)) is { } badDst ? Tr($"目的 IP 格式不对：{badDst}", $"Invalid destination IP: {badDst}")
                : AdvancedNetworkConfig.SplitList(srcPorts.Text).FirstOrDefault(v => !IsPortRange(v)) is { } badSp ? Tr($"来源端口格式不对：{badSp}", $"Invalid source port: {badSp}")
                : AdvancedNetworkConfig.SplitList(dstPorts.Text).FirstOrDefault(v => !IsPortRange(v)) is { } badDp ? Tr($"目的端口格式不对：{badDp}", $"Invalid destination port: {badDp}")
                : null;
            error.Text = problem ?? string.Empty;
            error.IsVisible = problem is not null;
            if (problem is not null) return Task.FromResult(false);
            result = rule with
            {
                Name = name.Text!.Trim(),
                Enabled = enabled.IsChecked == true,
                Description = (description.Text ?? string.Empty).Trim(),
                Action = action.SelectedIndex == 1 ? AdvancedNetworkConfig.AclDrop : AdvancedNetworkConfig.AclAllow,
                Protocol = AdvancedNetworkConfig.Protocols[Math.Max(0, protocol.SelectedIndex)].Value,
                SourceIps = AdvancedNetworkConfig.SplitList(srcIps.Text),
                DestinationIps = AdvancedNetworkConfig.SplitList(dstIps.Text),
                SourcePorts = AdvancedNetworkConfig.SplitList(srcPorts.Text),
                Ports = AdvancedNetworkConfig.SplitList(dstPorts.Text)
            };
            return Task.FromResult(true);
        }, width: 560);
        return ok ? result : null;
    }

    // ================= 通用控件 =================

    internal static TextBlock SubTitle(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeight.SemiBold,
        Foreground = RgbBrush(229, 231, 235)
    };

    internal static TextBlock MutedText(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = RgbBrush(156, 163, 175)
    };

    internal static Border Divider() => new() { Height = 1, Background = RgbBrush(46, 46, 53), Margin = new Thickness(0, 4, 0, 4) };

    internal static Button IconButton(Control? icon, string tip)
    {
        var b = new Button
        {
            Content = icon,
            Padding = new Thickness(7),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    private static readonly IBrush InvalidBorder = RgbBrush(248, 113, 113);

    /// <summary>当前网络配置页里格式不对、没写进配置的设置项（红框）。保存时有它们就不保存。只在界面线程使用。</summary>
    private static readonly HashSet<TextBox> InvalidFields = [];

    /// <summary>红框设置项的个数（3.0.7 起保存前检查）。</summary>
    internal static int InvalidFieldCount => InvalidFields.Count;

    /// <summary>重新生成配置页时清空（旧页面的输入框不再算数）。</summary>
    internal static void ResetInvalidFields() => InvalidFields.Clear();

    /// <summary>
    /// 红框提示。<paramref name="track"/> 为 true（设置项）时同时计入 <see cref="InvalidFieldCount"/>；
    /// 列表的“待添加”输入框不是设置，传 false。
    /// </summary>
    internal static void MarkInvalid(TextBox box, bool invalid, bool track = true)
    {
        if (invalid) box.BorderBrush = InvalidBorder;
        else box.ClearValue(TextBox.BorderBrushProperty);
        if (!track) return;
        if (invalid) InvalidFields.Add(box);
        else InvalidFields.Remove(box);
    }

    /// <summary>不再算作设置的输入框（所在的选项关闭、所在的行删除）：不再计入 <see cref="InvalidFieldCount"/>。</summary>
    private static void ForgetInvalid(Control root)
    {
        if (root is TextBox box) InvalidFields.Remove(box);
        foreach (var child in root.GetLogicalDescendants().OfType<TextBox>()) InvalidFields.Remove(child);
    }

    /// <summary>单值输入框：输入有效时写入（<paramref name="apply"/> 返回 null 表示无效，红框提示且不写入）。</summary>
    internal static Control CreateTextField(string value, string watermark, Func<string?, string?> apply, Action<string> set, string? unit = null)
    {
        var box = new TextBox { Text = value, Watermark = watermark, Width = unit is null ? AdvancedControlWidth : AdvancedControlWidth - 64 };
        box.TextChanged += (_, _) =>
        {
            var updated = apply(box.Text);
            MarkInvalid(box, updated is null);
            if (updated is not null) set(updated);
        };
        if (unit is null) return box;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(box);
        row.Children.Add(new TextBlock { Text = unit, Width = 56, VerticalAlignment = VerticalAlignment.Center, Foreground = RgbBrush(156, 163, 175) });
        return row;
    }

    /// <summary>“点击开启”类选项的开关：打开时显示设置项并写入，关闭时删除对应配置。</summary>
    internal static ToggleSwitch CreateOptionalSwitch(bool on, Control fields, Action<bool> toggled)
    {
        var sw = new ToggleSwitch { IsChecked = on, OnContent = Tr("开启", "On"), OffContent = Tr("关闭", "Off"), MinWidth = 0 };
        fields.IsVisible = on;
        sw.IsCheckedChanged += (_, _) =>
        {
            fields.IsVisible = sw.IsChecked == true;
            toggled(sw.IsChecked == true);
            // 关闭的选项已从配置删除，里面的红框不再阻止保存
            if (sw.IsChecked != true) ForgetInvalid(fields);
        };
        return sw;
    }

    /// <summary>标题 + 说明 + 右侧开关一行，开关打开时下面显示设置项（与右侧控件对齐）。</summary>
    internal static Control OptionalRow(string label, string description, ToggleSwitch toggle, Control fields)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(OptionRow(label, toggle, description));
        fields.HorizontalAlignment = HorizontalAlignment.Right;
        if (fields is Layoutable l && double.IsNaN(l.Width)) l.Width = AdvancedControlWidth;
        stack.Children.Add(fields);
        return stack;
    }

    /// <summary>
    /// 列表输入：已添加的条目显示为可删除的小标签，下面一个输入框，回车或点“添加”加入。
    /// <paramref name="validate"/> 不通过时红框提示、不加入。
    /// </summary>
    internal static Control CreateListEditor(IEnumerable<string> initial, string watermark, Action<List<string>> changed, Func<string, bool>? validate = null)
        => CreateListEditor(initial, watermark, changed, validate, out _);

    internal static Control CreateListEditor(IEnumerable<string> initial, string watermark, Action<List<string>> changed, Func<string, bool>? validate, out Action<IEnumerable<string>> syncValues)
    {
        var values = initial.ToList();
        var chips = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        var input = new TextBox { Watermark = watermark };
        var add = new Button { Content = Tr("添加", "Add"), VerticalAlignment = VerticalAlignment.Stretch };
        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(add, 1);
        inputRow.Children.Add(input);
        inputRow.Children.Add(add);
        var root = new StackPanel { Spacing = 6, Width = AdvancedControlWidth, Tag = values };

        void RebuildChips()
        {
            chips.Children.Clear();
            foreach (var v in values.ToList())
            {
                var text = new TextBlock { Text = v, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Foreground = RgbBrush(229, 231, 235) };
                var x = new Button
                {
                    Content = "✕",
                    FontSize = 10,
                    Padding = new Thickness(4, 0),
                    MinHeight = 0,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Foreground = RgbBrush(156, 163, 175),
                    VerticalAlignment = VerticalAlignment.Center
                };
                ToolTip.SetTip(x, Tr("删除", "Delete"));
                x.Click += (_, _) =>
                {
                    values.Remove(v);
                    RebuildChips();
                    changed(values.ToList());
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
                row.Children.Add(text);
                row.Children.Add(x);
                chips.Children.Add(new Border
                {
                    Background = RgbBrush(40, 40, 47),
                    BorderBrush = RgbBrush(58, 58, 66),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 2, 2, 2),
                    Child = row
                });
            }
            chips.IsVisible = values.Count > 0;
        }

        syncValues = fresh =>
        {
            var next = fresh.Select(v => v.Trim()).Where(v => v.Length > 0).Distinct().ToList();
            if (values.SequenceEqual(next, StringComparer.Ordinal)) return;
            values.Clear();
            values.AddRange(next);
            RebuildChips();
        };

        void Add()
        {
            var v = (input.Text ?? string.Empty).Trim();
            if (v.Length == 0) return;
            if (validate is not null && !validate(v))
            {
                MarkInvalid(input, true, track: false);
                ToolTip.SetTip(input, Tr("格式不对", "Invalid format"));
                return;
            }
            MarkInvalid(input, false, track: false);
            ToolTip.SetTip(input, null);
            input.Text = string.Empty;
            if (values.Contains(v)) return;
            values.Add(v);
            RebuildChips();
            changed(values.ToList());
        }

        add.Click += (_, _) => Add();
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Add();
            }
        };
        input.TextChanged += (_, _) => MarkInvalid(input, false, track: false);
        RebuildChips();
        // 输入框在上、与左侧标题同一行，已添加的条目排在它下面
        root.Children.Add(inputRow);
        root.Children.Add(chips);
        return root;
    }

    /// <summary>列表输入里的当前条目。</summary>
    internal static List<string> ListEditorValues(Control editor) => editor.Tag is List<string> l ? l.ToList() : [];

    internal static bool IsCidr(string? v)
    {
        var parts = (v ?? string.Empty).Trim().Split('/');
        return parts.Length == 2 && IPAddress.TryParse(parts[0], out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            && int.TryParse(parts[1], out var len) && len is >= 0 and <= 32;
    }

    internal static bool IsCidrOrIp(string v) => IsCidr(v) || IPAddress.TryParse(v, out _) || (v.Contains('/') && IPNetwork.TryParse(v, out _));

    internal static bool IsProxyNetwork(string v)
    {
        var parts = v.Split("->", StringSplitOptions.TrimEntries);
        return parts.Length is 1 or 2 && parts.All(IsCidr);
    }

    internal static bool IsListenerUrl(string v) =>
        Uri.TryCreate(v.Trim(), UriKind.Absolute, out var u) && u.Scheme is "tcp" or "udp" or "ws" or "wss" or "wg" or "quic" or "faketcp" or "ring" && u.Port > 0;

    internal static bool IsPortRange(string v)
    {
        var parts = v.Split('-', StringSplitOptions.TrimEntries);
        return parts.Length is 1 or 2 && parts.All(p => int.TryParse(p, out var n) && n is > 0 and < 65536);
    }
}
