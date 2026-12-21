using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using EasyTierExt.PluginKit;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Engine;

/// <param name="ReplacesExistingKey">
/// 该设备 ID 已与本机配对、但请求里是另一把密钥：同意后会替换原密钥（原设备随后无法再连接）。
/// 设备 ID 会在握手时发给任何连接者，界面必须明确提示，以免把冒用 ID 的请求当成原设备重新配对。
/// </param>
public sealed record PairRequestInfo(string DeviceId, string Name, IPAddress RemoteIp, bool ReplacesExistingKey = false);

public enum PairOutcome
{
    Accepted,
    Rejected,
    Failed
}

/// <summary>
/// 设备连接中心：经统一端口网关（TCP 65000，<see cref="AttachGateway"/>）接收连接；过渡期另在各虚拟网络的本机虚拟 IP 上监听旧端口；与每台已配对设备保持一条双向连接（双方同时连上时保留 id 较小一方发起的那条）。
/// 未配对的设备只能发起配对请求，必须经本机用户同意。
/// </summary>
public sealed class PeerHub : IAsyncDisposable
{
    private readonly string _localId;
    private readonly Func<string> _localName;
    private readonly Func<string, byte[]?> _getKey;
    private readonly int _port;
    private readonly ConcurrentDictionary<IPAddress, TcpListener> _listeners = new();
    private readonly ConcurrentDictionary<string, PeerSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _dialing = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _bindLock = new();
    private readonly object _sessionLock = new();
    private GatewayTcpListener? _gateway;
    private int _pairPending;

    public PeerHub(string localId, Func<string> localName, Func<string, byte[]?> getKey, int port = Protocol.DefaultPort)
    {
        _localId = localId;
        _localName = localName;
        _getKey = getKey;
        _port = port;
        _ = Task.Run(HeartbeatLoopAsync);
    }

    /// <summary>收到配对请求时询问本机用户，返回 true 表示同意。</summary>
    public Func<PairRequestInfo, CancellationToken, Task<bool>>? ConsentAsync { get; set; }

    /// <summary>按请求来源地址与是否自动发起判定配对请求的处理方式（“完全信任该网络”）；未设置时一律询问用户。</summary>
    public Func<IPAddress, bool, PairRequestDecision>? PairDecider { get; set; }

    /// <summary>
    /// 来源地址与设备 ID 是否允许连接 / 配对（共享鼠标 2.1.0 起：只在本机完全信任的网络中、本机接受的设备）；未设置时都允许。
    /// 不允许的连接回复“未配对”（对方随之移除本机），配对请求直接拒绝。
    /// </summary>
    public Func<IPAddress, string, bool>? Allowed { get; set; }

    /// <summary>断开满足条件的会话（如来源网络不再被信任）。</summary>
    public void DisconnectWhere(Func<PeerSession, bool> predicate)
    {
        foreach (var s in _sessions.Values)
        {
            if (!s.IsClosed && predicate(s)) s.Close();
        }
    }

    /// <summary>本机同意配对后保存对方（id、名称、密钥）。</summary>
    public Action<string, string, byte[]>? Paired { get; set; }

    /// <summary>连接对方时被告知“未配对”（对方已移除本机）。</summary>
    public Action<string>? RemoteUnpaired { get; set; }

    public event Action<PeerSession>? SessionOpened;
    public event Action<PeerSession>? SessionClosed;
    public event Action<PeerSession, MsgType, byte[]>? MessageReceived;

    /// <summary>是否在虚拟 IP 上监听旧端口（<see cref="SetBindAddresses"/>）；宿主支持网关且旧端口已退役时设为 false。</summary>
    public bool LegacyListening { get; set; } = true;

    public string? LastBindError { get; private set; }
    public int ListeningCount => _listeners.Count;

    public int GetBoundPort(IPAddress address) =>
        _listeners.TryGetValue(address, out var l) ? ((IPEndPoint)l.LocalEndpoint).Port : 0;

