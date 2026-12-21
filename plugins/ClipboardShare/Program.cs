using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ClipboardShare.Clipboard;
using ClipboardShare.Engine;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using EasyTierExt.PluginKit.Imaging;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare;

internal static partial class Program
{
    private const string MenuId = "main";

    /// <summary>统一端口网关（TCP 65000）上登记的服务名。</summary>
    private const string GatewayService = "clipboard-share";
    private const int PreviewChars = 300;

    /// <summary>历史卡片左侧色条：按复制后经过的时间分段着色。</summary>
    private static (TimeSpan From, string Color, string Label)[] AgeBuckets =>
    [
        (TimeSpan.Zero, "#10B981", Tr("1 分钟内", "Within 1 minute")),
        (TimeSpan.FromMinutes(1), "#3B82F6", Tr("10 分钟内", "Within 10 minutes")),
        (TimeSpan.FromMinutes(10), "#8B5CF6", Tr("1 小时内", "Within 1 hour")),
        (TimeSpan.FromHours(1), "#F59E0B", Tr("24 小时内", "Within 24 hours")),
        (TimeSpan.FromHours(24), "#6B7280", Tr("更早", "Older"))
    ];

    private static readonly int[] TtlOptions = [10, 30, 60, 360, 1440, 0];

    private static readonly object StateLock = new();
    private static readonly SemaphoreSlim HistoryRefreshGate = new(1, 1);
    private static readonly SemaphoreSlim DevicesRefreshGate = new(1, 1);
    private static readonly ConcurrentDictionary<string, string> Thumbnails = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> ThumbnailJobs = new(StringComparer.Ordinal);

    private static ClipSettings _settings = new();
    private static JsonFileStore _store = null!;
    private static string _deviceId = string.Empty;

    private static PluginHost? _host;
    private static ClipSyncNode? _node;
    private static ClipHistory _history = new(TimeSpan.FromHours(1));
    private static volatile IClipboardBackend? _clipboard;
    private static readonly SemaphoreSlim ClipboardSwitchGate = new(1, 1);
    private static volatile List<HostNetworkStatus> _networks = [];
    private static List<ServicePeerInfo> _servicePeers = [];

    /// <summary>系统剪贴板当前内容的复制时间。插件启动前就在剪贴板里的内容按启动时刻算，重连合并时不会被更早的记录覆盖。</summary>
    private static DateTime _currentClipTimeUtc = DateTime.UtcNow;
    /// <summary>“共享设备”表：默认收起，只在顶部显示一行状态；还没有共享任何设备时默认展开。</summary>
    private static readonly CollapsiblePanel DevicesPanel = new("btn_devices");

    /// <summary>同步设置默认收起，由顶部“同步设置”按钮展开（与“管理设备”并排）。</summary>
    private static readonly CollapsiblePanel SettingsPanel = new("btn_settings", expanded: false, expandLabel: Tr("同步设置", "Sync settings"), collapseLabel: Tr("收起设置", "Hide settings"));
    private static string _activity = string.Empty;
    /// <summary>临时反馈（连接宿主后创建）：主程序支持时为顶栏通知（页面不再有“最近动态”），否则写入顶部的“最近动态”。</summary>
    private static PluginNotifier? _notices;
    /// <summary>系统支持 / 运行依赖的问题：弹出一次的浮层，不在页面上常驻。</summary>
    private static readonly NoticeOverlay Issues = new();
    private static string _lastHistoryJson = string.Empty;
    private static string _lastDevicesJson = string.Empty;
    private static readonly Dictionary<string, long> PairRetryAt = new(StringComparer.Ordinal);
    /// <summary>上次页面结构对应的“是否有共享设备”（-1 未知）。</summary>
    private static int _lastPaired = -1;
    private static int _historyDirty;
    private static int _devicesDirty;

