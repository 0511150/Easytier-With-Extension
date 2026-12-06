using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using McpShare.Apps;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;

namespace McpShare;

/// <summary>对端共享（配对）请求（本机用户确认）。</summary>
internal sealed record PairRequest(string DeviceName, string Ip);

/// <summary>某个 AI 应用的读取结果。</summary>
internal sealed record AppState(IReadOnlyList<AppMcpEntry> Entries, string? Error, bool Installed);

/// <summary>其他设备（运行本插件）的目录。</summary>
internal sealed class RemoteDevice
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public string NetworkId { get; set; } = string.Empty;
    public string NetworkName { get; set; } = string.Empty;
    /// <summary>对方插件的目录协议版本（发现服务 meta.v）；与本机不同时不能共享。</summary>
    public int Version { get; set; }
    public int Rev { get; set; } = -1;
    public CatalogDocument? Catalog { get; set; }
    public string? Error { get; set; }
    public bool Online { get; set; }
}

/// <summary>本机列表的一行：按名称合并各应用里的同名 MCP，以及本插件添加的服务。</summary>
internal sealed record LocalRow(string Name, McpDefinition Definition, IReadOnlySet<string> Apps, bool Conflict, LocalService? Service);

/// <summary>
/// 插件主体：读取各 AI 应用的 MCP、在组网里提供本机服务、读取组网内其他设备的目录、把组网服务（直连地址）写入应用。网关回调（<see cref="IGatewayHost"/>）也在这里。
/// </summary>
internal sealed partial class McpShareApp : IGatewayHost, IAsyncDisposable
{
    public const string MenuId = "main";
    private static readonly TimeSpan ConsentWait = TimeSpan.FromSeconds(60);

    private readonly object _lock = new();
    private readonly SemaphoreSlim _uiGate = new(1, 1);
    private readonly SemaphoreSlim _remoteGate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly PluginHost _host;
    private bool _iconsUploaded;
    private readonly JsonFileStore _files;
    private readonly Settings _settings;
    private readonly string _deviceId;
    private readonly IReadOnlyList<IAppAdapter> _adapters;
    private readonly Dictionary<string, AppState> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteDevice> _remotes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpProbeResult> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _probing = new(StringComparer.Ordinal);
    /// <summary>读取工具时所用定义的指纹：定义变了才重新读取，其余只在手动刷新时读取。</summary>
    private readonly ConcurrentDictionary<string, string> _probeFp = new(StringComparer.Ordinal);
    /// <summary>同时读取工具的数量上限（启动时 stdio MCP 各要启动一个进程）。</summary>
    private readonly SemaphoreSlim _probeGate = new(3, 3);
    private int _metaDirty;
    /// <summary>本机用户拒绝某台设备的共享请求后，60 秒内不再询问。</summary>
    private readonly ConcurrentDictionary<string, DateTime> _pairRejectedUntil = new(StringComparer.Ordinal);
    /// <summary>正在向这些设备发送共享请求（受 _lock 保护）。</summary>
    private readonly HashSet<string> _pairing = new(StringComparer.Ordinal);
    /// <summary>本次运行已自动发起过共享的设备（信任网络内，每台最多一次；受 _lock 保护）。</summary>
    private readonly HashSet<string> _autoPairTried = new(StringComparer.Ordinal);
    private readonly Gateway _gateway;
    private readonly ConsentPrompt<PairRequest> _consent;
    private readonly CancellationTokenSource _cts = new();
    private AppConfigWatcher? _watcher;
    private List<CliInfo> _clis = [];
    private bool _cliScanning;
    /// <summary>命令行工具至少检测完成过一次（之前不按检测结果过滤）。</summary>
    private bool _clisScanned;
    private List<HostNetworkStatus> _networks = [];
    private List<ServicePeerInfo> _servicePeers = [];
    private readonly Dictionary<string, List<HostPeerInfo>> _peers = new(StringComparer.Ordinal);
    private int _rev;
    private int _dirty = 1;

