using System.Net;
using System.Net.Sockets;
using EasyTierExt.PluginKit;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSharePlugin.Engine;

/// <summary>
/// 分享端服务：经统一端口网关（TCP 65000，服务名 file-share）接收连接；过渡期或宿主不支持网关时仍在各虚拟网 IP 上监听 TCP（默认 39730）。只向分享对象内的设备列出和提供文件。
/// 设备 ID 由对方自报（虚拟网本身已用网络密钥隔离），见 README 的“信任边界”。
/// </summary>
public sealed class FileShareServer : IAsyncDisposable
{
    private readonly ShareStore _store;
    private readonly int _port;
    private readonly object _lock = new();
    private readonly Dictionary<IPAddress, TcpListener> _listeners = new();
    private readonly Dictionary<IPAddress, int> _perIp = new();
    private readonly CancellationTokenSource _cts = new();
    private GatewayTcpListener? _gateway;
    private int _connections;
    private int _activeUploads;

    public FileShareServer(ShareStore store, int port = FileShareProtocol.DefaultPort)
    {
        _store = store;
        _port = port;
    }

    /// <summary>对方设备完整收到一个文件后触发（分享 id、设备 ID、设备名）。</summary>
    public event Action<string, string, string>? Delivered;

    /// <summary>正在发送的连接数（界面显示）。</summary>
    public int ActiveUploads => Volatile.Read(ref _activeUploads);

    /// <summary>网关登记的服务名（等于插件 ID）。</summary>
    public const string GatewayService = "file-share";

    /// <summary>是否在各虚拟 IP 上监听旧端口（过渡期或宿主不支持网关时为 true，改后需再调用 <see cref="SetBindAddresses"/>）。</summary>
    public bool LegacyEnabled { get; set; } = true;

    /// <summary>最近一条连接的对端真实地址（经网关时取自网关头，不是回环地址；测试与诊断用）。</summary>
    public IPEndPoint? LastRemoteEndPoint { get; private set; }

    public string? LastBindError { get; private set; }

    public int ListeningCount
    {
        get { lock (_lock) return _listeners.Count; }
    }

    /// <summary>实际监听的端口（构造时传 0 由系统分配，测试用）。</summary>
    public int GetBoundPort(IPAddress address)
    {
        lock (_lock) return _listeners.TryGetValue(address, out var l) ? ((IPEndPoint)l.LocalEndpoint).Port : 0;
    }

    /// <summary>只在这些地址（本机虚拟 IP）上监听；不在列表中的监听停止。</summary>
    public void SetBindAddresses(IEnumerable<IPAddress> addresses)
    {
        var wanted = LegacyEnabled ? addresses.Distinct().ToHashSet() : [];
        lock (_lock)
        {
            foreach (var ip in _listeners.Keys.Where(ip => !wanted.Contains(ip)).ToList())
            {
                try { _listeners[ip].Stop(); } catch { }
                _listeners.Remove(ip);
            }
            string? error = null;
            foreach (var ip in wanted.Where(ip => !_listeners.ContainsKey(ip)))
            {
                try
                {
                    var listener = new TcpListener(ip, _port);
                    listener.Start(32);
                    _listeners[ip] = listener;
                    _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
                }
                catch (Exception ex)
                {
                    error = $"{ip}:{_port} {ex.Message}";
                }
            }
            LastBindError = error;
        }
    }

    /// <summary>
    /// 经统一端口网关（TCP 65000）接收连接，服务名 <see cref="GatewayService"/>；与旧端口监听共用同一处理路径。
    /// 登记失败时抛出异常（调用方应保留旧端口监听）。
    /// </summary>
    public async Task StartGatewayAsync(IGatewayRegistrar registrar)
    {
        var gateway = await GatewayTcpListener.StartAsync(registrar, GatewayService).ConfigureAwait(false);
        _gateway = gateway;
        _ = Task.Run(() => GatewayAcceptLoopAsync(gateway, _cts.Token));
    }

