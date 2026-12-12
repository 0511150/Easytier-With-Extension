using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using MouseShare.Engine;
using MouseShare.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare;

internal static partial class Program
{
    private const string MainMenuId = "main";
    private const int MaintenanceIntervalMs = 2000;
    /// <summary>界面刷新间隔（同时是排列图上光标位置的刷新频率，约 16 次/秒）。</summary>
    private const int UiIntervalMs = 60;
    /// <summary>id 较大的一方等对方先连；对方迟迟没连上时再主动连接（例如对方的入站连接被防火墙拦截）。</summary>
    private const int FallbackDialDelayMs = 6000;

    private static readonly int[] ScalePercents = [100, 125, 150, 175, 200, 225, 250, 300];
    private static readonly object StateLock = new();
    private static readonly object ConnectLock = new();

    private static JsonFileStore _store = null!;
    private static ShareSettings _settings = new();
    private static List<PairedPeer> _peers = [];
    private static LayoutDoc _doc = new();

    private static PluginHost? _host;
    private static IMouseSharePlatform _platform = null!;
    private static volatile PlatformCapability _capability = PlatformCapability.Full;
    private static PeerHub? _hub;
    private static InputEngine? _engine;
    private static List<HostNetworkStatus> _networks = [];
    private static List<ServicePeerInfo> _servicePeers = [];
    private static readonly HashSet<string> Pairing = new(StringComparer.Ordinal);
    /// <summary>上次自动发起添加的时间（TickCount64，受 StateLock 保护）：失败后隔 <see cref="PairRetryMs"/> 再试。</summary>
    private static readonly Dictionary<string, long> PairAttemptAt = new(StringComparer.Ordinal);
    /// <summary>自动添加失败的原因（设备列表里显示，受 StateLock 保护）。</summary>
    private static readonly Dictionary<string, string> PairFailures = new(StringComparer.Ordinal);
    private const int PairRetryMs = 30_000;
    private static readonly Dictionary<string, long> OnlineSince = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> DialAttempts = new(StringComparer.Ordinal);

    private static string? _selected;
    /// <summary>上次提交的 schema 的结构（面板是否显示、是否显示英寸输入框等），变化时才重建页面。</summary>
    private static string _schemaShape = string.Empty;
    private static readonly MonitorPanelState MonitorPanel = new();
    /// <summary>设备表：默认收起，只在顶部显示一行状态；还没有配对设备时默认展开。</summary>
    private static readonly CollapsiblePanel DevicesPanel = new("btn_devices");
    private static PointerPosition? _lastPointer;
    private static (string Text, long Until)? _notice;
    /// <summary>临时反馈（连接宿主后创建）：主程序支持时为顶栏通知，否则接在顶部状态行后面显示 8 秒。</summary>
    private static PluginNotifier? _notices;
    /// <summary>系统支持 / 运行依赖的问题：弹出一次的浮层，不在页面上常驻。</summary>
    private static readonly NoticeOverlay Issues = new();
    private static bool _hooksWanted;

    private static int _dirty;
    private const int DirtyStatus = 1, DirtyLayout = 2, DirtyDevices = 4, DirtyMonitor = 8;

    private static string LocalId => _settings.DeviceId;

