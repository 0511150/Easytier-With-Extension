using System.Collections.Concurrent;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare;

internal static partial class Program
{
    private const string MainMenuId = "main";
    private const int ThumbnailWidth = 288;
    private const int ThumbnailHeight = 162;

    private static ShareSettings Settings = new() { PlayoutBufferMigrated = true };
    private static JsonFileStore? _store;
    private static readonly SemaphoreSlim RendererInitLock = new(1, 1);
    private static readonly SemaphoreSlim ThumbnailRefreshLock = new(1, 1);
    private static readonly SemaphoreSlim CapabilityRefreshLock = new(1, 1);
    private static readonly object ViewportStateLock = new();
    private static EventViewportChangedParams? _lastViewportState;
    private static readonly ConcurrentDictionary<string, string?> ThumbnailCache = new(StringComparer.Ordinal);

    private static IScreenSharePlatform _platform = null!;
    private static ScreenShareCapabilities _caps = ScreenShareCapabilities.Full;
    private static PluginHost? _host;
    /// <summary>已连接宿主时的 JSON-RPC 连接（viewport 等 <see cref="PluginHost"/> 没有封装的请求直接用它）。</summary>
    private static JsonRpcPipeConnection? _ipc => _host is { IsConnected: true } host ? host.Ipc : null;
    private static ScreenShareServer? _server;
    private static ScreenShareClient? _client;
    private static IVideoViewer? _viewer;
    /// <summary>本次启动是否已记录过硬件解码检查（只记一次）。</summary>
    private static bool _hardwareDecodeLogged;
    /// <summary>旧宿主将实时设置和声音排除列表一起放在内容区。</summary>
    private static readonly HashSet<string> LegacyLiveShareSettingKeys = ["fps", "share_audio", AudioAppsKey, "allow_control"];

    private const string AudioAppsKey = "audio_apps";
    private static List<HostNetworkStatus> _networks = [];
    private static List<ServicePeerInfo> _servicePeers = [];
    private static List<CapturableWindowInfo> _capturableWindows = [];
    private static List<CapturableMonitorInfo> _capturableMonitors = [];
    private static bool _sharingEnabled;
    private static volatile bool _inViewerMode;
    private static string? _statusOverride;
    // 观看端：宿主 viewport 信息（含 features）、画面是否已弹出到独立窗口、对方名称、上次观看失败 / 断开的原因
    private static ViewerHostInfo? _viewerHost;
    private static string? _viewerUnavailableReason;
    private static readonly ViewerPopoutState Popout = new(() => _ipc is not null && _viewerHost?.SupportsPopout == true, SendPopoutRequestAsync);
    private static string _viewerTargetName = string.Empty;
    private static string? _viewerNotice;
    private static int _exitingViewer;
    /// <summary>临时反馈（连接宿主后创建）：主程序支持时为顶栏通知，否则为页面上的“观看提示” / 状态行。</summary>
    private static PluginNotifier? _notices;
    /// <summary>已弹出通知的格式提示序号（<see cref="ScreenShareClient.CodecNoticeSerial"/>）。</summary>
    private static int _notifiedCodecSerial;

    public static async Task Main(string[] args)
    {
#if WINDOWS
        // 诊断：ScreenShare.exe --app-audio-selftest [进程号]：激活该进程（缺省为本进程）的进程环回采集并列出声音会话
        if (args.Length >= 1 && args[0] == "--app-audio-selftest")
        {
            int pid = args.Length >= 2 && int.TryParse(args[1], out int p) ? p : Environment.ProcessId;
            using var source = new ScreenShare.Platform.Windows.ProcessLoopbackSource(pid, _ => { });
            string? error = ScreenShare.Platform.Windows.AppAudioNative.Supported ? source.Start() : "系统早于 Windows 10 2004";
            Console.WriteLine(error is null ? $"进程环回：可用（进程 {pid}）" : $"进程环回：失败：{error}");
            foreach (var app in new ScreenShare.Platform.Windows.WindowsAppAudioSupport().ListAudioApps())
                Console.WriteLine($"声音会话：{app.Name}（{app.DisplayName}）{(app.Playing ? " 正在播放" : string.Empty)}");
            return;
        }
#endif
        var launch = PluginLaunchArgs.Parse(args, "screen-share");
        _store = new JsonFileStore(launch.DataDirectory);
        ShareLog.Init(launch.DataDirectory);
        // 插件意外退出时宿主页面只能停在“已停止”：把原因写进日志
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ShareLog.Write($"插件异常退出：{e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) => { ShareLog.Write($"后台任务异常：{e.Exception.GetBaseException()}"); e.SetObserved(); };
        ShareLog.Write($"插件启动 {typeof(Program).Assembly.GetName().Version} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} 远程桌面={IsRemoteSession()}");
        try
        {
            await RunAsync(launch);
        }
        catch (Exception ex)
        {
            ShareLog.Write($"插件启动失败：{ex}");
            throw;
        }
    }

    private static async Task RunAsync(PluginLaunchArgs launch)
    {
        LoadSettings();

        // 平台能力探测（Linux / macOS 会运行 ffmpeg）与连接宿主并行
        _platform = ScreenSharePlatform.Current;
        var capsTask = Task.Run(ProbeCapabilities);

        // 远控键鼠、画面尺寸 / 可见性与弹出 / 收回通知按到达顺序处理：键鼠乱序会让对方按键卡住，状态乱序会让较早的状态覆盖较新的状态
        _host = new PluginHost(launch, CreateHostEvents(), ScreenShareHostEvents.Ordered);
        await _host.ConnectAsync();
        _notices = new PluginNotifier(_host, (_, _) => { });

        _caps = await capsTask;
        ApplyCapabilityConstraints();

        _networks = await _host.GetNetworksAsync();
        RefreshSourceListsMetadata();

        _server = new ScreenShareServer(Settings, _platform);
        // 主程序已开启 EasyTier 底层 UDP FEC 的网络，跳过应用层视频 FEC 与音频冗余，避免双重 FEC 嵌套
        _server.IsUnderlayFecEnabled = ip => HostNetworks.HasUdpFecForAddress(_networks, ip);
        // 节点列表里别人看到的缩略图：当前共享的窗口 / 屏幕
        _server.ThumbnailProvider = CaptureSharedThumbnailAsync;
        _server.StateChanged += () =>
        {
            _ = PushMetaUpdateAsync();
            _ = RefreshShareStatusUiAsync();
        };
        _server.CaptureTargetClosed += () => _ = HandleCaptureTargetClosedAsync();
        _server.CaptureUnavailable += message => _ = HandleCaptureUnavailableAsync(message);

        await _host.SetSchemaAsync(MainMenuId, BuildSettingsPeersSchema());

        // 统一只经宿主端口网关（TCP/UDP 65000）通信，不再通告或监听旧端口 39600
        if (_host.SupportsGateway) await _server.StartGatewayAsync(_host);
        await _host.RegisterDiscoveryAsync(0, BuildMetaElement());

        // 读取对端失败不能让插件退出：先显示空列表，之后的发现通知会刷新
        try
        {
            _servicePeers = await _host.GetServicePeersAsync();
        }
        catch (Exception ex)
        {
            ShareLog.Write($"读取对端列表失败：{ex.Message}");
        }
        await RefreshPeersTableAsync();

        // 缩略图在后台拍摄，启动不必等待
        _ = RefreshThumbnailsAndPushUiAsync(forceRefresh: false);

        await _host.Exited;

        if (_client is not null) await _client.DisposeAsync();
        if (_server is not null) await _server.DisposeAsync();
        _viewer?.Dispose();
        await _host.DisposeAsync();
    }

    private static PluginHostEvents CreateHostEvents() => new()
    {
        NetworksChanged = async ev =>
        {
            _networks = ev.Networks;
            if (_sharingEnabled && _server is not null)
            {
                StartServerOnAllNetworks();
            }
            await RefreshShareStatusUiAsync();
        },
        DiscoveryUpdated = async ev =>
        {
            _servicePeers = ev.ServicePeers;
            await RefreshPeersTableAsync();
        },
        ViewportChanged = ev =>
        {
            // 按序处理（见 ScreenShareHostEvents.Ordered）：这里不等待请求响应，渲染器还没建好时在后台创建后再按最新尺寸调整
            if (ev.MenuId == MainMenuId)
            {
                ApplyViewportState(ev);
                if (_inViewerMode && ev.Visible && _viewer is null)
                {
                    _ = InitializeRendererForViewportAsync(ev.Width, ev.Height);
                }
            }
            return Task.CompletedTask;
        },
        ViewportInput = ev =>
        {
            // shared_memory 模式：宿主转发 viewport 上的键鼠（远控时转成 mouse / key 消息，未远控时双击切换独立窗口）。
            // 按到达顺序逐条处理（见 ScreenShareHostEvents.Ordered），转成的远控消息按同样的顺序发给对方
            if (ev.MenuId == MainMenuId && _inViewerMode && _viewer is IViewportInputSink sink)
            {
                sink.HandleViewportInput(ev);
            }
            return Task.CompletedTask;
        },
        ViewportPopoutChanged = ev =>
        {
            // 以宿主通知为准（插件请求、用户关闭独立窗口、点“收回到页面”都会发）；按序处理，不在这里等待其他请求的响应
            if (ev.MenuId == MainMenuId)
            {
                if (Popout.OnHostChanged(ev.PoppedOut, _inViewerMode))
                {
                    // 已经退出观看后才弹出（弹出请求在途中时退出了观看）：收回，不留下没有画面的独立窗口
                    _ = Popout.RetractAsync();
                }
                _ = RefreshViewerToolbarAsync();
            }
            return Task.CompletedTask;
        },
        UiAction = HandleUiActionAsync,
        PageOpened = ev =>
        {
            // 每次进入页面都重新探测平台能力（用户可能刚装好 ffmpeg / 授权），并重新列出可共享的窗口与显示器、重拍缩略图
            if (ev.MenuId == MainMenuId)
            {
                _ = OnPageOpenedAsync();
            }
            return Task.CompletedTask;
        }
    };

    /// <summary>最近一次进入本页面的时间：之后 3 分钟内每 10 秒更新一次节点缩略图。</summary>
    private static DateTime _pageOpenedAt = DateTime.MinValue;

    private static int _thumbnailLoopStarted;

    private static void StartRemoteThumbnailLoop()
    {
        if (Interlocked.Exchange(ref _thumbnailLoopStarted, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync())
            {
                if (_inViewerMode || DateTime.UtcNow - _pageOpenedAt > TimeSpan.FromMinutes(3)) continue;
                KickRemoteThumbnails();
            }
        });
    }

    /// <summary>共享屏幕、共享声音、平台能按程序采集时，列出“不录制的程序”。</summary>
    private static bool ShowAudioApps =>
        _platform.AppAudio is not null && Settings.CaptureSource == "fullscreen" && EffectiveShareAudio && _host?.HasUiFeature(UiFeatures.ItemList) == true;

