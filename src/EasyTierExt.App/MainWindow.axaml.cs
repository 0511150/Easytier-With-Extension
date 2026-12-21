using EasyTierExt.HostCore.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>主窗口启动选项。</summary>
internal sealed class MainWindowOptions
{
    /// <summary>开机自启：只驻留托盘，不主动显示窗口。</summary>
    public bool StartMinimized { get; init; }

    /// <summary>数据目录（配置、插件、运行时文件）；为 null 时使用平台默认数据目录。</summary>
    public string? DataRootDirectory { get; init; }

    /// <summary>
    /// 是否启动后台服务：托盘、开机自启同步、插件管道、局域网发现、插件与网络自动启动、更新检查。
    /// 无界面测试中设为 false——这些服务会创建系统托盘图标、监听命名管道与 UDP 端口、启动子进程并访问网络。
    /// </summary>
    public bool StartBackgroundServices { get; init; } = true;

    /// <summary>插件中心选包与平台标签所用的平台标识；为 null 时为当前平台（无界面测试可模拟 win-arm64 等其他平台）。</summary>
    public string? MarketplaceRid { get; init; }
}

public sealed partial class MainWindow : Window, IHostUiBridge
{
    private readonly MainWindowOptions _options;
    private readonly string _baseDir;
    private readonly ClientConfigStore _configStore;
    private readonly string _updateFailureFile;
    private readonly ClientConfig _config;
    private readonly Dictionary<string, bool> _pluginStates;
    private readonly IChildProcessGuard _guard;
    private readonly EasyTierManager _etManager;
    private readonly PortGateway _gateway;
    private readonly DiscoveryService _discovery;
    private readonly MarketplaceService _marketplace;
    private readonly PluginManager _pluginManager;
    private readonly TrayIconService? _trayIcon;
    private readonly ViewportHostController _viewportController;

    private readonly Dictionary<string, CancellationTokenSource> _coreReconnectCts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _coreReconnectFailures = new(StringComparer.Ordinal);
    private long _lastPeerDiscoveryNudgeTicks;
    private string _activeRoute = "core:overview";
    private string _selectedNetworkId;
    private bool _isExitingForReal;
    private bool _servicesDisposed;
    private bool _trayCheckPending;
    private IClassicDesktopStyleApplicationLifetime? _desktopLifetime;

    private readonly ClientUpdateService _updateService = new();
    private ClientUpdateCheckResult? _latestUpdate;
    private bool _checkingUpdate;
    private bool _applyingUpdate;

    public MainWindow() : this(new MainWindowOptions())
    {
    }

    public MainWindow(bool startMinimized) : this(new MainWindowOptions { StartMinimized = startMinimized })
    {
    }

