using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    private TextBox? _logTextBox;
    private ToggleSwitch? _runOnStartupSwitch;
    private bool _suppressStartupSwitchEvents;
    private Border? _globalSettingsHost;

    /// <summary>客户端设置里“启动与授权”一节（3.0.4 起排在 EasyTier 核心下面）。</summary>
    private Border? _startupSettingsHost;
    private Func<(string Toml, string Name, bool Auto)>? _readNetworkDraft;
    /// <summary>各网络打开着的“文件编辑”窗口（按网络 ID；每个窗口只保存到自己的网络）。</summary>
    private readonly Dictionary<string, TomlEditorWindow> _tomlEditorWindows = new(StringComparer.Ordinal);

    /// <summary>网络被删除时关掉它的“文件编辑”窗口（否则保存会写进已删除的网络）。</summary>
    private void CloseTomlEditor(string networkId)
    {
        if (_tomlEditorWindows.Remove(networkId, out var window)) window.Close();
    }

    /// <summary>“文件编辑”按钮的 Tag（测试用）。</summary>
    internal const string FileEditButtonTag = "file-edit";

    private void RenderNetworkConfigPage()
    {
        var profile = GetSelectedProfile();
        // 新页面：上一个页面的红框输入不再算数
        NetworkConfigForms.ResetInvalidFields();
        NetworkConfigToml.EnsureGenerated(profile);
        // 普通设置页的内容（配置名称 + 网络表单）
        var cardStack = new StackPanel { Spacing = 12 };
        var displayBox = new TextBox { Text = profile.DisplayName, MinWidth = 320 };
        cardStack.Children.Add(OptionRow(Tr("配置名称", "Config name"), displayBox));

        // 当前网络的配置文件（TOML）是唯一数据源：普通设置与高级设置都直接改写它，“文件编辑”窗口编辑全文
        string currentToml = profile.ConfigToml;
        string GetToml() => currentToml;
        cardStack.Children.Add(NetworkConfigForms.BuildGeneralForm(GetToml, t => currentToml = t, Environment.MachineName, profile.StaticIpv4));

        // 完全信任该网络（本程序的设置，切换即保存）：放在普通设置最后，勾选前校验密钥长度并弹出警告
        var trustBox = BuildTrustNetworkBox(profile, GetToml);
        cardStack.Children.Add(trustBox);

        var autoCheck = new CheckBox { Content = Tr("软件启动后自动开启该网络", "Connect this network when the app starts"), IsChecked = profile.AutoStart, MinWidth = 0 };

        // 校验并保存一份配置文件；成功返回 null，否则返回原因
        _readNetworkDraft = () => (GetToml(), displayBox.Text ?? string.Empty, autoCheck.IsChecked == true);
        string baseline = profile.ConfigToml;
        string Conflict() => Tr("配置已在其他窗口修改。请保留你的修改，重新打开最新配置后再保存。",
            "The config changed in another window. Keep a copy of your edits and reopen the latest config before saving.");
        async Task<string?> SaveTomlAsync(string toml, string expected, Func<bool> stillCurrent, bool fileOnly = false)
        {
            var name = (displayBox.Text ?? string.Empty).Trim();
            bool start = autoCheck.IsChecked == true;
            bool Valid() => _config.Networks.Contains(profile) && profile.ConfigToml == expected && stillCurrent();
            if (!Valid()) return Conflict();
            try
            {
                var parsed = NetworkConfigToml.Read(toml);
                if (await _etManager.CheckConfigErrorAsync(toml) is { } coreError)
                    return Tr($"EasyTier 核心无法解析该配置。{coreError}", $"The EasyTier core can't parse this config. {coreError}");
                if (!Valid()) return Conflict();
                _configStore.SaveNetwork(_config, profile, toml, fileOnly ? profile.DisplayName : name, fileOnly ? profile.AutoStart : start);
                currentToml = baseline = profile.ConfigToml;
                if (profile.TrustNetwork && !NetworkProfile.CanTrustSecret(parsed.NetworkSecret))
                {
                    SetTrustNetwork(profile, false);
                    trustBox.IsChecked = false;
                    ShowNotification(Tr("网络密钥长度不超过 16 个字符，已自动关闭「完全信任该网络」",
                        "Network secret is not longer than 16 characters; \"Fully trust this network\" was turned off."), UiNotifySeverities.Warning);
                }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Tr($"配置没能写入磁盘：{ex.Message}", $"Couldn't write the config to disk: {ex.Message}");
            }
            catch (Exception ex) { return ex.Message; }
        }

        async Task<bool> SaveAsync()
        {
            // 表单里还有红框（格式不对、没写进配置）的输入时不保存，否则会提示“已保存”却丢了这些修改
            if (NetworkConfigForms.InvalidFieldCount > 0)
            {
                await ShowMessageAsync(Tr("配置有误，未保存", "Config has errors and wasn't saved"),
                    Tr($"有 {NetworkConfigForms.InvalidFieldCount} 项输入格式不对（红框），请改正后再保存。",
                        $"{NetworkConfigForms.InvalidFieldCount} input(s) are invalid (red border). Fix them, then save."));
                return false;
            }
            var draft = GetToml();
            if (await SaveTomlAsync(draft, baseline, () => GetToml() == draft) is { } error)
            {
                await ShowMessageAsync(Tr("配置有误，未保存", "Config has errors and wasn't saved"), error);
                return false;
            }
            return true;
        }

        async Task SaveAndNotifyAsync()
        {
            if (await SaveAsync())
            {
                ShowNotification(Tr("网络配置已保存", "Network config saved"), UiNotifySeverities.Success);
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
                await ShowErrorAsync(Tr("启动失败", "Couldn't start"), ex);
            }
        }

        // 文件编辑：独立窗口编辑整份配置文件，保存后页面按新文件重新显示
        void OpenFileEditor()
        {
            // 每个网络各自一个窗口：切换到别的网络后点“文件编辑”打开的是那个网络的文件，而不是把上一个网络的窗口调到前面
            if (_tomlEditorWindows.TryGetValue(profile.NetworkId, out var open))
            {
                open.Activate();
                return;
            }
            var opened = baseline;
            var formAtOpen = GetToml();
            bool ShowingProfile() => _activeRoute == "core:quick" && _selectedNetworkId == profile.NetworkId;
            TomlEditorWindow? window = null;
            bool CanSave()
            {
                if (!_tomlEditorWindows.TryGetValue(profile.NetworkId, out var active) || active != window) return false;
                if (!ShowingProfile() || _readNetworkDraft is null) return true;
                var draft = _readNetworkDraft();
                return (draft.Toml == formAtOpen || draft.Toml == opened) && draft.Name == profile.DisplayName &&
                    draft.Auto == profile.AutoStart && NetworkConfigForms.InvalidFieldCount == 0;
            }
            window = new TomlEditorWindow(profile.DisplayName, formAtOpen, async toml =>
            {
                var error = await SaveTomlAsync(toml, opened, CanSave, fileOnly: true);
                if (error is null)
                {
                    ShowNotification(Tr("配置文件已保存", "Config file saved"), UiNotifySeverities.Success);
                    // 只在页面显示的正是这个网络时刷新（否则会丢掉另一个网络页面上还没保存的修改）
                    if (ShowingProfile()) RenderActiveRoute();
                }
                return error;
            });
            string networkId = profile.NetworkId;
            _tomlEditorWindows[networkId] = window;
            window.Closed += (_, _) =>
            {
                if (_tomlEditorWindows.TryGetValue(networkId, out var current) && current == window) _tomlEditorWindows.Remove(networkId);
            };
            window.Show(this);
        }

        StackPanel CreateSaveBar()
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
            var saveBtn = new Button { Content = Tr("保存配置", "Save config") };
            saveBtn.Click += async (_, _) => await SaveAndNotifyAsync();
            var saveAndStartBtn = new Button
            {
                Content = Tr("保存并连接", "Save and connect"),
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
        var fileEditBtn = new Button { Content = Tr("文件编辑", "Edit file"), Tag = FileEditButtonTag, VerticalAlignment = VerticalAlignment.Bottom };
        ToolTip.SetTip(fileEditBtn, Tr("在新窗口中直接编辑这个网络的配置文件（TOML）", "Edit this network's config file (TOML) in a new window"));
        fileEditBtn.Click += (_, _) => OpenFileEditor();
        var saveRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        saveRow.Children.Add(btnBar);
        Grid.SetColumn(fileEditBtn, 1);
        saveRow.Children.Add(fileEditBtn);
        // 客户端设置页：开机自启动、免重复授权与 EasyTier 核心管理（与网络无关，切换即生效，不需要保存）
        // 顺序：界面 → EasyTier 核心 → 启动与授权（3.0.4 起）
        _globalSettingsHost = new Border();
        _startupSettingsHost = new Border();
        RefreshGlobalSettingsCard();
        var clientStack = new StackPanel { Spacing = 12 };
        clientStack.Children.Add(_globalSettingsHost);
        clientStack.Children.Add(Divider());
        clientStack.Children.Add(BuildCoreManagementSection());
        clientStack.Children.Add(Divider());
        clientStack.Children.Add(_startupSettingsHost);
        clientStack.Children.Add(Divider());
        _versionPanel = new StackPanel { Spacing = 8 };
        clientStack.Children.Add(_versionPanel);
        RenderVersions();
        var clientPanel = new ScrollViewer { Content = new Border { Padding = new Thickness(18, 14, 18, 16), Child = clientStack } };

        // 运行日志页：日志框占满剩余高度
        var clearLogBtn = new Button { Content = Tr("清空日志", "Clear logs"), HorizontalAlignment = HorizontalAlignment.Right };
        clearLogBtn.Click += (_, _) =>
        {
            _etManager.ClearLogs(profile.NetworkId);
            if (_logTextBox is not null) _logTextBox.Text = string.Empty;
        };
        _logTextBox = NetworkConfigForms.CreateLogBox(string.Join(Environment.NewLine, _etManager.GetLogs(profile.NetworkId)));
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

        var tabCard = NetworkConfigForms.CreateTabbedCard(tabs, saveRow, _networkConfigTab, t => _networkConfigTab = t, out var select, out var tabBarControl, externalHeader: true);
        _selectNetworkTabInPlace = select;

        // 将标签切换栏与“当前编辑网络”选择器统一放到标题栏（PluginTitleSlot）
        var topBarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetColumn(tabBarControl, 0);
        var selectorBar = CreateNetworkSelectorBar();
        Grid.SetColumn(selectorBar, 2);
        topBarGrid.Children.Add(tabBarControl);
        topBarGrid.Children.Add(selectorBar);
        PluginTitleSlot.HorizontalAlignment = HorizontalAlignment.Stretch;
        PluginTitleSlot.Child = topBarGrid;

        ContentHost.Children.Clear();
        ContentHost.Children.Add(tabCard);
    }

    // 标签标题兼作标签的键（按当前语言；切换语言会重启界面，运行中不变）
    internal static string NetworkTabGeneral => NetworkConfigForms.TabGeneral;
    internal static string NetworkTabAdvanced => NetworkConfigForms.TabAdvanced;
    internal static string NetworkTabClient => Tr("客户端设置", "App Settings");
    internal static string NetworkTabLogs => NetworkConfigForms.TabLogs;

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

    /// <summary>带横向标签的卡片（<see cref="NetworkConfigForms.CreateTabbedCard"/>），记住当前标签以便重建页面时保持。</summary>
    private Border CreateTabbedCard(List<(string Title, Control Content, bool Saves)> tabs, Control saveRow)
    {
        var card = NetworkConfigForms.CreateTabbedCard(tabs, saveRow, _networkConfigTab, t => _networkConfigTab = t, out var select);
        _selectNetworkTabInPlace = select;
        return card;
    }

    private void RefreshGlobalSettingsCard()
    {
        if (_globalSettingsHost is null) return;

        // 客户端设置页的第一节（与网络无关，切换即生效，不需要保存）
        var globalStack = new StackPanel { Spacing = 12 };
        globalStack.Children.Add(SubTitle(Tr("界面", "Interface")));
        globalStack.Children.Add(CreateLanguageRow());
        var interfaceStack = globalStack;
        globalStack = new StackPanel { Spacing = 12 };
        globalStack.Children.Add(SubTitle(Tr("启动与授权", "Startup and authorization")));
        var startupSwitch = new ToggleSwitch
        {
            IsChecked = _config.RunOnStartup,
            OnContent = Tr("开启", "On"),
            OffContent = Tr("关闭", "Off"),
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
            globalStack.Children.Add(OptionRow(Tr("EasyTier 核心启动方式", "How the EasyTier core starts"), new TextBlock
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
        _globalSettingsHost.Child = interfaceStack;
        if (_startupSettingsHost is not null) _startupSettingsHost.Child = globalStack;
    }

    /// <summary>“开机自启动”选项标题：Windows 与原版一致；macOS 常驻菜单栏。</summary>
    private static string GetAutoStartLabel() =>
        OperatingSystem.IsMacOS()
            ? Tr("开机自启动 (登录系统后静默驻留菜单栏)", "Start at login (stays quietly in the menu bar)")
            : Tr("开机自启动 (登录系统后静默驻留托盘)", "Start at login (stays quietly in the tray)");

    /// <summary>“开机自启动”的实现方式说明（按平台）。</summary>
    private static string GetAutoStartDescription()
    {
        if (OperatingSystem.IsWindows())
        {
            return Tr("通过 Windows 任务计划程序在登录时以管理员权限启动，无需每次确认 UAC",
                "Starts as administrator at login through Windows Task Scheduler, without a UAC prompt each time");
        }
        if (OperatingSystem.IsMacOS())
        {
            return Tr("添加到 macOS 登录项，登录后自动在后台启动", "Added to macOS Login Items; starts in the background after you log in");
        }
        return Tr("添加到桌面环境的登录自启动项（XDG Autostart），登录桌面后自动启动",
            "Added to your desktop's autostart entries (XDG Autostart); starts after you log in");
    }
}