    /// <summary>正在使用声音的程序与已设为不录制的程序（不录制的排在前面）。</summary>
    private static List<Dictionary<string, object?>> BuildAudioAppRows()
    {
        var excluded = Settings.ExcludedAudioApps.Select(AppAudioNames.Normalize).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        var apps = _platform.AppAudio?.ListAudioApps() ?? [];
        var rows = new List<Dictionary<string, object?>>();
        foreach (var name in excluded.Order(StringComparer.Ordinal))
        {
            var app = apps.FirstOrDefault(a => a.Name == name);
            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = name,
                ["title"] = app?.DisplayName ?? name,
                ["subtitle"] = app is null ? Tr("不录制 · 未运行", "Not recorded · Not running")
                    : app.Playing ? Tr("不录制 · 正在播放", "Not recorded · Playing") : Tr("不录制", "Not recorded"),
                ["dot"] = "error",
                ["ra"] = "out"
            });
        }
        foreach (var app in apps.Where(a => !excluded.Contains(a.Name)))
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = app.Name,
                ["title"] = app.DisplayName,
                ["subtitle"] = app.Playing ? Tr("正在播放", "Playing") : null,
                ["dot"] = app.Playing ? "success" : "muted",
                ["ra"] = "in"
            });
        }
        return rows;
    }

    private static string _lastAudioAppRows = string.Empty;
    private static int _audioAppLoopStarted;

    /// <summary>刷新“不录制的程序”列表（内容变了才推送）。</summary>
    private static async Task PushAudioAppsAsync(bool force = false)
    {
        if (_ipc is null || _inViewerMode || !ShowAudioApps || !(_sharePanelOpen || (_sharingEnabled && !UseShareTitleBar) || !ModernLayout)) return;
        var rows = JsonSerializer.SerializeToElement(BuildAudioAppRows());
        string json = rows.GetRawText();
        if (!force && json == _lastAudioAppRows) return;
        _lastAudioAppRows = json;
        await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = MainMenuId,
            Values = new Dictionary<string, JsonElement> { [AudioAppsKey] = rows }
        });
    }

    /// <summary>页面打开后每 3 秒刷新一次“不录制的程序”（程序开始 / 停止播放声音时更新）。</summary>
    private static void StartAudioAppLoop()
    {
        if (_platform.AppAudio is null || Interlocked.Exchange(ref _audioAppLoopStarted, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            while (await timer.WaitForNextTickAsync())
            {
                if (DateTime.UtcNow - _pageOpenedAt > TimeSpan.FromMinutes(10)) continue;
                try { await PushAudioAppsAsync(); } catch { }
            }
        });
    }

    private static async Task OnPageOpenedAsync()
    {
        _pageOpenedAt = DateTime.UtcNow;
        StartRemoteThumbnailLoop();
        StartAudioAppLoop();
        // 每次从侧栏切到本页面都刷新：先列出最新的窗口 / 显示器与共享节点，再探测能力、重拍缩略图
        var thumbnails = RefreshThumbnailsAndPushUiAsync(forceRefresh: true);
        try
        {
            await RefreshPeersTableAsync();
        }
        catch
        {
        }
        try
        {
            await RefreshCapabilitiesAsync();
        }
        catch
        {
        }
        ShowPlatformNotices();
        await thumbnails;
    }

    /// <summary>已弹过通知的平台提示（标题 + 内容），本次运行不再重复。</summary>
    private static readonly HashSet<string> ShownPlatformNotices = new(StringComparer.Ordinal);

    /// <summary>
    /// 平台提示（软件编解码、缺少 ffmpeg、Wayland、未授权等）：进入页面时把本次运行还没提示过的合并为一条顶栏通知（悬停看全文），
    /// 不在页面上放永久的提示分组。旧主程序（不支持通知）仍显示在页面顶部。
    /// </summary>
    private static void ShowPlatformNotices()
    {
        if (_notices?.Enabled != true) return;
        List<PlatformNotice> fresh;
        lock (ShownPlatformNotices)
        {
            fresh = _caps.Notices.Where(n => ShownPlatformNotices.Add(n.Title + "\n" + n.Message)).ToList();
        }
        if (fresh.Count == 0) return;
        string text = ScreenShareNotices.PlatformSummary(fresh);
        string severity = fresh.Any(n => n.Severity == NoticeSeverity.Warning) ? UiNotifySeverities.Warning : UiNotifySeverities.Info;
        _notices.Show(text, severity);
    }

    private static async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        if (ev.MenuId != MainMenuId) return;

        if (!_inViewerMode)
        {
            switch (ev.Key)
            {
                case "btn_share_panel":
                    _sharePanelOpen = !_sharePanelOpen;
                    await RebuildMainSchemaAsync();
                    if (_sharePanelOpen) _ = RefreshThumbnailsAndPushUiAsync(forceRefresh: true);
                    break;
                case "share_panel" when ev.Action == UiOverlay.DismissAction:
                    if (!_sharePanelOpen) break;
                    _sharePanelOpen = false;
                    await RebuildMainSchemaAsync();
                    break;
                case "peers_table" or "peers_grid" when (ev.Action == "watch" || ev.Action == "control_watch") && !string.IsNullOrWhiteSpace(ev.RowId):
                {
                    if (!_caps.CanView) break;
                    var target = _servicePeers.FirstOrDefault(p => $"{p.NetworkId}|{p.Ipv4}" == ev.RowId);
                    if (target is not null && _ipc is not null)
                    {
                        await StartWatchingAsync(target, ev.Action == "control_watch");
                    }
                    break;
                }
                case "source_picker":
                    await HandleSourcePickerActionAsync(ev);
                    break;
                // 通用选源（主程序 2.1.0 起）：页签、格子选中与刷新转成原 source_picker 的操作
                case "share_panel" when ev.Action == "tab":
                    await HandleSourcePickerActionAsync(new EventUiActionParams { MenuId = ev.MenuId, Key = "source_picker", Action = "tab", Value = ev.Value });
                    break;
                case SourceWindowTilesKey or SourceScreenTilesKey when ev.Action == "select" && !string.IsNullOrWhiteSpace(ev.RowId):
                    await HandleSourcePickerActionAsync(new EventUiActionParams { MenuId = ev.MenuId, Key = "source_picker", Action = "select", Value = JsonSerializer.SerializeToElement(ev.RowId) });
                    break;
                case SourceRefreshKey:
                    await HandleSourcePickerActionAsync(new EventUiActionParams { MenuId = ev.MenuId, Key = "source_picker", Action = "refresh" });
                    break;
                case "resolution":
                    Settings.Resolution = ResolutionPresets.Normalize(ev.Value?.GetString());
                    SaveSettings();
                    if (_sharingEnabled && Settings.CaptureSource == "fullscreen") StartServerOnAllNetworks();
                    await RefreshShareStatusUiAsync();
                    await PushMetaUpdateAsync();
                    break;
                case "fps":
                    if (ev.Value?.TryGetInt32(out int fps) == true)
                    {
                        Settings.Fps = ShareSettings.NormalizeFps(fps);
                    }
                    SaveSettings();
                    if (_sharingEnabled) StartServerOnAllNetworks();
                    await RefreshShareStatusUiAsync();
                    await PushMetaUpdateAsync();
                    break;
                case "share_audio":
                    if (!_caps.CanShareAudio) break;
                    Settings.ShareAudio = ev.Value?.ValueKind == JsonValueKind.True;
                    SaveSettings();
                    // 共享中切换声音只启停采集，不重开共享（观众不断开）
                    _server?.UpdateAudio();
                    if (_platform.AppAudio is not null) await RebuildMainSchemaAsync(); // 显示 / 隐藏“不录制的程序”
                    await PushMetaUpdateAsync();
                    break;
                case AudioAppsKey when ev.Action is "exclude" or "include" && !string.IsNullOrWhiteSpace(ev.RowId):
                {
                    string name = AppAudioNames.Normalize(ev.RowId);
                    Settings.ExcludedAudioApps.RemoveAll(n => AppAudioNames.Normalize(n) == name);
                    if (ev.Action == "exclude") Settings.ExcludedAudioApps.Add(name);
                    SaveSettings();
                    // 共享中立即生效：换一个采集器，观众不断开
                    _server?.UpdateAudio();
                    await PushAudioAppsAsync(force: true);
                    break;
                }
                case "allow_control":
                    if (!_caps.CanBeControlled) break;
                    Settings.AllowRemoteControl = ev.Value?.ValueKind == JsonValueKind.True;
                    SaveSettings();
                    if (_server is not null)
                    {
                        await _server.UpdateControlPolicyAsync();
                    }
                    await PushMetaUpdateAsync();
                    break;
                case "btn_toggle_share":
                    await ToggleSharingAsync();
                    if (ModernLayout)
                    {
                        // 开始 / 停止共享后都收起浮层，回到节点列表；页面随共享状态显示或去掉“共享设置”
                        _sharePanelOpen = false;
                        await RebuildMainSchemaAsync();
                    }
                    break;
                case "btn_install_deps":
                    await InstallDependenciesAsync();
                    break;
            }
        }
        else
        {
            switch (ev.Key)
            {
                case "btn_mute" when _client is not null:
                    // 顶栏图标开关的值为“声音开启”；旧工具栏为按钮（点击切换）
                    if (ev.Value is { ValueKind: JsonValueKind.True or JsonValueKind.False } soundOn)
                    {
                        if (_client.IsMuted == soundOn.GetBoolean()) await _client.ToggleMuteAsync();
                        SaveViewerMuted();
                        await RefreshViewerToolbarAsync();
                        break;
                    }
                    await _client.ToggleMuteAsync();
                    SaveViewerMuted();
                    break;
                case "btn_control" when _client is not null:
                    bool wantControl = ev.Value is { ValueKind: JsonValueKind.True or JsonValueKind.False } c ? c.GetBoolean() : !_client.IsControlling;
                    // 始终可点：对方没开放被控时只提示（图标开关恢复为关闭）
                    if (wantControl && !_client.RemoteAllowsControl && !_client.IsControlling)
                    {
                        _notices?.Show(Tr("对方未开启被控", "The other device doesn't allow remote control"), UiNotifySeverities.Warning);
                        await RefreshViewerToolbarAsync();
                        break;
                    }
                    if (wantControl != _client.IsControlling) await _client.ToggleControlAsync(wantControl);
                    if (wantControl && UseViewerTitleBar) _notices?.Show(Tr("已开启远控，按 Ctrl+Alt+Esc 释放", "Remote control on. Press Ctrl+Alt+Esc to release"));
                    await RefreshViewerToolbarAsync();
                    break;
                case "btn_bitrate_auto" when _client is not null:
                {
                    int nextMbps = _client.BitrateMbps == VideoBitrates.Auto
                        ? ScreenShareUi.BitrateInputValue(_client.BitrateMbps, _client.EffectiveBitrateMbps)
                        : VideoBitrates.Auto;
                    await ApplyViewerBitrateAsync(nextMbps);
                    break;
                }
                case "bitrate" when _client is not null:
                    // 输入框（1~99，禁止 0；回车或失去焦点时锁定为所输码率）或旧宿主的下拉。不乐观改值：等共享端广播 bitrate_state 后工具栏才更新
                    if (TryGetBitrate(ev.Value, out int mbps, allowAuto: BitrateIsSelect)) await ApplyViewerBitrateAsync(mbps);
                    break;
                case "buffer":
                    // 观看端本地设置，不发给共享端；下次观看沿用
                    if (TryGetInt(ev.Value, out int seconds) && PlayoutBufferSeconds.IsValid(seconds))
                    {
                        Settings.PlayoutBufferSeconds = seconds;
                        SaveSettings();
                        if (_client is not null) _client.BufferSeconds = seconds;
                    }
                    await RefreshViewerToolbarAsync();
                    break;
                case "btn_disconnect":
                    await ExitViewerModeAsync();
                    break;
            }
        }
    }

    /// <summary>码率输入框 / 下拉回传的值：输入框禁止 0（截到 1~99），旧宿主下拉允许 0（自动）。</summary>
    internal static bool TryGetBitrate(JsonElement? value, out int mbps, bool allowAuto = false)
    {
        mbps = VideoBitrates.Default;
        double raw;
        switch (value)
        {
            case { ValueKind: JsonValueKind.Number } n when n.TryGetDouble(out raw):
                break;
            case { ValueKind: JsonValueKind.String } s when double.TryParse(s.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out raw):
                break;
            default:
                return false;
        }
        if (!double.IsFinite(raw)) return false;
        if (!allowAuto && Math.Round(raw) <= 0) return false;
        mbps = allowAuto ? VideoBitrates.NormalizeSelection(raw) : VideoBitrates.NormalizeInput(raw);
        return true;
    }

    /// <summary>观看端选的码率（0 为自动）：保存下来（下次连上后沿用）并请共享端改用。</summary>
    private static async Task ApplyViewerBitrateAsync(int mbps)
    {
        if (_client is null || !VideoBitrates.IsValidSelection(mbps)) return;
        Settings.ViewerBitrate = mbps;
        Settings.ViewerBitrateMbps = VideoBitrates.CapOf(mbps);
        SaveSettings();
        await _client.SetBitrateAsync(mbps);
    }

    /// <summary>旧宿主的码率下拉按这个码率生成选项（其他观众输入的值要列在选项里才能显示）。</summary>
    private static int _viewerSchemaBitrate = VideoBitrates.Default;

    /// <summary>宿主顶栏支持输入框（主程序 3.0.8 起）。</summary>
    private static bool TitleNumberSupported => _host?.HasUiFeature(UiFeatures.TitleNumber) == true;

    /// <summary>码率控件用的是旧宿主的下拉。</summary>
    private static bool BitrateIsSelect => !TitleNumberSupported;

    /// <summary>重新生成观看页（下拉选项变了、打开 / 关闭自定义码率浮层）。画面槽位由主程序复用，不会中断画面。</summary>
    private static async Task RebuildViewerSchemaAsync()
    {
        if (_ipc is null || !_inViewerMode) return;
        await _host!.SetSchemaAsync(MainMenuId, BuildViewerSchema());
        await RefreshViewerToolbarAsync();
    }

    private static bool TryGetInt(JsonElement? value, out int result)
    {
        result = 0;
        if (value is not { } v) return false;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt32(out result),
            JsonValueKind.String => int.TryParse(v.GetString(), out result),
            _ => false
        };
    }

    /// <summary>
    /// 开始观看：确认宿主提供了可嵌入的画面、本机能解码 H.265 / H.264 后切到观看页并连接；任何一步失败都留在列表页并在顶部说明原因。
    /// </summary>
    private static async Task StartWatchingAsync(ServicePeerInfo target, bool autoRequestControl)
    {
        if (_ipc is null) return;
        _viewerNotice = null;
        await EnsureRendererInitializedAsync(800, 600, true);
        if (_client is null || _viewer is null)
        {
            // 宿主没有提供可嵌入的 viewport（或本平台无法观看）
            SetViewerNotice(_viewerUnavailableReason ?? _caps.ViewHint ?? Tr("无法打开观看画面，请稍后重试。", "Can't open the viewer. Try again later."));
            await RebuildMainSchemaAsync();
            return;
        }

        // H.265 首选、H.264 备用（H.264 可软件解码）：两者都不能解码时不连接
        var viewer = _viewer;
        var decodable = await Task.Run(() => ScreenShareClient.ProbeDecodable(viewer));
        if (!_hardwareDecodeLogged)
        {
            // 每次启动记录一次：启动时的能力检查与观看窗口自己的硬件解码检查（两者结果不同时据此定位）
            _hardwareDecodeLogged = true;
            ShareLog.Write($"启动时检查：可解码 [{string.Join(",", _caps.DecodeCodecs.Select(VideoCodecs.WireName))}]" +
                           $"（软件 [{string.Join(",", _caps.SoftwareDecodeCodecs.Select(VideoCodecs.WireName))}]）{(_caps.ViewHint is { Length: > 0 } hint ? "：" + hint : "")}");
            string? detail = await Task.Run(() => { try { return viewer.DescribeHardwareDecoding(); } catch (Exception ex) { return ex.Message; } });
            if (detail is not null) ShareLog.Write($"观看窗口硬件解码检查：{detail}");
        }
        if (decodable.Count == 0)
        {
            SetViewerNotice(ScreenShareProtocol.NoDecoderMessage);
            await RebuildMainSchemaAsync();
            return;
        }

        // 上次观看留下的独立窗口（如收回请求失败）先收回，弹出状态以宿主为准而不是直接假定为未弹出
        await Popout.RetractAsync();
        _viewerSession = Guid.NewGuid().ToString("N");
        _inViewerMode = true;
        _viewerTargetName = string.IsNullOrWhiteSpace(target.Hostname) ? target.Ipv4 : target.Hostname;
        await _host!.SetSchemaAsync(MainMenuId, BuildViewerSchema());

        _viewerTarget = target;
        _viewerDecodable = decodable;
        var localIp = _networks.FirstOrDefault(n => n.NetworkId == target.NetworkId)?.Ipv4;
        try
        {
            int port = PortGatewayClient.UsesGateway(target) ? target.GatewayPort : PortGatewayProtocol.Port;
            _client.StartMuted = Settings.ViewerMuted;
            _client.PreferredBitrateMbps = Settings.PreferredViewerBitrate;
            _client.UnderlayFecEnabled = HostNetworks.HasUdpFec(_networks, target.NetworkId);
            await _client.ConnectAsync(
                target.Ipv4,
                port,
                localIp,
                string.IsNullOrWhiteSpace(target.Hostname) ? target.Ipv4 : target.Hostname,
                autoRequestControl,
                decodable,
                viaGateway: true);
        }
        catch (ScreenShareConnectException ex)
        {
            SetViewerNotice(ex.Message);
            await ExitViewerModeAsync();
        }
        catch
        {
            SetViewerNotice(ScreenShareProtocol.ConnectFailedMessage);
            await ExitViewerModeAsync();
        }
    }

    /// <summary>
    /// 观看连接失败 / 断开的原因（一次性）：主程序支持 <c>ui.notify</c> 时弹出顶栏通知（精简为一行），页面不再插入“观看提示”；
    /// 否则降级为列表页顶部的“观看提示”（再次观看时清除）。页面上不保留永久提示。
    /// </summary>
    private static void SetViewerNotice(string message, string? legacyText = null)
    {
        if (_notices?.Enabled == true)
        {
            _viewerNotice = null;
            _notices.Show(ScreenShareNotices.Brief(message), UiNotifySeverities.Warning);
            return;
        }
        _viewerNotice = legacyText ?? ScreenShareProtocol.Localize(message);
    }

    /// <summary>
    /// 共享端的一次性提示（如“请先选择窗口”“共享窗口已关闭”）：支持通知时弹出通知、状态行保持正常状态；否则写入状态行（下次操作时清除）。
    /// </summary>
    private static void SetShareNotice(string text, string severity)
    {
        if (_notices?.Enabled == true)
        {
            _statusOverride = null;
            _notices.Show(text, severity);
            return;
        }
        _statusOverride = text;
    }

    /// <summary>发送 ui.setViewportPopout，返回宿主处理后的弹出状态（<see cref="Popout"/> 使用）。</summary>
    private static async Task<bool?> SendPopoutRequestAsync(bool poppedOut, string? title)
    {
        var ipc = _ipc ?? throw new InvalidOperationException(Tr("尚未连接主程序。", "Not connected to the main app yet."));
        var result = await ipc.SendRequestAsync<UiSetViewportPopoutResult>(IpcMethods.UiSetViewportPopout, new UiSetViewportPopoutParams
        {
            MenuId = MainMenuId,
            PoppedOut = poppedOut,
            Title = title
        });
        return result?.PoppedOut;
    }

    private static async Task HandleSourcePickerActionAsync(EventUiActionParams ev)
    {
        switch (ev.Action)
        {
            case "tab":
            {
                string nextTab = ev.Value?.GetString() == "fullscreen" ? "fullscreen" : "window";
                if (Settings.CaptureSource == nextTab) return;
                if (!IsTabAvailable(nextTab)) return;

                Settings.CaptureSource = nextTab;
                _statusOverride = null;
                RefreshSourceListsMetadata();
                SaveSettings();

                if (_sharingEnabled)
                {
                    if (Settings.CaptureSource == "window" && !_platform.Sources.IsValidWindow(Settings.TargetWindowId))
                    {
                        _sharingEnabled = false;
                        _server?.Stop();
                        Settings.Fps = ShareSettings.DefaultFps;
                    }
                    else
                    {
                        StartServerOnAllNetworks();
                    }
                }

                await RebuildMainSchemaAsync();
                await PushMetaUpdateAsync();
                _ = RefreshThumbnailsAndPushUiAsync(forceRefresh: false);
                break;
            }
            case "select":
            {
                string? cardId = ev.Value?.GetString();
                if (string.IsNullOrWhiteSpace(cardId)) return;

                _statusOverride = null;
                bool rebuildForResolution = false;
                if (cardId.StartsWith("win:", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(cardId[4..], out long windowId) &&
                    windowId > 0)
                {
                    Settings.CaptureSource = "window";
                    Settings.TargetWindowId = windowId;
                    var matched = _capturableWindows.FirstOrDefault(w => w.Id == windowId);
                    if (matched is not null) Settings.LastWindowTitle = matched.Title;
                }
                else if (cardId.StartsWith("mon:", StringComparison.OrdinalIgnoreCase) &&
                         long.TryParse(cardId[4..], out long monitorId) &&
                         monitorId > 0)
                {
                    var before = ResolutionPresets.For(SelectedMonitorSize().W, SelectedMonitorSize().H);
                    Settings.CaptureSource = "fullscreen";
                    Settings.TargetMonitorId = monitorId;
                    var matched = _capturableMonitors.FirstOrDefault(m => m.Id == monitorId);
                    if (matched is not null) Settings.TargetMonitorDevice = matched.DeviceName;
                    var (mw, mh) = SelectedMonitorSize();
                    Settings.Resolution = ResolutionPresets.FitTo(Settings.Resolution, mw, mh);
                    // 换到比例 / 尺寸不同的屏幕：分辨率选项随之变化，重建页面
                    rebuildForResolution = !before.SequenceEqual(ResolutionPresets.For(mw, mh));
                }

                SaveSettings();
                if (rebuildForResolution) await RebuildMainSchemaAsync();
                if (_sharingEnabled)
                {
                    StartServerOnAllNetworks();
                }
                await RefreshShareStatusUiAsync();
                await PushMetaUpdateAsync();
                break;
            }
            case "refresh":
                _statusOverride = null;
                await RefreshThumbnailsAndPushUiAsync(forceRefresh: true);
                break;
        }
    }

    private static async Task ToggleSharingAsync()
    {
        _statusOverride = null;
        if (!_sharingEnabled)
        {
            if (!IsTabAvailable(Settings.CaptureSource))
            {
                _statusOverride = (Settings.CaptureSource == "window" ? _caps.WindowShareHint : _caps.ScreenShareHint)
                                  ?? Tr("当前系统暂不支持屏幕共享", "Screen Share isn't supported on this system yet");
                await RefreshShareStatusUiAsync();
                return;
            }

            if (Settings.CaptureSource == "window")
            {
                RefreshSourceListsMetadata();
                if (!_platform.Sources.IsValidWindow(Settings.TargetWindowId))
                {
                    _sharingEnabled = false;
                    SetShareNotice(ScreenShareNotices.SelectWindowFirst, UiNotifySeverities.Warning);
                    await RefreshShareStatusUiAsync();
                    _ = RefreshThumbnailsAndPushUiAsync(forceRefresh: true);
                    return;
                }
            }

            _sharingEnabled = true;
            StartServerOnAllNetworks();
        }
        else
        {
            _sharingEnabled = false;
            _server?.Stop();
            Settings.AllowRemoteControl = false; // 下次共享默认不允许远控
            Settings.Fps = ShareSettings.DefaultFps; // 下次共享默认 30fps
        }

        // 开始共享时列表第一格出现本机预览（立即去拍），停止时去掉
        _selfThumbnail = null;
        _selfThumbnailFetched = false;
        await RefreshShareStatusUiAsync();
        await PushMetaUpdateAsync();
        await RefreshPeersTableAsync();
    }

    private static async Task ExitViewerModeAsync()
    {
        if (!_inViewerMode || Interlocked.Exchange(ref _exitingViewer, 1) == 1) return;
        try
        {
            // 退出观看前先把独立窗口里的画面收回到页面。不看本地状态：弹出请求可能还在途中（通知未到），
            // 宿主对收回请求幂等（没弹出时直接返回、不发通知），所以总是发一次；收回期间宿主才处理完在途的弹出请求时再收回一次
            await Popout.ExitAsync(() => _inViewerMode = false);

            if (_client is not null)
            {
                await _client.DisconnectAsync();
            }
            _viewer?.Resize(1, 1, false);

            if (_ipc is not null)
            {
                await _host!.SetSchemaAsync(MainMenuId, BuildSettingsPeersSchema());
                await RefreshPeersTableAsync();
                _ = RefreshThumbnailsAndPushUiAsync(forceRefresh: false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _exitingViewer, 0);
        }
    }

    /// <summary>对方关闭连接或解码失败：回到列表页，顶部说明原因。</summary>
    /// <summary>正在观看的共享端与本机能解码的格式（断线重连用）。</summary>
    private static ServicePeerInfo? _viewerTarget;
    private static IReadOnlyList<VideoCodec>? _viewerDecodable;

    /// <summary>连接意外中断后自动重连的等待时间（共约 15 秒）；对方明确停止共享或拒绝时不重连。</summary>
    internal static readonly int[] ReconnectDelaysMs = [1000, 2000, 3000, 4000, 5000];

    private static async Task OnClientDisconnectedAsync(string reason)
    {
        if (!_inViewerMode) return;
        // 弱网下连接可能被重置（不是对方停止共享）：留在观看页自动重连，画面停在最后一帧
        if (reason == ScreenShareProtocol.RemoteClosedMessage && _viewerTarget is { } target && _viewerDecodable is { } decodable &&
            await TryReconnectAsync(target, decodable))
        {
            return;
        }
        if (!_inViewerMode) return;
        SetViewerNotice(reason, $"{DateTime.Now:HH:mm} {reason}");
        await ExitViewerModeAsync();
    }

    /// <summary>按 <see cref="ReconnectDelaysMs"/> 重连；连上或用户已离开时返回 true。</summary>
    private static async Task<bool> TryReconnectAsync(ServicePeerInfo target, IReadOnlyList<VideoCodec> decodable)
    {
        ShareLog.Write($"观看连接中断，自动重连 {target.Ipv4}");
        _notices?.Show(Tr("连接中断，正在重连…", "Connection lost, reconnecting…"), UiNotifySeverities.Warning);
        for (int i = 0; i < ReconnectDelaysMs.Length; i++)
        {
            await Task.Delay(ReconnectDelaysMs[i]);
            if (!_inViewerMode || _client is null) return true;
            var localIp = _networks.FirstOrDefault(n => n.NetworkId == target.NetworkId)?.Ipv4;
            try
            {
                int port = PortGatewayClient.UsesGateway(target) ? target.GatewayPort : PortGatewayProtocol.Port;
                _client.StartMuted = _client.IsMuted || Settings.ViewerMuted;
                _client.PreferredBitrateMbps = Settings.PreferredViewerBitrate;
                _client.UnderlayFecEnabled = HostNetworks.HasUdpFec(_networks, target.NetworkId);
                await _client.ConnectAsync(
                    target.Ipv4,
                    port,
                    localIp,
                    string.IsNullOrWhiteSpace(target.Hostname) ? target.Ipv4 : target.Hostname,
                    autoRequestControl: false,
                    decodable,
                    viaGateway: true);
                ShareLog.Write($"第 {i + 1} 次重连成功");
                _notices?.Show(Tr("已重新连接", "Reconnected"), UiNotifySeverities.Success);
                return true;
            }
            catch (ScreenShareConnectException ex) when (ex.Message != ScreenShareProtocol.ConnectFailedMessage)
            {
                // 对方拒绝（版本过旧、人数已满等）：不再重试
                ShareLog.Write($"重连被拒绝：{ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                ShareLog.Write($"第 {i + 1} 次重连失败：{ex.Message}");
            }
        }
        return false;
    }

    /// <summary>
    /// 记下宿主最近一次给出的画面尺寸 / 可见性并交给渲染器（<paramref name="ev"/> 为 null 时只重新应用最近一次的）。
    /// 在锁内读取“最近一次”再应用：后台创建渲染器后的补应用不会用旧尺寸覆盖期间按序到达的新尺寸。
    /// </summary>
    private static void ApplyViewportState(EventViewportChangedParams? ev = null)
    {
        lock (ViewportStateLock)
        {
            if (ev is not null) _lastViewportState = ev;
            if (_lastViewportState is not { } latest) return;
            _viewer?.Resize(latest.Width, latest.Height, _inViewerMode && latest.Visible);
        }
    }

    private static async Task InitializeRendererForViewportAsync(int width, int height)
    {
        await EnsureRendererInitializedAsync(width, height, true);
        ApplyViewportState();
    }

    private static async Task EnsureRendererInitializedAsync(int width, int height, bool visible)
    {
        if (_viewer is not null || _ipc is null) return;
        await RendererInitLock.WaitAsync();
        try
        {
            if (_viewer is not null) return;
            // Windows：优先 shared_texture（画面写入共享纹理、宿主显示，2.2.0 起），否则 hwnd（D3D11 子窗口嵌入）；
            // Linux / macOS 宿主为 shared_memory 模式（共享内存帧 + 宿主绘制）
            string[]? modes = OperatingSystem.IsWindows() ? [ViewportModes.SharedTexture, ViewportModes.Hwnd] : null;
            var vpHost = await _ipc.SendRequestAsync<UiGetViewportHostResult>(
                IpcMethods.UiGetViewportHost,
                new UiGetViewportHostParams { MenuId = MainMenuId, Modes = modes });
            if (vpHost is null) return;

            var host = ViewerHostInfo.From(vpHost, width, height, visible);
            var viewer = _platform.CreateViewer(host, new IpcViewportChannel(_ipc, MainMenuId));
            ShareLog.Write($"观看窗口：mode={vpHost.Mode} hwnd={vpHost.Hwnd} luid={vpHost.AdapterLuid:X} {width}x{height} visible={visible} → {(viewer is null ? "创建失败" : "已创建")}");
            if (viewer is null && host.IsSharedTexture)
            {
                // 共享纹理用不了（如找不到主程序所用的显卡）：改回子窗口嵌入
                vpHost = await _ipc.SendRequestAsync<UiGetViewportHostResult>(
                    IpcMethods.UiGetViewportHost,
                    new UiGetViewportHostParams { MenuId = MainMenuId, Modes = [ViewportModes.Hwnd] });
                if (vpHost is null) return;
                host = ViewerHostInfo.From(vpHost, width, height, visible);
                viewer = _platform.CreateViewer(host, new IpcViewportChannel(_ipc, MainMenuId));
                ShareLog.Write($"观看窗口改用：mode={vpHost.Mode} hwnd={vpHost.Hwnd} → {(viewer is null ? "创建失败" : "已创建")}");
            }
            _viewerHost = host;
            if (viewer is null)
            {
                _viewerUnavailableReason = OperatingSystem.IsWindows() && host.IsSharedMemory
                    ? Tr("当前主程序以共享内存方式显示画面，Windows 版屏幕共享只支持嵌入窗口方式，无法观看。",
                        "The main app shows video through shared memory, but Screen Share on Windows only supports an embedded window, so you can't watch.")
                    : null;
                return;
            }

            _viewer = viewer;
            // 主程序支持顶栏通知时，格式变化（改用 H.264 / 恢复 H.265）弹出通知，不再作为第二行接在观看状态后面
            _client = new ScreenShareClient(viewer, _platform.CreateAudioPlayer()) { CodecNoticeInLabel = _notices?.Enabled != true, HintsInViewport = UseViewportMessage, BufferSeconds = Settings.PlayoutBufferSeconds, GatewayRegistrar = _host?.SupportsGateway == true ? _host : null };
            _client.StateChanged += () => _ = RefreshViewerToolbarAsync();
            _client.ControlStarted += () => _ = SwitchBufferForControlAsync();
            _client.Disconnected += reason => _ = OnClientDisconnectedAsync(reason);
            // 2.0.6 起不再弹出独立窗口：观看画面始终填满插件页面（双击不做任何事）
        }
        catch (Exception ex)
        {
            ShareLog.Write($"观看窗口初始化出错：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            RendererInitLock.Release();
        }
    }

    /// <summary>是否运行在远程桌面会话里（只用于诊断日志）。</summary>
    private static bool IsRemoteSession()
    {
        try
        {
            return OperatingSystem.IsWindows() && GetSystemMetricsNative(0x1000 /* SM_REMOTESESSION */) != 0;
        }
        catch
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static extern int GetSystemMetricsNative(int index);

    private static void StartServerOnAllNetworks()
    {
        if (_server is null) return;
        var ips = _networks
            .Where(n => n.Running && !string.IsNullOrWhiteSpace(n.Ipv4))
            .Select(n => n.Ipv4)
            .ToList();
        _server.EncodeCodecs = _caps.EncodeCodecs;
        _server.SoftwareEncodeCodecs = _caps.SoftwareEncodeCodecs;
        _server.Start(ips);
    }

    private static async Task PushMetaUpdateAsync()
    {
        if (_host is not { IsConnected: true }) return;
        await _host.UpdateDiscoveryMetaAsync(BuildMetaElement());
    }

    private static async Task HandleCaptureTargetClosedAsync()
    {
        _sharingEnabled = false;
        Settings.Fps = ShareSettings.DefaultFps;
        SetShareNotice(ScreenShareNotices.CaptureTargetClosed, UiNotifySeverities.Warning);
        RefreshSourceListsMetadata();
        await RebuildMainSchemaAsync();
        await PushMetaUpdateAsync();
        _ = RefreshThumbnailsAndPushUiAsync(forceRefresh: true);
    }

    /// <summary>平台无法采集 / 编码（如缺少 ffmpeg、显示服务器不允许采集）：停止共享并在状态里说明原因。</summary>
    private static async Task HandleCaptureUnavailableAsync(string message)
    {
        _sharingEnabled = false;
        Settings.Fps = ShareSettings.DefaultFps;
        _statusOverride = Tr($"已停止共享：{message}", $"Sharing stopped: {message}");
        await RebuildMainSchemaAsync();
        await PushMetaUpdateAsync();
    }

    private static ScreenShareCapabilities ProbeCapabilities()
    {
        try
        {
            var caps = _platform.GetCapabilities();
            _deps = CheckDependencies();
            return caps;
        }
        catch (Exception ex)
        {
            return ScreenShareCapabilities.Unsupported(Tr("屏幕共享不可用", "Screen Share unavailable"),
                Tr($"检测系统能力失败：{ex.Message}", $"Failed to detect system capabilities: {ex.Message}"));
        }
    }

    /// <summary>重新探测平台能力，有变化时重建界面并更新发现元数据。</summary>
    private static async Task RefreshCapabilitiesAsync()
    {
        await CapabilityRefreshLock.WaitAsync();
        try
        {
            var latest = await Task.Run(ProbeCapabilities);
            if (latest.Equals(_caps)) return;
            _caps = latest;
            ApplyCapabilityConstraints();
            RefreshSourceListsMetadata();
            await RebuildMainSchemaAsync();
            await PushMetaUpdateAsync();
        }
        finally
        {
            CapabilityRefreshLock.Release();
        }
    }

    /// <summary>能力不足时修正设置：不能共享窗口就切到屏幕，不能被控就关闭“允许远控”。</summary>
    private static void ApplyCapabilityConstraints()
    {
        if (Settings.CaptureSource == "window" && !_caps.CanShareWindow && _caps.CanShareScreen)
        {
            Settings.CaptureSource = "fullscreen";
        }
        else if (Settings.CaptureSource == "fullscreen" && !_caps.CanShareScreen && _caps.CanShareWindow)
        {
            Settings.CaptureSource = "window";
        }

        if (!_caps.CanBeControlled && Settings.AllowRemoteControl)
        {
            Settings.AllowRemoteControl = false;
            _ = _server?.UpdateControlPolicyAsync();
        }
    }

    /// <summary>页签对应的共享方式当前是否可用。两种都不可用时都算“可选”，只是无法开始共享。</summary>
    private static bool IsTabAvailable(string tab)
    {
        if (!_caps.CanShare) return false;
        return tab == "fullscreen" ? _caps.CanShareScreen : _caps.CanShareWindow;
    }

    /// <summary>实际共享声音：用户开启且平台支持。</summary>
    private static bool EffectiveShareAudio => Settings.ShareAudio && _caps.CanShareAudio;

    private static void RefreshSourceListsMetadata()
    {
        _capturableWindows = _caps.CanShareWindow ? [.. _platform.Sources.GetWindows()] : [];
        if (_capturableWindows.Count == 0)
        {
            Settings.TargetWindowId = 0;
        }
        else
        {
            var byId = Settings.TargetWindowId != 0
                ? _capturableWindows.FirstOrDefault(w => w.Id == Settings.TargetWindowId)
                : null;
            if (byId is not null)
            {
                Settings.LastWindowTitle = byId.Title;
            }
            else
            {
                var byTitle = !string.IsNullOrWhiteSpace(Settings.LastWindowTitle)
                    ? _capturableWindows.FirstOrDefault(w => string.Equals(w.Title, Settings.LastWindowTitle, StringComparison.OrdinalIgnoreCase))
                    : null;
                var chosen = byTitle ?? _capturableWindows[0];
                Settings.TargetWindowId = chosen.Id;
                Settings.LastWindowTitle = chosen.Title;
            }
        }

        _capturableMonitors = _caps.CanShareScreen ? [.. _platform.Sources.GetMonitors()] : [];
        if (_capturableMonitors.Count == 0)
        {
            Settings.TargetMonitorId = 0;
        }
        else
        {
            var byHandle = Settings.TargetMonitorId != 0
                ? _capturableMonitors.FirstOrDefault(m => m.Id == Settings.TargetMonitorId)
                : null;
            var byDevice = byHandle ?? (!string.IsNullOrWhiteSpace(Settings.TargetMonitorDevice)
                ? _capturableMonitors.FirstOrDefault(m => string.Equals(m.DeviceName, Settings.TargetMonitorDevice, StringComparison.OrdinalIgnoreCase))
                : null);
            var chosenMon = byDevice ?? _capturableMonitors[0];
            Settings.TargetMonitorId = chosenMon.Id;
            Settings.TargetMonitorDevice = chosenMon.DeviceName;
            Settings.Resolution = ResolutionPresets.FitTo(Settings.Resolution, chosenMon.Width, chosenMon.Height);
        }
    }

    /// <summary>所选屏幕的物理像素尺寸；没有屏幕时为 (0, 0)。</summary>
    private static (int W, int H) SelectedMonitorSize()
    {
        var m = _capturableMonitors.FirstOrDefault(m => m.Id == Settings.TargetMonitorId) ?? _capturableMonitors.FirstOrDefault();
        return m is null ? (0, 0) : (m.Width, m.Height);
    }

    private static async Task RefreshThumbnailsAndPushUiAsync(bool forceRefresh)
    {
        if (_ipc is null || _inViewerMode) return;
        await ThumbnailRefreshLock.WaitAsync();
        try
        {
            RefreshSourceListsMetadata();

            // 先推送最新的窗口 / 显示器列表（已有缩略图的先沿用旧图），切换到本页面后立刻看到刷新结果，再逐个重拍缩略图
            var liveKeys = _capturableWindows.Select(w => $"win:{w.Id}").Concat(_capturableMonitors.Select(m => $"mon:{m.Id}")).ToHashSet(StringComparer.Ordinal);
            foreach (var stale in ThumbnailCache.Keys.Where(k => !liveKeys.Contains(k)).ToList()) ThumbnailCache.TryRemove(stale, out _);
            if (forceRefresh) await PushSourcePickerAsync();

            foreach (var m in _capturableMonitors)
            {
                string key = $"mon:{m.Id}";
                if (!forceRefresh && ThumbnailCache.TryGetValue(key, out var cached) && !string.IsNullOrEmpty(cached)) continue;
                // 按屏幕比例取缩略图（不留黑边），界面上占满卡片宽度
                var (tw, th) = ScreenShareUi.MonitorThumbnailSize(m.Width, m.Height);
                var captured = await _platform.Sources.CaptureMonitorThumbnailAsync(m, tw, th);
                if (!string.IsNullOrEmpty(captured)) ThumbnailCache[key] = captured;
                else if (forceRefresh) ThumbnailCache.TryRemove(key, out _);
            }

            if (Settings.CaptureSource == "window")
            {
                var snapshot = _capturableWindows.Take(16).ToList();
                foreach (var w in snapshot)
                {
                    string key = $"win:{w.Id}";
                    if (!forceRefresh && ThumbnailCache.TryGetValue(key, out var cached) && !string.IsNullOrEmpty(cached)) continue;
                    var captured = await _platform.Sources.CaptureWindowThumbnailAsync(w.Id, ThumbnailWidth, ThumbnailHeight);
                    if (!string.IsNullOrEmpty(captured)) ThumbnailCache[key] = captured;
                    else if (forceRefresh) ThumbnailCache.TryRemove(key, out _);
                }
            }

            await PushSourcePickerAsync();
        }
        catch
        {
        }
        finally
        {
            ThumbnailRefreshLock.Release();
        }
    }

    private static async Task PushSourcePickerAsync()
    {
        if (_ipc is null || _inViewerMode) return;
        if (GenericSourcePicker)
        {
            await UploadThumbnailsAsync();
            await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
            {
                MenuId = MainMenuId,
                Values = new Dictionary<string, JsonElement>
                {
                    [UiTabsKey.Key("share_panel")] = JsonSerializer.SerializeToElement(Settings.CaptureSource),
                    [SourceWindowTilesKey] = JsonSerializer.SerializeToElement(BuildSourceTiles("window")),
                    [SourceScreenTilesKey] = JsonSerializer.SerializeToElement(BuildSourceTiles("fullscreen"))
                }
            });
            return;
        }
        await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = MainMenuId,
            Values = new Dictionary<string, JsonElement>
            {
                ["source_picker"] = JsonSerializer.SerializeToElement(new UiSourcePickerState
                {
                    ActiveTab = Settings.CaptureSource,
                    SelectedId = SelectedSourceCardId(),
                    Cards = BuildCurrentSourceCards()
                })
            }
        });
    }

    private static string SelectedSourceCardId() => Settings.CaptureSource == "fullscreen"
        ? $"mon:{Settings.TargetMonitorId}"
        : $"win:{Settings.TargetWindowId}";

    private static List<UiSourceCard> BuildCurrentSourceCards()
    {
        if (Settings.CaptureSource == "fullscreen")
        {
            return _capturableMonitors.Select(m =>
            {
                string id = $"mon:{m.Id}";
                ThumbnailCache.TryGetValue(id, out var thumb);
                return new UiSourceCard
                {
                    Id = id,
                    Title = m.DisplayLabel,
                    // 不显示设备名（如 DISPLAY1）
                    ThumbnailBase64 = thumb
                };
            }).ToList();
        }

        return _capturableWindows.Take(16).Select(w =>
        {
            string id = $"win:{w.Id}";
            ThumbnailCache.TryGetValue(id, out var thumb);
            return new UiSourceCard
            {
                Id = id,
                Title = w.Title,
                Subtitle = Tr($"进程: {w.ProcessName}", $"Process: {w.ProcessName}"),
                ThumbnailBase64 = thumb
            };
        }).ToList();
    }

    private static JsonElement BuildMetaElement()
    {
        var spec = Settings.CaptureSource == "window"
            ? Tr($"程序@{Settings.Fps}", $"Window@{Settings.Fps}")
            : $"{(Settings.Resolution == "original" ? Tr("原画", "Original") : Settings.Resolution)}@{Settings.Fps}";
        return JsonSerializer.SerializeToElement(new
        {
            sharing = _sharingEnabled,
            spec,
            audio = EffectiveShareAudio,
            control = Settings.AllowRemoteControl,
            viewers = _server?.ActiveViewerCount ?? 0,
            // 共享的窗口标题 / 屏幕名（节点列表显示，2.0.5 起）
            title = _sharingEnabled ? SharedSourceTitle() : null
        });
    }

    /// <summary>正在共享的窗口标题或屏幕名（最长 60 字），找不到时为 null。</summary>
    private static string? SharedSourceTitle()
    {
        string? title = Settings.CaptureSource == "window"
            ? _capturableWindows.FirstOrDefault(w => w.Id == Settings.TargetWindowId) is { } w
                ? (string.IsNullOrWhiteSpace(w.Title) ? w.ProcessName : w.Title)
                : null
            : _capturableMonitors.FirstOrDefault(m => m.Id == Settings.TargetMonitorId)?.DisplayLabel;
        if (string.IsNullOrWhiteSpace(title)) return null;
        title = title.Trim();
        return title.Length > 60 ? title[..60] + "…" : title;
    }

    /// <summary>共享中画面的缩略图（给别人的节点列表）：窗口按 16:9 取，屏幕按屏幕比例取。</summary>
    private static async Task<string?> CaptureSharedThumbnailAsync()
    {
        if (!_sharingEnabled) return null;
        if (Settings.CaptureSource == "window")
        {
            return await _platform.Sources.CaptureWindowThumbnailAsync(Settings.TargetWindowId, 384, 216);
        }
        var monitor = _capturableMonitors.FirstOrDefault(m => m.Id == Settings.TargetMonitorId) ?? _capturableMonitors.FirstOrDefault();
        if (monitor is null) return null;
        var (w, h) = ScreenShareUi.MonitorThumbnailSize(monitor.Width, monitor.Height);
        return await _platform.Sources.CaptureMonitorThumbnailAsync(monitor, w, h);
    }

    /// <summary>
    /// 新布局（主程序支持浮层、缩略图网格与小标签）：上方一行状态标签 + “共享屏幕”按钮，下方为正在共享的节点缩略图网格，
    /// 选源与共享设置收进“共享屏幕”浮层。
    /// </summary>
    private static bool ModernLayout =>
        _host is { } h && h.HasUiFeature(UiFeatures.Overlay) && h.HasUiFeature(UiFeatures.TileGrid) && h.HasUiFeature(UiFeatures.Chips);

    private static bool UseShareTitleBar => ModernLayout && UseViewerTitleBar;

    /// <summary>“共享屏幕”浮层是否打开。</summary>
    private static bool _sharePanelOpen;

    /// <summary>
    /// 主程序 2.1.0 起（新布局 + 分组页签 + 可选中缩略图网格）：选源用通用组件拼出，不再依赖专用的 <c>source_picker</c>。
    /// </summary>
    private static bool GenericSourcePicker =>
        ModernLayout && _host is { } h && h.HasUiFeature(UiFeatures.SectionTabs) && h.HasUiFeature(UiFeatures.TileSelect);

    private const string SourceRefreshKey = "source_refresh";
    private const string SourceWindowTilesKey = "source_window_tiles";
    private const string SourceScreenTilesKey = "source_screen_tiles";

    /// <summary>已作为图片资源上传到宿主的缩略图（键同 <see cref="ThumbnailCache"/>，值为上传时的 base64）。</summary>
    private static readonly ConcurrentDictionary<string, string> UploadedThumbnails = new(StringComparer.Ordinal);

    /// <summary>通用选源的格子：缩略图（资源引用或 base64）、标题、副标题、选中状态。</summary>
    private static List<object> BuildSourceTiles(string source)
    {
        string selected = SelectedSourceCardId();
        var cards = source == "fullscreen"
            ? _capturableMonitors.Select(m => (Id: $"mon:{m.Id}", Title: m.DisplayLabel, Subtitle: (string?)null))
            : _capturableWindows.Take(16).Select(w => (Id: $"win:{w.Id}", Title: w.Title, Subtitle: (string?)Tr($"进程: {w.ProcessName}", $"Process: {w.ProcessName}")));
        return cards.Select(c =>
        {
            ThumbnailCache.TryGetValue(c.Id, out var thumb);
            string? image = UploadedThumbnails.TryGetValue(c.Id, out var up) && up == thumb ? UiAssetRef.Of(c.Id) : thumb;
            return (object)new { id = c.Id, title = c.Title, subtitle = c.Subtitle, image, placeholder = c.Title, selected = c.Id == selected };
        }).ToList();
    }

    /// <summary>把新截的缩略图作为图片资源上传（宿主支持时），之后刷新格子只发引用。</summary>
    private static async Task UploadThumbnailsAsync()
    {
        if (_host is not { CanUseAssets: true } host) return;
        var changed = ThumbnailCache
            .Where(kv => !string.IsNullOrEmpty(kv.Value) && UiAsset.IsValidId(kv.Key) && (!UploadedThumbnails.TryGetValue(kv.Key, out var up) || up != kv.Value))
            .Select(kv => (kv.Key, kv.Value!))
            .ToList();
        if (changed.Count == 0) return;
        var assets = new List<(string Id, byte[] Data)>();
        foreach (var (key, b64) in changed)
        {
            try
            {
                assets.Add((key, Convert.FromBase64String(b64)));
            }
            catch (FormatException)
            {
            }
        }
        if (await host.PutAssetsAsync(assets))
        {
            foreach (var (key, b64) in changed) UploadedThumbnails[key] = b64;
        }
    }

    /// <summary>其他节点共享画面的缩略图（键为节点行 id），null 为拿不到。</summary>
    private static readonly ConcurrentDictionary<string, string?> RemoteThumbnails = new(StringComparer.Ordinal);

    private static int _remoteThumbnailsBusy;

    /// <summary>本机共享画面的预览（网格第一格），null 为还没拍到或拍不到。</summary>
    private static string? _selfThumbnail;

    private static bool _selfThumbnailFetched;

    /// <summary>后台向每个正在共享的节点要缩略图、拍本机共享画面的预览，拿到后刷新列表（同时只有一轮）。</summary>
    private static void KickRemoteThumbnails()
    {
        if (!ModernLayout || Interlocked.Exchange(ref _remoteThumbnailsBusy, 1) == 1) return;
        var targets = _servicePeers.Where(IsPeerSharing).ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                bool changed = false;
                if (_sharingEnabled)
                {
                    string? self = null;
                    try { self = await CaptureSharedThumbnailAsync(); } catch { }
                    if (self is not null || !_selfThumbnailFetched)
                    {
                        changed |= self != _selfThumbnail || !_selfThumbnailFetched;
                        _selfThumbnail = self;
                        _selfThumbnailFetched = true;
                    }
                }
                await Task.WhenAll(targets.Select(async p =>
                {
                    string id = PeerRowId(p);
                    if (!PortGatewayClient.UsesGateway(p)) return;
                    string? image = await ScreenShareClient.FetchThumbnailAsync(p.Ipv4, p.GatewayPort, TimeSpan.FromSeconds(4), viaGateway: true);
                    if (image is null && RemoteThumbnails.ContainsKey(id)) return; // 这次没拿到时沿用上次的图
                    RemoteThumbnails[id] = image;
                    changed = true;
                }));
                var live = targets.Select(PeerRowId).ToHashSet(StringComparer.Ordinal);
                foreach (var stale in RemoteThumbnails.Keys.Where(k => !live.Contains(k)).ToList()) RemoteThumbnails.TryRemove(stale, out _);
                if (changed) await RefreshPeersTableAsync(kickThumbnails: false);
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _remoteThumbnailsBusy, 0);
            }
        });
    }

    private static string PeerRowId(ServicePeerInfo p) => $"{p.NetworkId}|{p.Ipv4}";

    private static string? MetaString(ServicePeerInfo p, string name) =>
        p.Meta.ValueKind == JsonValueKind.Object && p.Meta.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool MetaBool(ServicePeerInfo p, string name) =>
        p.Meta.ValueKind == JsonValueKind.Object && p.Meta.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool IsPeerSharing(ServicePeerInfo p) =>
        p.Meta.ValueKind == JsonValueKind.Object && p.Meta.TryGetProperty("sharing", out var sh) && sh.ValueKind == JsonValueKind.True;

    /// <summary>宿主支持 <c>chips</c> 时状态与本机能力显示为一行小标签。</summary>
    private static bool UseChips => _host?.HasUiFeature(UiFeatures.Chips) == true;

    /// <summary>状态行的值：chips 时为状态标签 + 本机能力标签，否则为一行文字。</summary>
    private static JsonElement BuildShareStatusValue()
    {
        if (!UseChips) return JsonSerializer.SerializeToElement(BuildShareStatusText());
        var (status, caps) = BuildChipGroups();
        if (ModernLayout) return JsonSerializer.SerializeToElement(ScreenShareUi.SplitForPanel(status).Top);
        status.AddRange(caps);
        return JsonSerializer.SerializeToElement(status);
    }

    /// <summary>新布局“共享屏幕”浮层里的详细标签：在线网络或编码尺寸、码率、当前编码（本机的共享编码在按钮上）。</summary>
    private static JsonElement BuildShareDetailsValue()
    {
        var (status, _) = BuildChipGroups();
        return JsonSerializer.SerializeToElement(ScreenShareUi.SplitForPanel(status).Details);
    }

    /// <summary>“开始共享”按钮文字：新布局（chips）下未共享时带上本机的共享编码，如“开始共享 · H.265 HW”。</summary>
    private static string ToggleShareLabel()
    {
        if (ModernLayout && UseChips) return ScreenShareUi.ShareButtonLabel(_sharingEnabled, _caps);
        return _sharingEnabled ? Tr("停止共享", "Stop sharing") : Tr("开始共享", "Start sharing");
    }

    /// <summary>
    /// 主程序 2.2.1 起：观看页的工具栏（观看对象、分辨率、解码方式、码率、缓存、声音、远控、离开）放进主窗口顶栏，画面占满页面。
    /// 声音、远控为图标开关（关闭时带叉号）。
    /// </summary>
    private static bool UseViewerTitleBar =>
        _host is { } h && h.HasUiFeature(UiFeatures.TitleControls) && h.HasUiFeature(UiFeatures.TitleChips) && h.HasUiFeature(UiFeatures.IconToggle);

    private static (List<ScreenShareUi.Chip> Status, List<ScreenShareUi.Chip> Capabilities) BuildChipGroups()
    {
        int viewers = _server?.ActiveViewerCount ?? 0;
        bool available = _sharingEnabled || IsTabAvailable(Settings.CaptureSource);
        var chips = ScreenShareUi.StatusChips(
            _statusOverride,
            _sharingEnabled,
            available,
            Settings.CaptureSource == "window" ? _caps.WindowShareHint : _caps.ScreenShareHint,
            _networks.Count(n => n.Running),
            viewers > 0 ? _server?.CurrentEncoder : null,
            Settings.Fps,
            _server?.SelectedBitrateMbps ?? VideoBitrates.Default,
            viewers,
            _sharingEnabled ? _server?.CodecNote : null,
            _server?.BitrateMbps);
        return (chips, ScreenShareUi.CapabilityChips(_caps));
    }

    private static string BuildShareStatusText()
    {
        if (!string.IsNullOrWhiteSpace(_statusOverride))
        {
            return _statusOverride!;
        }

        int runningNets = _networks.Count(n => n.Running);
        if (_sharingEnabled)
        {
            int viewers = _server?.ActiveViewerCount ?? 0;
            var encoder = viewers > 0 ? _server?.CurrentEncoder : null;
            string status = ScreenShareUi.SharingStatus(runningNets, encoder, Settings.Fps, _server?.SelectedBitrateMbps ?? VideoBitrates.Default, viewers, _server?.BitrateMbps);
            // 整场没有用 H.265 时说明原因（如有观看者不支持 H.265 硬件解码）
            return _server?.CodecNote is { Length: > 0 } note ? $"{status} · {ScreenShareUi.OneLine(note)}" : status;
        }

        if (!IsTabAvailable(Settings.CaptureSource))
        {
            string hint = (Settings.CaptureSource == "window" ? _caps.WindowShareHint : _caps.ScreenShareHint) ?? Tr("当前系统暂不支持屏幕共享", "Screen Share isn't supported on this system yet");
            return Tr($"暂不可用 · {ScreenShareUi.OneLine(hint)}", $"Unavailable · {ScreenShareUi.OneLine(hint)}");
        }

        return runningNets > 0
            ? Tr("未开启 · 就绪", "Off · Ready")
            : Tr("未开启 · 暂无在线网络", "Off · No network online");
    }

    /// <summary>开始共享按钮是否禁用（当前页签的共享方式不可用且未在共享）。</summary>
    private static bool ToggleShareDisabled => !_sharingEnabled && !IsTabAvailable(Settings.CaptureSource);

    private static async Task RefreshShareStatusUiAsync()
    {
        if (_ipc is null || _inViewerMode) return;
        // 按钮状态：Windows 上始终可用，保持 1.x 的 {label, danger}；不可用时才附带 disabled
        object button = ToggleShareDisabled
            ? new { label = ToggleShareLabel(), danger = _sharingEnabled, disabled = true }
            : new { label = ToggleShareLabel(), danger = _sharingEnabled };
        var values = new Dictionary<string, JsonElement>
        {
            ["share_status"] = BuildShareStatusValue(),
            ["fps"] = JsonSerializer.SerializeToElement(ShareSettings.NormalizeFps(Settings.Fps)),
            ["allow_control"] = JsonSerializer.SerializeToElement(Settings.AllowRemoteControl),
            ["btn_toggle_share"] = JsonSerializer.SerializeToElement(button)
        };
        if (ModernLayout && UseChips && _sharePanelOpen) values["share_details"] = BuildShareDetailsValue();
        await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = MainMenuId,
            Values = values
        });
    }

    private static async Task RefreshPeersTableAsync(bool kickThumbnails = true)
    {
        if (_ipc is null || _inViewerMode) return;
        if (ModernLayout)
        {
            // 缩略图网格：缩略图 + 名称 / IP / 共享内容三个小标签 + 观看 / 远控
            var tiles = _servicePeers.Where(IsPeerSharing).Select(p =>
            {
                string id = PeerRowId(p);
                bool fetched = RemoteThumbnails.TryGetValue(id, out var image);
                return ScreenShareUi.PeerTile(id, p.Hostname, p.Ipv4, MetaString(p, "title"), MetaString(p, "spec"),
                    MetaBool(p, "control"), _caps.CanView, image, fetched);
            }).ToList();
            // 本机在共享时排第一格，显示自己共享画面的预览
            if (_sharingEnabled)
            {
                tiles.Insert(0, ScreenShareUi.SelfTile(Environment.MachineName, SharedSourceTitle(), _selfThumbnail, _selfThumbnailFetched));
            }
            await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
            {
                MenuId = MainMenuId,
                Values = new Dictionary<string, JsonElement> { ["peers_grid"] = JsonSerializer.SerializeToElement(tiles) }
            });
            if (kickThumbnails) KickRemoteThumbnails();
            return;
        }
        var rows = new List<Dictionary<string, JsonElement>>();
        foreach (var p in _servicePeers)
        {
            bool sharing = p.Meta.ValueKind == JsonValueKind.Object &&
                           p.Meta.TryGetProperty("sharing", out var sh) &&
                           sh.ValueKind == JsonValueKind.True;
            string spec = p.Meta.ValueKind == JsonValueKind.Object &&
                          p.Meta.TryGetProperty("spec", out var sp) ? sp.GetString() ?? "-" : "-";
            bool ctrl = p.Meta.ValueKind == JsonValueKind.Object &&
                        p.Meta.TryGetProperty("control", out var ct) &&
                        ct.ValueKind == JsonValueKind.True;
            // 本机无法观看（如缺少 ffmpeg）时不显示“观看 / 远控”按钮，原因见页面顶部提示
            bool watchable = sharing && _caps.CanView;
            // 只列出正在共享的节点（没开共享的节点无法观看，列出来没有意义）
            if (!sharing) continue;

            rows.Add(new Dictionary<string, JsonElement>
            {
                ["row_id"] = JsonSerializer.SerializeToElement($"{p.NetworkId}|{p.Ipv4}"),
                ["network_name"] = JsonSerializer.SerializeToElement(p.NetworkName),
                ["hostname"] = JsonSerializer.SerializeToElement(p.Hostname),
                ["route_type"] = JsonSerializer.SerializeToElement(p.RouteType.ToUpperInvariant()),
                ["latency_ms"] = JsonSerializer.SerializeToElement(p.LatencyMs),
                ["spec"] = JsonSerializer.SerializeToElement(spec),
                ["control"] = JsonSerializer.SerializeToElement(ctrl ? Tr("已开启被控", "Allows control") : Tr("未开启被控", "No control")),
                ["sharing_state"] = JsonSerializer.SerializeToElement(watchable),
                ["can_control"] = JsonSerializer.SerializeToElement(watchable && ctrl)
            });
        }

        await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = MainMenuId,
            Values = new Dictionary<string, JsonElement>
            {
                ["peers_table"] = JsonSerializer.SerializeToElement(rows)
            }
        });
    }

    private static async Task RebuildMainSchemaAsync()
    {
        if (_ipc is null || _inViewerMode) return;
        await _host!.SetSchemaAsync(MainMenuId, BuildSettingsPeersSchema());
        await RefreshPeersTableAsync();
    }

    /// <summary>
    /// 远控开始：缓存不是 0s 时自动切换到 0s（操作要即时看到），用主程序的通知告知；保存为观看端的选择，之后可在工具栏改回。
    /// </summary>
    private static async Task SwitchBufferForControlAsync()
    {
        if (Settings.PlayoutBufferSeconds == 0) return;
        Settings.PlayoutBufferSeconds = 0;
        SaveSettings();
        if (_client is not null) _client.BufferSeconds = 0;
        _notices?.Show(Tr("远控中，缓存已自动切换为 0s，操作即时显示", "Remote control is on, so the buffer switched to 0s and you see your actions right away"));
        await RefreshViewerToolbarAsync();
    }

    private static async Task RefreshViewerToolbarAsync()
    {
        if (_ipc is null || _client is null || !_inViewerMode) return;
        if (BitrateIsSelect && VideoBitrates.IsValidSelection(_client.BitrateMbps) && !VideoBitrates.OptionsWith(_viewerSchemaBitrate).Contains(_client.BitrateMbps))
        {
            // 旧宿主的下拉：码率换成了下拉里没有的值（其他观众输入的）：重新生成下拉选项
            await RebuildViewerSchemaAsync();
            return;
        }
        if (!_client.CodecNoticeInLabel && _client.CodecNoticeSerial != _notifiedCodecSerial)
        {
            _notifiedCodecSerial = _client.CodecNoticeSerial;
            if (_client.CodecNoticeBrief is { } brief) _notices?.Show(brief);
        }
        string ctrlLabel = _client.IsControlling ? Tr("释放远控 (Ctrl+Alt+Esc)", "Release control (Ctrl+Alt+Esc)") : Tr("远控", "Remote control");

        var autoBtnState = JsonSerializer.SerializeToElement(new
        {
            style = _client.BitrateMbps == VideoBitrates.Auto ? UiItemStyles.Accent : null
        });
        var values = UseViewerTitleBar
            ? new Dictionary<string, JsonElement>
            {
                ["viewer_status"] = JsonSerializer.SerializeToElement(_client.TitleStatusChips),
                ["viewer_codec"] = JsonSerializer.SerializeToElement(_client.TitleCodecChips),
                ["btn_bitrate_auto"] = autoBtnState,
                ["bitrate"] = JsonSerializer.SerializeToElement(BitrateIsSelect ? _client.BitrateMbps : ScreenShareUi.BitrateInputValue(_client.BitrateMbps, _client.EffectiveBitrateMbps)),
                ["buffer"] = JsonSerializer.SerializeToElement(Settings.PlayoutBufferSeconds),
                ["btn_mute"] = JsonSerializer.SerializeToElement(!_client.IsMuted),
                ["btn_control"] = JsonSerializer.SerializeToElement(_client.IsControlling)
            }
            : new Dictionary<string, JsonElement>
        {
            ["viewer_status"] = JsonSerializer.SerializeToElement(_client.RemoteLabel),
            ["btn_bitrate_auto"] = autoBtnState,
            ["bitrate"] = JsonSerializer.SerializeToElement(BitrateIsSelect ? _client.BitrateMbps : ScreenShareUi.BitrateInputValue(_client.BitrateMbps, _client.EffectiveBitrateMbps)),
            ["buffer"] = JsonSerializer.SerializeToElement(Settings.PlayoutBufferSeconds),
            ["btn_mute"] = JsonSerializer.SerializeToElement(_client.IsMuted ? Tr("取消静音", "Unmute") : Tr("静音", "Mute")),
            ["btn_control"] = JsonSerializer.SerializeToElement(new
            {
                label = ctrlLabel,
                disabled = false
            })
        };
        if (UseViewerLayout)
        {
            var dimensions = _client.StreamDimensions;
            values["main_canvas"] = JsonSerializer.SerializeToElement(new
            {
                message = dimensions is null ? ScreenShareUi.ViewerConnectingMessage : _client.CenterMessage,
                session = _viewerSession,
                width = dimensions?.Width,
                height = dimensions?.Height
            });
        }
        else if (UseViewportMessage)
        {
            // 出画面之前的提示显示在画面中间（深色底），工具栏只留简短状态
            values["main_canvas"] = JsonSerializer.SerializeToElement(new { message = _client.CenterMessage });
        }

        try
        {
            await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
            {
                MenuId = MainMenuId,
                Values = values
            });
        }
        catch
        {
        }
    }

    private static UiPageSchema BuildSettingsPeersSchema()
    {
        var rightItems = new List<UiItem>();

        if (Settings.CaptureSource == "fullscreen")
        {
            rightItems.Add(new UiItem
            {
                Key = "resolution",
                Type = "select",
                Column = "right",
                Stacked = true,
                Label = Tr("分辨率", "Resolution"),
                Value = JsonSerializer.SerializeToElement(ResolutionPresets.FitTo(Settings.Resolution, SelectedMonitorSize().W, SelectedMonitorSize().H)),
                // 只列与所选屏幕同比例、比屏幕小的分辨率
                Options = ResolutionPresets.For(SelectedMonitorSize().W, SelectedMonitorSize().H).Select(r => new UiSelectOption
                {
                    Label = r.Label,
                    Value = JsonSerializer.SerializeToElement(r.Key)
                }).ToList()
            });
        }

        rightItems.Add(new UiItem
        {
            Key = "fps",
            Type = "segmented",
            Column = "right",
            Stacked = true,
            Label = Tr("帧率", "Frame rate"),
            Value = JsonSerializer.SerializeToElement(ShareSettings.NormalizeFps(Settings.Fps)),
            Options =
            [
                new() { Label = "15 FPS", Value = JsonSerializer.SerializeToElement(15) },
                new() { Label = "30 FPS", Value = JsonSerializer.SerializeToElement(30) },
                new() { Label = "60 FPS", Value = JsonSerializer.SerializeToElement(60) }
            ]
        });

        rightItems.Add(new UiItem
        {
            Key = "share_audio",
            Type = "switch",
            Column = "right",
            Label = Tr("共享声音", "Share audio"),
            Subtitle = !_caps.CanShareAudio ? _caps.AudioHint
                : _platform.AppAudio is not null && Settings.CaptureSource == "window" ? Tr("只录制所选窗口所属程序的声音", "Only records audio from the app that owns the selected window") : null,
            Disabled = !_caps.CanShareAudio,
            Value = JsonSerializer.SerializeToElement(EffectiveShareAudio)
        });
        if (ShowAudioApps)
        {
            // 共享屏幕：可以不录制某些程序（如语音软件，否则对方会从共享声音里听到自己说话）；行操作“不录制 / 恢复录制”自带说明，不再加标题
            rightItems.Add(new UiItem
            {
                Key = AudioAppsKey,
                Type = "item_list",
                Column = "right",
                // 单行、宽度够时两列（主程序 3.0.4 起），旧主程序单行
                Style = _host?.HasUiFeature(UiFeatures.ItemListGrid) == true ? UiItemStyles.InlineGrid : UiItemStyles.Inline,
                Placeholder = Tr("没有正在使用声音的程序", "No app is playing audio"),
                Value = JsonSerializer.SerializeToElement(BuildAudioAppRows()),
                RowActions =
                [
                    new UiRowAction { Id = "exclude", Label = Tr("不录制", "Don't record"), WhenKey = "ra", WhenEquals = JsonSerializer.SerializeToElement("in") },
                    new UiRowAction { Id = "include", Label = Tr("恢复录制", "Record again"), WhenKey = "ra", WhenEquals = JsonSerializer.SerializeToElement("out") }
                ]
            });
        }

        rightItems.Add(new UiItem
        {
            Key = "allow_control",
            Type = "switch",
            Column = "right",
            Label = Tr("允许远控", "Allow remote control"),
            Subtitle = _caps.CanBeControlled ? null : _caps.RemoteControlHint,
            Disabled = !_caps.CanBeControlled,
            Value = JsonSerializer.SerializeToElement(Settings.AllowRemoteControl)
        });

        // 能力提示：支持 chips 时与状态合成一行小标签（悬停看说明）；否则只在不能共享 / 观看或只能用 H.264 时显示，每项一行
        List<Dictionary<string, string>> capabilityEntries = UseChips ? [] : ScreenShareUi.CapabilityEntries(_caps);
        if (capabilityEntries.Count > 0)
        {
            rightItems.Add(new UiItem
            {
                Key = "capabilities",
                Type = "key_value",
                Column = "right",
                Label = Tr("本机能力", "Device capabilities"),
                Value = JsonSerializer.SerializeToElement(capabilityEntries)
            });
        }
        AddDependencyItems(rightItems);

        rightItems.Add(UseChips
            ? new UiItem { Key = "share_status", Type = "chips", Column = "right", Value = BuildShareStatusValue() }
            : new UiItem
            {
                Key = "share_status",
                Type = "status",
                Column = "right",
                Label = Tr("当前状态", "Status"),
                Value = BuildShareStatusValue()
            });

        rightItems.Add(new UiItem
        {
            Key = "btn_toggle_share",
            Type = "button",
            Column = "right",
            Primary = true,
            Danger = _sharingEnabled,
            Disabled = ToggleShareDisabled,
            Label = ToggleShareLabel()
        });

        // 主程序 2.1.0 起：选源改用通用的分组页签 + 可选中缩略图网格（缩略图作为图片资源上传一次）；旧主程序仍用 source_picker
        var shareItems = GenericSourcePicker
            ? new List<UiItem>
            {
                new() { Key = SourceRefreshKey, Type = "icon_button", Column = "left", Icon = UiIconNames.Refresh, Label = Tr("刷新", "Refresh") },
                new()
                {
                    Key = SourceWindowTilesKey, Type = "tile_grid", Column = "left", Tab = "window", Selectable = true, Min = 150,
                    Placeholder = Tr("暂无可捕获的窗口，请打开目标程序后点击“刷新”", "No window to capture. Open the app you want to share, then click \"Refresh\""),
                    Value = JsonSerializer.SerializeToElement(BuildSourceTiles("window"))
                },
                new()
                {
                    Key = SourceScreenTilesKey, Type = "tile_grid", Column = "left", Tab = "fullscreen", Selectable = true, Min = 150,
                    Placeholder = Tr("没有可共享的屏幕", "No screen to share"),
                    Value = JsonSerializer.SerializeToElement(BuildSourceTiles("fullscreen"))
                }
            }
            : new List<UiItem>
            {
                new()
                {
                    Key = "source_picker",
                    Type = "source_picker",
                    Column = "left",
                    ActiveTab = Settings.CaptureSource,
                    Value = JsonSerializer.SerializeToElement(SelectedSourceCardId()),
                    Tabs = BuildSourceTabs(),
                    Cards = BuildCurrentSourceCards()
                }
            };
        shareItems.AddRange(rightItems);

        var sections = new List<UiSection>();
        if (!string.IsNullOrWhiteSpace(_viewerNotice))
        {
            // 上次观看失败 / 断开的原因（再次观看时清除）
            sections.Add(new UiSection
            {
                Id = "viewer_notice",
                Title = Tr("观看提示", "Viewing notice"),
                Items =
                [
                    new UiItem
                    {
                        Key = "viewer_notice_alert",
                        Type = "alert",
                        Label = Tr("无法继续观看", "Can't continue watching"),
                        Severity = NoticeSeverity.Warning,
                        Value = JsonSerializer.SerializeToElement(_viewerNotice)
                    }
                ]
            });
        }
        if (_caps.Notices.Count > 0 && _notices?.Enabled != true)
        {
            // 只在不支持顶栏通知的旧主程序上：平台限制放在最上方（新主程序进入页面时弹一次通知，见 ShowPlatformNotices）
            sections.Add(new UiSection
            {
                Id = "platform_notices",
                Title = Tr($"{_platform.DisplayName} 提示", $"{_platform.DisplayName} notice"),
                Items = _caps.Notices.Select((n, i) => new UiItem
                {
                    Key = $"platform_notice_{i}",
                    Type = "alert",
                    Label = n.Title,
                    Severity = n.Severity,
                    Value = JsonSerializer.SerializeToElement(n.Message)
                }).ToList()
            });
        }

        if (ModernLayout)
        {
            bool titleBar = UseShareTitleBar;
            sections.Insert(0, ScreenShareUi.BuildSharingToolbar(BuildShareStatusValue(), shareItems, titleBar, _sharingEnabled));
            if (_sharingEnabled && !titleBar)
            {
                // 旧宿主在内容区显示共享中的操作。
                sections.Add(new UiSection
                {
                    Id = "sharing_settings",
                    Title = Tr("共享设置", "Share settings"),
                    Items = shareItems.Where(i => LegacyLiveShareSettingKeys.Contains(i.Key)).Select(i =>
                    {
                        var copy = JsonSerializer.Deserialize<UiItem>(JsonSerializer.Serialize(i))!;
                        copy.Column = null;
                        copy.Stacked = false;
                        return copy;
                    }).ToList()
                });
            }
            sections.Add(new UiSection
            {
                Id = "peers",
                Title = Tr("正在共享的节点", "Peers sharing"),
                Fill = true,
                Items =
                [
                    new UiItem { Key = "peers_grid", Type = "tile_grid", Placeholder = Tr("暂无节点在共享屏幕", "No peer is sharing a screen"), Value = JsonSerializer.SerializeToElement(Array.Empty<object>()) }
                ]
            });
            if (_sharePanelOpen)
            {
                sections.Add(new UiSection
                {
                    Id = "share_panel",
                    Title = Tr("共享屏幕", "Share screen"),
                    Layout = "split",
                    Overlay = "btn_share_panel",
                    Tabs = GenericSourcePicker ? BuildSourceTabs().Select(t => new UiTab { Id = t.Value.GetString() ?? "window", Label = t.Label }).ToList() : null,
                    ActiveTab = GenericSourcePicker ? Settings.CaptureSource : null,
                    // 顶栏只留主要状态；网络、码率、编码与本机能力的标签放在“开始共享”上方
                    Items = shareItems.Select(i => i.Key == "share_status" && UseChips
                            ? new UiItem { Key = "share_details", Type = "chips", Column = "right", Value = BuildShareDetailsValue() }
                            : i)
                        .Where(i => i.Key != "share_status" && !(_sharingEnabled && (titleBar
                            ? ScreenShareUi.IsSharingTitleSetting(i)
                            : LegacyLiveShareSettingKeys.Contains(i.Key)))).ToList()
                });
            }
            return new UiPageSchema { Sections = sections };
        }

        sections.Add(new UiSection
        {
            Id = "peers",
            Title = Tr("正在共享的节点", "Peers sharing"),
            Items =
            [
                new UiItem
                {
                    Key = "peers_table",
                    Type = "table",
                    Label = Tr("在线节点", "Online peers"),
                    Placeholder = Tr("暂无节点在共享屏幕", "No peer is sharing a screen"),
                    Columns =
                    [
                        new() { Key = "network_name", Label = Tr("所属网络", "Network") },
                        new() { Key = "hostname", Label = Tr("节点名称", "Hostname") },
                        new() { Key = "route_type", Label = Tr("链路", "Route") },
                        new() { Key = "latency_ms", Label = Tr("延迟", "Latency") },
                        new() { Key = "spec", Label = Tr("画面规格", "Video spec") },
                        new() { Key = "control", Label = Tr("被控状态", "Remote control") }
                    ],
                    RowActions =
                    [
                        new()
                        {
                            Id = "watch",
                            Label = Tr("观看", "Watch"),
                            WhenKey = "sharing_state",
                            WhenEquals = JsonSerializer.SerializeToElement(true)
                        },
                        new()
                        {
                            Id = "control_watch",
                            Label = Tr("远控", "Remote control"),
                            WhenKey = "can_control",
                            WhenEquals = JsonSerializer.SerializeToElement(true)
                        }
                    ],
                    Rows = []
                }
            ]
        });

        sections.Add(new UiSection
        {
            Id = "screen_share",
            Title = Tr("屏幕共享", "Screen Share"),
            // 主程序 2.0.6 起占满节点表下方的剩余高度：选源卡片区内部滚动，“开始共享”始终可见；旧主程序忽略
            Fill = true,
            Layout = "split",
            Items = shareItems
        });

        return new UiPageSchema { Sections = sections };
    }

    /// <summary>选源页签：只列出当前平台能用的共享方式；都不能用时保留两个页签（按钮禁用，顶部提示原因）。</summary>
    private static List<UiSelectOption> BuildSourceTabs()
    {
        var windowTab = new UiSelectOption { Label = Tr("程序", "Window"), Value = JsonSerializer.SerializeToElement("window") };
        var screenTab = new UiSelectOption { Label = Tr("屏幕", "Screen"), Value = JsonSerializer.SerializeToElement("fullscreen") };
        if (!_caps.CanShare || (_caps.CanShareWindow && _caps.CanShareScreen))
        {
            return [windowTab, screenTab];
        }
        return _caps.CanShareWindow ? [windowTab] : [screenTab];
    }

    private static string? _viewerSession;
    private static bool UseViewerLayout => _host?.HasUiFeature(UiFeatures.ViewerLayout) == true;

    private static UiPageSchema BuildViewerSchema()
    {
        int bitrate = _client?.BitrateMbps ?? VideoBitrates.Auto;
        int? effective = _client?.EffectiveBitrateMbps ?? VideoBitrates.AutoStart;
        _viewerSchemaBitrate = bitrate;
        var schema = UseViewerTitleBar
            ? ScreenShareUi.BuildViewerTitleBarSchema(bitrate, Settings.PlayoutBufferSeconds,
                chipsOnViewport: _host?.HasUiFeature(UiFeatures.ViewportOverlay) == true, numberInTitle: TitleNumberSupported, effectiveMbps: effective)
            : ScreenShareUi.BuildViewerSchema(supportsPopout: false, bitrate, UseViewportMessage, Settings.PlayoutBufferSeconds, numberInput: TitleNumberSupported, effectiveMbps: effective);
        if (UseViewerLayout && _viewerSession is { } session)
            ScreenShareUi.ConfigureViewerLayout(schema, session);
        return schema;
    }

    /// <summary>宿主支持画面区域居中提示（主程序 2.0.12 起）：提示放到画面中间，工具栏精简为一行。</summary>
    private static bool UseViewportMessage => _host?.HasUiFeature(UiFeatures.ViewportMessage) == true;

    private static void LoadSettings()
    {
        var loaded = _store?.Load<ShareSettings>("settings.json");
        if (loaded is not null)
        {
            loaded.Resolution = ResolutionPresets.Normalize(loaded.Resolution);
            loaded.CaptureSource = loaded.CaptureSource == "fullscreen" ? "fullscreen" : "window";
            loaded.Fps = ShareSettings.NormalizeFps(loaded.Fps);
            loaded.TargetNetworkId = "__all__";
            bool migrated = loaded.MigratePlayoutBuffer();
            Settings = loaded;
            if (migrated) SaveSettings();
        }
    }

    /// <summary>观看端的声音开关保存下来，下次观看沿用。</summary>
    private static void SaveViewerMuted()
    {
        if (_client is null || Settings.ViewerMuted == _client.IsMuted) return;
        Settings.ViewerMuted = _client.IsMuted;
        SaveSettings();
    }

    private static void SaveSettings() => _store?.Save("settings.json", Settings);

    /// <summary>shared_memory 模式下经 IPC 与宿主交换 viewport 帧与光标（ui.attachViewportSurface / ui.viewportFrame / ui.viewportCursor）。</summary>
    private sealed class IpcViewportChannel(JsonRpcPipeConnection ipc, string menuId) : IViewportChannel
    {
        public Task AttachSurfaceAsync(string path) =>
            ipc.SendRequestAsync<object>(IpcMethods.UiAttachViewportSurface, new UiAttachViewportSurfaceParams
            {
                MenuId = menuId,
                Path = path
            });

        public void NotifyFrame(int slot, long seq, int width, int height) =>
            SendQuietly(IpcMethods.UiViewportFrame, new UiViewportFrameParams
            {
                MenuId = menuId,
                Slot = slot,
                Seq = seq,
                Width = width,
                Height = height
            });

        public void SendCursor(UiViewportCursorParams cursor)
        {
            cursor.MenuId = menuId;
            SendQuietly(IpcMethods.UiViewportCursor, cursor);
        }

        public Task AttachTextureAsync(long textureId, long handle, int width, int height) =>
            ipc.SendRequestAsync<object>(IpcMethods.UiAttachViewportTexture, new UiAttachViewportTextureParams
            {
                MenuId = menuId,
                TextureId = textureId,
                Handle = handle,
                Width = width,
                Height = height
            });

        public void NotifyTextureFrame(long textureId, long seq, int width, int height) =>
            SendQuietly(IpcMethods.UiViewportFrame, new UiViewportFrameParams
            {
                MenuId = menuId,
                TextureId = textureId,
                Slot = 0,
                Seq = seq,
                Width = width,
                Height = height
            });

        private void SendQuietly(string method, object payload)
        {
            try
            {
                var task = ipc.SendNotificationAsync(method, payload);
                if (!task.IsCompleted)
                {
                    _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                }
                else
                {
                    _ = task.Exception;
                }
            }
            catch
            {
            }
        }
    }
}
