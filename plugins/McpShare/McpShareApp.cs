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

/// <summary>对端访问请求（本机用户确认）。</summary>
internal sealed record AccessRequest(string ServiceName, string DeviceName, string Ip);

/// <summary>某个 AI 应用的读取结果。</summary>
internal sealed record AppState(IReadOnlyList<AppMcpEntry> Entries, string? Error, bool Installed);

/// <summary>其他设备（运行本插件）的目录。</summary>
internal sealed class RemoteDevice
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public string NetworkId { get; set; } = string.Empty;
    public int Rev { get; set; } = -1;
    public CatalogDocument? Catalog { get; set; }
    public string? Error { get; set; }
    public bool Online { get; set; }
}

/// <summary>本机列表的一行：按名称合并各应用里的同名 MCP，以及本插件添加的服务。</summary>
internal sealed record LocalRow(string Name, McpDefinition Definition, IReadOnlySet<string> Apps, bool Conflict, LocalService? Service);

/// <summary>
/// 插件主体：读取各 AI 应用的 MCP、发布本机服务、读取组网内其他设备的目录、挂载与写入应用。网关回调（<see cref="IGatewayHost"/>）也在这里。
/// </summary>
internal sealed partial class McpShareApp : IGatewayHost, IAsyncDisposable
{
    public const string MenuId = "main";
    private static readonly TimeSpan ConsentWaitDirect = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ConsentWaitRequest = TimeSpan.FromSeconds(60);