    public bool IsConnected(string peerId) => _sessions.TryGetValue(peerId, out var s) && !s.IsClosed;

    public IReadOnlyCollection<string> ConnectedIds => _sessions.Where(kv => !kv.Value.IsClosed).Select(kv => kv.Key).ToList();

    public bool Send(string peerId, byte[] frame) => _sessions.TryGetValue(peerId, out var s) && s.Send(frame);

    public void Broadcast(byte[] frame)
    {
        foreach (var s in _sessions.Values) s.Send(frame);
    }

    public void Disconnect(string peerId)
    {
        if (_sessions.TryGetValue(peerId, out var s)) s.Close();
    }

    // ---------------- 监听 ----------------

    public void SetBindAddresses(IEnumerable<IPAddress> addresses)
    {
        lock (_bindLock)
        {
            if (_cts.IsCancellationRequested) return;
            var wanted = LegacyListening ? addresses.Distinct().ToHashSet() : [];
            foreach (var (ip, listener) in _listeners)
            {
                if (wanted.Contains(ip)) continue;
                if (_listeners.TryRemove(ip, out _))
                {
                    try { listener.Stop(); } catch { }
                }
            }

            string? error = null;
            foreach (var ip in wanted)
            {
                if (_listeners.ContainsKey(ip)) continue;
                try
                {
                    var listener = new TcpListener(ip, _port);
                    listener.Start();
                    _listeners[ip] = listener;
                    _ = Task.Run(() => AcceptLoopAsync(listener));
                }
                catch (SocketException ex)
                {
                    error = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                        ? Tr($"TCP {_port} 端口已被占用", $"TCP port {_port} is already in use")
                        : Tr($"无法监听 {ip}:{_port}（{ex.SocketErrorCode}）", $"Can't listen on {ip}:{_port} ({ex.SocketErrorCode})");
                }
            }
            LastBindError = error;
        }
    }

    /// <summary>开始接收经统一端口网关接入的连接，与旧端口连接走同一套处理；随本对象释放。</summary>
    public void AttachGateway(GatewayTcpListener gateway)
    {
        _gateway = gateway;
        _ = Task.Run(() => GatewayAcceptLoopAsync(gateway));
    }