    internal MainWindow(MainWindowOptions options)
    {
        InitializeComponent();
        ApplyStaticTexts();
        FitInitialSizeToScreen();

        _options = options;
        _baseDir = AppContext.BaseDirectory;

        try
        {
            Icon = TrayIconService.CreateAppIcon();
        }
        catch
        {
            // 图标资源缺失不影响使用
        }

        InitializeUpdateLink();
        InitializeWindowChrome();
        InitializeSidebarLanguageSwitcher();

        var appDataDir = options.DataRootDirectory ?? ClientConfigStore.GetDefaultAppDataRoot();
        _dataRootDir = appDataDir;
        ClientLog.Init(appDataDir);
        _configStore = new ClientConfigStore(appDataDir, _baseDir);
        _updateFailureFile = Path.Combine(appDataDir, "config", ClientUpdateService.UpdateFailureFileName);
        _firewall = new WindowsFirewall(appDataDir);
        _config = _configStore.Load();
        if (_configStore.Recovery is { } recovery)
        {
            ClientLog.Write($"配置文件损坏，已{(recovery.FromBackup ? "从备份恢复" : "重置为默认")}；原文件保留为 {recovery.BrokenPath}");
            Opened += (_, _) => Dispatcher.UIThread.Post(() => ShowNotification(recovery.FromBackup
                ? Tr("配置文件已损坏，已从上次的备份恢复", "The settings file was damaged and has been restored from the last backup")
                : Tr("配置文件已损坏，已重置为默认设置（原文件保留在配置目录）", "The settings file was damaged and was reset to defaults (the original is kept in the config folder)"),
                UiNotifySeverities.Warning, 10_000));
        }
        _pluginStates = _configStore.LoadPluginStates();
        _selectedNetworkId = _config.Networks[0].NetworkId;

        _guard = ChildProcessGuard.CreateForCurrentPlatform(Path.Combine(appDataDir, "run"));
        _etManager = new EasyTierManager(_baseDir, _guard, dataRootDirectory: appDataDir);
        // 统一端口网关：整套程序对虚拟网只开 TCP / UDP 65000（见 docs/统一端口65000.md）
        _gateway = new PortGateway(() => _etManager.GetNetworkStatuses(_config.Networks));
        _discovery = new DiscoveryService(
            () => _etManager.GetNetworkStatuses(_config.Networks),
            netId => _etManager.GetPeers(netId),
            gateway: _gateway);

        _viewportController = new ViewportHostController(
            this,
            (pluginId, vp) => _pluginManager!.SendViewportChangedAsync(pluginId, vp),
            (pluginId, input) => _pluginManager!.SendViewportInputAsync(pluginId, input),
            (pluginId, popout) => _pluginManager!.SendViewportPopoutChangedAsync(pluginId, popout.MenuId, popout.PoppedOut));

        _marketplace = new MarketplaceService(_baseDir, appDataDir, options.MarketplaceRid);
        _pluginManager = new PluginManager(
            _guard,
            () => _etManager.GetNetworkStatuses(_config.Networks),
            netId => _etManager.GetPeers(netId),
            _discovery,
            this,
            dataRootDirectory: appDataDir,
            gateway: _gateway);

        if (options.StartBackgroundServices)
        {
            _trayIcon = new TrayIconService(
                onShow: () => Dispatcher.UIThread.Post(RestoreFromTray),
                isAutoStartEnabled: () => _config.RunOnStartup,
                onToggleAutoStart: () => Dispatcher.UIThread.Post(() => _ = ApplyRunOnStartupAsync(!_config.RunOnStartup, showErrorDialog: false)),
                onExit: () => Dispatcher.UIThread.Post(() => _ = ShutdownAndExitAsync()),
                onRestart: () => Dispatcher.UIThread.Post(() => _ = RestartApplicationAsync()));

            _desktopLifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (_desktopLifetime is not null)
            {
                _desktopLifetime.ShutdownRequested += OnShutdownRequested;
                _desktopLifetime.Exit += OnLifetimeExit;
            }

            // macOS：窗口隐藏后点击 Dock 图标重新显示
            if (Application.Current?.TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
            {
                activatable.Activated += (_, e) =>
                {
                    if (e.Kind == ActivationKind.Reopen)
                    {
                        Dispatcher.UIThread.Post(RestoreFromTray);
                    }
                };
            }
        }

        Closing += OnWindowClosing;
        // 探测能否向插件提供 shared_texture viewport（需要合成器已就绪）
        Opened += (_, _) => _ = Native.SharedTextureSupport.ProbeAsync(this);

        _etManager.NetworksChanged += networks =>
        {
            // 网络状态变化时立即同步统一端口网关并触发一次发现广播，避免网卡重建或短时重连时 65000 端口监听失效
            _ = Task.Run(async () =>
            {
                try { _gateway.Sync(); } catch { }
                try { await _discovery.BroadcastOnceAsync().ConfigureAwait(false); } catch { }
            });
            Dispatcher.UIThread.Post(() =>
            {
                UpdateNetworkIndicators(networks);
                _ = _pluginManager.BroadcastNetworksChangedAsync(networks);
                if (_activeRoute == "core:overview")
                {
                    RefreshOverviewInPlace(networks);
                }
            });
        };

        _etManager.PeersUpdated += (netId, peers) =>
        {
            if (peers.Count > 0)
            {
                long now = Environment.TickCount64;
                long prev = Interlocked.Read(ref _lastPeerDiscoveryNudgeTicks);
                if (now - prev >= 1500 && Interlocked.CompareExchange(ref _lastPeerDiscoveryNudgeTicks, now, prev) == prev)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await _discovery.BroadcastOnceAsync().ConfigureAwait(false); } catch { }
                    });
                }
            }
            Dispatcher.UIThread.Post(() =>
            {
                _ = _pluginManager.BroadcastPeersUpdatedAsync(netId, peers);
                if (_activeRoute == "core:overview")
                {
                    RefreshOverviewPeersRows();
                }
            });
        };

        _etManager.CoreExitedUnexpectedly += exit => Dispatcher.UIThread.Post(() => _ = HandleUnexpectedCoreExitAsync(exit));

        _etManager.LogAppended += (netId, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_activeRoute == "core:quick" && netId == _selectedNetworkId && _logTextBox is not null)
            {
                _logTextBox.Text = string.Join(Environment.NewLine, _etManager.GetLogs(netId));
            }
        });

        BuildStaticMenus();
        _ = InitializeServicesAsync();
    }

    /// <summary>
    /// 关闭窗口时能否隐藏到托盘。部分 Linux 桌面没有系统托盘：此时开机自启也要显示窗口，关闭窗口直接退出。
    /// 读取最近一次检测的结果，不阻塞（Linux 上关闭窗口时会先在后台重新检测，见 OnWindowClosing）。
    /// </summary>
    internal bool CanHideToTray => _trayIcon is { IsAvailable: true };

    /// <summary>当前页面路由（core:overview / core:quick / market:main / plugin:&lt;id&gt;:&lt;menu&gt;）。</summary>
    internal string ActiveRoute => _activeRoute;

    /// <summary>初始尺寸之外为系统标题栏与边框预留的空间（DIP）。</summary>
    internal static readonly Size WindowChromeAllowance = new(16, 48);

    /// <summary>XAML 中的界面文字（XAML 默认中文）按当前语言重新设置。</summary>
    private void ApplyStaticTexts()
    {
        Avalonia.Automation.AutomationProperties.SetName(SidebarSplitter, Tr("调整侧栏宽度", "Resize sidebar"));
        ToolTip.SetTip(SidebarSplitter, Tr("拖动或按左右方向键调整侧栏宽度", "Drag or use the left and right arrow keys to resize the sidebar"));
        CoreMenuHeaderText.Text = Tr("EASYTIER 核心", "EASYTIER CORE");
        PluginMenuHeaderText.Text = Tr("扩展插件", "PLUGINS");
        ToolTip.SetTip(NewFolderButton, Tr("新建文件夹", "New folder"));
        ToolTip.SetTip(AppVersionLink, Tr("点击检查更新", "Click to check for updates"));
        PageTitleText.Text = Tr("网络概览", "Overview");
        UpdateNetworkIndicators(_onlineNetworkCount);
    }

    /// <summary>
    /// 首次显示前按所在屏幕的工作区收紧初始尺寸。Width / Height 是客户区尺寸（DIP，不含标题栏）：
    /// 1920×1080、150% 缩放这类屏幕的工作区只有约 1280×672 DIP，1140×740 的客户区加标题栏会超出工作区、底部被任务栏挡住。
    /// 工作区足够大时（如 100% 缩放的 1080p 屏幕）尺寸不变。
    /// </summary>
    private void FitInitialSizeToScreen()
    {
        try
        {
            var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary;
            if (screen is null || double.IsNaN(Width) || double.IsNaN(Height))
            {
                return;
            }
            var fitted = FitToWorkingArea(new Size(Width, Height), new Size(MinWidth, MinHeight), screen.WorkingArea, screen.Scaling);
            Width = fitted.Width;
            Height = fitted.Height;
        }
        catch
        {
            // 取不到屏幕信息时保持默认尺寸
        }
    }

    /// <summary>
    /// 把期望的客户区尺寸（DIP）收紧到工作区（物理像素，按 <paramref name="scaling"/> 换算为 DIP）减去标题栏与边框的预留之内，
    /// 但不小于最小尺寸。工作区无效时原样返回。
    /// </summary>
    internal static Size FitToWorkingArea(Size desired, Size minimum, PixelRect workingArea, double scaling)
    {
        if (!(scaling > 0) || workingArea.Width <= 0 || workingArea.Height <= 0)
        {
            return desired;
        }
        double maxWidth = workingArea.Width / scaling - WindowChromeAllowance.Width;
        double maxHeight = workingArea.Height / scaling - WindowChromeAllowance.Height;
        return new Size(
            Math.Max(minimum.Width, Math.Min(desired.Width, maxWidth)),
            Math.Max(minimum.Height, Math.Min(desired.Height, maxHeight)));
    }

    private async Task InitializeServicesAsync()
    {
        if (!_options.StartBackgroundServices)
        {
            // 无界面测试：只加载已安装插件的菜单，不启动管道、发现服务、插件与网络
            _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
            ObserveVersions();
            RebuildPluginMenus();
            NavigateTo("core:overview");
            return;
        }

        if (_config.RunOnStartup)
        {
            try
            {
                AutoStartService.SetEnabled(true);
            }
            catch
            {
                _config.RunOnStartup = AutoStartService.IsEnabled();
            }
            _trayIcon?.UpdateAutoStartState();
        }

        // 主程序在线更新会换回随包的核心：按“客户端设置”里手动安装的版本恢复（在授权与启动网络之前）
        await RestoreCoreVersionAtStartupAsync();
        await SyncPersistentPrivilegeAtStartupAsync();
        await PrepareFirewallAsync();

        // 接管更新前（或崩溃前）的主程序留下、仍在运行的核心；失败不影响启动
        var adoptNotes = await AdoptRunningCoresAtStartupAsync();

        try { _gateway.Start(); } catch { }
        _discovery.Start();

        // 插件管道创建失败（例如 Linux 上套接字路径被占用）时不能让整个初始化静默中止：
        // 跳过插件自启并提示，网络自启照常进行
        Exception? pipeError = null;
        try
        {
            _pluginManager.StartServer();
        }
        catch (Exception ex)
        {
            pipeError = ex;
        }

        var installed = _marketplace.ScanInstalledPlugins(_pluginStates);
        _pluginManager.SetInstalledPlugins(installed);
        ObserveVersions();
        RebuildPluginMenus();

        var autoStartErrors = new List<string>();
        if (pipeError is null)
        {
            var enabledPlugins = installed.Where(p => p.Enabled).ToList();
            if (enabledPlugins.Count > 0)
            {
                using var gate = new SemaphoreSlim(4);
                var startErrors = await Task.WhenAll(enabledPlugins.Select(async plugin =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        await _pluginManager.StartPluginAsync(plugin.Manifest.Id);
                        return (string?)null;
                    }
                    catch (Exception ex)
                    {
                        var name = string.IsNullOrWhiteSpace(plugin.Manifest.DisplayName) ? plugin.Manifest.Id : plugin.Manifest.DisplayName;
                        return Tr($"插件“{name}”没有启动：{ex.Message}", $"Plugin \"{name}\" didn't start: {ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));
                foreach (var err in startErrors)
                {
                    if (err is not null) autoStartErrors.Add(err);
                }
            }
        }

        // 已接管的网络保持运行，不重启；其余开机自启或完整重启前正在连接的网络自动启动
        var reconnectIds = new HashSet<string>(App.ReconnectNetworkIds, StringComparer.Ordinal);
        App.ReconnectNetworkIds = [];
        foreach (var net in _config.Networks.Where(n => (n.AutoStart || reconnectIds.Contains(n.NetworkId)) && !_etManager.IsNetworkRunning(n.NetworkId)))
        {
            try { await _etManager.StartNetworkAsync(net, () => _config.Networks); }
            catch (Exception ex) { autoStartErrors.Add(ex is NetworkStartConflictException ? ex.Message : Tr($"网络“{net.DisplayName}”没有启动：{ex.Message}", $"Network \"{net.DisplayName}\" didn't start: {ex.Message}")); }
        }

        NavigateTo("core:overview");
        _ = CheckForClientUpdateAsync(manual: false);

        if (ClientUpdateService.TakeUpdateFailure(_updateFailureFile) is { } updateFailure)
        {
            await ShowMessageAsync(Tr("上次更新没有完成", "The last update didn't finish"), updateFailure, UiNotifySeverities.Warning);
        }

        if (pipeError is not null)
        {
            await ShowMessageAsync(Tr("插件通信管道创建失败", "Couldn't create the plugin pipe"),
                Tr($"插件将无法运行（已跳过插件自动启动），请重新启动本程序后再试。\n{pipeError.Message}",
                    $"Plugins can't run (plugin auto-start was skipped). Please restart the app and try again.\n{pipeError.Message}"));
        }

        if (autoStartErrors.Count > 0)
        {
            await ShowMessageAsync(autoStartErrors.Count > 1
                    ? Tr($"{autoStartErrors.Count} 项自动启动失败", $"{autoStartErrors.Count} items failed to start automatically")
                    : Tr("自动启动失败", "Auto-start failed"),
                string.Join("\n\n", autoStartErrors));
        }

        if (adoptNotes.Count > 0)
        {
            await ShowMessageAsync(Tr("接管运行中的核心", "Took over running cores"), string.Join("\n\n", adoptNotes), UiNotifySeverities.Info);
        }
    }

    /// <summary>用户再次打开程序（新进程通知后随即退出）时显示主窗口。</summary>
    internal void ActivateFromOtherInstance() => RestoreFromTray();

    private void RestoreFromTray()
    {
        if (_isExitingForReal)
        {
            return;
        }
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async Task ApplyRunOnStartupAsync(bool enabled, bool showErrorDialog)
    {
        try
        {
            AutoStartService.SetEnabled(enabled);
            _config.RunOnStartup = enabled;
            SaveConfig();
        }
        catch (Exception ex)
        {
            _config.RunOnStartup = AutoStartService.IsEnabled();
            if (showErrorDialog)
            {
                await ShowErrorAsync(Tr("开机自启动设置失败", "Couldn't change Start at login"), ex);
            }
        }
        finally
        {
            if (_runOnStartupSwitch is not null && _runOnStartupSwitch.IsChecked != _config.RunOnStartup)
            {
                _suppressStartupSwitchEvents = true;
                try
                {
                    _runOnStartupSwitch.IsChecked = _config.RunOnStartup;
                }
                finally
                {
                    _suppressStartupSwitchEvents = false;
                }
            }
            _trayIcon?.UpdateAutoStartState();
        }
    }

    #region Shutdown

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_isExitingForReal)
        {
            return;
        }

        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            // 系统注销 / 关机（三个平台都是放行 ShutdownRequested 之后到这里）：不阻止；
            // 插件由子进程托管在进程退出时结束，核心在 OnLifetimeExit 里尽力停止（与原版一致）
            _isExitingForReal = true;
            return;
        }

        e.Cancel = true;
        if (!_config.MinimizeToTray || _trayIcon is null)
        {
            _ = ShutdownAndExitAsync();
            return;
        }

        // Linux 的托盘宿主可能在运行中消失或出现（面板崩溃、关闭 AppIndicator 扩展、面板晚于本程序启动）：
        // 每次关闭时在后台线程重新检测，检测完再决定隐藏还是退出，避免隐藏到不存在的托盘后再也打不开主窗口。
        // Windows / macOS 立即得到结果，与原版一样当场隐藏
        var check = _trayIcon.CheckAvailabilityAsync();
        if (check.IsCompleted)
        {
            HideToTrayOrExit();
        }
        else if (!_trayCheckPending)
        {
            _ = HideToTrayAfterCheckAsync(check);
        }
    }

    private async Task HideToTrayAfterCheckAsync(Task<bool> check)
    {
        _trayCheckPending = true;
        try
        {
            await check;
        }
        catch
        {
            // 检测失败按不可用处理（CanHideToTray 读到的缓存已更新）
        }
        finally
        {
            _trayCheckPending = false;
        }
        HideToTrayOrExit();
    }

    private void HideToTrayOrExit()
    {
        if (_isExitingForReal)
        {
            return;
        }
        if (CanHideToTray)
        {
            Hide();
        }
        else
        {
            _ = ShutdownAndExitAsync();
        }
    }

    /// <summary>
    /// 平台退出请求（ShutdownRequested）的处理方式（纯函数）。返回 true 表示取消这次请求、改走与托盘“退出”相同的完整退出流程
    /// （先停止插件与网络再结束进程）；false 表示放行：窗口随之以 ApplicationShutdown 关闭，退出时结束托管的子进程，
    /// 与原版在 Windows 注销 / 关机时的行为相同。
    /// <list type="bullet">
    ///   <item>已在退出流程中，或 Windows（只在注销 / 关机时触发）：放行。</item>
    ///   <item>macOS：Cmd+Q、Dock“退出”取消并走完整退出；系统注销 / 重启 / 关机放行——此时取消会让 applicationShouldTerminate:
    ///   返回 NSTerminateCancel，中止整个注销 / 重启。</item>
    ///   <item>Linux 等：Avalonia 只在 X11 会话管理（XSMP）通知注销 / 关机时触发，放行；取消同样会中止注销。</item>
    /// </list>
    /// </summary>
    internal static bool ShouldDeferShutdownRequest(bool exitingForReal, bool isWindows, bool isMacOS, Func<bool> isMacSessionEnding)
    {
        ArgumentNullException.ThrowIfNull(isMacSessionEnding);
        if (exitingForReal || isWindows || !isMacOS)
        {
            return false;
        }
        return !isMacSessionEnding();
    }

    /// <summary>macOS 菜单“退出” / Dock“退出”：与托盘“退出”相同，先停止插件与网络再结束进程；系统结束会话时不阻止。</summary>
    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (!ShouldDeferShutdownRequest(_isExitingForReal, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), IsMacSessionEnding))
        {
            return;
        }
        e.Cancel = true;
        Dispatcher.UIThread.Post(() => _ = ShutdownAndExitAsync());
    }

    private static bool IsMacSessionEnding() => OperatingSystem.IsMacOS() && MacSessionEnd.IsSystemSessionEnding();

    private void OnLifetimeExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (!_servicesDisposed)
        {
            // 未经正常退出流程（如系统注销）：至少结束托管的子进程；核心以分离方式运行，不受子进程托管，
            // 尽力停止（最多 3 秒，在线程池上执行以免等待界面线程）
            try { Task.Run(() => _etManager.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3)); } catch { }
            try { _guard.Dispose(); } catch { }
        }
    }

    /// <summary>启动时接管仍在运行的核心（见 <see cref="EasyTierManager.AdoptRunningCoresAsync"/>）；返回需要提示用户的说明。</summary>
    private async Task<IReadOnlyList<string>> AdoptRunningCoresAtStartupAsync()
    {
        try
        {
            return (await _etManager.AdoptRunningCoresAsync(() => _config.Networks)).Notes;
        }
        catch
        {
            return [];
        }
    }

    private void CancelCoreReconnect(string networkId, bool resetFailures)
    {
        if (_coreReconnectCts.Remove(networkId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        if (resetFailures)
        {
            _coreReconnectFailures.Remove(networkId);
        }
    }

    private void CancelAllCoreReconnects()
    {
        foreach (var cts in _coreReconnectCts.Values)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _coreReconnectCts.Clear();
        _coreReconnectFailures.Clear();
    }

    /// <summary>
    /// 核心意外退出后的自动重连：按退避策略重试最多 3 次，避免瞬断或休眠唤醒后网络永久离线；
    /// 用户主动断开/删除网络或退出程序时立即取消重连；超过上限或遇到冲突时提示具体日志。
    /// </summary>
    private async Task HandleUnexpectedCoreExitAsync(UnexpectedCoreExit exit)
    {
        if (_isExitingForReal || _servicesDisposed) return;

        var profile = _config.Networks.FirstOrDefault(n => n.NetworkId == exit.NetworkId);
        if (profile is null) return;

        _coreReconnectFailures.TryGetValue(exit.NetworkId, out int prevFailures);
        var (shouldRetry, nextAttempt, delay) = CoreAutoReconnectPolicy.Decide(prevFailures, exit.Uptime);
        if (!shouldRetry || _togglingNetworkIds.Contains(exit.NetworkId))
        {
            _coreReconnectFailures.Remove(exit.NetworkId);
            var logs = exit.RecentLogs.Count > 0 ? Tr("\n\n最近的日志：\n", "\n\nRecent logs:\n") + string.Join("\n", exit.RecentLogs) : string.Empty;
            await ShowMessageAsync(Tr("网络已断开", "Network disconnected"),
                Tr($"网络“{exit.DisplayName}”的核心进程意外退出（{exit.ExitCodeText}），自动重连失败，连接已断开。{logs}",
                    $"The core process of network \"{exit.DisplayName}\" exited unexpectedly ({exit.ExitCodeText}). Automatic reconnection failed and the connection was lost.{logs}"));
            return;
        }

        CancelCoreReconnect(exit.NetworkId, resetFailures: false);
        _coreReconnectFailures[exit.NetworkId] = nextAttempt;
        var cts = new CancellationTokenSource();
        _coreReconnectCts[exit.NetworkId] = cts;

        int delaySec = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds));
        ShowNotification(
            Tr($"网络“{exit.DisplayName}”意外断开，{delaySec} 秒后自动重连（{nextAttempt}/{CoreAutoReconnectPolicy.MaxAttempts}）…",
                $"Network \"{exit.DisplayName}\" disconnected unexpectedly. Reconnecting in {delaySec}s ({nextAttempt}/{CoreAutoReconnectPolicy.MaxAttempts})…"),
            UiNotifySeverities.Warning);

        try
        {
            await Task.Delay(delay, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (_coreReconnectCts.TryGetValue(exit.NetworkId, out var current) && ReferenceEquals(current, cts))
            {
                _coreReconnectCts.Remove(exit.NetworkId);
            }
            cts.Dispose();
        }

        if (_isExitingForReal || _servicesDisposed || _togglingNetworkIds.Contains(exit.NetworkId)) return;
        profile = _config.Networks.FirstOrDefault(n => n.NetworkId == exit.NetworkId);
        if (profile is null || _etManager.IsNetworkRunning(exit.NetworkId)) return;

        try
        {
            await _etManager.StartNetworkAsync(profile, () => _config.Networks);
            ShowNotification(
                Tr($"网络“{profile.DisplayName}”已自动重连", $"Network \"{profile.DisplayName}\" reconnected"),
                UiNotifySeverities.Success);
        }
        catch (Exception ex)
        {
            if (ex is NetworkStartConflictException || nextAttempt >= CoreAutoReconnectPolicy.MaxAttempts)
            {
                _coreReconnectFailures.Remove(exit.NetworkId);
                var logs = exit.RecentLogs.Count > 0 ? Tr("\n\n最近的日志：\n", "\n\nRecent logs:\n") + string.Join("\n", exit.RecentLogs) : string.Empty;
                await ShowMessageAsync(Tr("网络自动重连失败", "Network auto-reconnect failed"),
                    Tr($"网络“{exit.DisplayName}”自动重连失败：{ex.Message}{logs}",
                        $"Automatic reconnection for network \"{exit.DisplayName}\" failed: {ex.Message}{logs}"));
            }
            else
            {
                // 启动阶段即失败（如网卡尚未释放）：继续走下一次退避重试
                _ = HandleUnexpectedCoreExitAsync(exit with { Uptime = TimeSpan.Zero });
            }
        }
    }

    /// <summary>真正退出：依次释放 viewport、插件、发现服务、网络、托盘与子进程托管，最后结束应用。</summary>
    internal async Task ShutdownAndExitAsync()
    {
        if (_isExitingForReal && _servicesDisposed)
        {
            return;
        }
        _isExitingForReal = true;
        await DisposeServicesAsync();
        Close();
        ExitApplication();
    }

    private async Task DisposeServicesAsync()
    {
        if (_servicesDisposed)
        {
            return;
        }
        _servicesDisposed = true;
        CancelAllCoreReconnects();

        try { CloseAllPluginWindows(); } catch { }
        try { _viewportController.Dispose(); } catch { }
        try { await _pluginManager.DisposeAsync(); } catch { }
        try { await _discovery.DisposeAsync(); } catch { }
        try { await _gateway.DisposeAsync(); } catch { }
        try { await _etManager.DisposeAsync(); } catch { }
        try { _trayIcon?.Dispose(); } catch { }
        try { _guard.Dispose(); } catch { }
        await PendingSidebarSave;
    }

    private void ExitApplication()
    {
        if (_desktopLifetime is not null)
        {
            _desktopLifetime.ShutdownRequested -= OnShutdownRequested;
            _desktopLifetime.Shutdown();
        }
    }

    #endregion

    #region Client Update

    private async Task CheckForClientUpdateAsync(bool manual)
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        RefreshUpdateUi();

        try
        {
            var res = await _updateService.CheckForUpdateAsync();
            _latestUpdate = res;
            if (manual) NotifyUpdateCheckResult(res);
        }
        catch (Exception ex)
        {
            if (manual) ShowNotification(Tr($"检查更新失败：{ex.Message}", $"Couldn't check for updates: {ex.Message}"), UiNotifySeverities.Error);
        }
        finally
        {
            _checkingUpdate = false;
            RefreshUpdateUi();
        }
    }

    private async Task ApplyClientUpdateAndRestartAsync()
    {
        if (_applyingUpdate || _latestUpdate is null || !_latestUpdate.HasUpdate) return;
        _applyingUpdate = true;
        SetUpdateLinkProgress(Tr("准备下载", "Preparing download"));

        var progress = new Progress<double>(pct =>
            Dispatcher.UIThread.Post(() => SetUpdateLinkProgress(Tr($"下载中 {(int)pct}%", $"Downloading {(int)pct}%"))));

        try
        {
            var staged = await _updateService.DownloadAndStageUpdateAsync(
                _latestUpdate,
                _config.GithubMirrorPrefix,
                progress);

            SetUpdateLinkProgress(Tr("正在重启", "Restarting"));
            _isExitingForReal = true;
            // 更新后重启：核心继续运行（新版主程序启动后接管），只结束插件与界面；新版主程序按原逻辑启动已启用的（更新后的）插件
            _etManager.KeepCoresRunningOnDispose();
            await DisposeServicesAsync();

            try { File.Delete(_updateFailureFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _updateService.LaunchUpdaterScript(staged, _baseDir, Environment.ProcessId, _updateFailureFile);
            Close();
            ExitApplication();
        }
        catch (Exception ex)
        {
            _applyingUpdate = false;
            SetUpdateLinkProgress(null);
            ShowNotification(Tr($"更新失败：{ex.Message}", $"Update failed: {ex.Message}"), UiNotifySeverities.Error);
        }
    }

    #endregion

    #region IHostUiBridge

    public void OnPluginMenusChanged() => Dispatcher.UIThread.Post(RebuildPluginMenus);

    public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_activeRoute == $"plugin:{pluginId}:{menuId}")
            {
                RenderPluginPage(pluginId, menuId);
            }
            UpdateDetachedSchema(pluginId, menuId, schema);
            UpdateGlobalSections(pluginId, menuId, schema);
        });
    }

    public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_activeRoute == $"plugin:{pluginId}:{menuId}" && _activePluginRenderer is not null)
            {
                _activePluginRenderer.ApplyValues(values);
            }
            ApplyDetachedValues(pluginId, menuId, values);
            ApplyGlobalValues(pluginId, menuId, values);
        });
    }

    public void OnPluginNavigateRequested(string pluginId, string menuId)
    {
        Dispatcher.UIThread.Post(() => NavigateTo($"plugin:{pluginId}:{menuId}"));
    }

    public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) =>
        Dispatcher.UIThread.InvokeAsync(() => _viewportController.GetOrCreateHost(pluginId, menuId)).GetTask();

    public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId, IReadOnlyList<string>? modes) =>
        Dispatcher.UIThread.InvokeAsync(() => _viewportController.GetOrCreateHost(pluginId, menuId, modes)).GetTask();

    public Task AttachViewportTextureAsync(string pluginId, UiAttachViewportTextureParams texture) =>
        _viewportController.AttachTextureAsync(pluginId, texture);

    public Task AttachViewportSurfaceAsync(string pluginId, string menuId, string path) =>
        Dispatcher.UIThread.InvokeAsync(() => _viewportController.AttachSurfaceAsync(pluginId, menuId, path));

    public void OnViewportFrame(string pluginId, string menuId, UiViewportFrameParams frame) =>
        _viewportController.OnFrame(pluginId, menuId, frame);

    public Task<bool> SetViewportPopoutAsync(string pluginId, string menuId, bool poppedOut, string? title) =>
        _viewportController.SetPopoutAsync(pluginId, menuId, poppedOut, title);

    public void OnViewportCursor(string pluginId, UiViewportCursorParams cursor) =>
        _viewportController.OnCursor(pluginId, cursor);

    public void OnPluginStopped(string pluginId)
    {
        // 立即同步清理旧实例资产（早于 StopPluginAsync 返回并启动新实例）
        PluginAssetStore.Shared.Remove(pluginId, null);
        // 插件停止 / 退出：关闭它的独立窗口（不再通知插件）；主程序退出时控制器已释放，调用为空操作
        Dispatcher.UIThread.Post(() =>
        {
            // 若在 UI 队列排队期间插件已热更新或重启拉起新实例，不清理新实例的视口、全局区、标签与独立窗口
            bool stillStopped = _pluginManager.GetRunningDuration(pluginId) is null;
            if (!stillStopped)
            {
                return;
            }
            _viewportController.OnPluginStopped(pluginId);
            DeclarativePluginRenderer.ClearPluginTabs(_viewportController, pluginId);
            RemoveGlobalSections(pluginId);
            ScreenLabelOverlay.Clear(pluginId);
            ClosePluginWindowsForPlugin(pluginId);
            // 正在看这个插件的页面且插件已退出：换成“插件已退出 · 重新启动”
            if (_activeRoute.StartsWith($"plugin:{pluginId}:", StringComparison.Ordinal) &&
                _activeRoute.Split(':', 3) is [_, _, var menuId])
            {
                RenderPluginPage(pluginId, menuId);
            }
        });
    }

    private static readonly string[] ShellFeatures = [HostFeatures.PickFiles, HostFeatures.PickFolder, HostFeatures.OpenPath, HostFeatures.Notify,
        HostFeatures.NotifyActions, HostFeatures.Assets, HostFeatures.ScreenLabels];

    /// <summary>顶栏的一行临时通知（测试检查用）。</summary>
    internal TopBarNotification Notification => TopNotification;

    /// <summary>
    /// 在顶栏显示一行临时通知（主程序自身的临时提示，例如“已保存”）：不改变布局，新通知替换旧通知。
    /// <paramref name="durationMs"/> 缺省为 4 秒（error 为 6 秒）。只能在界面线程调用。
    /// </summary>
    public void ShowNotification(string text, string severity = UiNotifySeverities.Info, int? durationMs = null) =>
        TopNotification.Show(null, null, text, severity, TimeSpan.FromMilliseconds(UiNotifyParams.ResolveDurationMs(severity, durationMs)));

    /// <summary>保存客户端配置；磁盘错误（已满、只读、被占用）时返回原因并写日志，不抛出。</summary>
    internal string? TrySaveConfig()
    {
        try
        {
            _configStore.Save(_config);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ClientLog.Write("保存配置失败：" + ex);
            return ex.Message;
        }
    }

    /// <summary>保存客户端配置；失败时在顶栏提示（不抛出）。返回是否保存成功。</summary>
    internal bool SaveConfig()
    {
        if (TrySaveConfig() is not { } error) return true;
        void Notify() => ShowNotification(Tr($"设置没能保存：{error}", $"Couldn't save settings: {error}"), UiNotifySeverities.Error);
        if (Dispatcher.UIThread.CheckAccess()) Notify();
        else Dispatcher.UIThread.Post(Notify);
        return false;
    }

    /// <summary>ui.notify：插件通知前缀插件名称，不论当前在哪个页面都显示（参数已由 PluginManager 校验）。</summary>
    public void ShowPluginNotification(string pluginId, string pluginName, string text, string severity, int durationMs) =>
        Dispatcher.UIThread.Post(() =>
        {
            pluginName = PluginDisplayName(pluginId, pluginName);
            // 页面已分离到独立窗口：通知显示在那个窗口的顶栏
            if (TryShowDetachedNotification(pluginId, pluginName, text, severity, durationMs)) return;
            TopNotification.Show("plugin:" + pluginId, pluginName, text, severity, TimeSpan.FromMilliseconds(durationMs));
        });

    /// <summary>带按钮的插件通知（<see cref="HostFeatures.NotifyActions"/>）：点击按钮后通知插件。</summary>
    public void ShowPluginNotification(string pluginId, string pluginName, string text, string severity, int durationMs,
        IReadOnlyList<UiNotifyAction> actions, Action<string> onAction) =>
        Dispatcher.UIThread.Post(() =>
        {
            pluginName = PluginDisplayName(pluginId, pluginName);
            var duration = TimeSpan.FromMilliseconds(durationMs);
            var target = _pluginWindows.Values.FirstOrDefault(w => w.PluginId == pluginId)?.Notification ?? TopNotification;
            target.Show("plugin:" + pluginId, pluginName, text, severity, duration, actions, onAction);
        });

    /// <summary>插件在当前界面语言下的名称（清单的 <c>name_en</c>）；找不到时用传入的名称。</summary>
    private string PluginDisplayName(string pluginId, string fallback) =>
        _pluginManager.GetInstalledPlugins().FirstOrDefault(p => p.Manifest.Id == pluginId)?.Manifest.DisplayName is { Length: > 0 } name
            ? name
            : fallback;

    /// <summary>ui.putAssets：保存插件的图片资源，引用它们的控件随之刷新。</summary>
    public void PutAssets(string pluginId, IReadOnlyList<(string Id, byte[] Data)> assets) =>
        PluginAssetStore.Shared.Put(pluginId, assets);

    public void RemoveAssets(string pluginId, IReadOnlyList<string>? ids) =>
        PluginAssetStore.Shared.Remove(pluginId, ids);

    /// <summary>ui.showScreenLabels：在本机显示器上显示插件的标签。</summary>
    public void ShowScreenLabels(string pluginId, IReadOnlyList<UiScreenLabel> labels, int durationMs) =>
        Dispatcher.UIThread.Post(() => ScreenLabelOverlay.Show(this, pluginId, labels, durationMs));

    /// <summary>同一时间只允许一个插件请求的文件选择框（只在界面线程读写）。</summary>
    private bool _pluginPickerOpen;

    public IReadOnlyList<string> HostFeatureList => ShellFeatures;

    public Task<string[]> PickFilesAsync(string pluginId, string menuId, string? title, bool allowMultiple) =>
        RunPluginPickerAsync(pluginId, menuId, owner => PlatformShell.PickFilesAsync(owner, title ?? Tr("选择文件", "Choose files"), allowMultiple));

    public Task<string?> PickFolderAsync(string pluginId, string menuId, string? title) =>
        RunPluginPickerAsync(pluginId, menuId, owner => PlatformShell.PickFolderAsync(owner, title ?? Tr("选择文件夹", "Choose a folder")));

    /// <summary>
    /// 插件请求的文件 / 文件夹选择框：只在该插件页面正在显示（主窗口或独立窗口）时打开（避免后台插件随意弹框），同一时间只开一个。
    /// </summary>
    private Task<T> RunPluginPickerAsync<T>(string pluginId, string menuId, Func<TopLevel, Task<T>> pick) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var route = $"plugin:{pluginId}:{menuId}";
            _pluginWindows.TryGetValue(route, out var detachedWindow);
            if (_activeRoute != route && detachedWindow is null)
            {
                throw new InvalidOperationException(Tr("请在插件页面上操作后再选择文件。", "Open the plugin page before choosing files."));
            }
            if (_pluginPickerOpen)
            {
                throw new InvalidOperationException(Tr("已有文件选择框打开。", "A file picker is already open."));
            }
            _pluginPickerOpen = true;
            try
            {
                TopLevel owner = detachedWindow ?? (TopLevel)this;
                return await pick(owner);
            }
            finally
            {
                _pluginPickerOpen = false;
            }
        });

    /// <summary>
    /// ui.openPath：与选择框相同，只在该插件页面正在显示（主窗口或独立窗口）时执行（用户刚在页面上点了“打开”）；
    /// 可执行文件、脚本等由 <see cref="PlatformShell.OpenPath"/> 改为在文件管理器中显示。
    /// </summary>
    public Task<bool> OpenPathAsync(string pluginId, string menuId, string path, bool reveal) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            var route = $"plugin:{pluginId}:{menuId}";
            if (_activeRoute != route && !_pluginWindows.ContainsKey(route))
            {
                throw new InvalidOperationException(Tr("请在插件页面上操作后再打开文件。", "Open the plugin page before opening files."));
            }
            return Task.Run(() => PlatformShell.OpenPath(path, reveal));
        });

    #endregion
}
