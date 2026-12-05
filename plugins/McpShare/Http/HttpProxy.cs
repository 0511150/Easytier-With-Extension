using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace McpShare.Http;

/// <summary>访问检查的结果。</summary>
public readonly record struct AccessDecision(bool Allowed, int Status = 403, string? Message = null)
{
    public static readonly AccessDecision Allow = new(true);

    public static AccessDecision Deny(string message, int status = 403) => new(false, status, message);
}

/// <summary>
/// 按 HTTP 转发到上游（本机 MCP，或其他设备发布的服务）：逐个请求改写 <c>Host</c> / <c>Origin</c> 为上游地址后转发，
/// 响应原样流式回传（chunked、SSE 不缓冲）。按 HTTP 而不是纯 TCP 转发，是因为 MCP SDK 对本机监听默认开启 DNS rebinding 防护，
/// 只接受 <c>Host: 127.0.0.1</c> / <c>localhost</c>。
/// </summary>
public sealed class HttpProxy
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<(string Host, int Port)?> _target;
    private readonly Func<IPEndPoint, HttpHead, CancellationToken, Task<AccessDecision>>? _authorize;
    private readonly Func<IPAddress?>? _localBind;
    private readonly Action<HttpHead>? _decorate;
    private readonly Func<bool>? _tls;
    private readonly Func<string?>? _gatewayService;

    /// <param name="target">上游地址（每个请求读取，对方 IP 变化后自动生效；null 表示对方不在线）。</param>
    /// <param name="authorize">每个请求的访问检查；null 时全部允许。</param>
    /// <param name="localBind">连接上游时使用的本机地址（多个网络时选对应网络的虚拟 IP）；null 时由系统选择。</param>
    /// <param name="decorate">转发前再改写请求头（挂载时附上配对密钥，发布时去掉它并附上登录令牌）。</param>
    /// <param name="tls">上游是否为 HTTPS（登录后共享的互联网 MCP）；null 为 HTTP。</param>
    /// <param name="gatewayService">上游是其他设备的宿主网关时的服务名（连上后先发前导一行）；null 或返回 null 时直连。</param>
    public HttpProxy(Func<(string Host, int Port)?> target, Func<IPEndPoint, HttpHead, CancellationToken, Task<AccessDecision>>? authorize = null,
        Func<IPAddress?>? localBind = null, Action<HttpHead>? decorate = null, Func<bool>? tls = null, Func<string?>? gatewayService = null)
    {
        _gatewayService = gatewayService;
        _target = target;
        _authorize = authorize;
        _localBind = localBind;
        _decorate = decorate;
        _tls = tls;
    }

    /// <summary>转发的请求数（界面统计）。</summary>
    public long Requests => Interlocked.Read(ref _requests);
    private long _requests;

    public string? LastError { get; private set; }

    public Task HandleAsync(TcpClient client, CancellationToken ct) =>
        HandleAsync(client, client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0), ct);

    /// <param name="remote">请求方的真实地址（经宿主网关接入时不是回环连接的地址）。</param>
    public async Task HandleAsync(TcpClient client, IPEndPoint remote, CancellationToken ct)
    {
        var clientStream = client.GetStream();
        var clientReader = new HttpReader(clientStream);
        TcpClient? upstream = null;
        Stream? upstreamStream = null;
        HttpReader? upstreamReader = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                HttpHead? request;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idle.CancelAfter(IdleTimeout);
                    try
                    {
                        request = await clientReader.ReadHeadAsync(idle.Token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException ex)
                    {
                        await HttpResponses.WriteErrorAsync(clientStream, 400, ex.Message, ct, close: true).ConfigureAwait(false);
                        return;
                    }
                }
                if (request is null) return;
                Interlocked.Increment(ref _requests);

                if (_authorize is not null)
                {
                    var decision = await _authorize(remote, request, ct).ConfigureAwait(false);
                    if (!decision.Allowed)
                    {
                        await HttpBody.DrainAsync(clientReader, request, ct).ConfigureAwait(false);
                        await HttpResponses.WriteErrorAsync(clientStream, decision.Status, decision.Message ?? "没有访问权限", ct, close: !request.KeepAlive).ConfigureAwait(false);
                        if (!request.KeepAlive) return;
                        continue;
                    }
                }

                if (_target() is not var (host, port))
                {
                    await HttpBody.DrainAsync(clientReader, request, ct).ConfigureAwait(false);
                    await HttpResponses.WriteErrorAsync(clientStream, 503, "对方设备不在线", ct, close: !request.KeepAlive).ConfigureAwait(false);
                    if (!request.KeepAlive) return;
                    continue;
                }
                bool tls = _tls?.Invoke() == true;
                string authority = tls && port == 443 ? host : FormatAuthority(host, port);
                bool clientKeepAlive = request.KeepAlive;
                bool upgrade = request.HasToken("Connection", "upgrade") && request.Get("Upgrade") is not null;
                RewriteRequest(request, authority);
                _decorate?.Invoke(request);

                if (upstream is null || !upstream.Connected)
                {
                    upstreamStream?.Dispose();
                    upstream?.Dispose();
                    try
                    {
                        upstream = await ConnectAsync(host, port, ct).ConfigureAwait(false);
                        upstreamStream = upstream.GetStream();
                        if (tls)
                        {
                            var ssl = new SslStream(upstreamStream, leaveInnerStreamOpen: false);
                            upstreamStream = ssl;
                            using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            hs.CancelAfter(ConnectTimeout);
                            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, hs.Token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        LastError = ex.Message;
                        upstreamStream?.Dispose();
                        upstreamStream = null;
                        upstream?.Dispose();
                        upstream = null;
                        await HttpBody.DrainAsync(clientReader, request, ct).ConfigureAwait(false);
                        await HttpResponses.WriteErrorAsync(clientStream, 502, $"无法连接 {authority}：{ex.Message}", ct, close: !clientKeepAlive).ConfigureAwait(false);
                        if (!clientKeepAlive) return;
                        continue;
                    }
                    upstreamReader = new HttpReader(upstreamStream!);
                }

                await upstreamStream!.WriteAsync(request.Serialize(), ct).ConfigureAwait(false);
                await HttpBody.RelayAsync(clientReader, upstreamStream, request, request.Method, ct).ConfigureAwait(false);

                HttpHead response;
                while (true)
                {
                    response = await upstreamReader!.ReadHeadAsync(ct).ConfigureAwait(false) ?? throw new IOException("上游关闭了连接");
                    if (response.Status is >= 100 and < 200 and not 101)
                    {
                        await clientStream.WriteAsync(response.Serialize(), ct).ConfigureAwait(false);
                        continue;
                    }
                    break;
                }

                if (response.Status == 101 && upgrade)
                {
                    await clientStream.WriteAsync(response.Serialize(), ct).ConfigureAwait(false);
                    await PipeAsync(clientReader, clientStream, upstreamReader, upstreamStream, ct).ConfigureAwait(false);
                    return;
                }

                bool upstreamKeepAlive = response.KeepAlive;
                if (!clientKeepAlive) response.Set("Connection", "close");
                await clientStream.WriteAsync(response.Serialize(), ct).ConfigureAwait(false);
                bool reusable = await HttpBody.RelayAsync(upstreamReader, clientStream, response, request.Method, ct).ConfigureAwait(false);
                await clientStream.FlushAsync(ct).ConfigureAwait(false);
                if (!reusable) return; // 以关闭连接结束的响应：客户端也要靠关闭来判断结束
                if (!upstreamKeepAlive)
                {
                    upstreamStream.Dispose();
                    upstreamStream = null;
                    upstream.Dispose();
                    upstream = null;
                }
                if (!clientKeepAlive) return;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
        {
            // 任一端断开
        }
        finally
        {
            upstreamStream?.Dispose();
            upstream?.Dispose();
        }
    }

    /// <summary>改写转发的请求头：Host / Origin 换成上游地址，去掉逐跳字段。</summary>
    public static void RewriteRequest(HttpHead request, string authority)
    {
        request.Set("Host", authority);
        if (request.Get("Origin") is { Length: > 0 } origin && Uri.TryCreate(origin, UriKind.Absolute, out var o))
        {
            request.Set("Origin", $"{o.Scheme}://{authority}");
        }
        request.Remove("Proxy-Connection");
        request.Remove("Expect"); // 不处理 100-continue：直接发送报文体
        // 绝对形式的请求目标改成路径
        if (Uri.TryCreate(request.Target, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
        {
            request.Target = abs.PathAndQuery;
        }
    }

    public static string FormatAuthority(string host, int port) =>
        (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]" : host) + ":" + port;

    private async Task<TcpClient> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var bind = _localBind?.Invoke();
        var client = bind is null ? new TcpClient() : new TcpClient(new IPEndPoint(bind, 0));
        client.NoDelay = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ConnectTimeout);
        try
        {
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            if (_gatewayService?.Invoke() is { } service) await EasyTierExt.PluginKit.PortGatewayClient.SendPreambleAsync(client.Client, service, cts.Token).ConfigureAwait(false);
            return client;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException("连接超时");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task PipeAsync(HttpReader clientReader, Stream clientStream, HttpReader upstreamReader, Stream upstreamStream, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Copy(HttpReader from, Stream to)
        {
            var buf = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    int n = await from.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    await to.WriteAsync(buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                cts.Cancel();
            }
        }
        await Task.WhenAll(Copy(clientReader, upstreamStream), Copy(upstreamReader, clientStream)).ConfigureAwait(false);
    }
}