    private async Task GatewayAcceptLoopAsync(GatewayTcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            GatewayTcpAccepted accepted;
            try
            {
                accepted = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            // 对端地址取网关给的真实地址（TcpClient 本身是回环连接）
            Serve(accepted.Client, accepted.RemoteEndPoint, ct);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            Serve(client, client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0), ct);
        }
    }

    /// <summary>处理一条已接入的连接（旧端口与网关共用）：<paramref name="remote"/> 是对端真实地址。</summary>
    private void Serve(TcpClient client, IPEndPoint remote, CancellationToken ct)
    {
        var ip = remote.Address;
        if (!TryEnter(ip))
        {
            client.Dispose();
            return;
        }
        LastRemoteEndPoint = remote;
        _ = Task.Run(async () =>
        {
            try
            {
                await HandleAsync(client, ct).ConfigureAwait(false);
            }
            catch
            {
                // 单个连接的异常不影响服务
            }
            finally
            {
                client.Dispose();
                Leave(ip);
            }
        });
    }

    private bool TryEnter(IPAddress ip)
    {
        lock (_lock)
        {
            int n = _perIp.GetValueOrDefault(ip);
            if (_connections >= FileShareProtocol.MaxConnections || n >= FileShareProtocol.MaxConnectionsPerIp) return false;
            _perIp[ip] = n + 1;
            _connections++;
            return true;
        }
    }

    private void Leave(IPAddress ip)
    {
        lock (_lock)
        {
            _connections--;
            if (_perIp.TryGetValue(ip, out var n))
            {
                if (n <= 1) _perIp.Remove(ip);
                else _perIp[ip] = n - 1;
            }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var stream = client.GetStream();

        FileMessage? request;
        using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hs.CancelAfter(FileShareProtocol.HandshakeTimeoutMs);
            try
            {
                request = await FileShareProtocol.ReadAsync(stream, FileShareProtocol.MaxRequestFrameBytes, hs.Token).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                await TrySendAsync(stream, FileMessage.Error(FileShareProtocol.ErrorBadRequest), ct).ConfigureAwait(false);
                return;
            }
        }
        if (request is null) return;
        if (request.Magic != FileShareProtocol.Magic || request.V != FileShareProtocol.Version)
        {
            await TrySendAsync(stream, FileMessage.Error(FileShareProtocol.ErrorVersion, Tr($"协议版本 {FileShareProtocol.Version}", $"Protocol version {FileShareProtocol.Version}")), ct).ConfigureAwait(false);
            return;
        }
        if (!FileShareProtocol.IsValidDeviceId(request.DeviceId))
        {
            await TrySendAsync(stream, FileMessage.Error(FileShareProtocol.ErrorBadRequest, Tr("设备 ID 无效", "Invalid device ID")), ct).ConfigureAwait(false);
            return;
        }

        switch (request.Type)
        {
            case FileShareProtocol.TypeList:
                await TrySendAsync(stream, new FileMessage
                {
                    Type = FileShareProtocol.TypeFiles,
                    Files = _store.ListFor(request.DeviceId),
                    Capabilities = [FileShareProtocol.CapabilityRange]
                }, ct).ConfigureAwait(false);
                return;
            case FileShareProtocol.TypeGet:
                await SendFileAsync(stream, request, ct).ConfigureAwait(false);
                return;
            default:
                await TrySendAsync(stream, FileMessage.Error(FileShareProtocol.ErrorBadRequest, Tr("未知请求", "Unknown request")), ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task SendFileAsync(NetworkStream stream, FileMessage request, CancellationToken ct)
    {
        long offset = request.Offset ?? 0;
        string? expected = request.Sha256 is { } h && FileShareProtocol.IsValidSha256(h) ? h : null;
        var check = _store.CheckDownload(request.DeviceId, request.FileId, expected, offset);
        if (check.Error is { } err || check.Share is not { } share)
        {
            await TrySendAsync(stream, FileMessage.Error(check.Error ?? FileShareProtocol.ErrorNotFound), ct).ConfigureAwait(false);
            return;
        }

        FileStream fs;
        try
        {
            // 允许分享者在发送期间移动 / 改名 / 删除文件（发送中的连接读到的仍是打开时的文件）
            fs = new FileStream(share.Path, FileMode.Open, FileAccess.Read,
                System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete, FileShareProtocol.ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex)
        {
            await TrySendAsync(stream, FileMessage.Error(FileShareProtocol.ErrorIo, ex.Message), ct).ConfigureAwait(false);
            return;
        }

        Interlocked.Increment(ref _activeUploads);
        try
        {
            await using var _ = fs;
            if (fs.Length != share.Size)
            {
                await TrySendAsync(stream, FileMessage.Error(FileShareProtocol.ErrorChanged), ct).ConfigureAwait(false);
                _store.Refresh();
                return;
            }
            long? requestedLength = request.Length;
            long toSend;
            if (requestedLength is { } len)
            {
                if (len <= 0 || offset > share.Size || len > share.Size - offset)
                {
                    await TrySendAsync(stream, FileMessage.Error(FileShareProtocol.ErrorRange), ct).ConfigureAwait(false);
                    return;
                }
                toSend = len;
            }
            else
            {
                toSend = share.Size - offset;
            }
            await FileShareProtocol.WriteAsync(stream, new FileMessage
            {
                Type = FileShareProtocol.TypeFile,
                FileId = share.Id,
                Name = share.Name,
                Size = share.Size,
                Sha256 = share.Sha256,
                Offset = offset,
                Length = requestedLength
            }, ct).ConfigureAwait(false);

            fs.Seek(offset, SeekOrigin.Begin);
            long remaining = toSend;
            var buffer = new byte[FileShareProtocol.ChunkBytes];
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (remaining > 0)
            {
                idle.CancelAfter(FileShareProtocol.IdleTimeoutMs);
                int want = (int)Math.Min(buffer.Length, remaining);
                int n = await fs.ReadAsync(buffer.AsMemory(0, want), idle.Token).ConfigureAwait(false);
                if (n == 0) return; // 文件被截短：对方收不全，校验失败后重新下载
                await stream.WriteAsync(buffer.AsMemory(0, n), idle.Token).ConfigureAwait(false);
                remaining -= n;
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
            // 等对方读完并关闭连接（避免关闭过早导致最后的数据被重置）
            ShutdownSend(stream);
            if (offset + toSend == share.Size)
            {
                _store.RecordDownload(share.Id, request.DeviceId!, request.Name ?? string.Empty);
                Delivered?.Invoke(share.Id, request.DeviceId!, request.Name ?? string.Empty);
            }
            using var linger = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linger.CancelAfter(5000);
            try { await stream.ReadAsync(new byte[1], linger.Token).ConfigureAwait(false); } catch { }
        }
        finally
        {
            Interlocked.Decrement(ref _activeUploads);
        }
    }

    private static void ShutdownSend(NetworkStream stream)
    {
        try { stream.Socket.Shutdown(SocketShutdown.Send); } catch { }
    }

    private static async Task TrySendAsync(Stream stream, FileMessage message, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(FileShareProtocol.HandshakeTimeoutMs);
            await FileShareProtocol.WriteAsync(stream, message, cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_gateway is { } gateway) await gateway.DisposeAsync().ConfigureAwait(false);
        lock (_lock)
        {
            foreach (var l in _listeners.Values)
            {
                try { l.Stop(); } catch { }
            }
            _listeners.Clear();
        }
    }
}