    public static async Task Main(string[] args)
    {
        var launch = PluginLaunchArgs.Parse(args, "clipboard-share");
        _store = new JsonFileStore(launch.DataDirectory, StateLock);
        _settings = _store.Load<ClipSettings>("settings.json") ?? new ClipSettings();
        _settings.Normalize();
        _deviceId = LoadOrCreateDeviceId();

        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                _networks = ev.Networks;
                ApplyBindings();
                _node?.UpdateEndpoints(BuildEndpoints());
                _node?.NudgeReconnect();
                AutoPairTrusted();
                return Task.CompletedTask;
            },
            DiscoveryUpdated = ev =>
            {
                _servicePeers = ev.ServicePeers;
                _node?.UpdateEndpoints(BuildEndpoints());
                _node?.NudgeReconnect();
                AutoPairTrusted();
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MenuId, HandleUiActionAsync)
        });
        await _host.ConnectAsync();
        _notices = new PluginNotifier(_host, (text, _) => SetLegacyActivity(text));
        _networks = await _host.GetNetworksAsync();
        _deps = await Task.Run(CheckDependencies);

        _history = new ClipHistory(_settings.Ttl);
        _history.Changed += ScheduleHistoryRefresh;
        _node = new ClipSyncNode(_deviceId, LocalName, new PairingStore(_store.PathOf("pairs.json")), _history, (_, _) => Task.FromResult(false))
        {
            IsTrustedPeer = ip => HostNetworks.IsTrustedPeerAddress(_networks, _servicePeers, ip),
            CanReceive = id => _settings.Receive.Allows(id),
            IncomingFilter = e => e.Kind != ClipKind.Image || _settings.SyncImages
        };
        _node.PairDecider = (remote, auto) => TrustedPairing.Decide(_networks, _servicePeers, remote, auto);
        _node.StateChanged += ScheduleDevicesRefresh;
        DevicesPanel.SetExpanded(false); // 没有共享设备时设备表照常显示在页面中，“管理设备”只用于打开浮层
        _node.ClipsReceived += e => _ = Quietly.RunAsync(() => OnClipsReceivedAsync(e));
        // 旧版的暂停只影响发送。恢复时由配对存储重置补发起点，不补发暂停期间的内容。
        foreach (var peer in _node.GetPeers().Where(p => p.Pairing is { Revoked: false, SendEnabled: false }))
            _node.SetSendEnabled(peer.DeviceId, true);
        // 统一只经宿主端口网关（TCP 65000）接收连接，不再在虚拟 IP 上监听旧端口 39710
        _node.LegacyListen = false;
        if (_host.SupportsGateway)
        {
            try
            {
                await _node.StartGatewayAsync(_host, GatewayService);
            }
            catch (Exception ex)
            {
                SetActivity(Tr($"统一端口网关登记失败：{ex.Message}", $"Failed to register on port gateway: {ex.Message}"), UiNotifySeverities.Error);
            }
        }
        else
        {
            SetActivity(Tr("主程序不支持统一端口 65000 网关，请升级主程序", "Host doesn't support unified port 65000 gateway; please update the client"), UiNotifySeverities.Error);
        }

        await _host.SetSchemaAsync(MenuId, BuildSchema());
        await _host.RegisterDiscoveryAsync(0, new { v = ClipProtocol.Version, id = _deviceId });
        _servicePeers = await _host.GetServicePeersAsync();
        _node.UpdateEndpoints(BuildEndpoints());
        AutoPairTrusted();

        var clipboard = StartClipboard();
        if (!clipboard.IsRunning) SetActivity(Tr("无法监听系统剪贴板", "Can't watch the system clipboard"), UiNotifySeverities.Error);

        // 缺少剪贴板工具等问题在页面顶部的“系统支持”中说明（Windows 上没有这一节，页面与 1.0 一致）
        if (clipboard.Capabilities.HasAttention) await RebuildSchemaAsync();
        else await RefreshAllAsync();

        // 定时清除过期记录，并在记录跨过时间分段时刷新色条
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        _ = Task.Run(async () =>
        {
            try
            {
                while (await timer.WaitForNextTickAsync())
                {
                    _history.Expire();
                    AutoPairTrusted();
                    await Quietly.RunAsync(RefreshHistoryAsync);
                }
            }
            catch (ObjectDisposedException)
            {
            }
        });

        await _host.Exited;

        timer.Dispose();
        StopClipboard(_clipboard);
        await _node.DisposeAsync();
        await _host.DisposeAsync();
    }

    private static async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        if (Issues.TryHandleAction(ev.Key, ev.Action))
        {
            await RebuildSchemaAsync();
            return;
        }
        // 浮层被点外面或 Esc 关闭（主程序 2.0.6 起）：收起对应区域
        if (ev.Action == UiOverlay.DismissAction && ev.Key is "devices" or "settings")
        {
            if ((ev.Key == "devices" ? DevicesPanel : SettingsPanel).SetExpanded(false)) await Quietly.RunAsync(RebuildSchemaAsync);
            return;
        }
        if (DevicesPanel.TryHandleAction(ev.Key) || SettingsPanel.TryHandleAction(ev.Key))
        {
            await Quietly.RunAsync(RebuildSchemaAsync);
            return;
        }
        var node = _node;
        if (node is null) return;

        switch (ev.Key)
        {
            case "devices_table" when ev.Action is "accept" or "reject" && !string.IsNullOrEmpty(ev.RowId):
                if (!node.GetPeers().Any(p => p.DeviceId == ev.RowId)) break;
                _settings.Receive.Set(ev.RowId, ev.Action == "accept");
                await SaveReceiveAsync();
                break;
            case "history" when !string.IsNullOrEmpty(ev.RowId):
                if (ev.Action == "copy") await CopyFromHistoryAsync(ev.RowId);
                else if (ev.Action == "delete") _history.Delete(ev.RowId);
                break;
            case "btn_clear":
                _history.Clear();
                Thumbnails.Clear();
                SetActivity(Tr("已清空本机历史", "Cleared history on this device"), UiNotifySeverities.Success);
                break;
            case "sync_enabled" when ev.Value is { ValueKind: JsonValueKind.True or JsonValueKind.False } v:
                _settings.Receive = new() { DefaultEnabled = v.GetBoolean() };
                await SaveReceiveAsync();
                break;
            case "btn_toggle":
                _settings.Receive = new() { DefaultEnabled = !_settings.Receive.AnyEnabled };
                await SaveReceiveAsync();
                break;
            case "ttl" when ev.Value is { ValueKind: JsonValueKind.Number } v:
                _settings.TtlMinutes = v.GetInt32();
                _settings.Normalize();
                _store.Save("settings.json", _settings);
                _history.Ttl = _settings.Ttl;
                await Quietly.RunAsync(RefreshHistoryAsync);
                break;
            case "sync_images" when ev.Value is { ValueKind: JsonValueKind.True or JsonValueKind.False } v:
                _settings.SyncImages = v.GetBoolean();
                _store.Save("settings.json", _settings);
                break;
            case "auto_write" when ev.Value is { ValueKind: JsonValueKind.True or JsonValueKind.False } v:
                _settings.AutoWrite = v.GetBoolean();
                _store.Save("settings.json", _settings);
                break;
            case "btn_clipboard_retry":
                _deps = await Task.Run(CheckDependencies);
                await RetryClipboardAsync();
                break;
            case DepsInstallKey:
                _ = Task.Run(InstallDependenciesAsync);
                break;
        }
    }

    // ---------------- 剪贴板 ----------------

    /// <summary>创建并启动当前系统的剪贴板实现（Windows 为剪贴板格式监听，Linux 为 wl-clipboard / xclip / xsel，macOS 为 NSPasteboard）。</summary>
    private static IClipboardBackend StartClipboard()
    {
        var clipboard = ClipboardPlatform.CreateBackend();
        clipboard.Copied += OnClipboardCopied;
        clipboard.Skipped += OnClipboardSkipped;
        clipboard.Start();
        _clipboard = clipboard;
        return clipboard;
    }

    private static void StopClipboard(IClipboardBackend? clipboard)
    {
        if (clipboard is null) return;
        clipboard.Copied -= OnClipboardCopied;
        clipboard.Skipped -= OnClipboardSkipped;
        try { clipboard.Dispose(); } catch { }
    }

    /// <summary>“系统支持”中的“重新检测”：安装缺少的工具后重新创建剪贴板实现，无需重启插件。</summary>
    private static async Task RetryClipboardAsync()
    {
        if (!await ClipboardSwitchGate.WaitAsync(0)) return;
        try
        {
            var previous = _clipboard;
            _clipboard = null;
            StopClipboard(previous);
            var clipboard = await Task.Run(StartClipboard);
            var caps = clipboard.Capabilities;
            if (!clipboard.IsRunning) SetActivity(Tr("无法监听系统剪贴板", "Can't watch the system clipboard"), UiNotifySeverities.Error);
            else SetActivity(Tr($"已重新检测，使用 {caps.BackendName}", $"Checked again. Using {caps.BackendName}"), caps.HasAttention ? UiNotifySeverities.Warning : UiNotifySeverities.Success);
            await Quietly.RunAsync(RebuildSchemaAsync);
        }
        finally
        {
            ClipboardSwitchGate.Release();
        }
    }

    private static void OnClipboardCopied(ClipboardContent content)
    {
        try
        {
            OnLocalCopy(content);
        }
        catch
        {
            // 与 1.0 一致：单次处理失败不影响之后的复制
        }
    }

    private static void OnLocalCopy(ClipboardContent content)
    {
        var now = DateTime.UtcNow;
        if (ToEntry(content, now, out string? skipped) is not { } entry)
        {
            if (skipped is not null) OnClipboardSkipped(skipped);
            return;
        }
        RecordAndPublishLocal(entry, now);
    }

    /// <summary>把剪贴板内容转成本机记录；空白文字、无可同步内容或超过大小限制时返回 null（超限时 <paramref name="skipped"/> 为原因）。</summary>
    private static ClipEntry? ToEntry(ClipboardContent content, DateTime timeUtc, out string? skipped)
    {
        skipped = null;
        if (content.Text is { } text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (Encoding.UTF8.GetByteCount(text) > ClipProtocol.MaxClipBytes)
            {
                skipped = ClipboardMessages.TextTooLarge;
                return null;
            }
            return ClipEntry.FromText(text, timeUtc, _deviceId, LocalName());
        }
        if (content.Png is { } png)
        {
            // 各平台实现统一交出 PNG（Windows 的 CF_DIB 已在实现内转换）
            if (png.Length > ClipProtocol.MaxClipBytes)
            {
                skipped = ClipboardMessages.ImageTooLarge;
                return null;
            }
            var (width, height) = PngCodec.ReadSize(png);
            return ClipEntry.FromImage(png, width, height, timeUtc, _deviceId, LocalName());
        }
        return null;
    }

    /// <summary>本机复制（含从历史再次复制）：写入历史并发送给已连接的设备。</summary>
    private static void RecordAndPublishLocal(ClipEntry entry, DateTime nowUtc)
    {
        // 无信任网络时复制的内容只留在本机，不能在以后加入信任网络时补发。
        bool localOnly = !_networks.Any(n => n.Running && n.Trusted);
        entry = entry with
        {
            TimeUtc = nowUtc,
            OriginDeviceId = _deviceId,
            OriginName = LocalName(),
            Merged = false,
            LocalOnly = localOnly
        };
        lock (StateLock)
        {
            _currentClipTimeUtc = nowUtc;
        }
        _history.RecordLocal(entry);
        _node?.Publish(entry);

        int connected = _node?.GetPeers().Count(p => p.Link == LinkState.Connected) ?? 0;
        // 每次复制都有：只写入旧主程序的“最近动态”，不弹通知（历史列表里已经能看到）
        SetActivity(localOnly ? Tr($"已记录{KindText(entry)}，未发送", $"Recorded {KindWord(entry)}, not sent")
            : connected > 0 ? Tr($"已将{KindText(entry)}发送到 {connected} 台设备", connected == 1 ? $"Sent {KindWord(entry)} to 1 device" : $"Sent {KindWord(entry)} to {connected} devices")
            : Tr($"已记录{KindText(entry)}，连接后补发", $"Recorded {KindWord(entry)}, will send once connected"), quiet: true);
    }

    private static async Task OnClipsReceivedAsync(ClipsReceivedEventArgs e)
    {
        if (!_settings.Receive.Allows(e.DeviceId)) return;
        var newest = e.Entries.MaxBy(x => x.TimeUtc)!;
        if (e.Merge) SetActivity(Tr($"已与 {e.Name} 合并 {e.Entries.Count} 条记录", e.Entries.Count == 1 ? $"Merged 1 item with {e.Name}" : $"Merged {e.Entries.Count} items with {e.Name}"));
        else SetActivity(Tr($"收到 {e.Name} 复制的{KindText(newest)}", $"Received {KindWord(newest)} copied on {e.Name}"), quiet: true);

        if (!_settings.AutoWrite) return;
        lock (StateLock)
        {
            // 合并来的记录只有比本机剪贴板当前内容更新时才写入
            if (e.Merge && newest.TimeUtc <= _currentClipTimeUtc) return;
            _currentClipTimeUtc = newest.TimeUtc;
        }
        try
        {
            await WriteClipboardAsync(newest);
        }
        catch (Exception ex)
        {
            SetActivity(Tr("写入剪贴板失败", "Failed to write to the clipboard"), UiNotifySeverities.Error, detail: ex.Message);
        }
    }

    private static async Task CopyFromHistoryAsync(string id)
    {
        var entry = _history.Get(id);
        if (entry is null) return;
        try
        {
            await WriteClipboardAsync(entry);
        }
        catch (Exception ex)
        {
            SetActivity(Tr("写入剪贴板失败", "Failed to write to the clipboard"), UiNotifySeverities.Error, detail: ex.Message);
            return;
        }
        // 视为一次新的复制：移到最前并同步给其他设备
        RecordAndPublishLocal(entry, DateTime.UtcNow);
    }

    private static async Task WriteClipboardAsync(ClipEntry entry)
    {
        var clipboard = _clipboard;
        if (clipboard is null) return;
        if (entry.Kind == ClipKind.Text)
        {
            await clipboard.WriteTextAsync(entry.Text ?? string.Empty);
        }
        else if (entry.Png is { } png)
        {
            // Windows 同时写入 PNG 与 CF_DIB，macOS 同时写入 PNG 与 TIFF
            await clipboard.WriteImageAsync(png);
        }
    }

    // ---------------- 配对 ----------------

    /// <summary>信任网络中的设备自动配对，暂时无法连接时限频重试。</summary>
    private static void AutoPairTrusted()
    {
        var node = _node;
        if (node is null) return;
        long now = Environment.TickCount64;
        lock (StateLock)
            foreach (var id in PairRetryAt.Where(p => p.Value <= now).Select(p => p.Key).ToList())
                PairRetryAt.Remove(id);
        foreach (var peer in node.GetPeers())
        {
            var remote = peer.Endpoints.FirstOrDefault()?.Address;
            // 完全信任的网络中，即使旧配对曾因对端重装/重置被标为 Revoked，也允许自动重新配对恢复同步
            if (!TrustedPairing.ShouldAutoPair(_networks, _servicePeers, remote, peer.Online, peer.Pairing is { Revoked: false }, peer.PairingInProgress, false)) continue;
            lock (StateLock)
                if (!PairRetryAt.TryAdd(peer.DeviceId, now + 30_000)) continue;
            var id = peer.DeviceId;
            _ = Task.Run(async () =>
            {
                var result = await node.RequestPairAsync(id, auto: true);
                if (result == PairResult.Accepted) SetActivity(Tr($"已与 {peer.Name} 自动共享（信任网络）", $"Sharing with {peer.Name} automatically (trusted network)"), UiNotifySeverities.Success);
            });
        }
    }

    // ---------------- 网络与设备 ----------------

    private static void ApplyBindings()
    {
        _node?.SetBindAddresses(HostNetworks.RunningAddresses(_networks.Where(n => n.Trusted)));
    }

    private static List<PeerEndpoint> BuildEndpoints()
    {
        var networks = _networks;
        var peers = _servicePeers;
        return ServicePeerMeta.OrderByRoute(
                peers.Select(p => (Peer: p, Id: PeerDeviceId(p)))
                    .Where(x => x.Id is not null && x.Id != _deviceId && PeerVersion(x.Peer) == ClipProtocol.Version
                        && PortGatewayClient.UsesGateway(x.Peer)
                        && HostNetworks.IsTrustedNetwork(networks, x.Peer.NetworkId)
                        && IPAddress.TryParse(x.Peer.Ipv4, out var ip) && HostNetworks.IsTrustedPeerAddress(networks, peers, ip)),
                x => x.Peer)
            .Select(x =>
            {
                var net = networks.FirstOrDefault(n => n.NetworkId == x.Peer.NetworkId);
                IPAddress? local = HostNetworks.ParseAddress(net?.Ipv4);
                string name = string.IsNullOrWhiteSpace(x.Peer.Hostname) ? x.Peer.Ipv4 : x.Peer.Hostname;
                return new PeerEndpoint(x.Id!, name, IPAddress.Parse(x.Peer.Ipv4), x.Peer.GatewayPort, local, x.Peer.NetworkName,
                    GatewayService);
            })
            .ToList();
    }

    private static string? PeerDeviceId(ServicePeerInfo p) => ServicePeerMeta.DeviceId(p, ClipProtocol.IsValidDeviceId);

    private static int PeerVersion(ServicePeerInfo p) => ServicePeerMeta.Version(p);

    private static string LocalName() => HostNetworks.LocalName(_networks);

    private static string StateText(PeerStatus p)
    {
        if (p.PairingInProgress) return Tr("等待对方同意…", "Waiting for approval…");
        var pairing = p.Pairing;
        if (pairing is null)
        {
            if (!p.Online) return Tr("离线", "Offline");
            return p.Error is { } e ? Tr($"未共享（{e}）", $"Not shared ({e})") : Tr("未共享", "Not shared");
        }
        if (pairing.Revoked) return Tr("对方已取消共享", "The other device stopped sharing");
        if (!p.Online) return Tr("离线 · 上线后自动合并", "Offline · Merges when back online");
        return p.Link switch
            {
                LinkState.Connected => Tr("发送中", "Sending"),
                LinkState.Retrying => p.Error is { } err ? Tr($"{err}，正在重连", $"{err}, reconnecting") : Tr("正在重连", "Reconnecting"),
                _ => Tr("连接中…", "Connecting…")
            };
    }

    // ---------------- 界面 ----------------

    private static async Task RefreshAllAsync()
    {
        await RefreshDevicesAsync();
        await RefreshHistoryAsync();
    }

    private static async Task RebuildSchemaAsync()
    {
        if (_host is not { IsConnected: true }) return;
        await _host.SetSchemaAsync(MenuId, BuildSchema());
        _lastDevicesJson = _lastHistoryJson = string.Empty;
        await RefreshAllAsync();
    }

    private static void ScheduleDevicesRefresh()
    {
        if (Interlocked.Exchange(ref _devicesDirty, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(150);
            Interlocked.Exchange(ref _devicesDirty, 0);
            await Quietly.RunAsync(RefreshDevicesAsync);
        });
    }

    private static void ScheduleHistoryRefresh()
    {
        if (Interlocked.Exchange(ref _historyDirty, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(120);
            Interlocked.Exchange(ref _historyDirty, 0);
            await Quietly.RunAsync(RefreshHistoryAsync);
        });
    }

    /// <summary>主程序支持 <c>ui.notify</c>：临时反馈改用顶栏通知，页面顶部不再显示“最近动态”。</summary>
    private static bool NotifyMode => _notices?.Enabled == true;

    /// <summary>是否已与至少一台设备共享（未取消）。</summary>
    private static bool HasActivePairs() => _node?.GetPeers().Any(p => p.Pairing is { Revoked: false }) == true;

    /// <summary>
    /// 临时反馈：主程序支持 <c>ui.notify</c> 时弹出顶栏通知（<paramref name="quiet"/> 的高频动态不弹出，历史列表里已能看到）；
    /// 否则降级写入顶部的“最近动态”。
    /// </summary>
    private static void SetActivity(string text, string severity = UiNotifySeverities.Info, bool quiet = false, string? detail = null)
    {
        if (_notices is { Enabled: true } notices)
        {
            if (!quiet) notices.Show(text, severity);
        }
        else
        {
            // 旧主程序：原来的“最近动态”，错误原因接在后面
            SetLegacyActivity(string.IsNullOrWhiteSpace(detail) ? text : Tr($"{text}：{detail}", $"{text}: {detail}"));
        }
    }

    /// <summary>剪贴板内容被跳过（文件、超过大小限制等）。</summary>
    private static void OnClipboardSkipped(string reason) => SetActivity(reason, UiNotifySeverities.Warning);

    /// <summary>降级显示：旧主程序上顶部的“最近动态”。</summary>
    private static void SetLegacyActivity(string text)
    {
        _activity = $"{DateTime.Now:HH:mm:ss} {text}";
        ScheduleDevicesRefresh();
    }

    private static async Task RefreshDevicesAsync()
    {
        var node = _node;
        if (node is null) return;
        // 有无共享设备决定设备表常驻页面还是由“管理设备”弹出浮层：变化时重建页面
        bool paired = HasActivePairs();
        if (!UseTitleBar && Interlocked.Exchange(ref _lastPaired, paired ? 1 : 0) != (paired ? 1 : 0))
        {
            await Quietly.RunAsync(RebuildSchemaAsync);
            return;
        }
        await DevicesRefreshGate.WaitAsync();
        try
        {
            var values = new Dictionary<string, object?>
            {
                ["devices_table"] = BuildDeviceRows(node),
                ["status"] = BuildStatusText(node)
            };
            if (UseTitleBar) values[DevicesPanel.ToggleKey] = DeviceButtonValue(node);
            if (!NotifyMode) values["activity"] = string.IsNullOrEmpty(_activity) ? Tr("复制文字或图片后会立即发送给已共享的设备", "Text and images you copy are sent right away to shared devices") : _activity;
            string json = JsonSerializer.Serialize(values);
            if (json == _lastDevicesJson) return;
            await UpdateValuesAsync(values);
            _lastDevicesJson = json;
        }
        finally
        {
            DevicesRefreshGate.Release();
        }
    }

    private static string BuildStatusText(ClipSyncNode node)
    {
        var peers = node.GetPeers();
        int sending = peers.Count(p => p.Link == LinkState.Connected);
        int allowed = peers.Count(p => p.Online && _settings.Receive.Allows(p.DeviceId));
        var parts = new List<string> { LocalName(), Tr($"发送连接 {sending} 台 · 允许接收 {allowed} 台", $"Sending to {sending} · Receiving allowed from {allowed} online") };
        if (node.LastBindError is { } err) parts.Add(Tr($"接收服务异常：{err}", $"Receiving service error: {err}"));
        else if (!_networks.Any(n => n.Running && n.Trusted)) parts.Add(Tr("暂无在线的信任网络", "No trusted network online"));
        return string.Join(" · ", parts);
    }

    private static List<Dictionary<string, object?>> BuildDeviceRows(ClipSyncNode node)
    {
        var rows = node.GetPeers()
            .OrderBy(p => p.Online ? 0 : 1)
            .ThenBy(p => p.Name, StringComparer.CurrentCulture)
            .Select(p =>
            {
                return new Dictionary<string, object?>
                {
                    ["row_id"] = p.DeviceId,
                    ["name"] = p.Name,
                    ["network"] = p.Endpoints.Count == 0 ? "-" : string.Join(" / ", p.Endpoints.Select(e => e.NetworkName).Distinct()),
                    ["state"] = UseTitleBar ? OnlineText(p.Online) : StateText(p),
                    ["state_detail"] = StateText(p),
                    ["accepted"] = _settings.Receive.Allows(p.DeviceId)
                };
            })
            .ToList();

        // 组网内运行旧版或不兼容版本的节点也列出来，便于排查
        foreach (var p in _servicePeers.Where(p => HostNetworks.IsTrustedNetwork(_networks, p.NetworkId)
            && (PeerDeviceId(p) is null || PeerVersion(p) != ClipProtocol.Version)))
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["row_id"] = $"x|{p.NetworkId}|{p.Ipv4}",
                ["name"] = string.IsNullOrWhiteSpace(p.Hostname) ? p.Ipv4 : p.Hostname,
                ["network"] = p.NetworkName,
                ["state"] = UseTitleBar ? OnlineText(true) : Tr("插件版本不兼容", "Incompatible plugin version"),
                ["state_detail"] = Tr("插件版本不兼容", "Incompatible plugin version")
            });
        }
        return rows;
    }

    private static async Task RefreshHistoryAsync()
    {
        await HistoryRefreshGate.WaitAsync();
        try
        {
            var values = new Dictionary<string, object?>
            {
                ["history"] = BuildHistoryValue()
            };
            string json = JsonSerializer.Serialize(values);
            if (json == _lastHistoryJson) return;
            await UpdateValuesAsync(values);
            _lastHistoryJson = json;
        }
        finally
        {
            HistoryRefreshGate.Release();
        }
    }

    private static object BuildHistoryValue()
    {
        var now = DateTime.UtcNow;
        var entries = _history.Snapshot();
        var ids = entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in Thumbnails.Keys.Where(k => !ids.Contains(k)).ToList()) Thumbnails.TryRemove(stale, out _);

        var cards = entries.Select(e =>
        {
            var card = new Dictionary<string, object?>
            {
                ["id"] = e.Id,
                ["accent"] = BucketFor(now - e.TimeUtc).Color
            };
            if (e.Kind == ClipKind.Text)
            {
                card["text"] = Preview(e.Text);
            }
            else if (Thumbnails.TryGetValue(e.Id, out var thumb))
            {
                if (thumb.Length > 0) card["image_base64"] = thumb;
            }
            else
            {
                QueueThumbnail(e);
            }
            return card;
        }).ToList();

        var ttl = _settings.Ttl;
        var legend = AgeBuckets
            .Where(b => ttl is null || b.From < ttl.Value)
            .Select(b => new { label = b.Label, color = b.Color })
            .ToList();
        return new { legend, cards };
    }

    private static (TimeSpan From, string Color, string Label) BucketFor(TimeSpan age) =>
        AgeBuckets.Last(b => age >= b.From);

    private static void QueueThumbnail(ClipEntry e)
    {
        if (e.Png is not { } png || !ThumbnailJobs.TryAdd(e.Id, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                Thumbnails[e.Id] = await ClipboardPlatform.ThumbnailBase64Async(png);
            }
            catch
            {
                Thumbnails[e.Id] = string.Empty;
            }
            finally
            {
                ThumbnailJobs.TryRemove(e.Id, out _);
            }
            ScheduleHistoryRefresh();
        });
    }

    private static string Preview(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = text.Length > PreviewChars * 2 ? text[..(PreviewChars * 2)] : text;
        s = s.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        return s.Length > PreviewChars ? s[..PreviewChars] + "…" : s;
    }

    private static string KindText(ClipEntry e) => e.Kind == ClipKind.Text ? "文字" : "图片";

    /// <summary>English 句中的内容类型（text / an image）。</summary>
    private static string KindWord(ClipEntry e) => e.Kind == ClipKind.Text ? "text" : "an image";

    private static string TtlText(int minutes) => minutes switch
    {
        < 60 => Tr($"{minutes} 分钟", $"{minutes} minutes"),
        60 => Tr("1 小时", "1 hour"),
        _ => Tr($"{minutes / 60} 小时", $"{minutes / 60} hours")
    };

    /// <summary>主程序支持图标按钮（section_header）。</summary>
    private static bool UseTitleBar => _host?.HasUiFeature(UiFeatures.TitleBar) == true;

    private static string OnlineText(bool online) => online ? Tr("在线", "Online") : Tr("离线", "Offline");

    private static object DeviceButtonValue(ClipSyncNode? node)
    {
        var names = node?.GetPeers()
            .Where(p => p.Pairing is { Revoked: false })
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.CurrentCulture)
            .ToArray() ?? [];
        string tooltip = names.Length == 0
            ? Tr("尚未配对设备", "No paired devices")
            : Tr("已配对：", "Paired: ") + string.Join(Tr("、", ", "), names);
        return new { tooltip = node is null ? tooltip : $"{BuildStatusText(node)}\n{tooltip}\n{ReceiveHint}" };
    }

    private static bool UseIcons => _host?.HasUiFeature(UiFeatures.SectionHeader) == true;
    private static bool UseCardClick => _host?.HasUiFeature(UiFeatures.CardClick) == true;

    private static async Task SaveReceiveAsync()
    {
        _store.Save("settings.json", _settings);
        await UpdateValuesAsync(new() { ["btn_toggle"] = ToggleValue(), ["sync_enabled"] = _settings.Receive.AnyEnabled });
        await RefreshDevicesAsync();
    }

    private static string ToggleLabel => _settings.Receive.AnyEnabled
        ? Tr("已开启接收 · 点击关闭", "Receiving enabled · Click to turn off")
        : Tr("已关闭接收 · 点击开启", "Receiving off · Click to turn on");
    private static string? ToggleSeverity => _settings.Receive.AnyEnabled ? "success" : null;
    private static string ReceiveHint => Tr("本机自动向完全信任网络的设备发送文字和图片。接收默认关闭，可在管理设备中单独开启。",
        "Text and images are sent automatically to devices on fully trusted networks. Receiving is off by default. Enable it per device in Manage devices.");
    private static object ToggleValue() => new { label = ToggleLabel, icon = UiIconNames.Power, severity = ToggleSeverity, disabled = false };

    private static Task UpdateValuesAsync(Dictionary<string, object?> values) =>
        _host?.UpdateValuesAsync(MenuId, values) ?? Task.CompletedTask;

    private static UiPageSchema BuildSchema()
    {
        var sections = new List<UiSection>();

        // 缺少剪贴板工具、桌面不允许后台读取剪贴板、缺少运行依赖等问题（Windows 上通常没有）：
        // 弹出为页面中央的浮层，用户关闭后本次运行不再显示（内容变化时再弹出），页面上不常驻
        var platformItems = new List<UiItem>();
        if (_clipboard?.Capabilities is { HasAttention: true } caps)
        {
            platformItems.AddRange(caps.GetAlerts()
                .Select((alert, i) => new UiItem { Key = $"clipboard_issue_{i}", Type = "alert", Label = alert.Title, Severity = alert.Severity, Value = J(alert.Message) }));
            if (caps.CanRetry)
            {
                platformItems.Add(new UiItem { Key = "btn_clipboard_retry", Type = "button", Label = Tr("重新检测", "Check again") });
            }
        }
        AddDependencyItems(platformItems);
        if (platformItems.Count > 0 && Issues.Show(new UiSection { Id = "platform", Title = Tr("系统支持", "System support"), Items = platformItems }) is { } issues)
        {
            sections.Add(issues);
        }

        bool clearInHeader = UseIcons;
        bool clearInTitleBar = UseTitleBar && !clearInHeader;
        var clearButton = new UiItem
        {
            Key = "btn_clear",
            Type = "button",
            Label = Tr("清空历史", "Clear history"),
            Icon = UseTitleBar ? UiIconNames.Trash : null
        };

        // 顶部操作与旧宿主的状态行
        sections.Add(new UiSection
        {
            Id = "overview",
            Layout = UseTitleBar ? "title" : null,
            Compact = true,
            Items =
            [
                .. UseTitleBar ? Array.Empty<UiItem>() : [new UiItem { Key = "status", Type = "status", Value = J(string.Empty) }],
                // 旧主程序的“最近动态”；支持通知时临时反馈改为顶栏通知，这里不再占位
                .. NotifyMode ? Array.Empty<UiItem>() : [new UiItem { Key = "activity", Type = "status", Value = J(string.Empty) }],
                .. UseIcons ? [new UiItem { Key = "btn_toggle", Type = "icon_button", Icon = UiIconNames.Power, Severity = ToggleSeverity, Label = ToggleLabel }] : Array.Empty<UiItem>(),
                // 还没有共享设备时设备表是主要内容、常驻页面，不显示“管理设备”（不让按钮改变页面布局）
                // 主程序支持图标按钮时“管理设备”显示为电脑图标
                .. !UseTitleBar && HasActivePairs()
                    ? [_host?.HasUiFeature(UiFeatures.SectionHeader) == true
                        ? DevicesPanel.ToggleIconButton(UiIconNames.Monitor, keepLabel: true)
                        : DevicesPanel.ToggleButton(_host?.HasUiFeature(UiFeatures.Overlay) == true)]
                    : Array.Empty<UiItem>(),
                // 主程序支持图标按钮时“同步设置”显示为齿轮图标（悬停显示文字）
                _host?.HasUiFeature(UiFeatures.SectionHeader) == true ? SettingsPanel.ToggleIconButton(UiIconNames.Settings, keepLabel: true) : SettingsPanel.ToggleButton(_host?.HasUiFeature(UiFeatures.Overlay) == true),
                .. clearInTitleBar ? [clearButton] : Array.Empty<UiItem>()
            ]
        });

        Volatile.Write(ref _lastPaired, HasActivePairs() ? 1 : 0);
        if (DevicesPanel.Expanded || (!UseTitleBar && !HasActivePairs()))
        {
            sections.Add(new UiSection
            {
                Id = "devices",
                Title = Tr("接收剪贴板", "Receive clipboard content"),
                // 已有共享设备时弹出为浮层；还没有共享任何设备时设备表是主要内容，留在页面中
                Overlay = UseTitleBar || HasActivePairs() ? DevicesPanel.ToggleKey : null,
                Items =
                [
                    new UiItem
                    {
                        Key = "devices_table",
                        Type = "table",
                        Placeholder = Tr("完全信任的网络中暂未发现其他剪贴板共享设备", "No other Clipboard Share devices on fully trusted networks"),
                        Columns =
                        [
                            new() { Key = "name", Label = Tr("设备", "Device") },
                            new() { Key = "network", Label = Tr("所属网络", "Network") },
                            new() { Key = "state", Label = Tr("状态", "Status"), TooltipKey = UseTitleBar ? "state_detail" : null }
                        ],
                        RowActions =
                        [
                            new() { Id = "accept", Label = Tr("开启接收", "Allow receiving"), WhenKey = "accepted", WhenEquals = J(false) },
                            new() { Id = "reject", Label = Tr("关闭接收", "Stop receiving"), WhenKey = "accepted", WhenEquals = J(true) }
                        ],
                        Rows = []
                    }
                ]
            });
        }

        var settingsItems = new List<UiItem>
        {
                new UiItem
                {
                    Key = "ttl", Type = "select", Label = Tr("自动清除", "Auto clear"),
                    Subtitle = Tr("按复制时间计算，不限条数；历史不写入磁盘", "Counted from when it was copied, no item limit. History is never written to disk"),
                    Value = J(_settings.TtlMinutes),
                    Options = TtlOptions.Select(m => Option(m == 0 ? Tr("从不清除", "Never") : Tr($"复制 {TtlText(m)}后", $"{TtlText(m)} after copying"), m)).ToList()
                },
                new UiItem
                {
                    Key = "sync_images", Type = "switch", Label = Tr("接收图片", "Receive images"),
                    Subtitle = Tr("只影响已允许接收的设备，单张上限 20 MB。关闭后仍会发送本机复制的图片。", "Applies to allowed devices only. Up to 20 MB per image. Images you copy are still sent."),
                    Value = J(_settings.SyncImages)
                },
                new UiItem
                {
                    Key = "auto_write", Type = "switch", Label = Tr("写入剪贴板", "Write to clipboard"),
                    Subtitle = UseCardClick
                        ? Tr("收到其他设备复制的内容后直接替换本机剪贴板；关闭后只加入历史，需要时点击卡片复制", "Content copied on other devices replaces this device's clipboard right away. When off, it's only added to history; click a card to copy it")
                        : Tr("收到其他设备复制的内容后直接替换本机剪贴板；关闭后只加入历史，需要时点“复制”", "Content copied on other devices replaces this device's clipboard right away. When off, it's only added to history; click \"Copy\" when you need it"),
                    Value = J(_settings.AutoWrite)
                }
        };
        if (!UseIcons)
        {
            // 旧主程序没有图标按钮：同步开关仍放在同步设置里
            settingsItems.Insert(0, new UiItem
            {
                Key = "sync_enabled", Type = "switch", Label = Tr("接收剪贴板", "Receive clipboard content"),
                Subtitle = ReceiveHint,
                Value = J(_settings.Receive.AnyEnabled)
            });
        }
        if (SettingsPanel.Expanded)
        {
            // 主程序 2.0.6 起弹出为浮层（锚在“同步设置”按钮下方），不推动下面的剪贴板历史；旧主程序照常显示在页面中
            sections.Add(new UiSection { Id = "settings", Title = Tr("同步设置", "Sync settings"), Items = settingsItems, Overlay = SettingsPanel.ToggleKey });
        }

        sections.Add(new UiSection
        {
            Id = "history",
            Title = Tr("剪贴板历史", "Clipboard history"),
            // 主程序 2.0.6 起占满剩余高度、历史在卡片内滚动，上面的状态栏不随之滚走；旧主程序忽略
            Fill = true,
            HeaderItems = clearInHeader ? [clearButton] : null,
            Items =
            [
                new UiItem
                {
                    Key = "history",
                    Type = "card_list",
                    CardAction = UseCardClick ? "copy" : null,
                    Placeholder = Tr("暂无记录，复制文字或图片后会显示在这里", "Nothing here yet. Text and images you copy will show up here"),
                    RowActions = UseCardClick
                        ? [new() { Id = "delete", Label = Tr("删除", "Delete"), Icon = UiIconNames.Trash, Style = UiItemStyles.Icon }]
                        : [
                            // 主程序 2.2.8 起只显示图标（文字作悬停提示），旧主程序显示文字
                            new() { Id = "copy", Label = Tr("复制", "Copy"), Icon = UiIconNames.Copy, Style = UiItemStyles.Icon },
                            new() { Id = "delete", Label = Tr("删除", "Delete"), Icon = UiIconNames.Trash, Style = UiItemStyles.Icon }
                        ],
                    Value = J(new { legend = Array.Empty<object>(), cards = Array.Empty<object>() })
                },
                .. clearInHeader || clearInTitleBar ? Array.Empty<UiItem>() : [clearButton]
            ]
        });

        return new UiPageSchema
        {
            Sections = sections,
            NetworkAction = UseTitleBar
                ? new UiItem { Key = DevicesPanel.ToggleKey, Type = "icon_button", Label = Tr("管理设备", "Manage devices"), Icon = UiIconNames.Monitor, Value = J(DeviceButtonValue(_node)) }
                : null
        };
    }

    private static JsonElement J<T>(T value) => UiValues.Json(value);

    private static UiSelectOption Option<T>(string label, T value) => UiValues.Option(label, value);

    // ---------------- 工具方法 ----------------

    private static string LoadOrCreateDeviceId()
    {
        var identity = _store.Load<DeviceIdentity>("identity.json");
        if (identity is not null && ClipProtocol.IsValidDeviceId(identity.DeviceId)) return identity.DeviceId;
        identity = new DeviceIdentity { DeviceId = Guid.NewGuid().ToString("N") };
        _store.Save("identity.json", identity);
        return identity.DeviceId;
    }

    private sealed class DeviceIdentity
    {
        public string DeviceId { get; set; } = string.Empty;
    }

    private sealed class ClipSettings
    {
        public ReceivePolicy Receive { get; set; } = new();
        /// <summary>复制后多少分钟清除，0 表示不清除。</summary>
        public int TtlMinutes { get; set; } = 60;
        public bool SyncImages { get; set; } = true;
        public bool AutoWrite { get; set; } = true;

        public TimeSpan? Ttl => TtlMinutes > 0 ? TimeSpan.FromMinutes(TtlMinutes) : null;

        public void Normalize()
        {
            Receive ??= new();
            if (!TtlOptions.Contains(TtlMinutes)) TtlMinutes = 60;
        }
    }
}
