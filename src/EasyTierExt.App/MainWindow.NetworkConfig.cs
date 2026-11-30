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

    private void RenderNetworkConfigPage()
    {
        var profile = GetSelectedProfile();
        NetworkConfigToml.EnsureGenerated(profile);
        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(CreateNetworkSelectorBar());

        var card = CreateCard("普通设置");
        var cardStack = (StackPanel)card.Child!;

        var displayBox = new TextBox { Text = profile.DisplayName, MinWidth = 320 };
        var peerBox = new TextBox { MinWidth = 320, MaxWidth = 520, Watermark = "tcp://host:11010，多个用逗号分隔" };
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
        cardStack.Children.Add(OptionRow("Peer 地址", peerBox));
        cardStack.Children.Add(OptionRow("网络名称", nameBox));
        cardStack.Children.Add(OptionRow("网络密钥", secretBox));
        cardStack.Children.Add(OptionRow("节点名", hostBox));
        cardStack.Children.Add(OptionRow("地址", addressPanel));
        cardStack.Children.Add(OptionRow("协议", protocolCombo));
        cardStack.Children.Add(OptionRow("联机兼容", compatSwitch));

        // 高级设置：直接编辑 EasyTier TOML 配置
        var tomlBox = new TextBox
        {
            AcceptsReturn = true,
            Height = 340,
            FontFamily = MonospaceFont,
            FontSize = 12.5,
            TextWrapping = TextWrapping.NoWrap,
            Text = profile.ConfigToml
        };
        ScrollViewer.SetVerticalScrollBarVisibility(tomlBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(tomlBox, ScrollBarVisibility.Auto);
        var tomlError = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = RgbBrush(248, 113, 113),
            IsVisible = false
        };

        string GetToml() => (tomlBox.Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

        NetworkFormValues ReadForm() => new()
        {
            Peers = (peerBox.Text ?? string.Empty).Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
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
            tomlError.Text = message is null ? string.Empty : $"config 有误，暂时无法与普通设置同步：{message}";
            tomlError.IsVisible = message is not null;
        }

        // 记录“最后一次由程序写入的内容”来忽略自身引发的 TextChanged，
        // 避免快速输入时表单与 TOML 互相覆盖。
        string? tomlWrittenByForm = null;
        NetworkFormValues? formWrittenByToml = null;
        bool writingForm = false;

        void WriteForm(NetworkFormValues v)
        {
            writingForm = true;
            try
            {
                peerBox.Text = string.Join(", ", v.Peers);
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
            formWrittenByToml = ReadForm();
            UpdateAddressBox();
        }

        void UpdateAddressBox() => staticIpBox.IsVisible = ipModeCombo.SelectedIndex == 1;

        void OnTomlChanged()
        {
            var toml = GetToml();
            if (toml == tomlWrittenByForm) return;
            tomlWrittenByForm = null;
            try
            {
                var values = NetworkConfigToml.Read(toml);
                ShowTomlError(null);
                if (!values.SameAs(ReadForm())) WriteForm(values);
            }
            catch (FormatException ex)
            {
                ShowTomlError(ex.Message);
            }
        }

        void OnFormChanged()
        {
            if (writingForm) return;
            UpdateAddressBox();
            var form = ReadForm();
            if (formWrittenByToml is not null && form.SameAs(formWrittenByToml)) return;
            formWrittenByToml = null;
            try
            {
                var toml = GetToml();
                var updated = NetworkConfigToml.Apply(toml, form);
                ShowTomlError(null);
                if (updated != toml)
                {
                    tomlWrittenByForm = updated;
                    tomlBox.Text = updated;
                }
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
        formWrittenByToml = ReadForm();
        UpdateAddressBox();

        foreach (var box in new[] { peerBox, nameBox, secretBox, hostBox, staticIpBox })
        {
            box.TextChanged += (_, _) => OnFormChanged();
        }
        ipModeCombo.SelectionChanged += (_, _) => OnFormChanged();
        protocolCombo.SelectionChanged += (_, _) => OnFormChanged();
        compatSwitch.IsCheckedChanged += (_, _) => OnFormChanged();
        tomlBox.TextChanged += (_, _) => OnTomlChanged();

        var autoCheck = new CheckBox { Content = "随软件自动启动", IsChecked = profile.AutoStart, MinWidth = 0 };

        async Task<bool> SaveAsync()
        {
            try
            {
                var toml = GetToml();
                NetworkConfigToml.Read(toml);
                if (!await _etManager.CheckConfigAsync(toml))
                {
                    throw new FormatException("EasyTier 核心无法解析该配置，请检查高级设置中的 TOML 内容。");
                }
                NetworkConfigToml.Store(profile, toml);
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("配置有误，未保存", ex.Message);
                return false;
            }

            profile.DisplayName = (displayBox.Text ?? string.Empty).Trim();
            profile.AutoStart = autoCheck.IsChecked == true;
            _configStore.Save(_config);

            // 保存时可能补全了网卡名称等默认项
            if (GetToml() != profile.ConfigToml)
            {
                tomlWrittenByForm = profile.ConfigToml;
                tomlBox.Text = profile.ConfigToml;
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
        cardStack.Children.Add(btnBar);
        stack.Children.Add(card);

        _globalSettingsHost = new Border();
        stack.Children.Add(_globalSettingsHost);
        RefreshGlobalSettingsCard();

        var tipPanel = new StackPanel { Spacing = 2 };
        tipPanel.Children.Add(new TextBlock
        {
            Text = "直接修改 EasyTier 的 config (TOML)。可在下方网站中调整配置后粘贴到此处：",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = RgbBrush(156, 163, 175)
        });
        var assistantLink = new HyperlinkButton
        {
            Content = NetworkConfigToml.AssistantUrl,
            Padding = new Thickness(0, 2, 0, 2)
        };
        assistantLink.Click += (_, _) => PlatformShell.OpenUrl(NetworkConfigToml.AssistantUrl);
        tipPanel.Children.Add(assistantLink);

        var advStack = new StackPanel { Spacing = 10, Margin = new Thickness(0, 6, 0, 2) };
        advStack.Children.Add(tipPanel);
        advStack.Children.Add(tomlBox);
        advStack.Children.Add(CreateSaveBar());

        var advExpander = new Expander
        {
            Header = "高级设置",
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = RgbBrush(28, 28, 32),
            BorderBrush = RgbBrush(46, 46, 53),
            Content = advStack
        };
        // Fluent 主题的折叠标题栏另取资源配色：与内容区统一为卡片深色
        advExpander.Resources["ExpanderHeaderBackground"] = RgbBrush(28, 28, 32);
        advExpander.Resources["ExpanderHeaderBackgroundPointerOver"] = RgbBrush(35, 35, 41);
        advExpander.Resources["ExpanderHeaderBackgroundPressed"] = RgbBrush(28, 28, 32);
        advExpander.Resources["ExpanderHeaderBorderBrush"] = RgbBrush(46, 46, 53);
        advExpander.Resources["ExpanderHeaderBorderBrushPointerOver"] = RgbBrush(46, 46, 53);
        advExpander.Resources["ExpanderHeaderBorderBrushPressed"] = RgbBrush(46, 46, 53);
        advExpander.Resources["ExpanderContentBorderBrush"] = RgbBrush(46, 46, 53);
        stack.Children.Add(advExpander);
        stack.Children.Add(tomlError);

        // Logs at the very bottom of Settings
        var logCard = CreateCard($"核心运行日志 ({profile.DisplayName})");
        var logStack = (StackPanel)logCard.Child!;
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
            Height = 200,
            FontFamily = MonospaceFont,
            FontSize = 12,
            Text = string.Join(Environment.NewLine, _etManager.GetLogs(profile.NetworkId))
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_logTextBox, ScrollBarVisibility.Auto);
        logStack.Children.Add(clearLogBtn);
        logStack.Children.Add(_logTextBox);
        stack.Children.Add(logCard);

        ContentHost.Children.Clear();
        ContentHost.Children.Add(new ScrollViewer { Content = stack });
    }

    private void RefreshGlobalSettingsCard()
    {
        if (_globalSettingsHost is null) return;

        var globalCard = CreateCard("客户端全局设置");
        var globalStack = (StackPanel)globalCard.Child!;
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

        var currentVer = ClientUpdateService.GetCurrentVersion();
        var verSummary = !string.IsNullOrWhiteSpace(_updateStatusSummary)
            ? _updateStatusSummary
            : $"当前版本 v{currentVer}";
        var updateActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        updateActions.Children.Add(new TextBlock
        {
            Text = verSummary,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = _latestUpdate?.HasUpdate == true ? RgbBrush(196, 181, 253) : RgbBrush(156, 163, 175)
        });

        var checkUpdateBtn = new Button
        {
            Content = _checkingUpdate ? "检查中..." : "检查更新",
            IsEnabled = !_checkingUpdate && !_applyingUpdate
        };
        checkUpdateBtn.Click += async (_, _) => await CheckForClientUpdateAsync(manual: true);
        updateActions.Children.Add(checkUpdateBtn);

        if (_latestUpdate is { HasUpdate: true } latest)
        {
            if (!string.IsNullOrWhiteSpace(latest.DownloadUrl))
            {
                var applyBtn = new Button
                {
                    Content = _applyingUpdate ? "正在更新..." : $"更新至 v{latest.LatestVersion} 并重启",
                    IsEnabled = !_applyingUpdate,
                    Background = RgbBrush(124, 92, 255),
                    Foreground = Brushes.White
                };
                applyBtn.Click += async (_, _) => await ApplyClientUpdateAndRestartAsync(applyBtn);
                updateActions.Children.Add(applyBtn);
            }
            else
            {
                var openReleaseBtn = new Button
                {
                    Content = $"前往 Release v{latest.LatestVersion}",
                    Background = RgbBrush(124, 92, 255),
                    Foreground = Brushes.White
                };
                openReleaseBtn.Click += (_, _) => PlatformShell.OpenUrl(latest.HtmlUrl);
                updateActions.Children.Add(openReleaseBtn);
            }
        }

        globalStack.Children.Add(OptionRow("软件版本与更新 (GitHub)", updateActions));

        if (_latestUpdate is { HasUpdate: true } notes && !string.IsNullOrWhiteSpace(notes.ReleaseNotes))
        {
            globalStack.Children.Add(new Border
            {
                Background = RgbBrush(26, 26, 32),
                BorderBrush = RgbBrush(55, 50, 82),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8, 12, 8),
                Child = new TextBlock
                {
                    Text = $"v{notes.LatestVersion} 更新说明：\n{notes.ReleaseNotes}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = RgbBrush(209, 213, 219)
                }
            });
        }

        _globalSettingsHost.Child = globalCard;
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
