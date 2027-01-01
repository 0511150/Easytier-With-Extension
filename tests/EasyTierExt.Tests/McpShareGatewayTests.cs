using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpShare.Cli;
using McpShare.Http;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>McpShare 网络 / MCP 部分的测试：HTTP 报文、反向代理、Streamable HTTP 服务端、CLI / stdio 后端、stdio 桥、网关。全部只用 127.0.0.1 与临时端口。</summary>
public sealed class McpShareGatewayTests
{
    // ------------------------------------------------------------------ helpers

    private static CancellationTokenSource Timeout(int seconds = 15) => new(TimeSpan.FromSeconds(seconds));

    private static readonly JsonSerializerOptions Snake = McpJson.Options;

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("条件在限定时间内未满足");
            await Task.Delay(25);
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string ShellPath() =>
        OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } cs ? cs : "/bin/sh";

    private static CliTarget ShellTarget() => new("shell", "Shell", ShellPath(), "1.0", "测试用 shell", null, "devbox");

    private static string[] EchoArgs(string text) => OperatingSystem.IsWindows() ? ["/c", "echo", text] : ["-c", "echo " + text];

    private static string[] ExitArgs(int code) => OperatingSystem.IsWindows() ? ["/c", "exit", code.ToString()] : ["-c", "exit " + code];

    private static JsonArray ToJsonArray(IEnumerable<string> items) => new(items.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());

    private static JsonObject ToolCall(string tool, JsonObject arguments) => new() { ["name"] = tool, ["arguments"] = arguments };

    private static string CallText(JsonObject result) => result["content"]![0]!["text"]!.GetValue<string>();

    private static Task<(AccessDecision, McpCaller)> AllowAll(IPEndPoint remote, HttpHead head, CancellationToken ct) =>
        Task.FromResult((AccessDecision.Allow, new McpCaller("ip:" + remote.Address, "tester", remote.Address.ToString())));

    /// <summary>字节流，每次读取最多返回 1 个字节（模拟报文被拆成很多块）。</summary>
    private sealed class OneByteStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadOne(buffer, offset, count);
        private int ReadOne(byte[] buffer, int offset, int count)
        {
            if (count == 0 || _pos >= data.Length) return 0;
            buffer[offset] = data[_pos++];
            return 1;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0 || _pos >= data.Length) return ValueTask.FromResult(0);
            buffer.Span[0] = data[_pos++];
            return ValueTask.FromResult(1);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpReader ReaderOf(string text, bool oneByte = true)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        return new HttpReader(oneByte ? new OneByteStream(bytes) : new MemoryStream(bytes));
    }

    /// <summary>原始 TCP 客户端：发原始文本，读响应头 / 响应体 / 分块。</summary>
    private sealed class RawClient : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;

        private RawClient(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
            Reader = new HttpReader(_stream);
        }

        public HttpReader Reader { get; }

        public static async Task<RawClient> ConnectAsync(int port, CancellationToken ct)
        {
            var c = new TcpClient { NoDelay = true };
            await c.ConnectAsync(IPAddress.Loopback, port, ct);
            return new RawClient(c);
        }

        public Task SendAsync(string text, CancellationToken ct) => _stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).AsTask();

        public async Task<(HttpHead Head, byte[] Body)> ReadResponseAsync(CancellationToken ct, string method = "GET")
        {
            var head = await Reader.ReadHeadAsync(ct) ?? throw new IOException("连接已关闭");
            var body = await HttpBody.ReadAllAsync(Reader, head, 1 << 20, ct, method);
            return (head, body);
        }

        /// <summary>读一个 chunk；遇到结束块（含 trailer）返回 null。</summary>
        public async Task<string?> ReadChunkAsync(CancellationToken ct)
        {
            var line = await Reader.ReadLineAsync(4096, ct) ?? throw new IOException("连接已关闭");
            long size = HttpBody.ParseChunkSize(line);
            if (size == 0)
            {
                while ((await Reader.ReadLineAsync(4096, ct) ?? "").Length > 0) { }
                return null;
            }
            var buf = new byte[size];
            await Reader.ReadExactlyAsync(buf, ct);
            Assert.Equal(string.Empty, await Reader.ReadLineAsync(16, ct));
            return Encoding.UTF8.GetString(buf);
        }

        public void Dispose() => _client.Dispose();
    }

    /// <summary>假的上游：记录请求头，/sse 返回分块 SSE（第二个事件要等测试放行），其余返回带 Content-Length 的 JSON。</summary>
    private sealed class FakeUpstream : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<HttpHead> _requests = [];
        private readonly List<string> _bodies = [];
        private int _connections;

        public FakeUpstream()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public TaskCompletionSource ReleaseSecondEvent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Connections => Volatile.Read(ref _connections);

        public List<HttpHead> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public List<string> Bodies
        {
            get { lock (_requests) return [.. _bodies]; }
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var c = await _listener.AcceptTcpClientAsync(_cts.Token);
                    Interlocked.Increment(ref _connections);
                    _ = Task.Run(() => ServeAsync(c));
                }
            }
            catch
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var reader = new HttpReader(stream);
                while (await reader.ReadHeadAsync(_cts.Token) is { } req)
                {
                    var body = Encoding.UTF8.GetString(await HttpBody.ReadAllAsync(reader, req, 1 << 20, _cts.Token));
                    lock (_requests)
                    {
                        _requests.Add(req);
                        _bodies.Add(body);
                    }
                    if (req.Path == "/drop-once" && Requests.Count == 2) return;
                    if (req.Path == "/sse")
                    {
                        var head = HttpHead.Response(200, "OK");
                        head.Headers.Add(new("Content-Type", "text/event-stream"));
                        head.Headers.Add(new("Transfer-Encoding", "chunked"));
                        await stream.WriteAsync(head.Serialize(), _cts.Token);
                        await WriteChunkAsync(stream, "event: message\ndata: {\"n\":1}\n\n");
                        await ReleaseSecondEvent.Task.WaitAsync(TimeSpan.FromSeconds(12), _cts.Token);
                        await WriteChunkAsync(stream, "event: message\ndata: {\"n\":2}\n\n");
                        await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), _cts.Token);
                    }
                    else
                    {
                        var json = JsonSerializer.Serialize(new { path = req.Target, host = req.Get("Host"), origin = req.Get("Origin"), method = req.Method, body });
                        await HttpResponses.WriteJsonAsync(stream, 200, json, _cts.Token);
                    }
                }
            }
            catch
            {
            }
        }

        private async Task WriteChunkAsync(Stream stream, string text)
        {
            var payload = Encoding.UTF8.GetBytes(text);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(payload.Length.ToString("X") + "\r\n"), _cts.Token);
            await stream.WriteAsync(payload, _cts.Token);
            await stream.WriteAsync("\r\n"u8.ToArray(), _cts.Token);
            await stream.FlushAsync(_cts.Token);
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            ReleaseSecondEvent.TrySetResult();
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ProxyHarness : IAsyncDisposable
    {
        public HttpProxy Proxy { get; }
        public TcpListenerSet Listener { get; }
        public int Port => Listener.Port;

        public ProxyHarness(Func<(string Host, int Port)?> target, Func<IPEndPoint, HttpHead, CancellationToken, Task<AccessDecision>>? authorize = null)
        {
            Proxy = new HttpProxy(target, authorize);
            Listener = new TcpListenerSet(0, Proxy.HandleAsync);
            Listener.SetAddresses([IPAddress.Loopback]);
            Assert.True(Listener.Port > 0, Listener.LastError);
        }

        public ValueTask DisposeAsync() => Listener.DisposeAsync();
    }

    private sealed class McpHarness : IAsyncDisposable
    {
        public StreamableHttpServer Server { get; }
        public TcpListenerSet Listener { get; }
        public int Port => Listener.Port;
        public string Url => $"http://127.0.0.1:{Port}/mcp";

        public McpHarness(IMcpBackend backend, int maxSessions = 0)
        {
            Server = new StreamableHttpServer(backend, "/mcp", AllowAll, maxSessions);
            Listener = new TcpListenerSet(0, Server.HandleAsync);
            Listener.SetAddresses([IPAddress.Loopback]);
            Assert.True(Listener.Port > 0, Listener.LastError);
        }

        public async ValueTask DisposeAsync()
        {
            await Listener.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    private static McpHarness CliHarness(Action<CliCallRecord>? audit = null, int maxSessions = 0) =>
        new(new CliBackend(ShellTarget, audit), maxSessions);

    private static HttpRequestMessage Post(string url, string json, string accept, string? sessionId = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("Accept", accept);
        if (sessionId is not null) req.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, sessionId);
        return req;
    }

    private static string InitializeJson(int id = 1) =>
        JsonRpc.Request(id, "initialize", McpClient.ClientInitializeParams()).ToJsonString();

    // ------------------------------------------------------------------ 1. HttpHead / HttpReader / HttpBody

    [Fact]
    public async Task ReadHead_Request_PreservesOrderAndCase_AcrossOneBytePerRead()
    {
        using var cts = Timeout();
        var r = ReaderOf("POST /a/b?x=1&y=2 HTTP/1.1\r\nHost: example.com\r\nX-Foo: Bar\r\nx-foo: baz\r\ncontent-LENGTH: 5\r\n\r\nhello");
        var head = await r.ReadHeadAsync(cts.Token);

        Assert.NotNull(head);
        Assert.False(head.IsResponse);
        Assert.Equal("POST", head.Method);
        Assert.Equal("/a/b?x=1&y=2", head.Target);
        Assert.Equal("/a/b", head.Path);
        Assert.Equal("HTTP/1.1", head.Version);
        Assert.Equal(["Host=example.com", "X-Foo=Bar", "x-foo=baz", "content-LENGTH=5"], head.Headers.Select(h => h.Key + "=" + h.Value));
        Assert.Equal("Bar", head.Get("X-FOO")); // 不区分大小写，取第一个
        Assert.Equal(5, head.ContentLength);
        Assert.Equal("hello", Encoding.ASCII.GetString(await HttpBody.ReadAllAsync(r, head, 100, cts.Token)));
    }

    [Fact]
    public async Task ReadHead_Response_ParsesStatusAndReason()
    {
        using var cts = Timeout();
        var head = await ReaderOf("HTTP/1.1 404 Not Found\r\nContent-Type: text/plain\r\nContent-Length: 0\r\n\r\n").ReadHeadAsync(cts.Token);
        Assert.NotNull(head);
        Assert.True(head.IsResponse);
        Assert.Equal(404, head.Status);
        Assert.Equal("Not Found", head.Reason);
        Assert.Equal("text/plain", head.Get("content-type"));

        var noReason = await ReaderOf("HTTP/1.1 200\r\n\r\n").ReadHeadAsync(cts.Token);
        Assert.Equal(200, noReason!.Status);
        Assert.Equal(string.Empty, noReason.Reason);
    }

    [Fact]
    public async Task ReadHead_AcceptsBareLfAndSplitCrLf_AndSkipsLeadingBlankLines()
    {
        using var cts = Timeout();
        var lf = await ReaderOf("\r\n\nGET / HTTP/1.1\nHost: h\n\n").ReadHeadAsync(cts.Token);
        Assert.Equal("GET", lf!.Method);
        Assert.Equal("h", lf.Get("Host"));

        // 一字节一读时 \r 与 \n 必然落在不同的块里
        var split = await ReaderOf("GET /x HTTP/1.1\r\nA: 1\r\n\r\n").ReadHeadAsync(cts.Token);
        Assert.Equal("/x", split!.Target);
        Assert.Equal("1", split.Get("A"));
    }

    [Fact]
    public async Task ReadHead_EofBeforeMessage_ReturnsNull_MidHead_Throws()
    {
        using var cts = Timeout();
        Assert.Null(await ReaderOf("").ReadHeadAsync(cts.Token));
        await Assert.ThrowsAsync<IOException>(async () => await ReaderOf("GET / HTTP/1.1\r\nHost: h\r\n").ReadHeadAsync(cts.Token));
    }

    [Theory]
    [InlineData("garbage\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nno-colon-here\r\n\r\n")]
    [InlineData("get / HTTP/1.1\r\n\r\n")]
    [InlineData("HTTP/1.1 abc OK\r\n\r\n")]
    public async Task ReadHead_Malformed_ThrowsInvalidData(string raw)
    {
        using var cts = Timeout();
        await Assert.ThrowsAsync<InvalidDataException>(async () => await ReaderOf(raw, oneByte: false).ReadHeadAsync(cts.Token));
    }

    [Fact]
    public async Task ReadHead_OversizedLine_ThrowsInvalidData()
    {
        using var cts = Timeout();
        var raw = "GET / HTTP/1.1\r\nX: " + new string('a', 70_000) + "\r\n\r\n";
        await Assert.ThrowsAsync<InvalidDataException>(async () => await ReaderOf(raw, oneByte: false).ReadHeadAsync(cts.Token));
    }

    [Fact]
    public void HttpHead_Set_Remove_HasToken()
    {
        var head = HttpHead.Request("GET", "/");
        head.Headers.Add(new("Via", "a"));
        head.Headers.Add(new("host", "old"));
        head.Headers.Add(new("Via", "b"));
        head.Headers.Add(new("HOST", "dup"));

        head.Set("Host", "new"); // 替换第一个、删除其余同名，保留第一个的写法
        Assert.Equal(["Via=a", "host=new", "Via=b"], head.Headers.Select(h => h.Key + "=" + h.Value));
        head.Set("X-New", "1");
        Assert.Equal("X-New", head.Headers[^1].Key);

        head.Remove("via");
        Assert.Equal(["host=new", "X-New=1"], head.Headers.Select(h => h.Key + "=" + h.Value));
        Assert.Null(head.Get("Via"));

        head.Headers.Add(new("Connection", "keep-alive, Upgrade"));
        Assert.True(head.HasToken("connection", "upgrade"));
        Assert.True(head.HasToken("Connection", "Keep-Alive"));
        Assert.False(head.HasToken("Connection", "close"));
        Assert.False(head.HasToken("Other", "upgrade"));
    }

    [Theory]
    [InlineData("HTTP/1.1", null, true)]
    [InlineData("HTTP/1.1", "close", false)]
    [InlineData("HTTP/1.1", "Keep-Alive", true)]
    [InlineData("HTTP/1.0", null, false)]
    [InlineData("HTTP/1.0", "keep-alive", true)]
    [InlineData("HTTP/1.0", "close", false)]
    public void HttpHead_KeepAlive_FollowsVersionDefaults(string version, string? connection, bool expected)
    {
        var head = HttpHead.Request("GET", "/");
        head.Version = version;
        if (connection is not null) head.Headers.Add(new("Connection", connection));
        Assert.Equal(expected, head.KeepAlive);
    }

    [Fact]
    public async Task HttpHead_Serialize_RoundTripsByteForByte()
    {
        using var cts = Timeout();
        const string request = "GET /p?q=1 HTTP/1.1\r\nHost: h\r\nX-Mixed-Case: Yes\r\nx-lower: 1\r\n\r\n";
        const string response = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n";
        var req = await ReaderOf(request).ReadHeadAsync(cts.Token);
        var resp = await ReaderOf(response).ReadHeadAsync(cts.Token);
        Assert.Equal(request, Encoding.Latin1.GetString(req!.Serialize()));
        Assert.Equal(response, Encoding.Latin1.GetString(resp!.Serialize()));
    }

    [Theory]
    [InlineData("5", 5)]
    [InlineData("1A", 26)]
    [InlineData("ff", 255)]
    [InlineData("0", 0)]
    [InlineData("a;ext=1", 10)]
    [InlineData("  10  ", 16)]
    [InlineData("7fffffff", 2147483647)]
    public void ParseChunkSize_Valid(string line, long expected) => Assert.Equal(expected, HttpBody.ParseChunkSize(line));

    [Theory]
    [InlineData("")]
    [InlineData(";ext")]
    [InlineData("xyz")]
    [InlineData("-1")]
    [InlineData("1234567890123456")] // 16 位十六进制
    public void ParseChunkSize_Invalid_Throws(string line) => Assert.Throws<InvalidDataException>(() => HttpBody.ParseChunkSize(line));

    [Fact]
    public async Task ReadAll_ContentLength_ReadsExactlyAndLeavesNextMessage()
    {
        using var cts = Timeout();
        var r = ReaderOf("POST / HTTP/1.1\r\nContent-Length: 5\r\n\r\nabcdeNEXT\r\n");
        var head = (await r.ReadHeadAsync(cts.Token))!;
        Assert.Equal("abcde", Encoding.ASCII.GetString(await HttpBody.ReadAllAsync(r, head, 100, cts.Token)));
        Assert.Equal("NEXT", await r.ReadLineAsync(100, cts.Token));
    }

    [Fact]
    public async Task ReadAll_Chunked_DecodesAndConsumesTrailers()
    {
        using var cts = Timeout();
        var r = ReaderOf("POST / HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6;ext=1\r\n world\r\n0\r\nX-Trailer: v\r\n\r\nNEXT\r\n");
        var head = (await r.ReadHeadAsync(cts.Token))!;
        Assert.True(head.IsChunked);
        Assert.Equal("hello world", Encoding.ASCII.GetString(await HttpBody.ReadAllAsync(r, head, 100, cts.Token)));
        Assert.Equal("NEXT", await r.ReadLineAsync(100, cts.Token));
    }

    [Fact]
    public async Task ReadAll_TooLarge_ThrowsInvalidData()
    {
        using var cts = Timeout();
        var r = ReaderOf("POST / HTTP/1.1\r\nContent-Length: 50\r\n\r\n" + new string('x', 50), oneByte: false);
        var head = (await r.ReadHeadAsync(cts.Token))!;
        await Assert.ThrowsAsync<InvalidDataException>(() => HttpBody.ReadAllAsync(r, head, 10, cts.Token));

        var c = ReaderOf("POST / HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n14\r\n" + new string('x', 20) + "\r\n0\r\n\r\n", oneByte: false);
        var ch = (await c.ReadHeadAsync(cts.Token))!;
        await Assert.ThrowsAsync<InvalidDataException>(() => HttpBody.ReadAllAsync(c, ch, 10, cts.Token));
    }

    [Fact]
    public async Task ReadAll_NoBodyResponses_ReturnEmpty_CloseDelimitedReadsToEof()
    {
        using var cts = Timeout();
        var r = ReaderOf("HTTP/1.1 204 No Content\r\n\r\n");
        var head = (await r.ReadHeadAsync(cts.Token))!;
        Assert.Empty(await HttpBody.ReadAllAsync(r, head, 100, cts.Token));

        var r2 = ReaderOf("HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n");
        var h2 = (await r2.ReadHeadAsync(cts.Token))!;
        Assert.Empty(await HttpBody.ReadAllAsync(r2, h2, 100, cts.Token, "HEAD"));

        var r3 = ReaderOf("HTTP/1.0 200 OK\r\n\r\nuntil-close");
        var h3 = (await r3.ReadHeadAsync(cts.Token))!;
        Assert.Equal("until-close", Encoding.ASCII.GetString(await HttpBody.ReadAllAsync(r3, h3, 100, cts.Token)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relay_Chunked_PreservesFramingByteForByte(bool oneByte)
    {
        using var cts = Timeout();
        const string body = "5\r\nhello\r\na;foo=bar\r\n0123456789\r\n0\r\nT1: a\r\nT2: b\r\n\r\n";
        var r = ReaderOf("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + body + "TAIL\r\n", oneByte);
        var head = (await r.ReadHeadAsync(cts.Token))!;
        var output = new MemoryStream();

        Assert.True(await HttpBody.RelayAsync(r, output, head, "GET", cts.Token));

        Assert.Equal(body, Encoding.Latin1.GetString(output.ToArray()));
        Assert.Equal("TAIL", await r.ReadLineAsync(100, cts.Token)); // 没有多读
    }

    [Fact]
    public async Task Relay_ContentLength_CopiesExactBytes()
    {
        using var cts = Timeout();
        var payload = new string('z', 40_000);
        var r = ReaderOf("POST / HTTP/1.1\r\nContent-Length: " + payload.Length + "\r\n\r\n" + payload + "AFTER\r\n", oneByte: false);
        var head = (await r.ReadHeadAsync(cts.Token))!;
        var output = new MemoryStream();
        Assert.True(await HttpBody.RelayAsync(r, output, head, "POST", cts.Token));
        Assert.Equal(payload, Encoding.Latin1.GetString(output.ToArray()));
        Assert.Equal("AFTER", await r.ReadLineAsync(100, cts.Token));
    }

    [Fact]
    public async Task Relay_CloseDelimitedResponse_ReturnsFalse_NoBodyResponsesDoNotRead()
    {
        using var cts = Timeout();
        var r = ReaderOf("HTTP/1.0 200 OK\r\n\r\nabc");
        var head = (await r.ReadHeadAsync(cts.Token))!;
        var output = new MemoryStream();
        Assert.False(await HttpBody.RelayAsync(r, output, head, "GET", cts.Token));
        Assert.Equal("abc", Encoding.ASCII.GetString(output.ToArray()));

        var r2 = ReaderOf("HTTP/1.1 304 Not Modified\r\nContent-Length: 10\r\n\r\n");
        var h2 = (await r2.ReadHeadAsync(cts.Token))!;
        var o2 = new MemoryStream();
        Assert.True(await HttpBody.RelayAsync(r2, o2, h2, "GET", cts.Token));
        Assert.Equal(0, o2.Length);

        // 请求没有长度信息 = 没有报文体
        var r3 = ReaderOf("GET / HTTP/1.1\r\nHost: h\r\n\r\n");
        var h3 = (await r3.ReadHeadAsync(cts.Token))!;
        Assert.True(await HttpBody.RelayAsync(r3, o2, h3, "GET", cts.Token));
    }

    [Fact]
    public async Task Relay_TruncatedBody_ThrowsEndOfStream()
    {
        using var cts = Timeout();
        var r = ReaderOf("POST / HTTP/1.1\r\nContent-Length: 10\r\n\r\nabc");
        var head = (await r.ReadHeadAsync(cts.Token))!;
        await Assert.ThrowsAsync<EndOfStreamException>(() => HttpBody.RelayAsync(r, Stream.Null, head, "POST", cts.Token));
    }

    // ------------------------------------------------------------------ SseWriter / SseParser / HttpResponses / AccessDecision / JsonRpc

    [Fact]
    public async Task SseWriter_ProducesChunkedStream_ParsedBySseParser()
    {
        using var cts = Timeout();
        var ms = new MemoryStream();
        var sse = await SseWriter.StartAsync(ms, [new("Mcp-Session-Id", "abc")], cts.Token);
        await sse.WriteMessageAsync("{\"a\":1}", cts.Token);
        await sse.WriteCommentAsync("ping", cts.Token);
        await sse.WriteMessageAsync("line1\nline2", cts.Token);
        await sse.EndAsync(cts.Token);
        await sse.EndAsync(cts.Token); // 重复结束无副作用
        await sse.WriteMessageAsync("ignored-after-end", cts.Token);

        var reader = new HttpReader(new MemoryStream(ms.ToArray()));
        var head = (await reader.ReadHeadAsync(cts.Token))!;
        Assert.Equal(200, head.Status);
        Assert.Equal("text/event-stream", head.Get("Content-Type"));
        Assert.Equal("abc", head.Get("Mcp-Session-Id"));
        Assert.True(head.IsChunked);
        var text = Encoding.UTF8.GetString(await HttpBody.ReadAllAsync(reader, head, 10_000, cts.Token));

        var events = new List<SseParser.SseEvent>();
        await foreach (var ev in SseParser.ReadAsync(new StringReader(text), cts.Token)) events.Add(ev);
        Assert.Equal(2, events.Count);
        Assert.Equal(("message", "{\"a\":1}"), (events[0].Event, events[0].Data));
        Assert.Equal("line1\nline2", events[1].Data);
    }

    [Fact]
    public async Task SseParser_HandlesNamedEventsIdsMultiDataAndIgnoresEmptyEvents()
    {
        using var cts = Timeout();
        const string text = ": comment\r\nevent: custom\r\nid: 7\r\ndata: a\r\ndata: b\r\n\r\nevent: nodata\r\n\r\ndata:nospace\r\n\r\n";
        var events = new List<SseParser.SseEvent>();
        await foreach (var ev in SseParser.ReadAsync(new StringReader(text), cts.Token)) events.Add(ev);
        Assert.Equal(2, events.Count);
        Assert.Equal(new SseParser.SseEvent("custom", "a\nb", "7"), events[0]);
        Assert.Equal(new SseParser.SseEvent("message", "nospace", "7"), events[1]); // id 在事件之间保留
    }

    [Fact]
    public async Task HttpResponses_WriteErrorAndClose()
    {
        using var cts = Timeout();
        var ms = new MemoryStream();
        await HttpResponses.WriteErrorAsync(ms, 403, "不行", cts.Token, close: true);
        var reader = new HttpReader(new MemoryStream(ms.ToArray()));
        var head = (await reader.ReadHeadAsync(cts.Token))!;
        Assert.Equal(403, head.Status);
        Assert.Equal("Forbidden", head.Reason);
        Assert.False(head.KeepAlive);
        Assert.StartsWith("application/json", head.Get("Content-Type"));
        var body = await HttpBody.ReadAllAsync(reader, head, 1000, cts.Token);
        Assert.Equal("不行", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
        Assert.Equal(body.Length, head.ContentLength);
    }

    [Fact]
    public void AccessDecision_AllowDeny()
    {
        Assert.True(AccessDecision.Allow.Allowed);
        var d = AccessDecision.Deny("nope");
        Assert.False(d.Allowed);
        Assert.Equal(403, d.Status);
        Assert.Equal("nope", d.Message);
        Assert.Equal(429, AccessDecision.Deny("slow", 429).Status);
    }

    [Fact]
    public void JsonRpc_Classification_AndBatchParsing()
    {
        var req = JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}");
        var note = JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        var resp = JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"result\":{}}");
        Assert.True(JsonRpc.IsRequest(req));
        Assert.True(JsonRpc.IsNotification(note));
        Assert.True(JsonRpc.IsResponse(resp));
        Assert.False(JsonRpc.IsResponse(req));
        Assert.NotEqual(JsonRpc.IdKey(JsonNode.Parse("{\"id\":1}")), JsonRpc.IdKey(JsonNode.Parse("{\"id\":\"1\"}"))); // 数字与字符串区分

        Assert.Null(JsonRpc.ParseBatch("not json"u8, out _));
        Assert.Null(JsonRpc.ParseBatch("[]"u8, out _));
        Assert.Null(JsonRpc.ParseBatch("[1,2]"u8, out _));
        var one = JsonRpc.ParseBatch("{\"id\":1}"u8, out bool isBatch);
        Assert.Single(one!);
        Assert.False(isBatch);
        var many = JsonRpc.ParseBatch("[{\"id\":1},{\"id\":2}]"u8, out isBatch);
        Assert.Equal(2, many!.Count);
        Assert.True(isBatch);
    }

    // ------------------------------------------------------------------ TcpListenerSet

    [Fact]
    public async Task TcpListenerSet_Port0_AssignsPort_HandlesConnection_StopsWhenAddressesCleared()
    {
        using var cts = Timeout();
        int handled = 0;
        await using var set = new TcpListenerSet(0, async (client, ct) =>
        {
            Interlocked.Increment(ref handled);
            var buf = new byte[4];
            int n = await client.GetStream().ReadAsync(buf, ct);
            await client.GetStream().WriteAsync(buf.AsMemory(0, n), ct);
        });
        Assert.Equal(0, set.Port);
        set.SetAddresses([IPAddress.Loopback]);
        Assert.True(set.Port > 0);
        Assert.Null(set.LastError);
        Assert.Equal([IPAddress.Loopback], set.Addresses);

        using (var c = new TcpClient())
        {
            await c.ConnectAsync(IPAddress.Loopback, set.Port, cts.Token);
            await c.GetStream().WriteAsync("ping"u8.ToArray(), cts.Token);
            var buf = new byte[4];
            await c.GetStream().ReadExactlyAsync(buf, cts.Token);
            Assert.Equal("ping", Encoding.ASCII.GetString(buf));
        }
        await WaitUntilAsync(() => set.ConnectionCount == 0);
        Assert.Equal(1, handled);

        int port = set.Port;
        set.SetAddresses([]);
        Assert.Empty(set.Addresses);
        using var c2 = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(async () => await c2.ConnectAsync(IPAddress.Loopback, port, cts.Token));
    }

    [Fact]
    public async Task TcpListenerSet_DisposeTwice_DoesNotThrow()
    {
        var set = new TcpListenerSet(0, (_, _) => Task.CompletedTask);
        set.SetAddresses([IPAddress.Loopback]);
        await set.DisposeAsync();
        await set.DisposeAsync();
    }

    [Fact]
    public async Task TcpListenerSet_PortInUse_ReportsError()
    {
        await using var first = new TcpListenerSet(0, (_, _) => Task.CompletedTask);
        first.SetAddresses([IPAddress.Loopback]);
        await using var second = new TcpListenerSet(first.Port, (_, _) => Task.CompletedTask);
        second.SetAddresses([IPAddress.Loopback]);
        Assert.NotNull(second.LastError);
        Assert.Empty(second.Addresses);
    }

    // ------------------------------------------------------------------ 2. HttpProxy

    [Fact]
    public async Task Proxy_RewritesHostOriginAndAbsoluteTarget_AndForwardsBody()
    {
        using var cts = Timeout();
        await using var up = new FakeUpstream();
        await using var h = new ProxyHarness(() => ("127.0.0.1", up.Port));
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);

        await client.SendAsync(
            "POST http://other.example:9999/json?x=1 HTTP/1.1\r\nHost: other.example:9999\r\nOrigin: http://other.example:9999\r\nProxy-Connection: keep-alive\r\n" +
            "Content-Type: text/plain\r\nContent-Length: 4\r\n\r\nping", cts.Token);
        var (head, body) = await client.ReadResponseAsync(cts.Token, "POST");

        Assert.Equal(200, head.Status);
        var seen = Assert.Single(up.Requests);
        string authority = "127.0.0.1:" + up.Port;
        Assert.Equal("/json?x=1", seen.Target);
        Assert.Equal(authority, seen.Get("Host"));
        Assert.Equal("http://" + authority, seen.Get("Origin"));
        Assert.Null(seen.Get("Proxy-Connection"));
        Assert.Equal("ping", Assert.Single(up.Bodies));

        var reply = JsonDocument.Parse(body).RootElement;
        Assert.Equal("/json?x=1", reply.GetProperty("path").GetString());
        Assert.Equal(authority, reply.GetProperty("host").GetString());
        Assert.Equal(1, h.Proxy.Requests);
    }

    [Theory]
    [InlineData("POST", 502, 2)]
    [InlineData("GET", 200, 3)]
    public async Task Proxy_ResponseLost_RetriesOnlyReads(string method, int status, int total)
    {
        using var cts = Timeout();
        await using var up = new FakeUpstream();
        await using var h = new ProxyHarness(() => ("127.0.0.1", up.Port));
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);
        await client.SendAsync("GET /json HTTP/1.1\r\nHost: x\r\n\r\n", cts.Token);
        Assert.Equal(200, (await client.ReadResponseAsync(cts.Token)).Head.Status);
        await client.SendAsync($"{method} /drop-once HTTP/1.1\r\nHost: x\r\nContent-Length: 1\r\n\r\n1", cts.Token);
        Assert.Equal(status, (await client.ReadResponseAsync(cts.Token, method)).Head.Status);
        Assert.Equal(total, up.Requests.Count);
    }

    [Fact]
    public async Task Proxy_KeepAlive_TwoSequentialRequestsOnOneConnection()
    {
        using var cts = Timeout();
        await using var up = new FakeUpstream();
        await using var h = new ProxyHarness(() => ("127.0.0.1", up.Port));
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);

        foreach (var path in new[] { "/json/one", "/json/two", "/json/three" })
        {
            await client.SendAsync($"GET {path} HTTP/1.1\r\nHost: whatever\r\n\r\n", cts.Token);
            var (head, body) = await client.ReadResponseAsync(cts.Token);
            Assert.Equal(200, head.Status);
            Assert.Equal(path, JsonDocument.Parse(body).RootElement.GetProperty("path").GetString());
        }
        Assert.Equal(3, up.Requests.Count);
        Assert.Equal(1, up.Connections); // 上游连接复用
    }

    [Fact]
    public async Task Proxy_StreamsSseWithoutBuffering()
    {
        using var cts = Timeout();
        await using var up = new FakeUpstream();
        await using var h = new ProxyHarness(() => ("127.0.0.1", up.Port));
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);

        await client.SendAsync("GET /sse HTTP/1.1\r\nHost: x\r\nAccept: text/event-stream\r\n\r\n", cts.Token);
        var head = (await client.Reader.ReadHeadAsync(cts.Token))!;
        Assert.Equal(200, head.Status);
        Assert.True(head.IsChunked);
        Assert.Equal("text/event-stream", head.Get("Content-Type"));

        // 上游还没有放行第二个事件，第一个事件必须已经到达客户端
        var first = await client.ReadChunkAsync(cts.Token);
        Assert.Contains("\"n\":1", first);
        Assert.False(up.ReleaseSecondEvent.Task.IsCompleted);

        up.ReleaseSecondEvent.SetResult();
        var second = await client.ReadChunkAsync(cts.Token);
        Assert.Contains("\"n\":2", second);
        Assert.Null(await client.ReadChunkAsync(cts.Token)); // 结束块

        // 流结束后同一连接仍可继续使用
        await client.SendAsync("GET /json HTTP/1.1\r\nHost: x\r\n\r\n", cts.Token);
        Assert.Equal(200, (await client.ReadResponseAsync(cts.Token)).Head.Status);
    }

    [Fact]
    public async Task Proxy_Denied_Returns403Json_AndConnectionStaysUsable()
    {
        using var cts = Timeout();
        await using var up = new FakeUpstream();
        await using var h = new ProxyHarness(() => ("127.0.0.1", up.Port),
            (_, head, _) => Task.FromResult(head.Path == "/blocked" ? AccessDecision.Deny("不允许访问") : AccessDecision.Allow));
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);

        await client.SendAsync("POST /blocked HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\n\r\nabc", cts.Token);
        var (head, body) = await client.ReadResponseAsync(cts.Token, "POST");
        Assert.Equal(403, head.Status);
        Assert.Equal("不允许访问", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
        Assert.Empty(up.Requests); // 被拒绝的请求没有到达上游

        await client.SendAsync("GET /json/ok HTTP/1.1\r\nHost: x\r\n\r\n", cts.Token);
        var (head2, body2) = await client.ReadResponseAsync(cts.Token);
        Assert.Equal(200, head2.Status);
        Assert.Equal("/json/ok", JsonDocument.Parse(body2).RootElement.GetProperty("path").GetString());
        Assert.Single(up.Requests);
    }

    [Fact]
    public async Task Proxy_CustomDenyStatus_AndConnectionClose()
    {
        using var cts = Timeout();
        await using var h = new ProxyHarness(() => ("127.0.0.1", 1), (_, _, _) => Task.FromResult(AccessDecision.Deny("slow down", 429)));
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);
        await client.SendAsync("GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n", cts.Token);
        var (head, _) = await client.ReadResponseAsync(cts.Token);
        Assert.Equal(429, head.Status);
        Assert.False(head.KeepAlive);
        Assert.Null(await client.Reader.ReadHeadAsync(cts.Token)); // 服务端随后关闭连接
    }

    [Fact]
    public async Task Proxy_TargetNull_Returns503_ForEveryRequest()
    {
        using var cts = Timeout();
        await using var h = new ProxyHarness(() => null);
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);
        for (int i = 0; i < 2; i++)
        {
            await client.SendAsync("POST /x HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\n\r\nhi", cts.Token);
            var (head, body) = await client.ReadResponseAsync(cts.Token, "POST");
            Assert.Equal(503, head.Status);
            Assert.True(JsonDocument.Parse(body).RootElement.TryGetProperty("error", out _));
        }
    }

    [Fact]
    public async Task Proxy_UpstreamUnreachable_Returns502()
    {
        using var cts = Timeout();
        int dead = FreePort();
        await using var h = new ProxyHarness(() => ("127.0.0.1", dead));
        using var client = await RawClient.ConnectAsync(h.Port, cts.Token);
        await client.SendAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n", cts.Token);
        var (head, body) = await client.ReadResponseAsync(cts.Token);
        Assert.Equal(502, head.Status);
        Assert.Contains("error", Encoding.UTF8.GetString(body));
        Assert.NotNull(h.Proxy.LastError);
    }

    [Fact]
    public async Task Proxy_UpstreamClosesIdleConnection_ReconnectsTransparently()
    {
        using var cts = Timeout();
        int acceptCount = 0;
        var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int upstreamPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await upstream.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                int idx = Interlocked.Increment(ref acceptCount);
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        var stream = c.GetStream();
                        var reader = new HttpReader(stream);
                        var req = await reader.ReadHeadAsync(cts.Token);
                        if (req is null) return;
                        _ = await HttpBody.ReadAllAsync(reader, req, 1024 * 1024, cts.Token);
                        var body = Encoding.UTF8.GetBytes($"ok-{idx}");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n"), cts.Token);
                        await stream.WriteAsync(body, cts.Token);
                        await stream.FlushAsync(cts.Token);
                    }
                });
            }
        });

        try
        {
            await using var h = new ProxyHarness(() => ("127.0.0.1", upstreamPort));
            using var client = await RawClient.ConnectAsync(h.Port, cts.Token);

            await client.SendAsync("POST /mcp HTTP/1.1\r\nHost: x\r\nContent-Length: 4\r\n\r\nreq1", cts.Token);
            var (h1, b1) = await client.ReadResponseAsync(cts.Token, "POST");
            Assert.Equal(200, h1.Status);
            Assert.Equal("ok-1", Encoding.UTF8.GetString(b1));

            await Task.Delay(50, cts.Token);

            await client.SendAsync("POST /mcp HTTP/1.1\r\nHost: x\r\nContent-Length: 4\r\n\r\nreq2", cts.Token);
            var (h2, b2) = await client.ReadResponseAsync(cts.Token, "POST");
            Assert.Equal(200, h2.Status);
            Assert.Equal("ok-2", Encoding.UTF8.GetString(b2));
            Assert.Equal(2, acceptCount);
        }
        finally
        {
            upstream.Stop();
            await serverTask;
        }
    }

    [Fact]
    public void Proxy_FormatAuthority_BracketsIpv6()
    {
        Assert.Equal("127.0.0.1:80", HttpProxy.FormatAuthority("127.0.0.1", 80));
        Assert.Equal("[::1]:80", HttpProxy.FormatAuthority("::1", 80));
        Assert.Equal("host.name:1", HttpProxy.FormatAuthority("host.name", 1));
    }

    // ------------------------------------------------------------------ 3. StreamableHttpServer + CliBackend

    [Fact]
    public async Task Cli_ProbeHttp_ListsRunAndHelpTools()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        var probe = await McpClient.ProbeHttpAsync(h.Url, null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal(["run", "help"], probe.Tools.Select(t => t.Name));
        Assert.StartsWith("easytier-cli-shell", probe.ServerName);
        Assert.Equal(JsonRpc.ProtocolVersion, probe.ProtocolVersion);
        await WaitUntilAsync(() => h.Server.SessionCount == 0); // 探测结束后会话被 DELETE
    }

    [Fact]
    public async Task Cli_RunToolOverStreamableHttp_ReturnsOutputAndExitCode()
    {
        using var cts = Timeout();
        var records = new List<CliCallRecord>();
        await using var h = CliHarness(r => { lock (records) records.Add(r); });
        await using var t = new StreamableHttpClientTransport(h.Url, null);

        var init = await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), cts.Token);
        Assert.NotNull(t.SessionId);
        Assert.Equal(32, t.SessionId.Length);
        Assert.Equal(1, h.Server.SessionCount);
        Assert.Equal(JsonRpc.ProtocolVersion, init["protocolVersion"]!.GetValue<string>());
        await t.NotifyAsync("notifications/initialized", null, cts.Token);

        var first = await t.RequestAsync("tools/call", ToolCall("run", new JsonObject { ["args"] = ToJsonArray(EchoArgs("hello")) }), cts.Token);
        Assert.True(first["structuredContent"]?["confirmation_required"]?.GetValue<bool>() == true);
        var token = first["structuredContent"]!["confirm_token"]!.GetValue<string>();
        var result = await t.RequestAsync("tools/call", ToolCall("run", new JsonObject { ["args"] = ToJsonArray(EchoArgs("hello")), ["confirm_token"] = token }), cts.Token);
        var text = CallText(result);
        Assert.Contains("hello", text);
        Assert.Contains("exit_code: 0", text);
        Assert.False(result["isError"]!.GetValue<bool>());
        Assert.Equal(0, result["structuredContent"]!["exit_code"]!.GetValue<int>());

        var record = Assert.Single(records);
        Assert.Equal("shell", record.Cli);
        Assert.Equal(0, record.ExitCode);
        Assert.Equal("127.0.0.1", record.RemoteIp);
        var caller = Assert.Single(h.Server.Callers);
        Assert.Equal("127.0.0.1", caller.RemoteIp);
    }

    [Fact]
    public async Task Cli_RunTool_NonZeroExit_IsError_StringArgsFallback_UnknownToolRejected()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        await using var t = new StreamableHttpClientTransport(h.Url, null);
        await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), cts.Token);
        await t.NotifyAsync("notifications/initialized", null, cts.Token);

        var firstFailed = await t.RequestAsync("tools/call", ToolCall("run", new JsonObject { ["args"] = ToJsonArray(ExitArgs(3)) }), cts.Token);
        var failToken = firstFailed["structuredContent"]!["confirm_token"]!.GetValue<string>();
        var failed = await t.RequestAsync("tools/call", ToolCall("run", new JsonObject { ["args"] = ToJsonArray(ExitArgs(3)), ["confirm_token"] = failToken }), cts.Token);
        Assert.True(failed["isError"]!.GetValue<bool>());
        Assert.Contains("exit_code: 3", CallText(failed));

        // 模型有时把参数写成一个字符串（短时间内同类操作免重复确认）
        string joined = string.Join(' ', EchoArgs("viastring"));
        var viaString = await t.RequestAsync("tools/call", ToolCall("run", new JsonObject { ["args"] = joined }), cts.Token);
        Assert.Contains("viastring", CallText(viaString));

        var ex = await Assert.ThrowsAsync<McpRpcException>(() => t.RequestAsync("tools/call", ToolCall("nope", new JsonObject()), cts.Token));
        Assert.Equal(JsonRpc.InvalidParams, ex.Code);

        var ping = await t.RequestAsync("ping", null, cts.Token);
        Assert.Empty(ping);
        var ex2 = await Assert.ThrowsAsync<McpRpcException>(() => t.RequestAsync("no/such/method", null, cts.Token));
        Assert.Equal(JsonRpc.MethodNotFound, ex2.Code);
    }

    [Fact]
    public async Task Server_PostWithoutSession_Returns400_UnknownSession404_Delete()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        var http = McpClient.Http;

        // 没有 session id 也不是 initialize
        using (var resp = await http.SendAsync(Post(h.Url, JsonRpc.Request(1, "tools/list").ToJsonString(), "application/json, text/event-stream"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Equal(0, h.Server.SessionCount);
        }
        // 通知也一样
        using (var resp = await http.SendAsync(Post(h.Url, JsonRpc.Notification("notifications/initialized").ToJsonString(), "application/json"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
        // 未知会话
        using (var resp = await http.SendAsync(Post(h.Url, JsonRpc.Request(1, "tools/list").ToJsonString(), "application/json", "deadbeef"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
            var err = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token))!;
            Assert.Equal(-32001, err["error"]!["code"]!.GetValue<int>());
        }
        // 无效 JSON
        using (var resp = await http.SendAsync(Post(h.Url, "{not json", "application/json"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Equal(-32700, JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token))!["error"]!["code"]!.GetValue<int>());
        }
        // 错误路径
        using (var resp = await http.GetAsync($"http://127.0.0.1:{h.Port}/other", cts.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        // DELETE 未知会话
        using (var req = new HttpRequestMessage(HttpMethod.Delete, h.Url))
        {
            req.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, "deadbeef");
            using var resp = await http.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        // GET 不带 SSE Accept
        using (var resp = await http.GetAsync(h.Url, cts.Token))
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, resp.StatusCode);
        }
    }

    [Fact]
    public async Task Server_JsonResponseMode_And_DeleteEndsSession()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        var http = McpClient.Http;

        string sid;
        using (var resp = await http.SendAsync(Post(h.Url, InitializeJson(), "application/json"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
            sid = Assert.Single(resp.Headers.GetValues(StreamableHttpServer.SessionHeader));
            var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token))!;
            Assert.Equal(1, body["id"]!.GetValue<int>());
            Assert.NotNull(body["result"]!["capabilities"]!["tools"]);
        }
        Assert.Equal(1, h.Server.SessionCount);

        using (var resp = await http.SendAsync(Post(h.Url, JsonRpc.Notification("notifications/initialized").ToJsonString(), "application/json", sid), cts.Token))
        {
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            Assert.False(resp.Headers.Contains(StreamableHttpServer.SessionHeader)); // 只在创建时返回
        }

        using (var resp = await http.SendAsync(Post(h.Url, JsonRpc.Request(2, "tools/list").ToJsonString(), "application/json", sid), cts.Token))
        {
            Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
            var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token))!;
            Assert.Equal(["run", "help"], body["result"]!["tools"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        }

        // 批量请求（JSON 模式）：返回数组
        var batch = new JsonArray(JsonRpc.Request(10, "ping"), JsonRpc.Request(11, "tools/list")).ToJsonString();
        using (var resp = await http.SendAsync(Post(h.Url, batch, "application/json", sid), cts.Token))
        {
            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token))!.AsArray();
            Assert.Equal([10, 11], arr.Select(x => x!["id"]!.GetValue<int>()).OrderBy(x => x));
        }

        using (var req = new HttpRequestMessage(HttpMethod.Delete, h.Url))
        {
            req.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, sid);
            using var resp = await http.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal(0, h.Server.SessionCount);

        using (var resp = await http.SendAsync(Post(h.Url, JsonRpc.Request(3, "tools/list").ToJsonString(), "application/json", sid), cts.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
    }

    [Fact]
    public async Task Server_SsePostResponse_IsEventStreamWithSessionHeader()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        using var resp = await McpClient.Http.SendAsync(Post(h.Url, InitializeJson(), "application/json, text/event-stream"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
        Assert.True(resp.Headers.Contains(StreamableHttpServer.SessionHeader));
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));
        var events = new List<SseParser.SseEvent>();
        await foreach (var ev in SseParser.ReadAsync(reader, cts.Token)) events.Add(ev);
        var ev0 = Assert.Single(events);
        Assert.Equal(1, JsonNode.Parse(ev0.Data)!["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task Server_DefaultUnlimitedSessions_And_EvictsAfter6HoursIncludingIdleSse()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        Assert.Equal(0, h.Server.MaxSessions);
        Assert.Equal(TimeSpan.FromHours(6), h.Server.IdleTimeout);

        // 超过旧的 8 / 16 上限：24 个并发会话全部成功
        var sids = new List<string>();
        for (int i = 0; i < 24; i++)
        {
            using var resp = await McpClient.Http.SendAsync(Post(h.Url, InitializeJson(i + 1), "application/json"), cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            sids.Add(Assert.Single(resp.Headers.GetValues(StreamableHttpServer.SessionHeader)));
        }
        Assert.Equal(24, h.Server.SessionCount);

        // 在第 1 个会话上挂起 GET /mcp SSE 流，验证满 6h 后即使仍挂着空转 SSE 流也会被淘汰并关闭流
        using var getReq = new HttpRequestMessage(HttpMethod.Get, h.Url);
        getReq.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        getReq.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, sids[0]);
        using var getResp = await McpClient.Http.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        await using var sseStream = await getResp.Content.ReadAsStreamAsync(cts.Token);
        using var sseReader = new StreamReader(sseStream);

        // 5 小时 59 分时不淘汰
        h.Server.Sweep(DateTime.UtcNow.AddHours(5).AddMinutes(59));
        Assert.Equal(24, h.Server.SessionCount);

        // 满 6 小时后全部淘汰，并正常结束空转的 GET SSE 流
        h.Server.Sweep(DateTime.UtcNow.AddHours(6).AddSeconds(1));
        Assert.Equal(0, h.Server.SessionCount);
        var tail = await sseReader.ReadToEndAsync(cts.Token);
        Assert.NotNull(tail);
    }

    [Fact]
    public async Task Server_ResumesEvictedOrRestartedSession_OnGetSseAndPost()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        const string staleSid = "cc240c735f6986300ccb0222637c954c";

        // 模拟服务端重启或 6h 淘汰后，Antigravity 直接带旧 Mcp-Session-Id 重连独立 GET SSE 流
        using var getReq = new HttpRequestMessage(HttpMethod.Get, h.Url);
        getReq.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        getReq.Headers.TryAddWithoutValidation(StreamableHttpServer.SessionHeader, staleSid);
        using var getResp = await McpClient.Http.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Equal("text/event-stream", getResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, h.Server.SessionCount);

        // 随后带同一个旧 Mcp-Session-Id 发 POST tools/list 也无缝成功
        using var postResp = await McpClient.Http.SendAsync(Post(h.Url, JsonRpc.Request(7, "tools/list").ToJsonString(), "application/json", staleSid), cts.Token);
        Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
        var body = JsonNode.Parse(await postResp.Content.ReadAsStringAsync(cts.Token))!;
        Assert.Equal(["run", "help"], body["result"]!["tools"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Server_MaxSessions_Returns503_AndDisposeClosesSessions()
    {
        using var cts = Timeout();
        await using var h = CliHarness(maxSessions: 1);
        using (var r1 = await McpClient.Http.SendAsync(Post(h.Url, InitializeJson(), "application/json"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        }
        using (var r2 = await McpClient.Http.SendAsync(Post(h.Url, InitializeJson(), "application/json"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, r2.StatusCode);
        }
        Assert.Equal(1, h.Server.SessionCount);
        await h.Server.CloseAllAsync();
        Assert.Equal(0, h.Server.SessionCount);
    }

    [Fact]
    public async Task Server_InitializeWithStaleSessionId_StartsNewSession()
    {
        using var cts = Timeout();
        await using var h = CliHarness(maxSessions: 4);
        var req = Post(h.Url, InitializeJson(), "application/json");
        req.Headers.Add(StreamableHttpServer.SessionHeader, "stale-session-id");
        using var resp = await McpClient.Http.SendAsync(req, cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(resp.Headers.TryGetValues(StreamableHttpServer.SessionHeader, out var values));
        var newSid = Assert.Single(values);
        Assert.NotEqual("stale-session-id", newSid);
        Assert.Equal(1, h.Server.SessionCount);
    }

    [Fact]
    public async Task Server_AuthorizeDenied_Returns403_BeforeAnySession()
    {
        using var cts = Timeout();
        var server = new StreamableHttpServer(new CliBackend(ShellTarget), "/mcp",
            (_, _, _) => Task.FromResult((AccessDecision.Deny("未授权"), new McpCaller("k", "n", "1.1.1.1"))));
        await using var set = new TcpListenerSet(0, server.HandleAsync);
        set.SetAddresses([IPAddress.Loopback]);
        try
        {
            using var resp = await McpClient.Http.SendAsync(Post($"http://127.0.0.1:{set.Port}/mcp", InitializeJson(), "application/json"), cts.Token);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Equal("未授权", JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token))!["error"]!.GetValue<string>());
            Assert.Equal(0, server.SessionCount);
            var probe = await McpClient.ProbeHttpAsync($"http://127.0.0.1:{set.Port}/mcp", null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token);
            Assert.False(probe.Ok);
            Assert.Contains("403", probe.Error);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProbeBackend_CliInProcess_Works()
    {
        using var cts = Timeout();
        var probe = await McpClient.ProbeBackendAsync(new CliBackend(ShellTarget), TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal(2, probe.Tools.Count);
    }

    [Fact]
    public async Task ProbeHttp_NothingListening_ReportsRefused()
    {
        using var cts = Timeout();
        var probe = await McpClient.ProbeHttpAsync($"http://127.0.0.1:{FreePort()}/mcp", null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token);
        Assert.False(probe.Ok);
        Assert.NotNull(probe.Error);
    }

    // ------------------------------------------------------------------ 4. stdio (node)

    private static readonly string? NodePath = ProcessLauncher.Resolve("node");

    /// <summary>最小的 stdio MCP 服务器；第一个参数是写入进程号的文件。tools/call 的 text 为 die 时以退出码 3 退出。</summary>
    private const string NodeScript =
        "const fs=require('fs');fs.writeFileSync(process.argv[1],String(process.pid));" +
        "console.log('starting up, not json');console.log('{broken json');console.error('stderr noise');" +
        "const rl=require('readline').createInterface({input:process.stdin});" +
        "rl.on('line',l=>{let m;try{m=JSON.parse(l)}catch(e){return}" +
        "if(m.id===undefined)return;" +
        "const send=r=>console.log(JSON.stringify(Object.assign({jsonrpc:'2.0',id:m.id},r)));" +
        "if(m.method==='initialize')send({result:{protocolVersion:'2025-06-18',capabilities:{tools:{}},serverInfo:{name:'fake-stdio',version:'0.1.0'}}});" +
        "else if(m.method==='tools/list')send({result:{tools:[{name:'echo',description:'echo text',inputSchema:{type:'object'}}]}});" +
        "else if(m.method==='tools/call'){const t=String(m.params.arguments.text);" +
        "if(t==='die'){console.error('boom');process.exit(3)}" +
        "send({result:{content:[{type:'text',text:t}]}})}" +
        "else send({error:{code:-32601,message:'not found'}})});" +
        "rl.on('close',()=>process.exit(0));";

    private sealed class NodeFixture : IDisposable
    {
        private readonly string _pidFile = Path.Combine(Path.GetTempPath(), "mcpshare-node-" + Guid.NewGuid().ToString("N") + ".pid");

        public McpDefinition Definition => McpDefinition.ForCommand("node", ["-e", NodeScript, _pidFile]);

        public async Task<int> ReadPidAsync()
        {
            int pid = 0;
            await WaitUntilAsync(() =>
            {
                try { return int.TryParse(File.ReadAllText(_pidFile), out pid) && pid > 0; }
                catch (IOException) { return false; }
            });
            return pid;
        }

        public void Dispose()
        {
            try { File.Delete(_pidFile); } catch { }
        }
    }

    private static bool ProcessGone(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [Fact]
    public async Task Stdio_ProbeStdioDirectly_IgnoresNonJsonOutput_AndKillsChild()
    {
        if (NodePath is null) return; // 没有 node：测试环境不支持，直接通过
        using var cts = Timeout();
        using var fx = new NodeFixture();
        var probe = await McpClient.ProbeStdioAsync(fx.Definition, TimeSpan.FromSeconds(12), cts.Token);
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal("fake-stdio", probe.ServerName);
        Assert.Equal("0.1.0", probe.ServerVersion);
        var tool = Assert.Single(probe.Tools);
        Assert.Equal("echo", tool.Name);
        Assert.Equal("echo text", tool.Description);

        int pid = await fx.ReadPidAsync();
        await WaitUntilAsync(() => ProcessGone(pid));
    }

    [Fact]
    public async Task Stdio_ProbeStdio_CommandNotFound_Fails()
    {
        using var cts = Timeout();
        var probe = await McpClient.ProbeStdioAsync(McpDefinition.ForCommand("definitely-not-a-command-xyz-123"), TimeSpan.FromSeconds(10), cts.Token);
        Assert.False(probe.Ok);
        Assert.Contains("definitely-not-a-command-xyz-123", probe.Error);
    }

    [Fact]
    public async Task Stdio_ThroughStreamableHttp_ProbeCallAndDeleteKillsProcess()
    {
        if (NodePath is null) return;
        using var cts = Timeout();
        using var fx = new NodeFixture();
        await using var h = new McpHarness(new StdioBackend(() => fx.Definition));

        var probe = await McpClient.ProbeHttpAsync(h.Url, null, McpTransport.Http, TimeSpan.FromSeconds(12), cts.Token);
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal("fake-stdio", probe.ServerName);
        Assert.Equal(["echo"], probe.Tools.Select(t => t.Name));
        int probePid = await fx.ReadPidAsync();
        await WaitUntilAsync(() => h.Server.SessionCount == 0);
        await WaitUntilAsync(() => ProcessGone(probePid));

        // 第二个会话：调用工具，DELETE 后进程应结束
        File.Delete(fx.Definition.Args[2]);
        await using var t = new StreamableHttpClientTransport(h.Url, null);
        await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), cts.Token);
        await t.NotifyAsync("notifications/initialized", null, cts.Token);
        int pid = await fx.ReadPidAsync();
        Assert.False(ProcessGone(pid));

        var result = await t.RequestAsync("tools/call", ToolCall("echo", new JsonObject { ["text"] = "héllo 你好" }), cts.Token);
        Assert.Equal("héllo 你好", CallText(result));

        await t.DisposeAsync(); // DELETE
        await WaitUntilAsync(() => h.Server.SessionCount == 0);
        await WaitUntilAsync(() => ProcessGone(pid));
    }

    [Fact]
    public async Task Stdio_ServerDispose_KillsOpenSessionProcess()
    {
        if (NodePath is null) return;
        using var cts = Timeout();
        using var fx = new NodeFixture();
        var h = new McpHarness(new StdioBackend(() => fx.Definition));
        var t = new StreamableHttpClientTransport(h.Url, null);
            await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), cts.Token);
            int pid = await fx.ReadPidAsync();
            Assert.False(ProcessGone(pid));
            await h.DisposeAsync();
            await WaitUntilAsync(() => ProcessGone(pid));
    }

    [Fact]
    public async Task Stdio_ProcessExitsDuringCall_ClientGetsErrorWithExitCode()
    {
        if (NodePath is null) return;
        using var cts = Timeout();
        using var fx = new NodeFixture();
        await using var h = new McpHarness(new StdioBackend(() => fx.Definition));
        await using var t = new StreamableHttpClientTransport(h.Url, null);
        await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), cts.Token);
        await t.NotifyAsync("notifications/initialized", null, cts.Token);

        var ex = await Assert.ThrowsAsync<McpRpcException>(() => t.RequestAsync("tools/call", ToolCall("echo", new JsonObject { ["text"] = "die" }), cts.Token));
        Assert.Contains("退出码 3", ex.Message);
        await WaitUntilAsync(() => h.Server.SessionCount == 0);
        Assert.Contains("退出码 3", h.Server.LastError);
    }

    // ------------------------------------------------------------------ 5. StdioBridge

    [Fact]
    public async Task StdioBridge_ForwardsLines_OneResponsePerRequest()
    {
        using var cts = Timeout();
        await using var h = CliHarness();
        var lines = new[]
        {
            JsonRpc.Request(1, "initialize", McpClient.ClientInitializeParams()).ToJsonString(),
            JsonRpc.Notification("notifications/initialized").ToJsonString(),
            "this line is not json and is skipped",
            JsonRpc.Request(2, "tools/list").ToJsonString(),
            JsonRpc.Request(3, "tools/call", ToolCall("run", new JsonObject { ["args"] = ToJsonArray(EchoArgs("bridge-ok")) })).ToJsonString()
        };
        var output = new StringWriter();
        var log = new StringWriter();

        int exit = await StdioBridge.RunAsync(h.Url, new StringReader(string.Join('\n', lines) + "\n"), output, log, cts.Token);

        Assert.Equal(0, exit);
        var responses = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal(3, responses.Count);
        Assert.Equal([1, 2, 3], responses.Select(r => r["id"]!.GetValue<int>()).OrderBy(x => x));
        Assert.Equal(JsonRpc.ProtocolVersion, responses.Single(r => r["id"]!.GetValue<int>() == 1)["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(["run", "help"], responses.Single(r => r["id"]!.GetValue<int>() == 2)["result"]!["tools"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        var call = (JsonObject)responses.Single(r => r["id"]!.GetValue<int>() == 3)["result"]!;
        Assert.True(call["structuredContent"]?["confirmation_required"]?.GetValue<bool>() == true);
        Assert.Contains("confirm_token", CallText(call));
        await WaitUntilAsync(() => h.Server.SessionCount == 0); // 桥结束时 DELETE 会话
    }

    [Fact]
    public async Task StdioBridge_ServerUnreachable_AnswersRequestWithError()
    {
        using var cts = Timeout();
        var output = new StringWriter();
        var input = new StringReader(JsonRpc.Request(7, "initialize", McpClient.ClientInitializeParams()).ToJsonString() + "\n");
        int exit = await StdioBridge.RunAsync($"http://127.0.0.1:{FreePort()}/mcp", input, output, new StringWriter(), cts.Token);
        Assert.Equal(0, exit);
        var line = Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var msg = JsonNode.Parse(line)!;
        Assert.Equal(7, msg["id"]!.GetValue<int>());
        Assert.Equal(JsonRpc.ServerError, msg["error"]!["code"]!.GetValue<int>());
        Assert.Contains("连接 MCP 服务失败", msg["error"]!["message"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ 6. Gateway

    private sealed class FakeHost : IGatewayHost
    {
        public volatile bool Allow = true;
        public readonly List<(string? Id, string Name)> CatalogClaims = [];
        public readonly List<CliCallRecord> Calls = [];
        public volatile string? LastKey;
        public volatile string? LastAuthorizeKey;

        public Task<AccessDecision> AuthorizeAsync(LocalService service, IPEndPoint remote, string? key, CancellationToken ct)
        {
            LastAuthorizeKey = key;
            return Task.FromResult(Allow ? AccessDecision.Allow : AccessDecision.Deny("host denied"));
        }

        public McpCaller DescribeCaller(IPEndPoint remote) => new("ip:" + remote.Address, "gw-tester", remote.Address.ToString());

        public CatalogDocument BuildCatalog(IPEndPoint remote, string? claimedId, string claimedName, string? key)
        {
            LastKey = key;
            lock (CatalogClaims) CatalogClaims.Add((claimedId, claimedName));
            return new CatalogDocument
            {
                Id = new string('a', 32),
                Name = "fake-device",
                Os = "testos",
                State = CatalogShareState.Shared,
                Services = [new CatalogService { Id = "s1", Name = "服务一", Kind = "cli", Port = 1234, Running = true, ToolCount = 2, Tools = [new CatalogTool { Name = "run", Description = "d" }] }],
                Clis = [new CatalogCli { Name = "git", DisplayName = "Git", Version = "2.0", Published = true }]
            };
        }

        public Task<CatalogReply> PairAsync(IPEndPoint remote, string? claimedId, string claimedName, CatalogPairBody body, CancellationToken ct) =>
            Task.FromResult(new CatalogReply { Ok = !body.Auto, Message = $"pair:{body.Key.Length}:{body.Auto}" });

        public CatalogReply Unpair(IPEndPoint remote, string? claimedId, string? key) => new() { Ok = key is not null, Message = "unpair:" + key };

        public CliTarget CliTargetFor(LocalService service) => ShellTarget();

        public void OnCliCall(CliCallRecord record)
        {
            lock (Calls) Calls.Add(record);
        }
    }

    private static LocalService CliService(string id, int port) => new()
    {
        Id = id,
        Name = id,
        Kind = ServiceKind.Cli,
        CliPath = ShellPath(),
        Port = port
    };

    private static StringContent JsonBody(object body) => new(JsonSerializer.Serialize(body, Snake), Encoding.UTF8, "application/json");

    [Fact]
    public async Task Gateway_Catalog_GetRequestManage_AndErrors()
    {
        using var cts = Timeout();
        var host = new FakeHost();
        await using var gw = new Gateway(host, catalogPort: 0);
        gw.SetAddresses([IPAddress.Loopback]);
        Assert.True(gw.CatalogPort > 0, gw.CatalogError);
        string baseUrl = $"http://127.0.0.1:{gw.CatalogPort}";
        var http = McpClient.Http;

        string deviceId = Guid.NewGuid().ToString("N");
        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1/catalog"))
        {
            req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceIdHeader, deviceId);
            req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceNameHeader, Uri.EscapeDataString("我的设备"));
            using var resp = await http.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var doc = JsonSerializer.Deserialize<CatalogDocument>(await resp.Content.ReadAsStringAsync(cts.Token), Snake)!;
            Assert.Equal("fake-device", doc.Name);
            Assert.Equal("testos", doc.Os);
            var svc = Assert.Single(doc.Services);
            Assert.Equal(("s1", "cli", 1234, true), (svc.Id, svc.Kind, svc.Port, svc.Running));
            Assert.Equal(CatalogShareState.Shared, doc.State);
            Assert.Equal("run", Assert.Single(svc.Tools!).Name);
            Assert.True(Assert.Single(doc.Clis).Published);
        }
        lock (host.CatalogClaims) Assert.Equal((deviceId, "我的设备"), host.CatalogClaims[^1]);

        // 无效设备 ID 不被采信
        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1/catalog"))
        {
            req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceIdHeader, "not-hex");
            using var resp = await http.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        lock (host.CatalogClaims) Assert.Null(host.CatalogClaims[^1].Id);

        // 配对密钥头传给宿主
        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1/catalog"))
        {
            req.Headers.TryAddWithoutValidation(CatalogProtocol.KeyHeader, "k1");
            using var resp = await http.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal("k1", host.LastKey);

        string key = PairedDevice.NewKey();
        Assert.True(PairedDevice.IsValidKey(key));
        Assert.False(PairedDevice.IsValidKey("xyz"));
        using (var resp = await http.PostAsync(baseUrl + "/v1/pair", JsonBody(new CatalogPairBody { Key = key }), cts.Token))
        {
            var reply = JsonSerializer.Deserialize<CatalogReply>(await resp.Content.ReadAsStringAsync(cts.Token), Snake)!;
            Assert.True(reply.Ok);
            Assert.Equal("pair:64:False", reply.Message);
        }
        using (var resp = await http.PostAsync(baseUrl + "/v1/pair", JsonBody(new CatalogPairBody { Key = key, Auto = true }), cts.Token))
        {
            Assert.False(JsonSerializer.Deserialize<CatalogReply>(await resp.Content.ReadAsStringAsync(cts.Token), Snake)!.Ok);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/unpair") { Content = JsonBody(new { }) })
        {
            req.Headers.TryAddWithoutValidation(CatalogProtocol.KeyHeader, "k2");
            using var resp = await http.SendAsync(req, cts.Token);
            Assert.Equal("unpair:k2", JsonSerializer.Deserialize<CatalogReply>(await resp.Content.ReadAsStringAsync(cts.Token), Snake)!.Message);
        }
        using (var resp = await http.PostAsync(baseUrl + "/v1/pair", new StringContent("{broken", Encoding.UTF8, "application/json"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.False(JsonSerializer.Deserialize<CatalogReply>(await resp.Content.ReadAsStringAsync(cts.Token), Snake)!.Ok);
        }
        // 1.2.0 起没有远程启停发布
        using (var resp = await http.PostAsync(baseUrl + "/v1/manage", JsonBody(new { op = "publish", target = "cli:git" }), cts.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        using (var resp = await http.GetAsync(baseUrl + "/v1/unknown", cts.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        Assert.True(gw.IsPortUsed(gw.CatalogPort));
    }

    [Fact]
    public async Task Catalog_ThroughHostGateway_DoesNotListenOnVirtualIp()
    {
        // 主程序有统一端口网关：目录登记为 mcp-share，经网关（先发前导一行）访问；插件自己不在虚拟 IP 上监听
        using var cts = Timeout();
        int port = GatewayTestNode.FreePort();
        int catalogPort = GatewayTestNode.FreePort();
        await using var node = new GatewayTestNode("127.0.0.1", port, "mcp-share");
        var host = new FakeHost();
        await using var gw = new Gateway(host, catalogPort, deferCatalog: true);
        gw.SetAddresses([IPAddress.Loopback]);
        await gw.StartCatalogAsync(node.Registrar);
        Assert.True(gw.CatalogViaGateway);
        Assert.Null(gw.CatalogError);
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var direct = new TcpClient();
            await direct.ConnectAsync(IPAddress.Loopback, catalogPort, cts.Token);
        });

        using var socket = await EasyTierExt.PluginKit.PortGatewayClient.ConnectAsync(node.GatewayEndPoint, CatalogProtocol.GatewayService, IPAddress.Parse("127.0.0.2"), cts.Token);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        var id = new string('a', 32);
        var request = $"GET /v1/catalog HTTP/1.1\r\nHost: 127.0.0.1\r\n{CatalogProtocol.DeviceIdHeader}: {id}\r\n{CatalogProtocol.DeviceNameHeader}: b\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request), cts.Token);
        using var reader = new StreamReader(stream);
        var response = await reader.ReadToEndAsync(cts.Token);
        Assert.StartsWith("HTTP/1.1 200", response);
        Assert.Contains(host.CatalogClaims, c => c.Id == id);
    }

    [Fact]
    public async Task Catalog_OldHost_ListensDirectly_OnlyAfterStart()
    {
        // 旧主程序（没有网关）：StartCatalogAsync(null) 之后才在虚拟 IP 上直接监听目录端口
        using var cts = Timeout();
        int catalogPort = GatewayTestNode.FreePort();
        await using var gw = new Gateway(new FakeHost(), catalogPort, deferCatalog: true);
        gw.SetAddresses([IPAddress.Loopback]);
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var early = new TcpClient();
            await early.ConnectAsync(IPAddress.Loopback, catalogPort, cts.Token);
        });
        await gw.StartCatalogAsync(null);
        Assert.False(gw.CatalogViaGateway);
        using var resp = await McpClient.Http.GetAsync($"http://127.0.0.1:{catalogPort}/v1/catalog", cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Gateway_CatalogClient_RoundTrip_ViaCatalogPortOverride()
    {
        // CatalogClient 固定使用目录端口 65000，这里只验证序列化协议：用 HttpClient 以 CatalogClient 同样的 JSON 选项访问
        using var cts = Timeout();
        await using var gw = new Gateway(new FakeHost(), 0);
        gw.SetAddresses([IPAddress.Loopback]);
        using var resp = await McpClient.Http.PostAsync($"http://127.0.0.1:{gw.CatalogPort}/v1/pair", System.Net.Http.Json.JsonContent.Create(new CatalogPairBody { Key = "ab" }, options: Snake), cts.Token);
        var reply = await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<CatalogReply>(resp.Content, Snake, cts.Token);
        Assert.Equal("pair:2:False", reply!.Message);
    }

    [Fact]
    public async Task Gateway_PublishedCliService_RunsAndHonoursHostDecision()
    {
        using var cts = Timeout();
        var host = new FakeHost();
        await using var gw = new Gateway(host, 0);
        gw.SetAddresses([IPAddress.Loopback]);
        int port = FreePort();
        var svc = CliService("shell-cli", port);
        await gw.SyncServicesAsync([svc]);

        var status = gw.StatusOf("shell-cli")!;
        Assert.True(status.Running, status.Error);
        Assert.False(status.Direct);
        Assert.True(gw.IsPortUsed(port));
        Assert.False(gw.IsPortUsed(port, "shell-cli"));

        string url = $"http://127.0.0.1:{port}/mcp";
        var probe = await McpClient.ProbeHttpAsync(url, null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal(["run", "help"], probe.Tools.Select(t => t.Name));

        await using (var t = new StreamableHttpClientTransport(url, null))
        {
            await t.RequestAsync("initialize", McpClient.ClientInitializeParams(), cts.Token);
            await t.NotifyAsync("notifications/initialized", null, cts.Token);
            var first = await t.RequestAsync("tools/call", ToolCall("run", new JsonObject { ["args"] = ToJsonArray(EchoArgs("via-gateway")) }), cts.Token);
            var token = first["structuredContent"]!["confirm_token"]!.GetValue<string>();
            var result = await t.RequestAsync("tools/call", ToolCall("run", new JsonObject { ["args"] = ToJsonArray(EchoArgs("via-gateway")), ["confirm_token"] = token }), cts.Token);
            Assert.Contains("via-gateway", CallText(result));
            Assert.Equal(1, gw.StatusOf("shell-cli")!.Sessions);
            Assert.Equal("gw-tester", Assert.Single(gw.StatusOf("shell-cli")!.Callers).DeviceName);
        }
        await WaitUntilAsync(() => gw.StatusOf("shell-cli")!.Sessions == 0);
        lock (host.Calls) Assert.Single(host.Calls);

        // 本机拒绝：403
        host.Allow = false;
        using (var resp = await McpClient.Http.SendAsync(Post(url, InitializeJson(), "application/json"), cts.Token))
        {
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Contains("host denied", await resp.Content.ReadAsStringAsync(cts.Token));
        }
        var denied = await McpClient.ProbeHttpAsync(url, null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token);
        Assert.False(denied.Ok);
        Assert.Contains("403", denied.Error);

        host.Allow = true;
        Assert.True((await McpClient.ProbeHttpAsync(url, null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token)).Ok);

        // 取消发布后端口关闭
        await gw.SyncServicesAsync([]);
        Assert.Null(gw.StatusOf("shell-cli"));
        using var c = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(async () => await c.ConnectAsync(IPAddress.Loopback, port, cts.Token));
    }

    [Fact]
    public async Task Gateway_ServiceWithoutAddresses_ReportsNoNetwork_ThenStartsWhenAddressesArrive()
    {
        using var cts = Timeout();
        await using var gw = new Gateway(new FakeHost(), 0);
        int port = FreePort();
        await gw.SyncServicesAsync([CliService("late", port)]);
        var s0 = gw.StatusOf("late")!;
        Assert.False(s0.Running);
        Assert.NotNull(s0.Error);

        gw.SetAddresses([IPAddress.Loopback]);
        Assert.True(gw.StatusOf("late")!.Running);
        Assert.True((await McpClient.ProbeHttpAsync($"http://127.0.0.1:{port}/mcp", null, McpTransport.Http, TimeSpan.FromSeconds(10), cts.Token)).Ok);
    }

    // ------------------------------------------------------------------ 7. SplitArgs / ExtractVersion / ProcessLauncher

    [Fact]
    public void SplitArgs_HandlesWhitespaceAndQuotes()
    {
        Assert.Equal(["a", "b c", "d e", ""], CliBackend.SplitArgs("a \"b c\" 'd e' \"\""));
        Assert.Equal(["xy zw"], CliBackend.SplitArgs("x\"y z\"w"));
        Assert.Equal(["a", "b"], CliBackend.SplitArgs("  a \t  b \n"));
        Assert.Empty(CliBackend.SplitArgs(""));
        Assert.Empty(CliBackend.SplitArgs("   "));
        Assert.Equal(["it's"], CliBackend.SplitArgs("\"it's\""));
        Assert.Equal(["unterminated quote"], CliBackend.SplitArgs("\"unterminated quote"));
    }

    [Theory]
    [InlineData("wrangler 3.80.0", "3.80.0")]
    [InlineData("v20.11.1", "20.11.1")]
    [InlineData("v20.11.1\n", "20.11.1")]
    [InlineData("Docker version 27.1.1, build 6312585", "27.1.1")]
    [InlineData("cf/0.5.2 win32-x64 node-v22.1.0", "0.5.2")]
    public void ExtractVersion_PicksFirstVersion(string output, string expected) => Assert.Equal(expected, CliCatalog.ExtractVersion(output));

    [Fact]
    public void ExtractVersion_GitWindowsSuffix_StartsWithVersion_AndFallsBackToFirstLine()
    {
        Assert.StartsWith("2.45.1", CliCatalog.ExtractVersion("git version 2.45.1.windows.1"));
        Assert.Equal("no digits here", CliCatalog.ExtractVersion("no digits here\nsecond line"));
        Assert.Equal(string.Empty, CliCatalog.ExtractVersion(string.Empty));
        Assert.Equal(40, CliCatalog.ExtractVersion(new string('x', 100)).Length);
    }

    [Theory]
    [InlineData("abc", "abc")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("", "\"\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("C:\\my dir\\", "\"C:\\my dir\\\\\"")] // 末尾反斜杠在加引号时翻倍
    [InlineData("C:\\nospace\\", "C:\\nospace\\")]
    [InlineData("a&b", "\"a&b\"")]
    [InlineData("say \"hi there\"", "\"say \\\"hi there\\\"\"")]
    [InlineData("back\\\"quote", "\"back\\\\\\\"quote\"")] // 引号前的反斜杠翻倍再加一个转义
    public void QuoteForCmd_QuotesAndEscapes(string arg, string expected) => Assert.Equal(expected, ProcessLauncher.QuoteForCmd(arg));

    [Fact]
    public void Resolve_FindsShell_AndRejectsMissing()
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = ProcessLauncher.Resolve("cmd");
            Assert.NotNull(cmd);
            Assert.EndsWith("cmd.exe", cmd, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ShellPath(), ProcessLauncher.Resolve(ShellPath()), ignoreCase: true);
        }
        else
        {
            Assert.NotNull(ProcessLauncher.Resolve("sh"));
            Assert.Equal("/bin/sh", ProcessLauncher.Resolve("/bin/sh"));
        }
        Assert.Null(ProcessLauncher.Resolve("definitely-not-a-command-xyz-123"));
        Assert.Null(ProcessLauncher.Resolve(""));
        Assert.Null(ProcessLauncher.Resolve("   "));
        Assert.Throws<FileNotFoundException>(() => ProcessLauncher.Create("definitely-not-a-command-xyz-123", [], null, null));
    }

    [Fact]
    public async Task CliRunner_RunsShell_CapturesOutputAndExitCode()
    {
        using var cts = Timeout();
        var ok = await CliRunner.RunAsync(ShellPath(), EchoArgs("runner-ok"), null, null, TimeSpan.FromSeconds(10), null, cts.Token);
        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("runner-ok", ok.Stdout);
        Assert.False(ok.TimedOut);

        var bad = await CliRunner.RunAsync(ShellPath(), ExitArgs(5), null, null, TimeSpan.FromSeconds(10), null, cts.Token);
        Assert.Equal(5, bad.ExitCode);
    }
}