    public static async Task Main(string[] args)
    {
        // 最先创建平台实现：Windows 在这里把进程设为 Per-Monitor V2 DPI 感知（钩子、SetCursorPos 与显示器枚举都依赖物理像素）
        _platform = MouseSharePlatform.Create();
        _capability = SafeProbeCapability();

        var launch = PluginLaunchArgs.Parse(args, "mouse-share");
        _store = new JsonFileStore(launch.DataDirectory, StateLock);
        LoadState();
        DevicesPanel.SetExpanded(false); // 没有配对设备时设备表照常显示在页面中，“管理设备”只用于打开浮层

        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                _networks = ev.Networks;
                ApplyBindings();
                EnforceTrust();
                AutoPairTrusted();
                MarkDirty(DirtyStatus | DirtyDevices);
                return Task.CompletedTask;
            },
            DiscoveryUpdated = ev =>
            {
                _servicePeers = ev.ServicePeers;
                ConnectPeers();
                AutoPairTrusted();
                MarkDirty(DirtyDevices | DirtyStatus);
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MainMenuId, HandleUiActionAsync)
        });
        await _host.ConnectAsync();
        _notices = new PluginNotifier(_host, (text, _) => SetLegacyNotice(text));
        _networks = await _host.GetNetworksAsync();
        RefreshLocalMonitors();
        _deps = await Task.Run(CheckDependencies);

        // 2.1.0 起只在完全信任的网络中共享：其中的设备自动互相添加（不询问），本机在“设备”里选择接受哪些设备
        _hub = new PeerHub(LocalId, LocalName, GetKey)
        {
            PairDecider = (remote, _) => HostNetworks.IsTrustedAddress(_networks, remote) ? PairRequestDecision.AutoAccept : PairRequestDecision.SilentReject,
            Allowed = IsAllowed,
            Paired = OnPairedByRemote,
            RemoteUnpaired = id => RemovePeer(id, notify: false)
        };
        _hub.SessionOpened += OnSessionOpened;
        _hub.SessionClosed += OnSessionClosed;
        _hub.MessageReceived += OnPeerMessage;
        // 统一端口网关（先登记网关，再登记发现）；过渡期或宿主不支持网关时仍在虚拟 IP 上监听旧端口
        if (_host.SupportsGateway)
        {
            try
            {
                _hub.AttachGateway(await GatewayTcpListener.StartAsync(_host, Protocol.ServiceName));
                _hub.LegacyListening = PortGatewayProtocol.LegacyPortsEnabled;
            }
            catch
            {
            }
        }
        ApplyBindings();

        _engine = new InputEngine(_platform.Capture, _platform.Injector, OperatingSystem.IsMacOS() ? _platform.Overlay : new HostIdentifyOverlay(() => _host, _platform.Overlay), (id, frame) => _hub.Send(id, frame));
        // 设备表里的“关系”（正在控制它 / 它正在控制本机）随控制状态变化
        _engine.StateChanged += () => MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices);
        _engine.SetEnabled(_settings.Enabled);
        _platform.Displays.DisplaysChanged += OnDisplaysChanged;
        RebuildSnapshot();

        await _host.SetSchemaAsync(MainMenuId, BuildSchema());
        await _host.RegisterDiscoveryAsync(Protocol.DefaultPort, new { v = Protocol.Version, id = LocalId });
        _servicePeers = await _host.GetServicePeersAsync();
        AutoPairTrusted();

        MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices | DirtyMonitor);
        _ = Task.Run(UiLoopAsync);
        _ = Task.Run(MaintenanceLoopAsync);

        await _host.Exited;

        _platform.Displays.DisplaysChanged -= OnDisplaysChanged;
        _engine.Dispose();
        _platform.Dispose();
        await _hub.DisposeAsync();
        await _host.DisposeAsync();
    }

    private static async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        if (Issues.TryHandleAction(ev.Key, ev.Action))
        {
            await Quietly.RunAsync(RebuildSchemaAsync);
            return;
        }
        // 设备浮层被点外面或 Esc 关闭（主程序 2.0.6 起）
        if (ev.Key == "devices_section" && ev.Action == UiOverlay.DismissAction)
        {
            if (DevicesPanel.SetExpanded(false)) await Quietly.RunAsync(RebuildSchemaAsync);
            return;
        }
        if (DevicesPanel.TryHandleAction(ev.Key))
        {
            await Quietly.RunAsync(RebuildSchemaAsync);
            return;
        }
        switch (ev.Key)
        {
            case "layout" when ev.Action == "edge_scale" && ev.Value is { ValueKind: JsonValueKind.Object } v:
                if (v.TryGetProperty("follower", out var follower) && follower.ValueKind == JsonValueKind.String &&
                    v.TryGetProperty("leader", out var leader) && leader.ValueKind == JsonValueKind.String &&
                    v.TryGetProperty("axis", out var axis) && axis.ValueKind == JsonValueKind.String &&
                    v.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    bool applied;
                    lock (StateLock)
                    {
                        applied = EdgeFollow.Set(_doc, KnownIds(), follower.GetString()!, leader.GetString()!, axis.GetString()!, enabled.GetBoolean());
                    }
                    if (applied) CommitLayoutChange();
                    else SetNotice(Tr("无法按此连接缩放，请检查屏幕是否相接或与其他屏幕重叠", "Cannot match this edge. Check the connection and other screens for overlap."));
                }
                break;
            case "layout" when ev.Action == "select" && ev.Value is { ValueKind: JsonValueKind.String } v:
                _selected = v.GetString();
                // 旧主程序不回传右键：左键选中即显示该显示器的设置
                MonitorPanel.OnSelect(HostSupportsContext);
                await AfterSelectionChangedAsync();
                break;
            case "layout" when ev.Action == "context" && ev.Value is { ValueKind: JsonValueKind.String } v:
                _selected = v.GetString();
                MonitorPanel.OnContext();
                await AfterSelectionChangedAsync();
                break;
            case "layout" when ev.Action == "menu" && ev.Value is { ValueKind: JsonValueKind.Object } v
                && v.TryGetProperty("screen", out var menuScreen) && menuScreen.ValueKind == JsonValueKind.String
                && v.TryGetProperty("item", out var menuItem) && menuItem.ValueKind == JsonValueKind.String:
                _selected = menuScreen.GetString();
                if (MonitorMenu.TryParse(menuItem.GetString(), out var menuScale, out var menuInches))
                {
                    if (menuScale is not null) SetScale(menuScale);
                    else if (menuInches is { } inches) SetInches(inches);
                }
                await AfterSelectionChangedAsync();
                break;
            case "btn_monitor_done":
            case "monitor" when ev.Action == UiOverlay.DismissAction:
                MonitorPanel.Close();
                await AfterSelectionChangedAsync();
                break;
            case "layout" when ev.Action == "move" && ev.Value is { ValueKind: JsonValueKind.Object } v:
                MoveDevice(v);
                break;
            case "mon_scale" when ev.Value is { ValueKind: JsonValueKind.String } v:
                SetScale(v.GetString() ?? MonitorSetting.ModeAuto);
                await AfterSelectionChangedAsync();
                break;
            case "mon_inches" when ev.Value is { ValueKind: JsonValueKind.Number } v:
                SetInches(v.GetDouble());
                await AfterSelectionChangedAsync();
                break;
            case "devices" when ev.Action is "accept" or "reject" && !string.IsNullOrEmpty(ev.RowId):
                SetAccepted(ev.RowId, ev.Action == "accept");
                break;
            case "btn_identify":
                Identify();
                break;
            case "btn_toggle":
                lock (StateLock) _settings.Enabled = !_settings.Enabled;
                _store.Save("settings.json", _settings);
                _engine?.SetEnabled(_settings.Enabled);
                UpdateHooks();
                MarkDirty(DirtyStatus | DirtyLayout);
                break;
            case DepsInstallKey:
                _ = Task.Run(InstallDependenciesAsync);
                break;
            case "btn_platform_fix":
                try { _platform.TryFixCapability(); } catch { }
                await RefreshCapabilityAsync();
                break;
        }
    }

    // ---------------- 信任网络与接受的设备 ----------------

    /// <summary>本机有正在运行、完全信任的网络（没有时共享鼠标不可用）。</summary>
    private static bool AnyTrustedNetwork => _networks.Any(n => n.Running && n.Trusted);

    private static bool IsBlocked(string id)
    {
        lock (StateLock) return _settings.Blocked.Any(b => b.Id == id);
    }

    /// <summary>连接 / 配对是否允许：来源在本机完全信任的网络中，且本机接受该设备。</summary>
    private static bool IsAllowed(IPAddress remote, string id) => HostNetworks.IsTrustedAddress(_networks, remote) && !IsBlocked(id);

    /// <summary>信任的网络变化后：断开来源已不在信任网络中的连接。</summary>
    private static void EnforceTrust() =>
        _hub?.DisconnectWhere(s => s.Remote?.Address is not { } a || !IsAllowed(a, s.PeerId));

    /// <summary>接受 / 不接受某台设备：不接受时移除它（通知对方），接受时立即自动添加；不需要对方同意。</summary>
    private static void SetAccepted(string id, bool accepted)
    {
        string name;
        lock (StateLock)
        {
            bool blocked = _settings.Blocked.Any(b => b.Id == id);
            if (accepted != blocked) return;
            name = _peers.FirstOrDefault(p => p.Id == id)?.Name ?? _servicePeers.FirstOrDefault(s => MetaId(s) == id)?.Hostname
                ?? _settings.Blocked.FirstOrDefault(b => b.Id == id)?.Name ?? "设备";
            if (accepted) _settings.Blocked.RemoveAll(b => b.Id == id);
            else _settings.Blocked.Add(new BlockedPeer { Id = id, Name = name });
            PairAttemptAt.Remove(id);
            PairFailures.Remove(id);
        }
        _store.Save("settings.json", _settings);
        if (accepted) AutoPairTrusted();
        else RemovePeer(id, notify: true);
        SetNotice(accepted ? Tr($"已接受 {name}", $"Accepted {name}") : Tr($"已不再接受 {name}", $"No longer accepting {name}"));
        MarkDirty(DirtyDevices | DirtyStatus);
    }

    /// <summary>
    /// 信任网络中尚未添加、本机接受的同插件设备：自动发起添加（对方信任该网络且接受本机时直接成功）；
    /// 失败后隔 30 秒再试，原因显示在设备列表里。
    /// </summary>
    private static void AutoPairTrusted()
    {
        if (_hub is null) return;
        long now = Environment.TickCount64;
        foreach (var sp in _servicePeers)
        {
            if (MetaId(sp) is not { } id || id == LocalId || MetaVersion(sp) != Protocol.Version) continue;
            if (!IPAddress.TryParse(sp.Ipv4, out var remote) || !IsAllowed(remote, id)) continue;
            lock (StateLock)
            {
                if (_peers.Any(p => p.Id == id) || Pairing.Contains(id)) continue;
                if (PairAttemptAt.TryGetValue(id, out var at) && now - at < PairRetryMs) continue;
                PairAttemptAt[id] = now;
            }
            StartPairing(id);
        }
    }

    private static void StartPairing(string deviceId)
    {
        var target = FindServicePeer(deviceId);
        if (target is null || !IPAddress.TryParse(target.Ipv4, out var ip)) return;
        lock (StateLock)
        {
            if (_peers.Any(p => p.Id == deviceId) || !Pairing.Add(deviceId)) return;
        }
        MarkDirty(DirtyDevices | DirtyStatus);

        var key = RandomNumberGenerator.GetBytes(Protocol.KeyBytes);
        var endpoint = new IPEndPoint(ip, PortGatewayClient.ResolvePort(target, Protocol.DefaultPort));
        string? service = PortGatewayClient.ResolveService(target, Protocol.ServiceName);
        _ = Task.Run(async () =>
        {
            var (outcome, name) = await _hub!.RequestPairAsync(deviceId, endpoint, key, CancellationToken.None, auto: true, service);
            string displayName = string.IsNullOrWhiteSpace(name) ? target.Hostname : name;
            lock (StateLock)
            {
                Pairing.Remove(deviceId);
                if (outcome == PairOutcome.Accepted) PairFailures.Remove(deviceId);
                else PairFailures[deviceId] = outcome == PairOutcome.Rejected
                    ? Tr("对方没有信任该网络或没有接受本机", "The other device doesn't trust this network or doesn't accept this device")
                    : Tr("无法连接", "Can't connect");
            }
            if (outcome == PairOutcome.Accepted)
            {
                AddPeer(deviceId, displayName, key, needsPlacement: true);
                _hub.Connect(deviceId, endpoint, service);
            }
            MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout);
        });
    }

    private static void OnPairedByRemote(string id, string name, byte[] key) =>
        AddPeer(id, string.IsNullOrWhiteSpace(name) ? "设备" : name.Trim(), key, needsPlacement: false);

    private static void AddPeer(string id, string name, byte[] key, bool needsPlacement)
    {
        lock (StateLock)
        {
            _peers.RemoveAll(p => p.Id == id);
            _peers.Add(new PairedPeer { Id = id, Name = name, Key = Convert.ToBase64String(key), NeedsPlacement = needsPlacement });
        }
        _store.Save("peers.json", _peers);
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout);
    }

    private static void RemovePeer(string id, bool notify)
    {
        bool removed;
        lock (StateLock)
        {
            removed = _peers.RemoveAll(p => p.Id == id) > 0;
            _doc.Devices.Remove(id);
            if (_selected?.StartsWith(id + "|", StringComparison.Ordinal) == true) _selected = null;
        }
        if (!removed) return;
        _store.Save("peers.json", _peers);
        SaveDoc();

        if (notify && _hub!.Send(id, Protocol.Frame(MsgType.Unpair)))
        {
            // 留一点时间把通知发出去再断开
            _ = Task.Delay(500).ContinueWith(_ => _hub.Disconnect(id));
        }
        else
        {
            _hub!.Disconnect(id);
        }
        _engine?.PeerLost(id);
        RebuildSnapshot();
        UpdateHooks();
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout | DirtyMonitor);
    }

    private static byte[]? GetKey(string id)
    {
        lock (StateLock)
        {
            var p = _peers.FirstOrDefault(x => x.Id == id);
            if (p is null) return null;
            try { return Convert.FromBase64String(p.Key); }
            catch (FormatException) { return null; }
        }
    }

    // ---------------- 连接 ----------------

    private static void OnSessionOpened(PeerSession session)
    {
        session.Send(DocFrame());
        lock (ConnectLock) DialAttempts.Remove(session.PeerId);
        RebuildSnapshot();
        UpdateHooks();
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout);
    }

    private static void OnSessionClosed(PeerSession session)
    {
        _engine?.PeerLost(session.PeerId);
        RebuildSnapshot();
        UpdateHooks();
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout);
    }

    private static void OnPeerMessage(PeerSession session, MsgType type, byte[] payload)
    {
        switch (type)
        {
            case MsgType.Layout:
                OnLayoutReceived(session.PeerId, payload);
                break;
            case MsgType.Unpair:
                RemovePeer(session.PeerId, notify: false);
                break;
            case MsgType.Identify:
                if (Protocol.ParseJson<IdentifyMsg>(payload) is { } msg) _engine?.ShowIdentify(msg.Numbers);
                break;
            default:
                _engine?.HandleRemote(session.PeerId, type, payload);
                break;
        }
    }

    private static void OnLayoutReceived(string from, byte[] payload)
    {
        var incoming = Protocol.ParseJson<LayoutDoc>(payload);
        if (incoming is null) return;

        bool changed, placed = false;
        lock (StateLock)
        {
            var known = KnownIds().ToHashSet(StringComparer.Ordinal);
            // 本机显示器只以自己枚举的为准
            incoming.Devices.Remove(LocalId, out var mine);
            changed = _doc.Merge(incoming, known);
            if (mine is not null && _doc.Devices.TryGetValue(LocalId, out var self) && mine.Rev > self.Rev)
            {
                self.X = mine.X;
                self.Y = mine.Y;
                self.Rev = mine.Rev;
                self.Settings = mine.Clone().Settings;
                changed = true;
            }

            // 本机发起配对的新设备：收到它的显示器后放到本机右侧
            var peer = _peers.FirstOrDefault(p => p.Id == from);
            if (peer is { NeedsPlacement: true } && _doc.Devices.TryGetValue(from, out var entry) && entry.Monitors.Count > 0)
            {
                var (x, y) = Geometry.PlaceToRight(_doc, KnownIds(), from, LocalId);
                entry.X = x;
                entry.Y = y;
                entry.Rev = _doc.NextRev();
                peer.NeedsPlacement = false;
                placed = changed = true;
            }
        }

        if (placed) _store.Save("peers.json", _peers);
        if (!changed) return;
        SaveDoc();
        if (placed) _hub?.Broadcast(DocFrame());
        RebuildSnapshot();
        MarkDirty(DirtyLayout | DirtyMonitor);
    }

    private static void ApplyBindings()
    {
        _hub?.SetBindAddresses(HostNetworks.RunningAddresses(_networks));
    }

    private static async Task MaintenanceLoopAsync()
    {
        while (!_host!.Exited.IsCompleted)
        {
            try
            {
                RefreshLocalMonitors();
                ConnectPeers();
                AutoPairTrusted(); // 失败的自动添加隔 30 秒重试
                UpdateHooks();
                await RefreshCapabilityAsync();
                if (_notice is { } n && Environment.TickCount64 > n.Until)
                {
                    _notice = null;
                    MarkDirty(DirtyStatus);
                }
            }
            catch
            {
            }
            await Task.WhenAny(_host!.Exited, Task.Delay(MaintenanceIntervalMs));
        }
    }

    private static void OnDisplaysChanged()
    {
        try { RefreshLocalMonitors(); } catch { }
    }

    // ---------------- 平台能力 ----------------

    private static PlatformCapability SafeProbeCapability()
    {
        try
        {
            return _platform.ProbeCapability();
        }
        catch (Exception ex)
        {
            return PlatformCapability.Unsupported(Tr("无法检测系统支持情况", "Can't check system support"), ex.Message);
        }
    }

    /// <summary>重新检测平台能力（权限可能在运行中被授予或撤销），变化时重建界面并重试开启监听。</summary>
    private static async Task RefreshCapabilityAsync()
    {
        var next = SafeProbeCapability();
        if (next.Signature == _capability.Signature) return;
        _capability = next;
        _engine?.RefreshListening();
        await Quietly.RunAsync(RebuildSchemaAsync);
    }

    /// <summary>连接在线但尚未连上的已配对设备。</summary>
    private static void ConnectPeers()
    {
        var hub = _hub;
        if (hub is null) return;
        List<PairedPeer> peers;
        lock (StateLock) peers = [.. _peers];
        long now = Environment.TickCount64;

        lock (ConnectLock)
        foreach (var peer in peers)
        {
            if (hub.IsConnected(peer.Id))
            {
                OnlineSince.Remove(peer.Id);
                continue;
            }
            // 只连接本机完全信任的网络中、本机接受的设备
            var candidates = IsBlocked(peer.Id) ? [] : ServicePeersOf(peer.Id).Where(sp => HostNetworks.IsTrustedNetwork(_networks, sp.NetworkId)).ToList();
            if (candidates.Count == 0)
            {
                OnlineSince.Remove(peer.Id);
                continue;
            }
            if (!OnlineSince.TryGetValue(peer.Id, out var since)) OnlineSince[peer.Id] = since = now;
            bool mineToDial = string.CompareOrdinal(LocalId, peer.Id) < 0 || now - since > FallbackDialDelayMs;
            if (!mineToDial) continue;

            // 多个网络都能到达时轮流尝试
            int attempt = DialAttempts.GetValueOrDefault(peer.Id);
            DialAttempts[peer.Id] = attempt + 1;
            var sp = candidates[attempt % candidates.Count];
            if (IPAddress.TryParse(sp.Ipv4, out var ip))
            {
                hub.Connect(peer.Id, new IPEndPoint(ip, PortGatewayClient.ResolvePort(sp, Protocol.DefaultPort)), PortGatewayClient.ResolveService(sp, Protocol.ServiceName));
            }
        }
    }

    private static void UpdateHooks()
    {
        lock (ConnectLock)
        {
            bool want = _settings.Enabled && (_hub?.ConnectedIds.Count ?? 0) > 0;
            if (want == _hooksWanted) return;
            _hooksWanted = want;
            _engine?.SetListening(want);
        }
    }

    // ---------------- 排列 ----------------

    private static string LocalName() => HostNetworks.LocalName(_networks);

    /// <summary>本机与已配对设备（排列中需要显示的设备），本机在前，其余按添加顺序。</summary>
    private static List<string> KnownIds()
    {
        var ids = new List<string> { LocalId };
        ids.AddRange(_peers.Select(p => p.Id));
        return ids;
    }

    private static void RefreshLocalMonitors()
    {
        var monitors = DisplayMath.ToMonitorInfos(_platform.Displays.GetDisplays());
        if (monitors.Count == 0) return;
        string name = LocalName();
        bool changed;
        lock (StateLock)
        {
            if (!_doc.Devices.TryGetValue(LocalId, out var self))
            {
                self = new DeviceEntry { Rev = _doc.NextRev() };
                _doc.Devices[LocalId] = self;
            }
            changed = self.Name != name || self.Monitors.Count != monitors.Count ||
                      self.Monitors.Zip(monitors).Any(p => !p.First.SameGeometry(p.Second));
            if (changed)
            {
                self.Name = name;
                self.Monitors = monitors;
                self.MRev = _doc.NextRev();
                EdgeFollow.Refresh(_doc, KnownIds(), LocalId);
            }
        }
        if (!changed) return;
        SaveDoc();
        _hub?.Broadcast(DocFrame());
        RebuildSnapshot();
        MarkDirty(DirtyLayout | DirtyMonitor);
    }

    private static void RebuildSnapshot()
    {
        var engine = _engine;
        if (engine is null) return;
        List<PlacedMonitor> placed;
        lock (StateLock)
        {
            var online = KnownIds().Where(id => id == LocalId || (_hub?.IsConnected(id) ?? false));
            placed = Geometry.PlaceAll(_doc, online);
        }
        engine.UpdateSnapshot(new LayoutSnapshot(LocalId, placed));
    }

    private static void MoveDevice(JsonElement v)
    {
        if (!v.TryGetProperty("group", out var g) || g.GetString() is not { } id) return;
        double dx = v.TryGetProperty("dx", out var x) && x.TryGetDouble(out var dxv) ? dxv : 0;
        double dy = v.TryGetProperty("dy", out var y) && y.TryGetDouble(out var dyv) ? dyv : 0;
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return;

        lock (StateLock)
        {
            if (!_doc.Devices.TryGetValue(id, out var entry)) return;
            EdgeFollow.Detach(_doc, id);
            entry.X = Math.Round(entry.X + dx, 2);
            entry.Y = Math.Round(entry.Y + dy, 2);
            entry.Rev = _doc.NextRev();
        }
        CommitLayoutChange();
    }

    private static void SetScale(string value)
    {
        lock (StateLock)
        {
            if (!TrySelected(out var entry, out var mon)) return;
            var setting = entry.SettingFor(mon.Id).Clone();
            if (value == MonitorSetting.ModeSize)
            {
                setting.Mode = MonitorSetting.ModeSize;
                if (setting.Inches < 3) setting.Inches = Geometry.DefaultInches(mon);
            }
            else if (int.TryParse(value, out int percent) && ScalePercents.Contains(percent))
            {
                setting.Mode = MonitorSetting.ModeScale;
                setting.ScalePercent = percent;
            }
            else
            {
                setting.Mode = MonitorSetting.ModeAuto;
            }
            setting.Follow = null;
            entry.Settings[mon.Id] = setting;
            entry.Rev = _doc.NextRev();
            ResolvePosition(SelectedDevice()!);
            EdgeFollow.Refresh(_doc, KnownIds(), SelectedDevice()!);
        }
        CommitLayoutChange();
    }

    private static void SetInches(double inches)
    {
        if (!double.IsFinite(inches)) return;
        lock (StateLock)
        {
            if (!TrySelected(out var entry, out var mon)) return;
            var setting = entry.SettingFor(mon.Id).Clone();
            setting.Mode = MonitorSetting.ModeSize;
            setting.Inches = Math.Round(Math.Clamp(inches, 5, 150), 1);
            setting.Follow = null;
            entry.Settings[mon.Id] = setting;
            entry.Rev = _doc.NextRev();
            ResolvePosition(SelectedDevice()!);
            EdgeFollow.Refresh(_doc, KnownIds(), SelectedDevice()!);
        }
        CommitLayoutChange();
    }

    /// <summary>显示器大小变化后，保证该设备仍与其他设备相接且不重叠。调用方持有 StateLock。</summary>
    private static void ResolvePosition(string deviceId)
    {
        var all = Geometry.PlaceAll(_doc, KnownIds());
        var mine = all.Where(m => m.DeviceId == deviceId).ToList();
        var others = all.Where(m => m.DeviceId != deviceId).ToList();
        var (dx, dy) = Geometry.Resolve(mine, others);
        if (dx == 0 && dy == 0) return;
        var entry = _doc.Devices[deviceId];
        entry.X = Math.Round(entry.X + dx, 2);
        entry.Y = Math.Round(entry.Y + dy, 2);
    }

    private static void CommitLayoutChange()
    {
        SaveDoc();
        _hub?.Broadcast(DocFrame());
        RebuildSnapshot();
        MarkDirty(DirtyLayout | DirtyMonitor);
    }

    private static byte[] DocFrame()
    {
        lock (StateLock) return Protocol.JsonFrame(MsgType.Layout, _doc);
    }

    /// <summary>编号：本机显示器在前（主显示器为 1），其余设备按添加顺序，组内从左到右、从上到下。</summary>
    private static List<(PlacedMonitor Monitor, string Number)> Numbered()
    {
        var list = new List<(PlacedMonitor, string)>();
        int n = 1;
        foreach (var id in KnownIds())
        {
            if (!_doc.Devices.TryGetValue(id, out var entry)) continue;
            foreach (var m in Geometry.PlaceDevice(id, entry).OrderByDescending(m => m.Primary).ThenBy(m => m.Layout.X).ThenBy(m => m.Layout.Y))
            {
                list.Add((m, (n++).ToString()));
            }
        }
        return list;
    }

    private static void Identify()
    {
        List<(PlacedMonitor Monitor, string Number)> numbered;
        lock (StateLock) numbered = Numbered();
        foreach (var group in numbered.GroupBy(x => x.Monitor.DeviceId))
        {
            var numbers = group.ToDictionary(x => x.Monitor.MonitorId, x => x.Number, StringComparer.Ordinal);
            if (group.Key == LocalId) _engine?.ShowIdentify(numbers);
            else _hub?.Send(group.Key, Protocol.JsonFrame(MsgType.Identify, new IdentifyMsg { Numbers = numbers }));
        }
    }

    private static string? SelectedDevice() => _selected?.Split('|', 2)[0];

    /// <summary>当前选中的显示器（无效时回到本机主显示器）。调用方持有 StateLock。</summary>
    private static bool TrySelected(out DeviceEntry entry, out MonitorInfo monitor)
    {
        entry = null!;
        monitor = null!;
        var parts = _selected?.Split('|', 2);
        if (parts is { Length: 2 } && _doc.Devices.TryGetValue(parts[0], out var e) &&
            e.Monitors.FirstOrDefault(m => m.Id == parts[1]) is { } m && KnownIds().Contains(parts[0]))
        {
            entry = e;
            monitor = m;
            return true;
        }
        if (_doc.Devices.TryGetValue(LocalId, out var self) && self.Monitors.Count > 0)
        {
            var primary = self.Monitors.FirstOrDefault(x => x.Primary) ?? self.Monitors[0];
            _selected = $"{LocalId}|{primary.Id}";
            entry = self;
            monitor = primary;
            return true;
        }
        return false;
    }

    /// <summary>主程序会在排列图上右键时回传 <c>context</c>。</summary>
    private static bool HostSupportsContext => _host?.HasUiFeature(UiFeatures.ScreenLayoutContext) == true;

    /// <summary>主程序支持显示器右键菜单（2.0.2 起）：不再显示“显示器设置”一节。</summary>
    private static bool HostSupportsMenu => _host?.HasUiFeature(UiFeatures.ScreenLayoutMenu) == true;

    /// <summary>页面结构：显示器设置面板是否显示、是否显示英寸输入框、设备表是否展开。调用方持有 StateLock。</summary>
    private static string SchemaShape()
    {
        bool panel = MonitorPanel.Open && TrySelected(out _, out _);
        bool sizeMode = panel && TrySelected(out var e, out var m) && e.SettingFor(m.Id).Mode == MonitorSetting.ModeSize;
        return $"{panel}|{sizeMode}|{DevicesPanel.Expanded}|{!UseTitleBar && _peers.Count > 0}|{HostSupportsContext}";
    }

    private static async Task AfterSelectionChangedAsync()
    {
        string shape;
        lock (StateLock) shape = SchemaShape();
        if (shape != _schemaShape) await Quietly.RunAsync(RebuildSchemaAsync);
        else MarkDirty(DirtyMonitor | DirtyLayout);
    }

    // ---------------- 界面 ----------------

    private static void MarkDirty(int flags) => Interlocked.Or(ref _dirty, flags);

    /// <summary>
    /// 一次性提示：主程序支持 <c>ui.notify</c> 时弹出顶栏通知，不改变页面；否则降级为接在顶部状态行后面显示 8 秒。
    /// </summary>
    private static void SetNotice(string text, string severity = UiNotifySeverities.Info)
    {
        if (_notices is { } notices) notices.Show(text, severity);
        else SetLegacyNotice(text);
    }

    private static void SetLegacyNotice(string text)
    {
        _notice = (text, Environment.TickCount64 + 8000);
        MarkDirty(DirtyStatus);
    }

    private static async Task UiLoopAsync()
    {
        while (!_host!.Exited.IsCompleted)
        {
            // 光标精确位置：引擎每次移动都更新，这里按界面刷新频率取样
            var pointer = _engine?.Pointer;
            if (pointer != _lastPointer)
            {
                _lastPointer = pointer;
                MarkDirty(DirtyLayout);
            }
            int flags = Interlocked.Exchange(ref _dirty, 0);
            if (flags != 0) await Quietly.RunAsync(() => PushValuesAsync(flags));
            await Task.WhenAny(_host!.Exited, Task.Delay(UiIntervalMs));
        }
    }

    private static Task PushValuesAsync(int flags)
    {
        var values = new Dictionary<string, object?>();
        lock (StateLock)
        {
            if ((flags & DirtyStatus) != 0)
            {
                if (!UseTitleBar) values["status"] = BuildStatusText();
                values["btn_toggle"] = UseIcons
                    ? new { label = ToggleTip, icon = ToggleIcon, severity = ToggleSeverity, disabled = false }
                    : new { label = _settings.Enabled ? Tr("暂停共享", "Pause sharing") : Tr("恢复共享", "Resume sharing"), disabled = false, danger = false };
            }
            if ((flags & DirtyLayout) != 0) values["layout"] = BuildLayoutValue();
            if ((flags & DirtyDevices) != 0) values["devices"] = BuildDeviceRows();
            if (UseTitleBar && (flags & (DirtyStatus | DirtyDevices)) != 0) values[DevicesPanel.ToggleKey] = DeviceButtonValue();
            if ((flags & DirtyMonitor) != 0)
            {
                foreach (var (k, v) in BuildMonitorValues()) values[k] = v;
            }
        }
        return UpdateValuesAsync(values);
    }

    private static async Task RebuildSchemaAsync()
    {
        if (_host is not { IsConnected: true }) return;
        UiPageSchema schema;
        lock (StateLock) schema = BuildSchema();
        await _host.SetSchemaAsync(MainMenuId, schema);
        MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices | DirtyMonitor);
    }

    private static string DeviceName(string? id)
    {
        if (id is null) return string.Empty;
        if (_doc.Devices.TryGetValue(id, out var e) && !string.IsNullOrWhiteSpace(e.Name)) return e.Name;
        return _peers.FirstOrDefault(p => p.Id == id)?.Name ?? Tr("未知设备", "Unknown device");
    }

    private static string BuildStatusText()
    {
        var state = _engine?.Current;
        string text;
        var capability = _capability;
        // 状态行写清谁在控制谁（2.1.2 起）：本机 → 对方 / 对方 → 本机 / 互相控制
        if (!_settings.Enabled) text = Tr("已暂停 · 本机不控制其他电脑，也不被控制", "Paused · This device neither controls nor is controlled");
        else if (!capability.CanControlOthers && !capability.CanBeControlled) text = Tr("当前环境无法共享键鼠，见上方提示", "Keyboard and mouse can't be shared in this environment. See the notice above");
        else if (state is { Remote: true, TargetDevice: { } target }) text = Tr($"本机 → {DeviceName(target)} · 正在用本机键鼠控制它，光标移回相接的屏幕边缘即返回", $"This device → {DeviceName(target)} · Your keyboard and mouse control it. Move back across the shared edge to return");
        else if (state?.ControlledBy is { } by) text = Tr($"{DeviceName(by)} → 本机 · 它正在控制本机，动一下本机鼠标即可收回", $"{DeviceName(by)} → This device · It is controlling this device. Move your own mouse to take back control");
        else if (_hub?.LastBindError is { } err) text = Tr($"本机共享服务异常：{err}", $"Sharing service error on this device: {err}");
        else if (!AnyTrustedNetwork) text = TrustHint;
        else if (_peers.Count == 0) text = Tr("信任的网络里还没有其他设备", "No other devices on trusted networks yet");
        else
        {
            var online = _peers.Where(p => _hub?.IsConnected(p.Id) == true).Select(p => DeviceName(p.Id)).ToList();
            string who = online.Count == 1 ? online[0] : Tr($"{online.Count} 台设备", $"{online.Count} devices");
            text = online.Count == 0 ? Tr("已添加的设备都不在线", "None of the added devices are online")
                : !capability.CanBeControlled ? Tr($"共享中 · 本机可控制 {who}（本机不能被控制）", $"Sharing · This device can control {who} (it can't be controlled)")
                : !capability.CanControlOthers ? Tr($"共享中 · {who} 可控制本机（本机不能控制其他电脑）", $"Sharing · {who} can control this device (it can't control others)")
                : Tr($"共享中 · 与 {who} 互相控制：哪边的光标移过相接的屏幕边缘，哪边就控制对方", $"Sharing · Mutual control with {who}: whichever side moves its cursor across the shared edge controls the other");
        }
        if (_notice is { } n && Environment.TickCount64 <= n.Until) text += $" · {n.Text}";
        return text;
    }

    private static object BuildLayoutValue()
    {
        TrySelected(out _, out _);
        var state = _engine?.Current;
        var screens = new List<object>();
        foreach (var (m, number) in Numbered())
        {
            bool self = m.DeviceId == LocalId;
            bool online = self || _hub?.IsConnected(m.DeviceId) == true;
            var mon = _doc.Devices[m.DeviceId].Monitors.First(x => x.Id == m.MonitorId);
            screens.Add(new
            {
                id = $"{m.DeviceId}|{m.MonitorId}",
                group = m.DeviceId,
                edge_scaling = true,
                follows = _doc.Devices[m.DeviceId].SettingFor(mon.Id).Follow is { } link
                    ? $"{link.Device}|{link.Monitor}" : null,
                x = Math.Round(m.Layout.X, 2),
                y = Math.Round(m.Layout.Y, 2),
                w = Math.Round(m.Layout.W, 2),
                h = Math.Round(m.Layout.H, 2),
                number,
                title = DeviceName(m.DeviceId),
                subtitle = self ? Tr($"本机 · {mon.ResolutionW} × {mon.ResolutionH}", $"This device · {mon.ResolutionW} × {mon.ResolutionH}") : $"{mon.ResolutionW} × {mon.ResolutionH}",
                tone = self ? "self" : online ? "peer" : "offline",
                active = state is not null && state.ActiveDevice == m.DeviceId && state.ActiveMonitor == m.MonitorId,
                // 新主程序：右键弹出菜单直接调整（远端设备的显示器也可以，修改随排列同步给对方）
                menu = HostSupportsMenu
                    ? MonitorMenu.Build(
                        self ? Tr($"{number} · {DeviceName(m.DeviceId)}（本机）", $"{number} · {DeviceName(m.DeviceId)} (this device)") : $"{number} · {DeviceName(m.DeviceId)}",
                        Tr($"{mon.ResolutionW} × {mon.ResolutionH} · 系统缩放 {Math.Round(mon.ResolutionScale * 100)}%", $"{mon.ResolutionW} × {mon.ResolutionH} · System scaling {Math.Round(mon.ResolutionScale * 100)}%"),
                        _doc.Devices[m.DeviceId].SettingFor(mon.Id),
                        Geometry.DefaultInches(mon),
                        ScalePercents)
                    : null
            });
        }
        return new { selected = _selected, screens, pointer = BuildPointerValue() };
    }

    /// <summary>排列图上光标的精确位置（<c>pointer</c>，旧主程序忽略，仍按 <c>active</c> 显示）。调用方持有 StateLock。</summary>
    private static object? BuildPointerValue()
    {
        if (_engine?.Pointer is not { } p || !KnownIds().Contains(p.DeviceId)) return null;
        if (!_doc.Devices.TryGetValue(p.DeviceId, out var entry) || entry.Monitors.All(m => m.Id != p.MonitorId)) return null;
        return new { id = $"{p.DeviceId}|{p.MonitorId}", x = Math.Round(p.X, 4), y = Math.Round(p.Y, 4) };
    }

    /// <summary>没有完全信任的网络时的说明（状态行与设备列表的空白提示）。</summary>
    private static string TrustHint => Tr("共享鼠标只在完全信任的网络中可用：在主程序网络配置的“普通设置”里勾选“完全信任该网络”",
        "Mouse Share only works on fully trusted networks: in the main app, open Network Config → General and check \"Fully trust this network\"");

    /// <summary>
    /// 设备列表：本机完全信任的网络中运行本插件的设备、已添加的设备与不接受的设备；
    /// 行操作“接受 / 不接受”（默认接受，不需要对方同意）。
    /// </summary>
    private static List<Dictionary<string, object?>> BuildDeviceRows()
    {
        var ids = new List<string>();
        ids.AddRange(_peers.Select(p => p.Id));
        foreach (var sp in _servicePeers)
        {
            if (MetaId(sp) is { } id && id != LocalId && !ids.Contains(id) && HostNetworks.IsTrustedNetwork(_networks, sp.NetworkId)) ids.Add(id);
        }
        foreach (var b in _settings.Blocked)
        {
            if (!ids.Contains(b.Id)) ids.Add(b.Id);
        }

        return ids.Select(id =>
        {
            var peer = _peers.FirstOrDefault(p => p.Id == id);
            var sp = ServicePeersOf(id).FirstOrDefault(s => HostNetworks.IsTrustedNetwork(_networks, s.NetworkId))
                     ?? _servicePeers.FirstOrDefault(s => MetaId(s) == id && HostNetworks.IsTrustedNetwork(_networks, s.NetworkId));
            bool blocked = _settings.Blocked.Any(b => b.Id == id);
            bool connected = peer is not null && _hub?.IsConnected(id) == true;
            bool compatible = sp is null || MetaVersion(sp) == Protocol.Version;
            var current = _engine?.Current;
            string state = blocked ? Tr("未接受", "Not accepted")
                : !compatible ? Tr("版本不兼容", "Incompatible version")
                : connected && current is { Remote: true } && current.TargetDevice == id ? Tr("本机正在控制它", "This device is controlling it")
                : connected && current?.ControlledBy == id ? Tr("它正在控制本机", "It is controlling this device")
                : connected ? Tr("已连接 · 互相控制", "Connected · Mutual control")
                : sp is null ? Tr("离线", "Offline")
                : Pairing.Contains(id) ? Tr("正在连接…", "Connecting…")
                : PairFailures.TryGetValue(id, out var failure) ? failure
                : Tr("连接中", "Connecting");
            return new Dictionary<string, object?>
            {
                ["row_id"] = id,
                ["name"] = peer is not null ? DeviceName(id) : sp?.Hostname ?? _settings.Blocked.FirstOrDefault(b => b.Id == id)?.Name ?? id,
                ["network"] = sp?.NetworkName ?? "-",
                ["state"] = UseTitleBar ? OnlineText(connected || sp is not null) : state,
                ["state_detail"] = state,
                ["accepted"] = !blocked
            };
        })
        .OrderBy(r => (bool)r["accepted"]! ? 0 : 1)
        .ThenBy(r => (string)r["name"]!, StringComparer.CurrentCulture)
        .ToList();
    }

    private static Dictionary<string, object?> BuildMonitorValues()
    {
        var values = new Dictionary<string, object?>();
        if (!TrySelected(out var entry, out var mon))
        {
            values["mon_name"] = "-";
            values["mon_res"] = "-";
            return values;
        }
        string deviceId = SelectedDevice()!;
        string number = Numbered().FirstOrDefault(x => x.Monitor.DeviceId == deviceId && x.Monitor.MonitorId == mon.Id).Number ?? "-";
        var setting = entry.SettingFor(mon.Id);
        values["mon_name"] = deviceId == LocalId
            ? Tr($"{number} · {DeviceName(deviceId)}（本机）", $"{number} · {DeviceName(deviceId)} (this device)")
            : Tr($"{number} · {DeviceName(deviceId)}（修改会同步给该设备）", $"{number} · {DeviceName(deviceId)} (changes sync to that device)");
        values["mon_res"] = Tr($"{mon.ResolutionW} × {mon.ResolutionH} · 系统缩放 {Math.Round(mon.ResolutionScale * 100)}%", $"{mon.ResolutionW} × {mon.ResolutionH} · System scaling {Math.Round(mon.ResolutionScale * 100)}%");
        values["mon_scale"] = setting.Mode switch
        {
            MonitorSetting.ModeSize => MonitorSetting.ModeSize,
            MonitorSetting.ModeScale => ((int)Math.Round(setting.ScalePercent)).ToString(),
            _ => MonitorSetting.ModeAuto
        };
        values["mon_inches"] = setting.Inches >= 3 ? setting.Inches : Geometry.DefaultInches(mon);
        return values;
    }

    private static UiPageSchema BuildSchema()
    {
        var sections = new List<UiSection>();

        // 缺少权限 / 依赖或系统不支持（Windows 上通常没有）：弹出为页面中央的浮层，用户关闭后本次运行不再显示（内容变化时再弹出），页面上不常驻
        var capability = _capability;
        var platformItems = capability.Issues
            .Select((issue, i) => new UiItem { Key = $"platform_issue_{i}", Type = "alert", Label = issue.Title, Severity = issue.Severity, Value = J(issue.Message) })
            .ToList();
        if (platformItems.Count > 0 && !string.IsNullOrWhiteSpace(capability.ActionLabel))
        {
            platformItems.Add(new UiItem { Key = "btn_platform_fix", Type = "button", Label = capability.ActionLabel });
        }
        if (BuildDependencySection() is { } deps) platformItems.AddRange(deps.Items);
        if (platformItems.Count > 0 && Issues.Show(new UiSection { Id = "platform", Title = Tr("系统支持", "System support"), Items = platformItems }) is { } issues)
        {
            sections.Add(issues);
        }

        // 顶部一行状态；设备表默认收起（配对后长期使用，平时不需要），由“管理设备”展开。
        // 主程序支持图标按钮时：共享开关为绿色 / 红色（带 X）的无线图标，管理设备为电脑图标，“识别”放在“屏幕排列”标题旁
        bool icons = UseIcons;
        sections.Add(new UiSection
        {
            Id = "overview",
            Layout = UseTitleBar ? "title" : null,
            Compact = true,
            Items =
            [
                .. UseTitleBar ? Array.Empty<UiItem>() : [new UiItem { Key = "status", Type = "status", Value = J(BuildStatusText()) }],
                .. UseTitleBar || !icons ? [new UiItem { Key = "btn_identify", Type = "button", Label = Tr("识别", "Identify") }] : Array.Empty<UiItem>(),
                icons
                    ? new UiItem { Key = "btn_toggle", Type = "icon_button", Label = ToggleTip, Icon = ToggleIcon, Severity = ToggleSeverity }
                    : new UiItem { Key = "btn_toggle", Type = "button", Label = _settings.Enabled ? Tr("暂停共享", "Pause sharing") : Tr("恢复共享", "Resume sharing") },
                // 还没有配对设备时设备表是主要内容、常驻页面，不显示“管理设备”
                .. !UseTitleBar && _peers.Count > 0
                    ? [icons ? DevicesPanel.ToggleIconButton(UiIconNames.Monitor, keepLabel: true) : DevicesPanel.ToggleButton(_host?.HasUiFeature(UiFeatures.Overlay) == true)]
                    : Array.Empty<UiItem>()
            ]
        });

        if (DevicesPanel.Expanded || (!UseTitleBar && _peers.Count == 0))
        {
            sections.Add(new UiSection
            {
                Id = "devices_section",
                Title = Tr("设备", "Devices"),
                // 主程序 2.0.6 起：已有配对设备时弹出为浮层（锚在“管理设备”下方），不推动显示器布局；
                // 还没有配对时设备表是主要内容，留在页面中。旧主程序忽略，照常显示在页面中
                Overlay = UseTitleBar || _peers.Count > 0 ? DevicesPanel.ToggleKey : null,
                Items =
                [
                    new UiItem
                    {
                        Key = "devices",
                        Type = "table",
                        Placeholder = AnyTrustedNetwork ? Tr("信任的网络里还没有其他设备运行共享鼠标", "No other devices on trusted networks are running Mouse Share yet") : TrustHint,
                        Columns =
                        [
                            new() { Key = "name", Label = Tr("设备", "Device") },
                            new() { Key = "network", Label = Tr("所属网络", "Network") },
                            new() { Key = "state", Label = Tr("状态", "Status"), TooltipKey = UseTitleBar ? "state_detail" : null }
                        ],
                        RowActions =
                        [
                            new() { Id = "accept", Label = Tr("接受", "Accept"), WhenKey = "accepted", WhenEquals = J(false) },
                            new() { Id = "reject", Label = Tr("不接受", "Don't accept"), WhenKey = "accepted", WhenEquals = J(true) }
                        ],
                        Rows = []
                    }
                ]
            });
        }

        _schemaShape = SchemaShape();
        DeviceEntry entry = null!;
        MonitorInfo mon = null!;
        bool panel = MonitorPanel.Open && TrySelected(out entry, out mon);
        var arrangeItems = new List<UiItem>
        {
            new() { Key = "layout", Type = "screen_layout", Placeholder = Tr("正在读取显示器", "Reading displays"), Value = J(BuildLayoutValue()) }
        };
        sections.Add(new UiSection
        {
            Id = "arrange",
            Title = Tr("屏幕排列", "Screen layout"),
            // 排列画布占满剩余高度（主程序 2.0.9 起），页面不出现滚动条
            Fill = true,
            HeaderItems = icons && !UseTitleBar ? [new UiItem { Key = "btn_identify", Type = "button", Label = Tr("识别", "Identify") }] : null,
            Items = arrangeItems
        });

        // 显示器设置：右键（旧主程序为左键）某台显示器后显示，修改远端显示器时随排列同步给对方
        if (panel)
        {
            var monitorItems = new List<UiItem>
            {
                new() { Key = "mon_name", Type = "status", Label = Tr("名称", "Name") },
                new() { Key = "mon_res", Type = "status", Label = Tr("分辨率", "Resolution") },
                new()
                {
                    Key = "mon_scale",
                    Type = "select",
                    Label = Tr("大小", "Size"),
                    Options = [Option(Tr("跟随系统", "Follow system"), MonitorSetting.ModeAuto), Option(Tr("按屏幕尺寸", "By screen size"), MonitorSetting.ModeSize), .. ScalePercents.Select(p => Option($"{p}%", p.ToString()))]
                }
            };
            if (entry.SettingFor(mon.Id).Mode == MonitorSetting.ModeSize)
            {
                monitorItems.Add(new UiItem { Key = "mon_inches", Type = "number", Label = Tr("屏幕尺寸（英寸）", "Screen size (inches)"), Min = 5, Max = 150, Step = 0.1 });
            }
            monitorItems.Add(new UiItem { Key = "btn_monitor_done", Type = "button", Label = Tr("完成", "Done") });
            // 主程序 2.0.6 起为页面中央的浮层，不推动屏幕排列；旧主程序照常显示在页面中
            sections.Add(new UiSection { Id = "monitor", Title = Tr("显示器设置", "Display settings"), Items = monitorItems, Overlay = string.Empty });
        }

        return new UiPageSchema
        {
            Sections = sections,
            NetworkAction = UseTitleBar
                ? new UiItem { Key = DevicesPanel.ToggleKey, Type = "icon_button", Label = Tr("管理设备", "Manage devices"), Icon = UiIconNames.Monitor, Value = J(DeviceButtonValue()) }
                : null
        };
    }

    /// <summary>主程序支持图标按钮（section_header）。</summary>
    private static bool UseTitleBar => _host?.HasUiFeature(UiFeatures.TitleBar) == true;

    private static string OnlineText(bool online) => online ? Tr("在线", "Online") : Tr("离线", "Offline");

    private static object DeviceButtonValue()
    {
        var names = _peers.Where(p => !IsBlocked(p.Id)).Select(p => DeviceName(p.Id))
            .OrderBy(n => n, StringComparer.CurrentCulture).ToArray();
        string tooltip = names.Length == 0
            ? Tr("尚未配对设备", "No paired devices")
            : Tr("已配对：", "Paired: ") + string.Join(Tr("、", ", "), names);
        return new { tooltip = $"{BuildStatusText()}\n{tooltip}" };
    }

    private static bool UseIcons => _host?.HasUiFeature(UiFeatures.SectionHeader) == true;

    /// <summary>共享开关图标：开启为绿色无线图标，暂停为红色带 X 的无线图标；悬停提示说明点击后的动作。</summary>
    private static string ToggleIcon => _settings.Enabled ? UiIconNames.Wifi : UiIconNames.WifiOff;
    private static string ToggleSeverity => _settings.Enabled ? "success" : "error";
    private static string ToggleTip => _settings.Enabled ? Tr("共享已开启 · 点击暂停", "Sharing is on · Click to pause") : Tr("共享已暂停 · 点击恢复", "Sharing is paused · Click to resume");

    private static Task UpdateValuesAsync(Dictionary<string, object?> values) =>
        _host?.UpdateValuesAsync(MainMenuId, values) ?? Task.CompletedTask;

    private static JsonElement J<T>(T value) => UiValues.Json(value);

    private static UiSelectOption Option<T>(string label, T value) => UiValues.Option(label, value);

    // ---------------- 发现 ----------------

    private static string? MetaId(ServicePeerInfo p) => ServicePeerMeta.DeviceId(p, Protocol.IsValidId);

    private static int MetaVersion(ServicePeerInfo p) => ServicePeerMeta.Version(p);

    private static IEnumerable<ServicePeerInfo> ServicePeersOf(string id) =>
        ServicePeerMeta.OrderByRoute(_servicePeers.Where(p => MetaId(p) == id && MetaVersion(p) == Protocol.Version));

    private static ServicePeerInfo? FindServicePeer(string id) => ServicePeersOf(id).FirstOrDefault();

    // ---------------- 持久化 ----------------

    private static void LoadState()
    {
        _settings = _store.Load<ShareSettings>("settings.json") ?? new ShareSettings();
        _settings.Blocked ??= [];
        if (string.IsNullOrWhiteSpace(_settings.DeviceId) || _settings.DeviceId.Contains('|'))
        {
            _settings.DeviceId = Guid.NewGuid().ToString("N");
        }
        _store.Save("settings.json", _settings);
        _peers = (_store.Load<List<PairedPeer>>("peers.json") ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p.Id) && p.Id != _settings.DeviceId && !p.Id.Contains('|'))
            .GroupBy(p => p.Id)
            .Select(g => g.Last())
            .ToList();
        _doc = _store.Load<LayoutDoc>("layout.json") ?? new LayoutDoc();
        var known = KnownIds().ToHashSet();
        foreach (var id in _doc.Devices.Keys.Where(id => !known.Contains(id)).ToList()) _doc.Devices.Remove(id);
    }

    private static void SaveDoc() => _store.Save("layout.json", _doc);
}

internal sealed class ShareSettings
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    /// <summary>不接受的设备（默认接受完全信任网络中的所有设备）。</summary>
    [JsonPropertyName("blocked")] public List<BlockedPeer> Blocked { get; set; } = [];
}

/// <summary>本机不接受的设备：不添加、不连接（离线时仍在设备列表里显示，可重新接受）。</summary>
internal sealed class BlockedPeer
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
}

internal sealed class PairedPeer
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    /// <summary>配对密钥（base64），仅用于连接时双方互相验证。</summary>
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;
    /// <summary>本机发起添加、尚未把对方放到排列中。</summary>
    [JsonPropertyName("needs_placement")] public bool NeedsPlacement { get; set; }
}
