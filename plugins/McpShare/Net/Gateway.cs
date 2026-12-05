using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using EasyTierExt.PluginKit;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;

namespace McpShare.Net;

/// <summary>网关需要插件提供的判断与数据。</summary>
public interface IGatewayHost
{
    /// <summary>某个请求能否使用某个发布服务（可能等待本机用户同意）。</summary>
    Task<AccessDecision> AuthorizeAsync(LocalService service, IPEndPoint remote, string? key, CancellationToken ct);

    McpCaller DescribeCaller(IPEndPoint remote);

    CatalogDocument BuildCatalog(IPEndPoint remote, string? claimedId, string claimedName, string? key);

    /// <summary>对方请求配对（可能等待本机用户同意）。</summary>
    Task<CatalogReply> PairAsync(IPEndPoint remote, string? claimedId, string claimedName, CatalogPairBody body, CancellationToken ct);

    /// <summary>对方取消配对。</summary>
    CatalogReply Unpair(IPEndPoint remote, string? claimedId, string? key);

    /// <summary>CLI 服务对应的工具（每次会话启动时读取）。</summary>
    CliTarget CliTargetFor(LocalService service);

    void OnCliCall(CliCallRecord record);

    /// <summary>转发 HTTP 服务时附加的 Authorization（本机已登录该 MCP 时为 <c>Bearer …</c>，否则 null）。</summary>
    string? UpstreamAuthorization(LocalService service) => null;
}

/// <summary>发布状态。</summary>
public sealed record ExposureStatus(bool Running, string? Error, int Sessions, IReadOnlyList<McpCaller> Callers);

/// <summary>挂载状态。</summary>
public sealed record MountStatus(bool Listening, string? Error, int Connections);

/// <summary>
/// 网关：目录与各发布服务都经宿主统一端口网关（TCP 65000）接入，各用自己的服务名；挂载在 127.0.0.1 上监听。
/// 只负责监听与转发，访问判断交给 <see cref="IGatewayHost"/>。插件本身不在虚拟 IP 上开任何端口。
/// </summary>
public sealed class Gateway : IAsyncDisposable
{
    private readonly IGatewayHost _host;
    private readonly IGatewayRegistrar _registrar;
    private readonly object _lock = new();
    private readonly Dictionary<string, Exposure> _exposures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MountRelay> _mounts = new(StringComparer.Ordinal);
    private GatewayServer? _catalog;
    private bool _supported;

    public Gateway(IGatewayHost host, IGatewayRegistrar registrar)
    {
        _host = host;
        _registrar = registrar;
    }

    /// <summary>宿主支持统一端口网关且目录已登记。</summary>
    public bool Enabled => _supported && _catalog is { Listening: true };

    /// <summary>宿主不支持统一端口网关（<see cref="StartAsync"/> 传入 false）。</summary>
    public bool Unsupported => !_supported;

    /// <summary>不能监听的原因（宿主不支持网关，或目录登记失败）；正常时为 null。</summary>
    public string? CatalogError { get; private set; }

    /// <summary>
    /// 登记目录服务。<paramref name="supported"/> 为 false（宿主没有统一端口网关）时什么也不监听，并给出错误说明。
    /// </summary>
    public async Task StartAsync(bool supported)
    {
        _supported = supported;
        if (!supported)
        {
            CatalogError = "主程序不支持统一端口网关（需要 2.2.16 或更高版本），MCP 共享无法使用";
            return;
        }
        var catalog = new GatewayServer(CatalogProtocol.GatewayService, HandleCatalogAsync, 128);
        await catalog.StartAsync(_registrar).ConfigureAwait(false);
        _catalog = catalog;
        CatalogError = catalog.LastError;
    }

    /// <summary>目录登记失败时重试（由定时同步调用）。</summary>
    public async Task EnsureCatalogAsync()
    {
        if (!_supported || _catalog is not { Listening: false } failed) return;
        await failed.DisposeAsync().ConfigureAwait(false);
        var catalog = new GatewayServer(CatalogProtocol.GatewayService, HandleCatalogAsync, 128);
        await catalog.StartAsync(_registrar).ConfigureAwait(false);
        _catalog = catalog;
        CatalogError = catalog.LastError;
    }

    // ---------------- 发布 ----------------

    /// <summary>按当前设置同步发布：新增、删除、定义变化或登记失败时重建。每个服务以 <see cref="CatalogProtocol.ServiceName"/> 在网关登记。</summary>
    public async Task SyncServicesAsync(IEnumerable<LocalService> published)
    {
        var stale = new List<Exposure>();
        var added = new List<Exposure>();
        lock (_lock)
        {
            var wanted = _supported ? published.ToDictionary(s => s.Id, StringComparer.Ordinal) : new Dictionary<string, LocalService>();
            foreach (var (id, e) in _exposures.ToList())
            {
                if (!wanted.TryGetValue(id, out var s) || Signature(s) != e.Signature || e.Failed)
                {
                    _exposures.Remove(id);
                    stale.Add(e);
                }
            }
            foreach (var s in wanted.Values.Where(s => !_exposures.ContainsKey(s.Id)))
            {
                var e = new Exposure(this, s, Signature(s));
                _exposures[s.Id] = e;
                added.Add(e);
            }
            foreach (var e in _exposures.Values) e.UpdateService(wanted[e.Service.Id]);
        }
        foreach (var e in stale) await e.DisposeAsync().ConfigureAwait(false);
        foreach (var e in added) await e.StartAsync(_registrar).ConfigureAwait(false);
    }

