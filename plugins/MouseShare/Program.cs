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
    private static LayoutWriteLock _writeLock = null!;
    private static bool _localDragging;
    private static volatile DomainState _domains = DomainControl.Compute(new LayoutDoc(), new HashSet<string>(StringComparer.Ordinal));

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
    private const int DirtyStatus = 1, DirtyLayout = 2, DirtyDevices = 4, DirtyMonitor = 8, DirtyUnjoined = 16;

    private static string LocalId => _settings.DeviceId;

    public static async Task Main(string[] args)
    {
        // 最先创建平台实现：Windows 在这里把进程设为 Per-Monitor V2 DPI 感知（钩子、SetCursorPos 与显示器枚举都依赖物理像素）
        _platform = MouseSharePlatform.Create();
        _capability = SafeProbeCapability();

        var launch = PluginLaunchArgs.Parse(args, "mouse-share");
        _store = new JsonFileStore(launch.DataDirectory, StateLock);
        LoadState();
        _writeLock = new LayoutWriteLock(LocalId);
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
            PairDecider = (remote, _) => HostNetworks.IsTrustedPeerAddress(_networks, _servicePeers, remote) ? PairRequestDecision.AutoAccept : PairRequestDecision.SilentReject,
            Allowed = IsAllowed,
            Paired = OnPairedByRemote,
            RemoteUnpaired = id => RemovePeer(id, notify: false)
        };
        _hub.SessionOpened += OnSessionOpened;
        _hub.SessionClosed += OnSessionClosed;
        _hub.MessageReceived += OnPeerMessage;
        // 统一只经宿主端口网关（TCP 65000）接收连接，不再在虚拟 IP 上监听旧端口 39720
        _hub.LegacyListening = false;
        if (_host.SupportsGateway)
        {
            try
            {
                _hub.AttachGateway(await GatewayTcpListener.StartAsync(_host, Protocol.ServiceName));
            }
            catch
            {
            }
        }

        _engine = new InputEngine(_platform.Capture, _platform.Injector, OperatingSystem.IsMacOS() ? _platform.Overlay : new HostIdentifyOverlay(() => _host, _platform.Overlay), (id, frame) => _hub.Send(id, frame));
        // 设备表里的“关系”（正在控制它 / 它正在控制本机）随控制状态变化
        _engine.StateChanged += () => MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices);
        _engine.CanControl = targetId => _domains.CanControl(LocalId, targetId);
        _engine.CanReceive = fromId => _domains.CanControl(fromId, LocalId) && _platform.Injector.IsAvailable;
        _platform.Displays.DisplaysChanged += OnDisplaysChanged;
        RebuildSnapshot();

        await _host.SetSchemaAsync(MainMenuId, BuildSchema());
        await _host.RegisterDiscoveryAsync(0, new { v = Protocol.Version, id = LocalId });
        _servicePeers = await _host.GetServicePeersAsync();
        AutoPairTrusted();

        MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices | DirtyMonitor | DirtyUnjoined);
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
                    string followerStr = follower.GetString()!;
                    string editedDev = followerStr.Split('|', 2)[0];
                    bool applied = RunLockedLayoutEdit(
                        (doc, _) => EdgeFollow.Set(doc, JoinedIds(), followerStr, leader.GetString()!, axis.GetString()!, enabled.GetBoolean()),
                        editedDev,
                        out string? blockedBy);
                    if (blockedBy is not null) ShowLockBlockedNotice(blockedBy);
                    else if (!applied) SetNotice(Tr("无法按此连接缩放，请检查屏幕是否相接或与其他屏幕重叠", "Cannot match this edge. Check the connection and other screens for overlap."));
                }
                break;
            case "layout" when ev.Action == "drag_start":
                OnLocalDragStart();
                break;
            case "layout" when ev.Action == "drag_end":
                OnLocalDragEnd();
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
                var menuItemId = menuItem.GetString();
                if (menuItemId == MonitorMenu.RemoveFromLayoutId)
                {
                    if (SelectedDevice() is { } devId) RemoveFromLayout(devId);
                }
                else if (MonitorMenu.TryParse(menuItemId, out var menuScale, out var menuInches))
                {
                    if (menuScale is not null) SetScale(menuScale);
                    else if (menuInches is { } inches) SetInches(inches);
                }
                await AfterSelectionChangedAsync();
                break;
            case "unjoined_devices" when ev.Action == "click" && !string.IsNullOrEmpty(ev.RowId):
                JoinDevice(ev.RowId);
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
            case "btn_identify":
                Identify();
                break;
            case "btn_toggle":
                ToggleDomainControl();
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

    private static bool IsAllowed(IPAddress remote, string id) => HostNetworks.IsTrustedPeerAddress(_networks, _servicePeers, remote);

    /// <summary>信任的网络变化后：断开来源已不在信任网络中的连接。</summary>
    private static void EnforceTrust() =>
        _hub?.DisconnectWhere(s => s.Remote?.Address is not { } a || !IsAllowed(a, s.PeerId));

    private static void ToggleDomainControl()
    {
        if (!_capability.CanControlOthers)
        {
            SetNotice(Tr("当前系统权限不支持控制其他设备", "System permissions do not allow controlling other devices"), UiNotifySeverities.Warning);
            return;
        }
        bool changed, acquired;
        string? preempted;
        lock (StateLock)
        {
            (changed, acquired, preempted) = DomainControl.ToggleControl(_doc, OnlineIds(), LocalId);
        }
        if (!changed)
        {
            SetNotice(Tr("请先将本机与其他在线设备拼在一起再获取控制权", "Connect this device to another online device before taking control"), UiNotifySeverities.Info);
            MarkDirty(DirtyStatus);
            return;
        }
        _hub?.Broadcast(DocFrame());
        RebuildSnapshot();
        if (acquired && preempted is not null)
        {
            SetNotice(Tr($"已接管当前域控制权（原控制方：{DeviceName(preempted)}）", $"Took over group control from {DeviceName(preempted)}"), UiNotifySeverities.Success);
        }
        MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices);
    }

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
        if (target is null || !PortGatewayClient.UsesGateway(target) || !IPAddress.TryParse(target.Ipv4, out var ip)) return;
        lock (StateLock)
        {
            if (_peers.Any(p => p.Id == deviceId) || !Pairing.Add(deviceId)) return;
        }
        MarkDirty(DirtyDevices | DirtyStatus);

        var key = RandomNumberGenerator.GetBytes(Protocol.KeyBytes);
        var endpoint = new IPEndPoint(ip, target.GatewayPort);
        string? service = Protocol.ServiceName;
        _ = Task.Run(async () =>
        {
            var (outcome, name) = await _hub!.RequestPairAsync(deviceId, endpoint, key, CancellationToken.None, auto: true, service);
            string displayName = string.IsNullOrWhiteSpace(name) ? target.Hostname : name;
            lock (StateLock)
            {
                Pairing.Remove(deviceId);
                if (outcome == PairOutcome.Accepted) PairFailures.Remove(deviceId);
                else PairFailures[deviceId] = outcome == PairOutcome.Rejected
                    ? Tr("对方没有信任该网络", "The other device does not trust this network")
                    : Tr("无法连接", "Can't connect");
            }
            if (outcome == PairOutcome.Accepted)
            {
                AddPeer(deviceId, displayName, key);
                _hub.Connect(deviceId, endpoint, service);
            }
            MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout | DirtyUnjoined);
        });
    }

    private static void OnPairedByRemote(string id, string name, byte[] key) =>
        AddPeer(id, string.IsNullOrWhiteSpace(name) ? "设备" : name.Trim(), key);

    private static void AddPeer(string id, string name, byte[] key)
    {
        lock (StateLock)
        {
            _peers.RemoveAll(p => p.Id == id);
            _peers.Add(new PairedPeer { Id = id, Name = name, Key = Convert.ToBase64String(key) });
        }
        _store.Save("peers.json", _peers);
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout | DirtyUnjoined);
    }

    private static void RemovePeer(string id, bool notify)
    {
        bool removed;
        lock (StateLock)
        {
            removed = _peers.RemoveAll(p => p.Id == id) > 0;
            _doc.Devices.Remove(id);
            _doc.Controls?.Remove(id);
            _writeLock.OnPeerDisconnected(id);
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
        bool pruned;
        lock (StateLock) pruned = DomainControl.PruneInvalidLocalControl(_doc, OnlineIds(), LocalId);
        if (pruned) _hub?.Broadcast(DocFrame());
        RebuildSnapshot();
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout | DirtyMonitor | DirtyUnjoined);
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
        LayoutLockMsg? lockSnap;
        lock (StateLock) lockSnap = _writeLock.CurrentLocalSnapshot(Environment.TickCount64);
        session.Send(DocFrame());
        if (lockSnap is not null) session.Send(Protocol.JsonFrame(MsgType.LayoutLock, lockSnap));
        lock (ConnectLock) DialAttempts.Remove(session.PeerId);
        RebuildSnapshot();
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout | DirtyUnjoined);
    }

    private static void OnSessionClosed(PeerSession session)
    {
        _engine?.PeerLost(session.PeerId);
        bool pruned;
        lock (StateLock)
        {
            _writeLock.OnPeerDisconnected(session.PeerId);
            pruned = DomainControl.PruneInvalidLocalControl(_doc, OnlineIds(), LocalId);
        }
        if (pruned) _hub?.Broadcast(DocFrame());
        RebuildSnapshot();
        MarkDirty(DirtyDevices | DirtyStatus | DirtyLayout | DirtyUnjoined);
    }

    private static void OnPeerMessage(PeerSession session, MsgType type, byte[] payload)
    {
        switch (type)
        {
            case MsgType.Layout:
                OnLayoutReceived(session.PeerId, payload);
                break;
            case MsgType.LayoutLock:
                OnLayoutLockReceived(session.PeerId, payload);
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

    private static void OnLayoutLockReceived(string from, byte[] payload)
    {
        var msg = Protocol.ParseJson<LayoutLockMsg>(payload);
        if (msg is null) return;

        bool changed, localLost;
        LayoutLockMsg? replyWinningLocal;
        lock (StateLock)
        {
            changed = _writeLock.OnRemote(from, msg, Environment.TickCount64, out localLost, out replyWinningLocal);
            if (localLost) _localDragging = false;
        }
        if (replyWinningLocal is not null)
        {
            _hub?.Send(from, Protocol.JsonFrame(MsgType.LayoutLock, replyWinningLocal));
        }
        if (localLost)
        {
            SetNotice(Tr($"{DeviceName(from)} 正在调整屏幕排列", $"{DeviceName(from)} is editing the screen layout"), UiNotifySeverities.Warning);
        }
        if (changed || localLost) MarkDirty(DirtyLayout | DirtyUnjoined);
    }

    private static void OnLayoutReceived(string from, byte[] payload)
    {
        var incoming = Protocol.ParseJson<LayoutDoc>(payload);
        if (incoming is null) return;

        bool changed, needsRebroadcast = false;
        lock (StateLock)
        {
            long now = Environment.TickCount64;
            bool allowPositions = !_writeLock.IsHeldByLocal(now);
            bool localActiveBefore = _doc.Controls?.TryGetValue(LocalId, out var c0) == true && c0.Active;

            var known = KnownIds().ToHashSet(StringComparer.Ordinal);
            // 本机显示器只以自己枚举的为准，但本机的位置与是否加入画布可以由他人同步修改
            incoming.Devices.Remove(LocalId, out var mine);
            changed = _doc.Merge(incoming, known, mergePositions: allowPositions, mergeControls: true);
            if (allowPositions && mine is not null && _doc.Devices.TryGetValue(LocalId, out var self) && mine.Rev > self.Rev)
            {
                self.X = mine.X;
                self.Y = mine.Y;
                self.Joined = mine.Joined;
                self.Rev = mine.Rev;
                self.Settings = mine.Clone().Settings;
                changed = true;
            }

            // 只有本机自己可以授予本机控制权：若重启后收到对端残留的“本机原持有控制权”，立即撤销并广播
            if (!localActiveBefore && _doc.Controls?.TryGetValue(LocalId, out var c1) == true && c1.Active)
            {
                _doc.Controls[LocalId] = new ControlClaim
                {
                    Active = false,
                    Rev = Math.Max(_doc.NextRev(), c1.Rev + 1),
                    Since = 0
                };
                needsRebroadcast = true;
                changed = true;
            }

            if (DomainControl.PruneInvalidLocalControl(_doc, OnlineIds(), LocalId))
            {
                needsRebroadcast = true;
                changed = true;
            }
        }

        if (!changed) return;
        SaveDoc();
        var frame = DocFrame();
        if (needsRebroadcast)
        {
            _hub?.Broadcast(frame);
        }
        else if (_hub is not null)
        {
            // 网状转发：确保非全连通瞬间下全网排列与控制权迅速收敛（已收敛节点 Merge 返回 false，不会循环）
            foreach (var peerId in _hub.ConnectedIds)
            {
                if (peerId != from) _hub.Send(peerId, frame);
            }
        }
        RebuildSnapshot();
        MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices | DirtyMonitor | DirtyUnjoined);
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
            // 只连接本机完全信任的网络中的设备
            var candidates = ServicePeersOf(peer.Id).Where(sp => HostNetworks.IsTrustedNetwork(_networks, sp.NetworkId)).ToList();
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
            if (PortGatewayClient.UsesGateway(sp) && IPAddress.TryParse(sp.Ipv4, out var ip))
            {
                hub.Connect(peer.Id, new IPEndPoint(ip, sp.GatewayPort), Protocol.ServiceName);
            }
        }
    }

    private static void UpdateHooks()
    {
        lock (ConnectLock)
        {
            // 只有本机与至少一台在线设备拼在同域时才开启全局键鼠监听，单独设备不挂钩子
            bool want = _domains.CanAcquireControl(LocalId);
            if (want == _hooksWanted) return;
            _hooksWanted = want;
            _engine?.SetListening(want);
        }
    }

    // ---------------- 排列 ----------------

    private static string LocalName() => HostNetworks.LocalName(_networks);

    /// <summary>本机与已配对设备，本机在前，其余按添加顺序。</summary>
    private static List<string> KnownIds()
    {
        var ids = new List<string> { LocalId };
        ids.AddRange(_peers.Select(p => p.Id));
        return ids;
    }

    /// <summary>当前在线设备集合（包含本机与所有已建立会话的对端）。调用方持有 StateLock。</summary>
    private static HashSet<string> OnlineIds()
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { LocalId };
        if (_hub is not null)
        {
            foreach (var id in _hub.ConnectedIds) set.Add(id);
        }
        return set;
    }

    /// <summary>已加入画布且已有显示器信息的设备（按本机优先顺序）。调用方持有 StateLock。</summary>
    private static List<string> JoinedIds() =>
        KnownIds().Where(id => _doc.Devices.TryGetValue(id, out var e) && e.IsJoined && e.Monitors.Count > 0).ToList();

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
                // 新设备默认未加入画布（停留在标题栏“未加入设备”标签区），rev=0 以便若网络里已有本机保存位置时优先采用
                self = new DeviceEntry { Joined = false, Rev = 0 };
                _doc.Devices[LocalId] = self;
            }
            changed = self.Name != name || self.Monitors.Count != monitors.Count ||
                      self.Monitors.Zip(monitors).Any(p => !p.First.SameGeometry(p.Second));
            if (changed)
            {
                self.Name = name;
                self.Monitors = monitors;
                self.MRev = _doc.NextRev();
                if (self.IsJoined) EdgeFollow.Refresh(_doc, JoinedIds(), LocalId);
            }
        }
        if (!changed) return;
        SaveDoc();
        _hub?.Broadcast(DocFrame());
        RebuildSnapshot();
        MarkDirty(DirtyLayout | DirtyMonitor | DirtyUnjoined);
    }

    private static void RebuildSnapshot()
    {
        var engine = _engine;
        List<PlacedMonitor> placed;
        DomainState domains;
        lock (StateLock)
        {
            var online = OnlineIds();
            domains = DomainControl.Compute(_doc, online);
            var onlineJoined = JoinedIds().Where(online.Contains);
            placed = Geometry.PlaceAll(_doc, onlineJoined);
        }
        _domains = domains;
        if (engine is not null)
        {
            engine.UpdateSnapshot(new LayoutSnapshot(LocalId, placed));
            engine.RecheckController();
            engine.RecheckReceiver();
        }
        UpdateHooks();
    }

    private static void ShowLockBlockedNotice(string holderId) =>
        SetNotice(Tr($"{DeviceName(holderId)} 正在调整屏幕排列，请稍后再试", $"{DeviceName(holderId)} is editing the screen layout. Try again shortly."), UiNotifySeverities.Warning);

    private static void OnLocalDragStart()
    {
        LayoutLockMsg? acquireMsg = null;
        string? blockedBy = null;
        lock (StateLock)
        {
            long now = Environment.TickCount64;
            if (_writeLock.TryAcquireLocal(now, out var msg))
            {
                _localDragging = true;
                acquireMsg = msg;
            }
            else
            {
                blockedBy = _writeLock.CurrentHolder(now);
            }
        }
        if (acquireMsg is not null) _hub?.Broadcast(Protocol.JsonFrame(MsgType.LayoutLock, acquireMsg));
        else if (blockedBy is not null)
        {
            ShowLockBlockedNotice(blockedBy);
            MarkDirty(DirtyLayout | DirtyUnjoined);
        }
    }

    private static void OnLocalDragEnd()
    {
        LayoutLockMsg? releaseMsg = null;
        lock (StateLock)
        {
            _localDragging = false;
            _writeLock.ReleaseLocal(out releaseMsg);
        }
        if (releaseMsg is not null) _hub?.Broadcast(Protocol.JsonFrame(MsgType.LayoutLock, releaseMsg));
        MarkDirty(DirtyLayout | DirtyUnjoined);
    }

    /// <summary>在写入锁保护下执行一次排列变更，先广播加锁与新文档，再广播释放锁。</summary>
    private static bool RunLockedLayoutEdit(Func<LayoutDoc, HashSet<string>, bool> edit, string editedDeviceId, out string? blockedBy)
    {
        blockedBy = null;
        LayoutLockMsg? acquireMsg = null;
        LayoutLockMsg? releaseMsg = null;
        byte[]? docFrame = null;
        bool applied;
        lock (StateLock)
        {
            long now = Environment.TickCount64;
            bool alreadyHeld = _writeLock.IsHeldByLocal(now);
            if (!_writeLock.TryAcquireLocal(now, out var acq))
            {
                blockedBy = _writeLock.CurrentHolder(now);
                return false;
            }
            if (!alreadyHeld) acquireMsg = acq;
            var online = OnlineIds();
            var before = DomainControl.Compute(_doc, online);
            applied = edit(_doc, online);
            if (applied)
            {
                DomainControl.ReconcileAfterLayoutEdit(_doc, online, before, editedDeviceId);
                docFrame = Protocol.JsonFrame(MsgType.Layout, _doc);
            }
            _localDragging = false;
            _writeLock.ReleaseLocal(out releaseMsg);
        }
        if (acquireMsg is not null) _hub?.Broadcast(Protocol.JsonFrame(MsgType.LayoutLock, acquireMsg));
        if (docFrame is not null)
        {
            SaveDoc();
            _hub?.Broadcast(docFrame);
        }
        if (releaseMsg is not null) _hub?.Broadcast(Protocol.JsonFrame(MsgType.LayoutLock, releaseMsg));
        if (applied)
        {
            RebuildSnapshot();
            MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices | DirtyMonitor | DirtyUnjoined);
        }
        else
        {
            MarkDirty(DirtyLayout | DirtyUnjoined);
        }
        return applied;
    }

    private static void JoinDevice(string id)
    {
        bool applied = RunLockedLayoutEdit((doc, _) =>
        {
            if (!doc.Devices.TryGetValue(id, out var entry) || entry.IsJoined || entry.Monitors.Count == 0) return false;
            var (x, y) = Geometry.PlaceIsolated(doc, JoinedIds(), id);
            entry.X = x;
            entry.Y = y;
            entry.Joined = true;
            entry.Rev = doc.NextRev();
            var primary = entry.Monitors.FirstOrDefault(m => m.Primary) ?? entry.Monitors[0];
            _selected = $"{id}|{primary.Id}";
            return true;
        }, id, out string? blockedBy);
        if (blockedBy is not null) ShowLockBlockedNotice(blockedBy);
        else if (!applied) MarkDirty(DirtyUnjoined);
    }

    private static void RemoveFromLayout(string id)
    {
        RunLockedLayoutEdit((doc, _) =>
        {
            if (!doc.Devices.TryGetValue(id, out var entry) || !entry.IsJoined) return false;
            EdgeFollow.Detach(doc, id);
            entry.Joined = false;
            entry.Rev = doc.NextRev();
            if (_selected?.StartsWith(id + "|", StringComparison.Ordinal) == true) _selected = null;
            return true;
        }, id, out string? blockedBy);
        if (blockedBy is not null) ShowLockBlockedNotice(blockedBy);
    }

    private static void MoveDevice(JsonElement v)
    {
        if (!v.TryGetProperty("group", out var g) || g.GetString() is not { } id) return;
        double dx = v.TryGetProperty("dx", out var x) && x.TryGetDouble(out var dxv) ? dxv : 0;
        double dy = v.TryGetProperty("dy", out var y) && y.TryGetDouble(out var dyv) ? dyv : 0;
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) return;

        RunLockedLayoutEdit((doc, _) =>
        {
            if (!doc.Devices.TryGetValue(id, out var entry) || !entry.IsJoined) return false;
            EdgeFollow.Detach(doc, id);
            entry.X = Math.Round(entry.X + dx, 2);
            entry.Y = Math.Round(entry.Y + dy, 2);
            entry.Rev = doc.NextRev();
            return true;
        }, id, out string? blockedBy);
        if (blockedBy is not null)
        {
            ShowLockBlockedNotice(blockedBy);
            MarkDirty(DirtyLayout);
        }
    }

    private static void SetScale(string value)
    {
        string? editedId;
        lock (StateLock) editedId = TrySelected(out _, out _) ? SelectedDevice() : null;
        if (editedId is null) return;
        RunLockedLayoutEdit((doc, _) =>
        {
            if (!TrySelected(out var entry, out var mon)) return false;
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
            entry.Rev = doc.NextRev();
            ResolvePosition(editedId);
            EdgeFollow.Refresh(doc, JoinedIds(), editedId);
            return true;
        }, editedId, out string? blockedBy);
        if (blockedBy is not null) ShowLockBlockedNotice(blockedBy);
    }

    private static void SetInches(double inches)
    {
        if (!double.IsFinite(inches)) return;
        string? editedId;
        lock (StateLock) editedId = TrySelected(out _, out _) ? SelectedDevice() : null;
        if (editedId is null) return;
        RunLockedLayoutEdit((doc, _) =>
        {
            if (!TrySelected(out var entry, out var mon)) return false;
            var setting = entry.SettingFor(mon.Id).Clone();
            setting.Mode = MonitorSetting.ModeSize;
            setting.Inches = Math.Round(Math.Clamp(inches, 5, 150), 1);
            setting.Follow = null;
            entry.Settings[mon.Id] = setting;
            entry.Rev = doc.NextRev();
            ResolvePosition(editedId);
            EdgeFollow.Refresh(doc, JoinedIds(), editedId);
            return true;
        }, editedId, out string? blockedBy);
        if (blockedBy is not null) ShowLockBlockedNotice(blockedBy);
    }

    /// <summary>显示器大小变化后，仅在发生重叠时把该设备推开，不把单独设备强行贴到其他组。调用方持有 StateLock。</summary>
    private static void ResolvePosition(string deviceId)
    {
        var all = Geometry.PlaceAll(_doc, JoinedIds());
        var mine = all.Where(m => m.DeviceId == deviceId).ToList();
        var others = all.Where(m => m.DeviceId != deviceId).ToList();
        var (dx, dy) = Geometry.ResolveNoOverlap(mine, others);
        if (dx == 0 && dy == 0) return;
        var entry = _doc.Devices[deviceId];
        entry.X = Math.Round(entry.X + dx, 2);
        entry.Y = Math.Round(entry.Y + dy, 2);
    }

    private static byte[] DocFrame()
    {
        lock (StateLock) return Protocol.JsonFrame(MsgType.Layout, _doc);
    }

    /// <summary>编号：仅对已加入画布的显示器编号，本机在前（主显示器为 1），其余设备按添加顺序，组内从左到右、从上到下。</summary>
    private static List<(PlacedMonitor Monitor, string Number)> Numbered()
    {
        var list = new List<(PlacedMonitor, string)>();
        int n = 1;
        foreach (var id in JoinedIds())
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

    /// <summary>当前选中的显示器（无效时回到画布中第一台显示器）。调用方持有 StateLock。</summary>
    private static bool TrySelected(out DeviceEntry entry, out MonitorInfo monitor)
    {
        entry = null!;
        monitor = null!;
        var joined = JoinedIds();
        var parts = _selected?.Split('|', 2);
        if (parts is { Length: 2 } && joined.Contains(parts[0]) && _doc.Devices.TryGetValue(parts[0], out var e) &&
            e.Monitors.FirstOrDefault(m => m.Id == parts[1]) is { } m)
        {
            entry = e;
            monitor = m;
            return true;
        }
        foreach (var id in joined)
        {
            if (_doc.Devices.TryGetValue(id, out var first) && first.Monitors.Count > 0)
            {
                var primary = first.Monitors.FirstOrDefault(x => x.Primary) ?? first.Monitors[0];
                _selected = $"{id}|{primary.Id}";
                entry = first;
                monitor = primary;
                return true;
            }
        }
        _selected = null;
        return false;
    }

    /// <summary>主程序会在排列图上右键时回传 <c>context</c>。</summary>
    private static bool HostSupportsContext => _host?.HasUiFeature(UiFeatures.ScreenLayoutContext) == true;

    /// <summary>主程序支持显示器右键菜单（2.0.2 起）：不再显示“显示器设置”一节。</summary>
    private static bool HostSupportsMenu => _host?.HasUiFeature(UiFeatures.ScreenLayoutMenu) == true;

    /// <summary>主程序支持分组标题行内联胶囊标签（3.2.5 起）。</summary>
    private static bool HostSupportsHeaderChips => _host?.HasUiFeature(UiFeatures.HeaderChips) == true;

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
        long lastLockCheck = 0;
        while (!_host!.Exited.IsCompleted)
        {
            long now = Environment.TickCount64;
            if (now - lastLockCheck >= 400)
            {
                lastLockCheck = now;
                LayoutLockMsg? renewMsg = null;
                bool expired = false;
                lock (StateLock)
                {
                    if (_localDragging) _writeLock.TryRenewLocal(now, out renewMsg);
                    else expired = _writeLock.ExpireIfNeeded(now);
                }
                if (renewMsg is not null) _hub?.Broadcast(Protocol.JsonFrame(MsgType.LayoutLock, renewMsg));
                if (expired) MarkDirty(DirtyLayout | DirtyUnjoined);
            }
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
                values["btn_toggle"] = BuildToggleValue();
            }
            if ((flags & DirtyLayout) != 0) values["layout"] = BuildLayoutValue();
            if ((flags & DirtyUnjoined) != 0) values["unjoined_devices"] = BuildUnjoinedChips();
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
        MarkDirty(DirtyStatus | DirtyLayout | DirtyDevices | DirtyMonitor | DirtyUnjoined);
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
        if (!capability.CanControlOthers && !capability.CanBeControlled) text = Tr("当前环境无法共享键鼠，见上方提示", "Keyboard and mouse can't be shared in this environment. See the notice above");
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
                : Tr($"已连接 {who} · {ToggleTip}", $"Connected to {who} · {ToggleTip}");
        }
        if (_notice is { } n && Environment.TickCount64 <= n.Until) text += $" · {n.Text}";
        return text;
    }

    private static object BuildLayoutValue()
    {
        TrySelected(out _, out _);
        var state = _engine?.Current;
        long now = Environment.TickCount64;
        string? lockHolder = _writeLock.CurrentHolder(now);
        bool lockedByOther = lockHolder is not null && lockHolder != LocalId;
        var screens = new List<object>();
        foreach (var (m, number) in Numbered())
        {
            bool self = m.DeviceId == LocalId;
            bool online = self || _hub?.IsConnected(m.DeviceId) == true;
            bool isController = _domains.IsController(m.DeviceId);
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
                badge = isController ? Tr("主控", "Controller") : null,
                badge_severity = isController ? "success" : null,
                tone = self ? "self" : online ? "peer" : "offline",
                active = state is not null && state.ActiveDevice == m.DeviceId && state.ActiveMonitor == m.MonitorId,
                locked = lockedByOther,
                // 新主程序：右键弹出菜单直接调整（含移出排列，修改随排列同步给对方）
                menu = HostSupportsMenu
                    ? MonitorMenu.Build(
                        self ? Tr($"{number} · {DeviceName(m.DeviceId)}（本机）", $"{number} · {DeviceName(m.DeviceId)} (this device)") : $"{number} · {DeviceName(m.DeviceId)}",
                        Tr($"{mon.ResolutionW} × {mon.ResolutionH} · 系统缩放 {Math.Round(mon.ResolutionScale * 100)}%", $"{mon.ResolutionW} × {mon.ResolutionH} · System scaling {Math.Round(mon.ResolutionScale * 100)}%"),
                        _doc.Devices[m.DeviceId].SettingFor(mon.Id),
                        Geometry.DefaultInches(mon),
                        ScalePercents,
                        locked: lockedByOther,
                        canRemove: true)
                    : null
            });
        }
        bool hasAnyMonitors = _doc.Devices.Values.Any(d => d.Monitors.Count > 0);
        string placeholder = hasAnyMonitors
            ? Tr("点击上方设备标签将其加入排列，拖动贴边即可连接控制", "Click a device chip above to add it to the layout, then drag edges together to connect")
            : Tr("正在读取显示器", "Reading displays");
        return new
        {
            selected = _selected,
            screens,
            pointer = BuildPointerValue(),
            free_groups = true,
            drag_events = true,
            locked = lockedByOther,
            lock_hint = lockedByOther ? Tr($"{DeviceName(lockHolder)} 正在调整屏幕排列…", $"{DeviceName(lockHolder)} is editing the layout…") : null,
            placeholder
        };
    }

    /// <summary>标题栏中显示的未加入画布设备胶囊列表（本机蓝点，在线绿点，离线灰点；点击即可加入画布）。调用方持有 StateLock。</summary>
    private static List<object> BuildUnjoinedChips()
    {
        long now = Environment.TickCount64;
        string? lockHolder = _writeLock.CurrentHolder(now);
        bool lockedByOther = lockHolder is not null && lockHolder != LocalId;
        var chips = new List<object>();

        var unjoined = KnownIds()
            .Where(id => !_doc.Devices.TryGetValue(id, out var e) || !e.IsJoined)
            .OrderBy(id => id == LocalId ? 0 : (_hub?.IsConnected(id) == true ? 1 : 2))
            .ThenBy(DeviceName, StringComparer.CurrentCulture);

        foreach (var id in unjoined)
        {
            bool self = id == LocalId;
            bool online = self || _hub?.IsConnected(id) == true;
            bool hasMonitors = _doc.Devices.TryGetValue(id, out var entry) && entry.Monitors.Count > 0;
            bool disabled = lockedByOther || !hasMonitors;
            string? severity = self ? "info" : online ? "success" : null;
            string tip = lockedByOther
                ? Tr($"{DeviceName(lockHolder)} 正在调整屏幕排列，请稍后", $"{DeviceName(lockHolder)} is editing the layout")
                : !hasMonitors ? Tr("等待上线获取显示器信息", "Waiting for display info")
                : self ? Tr("本机（未加入排列）· 点击加入画布", "This device (not in layout) · Click to add to canvas")
                : online ? Tr("在线（未加入排列）· 点击加入画布", "Online (not in layout) · Click to add to canvas")
                : Tr("离线（未加入排列）· 点击加入画布", "Offline (not in layout) · Click to add to canvas");

            chips.Add(new
            {
                id,
                text = DeviceName(id),
                pill = true,
                severity,
                disabled,
                tip
            });
        }
        return chips;
    }

    /// <summary>排列图上光标的精确位置（<c>pointer</c>，旧主程序忽略，仍按 <c>active</c> 显示）。调用方持有 StateLock。</summary>
    private static object? BuildPointerValue()
    {
        if (_engine?.Pointer is not { } p || !JoinedIds().Contains(p.DeviceId)) return null;
        if (!_doc.Devices.TryGetValue(p.DeviceId, out var entry) || entry.Monitors.All(m => m.Id != p.MonitorId)) return null;
        return new { id = $"{p.DeviceId}|{p.MonitorId}", x = Math.Round(p.X, 4), y = Math.Round(p.Y, 4) };
    }

    /// <summary>没有完全信任的网络时的说明（状态行与设备列表的空白提示）。</summary>
    private static string TrustHint => Tr("共享鼠标只在完全信任的网络中可用：在主程序设置的“普通设置”里勾选“完全信任该网络”",
        "Mouse Share only works on fully trusted networks: in the main app, open Settings → General and check \"Fully trust this network\"");

    /// <summary>设备列表：展示信任网络内的设备在线状态、所属域与当前控制归属。</summary>
    private static List<Dictionary<string, object?>> BuildDeviceRows()
    {
        var ids = new List<string>();
        ids.AddRange(_peers.Select(p => p.Id));
        foreach (var sp in _servicePeers)
        {
            if (MetaId(sp) is { } id && id != LocalId && !ids.Contains(id) && HostNetworks.IsTrustedNetwork(_networks, sp.NetworkId)) ids.Add(id);
        }
        return ids.Select(id =>
        {
            var peer = _peers.FirstOrDefault(p => p.Id == id);
            var sp = ServicePeersOf(id).FirstOrDefault(s => HostNetworks.IsTrustedNetwork(_networks, s.NetworkId))
                     ?? _servicePeers.FirstOrDefault(s => MetaId(s) == id && HostNetworks.IsTrustedNetwork(_networks, s.NetworkId));
            bool connected = peer is not null && _hub?.IsConnected(id) == true;
            bool compatible = sp is null || MetaVersion(sp) == Protocol.Version;
            var current = _engine?.Current;
            bool joined = _doc.Devices.TryGetValue(id, out var entry) && entry.IsJoined;
            bool sameDomain = connected && _domains.InSameDomain(LocalId, id);
            string? peerController = connected ? _domains.ControllerOf(id) : null;
            int peerDomainSize = connected ? _domains.DomainSize(id) : 0;

            string state = !compatible ? Tr("版本不兼容", "Incompatible version")
                : connected && current is { Remote: true } && current.TargetDevice == id ? Tr("本机正在控制它", "This device is controlling it")
                : connected && current?.ControlledBy == id ? Tr("它正在控制本机", "It is controlling this device")
                : connected && sameDomain && peerController == LocalId ? Tr("同域 · 本机为主控", "Same group · Controlled by this device")
                : connected && sameDomain && peerController == id ? Tr("同域 · 它为主控", "Same group · Controller")
                : connected && sameDomain && peerController is not null ? Tr($"同域 · 由 {DeviceName(peerController)} 控制", $"Same group · Controlled by {DeviceName(peerController)}")
                : connected && sameDomain ? Tr("同域 · 未获取控制权", "Same group · No controller")
                : connected && peerDomainSize >= 2 && peerController is not null ? Tr($"其他域 · 由 {DeviceName(peerController)} 控制", $"Other group · Controlled by {DeviceName(peerController)}")
                : connected && peerDomainSize >= 2 ? Tr("其他域 · 无主控", "Other group · No controller")
                : connected && joined ? Tr("已连接 · 单独放置", "Connected · Standalone")
                : connected ? Tr("已连接 · 未加入排列", "Connected · Not in layout")
                : sp is null ? Tr("离线", "Offline")
                : Pairing.Contains(id) ? Tr("正在连接…", "Connecting…")
                : PairFailures.TryGetValue(id, out var failure) ? failure
                : Tr("连接中", "Connecting");
            return new Dictionary<string, object?>
            {
                ["row_id"] = id,
                ["name"] = peer is not null ? DeviceName(id) : sp?.Hostname ?? id,
                ["network"] = sp?.NetworkName ?? "-",
                ["state"] = UseTitleBar ? OnlineText(connected || sp is not null) : state,
                ["state_detail"] = state,
                ["online_rank"] = connected ? (sameDomain ? 0 : 1) : (sp is not null ? 2 : 3)
            };
        })
        .OrderBy(r => (int)r["online_rank"]!)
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
        // 主程序支持图标按钮时：管理设备为电脑图标，“识别”放在“屏幕排列”标题旁
        bool icons = UseIcons;
        sections.Add(new UiSection
        {
            Id = "overview",
            Layout = UseTitleBar ? "title" : null,
            Compact = true,
            Items =
            [
                .. UseTitleBar ? Array.Empty<UiItem>() : [new UiItem { Key = "status", Type = "status", Value = J(BuildStatusText()) }],
                .. !icons ? [new UiItem { Key = "btn_identify", Type = "button", Label = Tr("识别", "Identify") }] : Array.Empty<UiItem>(),
                icons
                    ? new UiItem { Key = "btn_toggle", Type = "icon_button", Icon = UiIconNames.Mouse, Severity = ToggleSeverity, Label = ToggleLabel, Value = J(BuildToggleValue()) }
                    : new UiItem { Key = "btn_toggle", Type = "button", Label = ToggleLabel, Value = J(BuildToggleValue()) },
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
                Title = Tr("已配对设备", "Paired devices"),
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
                        Rows = []
                    }
                ]
            });
        }

        _schemaShape = SchemaShape();
        DeviceEntry entry = null!;
        MonitorInfo mon = null!;
        bool panel = MonitorPanel.Open && TrySelected(out entry, out mon);
        var unjoinedItem = new UiItem { Key = "unjoined_devices", Type = "chips", Value = J(BuildUnjoinedChips()) };
        var arrangeItems = new List<UiItem>();
        if (!HostSupportsHeaderChips) arrangeItems.Add(unjoinedItem);
        arrangeItems.Add(new UiItem { Key = "layout", Type = "screen_layout", Placeholder = Tr("正在读取显示器", "Reading displays"), Value = J(BuildLayoutValue()) });

        List<UiItem>? arrangeHeader = null;
        if (HostSupportsHeaderChips)
        {
            arrangeHeader = [unjoinedItem, new UiItem { Key = "btn_identify", Type = "button", Label = Tr("识别", "Identify") }];
        }
        else if (icons)
        {
            arrangeHeader = [new UiItem { Key = "btn_identify", Type = "button", Label = Tr("识别", "Identify") }];
        }
        sections.Add(new UiSection
        {
            Id = "arrange",
            Title = Tr("屏幕排列", "Screen layout"),
            // 排列画布占满剩余高度（主程序 2.0.9 起），页面不出现滚动条
            Fill = true,
            HeaderItems = arrangeHeader,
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
        var names = _peers.Select(p => DeviceName(p.Id))
            .OrderBy(n => n, StringComparer.CurrentCulture).ToArray();
        string tooltip = names.Length == 0
            ? Tr("尚未配对设备", "No paired devices")
            : Tr("已配对：", "Paired: ") + string.Join(Tr("、", ", "), names);
        return new { tooltip = $"{BuildStatusText()}\n{tooltip}" };
    }

    private static bool UseIcons => _host?.HasUiFeature(UiFeatures.SectionHeader) == true;

    /// <summary>获取控制权按钮（鼠标图标）：单独或未加入排列时禁用，持有当前域控制权为绿色，可点击获取/接管/释放。</summary>
    private static bool ToggleDisabled => !_capability.CanControlOthers || !_domains.CanAcquireControl(LocalId);

    private static string ToggleLabel
    {
        get
        {
            if (!_capability.CanControlOthers)
                return Tr("获取控制权 · 当前系统权限不支持控制其他设备", "Take control · System permissions do not allow controlling other devices");
            if (!_domains.CanAcquireControl(LocalId))
                return Tr("获取控制权 · 请先将本机与其他在线设备拼在一起", "Take control · Connect this device to another online device first");
            if (_domains.IsController(LocalId))
                return Tr("已获取控制权 · 点击释放", "Controlling this group · Click to release");
            if (_domains.ControllerOf(LocalId) is { } controller)
                return Tr($"获取控制权 · 当前由 {DeviceName(controller)} 控制（点击接管）", $"Take control · Controlled by {DeviceName(controller)} (click to take over)");
            return Tr("获取控制权 · 点击控制当前已连接的设备组", "Take control · Click to control this connected group");
        }
    }

    private static string? ToggleSeverity
    {
        get
        {
            if (ToggleDisabled) return null;
            if (_domains.IsController(LocalId)) return "success";
            if (_domains.ControllerOf(LocalId) is not null) return "info";
            return null;
        }
    }

    private static string ToggleTip
    {
        get
        {
            if (!_domains.CanAcquireControl(LocalId))
                return Tr("本机尚未与其他在线设备连接成域", "This device is not connected to another online device in a group");
            if (_domains.IsController(LocalId))
                return Tr("本机持有当前域控制权", "This device controls its group");
            if (_domains.ControllerOf(LocalId) is { } controller)
                return Tr($"当前域由 {DeviceName(controller)} 控制", $"Group is controlled by {DeviceName(controller)}");
            return Tr("当前域暂无控制方，可点击右上角鼠标图标获取控制权", "No controller in this group yet; click the mouse icon to take control");
        }
    }

    private static object BuildToggleValue() => new
    {
        label = ToggleLabel,
        icon = UiIconNames.Mouse,
        severity = ToggleSeverity,
        disabled = ToggleDisabled
    };

    private static Task UpdateValuesAsync(Dictionary<string, object?> values) =>
        _host?.UpdateValuesAsync(MainMenuId, values) ?? Task.CompletedTask;

    private static JsonElement J<T>(T value) => UiValues.Json(value);

    private static UiSelectOption Option<T>(string label, T value) => UiValues.Option(label, value);

    // ---------------- 发现 ----------------

    private static string? MetaId(ServicePeerInfo p) => ServicePeerMeta.DeviceId(p, Protocol.IsValidId);

    private static int MetaVersion(ServicePeerInfo p) => ServicePeerMeta.Version(p);

    private static IEnumerable<ServicePeerInfo> ServicePeersOf(string id) =>
        ServicePeerMeta.OrderByRoute(_servicePeers.Where(p => MetaId(p) == id && MetaVersion(p) == Protocol.Version));

    private static ServicePeerInfo? FindServicePeer(string id) => ServicePeersOf(id).FirstOrDefault(p => HostNetworks.IsTrustedNetwork(_networks, p.NetworkId));

    // ---------------- 持久化 ----------------

    private static void LoadState()
    {
        _settings = _store.Load<ShareSettings>("settings.json") ?? new ShareSettings();
        _settings.Receive ??= new();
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
        // 运行期控制权不跨重启恢复，避免离线重启后意外接管
        _doc.Controls = null;
        var known = KnownIds().ToHashSet();
        foreach (var id in _doc.Devices.Keys.Where(id => !known.Contains(id)).ToList()) _doc.Devices.Remove(id);
        // 兼容 2.1.x 旧布局文件：旧数据不含 joined 字段，迁移为已加入画布
        foreach (var entry in _doc.Devices.Values) entry.Joined ??= true;
    }

    private static void SaveDoc() => _store.Save("layout.json", _doc.WithoutControls());
}

internal sealed class ShareSettings
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("receive")] public ReceivePolicy Receive { get; set; } = new();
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