    private async Task GatewayAcceptLoopAsync(GatewayTcpListener gateway)
    {
        while (!_cts.IsCancellationRequested)
        {
            GatewayTcpAccepted accepted;
            try
            {
                accepted = await gateway.AcceptAsync(_cts.Token);
            }
            catch
            {
                return; // 监听已停止
            }
            _ = Task.Run(() => HandleIncomingAsync(accepted.Client, accepted.RemoteEndPoint));
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                return; // 监听已停止
            }
            _ = Task.Run(() => HandleIncomingAsync(client, client.Client.RemoteEndPoint as IPEndPoint));
        }
    }

    /// <param name="remote">对端真实地址（网关接入时 TcpClient 是回环连接，不能取它的 RemoteEndPoint）。</param>
    private async Task HandleIncomingAsync(TcpClient client, IPEndPoint? remote)
    {
        bool keep = false;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(Protocol.HandshakeTimeoutMs);

            var nonceS = Protocol.Nonce();
            await WriteAsync(stream, Protocol.JsonFrame(MsgType.Challenge, new ChallengeMsg { Id = _localId, Nonce = Convert.ToBase64String(nonceS) }), timeout.Token);
            var (type, payload) = await Protocol.ReadFrameAsync(stream, timeout.Token);

            if (type == MsgType.Auth)
            {
                var auth = Protocol.ParseJson<AuthMsg>(payload);
                if (auth is null || !Protocol.IsValidId(auth.Id) || auth.Id == _localId) return;
                var key = _getKey(auth.Id);
                var remoteIp = Normalize(remote?.Address ?? IPAddress.None);
                if (key is null || Allowed?.Invoke(remoteIp, auth.Id) == false)
                {
                    await WriteAsync(stream, Protocol.JsonFrame(MsgType.AuthFail, new AuthFailMsg { Reason = AuthFailMsg.Unpaired }), timeout.Token);
                    return;
                }
                byte[] nonceC = Convert.FromBase64String(auth.Nonce);
                if (nonceC.Length != 16 || !Protocol.MacEquals(Protocol.Mac(key, "C", nonceS, nonceC, auth.Id, _localId), auth.Mac))
                {
                    await WriteAsync(stream, Protocol.JsonFrame(MsgType.AuthFail, new AuthFailMsg { Reason = AuthFailMsg.BadMac }), timeout.Token);
                    return;
                }
                var mac = Protocol.Mac(key, "S", nonceC, nonceS, _localId, auth.Id);
                await WriteAsync(stream, Protocol.JsonFrame(MsgType.AuthOk, new AuthOkMsg { Mac = Convert.ToBase64String(mac) }), timeout.Token);
                keep = Register(new PeerSession(auth.Id, isDialer: false, client, stream, remote));
            }
            else if (type == MsgType.PairRequest)
            {
                await HandlePairRequestAsync(remote, stream, payload);
            }
        }
        catch
        {
        }
        finally
        {
            if (!keep) client.Dispose();
        }
    }

    /// <summary>配对请求里设备名称的最大长度。</summary>
    public const int MaxNameLength = 64;

    /// <summary>
    /// 清理对方提供的设备名称：去掉控制字符与双向文本控制符、首尾空白，截断到 <see cref="MaxNameLength"/> 字（不拆开代理对）；
    /// 结果为空时返回 <paramref name="fallback"/>。
    /// </summary>
    public static string SanitizeName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }
        var builder = new System.Text.StringBuilder(Math.Min(name.Length, MaxNameLength * 2));
        foreach (char c in name)
        {
            if (char.IsControl(c) || c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩' or '‎' or '‏' or '؜')
            {
                continue;
            }
            builder.Append(c);
            if (builder.Length > MaxNameLength * 2)
            {
                break;
            }
        }
        var text = builder.ToString().Trim();
        if (text.Length > MaxNameLength)
        {
            int length = MaxNameLength;
            if (char.IsHighSurrogate(text[length - 1]))
            {
                length--;
            }
            text = text[..length].TrimEnd();
        }
        return text.Length == 0 ? fallback : text;
    }

    private async Task HandlePairRequestAsync(IPEndPoint? remote, NetworkStream stream, byte[] payload)
    {
        var req = Protocol.ParseJson<PairRequestMsg>(payload);
        byte[] key;
        try
        {
            key = req is null ? [] : Convert.FromBase64String(req.Key);
        }
        catch (FormatException)
        {
            return;
        }
        if (req is null || !Protocol.IsValidId(req.Id) || req.Id == _localId || key.Length != Protocol.KeyBytes) return;

        bool ok;
        var ip = Normalize(remote?.Address ?? IPAddress.None);
        // 显示与保存的都是清理后的名称（去掉控制字符、截断到 64 字）
        string name = SanitizeName(req.Name, ip.ToString());
        var existing = _getKey(req.Id);
        if (Allowed?.Invoke(ip, req.Id) == false)
        {
            ok = false; // 不在本机信任的网络中，或本机不接受该设备
        }
        else if (existing is not null && existing.AsSpan().SequenceEqual(key))
        {
            ok = true; // 已配对过（对方重新请求），无需再次确认
        }
        else if (PairDecider?.Invoke(ip, req.Auto) is { } decision && decision != PairRequestDecision.Ask)
        {
            ok = decision == PairRequestDecision.AutoAccept; // 信任网络直接同意；自动请求来自不信任的网络则静默拒绝
        }
        else if (ConsentAsync is null || Interlocked.CompareExchange(ref _pairPending, 1, 0) != 0)
        {
            ok = false; // 同一时间只处理一个配对请求
        }
        else
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                wait.CancelAfter(Protocol.ConsentTimeoutMs);
                // 设备 ID 已配对但密钥不同：同意会替换原密钥，确认界面需要明确提示
                ok = await ConsentAsync(new PairRequestInfo(req.Id, name, ip, ReplacesExistingKey: existing is not null), wait.Token);
            }
            catch
            {
                ok = false;
            }
            finally
            {
                Interlocked.Exchange(ref _pairPending, 0);
            }
        }

        if (ok) Paired?.Invoke(req.Id, name, key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(Protocol.HandshakeTimeoutMs);
        await WriteAsync(stream, Protocol.JsonFrame(MsgType.PairResult, new PairResultMsg { Ok = ok, Id = _localId, Name = _localName() }), timeout.Token);
    }

    // ---------------- 主动连接 ----------------

    /// <summary>未连接且没有正在进行的连接时，在后台连接对方。<paramref name="service"/> 不为 null 时连的是对端网关，连上后先发前导。</summary>
    public void Connect(string peerId, IPEndPoint endpoint, string? service = null)
    {
        if (IsConnected(peerId) || _cts.IsCancellationRequested) return;
        if (!_dialing.TryAdd(peerId, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await DialAsync(peerId, endpoint, service);
            }
            catch
            {
            }
            finally
            {
                _dialing.TryRemove(peerId, out _);
            }
        });
    }

    private async Task DialAsync(string peerId, IPEndPoint endpoint, string? service)
    {
        var key = _getKey(peerId);
        if (key is null) return;

        var client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
        bool keep = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(Protocol.ConnectTimeoutMs + Protocol.HandshakeTimeoutMs);
            await client.ConnectAsync(endpoint, timeout.Token);
            if (service is not null) await PortGatewayClient.SendPreambleAsync(client.Client, service, timeout.Token);
            var stream = client.GetStream();

            var challenge = await ReadChallengeAsync(stream, peerId, timeout.Token);
            if (challenge is null) return;

            var nonceC = Protocol.Nonce();
            var mac = Protocol.Mac(key, "C", challenge, nonceC, _localId, peerId);
            await WriteAsync(stream, Protocol.JsonFrame(MsgType.Auth, new AuthMsg
            {
                Id = _localId,
                Nonce = Convert.ToBase64String(nonceC),
                Mac = Convert.ToBase64String(mac)
            }), timeout.Token);

            var (type, payload) = await Protocol.ReadFrameAsync(stream, timeout.Token);
            if (type == MsgType.AuthFail)
            {
                if (Protocol.ParseJson<AuthFailMsg>(payload)?.Reason == AuthFailMsg.Unpaired) RemoteUnpaired?.Invoke(peerId);
                return;
            }
            if (type != MsgType.AuthOk) return;
            var ok = Protocol.ParseJson<AuthOkMsg>(payload);
            if (ok is null || !Protocol.MacEquals(Protocol.Mac(key, "S", nonceC, challenge, peerId, _localId), ok.Mac)) return;

            keep = Register(new PeerSession(peerId, isDialer: true, client, stream));
        }
        finally
        {
            if (!keep) client.Dispose();
        }
    }

    /// <summary>向对方发起配对：对方用户同意后双方保存同一个密钥。</summary>
    public async Task<(PairOutcome Outcome, string Name)> RequestPairAsync(string peerId, IPEndPoint endpoint, byte[] key, CancellationToken ct, bool auto = false, string? service = null)
    {
        using var client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            timeout.CancelAfter(Protocol.ConnectTimeoutMs + Protocol.ConsentTimeoutMs + Protocol.HandshakeTimeoutMs);
            await client.ConnectAsync(endpoint, timeout.Token);
            if (service is not null) await PortGatewayClient.SendPreambleAsync(client.Client, service, timeout.Token);
            var stream = client.GetStream();
            if (await ReadChallengeAsync(stream, peerId, timeout.Token) is null) return (PairOutcome.Failed, string.Empty);

            await WriteAsync(stream, Protocol.JsonFrame(MsgType.PairRequest, new PairRequestMsg
            {
                Id = _localId,
                Name = _localName(),
                Key = Convert.ToBase64String(key),
                Auto = auto
            }), timeout.Token);

            var (type, payload) = await Protocol.ReadFrameAsync(stream, timeout.Token);
            var result = type == MsgType.PairResult ? Protocol.ParseJson<PairResultMsg>(payload) : null;
            if (result is null || result.Id != peerId) return (PairOutcome.Failed, string.Empty);
            return (result.Ok ? PairOutcome.Accepted : PairOutcome.Rejected, result.Name);
        }
        catch
        {
            return (PairOutcome.Failed, string.Empty);
        }
    }

    private static async Task<byte[]?> ReadChallengeAsync(NetworkStream stream, string expectedId, CancellationToken ct)
    {
        var (type, payload) = await Protocol.ReadFrameAsync(stream, ct);
        if (type != MsgType.Challenge) return null;
        var ch = Protocol.ParseJson<ChallengeMsg>(payload);
        // 对方必须是预期的设备，防止旧 IP 已被其他设备使用
        if (ch is null || ch.Id != expectedId || ch.Version != Protocol.Version) return null;
        try
        {
            var nonce = Convert.FromBase64String(ch.Nonce);
            return nonce.Length == 16 ? nonce : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static async Task WriteAsync(NetworkStream stream, byte[] frame, CancellationToken ct)
    {
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    // ---------------- 会话管理 ----------------

    private bool Register(PeerSession session)
    {
        PeerSession? replaced = null;
        lock (_sessionLock)
        {
            if (_cts.IsCancellationRequested) return false;
            if (_sessions.TryGetValue(session.PeerId, out var existing) && !existing.IsClosed)
            {
                // 双方同时连上：保留 id 较小一方发起的连接，两端规则一致
                bool localIsSmaller = string.CompareOrdinal(_localId, session.PeerId) < 0;
                bool existingPreferred = existing.IsDialer == localIsSmaller;
                if (existingPreferred) return false;
                replaced = existing;
            }
            _sessions[session.PeerId] = session;
        }

        session.Start(OnMessage, OnClosed);
        replaced?.Close();
        SessionOpened?.Invoke(session);
        return true;
    }

    private void OnMessage(PeerSession session, MsgType type, byte[] payload)
    {
        switch (type)
        {
            case MsgType.Ping:
                session.Send(Protocol.Frame(MsgType.Pong));
                return;
            case MsgType.Pong:
                return;
        }
        if (_sessions.TryGetValue(session.PeerId, out var current) && current == session)
        {
            MessageReceived?.Invoke(session, type, payload);
        }
    }

    private void OnClosed(PeerSession session)
    {
        bool removed;
        lock (_sessionLock)
        {
            removed = _sessions.TryGetValue(session.PeerId, out var current) && current == session &&
                      _sessions.TryRemove(session.PeerId, out _);
        }
        if (removed) SessionClosed?.Invoke(session);
    }

    private async Task HeartbeatLoopAsync()
    {
        var ping = Protocol.Frame(MsgType.Ping);
        long lastTick = Environment.TickCount64;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Protocol.PingIntervalMs, _cts.Token);
            }
            catch
            {
                return;
            }
            long now = Environment.TickCount64;
            bool resumedFromSleep = now - lastTick > Protocol.PingIntervalMs * 5L;
            lastTick = now;
            foreach (var s in _sessions.Values)
            {
                if (resumedFromSleep)
                {
                    // 系统刚从休眠/睡眠唤醒：先重置空闲计时并补发心跳，避免 TickCount64 跨休眠跳变瞬间误杀健康连接
                    s.Touch();
                    s.Send(ping);
                }
                else if (s.IdleMs > Protocol.DeadAfterMs) s.Close();
                else s.Send(ping);
            }
        }
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    public ValueTask DisposeAsync()
    {
        lock (_sessionLock) _cts.Cancel();
        lock (_bindLock)
        {
            foreach (var l in _listeners.Values)
            {
                try { l.Stop(); } catch { }
            }
            _listeners.Clear();
        }
        foreach (var s in _sessions.Values) s.Close();
        return _gateway?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
