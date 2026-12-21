using System.Globalization;
using System.Net;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using FileSharePlugin.Engine;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSharePlugin;

internal static class Program
{
    private const string MenuId = "main";
    private static readonly int MaxConcurrentDownloads = Math.Clamp(Environment.ProcessorCount, 4, 16);

    private static readonly object Lock = new();
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly SemaphoreSlim SchemaGate = new(1, 1);
    private static readonly SemaphoreSlim DownloadSlots = new(MaxConcurrentDownloads, MaxConcurrentDownloads);
    private static readonly SemaphoreSlim ListGate = new(1, 1);

    private static PluginHost? _host;
    private static JsonFileStore _files = null!;
    private static Settings _settings = new();
    private static string _deviceId = string.Empty;
    private static ShareStore _store = null!;
    private static ShareHasher? _hasher;
    private static FileShareServer? _server;
    private static bool _canPickFiles;
    private static bool _canPickFolder;
    private static bool _canOpenPath;
    /// <summary>临时反馈（连接宿主后创建）：主程序支持时为顶栏通知，否则为页面内的提示。</summary>
    private static PluginNotifier? _notices;
    /// <summary>已弹过通知的分享服务异常（同一错误不重复通知）。</summary>
    private static string? _notifiedBindError;
    /// <summary>主程序支持新界面组件时使用设计稿布局，否则保持原来的表格布局。</summary>
    private static bool _modern;
    private static bool _showSettings;
    /// <summary>主程序支持整页文件拖放：拖动文件进入插件区域即铺满拖放层，“分享文件”按钮直接打开文件选择框。</summary>
    private static bool _pageFileDrop;
    /// <summary>新布局：主程序支持 visibility 时拖放区平时收起，点“分享文件”展开（旧主程序回退）。</summary>
    private static bool _canToggleDrop;
    private static bool _dropOpen;
    /// <summary>主程序支持浮层但不支持整页拖放时：拖放区弹在“分享文件”按钮下方。</summary>
    private static bool _dropOverlay;
    /// <summary>主程序支持顶栏控件：刷新 / 全部下载 / 分享文件放到窗口顶栏，文件卡片不显示标题与空提示。</summary>
    private static bool _titleBarTools;
    /// <summary>新布局：还没选分享对象时拖入 / 选择的文件，选好对象后再分享。</summary>
    private static List<string> _pendingPaths = [];
    private static string _activitySeverity = "info";
    private static long _activityUntil;
    private const int NoticeMilliseconds = 8000;

    private static List<HostNetworkStatus> _networks = [];
    private static List<ServicePeerInfo> _servicePeers = [];

    /// <summary>在线的分享端（按设备 ID）及它们列给本机的文件。</summary>
    private static readonly Dictionary<string, RemotePeer> Peers = new(StringComparer.Ordinal);
    /// <summary>进行中 / 排队 / 失败的下载（键为“分享者|文件 id”）。</summary>
    private static readonly Dictionary<string, DownloadJob> Downloads = new(StringComparer.Ordinal);
    /// <summary>本次运行中下载完成的文件（键同上），值为版本与保存位置。</summary>
    private static readonly Dictionary<string, (string Sha256, string Path)> Completed = new(StringComparer.Ordinal);

    private static string? _editingShareId;
    private static bool _editAll;
    private static List<string> _editIds = [];
    private static string _addPaths = string.Empty;
    private static string _activity = string.Empty;
    private static string _lastValuesJson = string.Empty;
    private static string _deviceOptionsSignature = string.Empty;
    private static int _dirty = 1;

