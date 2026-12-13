using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpShare.Http;
using McpShare.Model;
using McpShare.Net;

namespace McpShare.Mcp;

/// <summary>
/// Antigravity 专用本地 Streamable HTTP MCP Gateway：
/// <list type="bullet">
/// <item>仅监听本机回环（127.0.0.1），对 Antigravity 暴露单一 MCP 服务器（<see cref="ServerName"/>）。</item>
/// <item>动态注册 / 更新 / 删除后端 MCP（HTTP/SSE 或 Stdio），代理 <c>tools/list</c> 与 <c>tools/call</c>，工具名加服务器前缀避免冲突。</item>
/// <item>初始化声明 <c>{"capabilities":{"tools":{"listChanged":true}}}</c>；后端变更后向所有已连接会话广播无 <c>id</c> 的
/// <c>{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}</c>，由 Antigravity 自动重新拉取工具列表。</item>
/// </list>
/// </summary>
public sealed class AntigravityMcpGateway : IMcpBackend, IAsyncDisposable
{
    public const string ServerName = "easytier-mcp-gateway";
    public const string EndpointPath = "/mcp";
    public const int DefaultStartPort = 19870;

    private static readonly TimeSpan HttpBackendTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StdioBackendTimeout = TimeSpan.FromSeconds(20);

    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, BackendSlot> _backends = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolRoute> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<GatewaySession, byte> _sessions = new();
    private readonly StreamableHttpServer _server;
    private readonly CancellationTokenSource _cts = new();
    private TcpListenerSet? _listener;
    private int _disposed;

    public AntigravityMcpGateway()
    {
        _server = new StreamableHttpServer(this, EndpointPath, AuthorizeLoopbackAsync, maxSessions: 16, idleTimeout: TimeSpan.FromHours(12));
    }

    public int Port { get; private set; }

    public string Url => Port > 0 ? $"http://127.0.0.1:{Port}{EndpointPath}" : string.Empty;

    public bool Listening => _listener is { Addresses.Count: > 0 } && Port > 0;

    public int SessionCount => _server.SessionCount;

    public int BackendCount => _backends.Count;

    /// <summary>确保网关在 127.0.0.1 上监听；优先使用 <paramref name="preferredPort"/>，不可用时从 <see cref="DefaultStartPort"/> 起顺延。</summary>
    public bool EnsureStarted(int preferredPort = 0, Func<int, bool>? isPortAllowed = null)
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            if (Listening) return true;

            int port = ChoosePort(preferredPort, isPortAllowed);
            if (port <= 0) return false;