    public McpShareApp(PluginLaunchArgs launch)
    {
        _files = new JsonFileStore(launch.DataDirectory, _lock, McpJson.Indented);
        _settings = _files.Load<Settings>("settings.json") ?? new Settings();
        _settings.Normalize();
        _deviceId = LoadOrCreateDeviceId();
        _adapters = AppAdapters.CreateAll(AppEnvironment.Current());
        _gateway = new Gateway(this, deferCatalog: true);
        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                lock (_lock) _networks = ev.Networks;
                Quietly.Fire(SyncGatewayAsync);
                MarkDirty();
                return Task.CompletedTask;
            },
            PeersUpdated = ev =>
            {
                lock (_lock) _peers[ev.NetworkId] = ev.Peers;
                return Task.CompletedTask;
            },
            DiscoveryUpdated = ev =>
            {
                lock (_lock) _servicePeers = ev.ServicePeers;
                Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: true));
                return Task.CompletedTask;
            },
            PageOpened = ev =>
            {
                if (ev.MenuId != MenuId) return Task.CompletedTask;
                Quietly.Fire(async () =>
                {
                    await RefreshValuesAsync(force: true);
                    await RefreshRemotesAsync(onlyChanged: false);
                });
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MenuId, HandleUiActionAsync)
        });
        _consent = new ConsentPrompt<PairRequest>(
            rebuildPage: RebuildSchemaAsync,
            showPage: () => _host.HasUiFeature(UiFeatures.GlobalOverlay) ? Task.CompletedTask : _host.NavigateToAsync(MenuId),
            showStatus: text => _host.UpdateValuesAsync(MenuId, new Dictionary<string, object?> { [ConsentPrompt<PairRequest>.StatusKey] = text }),
            statusText: (r, s) => $"{r.DeviceName} 请求与你共享 MCP：同意后双方可以使用对方的全部 MCP 与命令行工具 · {s} 秒后自动拒绝");
    }

    public async Task RunAsync()
    {
        await _host.ConnectAsync();
        // 应用图标上传一次，勾选列头用 asset: 引用；主程序不支持资源时直接发 base64
        _iconsUploaded = await _host.PutAssetsAsync(_adapters.Select(a => (Id: AppIcons.AssetId(a.Id), Data: AppIcons.Png(a.Id)))
            .Where(x => x.Data is not null).Select(x => (x.Id, x.Data!)));
        List<HostNetworkStatus> networks = await _host.GetNetworksAsync();
        lock (_lock) _networks = networks;

        foreach (var a in _adapters) ReloadApp(a.Id);
        _watcher = new AppConfigWatcher(_adapters, id =>
        {
            ReloadApp(id);
            MarkDirty();
        });
        EnsurePortsInRange();
        ReconcileServices();

        await RebuildSchemaAsync();
        // 主程序有统一端口网关时目录经网关（65000 属于主程序），旧主程序上插件自己监听 65000；先登记网关再登记发现
        await _gateway.StartCatalogAsync(_host.SupportsGateway ? _host : null);
        await SyncGatewayAsync();
        await _host.RegisterDiscoveryAsync(CatalogProtocol.Port, DiscoveryMeta());
        List<ServicePeerInfo> peers = await _host.GetServicePeersAsync();
        lock (_lock) _servicePeers = peers;
        await LoadPeersAsync();

        Quietly.Fire(ScanClisAsync);
        Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
        ProbeMissing();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        _ = Task.Run(async () =>
        {
            long tick = 0;
            try
            {
                while (await timer.WaitForNextTickAsync())
                {
                    tick++;
                    if (tick % 15 == 0) Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                    if (tick % 60 == 0)
                    {
                        _gateway.RecheckDirect();
                        Quietly.Fire(RefreshExpiringTokensAsync);
                        Quietly.Fire(LoadPeersAsync);
                    }
                    if (tick % 3 == 0) MarkDirty(); // 会话数等实时状态
                    if (Interlocked.Exchange(ref _metaDirty, 0) == 1)
                    {
                        // 工具读取完成后通知其他设备重新读取目录（合并成每秒最多一次）
                        Interlocked.Increment(ref _rev);
                        Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
                    }
                    if (Interlocked.Exchange(ref _dirty, 0) == 1) await Quietly.RunAsync(() => RefreshValuesAsync(force: false));
                }
            }
            catch (ObjectDisposedException)
            {
            }
        });

        await _host.Exited;
        timer.Dispose();
    }

    private void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    private Task NotifyAsync(string text, string severity = UiNotifySeverities.Info) => Quietly.RunAsync(() => _host.NotifyAsync(text, severity));

    private void SaveSettings()
    {
        _files.Save("settings.json", _settings);
        Interlocked.Increment(ref _rev);
        Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
        MarkDirty();
    }

    private object DiscoveryMeta() => new { v = CatalogProtocol.Version, id = _deviceId, rev = Volatile.Read(ref _rev) };

    private string LoadOrCreateDeviceId()
    {
        var identity = _files.Load<DeviceIdentity>("identity.json");
        if (identity is not null && CatalogProtocol.IsValidDeviceId(identity.DeviceId)) return identity.DeviceId;
        identity = new DeviceIdentity { DeviceId = Guid.NewGuid().ToString("N") };
        _files.Save("identity.json", identity);
        return identity.DeviceId;
    }

    private sealed class DeviceIdentity
    {
        public string DeviceId { get; set; } = string.Empty;
    }

    private string SelfName
    {
        get { lock (_lock) return HostNetworks.LocalName(_networks); }
    }

    private async Task LoadPeersAsync()
    {
        try
        {
            var peers = await _host.Ipc.SendRequestAsync<List<HostPeerInfo>>(IpcMethods.HostGetPeers, new GetPeersParams()) ?? [];
            lock (_lock)
            {
                _peers.Clear();
                foreach (var g in peers.GroupBy(p => p.NetworkId)) _peers[g.Key] = g.ToList();
            }
        }
        catch
        {
        }
    }

    // ---------------- 本机 AI 应用 ----------------

    private void ReloadApp(string appId)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return;
        AppState state;
        try
        {
            state = new AppState(adapter.Read(), null, adapter.IsInstalled());
        }
        catch (Exception ex)
        {
            state = new AppState([], ex.Message, adapter.IsInstalled());
        }
        lock (_lock) _apps[appId] = state;
        ReconcileServices();
    }

    /// <summary>
    /// 让服务与本机列表一致：各应用里的 MCP 与检测到的命令行工具各自动对应一个服务（与本机共享的设备即可使用，没有单独的“发布”），
    /// 应用里的定义变了服务跟着变，没有端口或端口不在段内的在段内分配；随后读取还没读过（或定义变了）的 MCP 的工具。
    /// </summary>
    /// <remarks>应用里暂时没有的自动服务不删除（只是不显示、不提供），重新出现时沿用原来的端口，其他设备写入的地址不用改。</remarks>
    private void ReconcileServices()
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var row in BuildLocalRowsLocked().Where(r => r.Apps.Count > 0))
            {
                var kind = row.Definition.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
                var s = row.Service;
                if (s is null)
                {
                    _settings.Services.Add(new LocalService
                    {
                        Id = ServiceIds.Unique(ServiceIds.FromName(row.Name), id => _settings.Services.Any(x => x.Id == id)),
                        Name = row.Name,
                        Kind = kind,
                        Definition = row.Definition.Clone(),
                        Auto = true
                    });
                    changed = true;
                }
                else if (s.Kind != kind || s.Definition.Fingerprint() != row.Definition.Fingerprint())
                {
                    s.Kind = kind;
                    s.Definition = row.Definition.Clone();
                    changed = true;
                }
            }
            // Full Shell Access For CLI：开启后才有对应的服务（关闭时保留，重新开启沿用原端口）
            if (_settings.ShellEnabled && !_settings.Services.Any(x => x.Kind == ServiceKind.Shell))
            {
                _settings.Services.Add(new LocalService
                {
                    Id = ServiceIds.Unique(ShellAccess.ServiceId, id => _settings.Services.Any(x => x.Id == id)),
                    Name = ShellAccess.DisplayName,
                    Kind = ServiceKind.Shell,
                    Auto = true
                });
                changed = true;
            }
            foreach (var c in _clis)
            {
                if (_settings.Services.Any(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, c.Path))) continue;
                _settings.Services.Add(new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(c.Name), id => _settings.Services.Any(x => x.Id == id)),
                    Name = c.DisplayName,
                    Kind = ServiceKind.Cli,
                    CliPath = c.Path,
                    CliDescription = c.Description,
                    Auto = true
                });
                changed = true;
            }
            changed |= AssignPortsLocked();
        }
        if (changed)
        {
            SaveSettings();
            Quietly.Fire(SyncGatewayAsync);
        }
        ProbeMissing();
        MarkDirty();
    }

    private List<LocalRow> BuildLocalRowsLocked()
    {
        var rows = new List<LocalRow>();
        var byName = new Dictionary<string, List<AppMcpEntry>>(StringComparer.Ordinal);
        foreach (var a in _adapters)
        {
            if (!_apps.TryGetValue(a.Id, out var st)) continue;
            foreach (var e in st.Entries)
            {
                if (!byName.TryGetValue(e.Name, out var list)) byName[e.Name] = list = [];
                list.Add(e);
            }
        }
        foreach (var (name, entries) in byName)
        {
            var def = entries[0].Definition;
            bool conflict = entries.Select(e => e.Definition.Fingerprint()).Distinct().Count() > 1;
            var service = _settings.Services.FirstOrDefault(s => s.Kind != ServiceKind.Cli && s.Name == name);
            rows.Add(new LocalRow(name, def, entries.Select(e => e.AppId).ToHashSet(StringComparer.Ordinal), conflict, service));
        }
        // 本插件里添加的 MCP（没有写入任何应用也列出）；应用里已经没有的自动服务不列出
        foreach (var s in _settings.Services.Where(s => s.Kind != ServiceKind.Cli && !s.Auto && !byName.ContainsKey(s.Name)))
        {
            rows.Add(new LocalRow(s.Name, s.Definition, new HashSet<string>(), false, s));
        }
        return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<LocalRow> LocalRows()
    {
        lock (_lock) return BuildLocalRowsLocked();
    }

    /// <summary>写入一个应用：应用不支持 HTTP 时改写成本插件的 stdio 客户端桥。</summary>
    private McpDefinition DefinitionForApp(IAppAdapter adapter, McpDefinition def)
    {
        if (!def.IsRemote || adapter.SupportsRemote) return def.Clone();
        var exe = Environment.ProcessPath ?? "McpShare";
        // 请求头（组网服务的配对密钥等）经 --header 交给桥
        List<string> args = ["--stdio-bridge", def.Url ?? string.Empty];
        foreach (var (k, v) in def.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)) args.AddRange(["--header", $"{k}: {v}"]);
        return McpDefinition.ForCommand(exe, args);
    }

    private bool WriteToApp(string appId, string name, McpDefinition def, string source)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return false;
        try
        {
            var written = DefinitionForApp(adapter, def);
            adapter.Upsert(name, written);
            lock (_lock)
            {
                _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
                _settings.Bindings.Add(new AppBinding { AppId = appId, EntryName = name, Fingerprint = written.Fingerprint(), Source = source });
            }
            ReloadApp(appId);
            return true;
        }
        catch (Exception ex)
        {
            Quietly.Fire(() => NotifyAsync($"写入 {adapter.Name} 失败：{Shorten(ex.Message, 40)}", UiNotifySeverities.Error));
            return false;
        }
    }

    private bool RemoveFromApp(string appId, string name)
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == appId);
        if (adapter is null) return false;
        try
        {
            adapter.Remove(name);
            lock (_lock) _settings.Bindings.RemoveAll(b => b.AppId == appId && b.EntryName == name);
            ReloadApp(appId);
            return true;
        }
        catch (Exception ex)
        {
            Quietly.Fire(() => NotifyAsync($"修改 {adapter.Name} 失败：{Shorten(ex.Message, 40)}", UiNotifySeverities.Error));
            return false;
        }
    }

    private static string Shorten(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    // ---------------- 探测 ----------------

    /// <summary>读取还没读过（或定义变了）的本机 MCP 的工具；启动时读取一次，之后只在手动刷新时重新读取。</summary>
    private void ProbeMissing()
    {
        foreach (var row in LocalRows())
        {
            string key = "l:" + row.Name;
            if (_probeFp.TryGetValue(key, out var fp) && fp == row.Definition.Fingerprint()) continue;
            ProbeDefinition(key, row.Definition);
        }
    }

    /// <summary>重新读取本机列表一行的工具（手动刷新）。</summary>
    private void ProbeRow(LocalRow row) => ProbeDefinition("l:" + row.Name, row.Definition);

    /// <summary>连接 MCP 并读取工具列表，结果显示在列表行里，也放进给其他设备的目录。</summary>
    private void ProbeDefinition(string key, McpDefinition def, IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        if (!_probing.TryAdd(key, 0)) return;
        _probeFp[key] = def.Fingerprint();
        MarkDirty();
        _ = Task.Run(async () =>
        {
            try
            {
                await _probeGate.WaitAsync(_cts.Token);
                try
                {
                    var headers = new Dictionary<string, string>(def.Headers, StringComparer.OrdinalIgnoreCase);
                    if (extraHeaders is not null) foreach (var kv in extraHeaders) headers[kv.Key] = kv.Value;
                    if (extraHeaders is null && await FreshAuthorizationAsync(def, _cts.Token) is { } auth) headers["Authorization"] = auth;
                    _probes[key] = def.IsRemote
                        ? await McpClient.ProbeHttpAsync(def.Url ?? string.Empty, headers, def.Transport, TimeSpan.FromSeconds(15), _cts.Token)
                        : await McpClient.ProbeStdioAsync(def, TimeSpan.FromSeconds(45), _cts.Token);
                }
                finally
                {
                    _probeGate.Release();
                }
            }
            catch
            {
            }
            finally
            {
                _probing.TryRemove(key, out _);
                if (key.StartsWith("l:", StringComparison.Ordinal)) Interlocked.Exchange(ref _metaDirty, 1);
                MarkDirty();
            }
        });
    }

    // ---------------- 命令行工具 ----------------

    private async Task ScanClisAsync()
    {
        List<string> custom;
        lock (_lock)
        {
            if (_cliScanning) return;
            _cliScanning = true;
            custom = [.. _settings.CustomClis];
        }
        MarkDirty();
        try
        {
            var found = await CliCatalog.DetectAsync(custom, _cts.Token);
            lock (_lock)
            {
                _clis = found.Where(c => !_settings.HiddenClis.Contains(c.Name)).ToList();
                _clisScanned = true;
            }
            ReconcileServices();
            await SyncGatewayAsync();
        }
        finally
        {
            List<CliInfo> scanned;
            lock (_lock)
            {
                _cliScanning = false;
                scanned = [.. _clis];
            }
            Interlocked.Increment(ref _rev);
            Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
            MarkDirty();
        }
    }

    /// <summary>Windows 上管理员 shell 的助手（开启管理员权限后启动）。</summary>
    public ElevatedShell? ElevatedShell { get; private set; }

    public CliTarget CliTargetFor(LocalService service)
    {
        if (service.Kind == ServiceKind.Shell)
        {
            bool admin;
            lock (_lock) admin = _settings.ShellAdmin;
            var (shellPath, _, shellName) = ShellAccess.Resolve();
            return new CliTarget(service.Id, ShellAccess.DisplayName, shellPath, shellName, "本机 shell", null, SelfName, IsShell: true, Admin: admin);
        }
        CliInfo? info;
        lock (_lock) info = _clis.FirstOrDefault(c => PathEquals(c.Path, service.CliPath));
        string path = service.CliPath ?? string.Empty;
        return new CliTarget(service.Id, info?.DisplayName ?? service.Name, path, info?.Version ?? string.Empty,
            service.CliDescription ?? info?.Description ?? "命令行工具", service.CliCwd, SelfName);
    }

    private static bool PathEquals(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>命令行工具被调用：只追加到数据目录的 audit.log（页面不显示）。</summary>
    public void OnCliCall(CliCallRecord record)
    {
        try
        {
            File.AppendAllText(_files.PathOf("audit.log"), JsonSerializer.Serialize(record, McpJson.Options) + "\n");
        }
        catch
        {
        }
    }

    // ---------------- 组网服务 ----------------

    /// <summary>
    /// 当前在组网里提供的服务：本插件里添加的与各应用里的 MCP（HTTPS 的互联网服务各设备可直接访问，不提供），
    /// 以及检测到的命令行工具。
    /// </summary>
    private List<LocalService> ServedServices()
    {
        lock (_lock)
        {
            var inApps = _apps.Values.SelectMany(a => a.Entries).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            return _settings.Services.Where(s => s.Port != 0 && s.Kind switch
            {
                ServiceKind.Cli => !_clisScanned || _clis.Any(c => PathEquals(c.Path, s.CliPath)),
                ServiceKind.Shell => _settings.ShellEnabled,
                _ => (!s.Auto || inApps.Contains(s.Name)) && IsServable(s.Definition)
            }).ToList();
        }
    }

    /// <summary>能否在组网里提供：本机 http:// 地址、本机已登录的 https:// 服务（转发时附上本机令牌）或 stdio 命令。</summary>
    private bool IsServable(McpDefinition def) => def.IsRemote
        ? Uri.TryCreate(def.Url, UriKind.Absolute, out var u) && (u.Scheme == "http" || (u.Scheme == "https" && !HasAuthorizationHeader(def) && HasToken(def.Url)))
        : !string.IsNullOrWhiteSpace(def.Command);

    private async Task SyncGatewayAsync()
    {
        await _syncGate.WaitAsync();
        try
        {
            IReadOnlyList<IPAddress> addresses;
            lock (_lock) addresses = HostNetworks.RunningAddresses(_networks);
            _gateway.SetAddresses(addresses);
            await _gateway.SyncServicesAsync(ServedServices());
        }
        finally
        {
            _syncGate.Release();
        }
        MarkDirty();
    }

    /// <summary>访问某台设备时使用的本机地址（本机在该网络里的虚拟 IP）。</summary>
    private IPAddress? LocalBindFor(RemoteDevice d)
    {
        lock (_lock) return HostNetworks.LocalAddressFor(_networks, d.NetworkId);
    }

    /// <summary>在发布端口段里分配一个端口。</summary>
    private int AllocatePort(string? exceptServiceId = null)
    {
        lock (_lock)
        {
            for (int p = _settings.PortStart; p <= _settings.PortEnd; p++)
            {
                if (p == CatalogProtocol.Port) continue;
                if (_settings.Services.Any(s => s.Id != exceptServiceId && s.Port == p)) continue;
                if (!Gateway.IsPortFree(p)) continue;
                return p;
            }
        }
        return 0;
    }

    /// <summary>
    /// 给没有端口、端口不在段内或与其他服务冲突的服务在段内分配端口（HTTP 服务的原端口在段内时沿用）。须持有 _lock。
    /// </summary>
    private bool AssignPortsLocked()
    {
        bool changed = false;
        foreach (var s in _settings.Services)
        {
            bool bad = s.Port == 0 || s.Port == CatalogProtocol.Port || !_settings.InPortRange(s.Port)
                       || _settings.Services.Any(x => x.Id != s.Id && x.Port == s.Port);
            if (!bad) continue;
            int wanted = s.Kind == ServiceKind.Http && Uri.TryCreate(s.Definition.Url, UriKind.Absolute, out var u) ? u.Port : 0;
            s.Port = 0;
            s.Port = wanted > 0 && wanted != CatalogProtocol.Port && _settings.InPortRange(wanted) && !_settings.Services.Any(x => x.Id != s.Id && x.Port == wanted)
                ? wanted
                : AllocatePort(s.Id);
            changed = true;
        }
        return changed;
    }

    /// <summary>端口段改变后（或启动时）把段外的服务端口重新分配到段内。</summary>
    private void EnsurePortsInRange()
    {
        bool changed;
        lock (_lock) changed = AssignPortsLocked();
        if (changed) SaveSettings();
    }

    // ---------------- 共享（配对）与访问控制 ----------------

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private bool IsSelf(IPAddress ip)
    {
        ip = Normalize(ip);
        // 发现服务说这个地址属于另一台设备时不是本机（同一台电脑上运行多个实例测试时也成立）
        if (DeviceIdForIp(ip.ToString()) is { } other && other != _deviceId) return false;
        if (ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)) return true;
        lock (_lock) return _networks.Any(n => HostNetworks.ParseAddress(n.Ipv4)?.Equals(ip) == true);
    }

    /// <summary>对方主程序有统一端口网关（发现里带网关端口）时，目录经它的网关访问；否则直连对方插件的 65000。</summary>
    private bool CatalogViaGateway(string ip)
    {
        lock (_lock)
        {
            return _servicePeers.Any(p => HostNetworks.StripPrefix(p.Ipv4) == ip && EasyTierExt.PluginKit.PortGatewayClient.UsesGateway(p));
        }
    }

    /// <summary>来源 IP 对应的设备 ID（运行本插件的设备，由发现服务给出）。</summary>
    private string? DeviceIdForIp(string ip)
    {
        lock (_lock)
        {
            return _servicePeers.Where(p => HostNetworks.StripPrefix(p.Ipv4) == ip)
                .Select(p => ServicePeerMeta.DeviceId(p, CatalogProtocol.IsValidDeviceId)).FirstOrDefault(id => id is not null);
        }
    }

    private string NameForIp(string ip)
    {
        lock (_lock)
        {
            var sp = _servicePeers.FirstOrDefault(p => HostNetworks.StripPrefix(p.Ipv4) == ip && p.Hostname.Length > 0);
            if (sp is not null) return sp.Hostname;
            var peer = _peers.Values.SelectMany(l => l).FirstOrDefault(p => HostNetworks.StripPrefix(p.Ipv4) == ip && p.Hostname.Length > 0);
            return peer?.Hostname ?? ip;
        }
    }

    /// <summary>本机完全信任该地址所在的网络（主程序高级设置“完全信任该网络”）：无需配对。</summary>
    private bool IsTrustedIp(IPAddress ip)
    {
        lock (_lock) return HostNetworks.IsTrustedAddress(_networks, Normalize(ip));
    }

    /// <summary>按密钥找配对记录（密钥用定长比较）；发现服务认识该 IP 且设备不符时不算。</summary>
    private PairedDevice? PairedFor(IPEndPoint remote, string? key)
    {
        if (!PairedDevice.IsValidKey(key)) return null;
        var bytes = System.Text.Encoding.ASCII.GetBytes(key!.ToLowerInvariant());
        PairedDevice? found;
        lock (_lock)
        {
            found = _settings.Paired.FirstOrDefault(p => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(p.Key), bytes));
        }
        if (found is null) return null;
        var known = DeviceIdForIp(Normalize(remote.Address).ToString());
        return known is null || known == found.DeviceId ? found : null;
    }

    /// <summary>本机与请求方的共享状态。</summary>
    private string ShareStateFor(IPEndPoint remote, string? key, out bool trusted)
    {
        trusted = false;
        if (IsSelf(remote.Address)) return CatalogShareState.Shared;
        trusted = IsTrustedIp(remote.Address);
        var paired = PairedFor(remote, key);
        if (paired is { Paused: true }) return CatalogShareState.Paused;
        return paired is not null || trusted ? CatalogShareState.Shared : CatalogShareState.None;
    }

    public McpCaller DescribeCaller(IPEndPoint remote)
    {
        string ip = Normalize(remote.Address).ToString();
        var id = DeviceIdForIp(ip);
        return new McpCaller(id is null ? DeviceKeys.ForIp(ip) : DeviceKeys.ForId(id), NameForIp(ip), ip);
    }

    public Task<AccessDecision> AuthorizeAsync(LocalService service, IPEndPoint remote, string? key, CancellationToken ct) =>
        Task.FromResult(ShareStateFor(remote, key, out _) switch
        {
            CatalogShareState.Shared => AccessDecision.Allow,
            CatalogShareState.Paused => AccessDecision.Deny($"{SelfName} 暂停了与你的 MCP 共享"),
            _ => AccessDecision.Deny($"没有与 {SelfName} 共享 MCP：请在 MCP 共享的“设备”中共享")
        });

    // ---------------- 目录（本机作为服务端） ----------------

    public CatalogDocument BuildCatalog(IPEndPoint remote, string? claimedId, string claimedName, string? key)
    {
        string state = ShareStateFor(remote, key, out bool trusted);
        var doc = new CatalogDocument
        {
            Id = _deviceId,
            Name = SelfName,
            Os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
            State = state,
            Trusted = trusted
        };
        if (state != CatalogShareState.Shared) return doc;
        var services = ServedServices();
        List<CliInfo> clis;
        lock (_lock) clis = [.. _clis];
        foreach (var s in services)
        {
            var status = _gateway.StatusOf(s.Id);
            var entry = new CatalogService
            {
                Id = s.Id,
                Name = s.Name,
                Kind = s.Kind.ToString().ToLowerInvariant(),
                Port = s.Port,
                Path = s.PublicPath,
                Running = status?.Running ?? false,
                Error = status?.Error,
                Sessions = status?.Sessions ?? 0
            };
            if (s.Kind is ServiceKind.Cli or ServiceKind.Shell)
            {
                var target = CliTargetFor(s);
                var tools = CliBackend.ToolDefinitions(target);
                entry.ServerName = "easytier-cli-" + s.Id;
                if (target.IsShell) entry.Admin = target.Admin;
                entry.ToolCount = tools.Count;
                entry.Tools = tools.Select(t => new CatalogTool { Name = JsonRpc.GetString(t, "name") ?? string.Empty, Description = JsonRpc.GetString(t, "description") }).ToList();
            }
            else if (_probes.TryGetValue("l:" + s.Name, out var probe) && probe.Ok)
            {
                entry.ServerName = probe.ServerName;
                entry.ToolCount = probe.Tools.Count;
                entry.Tools = probe.Tools.Select(t => new CatalogTool { Name = t.Name, Description = t.Description }).ToList();
            }
            doc.Services.Add(entry);
        }
        foreach (var c in clis)
        {
            doc.Clis.Add(new CatalogCli
            {
                Name = c.Name,
                DisplayName = c.DisplayName,
                Version = c.Version
            });
        }
        return doc;
    }

    /// <summary>对方请求配对：本机信任对方所在网络时直接同意，否则请本机用户确认（对方自动发起的请求不弹确认，直接拒绝）。</summary>
    public async Task<CatalogReply> PairAsync(IPEndPoint remote, string? claimedId, string claimedName, CatalogPairBody body, CancellationToken ct)
    {
        string ip = Normalize(remote.Address).ToString();
        if (claimedId is null || claimedId == _deviceId) return new CatalogReply { Ok = false, Message = "设备 ID 无效" };
        if (!PairedDevice.IsValidKey(body.Key)) return new CatalogReply { Ok = false, Message = "密钥无效" };
        if (DeviceIdForIp(ip) is { } known && known != claimedId) return new CatalogReply { Ok = false, Message = "设备 ID 与发现服务不符" };
        string name = NameForIp(ip);
        if (name == ip && claimedName.Length > 0) name = claimedName;

        bool accepted;
        if (IsTrustedIp(remote.Address)) accepted = true;
        else if (body.Auto) return new CatalogReply { Ok = false, Message = "对方没有信任该网络" };
        else
        {
            if (_pairRejectedUntil.TryGetValue(claimedId, out var until) && until > DateTime.UtcNow) return new CatalogReply { Ok = false, Message = "对方刚刚拒绝过，请稍后再试" };
            bool shown = false;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ConsentWait);
            accepted = await _consent.AskAsync(new PairRequest(name, ip), ConsentWait, cts.Token, answered: _ => shown = true).ConfigureAwait(false);
            if (!accepted)
            {
                // 用户拒绝（或超时未处理）：60 秒内不再打扰；另一个请求正在等待确认时没有显示，不算拒绝
                if (shown) _pairRejectedUntil[claimedId] = DateTime.UtcNow.AddSeconds(60);
                return new CatalogReply { Ok = false, Message = shown ? "对方没有同意" : "对方正在处理其他请求" };
            }
        }
        if (!accepted) return new CatalogReply { Ok = false, Message = "对方没有同意" };
        lock (_lock)
        {
            _settings.Paired.RemoveAll(p => p.DeviceId == claimedId);
            _settings.Paired.Add(new PairedDevice { DeviceId = claimedId, Name = name, Key = body.Key.ToLowerInvariant(), PairedAt = DateTime.Now });
        }
        SaveSettings();
        await NotifyAsync($"已与 {name} 共享 MCP", UiNotifySeverities.Success).ConfigureAwait(false);
        Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
        return new CatalogReply { Ok = true };
    }

    public CatalogReply Unpair(IPEndPoint remote, string? claimedId, string? key)
    {
        var paired = PairedFor(remote, key);
        if (paired is null || (claimedId is not null && paired.DeviceId != claimedId)) return new CatalogReply { Ok = false, Message = "没有配对" };
        lock (_lock) _settings.Paired.RemoveAll(p => p.DeviceId == paired.DeviceId);
        SaveSettings();
        Quietly.Fire(() => NotifyAsync($"{paired.Name} 取消了 MCP 共享"));
        Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
        return new CatalogReply { Ok = true };
    }

    // ---------------- 与其他设备共享（本机发起） ----------------

    private string? KeyFor(string deviceId)
    {
        lock (_lock) return _settings.Paired.FirstOrDefault(p => p.DeviceId == deviceId)?.Key;
    }

    /// <summary>请求与某台设备共享。<paramref name="auto"/>：本机信任该网络时自动发起，对方不信任时静默失败。</summary>
    private async Task PairWithAsync(RemoteDevice device, bool auto)
    {
        lock (_lock)
        {
            if (!_pairing.Add(device.Id)) return;
        }
        MarkDirty();
        try
        {
            if (!auto) await NotifyAsync($"已向 {device.Name} 发送共享请求，等待对方同意");
            var key = PairedDevice.NewKey();
            var reply = await CatalogClient.PairAsync(device.Ip, CatalogViaGateway(device.Ip), _deviceId, SelfName, LocalBindFor(device), key, auto, _cts.Token);
            if (reply.Ok)
            {
                lock (_lock)
                {
                    _settings.Paired.RemoveAll(p => p.DeviceId == device.Id);
                    _settings.Paired.Add(new PairedDevice { DeviceId = device.Id, Name = device.Name, Key = key, PairedAt = DateTime.Now });
                }
                SaveSettings();
                await NotifyAsync($"已与 {device.Name} 共享 MCP", UiNotifySeverities.Success);
            }
            else if (!auto)
            {
                await NotifyAsync($"{device.Name}：{reply.Message}", UiNotifySeverities.Warning);
            }
        }
        finally
        {
            lock (_lock) _pairing.Remove(device.Id);
            MarkDirty();
        }
        await RefreshRemotesAsync(onlyChanged: false);
    }

    /// <summary>取消与某台设备的共享：通知对方，删除配对与写入应用的对方服务条目。</summary>
    private async Task UnpairWithAsync(string deviceId)
    {
        PairedDevice? paired;
        RemoteDevice? device;
        lock (_lock)
        {
            paired = _settings.Paired.FirstOrDefault(p => p.DeviceId == deviceId);
            _remotes.TryGetValue(deviceId, out device);
        }
        if (paired is null) return;
        if (device is { Online: true })
        {
            await CatalogClient.UnpairAsync(device.Ip, CatalogViaGateway(device.Ip), _deviceId, SelfName, LocalBindFor(device), paired.Key, _cts.Token);
        }
        List<AppBinding> bindings;
        lock (_lock)
        {
            _settings.Paired.RemoveAll(p => p.DeviceId == deviceId);
            bindings = _settings.Bindings.Where(b => b.Source.StartsWith($"remote:{deviceId}/", StringComparison.Ordinal)).ToList();
        }
        foreach (var b in bindings) RemoveFromApp(b.AppId, b.EntryName);
        SaveSettings();
        await SyncGatewayAsync();
        await NotifyAsync($"已取消与 {paired.Name} 的 MCP 共享");
        await RefreshRemotesAsync(onlyChanged: false);
    }

    private void SetPaused(string deviceId, bool paused)
    {
        string? name;
        lock (_lock)
        {
            var p = _settings.Paired.FirstOrDefault(x => x.DeviceId == deviceId);
            if (p is null) return;
            p.Paused = paused;
            name = p.Name;
        }
        SaveSettings();
        Quietly.Fire(() => NotifyAsync(paused ? $"已暂停与 {name} 的共享：对方暂时不能使用本机的 MCP" : $"已恢复与 {name} 的共享"));
    }

    // ---------------- 组网内其他设备 ----------------

    private async Task RefreshRemotesAsync(bool onlyChanged)
    {
        if (!await _remoteGate.WaitAsync(0)) return;
        try
        {
            List<ServicePeerInfo> peers;
            lock (_lock) peers = [.. _servicePeers];
            var online = new Dictionary<string, ServicePeerInfo>(StringComparer.Ordinal);
            foreach (var p in ServicePeerMeta.OrderByRoute(peers))
            {
                var id = ServicePeerMeta.DeviceId(p, CatalogProtocol.IsValidDeviceId);
                if (id is null || id == _deviceId || online.ContainsKey(id)) continue;
                online[id] = p;
            }
            static int MetaInt(ServicePeerInfo p, string name) =>
                p.Meta.ValueKind == JsonValueKind.Object && p.Meta.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
            var fetch = new List<(RemoteDevice Device, string Ip)>();
            lock (_lock)
            {
                foreach (var d in _remotes.Values) d.Online = online.ContainsKey(d.Id);
                foreach (var (id, p) in online)
                {
                    if (!_remotes.TryGetValue(id, out var d)) _remotes[id] = d = new RemoteDevice { Id = id };
                    int rev = MetaInt(p, "rev");
                    var ip = HostNetworks.StripPrefix(p.Ipv4) ?? string.Empty;
                    bool changed = d.Rev != rev || d.Ip != ip || d.Catalog is null;
                    d.Name = p.Hostname.Length > 0 ? p.Hostname : ip;
                    d.Ip = ip;
                    d.NetworkId = p.NetworkId;
                    d.NetworkName = p.NetworkName;
                    d.Version = MetaInt(p, "v");
                    d.Rev = rev;
                    d.Online = true;
                    if (d.Version != CatalogProtocol.Version)
                    {
                        d.Catalog = null;
                        d.Error = "插件版本不兼容";
                        continue;
                    }
                    if (!onlyChanged || changed) fetch.Add((d, ip));
                }
            }
            await Task.WhenAll(fetch.Select(async f =>
            {
                try
                {
                    var doc = await CatalogClient.GetAsync(f.Ip, CatalogViaGateway(f.Ip), _deviceId, SelfName, LocalBindFor(f.Device), KeyFor(f.Device.Id), _cts.Token);
                    lock (_lock)
                    {
                        f.Device.Catalog = doc;
                        f.Device.Error = null;
                        if (doc.Name.Length > 0) f.Device.Name = doc.Name;
                    }
                }
                catch (Exception ex)
                {
                    lock (_lock) f.Device.Error = McpClient.Describe(ex);
                }
            }));
            SyncRemoteBindings();
            // 本机完全信任的网络：自动与其中未共享的设备共享（每台每次运行一次；对方不信任时静默失败）
            var auto = new List<RemoteDevice>();
            lock (_lock)
            {
                foreach (var d in _remotes.Values)
                {
                    if (!d.Online || d.Catalog is not { State: CatalogShareState.None } || _pairing.Contains(d.Id)) continue;
                    if (!HostNetworks.IsTrustedNetwork(_networks, d.NetworkId) || !_autoPairTried.Add(d.Id)) continue;
                    auto.Add(d);
                }
            }
            foreach (var d in auto) Quietly.Fire(() => PairWithAsync(d, auto: true));
        }
        finally
        {
            _remoteGate.Release();
            MarkDirty();
        }
    }

    /// <summary>
    /// 组网服务写进应用的定义：直接访问对方的 <c>http://虚拟 IP:端口/路径</c>，请求头带配对密钥（不经本机转发）。
    /// </summary>
    private McpDefinition RemoteDefinition(RemoteDevice device, CatalogService service)
    {
        var def = McpDefinition.ForUrl($"http://{device.Ip}:{service.Port}{service.Path}");
        if (KeyFor(device.Id) is { Length: > 0 } key) def.Headers[CatalogProtocol.KeyHeader] = key;
        return def;
    }

    /// <summary>
    /// 对方的地址、端口或密钥变了（或是旧版写入的 127.0.0.1 挂载地址）：把写进应用的组网服务改成当前的直连地址。
    /// 对方离线或已不再提供该服务时保持原样。
    /// </summary>
    private void SyncRemoteBindings()
    {
        List<(AppBinding Binding, McpDefinition Def)> updates = [];
        lock (_lock)
        {
            foreach (var b in _settings.Bindings.Where(b => b.Source.StartsWith("remote:", StringComparison.Ordinal)))
            {
                var parts = b.Source["remote:".Length..].Split('/', 2);
                if (parts.Length != 2 || !_remotes.TryGetValue(parts[0], out var d) || !d.Online || d.Ip.Length == 0) continue;
                if (d.Catalog?.Services.FirstOrDefault(s => s.Id == parts[1]) is not { } svc) continue;
                var adapter = _adapters.FirstOrDefault(a => a.Id == b.AppId);
                if (adapter is null) continue;
                var def = RemoteDefinition(d, svc);
                if (DefinitionForApp(adapter, def).Fingerprint() != b.Fingerprint) updates.Add((b, def));
            }
        }
        foreach (var (b, def) in updates) WriteToApp(b.AppId, b.EntryName, def, b.Source);
        if (updates.Count > 0) SaveSettings();
    }

    /// <summary>远端服务写进本机应用时使用的名称。</summary>
    private static string RemoteEntryName(RemoteDevice device, CatalogService service) =>
        ServiceIds.FromName($"{service.Name}-{device.Name}");

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _consent.Cancel();
        _watcher?.Dispose();
        await _gateway.DisposeAsync();
        if (ElevatedShell is { } elevated) await elevated.DisposeAsync();
        await _host.DisposeAsync();
    }

    /// <summary>开启 / 关闭 shell 共享或管理员权限；Windows 上开启管理员权限时启动经 UAC 确认的助手。</summary>
    private async Task SetShellAsync(bool? enabled, bool? admin)
    {
        lock (_lock)
        {
            if (enabled is { } e) _settings.ShellEnabled = e;
            if (admin is { } a) _settings.ShellAdmin = a;
        }
        SaveSettings();
        bool wantHelper;
        lock (_lock) wantHelper = _settings.ShellEnabled && _settings.ShellAdmin && OperatingSystem.IsWindows() && !ShellAccess.IsPrivileged;
        if (wantHelper) await StartElevatedShellAsync();
        else if (ElevatedShell is { } helper)
        {
            ElevatedShell = null;
            await helper.DisposeAsync();
        }
        ReconcileServices();
        await SyncGatewayAsync();
        Interlocked.Increment(ref _rev);
        Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
        MarkDirty();
    }

    /// <summary>启动 Windows 管理员 shell 助手（弹出 UAC 提示）；失败时通知原因。</summary>
    private async Task StartElevatedShellAsync()
    {
        var helper = ElevatedShell ??= new ElevatedShell();
        if (helper.Running) return;
        await NotifyAsync("请在系统提示（UAC）中确认，启动管理员 shell");
        if (await helper.StartAsync(_cts.Token) is { } error) await NotifyAsync(error, UiNotifySeverities.Warning);
        else await NotifyAsync("管理员 shell 已启动", UiNotifySeverities.Success);
        MarkDirty();
    }
}
