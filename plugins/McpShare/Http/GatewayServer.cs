using System.Net;
using System.Net.Sockets;
using EasyTierExt.PluginKit;

namespace McpShare.Http;

/// <summary>
/// 经宿主统一端口网关（TCP 65000）接收连接：以服务名登记后，对端连宿主 65000 并先发该服务名，宿主再转到这里。
/// 处理函数拿到的 <see cref="IPEndPoint"/> 是对端的真实地址（不是回环地址），访问控制与日志都用它。
/// </summary>
public sealed class GatewayServer : IAsyncDisposable
{
    private readonly Func<TcpClient, IPEndPoint, CancellationToken, Task> _handler;
    private readonly int _maxConnections;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<TcpClient> _clients = [];
    private GatewayTcpListener? _listener;
    private int _disposed;

    public GatewayServer(string service, Func<TcpClient, IPEndPoint, CancellationToken, Task> handler, int maxConnections = 64)
    {
        Service = service;
        _handler = handler;
        _maxConnections = maxConnections;
    }

    /// <summary>网关服务名。</summary>
    public string Service { get; }

    /// <summary>是否已在网关登记并在接收连接。</summary>
    public bool Listening => _listener is not null;

    /// <summary>登记失败的说明（成功时为 null）。</summary>
    public string? LastError { get; private set; }

    public int ConnectionCount
    {
        get { lock (_lock) return _clients.Count; }
    }

    /// <summary>登记服务名并开始接收；失败时不抛出，原因见 <see cref="LastError"/>。</summary>
    public async Task StartAsync(IGatewayRegistrar registrar)
    {
        try
        {
            var listener = await GatewayTcpListener.StartAsync(registrar, Service).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 1)
            {
                await listener.DisposeAsync().ConfigureAwait(false);
                return;
            }
            _listener = listener;
            LastError = null;
            _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        }
        catch (Exception ex)
        {
            LastError = $"登记网关服务 {Service} 失败：{ex.Message}";
        }
    }

    private async Task AcceptLoopAsync(GatewayTcpListener listener, CancellationToken ct)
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
            var client = accepted.Client;
            lock (_lock)
            {
                if (_clients.Count >= _maxConnections)
                {
                    client.Dispose();
                    continue;
                }
                _clients.Add(client);
            }
            client.NoDelay = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _handler(client, accepted.RemoteEndPoint, ct).ConfigureAwait(false);
                }
                catch
                {
                    // 单个连接的异常不影响接收
                }
                finally
                {
                    lock (_lock) _clients.Remove(client);
                    client.Dispose();
                }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        var listener = _listener;
        _listener = null;
        if (listener is not null) await listener.DisposeAsync().ConfigureAwait(false);
        lock (_lock)
        {
            foreach (var c in _clients) c.Dispose();
            _clients.Clear();
        }
        _cts.Dispose();
    }
}