            var listener = new TcpListenerSet(port, _server.HandleAsync);
            listener.SetAddresses([IPAddress.Loopback]);
            if (listener.Addresses.Count == 0)
            {
                _ = listener.DisposeAsync();
                return false;
            }
            _listener = listener;
            Port = port;
            return true;
        }
    }

    private static int ChoosePort(int preferredPort, Func<int, bool>? isPortAllowed)
    {
        bool Allowed(int p) => p is >= 1024 and <= 65535 && p != CatalogProtocol.Port && (isPortAllowed?.Invoke(p) ?? true);
        if (Allowed(preferredPort) && Gateway.IsPortFree(preferredPort)) return preferredPort;
        for (int p = DefaultStartPort; p < DefaultStartPort + 200; p++)
        {
            if (Allowed(p) && Gateway.IsPortFree(p)) return p;
        }
        return 0;
    }

    /// <summary>启动时恢复已持久化的后端（不广播通知）。</summary>
    public void LoadBackends(IReadOnlyDictionary<string, McpDefinition> backends)
    {
        foreach (var (name, def) in backends)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            _backends[name] = new BackendSlot(name, def.Clone());
        }
    }

    /// <summary>当前网关托管的全部后端条目（供 UI 勾选状态读取）。</summary>
    public IReadOnlyList<AppMcpEntry> ReadEntries() =>
        _backends.Values.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .Select(b => new AppMcpEntry("antigravity", b.Name, b.Definition.Clone()))
            .ToList();

    public bool HasBackend(string name) => _backends.ContainsKey(name);

    /// <summary>新增或更新后端 MCP，并向已连接客户端发送 <c>notifications/tools/list_changed</c>。</summary>
    public void UpsertBackend(string name, McpDefinition definition)
    {
        var clone = definition.Clone();
        var fp = clone.Fingerprint();
        if (_backends.TryGetValue(name, out var existing) && existing.Fingerprint == fp)
        {
            NotifyToolsListChanged();
            return;
        }
        var next = new BackendSlot(name, clone);
        _backends[name] = next;
        if (existing is not null) _ = existing.DisposeAsync();
        RemoveRoutesForBackend(name);
        NotifyToolsListChanged();
    }

    /// <summary>删除后端 MCP，释放其连接，并向已连接客户端发送 <c>notifications/tools/list_changed</c>。</summary>
    public bool RemoveBackend(string name)
    {
        if (!_backends.TryRemove(name, out var removed)) return false;
        _ = removed.DisposeAsync();
        RemoveRoutesForBackend(name);
        NotifyToolsListChanged();
        return true;
    }

    /// <summary>向所有已连接的 Antigravity 会话广播 <c>{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}</c>（无 id）。</summary>
    public void NotifyToolsListChanged()
    {
        var notification = JsonRpc.Notification("notifications/tools/list_changed");
        foreach (var session in _sessions.Keys)
        {
            session.Push(notification.DeepClone());
        }
    }

    /// <summary>生成带服务器前缀的工具名，避免多后端工具名冲突。</summary>
    public static string PrefixedToolName(string serverName, string toolName) =>
        $"{SanitizePrefix(serverName)}__{toolName}";

    private static string SanitizePrefix(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "mcp";
    }

    private void RemoveRoutesForBackend(string backendName)
    {
        foreach (var (key, route) in _routes.ToArray())
        {
            if (string.Equals(route.BackendName, backendName, StringComparison.Ordinal))
                _routes.TryRemove(key, out _);
        }
    }

    Task<IMcpSession> IMcpBackend.StartSessionAsync(McpCaller caller, CancellationToken ct)
    {
        var session = new GatewaySession(this);
        _sessions[session] = 0;
        return Task.FromResult<IMcpSession>(session);
    }

    private void UnregisterSession(GatewaySession session) => _sessions.TryRemove(session, out _);

    private static Task<(AccessDecision, McpCaller)> AuthorizeLoopbackAsync(IPEndPoint remote, HttpHead _, CancellationToken __)
    {
        var ip = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        if (!IPAddress.IsLoopback(ip))
            return Task.FromResult((AccessDecision.Deny("Antigravity MCP Gateway 仅允许本机回环访问"), new McpCaller("remote", ip.ToString(), ip.ToString())));
        return Task.FromResult((AccessDecision.Allow, new McpCaller("local", "Antigravity", ip.ToString())));
    }

    private async Task<JsonArray> AggregateToolsAsync(CancellationToken ct)
    {
        var slots = _backends.Values.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var results = await Task.WhenAll(slots.Select(s => FetchToolsSafeAsync(s, ct))).ConfigureAwait(false);

        var nextRoutes = new Dictionary<string, ToolRoute>(StringComparer.Ordinal);
        var allTools = new JsonArray();
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            foreach (var tool in results[i])
            {
                if (JsonRpc.GetString(tool, "name") is not { Length: > 0 } origName) continue;
                var prefixed = PrefixedToolName(slot.Name, origName);
                var copy = (JsonObject)tool.DeepClone();
                copy["name"] = prefixed;
                nextRoutes[prefixed] = new ToolRoute(slot.Name, origName);
                allTools.Add(copy);
            }
        }

        _routes.Clear();
        foreach (var (k, v) in nextRoutes) _routes[k] = v;
        return allTools;
    }

    private async Task<List<JsonObject>> FetchToolsSafeAsync(BackendSlot slot, CancellationToken ct)
    {
        var timeout = slot.Definition.IsRemote ? HttpBackendTimeout : StdioBackendTimeout;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(timeout);
        try
        {
            return await slot.ListToolsAsync(linked.Token).ConfigureAwait(false);
        }
        catch
        {
            return [];
        }
    }

    private async Task<JsonObject> CallToolAsync(JsonNode? id, JsonObject? @params, CancellationToken ct)
    {
        var prefixedName = JsonRpc.GetString(@params, "name");
        if (string.IsNullOrEmpty(prefixedName))
            return JsonRpc.Error(id, JsonRpc.InvalidParams, "Missing tool name");

        if (!_routes.TryGetValue(prefixedName, out var route))
        {
            await AggregateToolsAsync(ct).ConfigureAwait(false);
            if (!_routes.TryGetValue(prefixedName, out route))
                return JsonRpc.Error(id, JsonRpc.InvalidParams, $"Unknown tool: {prefixedName}");
        }

        if (!_backends.TryGetValue(route.BackendName, out var slot))
            return JsonRpc.Error(id, JsonRpc.InvalidParams, $"Backend not registered: {route.BackendName}");

        var forwardParams = new JsonObject { ["name"] = route.OriginalToolName };
        if (@params?["arguments"] is { } args) forwardParams["arguments"] = args.DeepClone();

        try
        {
            var result = await slot.CallToolAsync(forwardParams, ct).ConfigureAwait(false);
            return JsonRpc.Result(id, result.DeepClone());
        }
        catch (McpRpcException rpc)
        {
            return JsonRpc.Error(id, rpc.Code != 0 ? rpc.Code : JsonRpc.ServerError, rpc.Message);
        }
        catch (Exception ex)
        {
            return JsonRpc.Error(id, JsonRpc.ServerError, McpClient.Describe(ex));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        TcpListenerSet? listener;
        lock (_lifecycleLock)
        {
            listener = _listener;
            _listener = null;
            Port = 0;
        }
        if (listener is not null) await listener.DisposeAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
        foreach (var slot in _backends.Values) await slot.DisposeAsync().ConfigureAwait(false);
        _backends.Clear();
        _routes.Clear();
        _cts.Dispose();
    }

    private sealed record ToolRoute(string BackendName, string OriginalToolName);

    private sealed class GatewaySession(AntigravityMcpGateway owner) : IMcpSession
    {
        private readonly Channel<JsonNode> _output = Channel.CreateUnbounded<JsonNode>();
        private int _disposed;

        public ChannelReader<JsonNode> Output => _output.Reader;

        public string? ExitReason => null;

        public void Push(JsonNode message) => _output.Writer.TryWrite(message);

        public Task SendAsync(JsonNode message, CancellationToken ct)
        {
            if (!JsonRpc.IsRequest(message)) return Task.CompletedTask;
            var id = message["id"]?.DeepClone();
            var method = JsonRpc.Method(message);
            var @params = message["params"] as JsonObject;
            _ = Task.Run(() => HandleRequestAsync(id, method, @params, ct), CancellationToken.None);
            return Task.CompletedTask;
        }

        private async Task HandleRequestAsync(JsonNode? id, string? method, JsonObject? @params, CancellationToken ct)
        {
            JsonObject response;
            try
            {
                response = method switch
                {
                    "initialize" => HandleInitialize(id, @params),
                    "ping" => JsonRpc.Result(id, new JsonObject()),
                    "tools/list" => JsonRpc.Result(id, new JsonObject { ["tools"] = await owner.AggregateToolsAsync(ct).ConfigureAwait(false) }),
                    "tools/call" => await owner.CallToolAsync(id, @params, ct).ConfigureAwait(false),
                    _ => JsonRpc.Error(id, JsonRpc.MethodNotFound, $"Method not found: {method}")
                };
            }
            catch (Exception ex)
            {
                response = JsonRpc.Error(id, JsonRpc.InternalError, ex.Message);
            }
            _output.Writer.TryWrite(response);
        }

        private static JsonObject HandleInitialize(JsonNode? id, JsonObject? @params)
        {
            var requested = JsonRpc.GetString(@params, "protocolVersion");
            string version = requested is "2025-11-25" or "2025-06-18" or "2025-03-26" ? requested : JsonRpc.ProtocolVersion;
            return JsonRpc.Result(id, new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = true }
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = ServerName,
                    ["version"] = "1.0.0"
                }
            });
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return ValueTask.CompletedTask;
            owner.UnregisterSession(this);
            _output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BackendSlot(string name, McpDefinition definition) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private IMcpClientTransport? _transport;
        private int _disposed;

        public string Name { get; } = name;
        public McpDefinition Definition { get; } = definition;
        public string Fingerprint { get; } = definition.Fingerprint();

        public Task<List<JsonObject>> ListToolsAsync(CancellationToken ct) =>
            RunWithRetryAsync(async transport =>
            {
                var tools = new List<JsonObject>();
                string? cursor = null;
                for (int page = 0; page < 20; page++)
                {
                    var p = cursor is null ? null : new JsonObject { ["cursor"] = cursor };
                    var list = await transport.RequestAsync("tools/list", p, ct).ConfigureAwait(false);
                    if (list["tools"] is JsonArray arr)
                    {
                        foreach (var item in arr.OfType<JsonObject>()) tools.Add((JsonObject)item.DeepClone());
                    }
                    cursor = JsonRpc.GetString(list, "nextCursor");
                    if (string.IsNullOrEmpty(cursor)) break;
                }
                return tools;
            }, ct);

        public Task<JsonObject> CallToolAsync(JsonObject @params, CancellationToken ct) =>
            RunWithRetryAsync(transport => transport.RequestAsync("tools/call", @params, ct), ct);

        private async Task<T> RunWithRetryAsync<T>(Func<IMcpClientTransport, Task<T>> action, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) == 1) throw new ObjectDisposedException(nameof(BackendSlot));
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var transport = await EnsureConnectedLockedAsync(ct).ConfigureAwait(false);
                    try
                    {
                        return await action(transport).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (attempt == 0 && ex is not McpRpcException && !ct.IsCancellationRequested)
                    {
                        await ResetTransportLockedAsync().ConfigureAwait(false);
                    }
                }
                throw new InvalidOperationException("Unreachable");
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<IMcpClientTransport> EnsureConnectedLockedAsync(CancellationToken ct)
        {
            if (_transport is not null) return _transport;

            IMcpClientTransport transport;
            if (Definition.IsRemote)
            {
                var url = Definition.Url ?? string.Empty;
                if (Definition.Transport == McpTransport.Sse)
                {
                    transport = new LegacySseClientTransport(url, Definition.Headers);
                    await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                }
                else
                {
                    transport = new StreamableHttpClientTransport(url, Definition.Headers);
                    try
                    {
                        await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
                    {
                        await DisposeQuietlyAsync(transport).ConfigureAwait(false);
                        transport = new LegacySseClientTransport(url, Definition.Headers);
                        await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                transport = new SessionClientTransport(StdioSession.Start(Definition));
                try
                {
                    await InitializeTransportAsync(transport, ct).ConfigureAwait(false);
                }
                catch
                {
                    await DisposeQuietlyAsync(transport).ConfigureAwait(false);
                    throw;
                }
            }

            _transport = transport;
            return transport;
        }

        private static async Task InitializeTransportAsync(IMcpClientTransport transport, CancellationToken ct)
        {
            await transport.RequestAsync("initialize", McpClient.ClientInitializeParams(), ct).ConfigureAwait(false);
            await transport.NotifyAsync("notifications/initialized", null, ct).ConfigureAwait(false);
        }

        private async Task ResetTransportLockedAsync()
        {
            var old = _transport;
            _transport = null;
            if (old is not null) await DisposeQuietlyAsync(old).ConfigureAwait(false);
        }

        private static async Task DisposeQuietlyAsync(IMcpClientTransport transport)
        {
            try { await transport.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await ResetTransportLockedAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
            }
        }
    }
}
