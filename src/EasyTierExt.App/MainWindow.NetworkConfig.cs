using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Update;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    /// <summary>TOML 编辑框与日志框的等宽字体（依次回退：Windows / macOS / Linux 常见等宽字体）。</summary>
    private static readonly FontFamily MonospaceFont = new("Consolas, Menlo, Monaco, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono");

    private TextBox? _logTextBox;
    private ToggleSwitch? _runOnStartupSwitch;
    private bool _suppressStartupSwitchEvents;
    private Border? _globalSettingsHost;
    private TomlEditorWindow? _tomlEditorWindow;

    /// <summary>“文件编辑”按钮的 Tag（测试用）。</summary>
    internal const string FileEditButtonTag = "file-edit";

    private void RenderNetworkConfigPage()
    {
        var profile = GetSelectedProfile();
        NetworkConfigToml.EnsureGenerated(profile);
        // 普通设置页的内容（网络表单）
        var cardStack = new StackPanel { Spacing = 12 };

        var displayBox = new TextBox { Text = profile.DisplayName, MinWidth = 320 };
        // Peer：协议单独选，地址只写主机；不写端口用默认端口（wss 同时连 443）
        var peerBox = new TextBox { MinWidth = 236, MaxWidth = 436, Watermark = "主机，多个用逗号分隔；不写端口用默认端口" };
        var peerProtocolCombo = new ComboBox { MinWidth = 100, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (scheme, label) in PeerAddresses.Choices)
        {
            peerProtocolCombo.Items.Add(new ComboBoxItem { Content = label, Tag = scheme });
        }
        ToolTip.SetTip(peerProtocolCombo, "连接 Peer 用的协议；地址里写了 协议:// 的条目按它自己的协议");
        var peerPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        peerPanel.Children.Add(peerProtocolCombo);
        peerPanel.Children.Add(peerBox);
        string PeerScheme() => (peerProtocolCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? PeerAddresses.Tcp;
        var nameBox = new TextBox { MinWidth = 320 };
        var secretBox = new TextBox { MinWidth = 320 };
        var hostBox = new TextBox { MinWidth = 320, Watermark = Environment.MachineName };

        var ipModeCombo = new ComboBox { MinWidth = 150 };
        ipModeCombo.Items.Add(new ComboBoxItem { Content = "DHCP 自动获取" });
        ipModeCombo.Items.Add(new ComboBoxItem { Content = "静态 IPv4" });
        var staticIpBox = new TextBox
        {
            Text = NetworkConfigToml.DisplayIpv4(profile.StaticIpv4.Length > 0 ? profile.StaticIpv4 : NetworkConfigToml.DefaultStaticIpv4),
            MinWidth = 162,
            Watermark = NetworkConfigToml.DisplayIpv4(NetworkConfigToml.DefaultStaticIpv4)
        };
        var addressPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        addressPanel.Children.Add(staticIpBox);
        addressPanel.Children.Add(ipModeCombo);

        var protocolCombo = new ComboBox { MinWidth = 150 };
        protocolCombo.Items.Add(new ComboBoxItem { Content = "Default", Tag = NetworkFormValues.ProtocolDefault });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "KCP", Tag = NetworkFormValues.ProtocolKcp });
        protocolCombo.Items.Add(new ComboBoxItem { Content = "QUIC", Tag = NetworkFormValues.ProtocolQuic });

        var compatSwitch = new ToggleSwitch { OnContent = "开启", OffContent = "关闭", MinWidth = 0 };
        ToolTip.SetTip(compatSwitch, "为子网代理和 KCP 代理开启用户网络栈，并绑定物理网卡");

        cardStack.Children.Add(OptionRow("配置名称", displayBox));
        cardStack.Children.Add(OptionRow("Peer 地址", peerPanel));
        cardStack.Children.Add(OptionRow("网络名称", nameBox));
        cardStack.Children.Add(OptionRow("网络密钥", secretBox));
        cardStack.Children.Add(OptionRow("节点名", hostBox));
        cardStack.Children.Add(OptionRow("地址", addressPanel));
        cardStack.Children.Add(OptionRow("协议", protocolCombo));
        cardStack.Children.Add(OptionRow("联机兼容", compatSwitch));

        // 当前网络的配置文件（TOML）是唯一数据源：普通设置与高级设置都直接改写它，“文件编辑”窗口编辑全文
        string currentToml = profile.ConfigToml;
        var tomlError = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = RgbBrush(248, 113, 113),
            IsVisible = false
        };

        string GetToml() => currentToml;

        NetworkFormValues ReadForm() => new()
        {
            Peers = PeerAddresses.Expand(PeerScheme(),
                (peerBox.Text ?? string.Empty).Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
            NetworkName = (nameBox.Text ?? string.Empty).Trim(),
            NetworkSecret = (secretBox.Text ?? string.Empty).Trim(),
            Hostname = (hostBox.Text ?? string.Empty).Trim(),
            Dhcp = ipModeCombo.SelectedIndex != 1,
            StaticIpv4 = NetworkConfigToml.NormalizeIpv4(staticIpBox.Text),
            Protocol = (protocolCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? NetworkFormValues.ProtocolDefault,
            GameCompat = compatSwitch.IsChecked == true
        };

        void ShowTomlError(string? message)
        {
            tomlError.Text = message is null ? string.Empty : $"配置文件有误，设置暂时无法同步，请在“文件编辑”中修正：{message}";
            tomlError.IsVisible = message is not null;
        }

        bool writingForm = false;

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
                protocolCombo.SelectedIndex = v.Protocol switch
                {
                    NetworkFormValues.ProtocolKcp => 1,
                    NetworkFormValues.ProtocolQuic => 2,
                    _ => 0
                };
                compatSwitch.IsChecked = v.GameCompat;
            }
            finally
            {
                writingForm = false;
            }
            UpdateAddressBox();
        }

        void UpdateAddressBox() => staticIpBox.IsVisible = ipModeCombo.SelectedIndex == 1;

        void OnFormChanged()
        {
            if (writingForm) return;
            UpdateAddressBox();
            try
            {
                currentToml = NetworkConfigToml.Apply(currentToml, ReadForm());
                ShowTomlError(null);
            }
            catch (FormatException ex)
            {
                ShowTomlError(ex.Message);
            }
        }

        try
        {
            WriteForm(NetworkConfigToml.Read(profile.ConfigToml));
        }
        catch (FormatException ex)
        {
            ShowTomlError(ex.Message);
        }
        UpdateAddressBox();

        foreach (var box in new[] { peerBox, nameBox, secretBox, hostBox, staticIpBox })
        {
            box.TextChanged += (_, _) => OnFormChanged();
        }
        ipModeCombo.SelectionChanged += (_, _) => OnFormChanged();
        protocolCombo.SelectionChanged += (_, _) => OnFormChanged();
        peerProtocolCombo.SelectionChanged += (_, _) => OnFormChanged();
        compatSwitch.IsCheckedChanged += (_, _) => OnFormChanged();

        var autoCheck = new CheckBox { Content = "软件启动后自动开启该网络", IsChecked = profile.AutoStart, MinWidth = 0 };

        // 校验并保存一份配置文件；成功返回 null，否则返回原因
        async Task<string?> SaveTomlAsync(string toml)
        {
            try
            {
                NetworkConfigToml.Read(toml);
                if (await _etManager.CheckConfigErrorAsync(toml) is { } coreError)
                {
                    return $"EasyTier 核心无法解析该配置。{coreError}";
                }
                NetworkConfigToml.Store(profile, toml);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }

            profile.DisplayName = (displayBox.Text ?? string.Empty).Trim();
            profile.AutoStart = autoCheck.IsChecked == true;
            _configStore.Save(_config);
            // 保存时可能补全了网卡名称等默认项
            currentToml = profile.ConfigToml;
            return null;
        }

        async Task<bool> SaveAsync()
        {
            if (await SaveTomlAsync(GetToml()) is { } error)
            {
                await ShowMessageAsync("配置有误，未保存", error);
                return false;
            }
            return true;
        }

        async Task SaveAndNotifyAsync()
        {
            if (await SaveAsync())
            {
                ShowNotification("网络配置已保存", UiNotifySeverities.Success);
            }
        }

        async Task SaveAndConnectAsync()
        {
            if (!await SaveAsync()) return;
            try
            {
                await _etManager.StartNetworkAsync(profile, () => _config.Networks);
                NavigateTo("core:overview");
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("启动失败", ex.Message);
            }
        }

        // 文件编辑：独立窗口编辑整份配置文件，保存后页面按新文件重新显示
        void OpenFileEditor()
        {
            if (_tomlEditorWindow is { } open)
            {
                open.Activate();
                return;
            }
            var window = new TomlEditorWindow(profile.DisplayName, GetToml(), async toml =>
            {
                var error = await SaveTomlAsync(toml);
                if (error is null)
                {
                    ShowNotification("配置文件已保存", UiNotifySeverities.Success);
                    if (_activeRoute == "core:quick") RenderActiveRoute();
                }
                return error;
            });
            _tomlEditorWindow = window;
            window.Closed += (_, _) => _tomlEditorWindow = null;
            window.Show(this);
        }

        StackPanel CreateSaveBar()
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
            var saveBtn = new Button { Content = "保存配置" };
            saveBtn.Click += async (_, _) => await SaveAndNotifyAsync();
            var saveAndStartBtn = new Button
            {
                Content = "保存并连接",
                Background = RgbBrush(124, 92, 255),
                Foreground = Brushes.White
            };
            saveAndStartBtn.Click += async (_, _) => await SaveAndConnectAsync();
            bar.Children.Add(saveBtn);
            bar.Children.Add(saveAndStartBtn);
            return bar;
        }

        var btnBar = CreateSaveBar();
        autoCheck.VerticalAlignment = VerticalAlignment.Center;
        btnBar.Children.Add(autoCheck);
        var fileEditBtn = new Button { Content = "文件编辑", Tag = FileEditButtonTag, VerticalAlignment = VerticalAlignment.Bottom };
        ToolTip.SetTip(fileEditBtn, "在新窗口中直接编辑这个网络的配置文件（TOML）");
        fileEditBtn.Click += (_, _) => OpenFileEditor();
        var saveRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        saveRow.Children.Add(btnBar);
        Grid.SetColumn(fileEditBtn, 1);
        saveRow.Children.Add(fileEditBtn);
        cardStack.Children.Add(tomlError);
        // 客户端设置页：开机自启动、免重复授权与 EasyTier 核心管理（与网络无关，切换即生效，不需要保存）
        _globalSettingsHost = new Border();
        RefreshGlobalSettingsCard();
        var clientStack = new StackPanel { Spacing = 12 };
        clientStack.Children.Add(_globalSettingsHost);
        clientStack.Children.Add(Divider());
        clientStack.Children.Add(BuildCoreManagementSection());
        var clientPanel = new ScrollViewer { Content = new Border { Padding = new Thickness(18, 14, 18, 16), Child = clientStack } };

        // 运行日志页：日志框占满剩余高度
        var clearLogBtn = new Button { Content = "清空日志", HorizontalAlignment = HorizontalAlignment.Right };
        clearLogBtn.Click += (_, _) =>
        {
            _etManager.ClearLogs(profile.NetworkId);
            if (_logTextBox is not null) _logTextBox.Text = string.Empty;
        };
        _logTextBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = MonospaceFont,
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Top,
            Text = string.Join(Environment.NewLine, _etManager.GetLogs(profile.NetworkId))
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_logTextBox, ScrollBarVisibility.Auto);
        var logPanel = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8, Margin = new Thickness(18, 14, 18, 16) };
        Grid.SetRow(_logTextBox, 1);
        logPanel.Children.Add(clearLogBtn);
        logPanel.Children.Add(_logTextBox);

        // 横向标签：普通设置 / 高级设置（含访问控制、端口转发；表单直接改写配置文件，改完点“保存配置”）/ 运行日志
        var tabs = new List<(string Title, Control Content, bool Saves)>
        {
            (NetworkTabGeneral, cardStack, true),
            (NetworkTabAdvanced, BuildAdvancedTab(GetToml, t => currentToml = t), true),
            (NetworkTabClient, clientPanel, false),
            (NetworkTabLogs, logPanel, false)
        };

        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 14 };
        var tabCard = CreateTabbedCard(tabs, saveRow);
        Grid.SetRow(tabCard, 1);
        page.Children.Add(CreateNetworkSelectorBar());
        page.Children.Add(tabCard);
        ContentHost.Children.Clear();
        ContentHost.Children.Add(page);
    }

    internal const string NetworkTabGeneral = "普通设置";
    internal const string NetworkTabAdvanced = "高级设置";
    internal const string NetworkTabClient = "客户端设置";
    internal const string NetworkTabLogs = "运行日志";

    /// <summary>网络配置页当前的标签（重新渲染页面时保持）。</summary>
    private string _networkConfigTab = NetworkTabGeneral;

    /// <summary>切换网络配置页的标签（测试用）。</summary>
    internal void SelectNetworkConfigTab(string title)
    {
        if (_activeRoute == "core:quick" && _selectNetworkTabInPlace is { } select) select(title);
        else _networkConfigTab = title;
    }

    /// <summary>当前网络配置页的原地切换标签（不重建页面，未保存的修改保留）。</summary>
    private Action<string>? _selectNetworkTabInPlace;

    /// <summary>
    /// 带横向标签的卡片：顶部一行标签（选中的标签下方紫色指示条），中间为标签内容（在卡片内滚动），
    /// 底部保存栏固定显示（不需要保存的标签隐藏保存栏）。页面本身不滚动。
    /// </summary>
    private Border CreateTabbedCard(List<(string Title, Control Content, bool Saves)> tabs, Control saveRow)
    {
        if (tabs.All(t => t.Title != _networkConfigTab)) _networkConfigTab = tabs[0].Title;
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
            _networkConfigTab = title;
            for (int i = 0; i < headers.Count; i++)
            {
                bool active = i == index;
                headers[i].Text.Foreground = active ? RgbBrush(243, 244, 246) : RgbBrush(156, 163, 175);
                headers[i].Text.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
                headers[i].Indicator.Background = active ? RgbBrush(124, 92, 255) : Brushes.Transparent;
            }
            if (content.Parent is Decorator d) d.Child = null;
            // 运行日志与客户端设置自己处理高度与滚动；其他标签的内容在卡片内滚动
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
        Select(tabs.FindIndex(t => t.Title == _networkConfigTab));
        _selectNetworkTabInPlace = title => { int i = tabs.FindIndex(t => t.Title == title); if (i >= 0) Select(i); };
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
    private void RefreshGlobalSettingsCard()
    {
        if (_globalSettingsHost is null) return;

        // 客户端设置页的第一节（与网络无关，切换即生效，不需要保存）
        var globalStack = new StackPanel { Spacing = 12 };
        globalStack.Children.Add(SubTitle("启动与授权"));
        var startupSwitch = new ToggleSwitch
        {
            IsChecked = _config.RunOnStartup,
            OnContent = "开启",
            OffContent = "关闭",
            MinWidth = 0
        };
        _runOnStartupSwitch = startupSwitch;
        startupSwitch.IsCheckedChanged += (_, _) =>
        {
            if (_suppressStartupSwitchEvents || !ReferenceEquals(_runOnStartupSwitch, startupSwitch)) return;
            _ = ApplyRunOnStartupAsync(startupSwitch.IsChecked == true, showErrorDialog: true);
        };
        globalStack.Children.Add(OptionRow(GetAutoStartLabel(), startupSwitch, GetAutoStartDescription()));
        globalStack.Children.Add(CreatePersistentPrivilegeRow());

        if (!OperatingSystem.IsWindows())
        {
            // Linux / macOS：说明 easytier-core 的启动方式（直接启动 / 经特权助手提权）
            globalStack.Children.Add(OptionRow("EasyTier 核心启动方式", new TextBlock
            {
                Text = _etManager.CoreLaunchDescription,
                FontSize = 12.5,
                MaxWidth = 420,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = RgbBrush(156, 163, 175)
            }));
        }

        // 检查更新与更新在左上角版本号旁（MainWindow.Update.cs），这里不再重复
        _globalSettingsHost.Child = globalStack;
    }

    /// <summary>“开机自启动”选项标题：Windows 与原版一致；macOS 常驻菜单栏。</summary>
    private static string GetAutoStartLabel() =>
        OperatingSystem.IsMacOS()
            ? "开机自启动 (登录系统后静默驻留菜单栏)"
            : "开机自启动 (登录系统后静默驻留托盘)";

    /// <summary>“开机自启动”的实现方式说明（按平台）。</summary>
    private static string GetAutoStartDescription()
    {
        if (OperatingSystem.IsWindows())
        {
            return "通过 Windows 任务计划程序在登录时以管理员权限启动，无需每次确认 UAC";
        }
        if (OperatingSystem.IsMacOS())
        {
            return "添加到 macOS 登录项，登录后自动在后台启动";
        }
        return "添加到桌面环境的登录自启动项（XDG Autostart），登录桌面后自动启动";
    }
}