    public ExposureStatus? StatusOf(string serviceId)
    {
        lock (_lock)
        {
            if (_exposures.TryGetValue(serviceId, out var e)) return e.Status();
        }
        return _supported ? null : new ExposureStatus(false, CatalogError, 0, []);
    }

    private static string Signature(LocalService s) =>
        JsonSerializer.Serialize(new { s.Kind, d = s.Definition.Fingerprint(), s.CliPath, s.CliCwd });

    /// <summary>本机某个端口是否空闲（所有地址上都没有监听）。</summary>
    public static bool IsPortFree(int port)
    {
        try
        {
            return !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep => ep.Port == port);
        }
        catch
        {
            return true;
        }
    }

    private sealed class Exposure : IAsyncDisposable
    {
        private readonly Gateway _owner;
        private readonly GatewayServer _listener;
        private readonly HttpProxy? _proxy;
        private readonly StreamableHttpServer? _server;
        private LocalService _service;

        public Exposure(Gateway owner, LocalService service, string signature)
        {
            _owner = owner;
            _service = service;
            Signature = signature;
            var host = owner._host;
            string name = CatalogProtocol.ServiceName(service.Id);
            switch (service.Kind)
            {
                case ServiceKind.Http:
                    _proxy = new HttpProxy(() => TargetOf(_service), (remote, head, ct) => host.AuthorizeAsync(_service, remote, head.Get(CatalogProtocol.KeyHeader), ct),
                        decorate: head =>
                        {
                            head.Remove(CatalogProtocol.KeyHeader);
                            // 本机登录过的 MCP：附上本机的令牌，组网设备不需要再登录
                            if (host.UpstreamAuthorization(_service) is { } auth) head.Set("Authorization", auth);
                        },
                        tls: () => Uri.TryCreate(_service.Definition.Url, UriKind.Absolute, out var u) && u.Scheme == "https");
                    _listener = new GatewayServer(name, _proxy.HandleAsync);
                    break;
                case ServiceKind.Stdio:
                    _server = new StreamableHttpServer(new StdioBackend(() => _service.Definition), "/mcp", AuthorizeMcpAsync);
                    _listener = new GatewayServer(name, _server.HandleAsync);
                    break;
                default:
                    _server = new StreamableHttpServer(new CliBackend(() => host.CliTargetFor(_service), host.OnCliCall), "/mcp", AuthorizeMcpAsync, maxSessions: 16);
                    _listener = new GatewayServer(name, _server.HandleAsync);
                    break;
            }
        }

        public string Signature { get; }
        public LocalService Service => _service;

        /// <summary>登记失败（下次同步时重试）。</summary>
        public bool Failed => _listener.LastError is not null;

        public Task StartAsync(IGatewayRegistrar registrar) => _listener.StartAsync(registrar);

        public void UpdateService(LocalService s) => _service = s;

        private async Task<(AccessDecision, McpCaller)> AuthorizeMcpAsync(IPEndPoint remote, HttpHead head, CancellationToken ct) =>
            (await _owner._host.AuthorizeAsync(_service, remote, head.Get(CatalogProtocol.KeyHeader), ct).ConfigureAwait(false), _owner._host.DescribeCaller(remote));

        public static (string, int)? TargetOf(LocalService s) =>
            Uri.TryCreate(s.Definition.Url, UriKind.Absolute, out var u) ? (u.Host, u.Port) : null;

        public ExposureStatus Status()
        {
            int sessions = _server?.SessionCount ?? _listener.ConnectionCount;
            return new ExposureStatus(_listener.Listening, _listener.LastError ?? _server?.LastError, sessions, _server?.Callers ?? []);
        }

        public async ValueTask DisposeAsync()
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
            if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ---------------- 挂载 ----------------

    /// <summary>
    /// 同步挂载：每个挂载在 127.0.0.1:本机端口 上监听，转发到对方设备宿主网关上的服务（<see cref="Mount.GatewayService"/>）。
    /// </summary>
    /// <param name="target">对方的地址与网关端口（对方不在线时为 null）。</param>
    /// <param name="keyOf">访问对方时附带的配对密钥（对方完全信任本网络时可以没有）。</param>
    public async Task SyncMountsAsync(IEnumerable<Mount> mounts, Func<Mount, (string Host, int Port)?> target, Func<Mount, IPAddress?> localBind, Func<Mount, string?> keyOf)
    {
        var stale = new List<MountRelay>();
        lock (_lock)
        {
            var wanted = mounts.ToDictionary(m => m.Key, StringComparer.Ordinal);
            foreach (var (key, relay) in _mounts.ToList())
            {
                if (!wanted.TryGetValue(key, out var m) || m.LocalPort != relay.LocalPort)
                {
                    _mounts.Remove(key);
                    stale.Add(relay);
                }
            }
            foreach (var m in wanted.Values.Where(m => !_mounts.ContainsKey(m.Key)))
            {
                var key = m.Key;
                var relay = new MountRelay(m.LocalPort, () => wanted.TryGetValue(key, out var cur) ? target(cur) : null, () => localBind(m), () => keyOf(m),
                    () => wanted.TryGetValue(key, out var cur) ? cur.GatewayService : null);
                _mounts[key] = relay;
            }
            foreach (var (k, relay) in _mounts) relay.Update(() => target(wanted[k]), () => localBind(wanted[k]), () => keyOf(wanted[k]), () => wanted[k].GatewayService);
        }
        foreach (var r in stale) await r.DisposeAsync().ConfigureAwait(false);
    }

    public MountStatus? MountStatusOf(string key)
    {
        lock (_lock) return _mounts.TryGetValue(key, out var r) ? r.Status() : null;
    }

    private sealed class MountRelay : IAsyncDisposable
    {
        private readonly TcpListenerSet _listener;
        private Func<(string Host, int Port)?> _target;
        private Func<IPAddress?> _bind;
        private Func<string?> _key;
        private Func<string?> _service;

        public MountRelay(int localPort, Func<(string Host, int Port)?> target, Func<IPAddress?> bind, Func<string?> key, Func<string?> service)
        {
            LocalPort = localPort;
            _target = target;
            _bind = bind;
            _key = key;
            _service = service;
            var proxy = new HttpProxy(() => _target(), null, () => _bind(), head =>
            {
                head.Remove(CatalogProtocol.KeyHeader);
                if (_key() is { Length: > 0 } k) head.Set(CatalogProtocol.KeyHeader, k);
            }, null, () => _service());
            _listener = new TcpListenerSet(localPort, proxy.HandleAsync);
            _listener.SetAddresses([IPAddress.Loopback]);
        }

        public int LocalPort { get; }

        public void Update(Func<(string Host, int Port)?> target, Func<IPAddress?> bind, Func<string?> key, Func<string?> service)
        {
            _target = target;
            _bind = bind;
            _key = key;
            _service = service;
        }

        public MountStatus Status() => new(_listener.Addresses.Count > 0, _listener.LastError, _listener.ConnectionCount);

        public ValueTask DisposeAsync() => _listener.DisposeAsync();
    }

    // ---------------- 目录 ----------------

    private async Task HandleCatalogAsync(TcpClient client, IPEndPoint remote, CancellationToken ct)
    {
        var stream = client.GetStream();
        var reader = new HttpReader(stream);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromMinutes(2));
        while (true)
        {
            HttpHead? request;
            byte[] body;
            try
            {
                request = await reader.ReadHeadAsync(idle.Token).ConfigureAwait(false);
                if (request is null) return;
                body = await HttpBody.ReadAllAsync(reader, request, 64 * 1024, idle.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException)
            {
                await HttpResponses.WriteErrorAsync(stream, 400, ex.Message, ct, close: true).ConfigureAwait(false);
                return;
            }
            string? claimedId = request.Get(CatalogProtocol.DeviceIdHeader) is { } id && CatalogProtocol.IsValidDeviceId(id) ? id : null;
            string claimedName = CatalogClient.DecodeName(request.Get(CatalogProtocol.DeviceNameHeader));
            string? key = request.Get(CatalogProtocol.KeyHeader);
            object? reply;
            int status = 200;
            try
            {
                reply = (request.Method, request.Path) switch
                {
                    ("GET", "/v1/catalog") => _host.BuildCatalog(remote, claimedId, claimedName, key),
                    ("POST", "/v1/pair") => await _host.PairAsync(remote, claimedId, claimedName,
                        JsonSerializer.Deserialize<CatalogPairBody>(body, McpJson.Options) ?? new CatalogPairBody(), ct).ConfigureAwait(false),
                    ("POST", "/v1/unpair") => _host.Unpair(remote, claimedId, key),
                    _ => null
                };
                if (reply is null) status = 404;
            }
            catch (JsonException)
            {
                reply = new CatalogReply { Ok = false, Message = "请求格式错误" };
                status = 400;
            }
            var json = reply is null ? "{\"ok\":false,\"message\":\"not found\"}" : JsonSerializer.Serialize(reply, reply.GetType(), McpJson.Options);
            await HttpResponses.WriteJsonAsync(stream, status, json, ct).ConfigureAwait(false);
            if (!request.KeepAlive) return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Exposure> exposures;
        List<MountRelay> mounts;
        lock (_lock)
        {
            exposures = [.. _exposures.Values];
            mounts = [.. _mounts.Values];
            _exposures.Clear();
            _mounts.Clear();
        }
        if (_catalog is not null) await _catalog.DisposeAsync().ConfigureAwait(false);
        foreach (var e in exposures) await e.DisposeAsync().ConfigureAwait(false);
        foreach (var m in mounts) await m.DisposeAsync().ConfigureAwait(false);
    }
}