    private readonly object _lock = new();
    private readonly SemaphoreSlim _uiGate = new(1, 1);
    private readonly SemaphoreSlim _remoteGate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly PluginHost _host;
    private readonly JsonFileStore _files;
    private readonly Settings _settings;
    private readonly string _deviceId;
    private readonly IReadOnlyList<IAppAdapter> _adapters;
    private readonly Dictionary<string, AppState> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteDevice> _remotes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpProbeResult> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _probing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<bool>> _pendingAsks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _rejectedUntil = new(StringComparer.Ordinal);
    private readonly List<CliCallRecord> _audit = [];
    private readonly Gateway _gateway;
    private readonly ConsentPrompt<AccessRequest> _consent;
    private readonly CancellationTokenSource _cts = new();
    private AppConfigWatcher? _watcher;
    private List<CliInfo> _clis = [];
    private bool _cliScanning;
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
        _gateway = new Gateway(this);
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
                    ProbeHttpRows();
                });
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MenuId, HandleUiActionAsync)
        });
        _consent = new ConsentPrompt<AccessRequest>(
            rebuildPage: RebuildSchemaAsync,
            showPage: () => _host.HasUiFeature(UiFeatures.GlobalOverlay) ? Task.CompletedTask : _host.NavigateToAsync(MenuId),
            showStatus: text => _host.UpdateValuesAsync(MenuId, new Dictionary<string, object?> { [ConsentPrompt<AccessRequest>.StatusKey] = text }),
            statusText: (r, s) => $"{(r.DeviceName == r.Ip ? r.Ip : $"{r.DeviceName}（{r.Ip}）")} 请求使用 {r.ServiceName} · {s} 秒");
    }

    public async Task RunAsync()
    {
        await _host.ConnectAsync();
        List<HostNetworkStatus> networks = await _host.GetNetworksAsync();
        lock (_lock) _networks = networks;

        foreach (var a in _adapters) ReloadApp(a.Id);
        _watcher = new AppConfigWatcher(_adapters, id =>
        {
            ReloadApp(id);
            MarkDirty();
        });
        ReconcileServices();

        await RebuildSchemaAsync();
        await SyncGatewayAsync();
        await _host.RegisterDiscoveryAsync(CatalogProtocol.Port, DiscoveryMeta());
        List<ServicePeerInfo> peers = await _host.GetServicePeersAsync();
        lock (_lock) _servicePeers = peers;
        await LoadPeersAsync();

        Quietly.Fire(ScanClisAsync);
        Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
        ProbeHttpRows();
        foreach (var s in PublishedServices().Where(s => s.Kind == ServiceKind.Stdio)) ProbeService(s);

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
                        ProbeHttpRows();
                        _gateway.RecheckDirect();
                        Quietly.Fire(LoadPeersAsync);
                    }
                    if (tick % 3 == 0) MarkDirty(); // 会话数等实时状态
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

    /// <summary>应用里同名定义变化时，同步到已发布的服务（stdio 命令或本机 URL 改了以后，发布跟着变）。</summary>
    private void ReconcileServices()
    {
        bool changed = false;
        lock (_lock)
        {
            var rows = BuildLocalRowsLocked();
            foreach (var s in _settings.Services.Where(s => s.Kind != ServiceKind.Cli))
            {
                var row = rows.FirstOrDefault(r => r.Name == s.Name && r.Apps.Count > 0);
                if (row is null || row.Definition.Fingerprint() == s.Definition.Fingerprint()) continue;
                var kind = row.Definition.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
                if (kind != s.Kind) continue;
                s.Definition = row.Definition.Clone();
                changed = true;
            }
        }
        if (changed)
        {
            SaveSettings();
            Quietly.Fire(SyncGatewayAsync);
        }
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
        foreach (var s in _settings.Services.Where(s => s.Kind != ServiceKind.Cli && !byName.ContainsKey(s.Name)))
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
        return McpDefinition.ForCommand(exe, ["--stdio-bridge", def.Url ?? string.Empty]);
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

    private void ProbeHttpRows()
    {
        foreach (var row in LocalRows().Where(r => r.Definition.IsRemote)) ProbeRow(row);
    }

    private void ProbeRow(LocalRow row, bool notify = false) => ProbeDefinition("l:" + row.Name, row.Name, row.Definition, notify);

    private void ProbeService(LocalService s)
    {
        if (s.Kind == ServiceKind.Cli) return;
        ProbeDefinition("l:" + s.Name, s.Name, s.Definition, false);
    }

    private void ProbeDefinition(string key, string name, McpDefinition def, bool notify)
    {
        if (!_probing.TryAdd(key, 0)) return;
        MarkDirty();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = def.IsRemote
                    ? await McpClient.ProbeHttpAsync(def.Url ?? string.Empty, def.Headers, def.Transport, TimeSpan.FromSeconds(10), _cts.Token)
                    : await McpClient.ProbeStdioAsync(def, TimeSpan.FromSeconds(30), _cts.Token);
                _probes[key] = result;
                if (notify)
                {
                    await NotifyAsync(result.Ok ? $"{name}：{result.Tools.Count} 个工具" : $"{name}：{Shorten(result.Error ?? "失败", 40)}",
                        result.Ok ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                }
            }
            catch
            {
            }
            finally
            {
                _probing.TryRemove(key, out _);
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
            lock (_lock) _clis = found.Where(c => !_settings.HiddenClis.Contains(c.Name)).ToList();
        }
        finally
        {
            lock (_lock) _cliScanning = false;
            Interlocked.Increment(ref _rev);
            Quietly.Fire(() => _host.UpdateDiscoveryMetaAsync(DiscoveryMeta()));
            MarkDirty();
        }
    }

    public CliTarget CliTargetFor(LocalService service)
    {
        CliInfo? info;
        lock (_lock) info = _clis.FirstOrDefault(c => PathEquals(c.Path, service.CliPath));
        string path = service.CliPath ?? string.Empty;
        return new CliTarget(service.Id, info?.DisplayName ?? service.Name, path, info?.Version ?? string.Empty,
            service.CliDescription ?? info?.Description ?? "命令行工具", service.CliCwd, SelfName);
    }

    private static bool PathEquals(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public void OnCliCall(CliCallRecord record)
    {
        lock (_lock)
        {
            _audit.Add(record);
            if (_audit.Count > 200) _audit.RemoveAt(0);
        }
        try
        {
            File.AppendAllText(_files.PathOf("audit.log"), JsonSerializer.Serialize(record, McpJson.Options) + "\n");
        }
        catch
        {
        }
        MarkDirty();
    }

    // ---------------- 发布 ----------------

    private List<LocalService> PublishedServices()
    {
        lock (_lock) return _settings.Services.Where(s => s.Published).ToList();
    }

    private async Task SyncGatewayAsync()
    {
        await _syncGate.WaitAsync();
        try
        {
            IReadOnlyList<IPAddress> addresses;
            List<Mount> mounts;
            lock (_lock)
            {
                addresses = HostNetworks.RunningAddresses(_networks);
                mounts = [.. _settings.Mounts];
            }
            _gateway.SetAddresses(addresses);
            await _gateway.SyncServicesAsync(PublishedServices());
            await _gateway.SyncMountsAsync(mounts, MountTarget, MountBind);
        }
        finally
        {
            _syncGate.Release();
        }
        MarkDirty();
    }

    private (string Host, int Port)? MountTarget(Mount m)
    {
        lock (_lock)
        {
            return _remotes.TryGetValue(m.DeviceId, out var d) && d.Online && d.Ip.Length > 0 ? (d.Ip, m.RemotePort) : null;
        }
    }

    /// <summary>访问某台设备时使用的本机地址（本机在该网络里的虚拟 IP）。</summary>
    private IPAddress? LocalBindFor(RemoteDevice d)
    {
        lock (_lock) return HostNetworks.LocalAddressFor(_networks, d.NetworkId);
    }

    private IPAddress? MountBind(Mount m)
    {
        lock (_lock)
        {
            return _remotes.TryGetValue(m.DeviceId, out var d) ? HostNetworks.LocalAddressFor(_networks, d.NetworkId) : null;
        }
    }

    /// <summary>分配一个 stdio / CLI 服务端口。</summary>
    private int AllocatePort(string? exceptServiceId = null)
    {
        lock (_lock)
        {
            for (int p = CatalogProtocol.FirstServicePort; p <= CatalogProtocol.LastServicePort; p++)
            {
                if (_settings.Services.Any(s => s.Id != exceptServiceId && s.Port == p)) continue;
                if (_settings.Mounts.Any(m => m.LocalPort == p)) continue;
                if (!Gateway.IsPortFree(p)) continue;
                return p;
            }
        }
        return 0;
    }

    /// <summary>发布本机列表的一行（没有服务记录时创建）。返回说明失败原因的文字，成功时为 null。</summary>
    private string? PublishRow(LocalRow row)
    {
        var def = row.Definition;
        LocalService? s;
        lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Kind != ServiceKind.Cli && x.Name == row.Name);
        if (def.IsRemote)
        {
            if (!Uri.TryCreate(def.Url, UriKind.Absolute, out var u)) return "地址无效";
            if (u.Scheme != "http") return "HTTPS 服务其他设备可直接访问，无需发布";
        }
        else if (string.IsNullOrWhiteSpace(def.Command))
        {
            return "没有设置命令";
        }
        lock (_lock)
        {
            if (s is null)
            {
                s = new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(row.Name), id => _settings.Services.Any(x => x.Id == id)),
                    Name = row.Name,
                    Kind = def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio,
                    Definition = def.Clone()
                };
                _settings.Services.Add(s);
            }
            s.Definition = def.Clone();
            s.Kind = def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
            if (s.Port == 0 || _settings.Services.Any(x => x.Id != s.Id && x.Published && x.Port == s.Port))
            {
                int wanted = s.Kind == ServiceKind.Http && Uri.TryCreate(def.Url, UriKind.Absolute, out var u2) ? u2.Port : 0;
                s.Port = wanted > 0 && wanted != CatalogProtocol.Port && !_settings.Services.Any(x => x.Id != s.Id && x.Published && x.Port == wanted)
                    ? wanted
                    : 0;
            }
            s.Published = true;
        }
        if (s.Port == 0) s.Port = AllocatePort(s.Id);
        if (s.Port == 0) return "没有可用的端口";
        SaveSettings();
        ProbeService(s);
        return null;
    }

    private string? PublishCli(CliInfo cli)
    {
        LocalService? s;
        lock (_lock)
        {
            s = _settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, cli.Path));
            if (s is null)
            {
                s = new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(cli.Name), id => _settings.Services.Any(x => x.Id == id)),
                    Name = cli.DisplayName,
                    Kind = ServiceKind.Cli,
                    CliPath = cli.Path,
                    CliDescription = cli.Description
                };
                _settings.Services.Add(s);
            }
            s.Published = true;
        }
        if (s.Port == 0) s.Port = AllocatePort(s.Id);
        if (s.Port == 0) return "没有可用的端口";
        SaveSettings();
        return null;
    }

    private void SetPublished(string serviceId, bool published)
    {
        lock (_lock)
        {
            if (_settings.Services.FirstOrDefault(s => s.Id == serviceId) is { } s) s.Published = published;
        }
        SaveSettings();
    }

    // ---------------- 访问控制 ----------------

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private bool IsSelf(IPAddress ip)
    {
        ip = Normalize(ip);
        // 发现服务说这个地址属于另一台设备时不是本机（同一台电脑上运行多个实例测试时也成立）
        if (DeviceIdForIp(ip.ToString()) is { } other && other != _deviceId) return false;
        if (ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)) return true;
        lock (_lock) return _networks.Any(n => HostNetworks.ParseAddress(n.Ipv4)?.Equals(ip) == true);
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

    /// <summary>请求方的设备键：发现服务认识该 IP 时用设备 ID（自报的 ID 与之不符时不采用），否则用 IP。</summary>
    private (List<string> Keys, string Name, string Ip) Identify(IPEndPoint remote, string? claimedId = null, string? claimedName = null)
    {
        string ip = Normalize(remote.Address).ToString();
        var known = DeviceIdForIp(ip);
        var id = known ?? claimedId;
        var keys = new List<string>();
        if (id is not null) keys.Add(DeviceKeys.ForId(id));
        keys.Add(DeviceKeys.ForIp(ip));
        string name = NameForIp(ip);
        if (name == ip && !string.IsNullOrWhiteSpace(claimedName)) name = claimedName!;
        return (keys, name, ip);
    }

    private string AccessFor(LocalService s, IReadOnlyCollection<string> keys)
    {
        lock (_lock)
        {
            // 允许管理本机的设备视为信任的设备：可以使用全部服务
            if (_settings.Managers.Any(keys.Contains)) return CatalogAccess.Granted;
            return s.Access switch
            {
                AccessModes.All => CatalogAccess.Granted,
                AccessModes.List => s.AllowedDevices.Any(keys.Contains) ? CatalogAccess.Granted : CatalogAccess.Denied,
                _ => _settings.Grants.Any(g => g.ServiceId == s.Id && keys.Contains(g.DeviceKey)) || s.AllowedDevices.Any(keys.Contains)
                    ? CatalogAccess.Granted
                    : CatalogAccess.Ask
            };
        }
    }

    public McpCaller DescribeCaller(IPEndPoint remote)
    {
        var (keys, name, ip) = Identify(remote);
        return new McpCaller(keys[0], name, ip);
    }

    public async Task<AccessDecision> AuthorizeAsync(LocalService service, IPEndPoint remote, CancellationToken ct)
    {
        if (IsSelf(remote.Address)) return AccessDecision.Allow;
        var (keys, name, ip) = Identify(remote);
        switch (AccessFor(service, keys))
        {
            case CatalogAccess.Granted: return AccessDecision.Allow;
            case CatalogAccess.Denied: return AccessDecision.Deny($"{service.Name} 只允许指定的设备使用");
        }
        bool ok = await AskAsync(service, keys[0], name, ip, ConsentWaitDirect, ct).ConfigureAwait(false);
        return ok ? AccessDecision.Allow : AccessDecision.Deny($"{SelfName} 没有同意使用 {service.Name}");
    }

    /// <summary>请本机用户同意某台设备使用某个服务；同一设备与服务的请求合并，拒绝后 60 秒内不再询问。</summary>
    private async Task<bool> AskAsync(LocalService service, string key, string name, string ip, TimeSpan wait, CancellationToken ct)
    {
        string pairKey = service.Id + "|" + key;
        if (_rejectedUntil.TryGetValue(pairKey, out var until) && until > DateTime.UtcNow) return false;
        var task = _pendingAsks.GetOrAdd(pairKey, _key => Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(ConsentWaitRequest);
                bool shown = false;
                bool accepted = await _consent.AskAsync(new AccessRequest(service.Name, name, ip), ConsentWaitRequest, cts.Token, answered: _ => shown = true).ConfigureAwait(false);
                if (accepted)
                {
                    lock (_lock)
                    {
                        _settings.Grants.RemoveAll(g => g.ServiceId == service.Id && g.DeviceKey == key);
                        _settings.Grants.Add(new Grant { ServiceId = service.Id, DeviceKey = key, DeviceName = name, GrantedAt = DateTime.Now });
                    }
                    SaveSettings();
                    await NotifyAsync($"已允许 {name} 使用 {service.Name}", UiNotifySeverities.Success);
                }
                else if (shown)
                {
                    // 用户拒绝（或超时未处理）：60 秒内不再打扰；另一个请求正在等待确认时没有显示，不算拒绝
                    _rejectedUntil[pairKey] = DateTime.UtcNow.AddSeconds(60);
                }
                return accepted;
            }
            finally
            {
                _pendingAsks.TryRemove(pairKey, out _);
            }
        }));
        try
        {
            return await task.WaitAsync(wait, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    // ---------------- 目录（本机作为服务端） ----------------

    public CatalogDocument BuildCatalog(IPEndPoint remote, string? claimedId, string claimedName)
    {
        var (keys, _, _) = Identify(remote, claimedId, claimedName);
        bool self = IsSelf(remote.Address);
        var doc = new CatalogDocument
        {
            Id = _deviceId,
            Name = SelfName,
            Os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux"
        };
        List<LocalService> services;
        List<CliInfo> clis;
        lock (_lock)
        {
            services = _settings.Services.Where(s => s.Published).ToList();
            clis = [.. _clis];
            doc.CanManage = self || _settings.Managers.Any(keys.Contains);
        }
        foreach (var s in services)
        {
            var status = _gateway.StatusOf(s.Id);
            string access = self ? CatalogAccess.Granted : AccessFor(s, keys);
            var entry = new CatalogService
            {
                Id = s.Id,
                Name = s.Name,
                Kind = s.Kind.ToString().ToLowerInvariant(),
                Port = s.Port,
                Path = s.PublicPath,
                Running = status?.Running ?? false,
                Error = status?.Error,
                Access = access,
                Sessions = status?.Sessions ?? 0
            };
            if (s.Kind == ServiceKind.Cli)
            {
                var tools = CliBackend.ToolDefinitions(CliTargetFor(s));
                entry.ServerName = "easytier-cli-" + s.Id;
                entry.ToolCount = tools.Count;
                if (access == CatalogAccess.Granted)
                {
                    entry.Tools = tools.Select(t => new CatalogTool { Name = JsonRpc.GetString(t, "name") ?? string.Empty, Description = JsonRpc.GetString(t, "description") }).ToList();
                }
            }
            else if (_probes.TryGetValue("l:" + s.Name, out var probe) && probe.Ok)
            {
                entry.ServerName = probe.ServerName;
                entry.ToolCount = probe.Tools.Count;
                if (access == CatalogAccess.Granted)
                {
                    entry.Tools = probe.Tools.Select(t => new CatalogTool { Name = t.Name, Description = t.Description }).ToList();
                }
            }
            doc.Services.Add(entry);
        }
        foreach (var c in clis)
        {
            doc.Clis.Add(new CatalogCli
            {
                Name = c.Name,
                DisplayName = c.DisplayName,
                Version = c.Version,
                Published = services.Any(s => s.Kind == ServiceKind.Cli && PathEquals(s.CliPath, c.Path))
            });
        }
        return doc;
    }

    public async Task<CatalogReply> RequestAccessAsync(IPEndPoint remote, string? claimedId, string claimedName, string serviceId, CancellationToken ct)
    {
        LocalService? s;
        lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Id == serviceId && x.Published);
        if (s is null) return new CatalogReply { Ok = false, Message = "服务不存在或已停止发布" };
        var (keys, name, ip) = Identify(remote, claimedId, claimedName);
        switch (AccessFor(s, keys))
        {
            case CatalogAccess.Granted: return new CatalogReply { Ok = true };
            case CatalogAccess.Denied: return new CatalogReply { Ok = false, Message = "只允许指定的设备使用" };
        }
        bool ok = await AskAsync(s, keys[0], name, ip, ConsentWaitRequest + TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        return ok ? new CatalogReply { Ok = true } : new CatalogReply { Ok = false, Message = "对方没有同意" };
    }

    public async Task<CatalogReply> ManageAsync(IPEndPoint remote, string? claimedId, string claimedName, CatalogManageBody body, CancellationToken ct)
    {
        var (keys, name, _) = Identify(remote, claimedId, claimedName);
        bool allowed;
        lock (_lock) allowed = IsSelf(remote.Address) || _settings.Managers.Any(keys.Contains);
        if (!allowed) return new CatalogReply { Ok = false, Message = "没有管理权限" };
        string? error;
        string label;
        if (body.Target.StartsWith("cli:", StringComparison.Ordinal))
        {
            CliInfo? cli;
            lock (_lock) cli = _clis.FirstOrDefault(c => c.Name == body.Target[4..]);
            if (cli is null) return new CatalogReply { Ok = false, Message = "找不到该命令行工具" };
            label = cli.DisplayName;
            if (body.Op == "publish") error = PublishCli(cli);
            else
            {
                LocalService? s;
                lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, cli.Path));
                if (s is not null) SetPublished(s.Id, false);
                error = null;
            }
        }
        else
        {
            LocalService? s;
            lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Id == body.Target);
            if (s is null) return new CatalogReply { Ok = false, Message = "服务不存在" };
            label = s.Name;
            if (body.Op == "publish")
            {
                if (s.Kind == ServiceKind.Cli)
                {
                    SetPublished(s.Id, true);
                    error = null;
                }
                else
                {
                    var row = LocalRows().FirstOrDefault(r => r.Name == s.Name);
                    error = row is null ? "找不到该 MCP" : PublishRow(row);
                }
            }
            else if (body.Op == "unpublish")
            {
                SetPublished(s.Id, false);
                error = null;
            }
            else
            {
                return new CatalogReply { Ok = false, Message = "不支持的操作" };
            }
        }
        if (error is not null) return new CatalogReply { Ok = false, Message = error };
        await SyncGatewayAsync().ConfigureAwait(false);
        await NotifyAsync($"{name} {(body.Op == "publish" ? "发布了" : "停止发布了")} {label}").ConfigureAwait(false);
        return new CatalogReply { Ok = true };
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
            var fetch = new List<(RemoteDevice Device, string Ip)>();
            lock (_lock)
            {
                foreach (var d in _remotes.Values) d.Online = online.ContainsKey(d.Id);
                foreach (var (id, p) in online)
                {
                    if (!_remotes.TryGetValue(id, out var d)) _remotes[id] = d = new RemoteDevice { Id = id };
                    int rev = p.Meta.ValueKind == JsonValueKind.Object && p.Meta.TryGetProperty("rev", out var r) && r.TryGetInt32(out var n) ? n : 0;
                    var ip = HostNetworks.StripPrefix(p.Ipv4) ?? string.Empty;
                    bool changed = d.Rev != rev || d.Ip != ip || d.Catalog is null;
                    d.Name = p.Hostname.Length > 0 ? p.Hostname : ip;
                    d.Ip = ip;
                    d.NetworkId = p.NetworkId;
                    d.Rev = rev;
                    d.Online = true;
                    if (!onlyChanged || changed) fetch.Add((d, ip));
                }
            }
            await Task.WhenAll(fetch.Select(async f =>
            {
                try
                {
                    var doc = await CatalogClient.GetAsync(f.Ip, _deviceId, SelfName, LocalBindFor(f.Device), _cts.Token);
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
            await SyncMountsOnlyAsync();
        }
        finally
        {
            _remoteGate.Release();
            MarkDirty();
        }
    }

    private async Task SyncMountsOnlyAsync()
    {
        List<Mount> mounts;
        lock (_lock) mounts = [.. _settings.Mounts];
        await _gateway.SyncMountsAsync(mounts, MountTarget, MountBind);
    }

    /// <summary>确保对方服务挂载在本机 127.0.0.1 上（默认同端口，被占用时顺延）。</summary>
    private Mount? EnsureMount(RemoteDevice device, CatalogService service)
    {
        lock (_lock)
        {
            var key = Mount.RemoteKey(device.Id, service.Id);
            var existing = _settings.Mounts.FirstOrDefault(m => m.Key == key);
            if (existing is not null)
            {
                existing.RemotePort = service.Port;
                existing.RemotePath = service.Path;
                return existing;
            }
            int port = 0;
            for (int p = service.Port; p < service.Port + 200 && p <= 65535; p++)
            {
                if (_settings.Mounts.Any(m => m.LocalPort == p)) continue;
                if (_settings.Services.Any(s => s.Port == p) || p == CatalogProtocol.Port) continue;
                if (!Gateway.IsPortFree(p)) continue;
                port = p;
                break;
            }
            if (port == 0) return null;
            var mount = new Mount
            {
                DeviceId = device.Id,
                DeviceName = device.Name,
                ServiceId = service.Id,
                ServiceName = service.Name,
                RemotePort = service.Port,
                RemotePath = service.Path,
                LocalPort = port
            };
            _settings.Mounts.Add(mount);
            return mount;
        }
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
        await _host.DisposeAsync();
    }
}