    public static async Task Main(string[] args)
    {
        var launch = PluginLaunchArgs.Parse(args, "file-share");
        _files = new JsonFileStore(launch.DataDirectory, Lock);
        _settings = _files.Load<Settings>("settings.json") ?? new Settings();
        _settings.Normalize();
        _deviceId = LoadOrCreateDeviceId();
        _store = new ShareStore(_files.PathOf("shares.json"));
        _store.Changed += MarkDirty;

        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                _networks = ev.Networks;
                _server?.SetBindAddresses(HostNetworks.RunningAddresses(_networks));
                MarkDirty();
                return Task.CompletedTask;
            },
            DiscoveryUpdated = ev =>
            {
                _servicePeers = ev.ServicePeers;
                OnServicePeersChanged();
                return Task.CompletedTask;
            },
            PageOpened = ev =>
            {
                if (ev.MenuId == MenuId) _ = Task.Run(RefreshRemoteListsAsync);
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MenuId, HandleUiActionAsync),
            NotifyAction = HandleNotifyActionAsync
        });
        await _host.ConnectAsync();
        _canPickFiles = _host.HasHostFeature(HostFeatures.PickFiles);
        _canPickFolder = _host.HasHostFeature(HostFeatures.PickFolder);
        _canOpenPath = _host.HasHostFeature(HostFeatures.OpenPath);
        _notices = new PluginNotifier(_host, SetLegacyActivity);
        _modern = FileShareUi.Supported(_host.HasUiFeature, _host.HasHostFeature);
        _pageFileDrop = _modern && _host.HasUiFeature(UiFeatures.PageFileDrop);
        _canToggleDrop = _modern && !_pageFileDrop && _host.HasUiFeature(UiFeatures.Visibility);
        _dropOverlay = _modern && !_pageFileDrop && _host.HasUiFeature(UiFeatures.Overlay);
        _titleBarTools = _modern && _host.HasUiFeature(UiFeatures.TitleControls);
        _networks = await _host.GetNetworksAsync();

        _hasher = new ShareHasher(_store);
        _server = new FileShareServer(_store);
        _server.Delivered += (_, _, name) => SetActivity(Tr($"{(string.IsNullOrWhiteSpace(name) ? "对方" : name)} 已下载你的分享",
            $"{(string.IsNullOrWhiteSpace(name) ? "Someone" : name)} downloaded your share"), "success");
        // 统一只经宿主端口网关（TCP 65000）接收连接，不再在虚拟 IP 上监听旧端口 39730
        _server.LegacyEnabled = false;
        if (_host.SupportsGateway)
        {
            try
            {
                await _server.StartGatewayAsync(_host);
            }
            catch (Exception ex)
            {
                SetActivity(Tr($"统一端口网关登记失败：{ex.Message}", $"Failed to register on port gateway: {ex.Message}"), "error");
            }
        }
        else
        {
            SetActivity(Tr("主程序不支持统一端口 65000 网关，请升级主程序", "Host doesn't support unified port 65000 gateway; please update the client"), "error");
        }

        await RebuildSchemaAsync();
        await _host.RegisterDiscoveryAsync(0, new { v = FileShareProtocol.Version, id = _deviceId });
        _servicePeers = await _host.GetServicePeersAsync();
        OnServicePeersChanged();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        _ = Task.Run(async () =>
        {
            long tick = 0;
            try
            {
                while (await timer.WaitForNextTickAsync())
                {
                    tick++;
                    if (tick % 4 == 0 && _store.Refresh()) _hasher?.Kick();
                    if (tick % 20 == 0) _ = Task.Run(RefreshRemoteListsAsync);
                    bool active;
                    lock (Lock) active = Downloads.Values.Any(d => d.Running);
                    // 新布局的提示条显示一段时间后自动隐藏
                    long until = Interlocked.Read(ref _activityUntil);
                    if (until != 0 && Environment.TickCount64 >= until && Interlocked.CompareExchange(ref _activityUntil, 0, until) == until) MarkDirty();
                    if (active || Interlocked.Exchange(ref _dirty, 0) == 1 || _hasher?.CurrentId is not null)
                    {
                        await Quietly.RunAsync(RefreshValuesAsync);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
        });

        await _host.Exited;

        timer.Dispose();
        lock (Lock)
        {
            foreach (var d in Downloads.Values) d.Cts?.Cancel();
        }
        if (_server is not null) await _server.DisposeAsync();
        if (_hasher is not null) await _hasher.DisposeAsync();
        await _host.DisposeAsync();
    }

    // ---------------- 界面操作 ----------------

    private static async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        switch (ev.Key)
        {
            case "new_audience" when ev.Value is { ValueKind: JsonValueKind.String } v:
                _settings.NewAllDevices = v.GetString() == "all";
                SaveSettings();
                await RebuildSchemaAsync();
                break;
            case "new_devices" when ev.Value is { ValueKind: JsonValueKind.Array } v:
                _settings.NewDeviceIds = ReadIds(v);
                SaveSettings();
                break;
            case "btn_add" when _dropOverlay:
                _dropOpen = !_dropOpen;
                await RebuildSchemaAsync();
                break;
            case FileShareUi.DropPanelId when ev.Action == UiOverlay.DismissAction:
                if (!_dropOpen) break;
                _dropOpen = false;
                await RebuildSchemaAsync();
                break;
            case "btn_add" when _canToggleDrop:
                _dropOpen = !_dropOpen;
                MarkDirty();
                await RefreshValuesAsync();
                break;
            case "btn_add":
                await PickAndAddAsync();
                break;
            case "files" when ev.RowId is { } rowId && rowId.StartsWith(FileShareUi.SharePrefix, StringComparison.Ordinal):
                await HandleShareRowAsync(ev.Action, rowId[FileShareUi.SharePrefix.Length..]);
                break;
            case "files" when ev.RowId is { } rowId && rowId.StartsWith(FileShareUi.IncomingPrefix, StringComparison.Ordinal):
                await HandleIncomingRowAsync(ev.Action, rowId[FileShareUi.IncomingPrefix.Length..]);
                break;
            case "add_paths" when ev.Value is { ValueKind: JsonValueKind.String } v:
                _addPaths = v.GetString() ?? string.Empty;
                break;
            case "btn_add_paths":
            {
                var paths = _addPaths.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(p => p.Trim('"')).Where(p => p.Length > 0).ToList();
                if (paths.Count == 0)
                {
                    SetActivity(Tr("请先输入文件路径", "Enter a file path first"), "warning");
                    break;
                }
                if (AddShares(paths))
                {
                    _addPaths = string.Empty;
                    await RebuildSchemaAsync();
                }
                break;
            }
            case "shares" when !string.IsNullOrEmpty(ev.RowId):
                await HandleShareRowAsync(ev.Action, ev.RowId);
                break;
            case "edit_audience" when ev.Value is { ValueKind: JsonValueKind.String } v:
                _editAll = v.GetString() == "all";
                await RebuildSchemaAsync();
                break;
            case "edit_devices" when ev.Value is { ValueKind: JsonValueKind.Array } v:
                _editIds = ReadIds(v);
                break;
            case "btn_edit_save":
                if (_editingShareId is { } id && _store.Get(id) is { } share)
                {
                    _store.SetAudience(id, _editAll, _editIds);
                    SetActivity(Tr($"已更新分享对象 {share.Name}", $"Updated recipients of {share.Name}"), "success");
                }
                _editingShareId = null;
                await RebuildSchemaAsync();
                break;
            case "btn_edit_cancel":
                _editingShareId = null;
                await RebuildSchemaAsync();
                break;
            case "btn_pick_dir":
                await PickDownloadDirectoryAsync();
                break;
            case "dl_dir_input" when ev.Value is { ValueKind: JsonValueKind.String } v:
                SetDownloadDirectory(v.GetString());
                break;
            case "btn_refresh":
                await RefreshRemoteListsAsync();
                SetActivity(Tr("已刷新文件列表", "File list refreshed"));
                break;
            case "incoming" when !string.IsNullOrEmpty(ev.RowId):
                await HandleIncomingRowAsync(ev.Action, ev.RowId);
                break;

            // ---- 新布局（拖放区、分享设置、全部下载、保存位置） ----
            case "drop" when ev.Action == "pick":
                if (_dropOverlay) _dropOpen = false; // 选好文件后弹出“分享 N 个文件”，拖放浮层收起
                await PickAndAddAsync();
                break;
            case "drop" when ev.Action == "drop" && ev.Value is { ValueKind: JsonValueKind.Array } v:
            {
                if (_dropOverlay) _dropOpen = false;
                var paths = v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!).Where(p => p.Length > 0).ToList();
                if (paths.Count > 0 && AddShares(paths)) await RebuildSchemaAsync();
                break;
            }
            case "drop" when ev.Action == "menu" && ev.Value is { ValueKind: JsonValueKind.String } v:
                await HandleSettingsMenuAsync(v.GetString());
                break;
            case "btn_settings_done":
                await CloseSettingsAsync(sharePending: true);
                break;
            case "btn_settings_cancel":
            case "settings" when ev.Action == UiOverlay.DismissAction:
                await CloseSettingsAsync(sharePending: false);
                break;
            case "edit" when ev.Action == UiOverlay.DismissAction:
                if (_editingShareId is null) break;
                _editingShareId = null;
                await RebuildSchemaAsync();
                break;
            case "btn_download_all":
                DownloadAll();
                break;
            case "dl_dir" when ev.Action == "change":
                await PickDownloadDirectoryAsync();
                break;
            case "dl_dir" when ev.Action == "open_dir":
                try
                {
                    Directory.CreateDirectory(_settings.DownloadDirectory);
                }
                catch
                {
                }
                await OpenPathAsync(_settings.DownloadDirectory, reveal: false);
                break;
        }
    }

    /// <summary>拖放区“⋯”菜单：新分享默认给所有人 / 指定设备（选指定设备时展开“分享设置”勾选设备）。</summary>
    private static async Task HandleSettingsMenuAsync(string? item)
    {
        switch (item)
        {
            case "aud_all":
                _settings.NewAllDevices = true;
                SaveSettings();
                SetActivity(Tr("新分享默认给所有人", "New shares go to everyone by default"));
                if (_pendingPaths.Count > 0)
                {
                    await CloseSettingsAsync(sharePending: true);
                    return;
                }
                _showSettings = false;
                break;
            case "aud_devices":
                _settings.NewAllDevices = false;
                SaveSettings();
                _showSettings = true;
                break;
            default:
                return;
        }
        await RebuildSchemaAsync();
    }

    private static async Task CloseSettingsAsync(bool sharePending)
    {
        var pending = _pendingPaths;
        if (sharePending && pending.Count > 0)
        {
            if (!_settings.NewAllDevices && _settings.NewDeviceIds.Count == 0)
            {
                SetActivity(Tr("请先选择分享对象", "Choose who to share with first"), "warning");
                return;
            }
            _pendingPaths = [];
            AddShares(pending, confirmed: true);
        }
        else
        {
            _pendingPaths = [];
        }
        _showSettings = false;
        await RebuildSchemaAsync();
    }

    /// <summary>开始下载所有“待下载 / 有新版本 / 已下载一部分”的文件（按 CPU 核数自适应并发，其余排队）。</summary>
    private static void DownloadAll()
    {
        List<(RemotePeer Peer, RemoteFileInfo File)> targets;
        lock (Lock)
        {
            targets = IncomingEntries().Where(e => FileShareUi.IsPending(e.State)).Select(e => (e.Peer, e.File)).ToList();
        }
        foreach (var (peer, file) in targets) StartDownload(peer, file);
        SetActivity(targets.Count == 0 ? Tr("没有待下载的文件", "No files to download")
            : Tr($"已开始下载 {targets.Count} 个文件", targets.Count == 1 ? "Started downloading 1 file" : $"Started downloading {targets.Count} files"));
    }

    /// <summary>请主程序打开文件 / 文件夹，或在文件管理器中显示（只传下载目录、本次下载完成的文件与分享列表里的文件）。</summary>
    private static async Task OpenPathAsync(string path, bool reveal)
    {
        if (_host is null || !_canOpenPath) return;
        try
        {
            bool revealed = await _host.OpenPathAsync(MenuId, path, reveal);
            if (revealed && !reveal) SetActivity(Tr("程序类文件已改为在文件夹中显示", "Program files are shown in their folder instead"));
        }
        catch (Exception ex)
        {
            SetActivity(Tr("无法打开该文件", "Can't open this file"), "error", ex.Message);
        }
    }

    private static async Task HandleShareRowAsync(string action, string id)
    {
        var share = _store.Get(id);
        if (share is null) return;
        switch (action)
        {
            case "edit":
                _editingShareId = id;
                _editAll = share.AllDevices;
                _editIds = [.. share.DeviceIds];
                await RebuildSchemaAsync();
                break;
            case "remove":
                _store.Remove(id);
                if (_editingShareId == id) _editingShareId = null;
                SetActivity(Tr($"已取消分享 {share.Name}", $"Stopped sharing {share.Name}"));
                await RebuildSchemaAsync();
                break;
            case "reveal":
                await OpenPathAsync(share.Path, reveal: true);
                break;
        }
    }

    private static async Task PickAndAddAsync()
    {
        if (_host is null) return;
        string[] paths;
        try
        {
            paths = await _host.PickFilesAsync(MenuId, Tr("选择要分享的文件", "Choose files to share"), allowMultiple: true);
        }
        catch (Exception ex)
        {
            SetActivity(Tr("无法打开文件选择框", "Can't open the file picker"), "error", ex.Message);
            return;
        }
        if (paths.Length == 0) return;
        if (AddShares(paths)) await RebuildSchemaAsync();
    }

    /// <summary>
    /// 添加分享；页面需要重建（有文件被加入，或新布局里弹出了“分享 N 个文件”）时返回 true。
    /// 新布局先记下文件、弹出浮层选分享对象（<paramref name="confirmed"/> 为 false），点“分享”后再按所选对象添加。
    /// </summary>
    private static bool AddShares(IReadOnlyList<string> paths, bool confirmed = false)
    {
        if (_modern && !confirmed)
        {
            // 每次新分享默认给所有人，需要时再改为指定用户
            if (_pendingPaths.Count == 0) _settings.NewAllDevices = true;
            _pendingPaths = _pendingPaths.Concat(paths).Distinct(StringComparer.Ordinal).ToList();
            _showSettings = true;
            return true;
        }
        bool all = _settings.NewAllDevices;
        var ids = _settings.NewDeviceIds;
        if (!all && ids.Count == 0)
        {
            SetActivity(Tr("请先选择分享对象", "Choose who to share with first"), "warning");
            return false;
        }
        var (added, skipped) = _store.Add(paths, all, ids);
        _hasher?.Kick();
        SetActivity(FileShareUi.AddSharesNotice(added.Count, skipped.Count, skipped.Count > 0 ? skipped[0].Reason : null),
            skipped.Count > 0 ? "warning" : "success");
        return added.Count > 0;
    }

    private static async Task PickDownloadDirectoryAsync()
    {
        if (_host is null) return;
        try
        {
            var path = await _host.PickFolderAsync(MenuId, Tr("选择下载目录", "Choose download folder"));
            if (path is not null) SetDownloadDirectory(path);
        }
        catch (Exception ex)
        {
            SetActivity(Tr("无法打开文件夹选择框", "Can't open the folder picker"), "error", ex.Message);
        }
    }

    private static void SetDownloadDirectory(string? path)
    {
        path = path?.Trim().Trim('"');
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            path = Path.GetFullPath(path);
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(Tr("需要完整路径", "A full path is required"));
            Directory.CreateDirectory(path);
        }
        catch (Exception ex)
        {
            SetActivity(Tr("下载目录无效", "Invalid download folder"), "error", ex.Message);
            return;
        }
        lock (Lock)
        {
            _settings.DownloadDirectory = path;
            SaveSettings();
        }
        SetActivity(Tr("下载目录已更改", "Download folder changed"), "success");
        _ = Quietly.RunAsync(RebuildSchemaAsync);
    }

    // ---------------- 接收：列表与下载 ----------------

    private static void OnServicePeersChanged()
    {
        var current = GroupServicePeers();
        _store.RememberDevices(current.Select(p => (p.Id, p.Name)));
        lock (Lock)
        {
            foreach (var id in Peers.Keys.Where(id => current.All(c => c.Id != id)).ToList()) Peers.Remove(id);
            foreach (var p in current)
            {
                if (Peers.TryGetValue(p.Id, out var existing))
                {
                    existing.Name = p.Name;
                    existing.Addresses = p.Addresses;
                }
                else
                {
                    Peers[p.Id] = new RemotePeer { Id = p.Id, Name = p.Name, Addresses = p.Addresses };
                }
            }
        }
        MarkDirty();
        _ = Task.Run(RefreshRemoteListsAsync);
    }

    /// <summary>发现服务里运行本插件（同一协议版本）的其他设备，同一设备在多个网络里的地址合并，直连与低延迟优先。</summary>
    private static List<(string Id, string Name, List<PeerAddress> Addresses)> GroupServicePeers()
    {
        var networks = _networks;
        return ServicePeerMeta.OrderByRoute(_servicePeers
                .Select(p => (Peer: p, Id: ServicePeerMeta.DeviceId(p, FileShareProtocol.IsValidDeviceId)))
                .Where(x => x.Id is not null && x.Id != _deviceId && ServicePeerMeta.Version(x.Peer) == FileShareProtocol.Version && IPAddress.TryParse(x.Peer.Ipv4, out _)),
                x => x.Peer)
            .GroupBy(x => x.Id!, StringComparer.Ordinal)
            .Select(g =>
            {
                var first = g.First().Peer;
                string name = string.IsNullOrWhiteSpace(first.Hostname) ? first.Ipv4 : first.Hostname.Trim();
                var addresses = g
                    .Where(x => PortGatewayClient.UsesGateway(x.Peer))
                    .Select(x => new PeerAddress(
                        IPAddress.Parse(x.Peer.Ipv4),
                        x.Peer.GatewayPort,
                        HostNetworks.LocalAddressFor(networks, x.Peer.NetworkId),
                        FileShareServer.GatewayService))
                    .ToList();
                return (g.Key, name, addresses);
            })
            .Where(x => x.addresses.Count > 0)
            .ToList();
    }

    private static async Task RefreshRemoteListsAsync()
    {
        if (!await ListGate.WaitAsync(0)) return;
        try
        {
            List<RemotePeer> peers;
            lock (Lock) peers = [.. Peers.Values];
            string myName = LocalName();
            await Task.WhenAll(peers.Select(async p =>
            {
                try
                {
                    var files = await FileShareClient.ListAsync(p.Addresses, _deviceId, myName, CancellationToken.None);
                    lock (Lock)
                    {
                        p.Files = files;
                        p.Error = null;
                    }
                }
                catch (Exception ex)
                {
                    lock (Lock) p.Error = ex is FileShareException ? ex.Message : Tr($"无法连接（{ex.Message}）", $"Can't connect ({ex.Message})");
                }
            }));
            MarkDirty();
        }
        finally
        {
            ListGate.Release();
        }
    }

    private static async Task HandleIncomingRowAsync(string action, string rowId)
    {
        if (action is "open" or "reveal")
        {
            string? done;
            lock (Lock) done = Completed.TryGetValue(rowId, out var c) ? c.Path : null;
            if (done is not null) await OpenPathAsync(done, reveal: action == "reveal");
            return;
        }
        HandleIncomingRow(action, rowId);
    }

    private static void HandleIncomingRow(string action, string rowId)
    {
        int sep = rowId.IndexOf('|');
        if (sep <= 0) return;
        string sharer = rowId[..sep], fileId = rowId[(sep + 1)..];
        RemotePeer? peer;
        RemoteFileInfo? file;
        lock (Lock)
        {
            peer = Peers.GetValueOrDefault(sharer);
            file = peer?.Files.FirstOrDefault(f => f.Id == fileId);
        }
        switch (action)
        {
            case "download" when peer is not null && file is not null:
                StartDownload(peer, file);
                // 顶栏通知（只在主程序支持通知时；旧主程序上行内的进度已经说明）
                if (_notices?.Enabled == true) SetActivity(Tr($"已开始下载 {file.Name}", $"Started downloading {file.Name}"));
                break;
            case "cancel":
                lock (Lock)
                {
                    if (Downloads.TryGetValue(rowId, out var job)) job.Cts?.Cancel();
                }
                break;
            case "discard" when peer is not null && file is not null:
                lock (Lock)
                {
                    if (Downloads.TryGetValue(rowId, out var job) && job.Running) return;
                    if (PartPath(peer.Id, file) is not { } part) return;
                    try
                    {
                        File.Delete(part);
                        if (_settings.PartialDirectories.Remove(PartName(peer.Id, file))) SaveSettings();
                        Downloads.Remove(rowId);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        SetActivity(Tr("未能删除下载进度", "Could not delete partial download"), "error", ex.Message);
                        return;
                    }
                }
                SetActivity(Tr($"已删除下载进度 {file.Name}", $"Deleted partial download of {file.Name}"));
                break;
        }
    }

    private static void StartDownload(RemotePeer peer, RemoteFileInfo file)
    {
        string key = $"{peer.Id}|{file.Id}";
        if (file.Sha256 is null) return;
        var partName = PartName(peer.Id, file);
        string directory;
        var job = new DownloadJob { Name = file.Name, Total = file.Size, Cts = new CancellationTokenSource(), Status = Tr("等待中", "Queued") };
        lock (Lock)
        {
            if (Downloads.TryGetValue(key, out var existing) && existing.Running) return;
            directory = ResolveDirectory(partName);
            _settings.PartialDirectories[partName] = directory;
            SaveSettings();
            Downloads[key] = job;
        }
        MarkDirty();
        _ = Task.Run(async () =>
        {
            var ct = job.Cts.Token;
            bool slot = false;
            try
            {
                await DownloadSlots.WaitAsync(ct);
                slot = true;
                job.Status = null;
                job.StartedTick = Environment.TickCount64;
                job.StartBytes = -1;
                List<PeerAddress> addresses;
                lock (Lock) addresses = peer.Addresses;
                string path = await FileShareClient.DownloadAsync(addresses, _deviceId, LocalName(), peer.Id, file, directory, p =>
                {
                    if (job.StartBytes < 0) job.StartBytes = p.Received;
                    job.Received = p.Received;
                    job.Verifying = p.Verifying;
                }, ct);
                lock (Lock)
                {
                    Downloads.Remove(key);
                    Completed[key] = (file.Sha256!, path);
                }
                NotifyDownloaded(file.Name, key);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                job.Error = Tr("已取消，已保留进度，可继续下载", "Canceled. Progress is kept, so you can resume");
                SetActivity(Tr($"已取消下载 {file.Name}", $"Canceled download of {file.Name}"));
            }
            catch (Exception ex)
            {
                job.Error = ex is FileShareException or IOException or UnauthorizedAccessException ? ex.Message : Tr($"下载失败：{ex.Message}", $"Download failed: {ex.Message}");
                SetActivity(Tr($"下载失败 {file.Name}", $"Download failed: {file.Name}"), "error", job.Error);
                if (ex is FileShareException { Code: FileShareProtocol.ErrorChanged or FileShareProtocol.ErrorNotFound or FileShareProtocol.ErrorOffline })
                {
                    _ = Task.Run(RefreshRemoteListsAsync);
                }
            }
            finally
            {
                if (slot) DownloadSlots.Release();
                lock (Lock)
                {
                    job.Running = false;
                    if (!Downloads.TryGetValue(key, out var next) || ReferenceEquals(next, job))
                    {
                        if (!File.Exists(SafeFileNames.Combine(directory, partName)) &&
                            _settings.PartialDirectories.Remove(partName)) SaveSettings();
                    }
                }
                MarkDirty();
            }
        });
    }

    private static string PartName(string sharer, RemoteFileInfo file) =>
        SafeFileNames.PartFileName(SafeFileNames.Sanitize(file.Name), sharer, file.Id, file.Sha256!);

    // 已有进度始终跟随创建它的目录，即使默认目录已变更或插件重启。
    private static string ResolveDirectory(string partName) =>
        SafeFileNames.DownloadDirectoryFor(_settings.DownloadDirectory, _settings.PartialDirectories, partName);

    private static string? PartPath(string sharerId, RemoteFileInfo file)
    {
        if (file.Sha256 is null) return null;
        try
        {
            string partName = PartName(sharerId, file);
            return SafeFileNames.Combine(ResolveDirectory(partName), partName);
        }
        catch
        {
            return null;
        }
    }

    // ---------------- 页面 ----------------

    private static void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    /// <summary>
    /// 临时反馈（severity：info / success / warning / error）：主程序支持 <c>ui.notify</c> 时弹出顶栏通知，不占用页面；
    /// 否则降级为原来的显示（旧布局的“最近动态”一行，新布局标题下方的提示条显示 8 秒），<paramref name="detail"/>（如错误原因）只在降级显示时接在后面。
    /// </summary>
    /// <summary>
    /// 下载完成：主程序支持通知按钮（2.1.0 起）时带“打开 / 位置”按钮，点击后切到本页并打开文件或在文件夹中显示；否则为普通通知。
    /// </summary>
    private static void NotifyDownloaded(string name, string key)
    {
        string text = Tr($"已下载 {name}", $"Downloaded {name}");
        if (_notices is { Enabled: true } && _host is { } host && host.HasHostFeature(HostFeatures.NotifyActions))
        {
            _ = host.NotifyAsync(text, [new UiNotifyAction { Id = "open", Label = Tr("打开", "Open") }, new UiNotifyAction { Id = "reveal", Label = Tr("位置", "Show in folder") }],
                notifyId: key, severity: UiNotifySeverities.Success);
            return;
        }
        SetActivity(text, "success");
    }

    /// <summary>通知按钮：打开文件需要本页正在显示，先切到本页。</summary>
    private static async Task HandleNotifyActionAsync(EventNotifyActionParams ev)
    {
        if (ev.NotifyId is not { Length: > 0 } key || ev.Action is not ("open" or "reveal")) return;
        try
        {
            if (_host is { } host) await host.NavigateToAsync(MenuId);
            await Task.Delay(300);
        }
        catch
        {
        }
        await HandleIncomingRowAsync(ev.Action, key);
    }

    private static void SetActivity(string text, string severity = "info", string? detail = null)
    {
        if (_notices is { Enabled: true } notices) notices.Show(text, severity);
        else SetLegacyActivity(string.IsNullOrWhiteSpace(detail) ? text : Tr($"{text}：{detail}", $"{text}: {detail}"), severity);
    }

    /// <summary>降级显示：旧主程序上原来的“最近动态” / 提示条。</summary>
    private static void SetLegacyActivity(string text, string severity)
    {
        _activity = $"{DateTime.Now:HH:mm:ss} {text}";
        _activitySeverity = severity;
        Interlocked.Exchange(ref _activityUntil, Environment.TickCount64 + NoticeMilliseconds);
        MarkDirty();
    }

    private static async Task RebuildSchemaAsync()
    {
        if (_host is not { IsConnected: true }) return;
        await SchemaGate.WaitAsync();
        try
        {
            var schema = BuildSchema();
            await _host.SetSchemaAsync(MenuId, schema);
            _lastValuesJson = string.Empty;
        }
        finally
        {
            SchemaGate.Release();
        }
        await RefreshValuesAsync();
    }

    private static async Task RefreshValuesAsync()
    {
        if (_host is not { IsConnected: true }) return;
        // 可选设备有变化（新设备上线、改名）时重建页面，更新多选列表
        if (DeviceOptionsSignature() != _deviceOptionsSignature)
        {
            await RebuildSchemaAsync();
            return;
        }
        await RefreshGate.WaitAsync();
        try
        {
            var values = _modern ? BuildModernValues() : new Dictionary<string, object?>
            {
                ["share_status"] = ShareStatusText(),
                ["shares"] = BuildShareRows(),
                ["incoming"] = BuildIncomingRows(out var progress),
                ["dl_progress"] = progress,
                ["activity"] = string.IsNullOrEmpty(_activity)
                    ? Tr("对方必须自己点“下载”才会接收文件，不会强制发送", "Others receive a file only when they click \"Download\". Nothing is pushed to them")
                    : _activity
            };
            string json = JsonSerializer.Serialize(values);
            if (json == _lastValuesJson) return;
            await _host.UpdateValuesAsync(MenuId, values);
            _lastValuesJson = json;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    private static string ShareStatusText()
    {
        var shares = _store.Snapshot();
        var parts = new List<string> { LocalName() };
        if (_server?.LastBindError is { } err) parts.Add(Tr($"分享服务异常：{err}", $"Share service error: {err}"));
        else if (_server?.ListeningCount == 0) parts.Add(Tr("暂无在线虚拟网络", "No network online"));
        parts.Add(shares.Count == 0 ? Tr("尚未分享文件", "No files shared yet")
            : Tr($"已分享 {shares.Count} 个 · 在线 {shares.Count(s => s.Online)} 个", $"{shares.Count} shared · {shares.Count(s => s.Online)} online"));
        if (_server?.ActiveUploads is > 0 and var n) parts.Add(Tr($"正在发送 {n} 个", $"Sending {n}"));
        return string.Join(" · ", parts);
    }

    private static List<Dictionary<string, object?>> BuildShareRows()
    {
        var names = DeviceNames();
        string? hashing = _hasher?.CurrentId;
        return _store.Snapshot()
            .OrderByDescending(s => s.SharedMs)
            .Select(s => new Dictionary<string, object?>
            {
                ["row_id"] = s.Id,
                ["name"] = s.Name,
                ["size"] = FormatSize(s.Size),
                ["audience"] = AudienceText(s.AllDevices, s.DeviceIds, names),
                ["state"] = !s.Online ? Tr("离线（文件已移动或删除）", "Offline (file moved or deleted)")
                    : s.Sha256 is null ? (s.Id == hashing ? Tr("在线 · 正在计算校验值", "Online · Computing checksum") : Tr("在线 · 等待计算校验值", "Online · Waiting to compute checksum"))
                    : Tr("在线", "Online"),
                ["downloads"] = DownloadsText(s, names)
            })
            .ToList();
    }

    private static List<Dictionary<string, object?>> BuildIncomingRows(out object? progress)
    {
        progress = null;
        var rows = new List<Dictionary<string, object?>>();
        DownloadJob? shown = null;
        lock (Lock)
        {
            foreach (var peer in Peers.Values.OrderBy(p => p.Name, StringComparer.CurrentCulture))
            {
                foreach (var f in peer.Files.OrderByDescending(f => f.SharedMs))
                {
                    string key = $"{peer.Id}|{f.Id}";
                    Downloads.TryGetValue(key, out var job);
                    bool running = job is { Running: true };
                    bool done = Completed.TryGetValue(key, out var c) && c.Sha256 == f.Sha256;
                    bool hasPart = !running && PartPath(peer.Id, f) is { } part && File.Exists(part);
                    string state;
                    if (running)
                    {
                        state = job!.Text();
                        shown ??= job;
                    }
                    else if (!f.Online) state = Tr("离线（文件已移动或删除）", "Offline (file moved or deleted)");
                    else if (peer.Error is { } err) state = Tr($"分享者暂时无法连接：{err}", $"Can't reach the sharer right now: {err}");
                    else if (job?.Error is { } jerr) state = jerr;
                    else if (done) state = Tr($"已下载：{Path.GetFileName(c.Path)}", $"Downloaded: {Path.GetFileName(c.Path)}");
                    else if (f.Sha256 is null) state = Tr("在线 · 分享端正在准备", "Online · Sharer is preparing");
                    else if (hasPart) state = Tr("在线 · 已下载一部分，可继续", "Online · Partly downloaded, can resume");
                    else if (Completed.ContainsKey(key)) state = Tr("在线 · 有新版本", "Online · New version available");
                    else state = Tr("在线", "Online");

                    rows.Add(new Dictionary<string, object?>
                    {
                        ["row_id"] = key,
                        ["name"] = f.Name,
                        ["size"] = FormatSize(f.Size),
                        ["sharer"] = peer.Name,
                        ["time"] = FormatTime(f.SharedMs),
                        ["state"] = state,
                        ["can_download"] = !running && f.Online && f.Sha256 is not null && peer.Error is null,
                        ["can_cancel"] = running,
                        ["can_discard"] = hasPart
                    });
                }
            }
        }
        if (shown is not null)
        {
            progress = new { value = shown.Total > 0 ? Math.Round(shown.Received * 100.0 / shown.Total, 1) : 100.0, text = $"{shown.Name} · {shown.Text()}" };
        }
        else
        {
            progress = new { value = 0, text = Tr("没有进行中的下载", "No downloads in progress") };
        }
        return rows;
    }

    // ---------------- 新布局 ----------------

    private sealed record IncomingEntry(string Key, RemotePeer Peer, RemoteFileInfo File, DownloadJob? Job, IncomingState State, bool HasPart);

    /// <summary>“接收文件”的全部条目（调用方持有 <see cref="Lock"/>）：状态判断顺序与旧布局的状态文字相同。</summary>
    private static List<IncomingEntry> IncomingEntries()
    {
        var list = new List<IncomingEntry>();
        foreach (var peer in Peers.Values.OrderBy(p => p.Name, StringComparer.CurrentCulture))
        {
            foreach (var f in peer.Files.OrderByDescending(f => f.SharedMs))
            {
                string key = $"{peer.Id}|{f.Id}";
                Downloads.TryGetValue(key, out var job);
                bool running = job is { Running: true };
                bool done = Completed.TryGetValue(key, out var c) && c.Sha256 == f.Sha256;
                bool hasPart = !running && PartPath(peer.Id, f) is { } part && File.Exists(part);
                var state = running ? IncomingState.Running
                    : !f.Online ? IncomingState.Offline
                    : peer.Error is not null ? IncomingState.PeerError
                    : job?.Error is not null ? IncomingState.Failed
                    : done ? IncomingState.Done
                    : f.Sha256 is null ? IncomingState.Preparing
                    : hasPart ? IncomingState.Partial
                    : Completed.ContainsKey(key) ? IncomingState.NewVersion
                    : IncomingState.Ready;
                list.Add(new IncomingEntry(key, peer, f, job, state, hasPart));
            }
        }
        return list;
    }

    private static Dictionary<string, object?> BuildModernValues()
    {
        // 分享和接收合在一个列表里，按分享时间从新到旧
        var files = new List<(long SharedMs, Dictionary<string, object?> Row)>();
        int pending = 0;
        lock (Lock)
        {
            foreach (var e in IncomingEntries())
            {
                if (FileShareUi.IsPending(e.State)) pending++;
                string? detail = e.State switch
                {
                    IncomingState.Running => e.Job!.Text(),
                    IncomingState.PeerError => e.Peer.Error,
                    IncomingState.Failed => e.Job?.Error,
                    _ => null
                };
                double? progress = e.State == IncomingState.Running && e.Job is { Status: null } j
                    ? (j.Total > 0 ? Math.Round(j.Received * 100.0 / j.Total, 1) : 100.0)
                    : null;
                files.Add((e.File.SharedMs, FileShareUi.IncomingRow(FileShareUi.IncomingPrefix + e.Key, e.File.Name, FormatSize(e.File.Size),
                    e.Peer.Name, e.State, detail, progress, e.HasPart, _canOpenPath)));
            }
        }

        var names = DeviceNames();
        string? hashing = _hasher?.CurrentId;
        foreach (var s in _store.Snapshot())
        {
            files.Add((s.SharedMs, FileShareUi.ShareRow(FileShareUi.SharePrefix + s.Id, s.Name, FormatSize(s.Size), AudienceText(s.AllDevices, s.DeviceIds, names),
                s.Downloads.Count == 0 ? null : DownloadsText(s, names), s.Online, s.Sha256 is not null, s.Id == hashing, _canOpenPath)));
        }

        // 提示条：最近动态显示 8 秒；没有动态时显示分享服务的异常
        object notice;
        if (Interlocked.Read(ref _activityUntil) != 0 && !string.IsNullOrEmpty(_activity))
        {
            notice = new { message = _activity, severity = _activitySeverity, visible = true };
        }
        else if (_server?.LastBindError is { } err && _notices?.Enabled != true)
        {
            // 旧主程序（没有顶栏通知）：显示在提示条里
            notice = new { message = Tr($"分享服务异常：{err}", $"Share service error: {err}"), severity = "error", visible = true };
        }
        else
        {
            notice = new { message = string.Empty, visible = false };
        }
        // 支持通知时分享服务异常只弹一次顶栏通知（同一错误不重复），页面上不常驻
        string? bindError = _server?.LastBindError;
        if (_notices?.Enabled == true && bindError != Interlocked.Exchange(ref _notifiedBindError, bindError) && bindError is not null)
        {
            _notices.Show(Tr("分享服务异常：" + bindError, "Share service error: " + bindError), UiNotifySeverities.Error);
        }

        var values = new Dictionary<string, object?>
        {
            ["notice"] = notice,
            ["files"] = files.OrderByDescending(f => f.SharedMs).Select(f => f.Row).ToList(),
            ["btn_add"] = new { label = _canToggleDrop ? FileShareUi.AddButtonLabel(_dropOpen) : Tr("分享文件", "Share files") },
            ["pending_badge"] = new { text = FileShareUi.PendingBadgeText(pending), severity = "info", visible = pending > 0 },
            ["pending_chips"] = pending > 0 ? new object[] { new { text = FileShareUi.PendingBadgeText(pending), tone = UiTones.Accent } } : Array.Empty<object>(),
            ["btn_download_all"] = new { disabled = pending == 0 },
            ["dl_dir"] = _settings.DownloadDirectory
        };
        if (!_pageFileDrop) values[UiVisibility.Key("drop")] = !_canToggleDrop || _dropOpen;
        return values;
    }

    private static UiPageSchema BuildSchema()
    {
        if (_modern)
        {
            _deviceOptionsSignature = DeviceOptionsSignature();
            SharedFile? editing = _editingShareId is { } eid ? _store.Get(eid) : null;
            return FileShareUi.BuildPage(new FileSharePageModel(
                _settings.NewAllDevices, _settings.NewDeviceIds, DeviceOptions(), _showSettings, _pendingPaths.Count,
                editing?.Name, _editAll, _editIds, _canOpenPath, _settings.DownloadDirectory, _canToggleDrop, _dropOpen, _dropOverlay,
                LegacyNotice: _notices?.Enabled != true, TitleBarTools: _titleBarTools, PageFileDrop: _pageFileDrop));
        }
        return BuildLegacySchema();
    }

    /// <summary>原来的表格布局（主程序不支持新界面组件时使用）。</summary>
    private static UiPageSchema BuildLegacySchema()
    {
        var options = DeviceOptions();
        _deviceOptionsSignature = DeviceOptionsSignature();
        var sections = new List<UiSection>();

        var shareItems = new List<UiItem>
        {
            new() { Key = "share_status", Type = "status", Label = Tr("本机", "This device"), Value = J(string.Empty) },
            new()
            {
                Key = "new_audience", Type = "radio", Label = Tr("分享给", "Share with"),
                Subtitle = Tr("“所有人”包括现在和以后加入的所有设备、所有网络", "\"Everyone\" includes all devices on all networks, now and later"),
                Value = J(_settings.NewAllDevices ? "all" : "devices"),
                Options = [UiValues.Option(Tr("所有人", "Everyone"), "all"), UiValues.Option(Tr("指定用户", "Specific users"), "devices")]
            }
        };
        if (!_settings.NewAllDevices) shareItems.Add(DeviceChecklist("new_devices", options, _settings.NewDeviceIds));
        if (_canPickFiles)
        {
            shareItems.Add(new UiItem { Key = "btn_add", Type = "button", Label = Tr("添加文件", "Add files"), Primary = true });
        }
        else
        {
            shareItems.Add(new UiItem
            {
                Key = "add_paths", Type = "textarea", Label = Tr("文件路径", "File paths"),
                Placeholder = Tr("当前主程序不支持文件选择框（需 2.0.1 及以上），请粘贴文件完整路径，每行一个",
                    "This app version has no file picker (needs 2.0.1 or later). Paste full file paths, one per line"),
                Value = J(_addPaths)
            });
            shareItems.Add(new UiItem { Key = "btn_add_paths", Type = "button", Label = Tr("添加", "Add") });
        }
        shareItems.Add(new UiItem
        {
            Key = "shares",
            Type = "table",
            Placeholder = Tr("还没有分享文件。分享只记录路径，不复制文件；文件留在原处就一直在线",
                "No shared files yet. Sharing only records the path and doesn't copy the file. It stays online as long as it stays where it is"),
            Columns =
            [
                new() { Key = "name", Label = Tr("文件", "File") },
                new() { Key = "size", Label = Tr("大小", "Size") },
                new() { Key = "audience", Label = Tr("分享给", "Shared with") },
                new() { Key = "state", Label = Tr("状态", "Status") },
                new() { Key = "downloads", Label = Tr("已下载", "Downloaded by") }
            ],
            RowActions =
            [
                new() { Id = "edit", Label = Tr("改对象", "Change recipients") },
                new() { Id = "remove", Label = Tr("取消分享", "Stop sharing") }
            ],
            Rows = []
        });
        sections.Add(new UiSection { Id = "share", Title = Tr("我分享的文件", "My shared files"), Items = shareItems });

        if (_editingShareId is { } editId && _store.Get(editId) is { } editing)
        {
            var editItems = new List<UiItem>
            {
                new()
                {
                    Key = "edit_audience", Type = "radio", Label = Tr("分享给", "Share with"),
                    Value = J(_editAll ? "all" : "devices"),
                    Options = [UiValues.Option(Tr("所有人", "Everyone"), "all"), UiValues.Option(Tr("指定用户", "Specific users"), "devices")]
                }
            };
            if (!_editAll) editItems.Add(DeviceChecklist("edit_devices", options, _editIds));
            editItems.Add(new UiItem { Key = "btn_edit_cancel", Type = "button", Label = Tr("取消", "Cancel") });
            editItems.Add(new UiItem { Key = "btn_edit_save", Type = "button", Label = Tr("保存", "Save"), Primary = true });
            sections.Add(new UiSection { Id = "edit", Title = Tr($"修改分享对象 · {editing.Name}", $"Change recipients · {editing.Name}"), Items = editItems });
        }

        var incomingItems = new List<UiItem>();
        if (_canPickFolder)
        {
            incomingItems.Add(new UiItem { Key = "dl_dir", Type = "status", Label = Tr("下载目录", "Download folder"), Value = J(_settings.DownloadDirectory) });
            incomingItems.Add(new UiItem { Key = "btn_pick_dir", Type = "button", Label = Tr("更改目录", "Change folder") });
        }
        else
        {
            incomingItems.Add(new UiItem
            {
                Key = "dl_dir_input", Type = "input", Label = Tr("下载目录", "Download folder"),
                Subtitle = Tr("输入完整路径后离开输入框即生效", "Enter a full path. It applies when you leave the box"),
                Value = J(_settings.DownloadDirectory)
            });
        }
        incomingItems.Add(new UiItem { Key = "btn_refresh", Type = "button", Label = Tr("刷新", "Refresh") });
        incomingItems.Add(new UiItem
        {
            Key = "incoming",
            Type = "table",
            Placeholder = Tr("暂时没有分享给你的文件（对方也需要安装并启用本插件）",
                "No files shared with you yet (the other device also needs this plugin installed and enabled)"),
            Columns =
            [
                new() { Key = "name", Label = Tr("文件", "File") },
                new() { Key = "size", Label = Tr("大小", "Size") },
                new() { Key = "sharer", Label = Tr("分享者", "Shared by") },
                new() { Key = "time", Label = Tr("分享时间", "Shared at") },
                new() { Key = "state", Label = Tr("状态", "Status") }
            ],
            RowActions =
            [
                new() { Id = "download", Label = Tr("下载", "Download"), WhenKey = "can_download", WhenEquals = J(true) },
                new() { Id = "cancel", Label = Tr("取消", "Cancel"), WhenKey = "can_cancel", WhenEquals = J(true) },
                new() { Id = "discard", Label = Tr("删进度", "Delete progress"), WhenKey = "can_discard", WhenEquals = J(true) }
            ],
            Rows = []
        });
        incomingItems.Add(new UiItem { Key = "dl_progress", Type = "progress", Label = Tr("下载进度", "Download progress"), Value = J(0) });
        incomingItems.Add(new UiItem { Key = "activity", Type = "status", Label = Tr("最近动态", "Recent activity"), Value = J(string.Empty) });
        sections.Add(new UiSection { Id = "incoming", Title = Tr("分享给我的文件", "Shared with me"), Items = incomingItems });

        return new UiPageSchema { Sections = sections };
    }

    private static UiItem DeviceChecklist(string key, List<(string Id, string Label)> options, List<string> selected) =>
        FileShareUi.DeviceChecklist(key, options, selected);

    /// <summary>可选的设备：当前在线的设备和以前见过的设备（离线的标注“离线”）。</summary>
    private static List<(string Id, string Label)> DeviceOptions()
    {
        HashSet<string> online;
        lock (Lock) online = Peers.Keys.ToHashSet(StringComparer.Ordinal);
        return DeviceNames()
            .OrderBy(kv => online.Contains(kv.Key) ? 0 : 1)
            .ThenBy(kv => kv.Value, StringComparer.CurrentCulture)
            .Select(kv => (kv.Key, online.Contains(kv.Key) ? kv.Value : Tr($"{kv.Value}（离线）", $"{kv.Value} (offline)")))
            .ToList();
    }

    private static string DeviceOptionsSignature() =>
        string.Join("\n", DeviceOptions().Select(o => $"{o.Id}={o.Label}"));

    private static Dictionary<string, string> DeviceNames()
    {
        var names = _store.KnownDevices();
        lock (Lock)
        {
            foreach (var p in Peers.Values) names[p.Id] = p.Name;
        }
        return names;
    }

    private static string AudienceText(bool all, IReadOnlyCollection<string> ids, Dictionary<string, string>? names = null)
    {
        if (all) return Tr("所有人", "Everyone");
        if (ids.Count == 0) return Tr("未选择设备（无人可见）", "No devices selected (visible to no one)");
        names ??= DeviceNames();
        var labels = ids.Select(id => names.GetValueOrDefault(id) ?? Tr("未知设备", "Unknown device")).ToList();
        return JoinNames(labels);
    }

    private static string DownloadsText(SharedFile s, Dictionary<string, string> names)
    {
        if (s.Downloads.Count == 0) return "-";
        var labels = s.Downloads.Select(d => names.GetValueOrDefault(d.DeviceId) is { Length: > 0 } n ? n : string.IsNullOrWhiteSpace(d.Name) ? Tr("未知设备", "Unknown device") : d.Name).ToList();
        return JoinNames(labels);
    }

    /// <summary>设备名列表：最多列出 3 个，其余合计。</summary>
    private static string JoinNames(List<string> labels) => labels.Count <= 3
        ? string.Join(Tr("、", ", "), labels)
        : Tr($"{string.Join("、", labels.Take(3))} 等 {labels.Count} 台", $"{string.Join(", ", labels.Take(3))} and {labels.Count - 3} more");

    internal static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{UiNumberFormat.Number(v)} {units[u]}";
    }

    private static string FormatTime(long ms) =>
        ms <= 0 ? "-" : DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string LocalName() => HostNetworks.LocalName(_networks);

    private static JsonElement J<T>(T value) => UiValues.Json(value);

    private static List<string> ReadIds(JsonElement array) =>
        array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
            .Where(FileShareProtocol.IsValidDeviceId).Distinct(StringComparer.Ordinal).ToList();

    private static void SaveSettings()
    {
        lock (Lock) _files.Save("settings.json", _settings);
    }

    private static string LoadOrCreateDeviceId()
    {
        var identity = _files.Load<DeviceIdentity>("identity.json");
        if (identity is not null && FileShareProtocol.IsValidDeviceId(identity.DeviceId)) return identity.DeviceId;
        identity = new DeviceIdentity { DeviceId = Guid.NewGuid().ToString("N") };
        _files.Save("identity.json", identity);
        return identity.DeviceId;
    }

    private sealed class DeviceIdentity
    {
        public string DeviceId { get; set; } = string.Empty;
    }

    private sealed class Settings
    {
        public string DownloadDirectory { get; set; } = string.Empty;
        public Dictionary<string, string> PartialDirectories { get; set; } = new();
        public bool NewAllDevices { get; set; } = true;
        public List<string> NewDeviceIds { get; set; } = [];

        public void Normalize()
        {
            PartialDirectories ??= new();
            // 旧版本默认直接下载到“下载”文件夹：改为其中的 Easytier_FileShare
            if (string.IsNullOrWhiteSpace(DownloadDirectory) || !Path.IsPathFullyQualified(DownloadDirectory) ||
                SafeFileNames.IsBareSystemDownloads(DownloadDirectory))
            {
                DownloadDirectory = SafeFileNames.DefaultDownloadDirectory();
            }
            NewDeviceIds = (NewDeviceIds ?? []).Where(FileShareProtocol.IsValidDeviceId).Distinct(StringComparer.Ordinal).ToList();
        }
    }

    private sealed class RemotePeer
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public List<PeerAddress> Addresses { get; set; } = [];
        public List<RemoteFileInfo> Files { get; set; } = [];
        public string? Error { get; set; }
    }

    private sealed class DownloadJob
    {
        public string Name { get; init; } = string.Empty;
        public long Total { get; init; }
        public CancellationTokenSource Cts { get; init; } = new();
        public volatile bool Running = true;
        public long Received;
        public bool Verifying;
        public long StartedTick;
        public long StartBytes = -1;
        public string? Status;
        public string? Error;

        public string Text()
        {
            if (Status is { } s) return s;
            if (Verifying) return Tr("正在校验 SHA-256", "Verifying SHA-256");
            double pct = Total > 0 ? Received * 100.0 / Total : 100;
            double secs = (Environment.TickCount64 - StartedTick) / 1000.0;
            long delta = StartBytes >= 0 ? Received - StartBytes : 0;
            string speed = secs > 0.5 && delta > 0 ? $" · {FormatSize((long)(delta / secs))}/s" : string.Empty;
            return Tr($"下载中 {UiNumberFormat.Number(pct)}%{speed}", $"Downloading {UiNumberFormat.Number(pct)}%{speed}");
        }
    }
}
