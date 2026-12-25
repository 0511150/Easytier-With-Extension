using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

public class ScreenShareControlPolicyTests
{
    [Fact]
    public async Task RemoteControl_RequiresExplicitOptIn_And_RevokesWhenDisabled()
    {
        var settings = new ShareSettings { AllowRemoteControl = false };
        // 远控权限是平台无关的服务端逻辑，用桩平台：真实平台在默认设置（程序窗口、未选窗口）下会立即报告“窗口已关闭”
        // 并异步停止共享，与本测试的握手 / 远控流程赛跑，导致偶发的连接重置。端口由系统分配，避免与其他测试冲突
        await using var server = new ScreenShareServer(settings, new StubScreenSharePlatform(), controlPort: 0);
        server.Start(["127.0.0.1"]);

        await using var viewer = await TestViewer.ConnectAsync(server);
        using var welcomeDoc = JsonDocument.Parse(await viewer.ReadAsync("welcome"));
        Assert.False(welcomeDoc.RootElement.GetProperty("allow_control").GetBoolean());

        // 1. Cannot acquire control while AllowRemoteControl == false
        await viewer.SendAsync(new { type = "acquire_control" });
        using var res1Doc = JsonDocument.Parse(await viewer.ReadAsync("control_result"));
        Assert.False(res1Doc.RootElement.GetProperty("granted").GetBoolean());

        // 2. Enable opt-in ("开启被控") -> viewer receives policy update and can acquire control
        settings.AllowRemoteControl = true;
        await server.UpdateControlPolicyAsync();
        using var pol1Doc = JsonDocument.Parse(await viewer.ReadAsync("control_policy"));
        Assert.True(pol1Doc.RootElement.GetProperty("allow_control").GetBoolean());

        await viewer.SendAsync(new { type = "acquire_control" });
        using var res2Doc = JsonDocument.Parse(await viewer.ReadAsync("control_result"));
        Assert.True(res2Doc.RootElement.GetProperty("granted").GetBoolean());

        // 3. Disable opt-in -> server pushes control_policy(false) and revokes control_result(false)
        settings.AllowRemoteControl = false;
        await server.UpdateControlPolicyAsync();
        using var pol2Doc = JsonDocument.Parse(await viewer.ReadAsync("control_policy"));
        using var revDoc = JsonDocument.Parse(await viewer.ReadAsync("control_result"));
        Assert.False(pol2Doc.RootElement.GetProperty("allow_control").GetBoolean());
        Assert.False(revDoc.RootElement.GetProperty("granted").GetBoolean());
    }

    [Theory]
    [InlineData("escape")]
    [InlineData("release")]
    [InlineData("disconnect")]
    [InlineData("policy")]
    [InlineData("stop")]
    [InlineData("notice_failed")]
    public async Task LocalNotice_FollowsControlLease(string end)
    {
        var created = new TaskCompletionSource<TestNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new StubScreenSharePlatform
        {
            NoticeFactory = (target, cancel) =>
            {
                var notice = new TestNotice(target, cancel);
                created.TrySetResult(notice);
                return notice;
            }
        };
        var settings = new ShareSettings { CaptureSource = "window", TargetWindowId = 42 };
        await using var server = new ScreenShareServer(settings, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);

        await using var viewer = await TestViewer.ConnectAsync(server);
        await viewer.ReadAsync("welcome");
        await viewer.SendAsync(new { type = "acquire_control" });
        Assert.False(await ReadGrantAsync(viewer));
        Assert.False(created.Task.IsCompleted);

        settings.AllowRemoteControl = true;
        await server.UpdateControlPolicyAsync();
        await viewer.ReadAsync("control_policy");
        await viewer.SendAsync(new { type = "acquire_control" });
        var active = await created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(active.Target.IsWindow);
        Assert.Equal(42, active.Target.WindowId);
        active.Started.SetResult(end != "notice_failed");
        Assert.Equal(end != "notice_failed", await ReadGrantAsync(viewer));

        switch (end)
        {
            case "escape":
                active.Cancel();
                await viewer.SendAsync(new { type = "mouse", x = 0.5, y = 0.5, flags = RemoteMouseFlags.LeftDown });
                await viewer.SendAsync(new { type = "key", scan_code = 0x1C });
                using (var policy = JsonDocument.Parse(await viewer.ReadAsync("control_policy")))
                    Assert.False(policy.RootElement.GetProperty("allow_control").GetBoolean());
                Assert.False(await ReadGrantAsync(viewer));
                await viewer.SendAsync(new { type = "acquire_control" });
                Assert.False(await ReadGrantAsync(viewer));
                Assert.Empty(platform.Injector.Mice);
                Assert.Empty(platform.Injector.Keys);
                // The original viewer is still connected, and the same encoder still accepts messages.
                var streamer = Assert.IsType<StubScreenSharePlatform.StubStreamer>(platform.Streamer);
                int before = streamer.KeyFrameRequests;
                await viewer.SendAsync(new { type = "pli" });
                Assert.True(await TestWait.UntilAsync(() => streamer.KeyFrameRequests > before, TimeSpan.FromSeconds(5)));
                break;
            case "release":
                await viewer.SendAsync(new { type = "release_control" });
                break;
            case "disconnect":
                await viewer.DisposeAsync();
                break;
            case "policy":
                settings.AllowRemoteControl = false;
                await server.UpdateControlPolicyAsync();
                break;
            case "stop":
                server.Stop();
                break;
        }

        await active.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task<bool> ReadGrantAsync(TestViewer viewer)
    {
        using var response = JsonDocument.Parse(await viewer.ReadAsync("control_result"));
        return response.RootElement.GetProperty("granted").GetBoolean();
    }

    private sealed class TestNotice(VideoCaptureTarget target, Action cancel) : IRemoteControlNotice
    {
        public VideoCaptureTarget Target { get; } = target;
        public Action Cancel { get; } = cancel;
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> Ready => Started.Task;
        public void Dispose() => Disposed.TrySetResult();
    }

    [Fact]
    public async Task Server_SendsVideoConfigAfterWelcome_AndMapsRemoteMouseThroughLetterbox()
    {
        var platform = new StubScreenSharePlatform();
        var settings = new ShareSettings { AllowRemoteControl = true, CaptureSource = "fullscreen", TargetMonitorId = 5, ShareAudio = false };
        await using var server = new ScreenShareServer(settings, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);

        await using var viewer = await TestViewer.ConnectAsync(server);
        // 第一行必须是 welcome（编码器在观众加入后才启动，video_config 不能抢在前面）
        var first = await viewer.ReadLineAsync();
        bool welcomeHasEncoder;
        using (var doc = JsonDocument.Parse(first))
        {
            Assert.Equal("welcome", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal("hevc", doc.RootElement.GetProperty("codec").GetString());
            Assert.Equal(ScreenShareProtocol.Version, doc.RootElement.GetProperty("proto").GetInt32());
            Assert.Equal(VideoBitrates.ToLegacy(VideoBitrates.CapOf(VideoBitrates.Auto)), doc.RootElement.GetProperty("bitrate_mbps").GetInt32());
            welcomeHasEncoder = doc.RootElement.GetProperty("height").GetInt32() == 1200;
        }

        // 桩管线按 1920x1200 开始编码。编码器若在 welcome 之后才启动，服务端必须补发 video_config（广播会跳过尚未握手的观众）
        if (!welcomeHasEncoder)
        {
            using var doc = JsonDocument.Parse(await viewer.ReadAsync("video_config"));
            Assert.Equal(1920, doc.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(1200, doc.RootElement.GetProperty("height").GetInt32());
            Assert.Equal("hevc", doc.RootElement.GetProperty("codec").GetString());
        }
        Assert.True(await TestWait.UntilAsync(() => server.EncoderDescription is not null, TimeSpan.FromSeconds(5)));
        Assert.Equal("H.265 硬件编码", server.EncoderDescription);

        await viewer.SendAsync(new { type = "acquire_control" });
        using (var doc = JsonDocument.Parse(await viewer.ReadAsync("control_result")))
        {
            Assert.True(doc.RootElement.GetProperty("granted").GetBoolean());
        }

        // 源 1920x1080 放进 1920x1200：上下各 60 像素黑边。画面 (0.5, 60/1200) 对应源顶部中点
        await viewer.SendAsync(new { type = "mouse", x = 0.5, y = 60.0 / 1200, flags = 0x0001u, mouse_data = 0 });
        await viewer.SendAsync(new { type = "key", scan_code = 0x1C, extended = true, key_up = false });
        Assert.True(await TestWait.UntilAsync(() => platform.Injector.Keys.Count > 0, TimeSpan.FromSeconds(5)));

        var mouse = Assert.Single(platform.Injector.Mice);
        Assert.Equal(0.5, mouse.X, 3);
        Assert.Equal(0.0, mouse.Y, 3);
        Assert.Equal(RemoteMouseFlags.Move, mouse.Flags);
        Assert.False(mouse.Target.IsWindow);
        Assert.Equal(5, mouse.Target.MonitorId);
        Assert.Equal(((ushort)0x1C, true, false), Assert.Single(platform.Injector.Keys));

        // 观看端丢包请求关键帧（加入时的那次请求取决于采集管线是否已创建，这里只看 pli 带来的增量）
        var stubStreamer = platform.Streamer;
        Assert.NotNull(stubStreamer);
        int before = stubStreamer!.KeyFrameRequests;
        await viewer.SendAsync(new { type = "pli" });
        Assert.True(await TestWait.UntilAsync(() => stubStreamer.KeyFrameRequests > before, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task WindowMouse_UsesCapturedWindowAndRejectsClicksOutsideEncodedContent()
    {
        var frameGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new StubScreenSharePlatform { FrameGate = frameGate.Task };
        var settings = new ShareSettings
        {
            AllowRemoteControl = true,
            CaptureSource = "window",
            TargetWindowId = 42,
            ShareAudio = false
        };
        await using var server = new ScreenShareServer(settings, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);
        await using var viewer = await TestViewer.ConnectAsync(server);
        await viewer.ReadAsync("welcome");
        await viewer.SendAsync(new { type = "acquire_control" });
        using var result = JsonDocument.Parse(await viewer.ReadAsync("control_result"));
        Assert.True(result.RootElement.GetProperty("granted").GetBoolean());

        // The source picker can update live settings without replacing the active pipeline.
        settings.TargetWindowId = 99;
        settings.CaptureSource = "fullscreen";
        await viewer.SendAsync(new { type = "mouse", x = 0.5, y = 0.5, flags = RemoteMouseFlags.LeftDown });
        await viewer.SendAsync(new { type = "key", scan_code = 0x1C });
        Assert.True(await TestWait.UntilAsync(() => platform.Injector.Keys.Count == 1, TimeSpan.FromSeconds(5)));
        Assert.Empty(platform.Injector.Mice);

        frameGate.SetResult();
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer is not null, TimeSpan.FromSeconds(5)));
        var streamer = Assert.IsType<StubScreenSharePlatform.StubStreamer>(platform.Streamer);
        await streamer.FirstFrameSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Source is 1920×1080, centered in a 1920×1200 video with 60px padding at top and bottom.
        await viewer.SendAsync(new { type = "mouse", x = 0.5, y = 0.02, flags = RemoteMouseFlags.LeftDown });
        await viewer.SendAsync(new { type = "mouse", x = -0.1, y = 0.50, flags = RemoteMouseFlags.Wheel, mouse_data = 120 });
        await viewer.SendAsync(new { type = "mouse", x = 0.5, y = 0.95, flags = RemoteMouseFlags.LeftDown });
        using var nonFinite = JsonDocument.Parse("""{"type":"mouse","x":1e999,"y":0.5,"flags":2}""");
        await viewer.SendAsync(nonFinite.RootElement);
        await viewer.SendAsync(new { type = "mouse", x = 0.25, y = 0.275, flags = RemoteMouseFlags.LeftDown });
        await viewer.SendAsync(new { type = "mouse", x = 0.8, y = 0.98, flags = RemoteMouseFlags.LeftUp | RemoteMouseFlags.Move });
        await viewer.SendAsync(new { type = "key", scan_code = 0x1C, key_up = true });
        Assert.True(await TestWait.UntilAsync(() => platform.Injector.Keys.Count == 2, TimeSpan.FromSeconds(5)));

        Assert.Collection(platform.Injector.Mice,
            mouse => AssertMapped(mouse.Target, mouse.X, mouse.Y, mouse.Flags, RemoteMouseFlags.LeftDown),
            mouse => AssertMapped(mouse.Target, mouse.X, mouse.Y, mouse.Flags, RemoteMouseFlags.LeftUp));

        static void AssertMapped(VideoCaptureTarget target, double x, double y, uint flags, uint expectedFlags)
        {
            Assert.True(target.IsWindow);
            Assert.Equal(42L, target.WindowId);
            Assert.Equal(0.25, x, 9);
            Assert.Equal(0.25, y, 9);
            Assert.Equal(expectedFlags, flags);
        }
    }

    [Fact]
    public async Task Server_StopsAndReportsMessage_WhenPlatformCannotCapture()
    {
        var platform = new StubScreenSharePlatform { UnavailableMessage = "未找到 ffmpeg" };
        await using var server = new ScreenShareServer(new ShareSettings(), platform, controlPort: 0);
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.CaptureUnavailable += message => reported.TrySetResult(message);

        server.Start(["127.0.0.1"]);
        Assert.Equal("未找到 ffmpeg", await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(server.IsRunning);
    }

    [Fact]
    public void MapViewerToSource_RemovesLetterboxBars()
    {
        // 16:10 源放进 16:9 画面：左右黑边
        var (x, y) = ScreenShareServer.MapViewerToSource(0.5, 0.5, 2560, 1600, 1920, 1080);
        Assert.Equal(0.5, x, 3);
        Assert.Equal(0.5, y, 3);
        var (left, _) = ScreenShareServer.MapViewerToSource(0.0, 0.5, 2560, 1600, 1920, 1080);
        Assert.Equal(0.0, left, 3);
        var (edge, _) = ScreenShareServer.MapViewerToSource(96.0 / 1920 + 0.0001, 0.5, 2560, 1600, 1920, 1080);
        Assert.InRange(edge, 0.0, 0.01);
    }
}

/// <summary>测试用的观众端：按协议 v2 握手（hello 带 proto = 2），按行读写 JSON。</summary>
internal sealed class TestViewer : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;

    private TestViewer(TcpClient tcp)
    {
        _tcp = tcp;
        var stream = tcp.GetStream();
        _reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
        _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
    }

    /// <summary>连接服务端实际监听的端口；<paramref name="hello"/> 为 null 时发送 v2 hello。</summary>
    public static async Task<TestViewer> ConnectAsync(ScreenShareServer server, object? hello = null, string name = "test")
    {
        Assert.True(await TestWait.UntilAsync(() => server.BoundControlPort is not null, TimeSpan.FromSeconds(5)), "服务端没有开始监听");
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value);
        var viewer = new TestViewer(tcp);
        await viewer.SendAsync(hello ?? new { type = "hello", viewer_name = name, udp_port = 49999, proto = ScreenShareProtocol.Version });
        return viewer;
    }

    public Task SendAsync(object message) => _writer.WriteLineAsync(JsonSerializer.Serialize(message));

    /// <summary>读下一行（10 秒超时，连接已关闭时返回 null）。</summary>
    public async Task<string?> TryReadLineAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        return await _reader.ReadLineAsync(cts.Token);
    }

    public async Task<string> ReadLineAsync()
    {
        var line = await TryReadLineAsync();
        Assert.NotNull(line);
        return line!;
    }

    /// <summary>读到指定类型的消息为止（跳过其他消息，如 video_config、cursor）。</summary>
    public async Task<string> ReadAsync(string type, List<string>? skipped = null)
    {
        while (true)
        {
            var line = await ReadLineAsync();
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.GetProperty("type").GetString() == type)
            {
                return line;
            }
            skipped?.Add(line);
        }
    }

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>测试用平台：不采集真实屏幕，“编码”假的访问单元，记录远控注入与码率变化；光标来源可设置。</summary>
internal sealed class StubScreenSharePlatform : IScreenSharePlatform
{
    public string? UnavailableMessage { get; init; }

    public RecordingInjector Injector { get; } = new();

    public StubStreamer? Streamer { get; private set; }

    public ICursorSource CursorSource { get; init; } = NullCursorSource.Instance;

    /// <summary>模拟“编码器换不了码率、重建也失败”：码率变化时保留原码率，并向服务端回报实际码率。</summary>
    public bool KeepBitrateOnChange { get; init; }

    public Task? FrameGate { get; init; }

    public string DisplayName => "Stub";

    public ScreenShareCapabilities GetCapabilities() => ScreenShareCapabilities.Full;

    public IScreenSourceProvider Sources => EmptyScreenSourceProvider.Instance;

    public IRemoteInputInjector InputInjector => Injector;

    public Func<VideoCaptureTarget, Action, IRemoteControlNotice>? NoticeFactory { get; init; }

    public IRemoteControlNotice? CreateRemoteControlNotice(VideoCaptureTarget target, Action cancel) =>
        NoticeFactory?.Invoke(target, cancel);

    /// <summary>这些格式的编码器“无法启动”（RunAsync 返回 Unavailable），模拟 H.265 编码器坏掉。</summary>
    public HashSet<ScreenShare.Media.VideoCodec> FailingCodecs { get; init; } = [];

    /// <summary>每次创建管线时请求的格式（按时间顺序）。</summary>
    public List<ScreenShare.Media.VideoCodec> RequestedCodecs { get; } = [];

    public IVideoStreamer CreateVideoStreamer(VideoStreamOptions options)
    {
        lock (RequestedCodecs) RequestedCodecs.Add(options.Codec);
        if (UnavailableMessage is not null) return new UnavailableVideoStreamer(UnavailableMessage);
        if (FailingCodecs.Contains(options.Codec)) return new UnavailableVideoStreamer($"{options.Codec} 编码器无法启动");
        Streamer = new StubStreamer { KeepBitrateOnChange = KeepBitrateOnChange, Codec = options.Codec, FrameGate = FrameGate };
        return Streamer;
    }

    public ISystemAudioCapturer? CreateAudioCapturer(Action<byte[]> onOpusPacket) => null;

    public IAudioPlayer CreateAudioPlayer() => new NullAudioPlayer();

    public IVideoViewer? CreateViewer(ViewerHostInfo host, IViewportChannel channel) => null;

    internal sealed class StubStreamer : IVideoStreamer
    {
        private volatile object? _encoder;
        private int _keyFrameRequests;
        private readonly List<int> _bitrates = [];

        public int KeyFrameRequests => Volatile.Read(ref _keyFrameRequests);

        public Task? FrameGate { get; init; }

        public TaskCompletionSource FirstFrameSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>每次（重新）创建编码器时使用的码率。</summary>
        public IReadOnlyList<int> Bitrates
        {
            get
            {
                lock (_bitrates) return [.. _bitrates];
            }
        }

        /// <summary>每次读取 <see cref="CurrentEncoder"/> 时调用（测试用它在新观众握手的中途插入操作）。</summary>
        public Action? OnCurrentEncoderRead { get; set; }

        public VideoEncoderInfo? CurrentEncoder
        {
            get
            {
                OnCurrentEncoderRead?.Invoke();
                return (VideoEncoderInfo?)_encoder;
            }
        }

        public bool KeepBitrateOnChange { get; init; }

        /// <summary>本管线的格式：H.265 发 IDR NAL 0x26，H.264 发 IDR NAL 0x65。</summary>
        public ScreenShare.Media.VideoCodec Codec { get; init; } = ScreenShare.Media.VideoCodec.Hevc;

        public void RequestKeyFrame() => Interlocked.Increment(ref _keyFrameRequests);

        public async Task<VideoStreamResult> RunAsync(IVideoStreamHost host, CancellationToken ct)
        {
            int currentBitrate = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!host.HasViewers)
                    {
                        await Task.Delay(20, ct);
                        continue;
                    }
                    if (_encoder is not null && KeepBitrateOnChange && host.ConsumeBitrateChanged())
                    {
                        // 换不了码率：保留原编码器，回报实际码率
                        host.ReportEffectiveBitrate(host.BitrateMbps, currentBitrate);
                        host.NotifyStateChanged();
                    }
                    else if (_encoder is null || host.ConsumeBitrateChanged())
                    {
                        currentBitrate = host.BitrateMbps;
                        lock (_bitrates) _bitrates.Add(host.BitrateMbps);
                        _encoder = new VideoEncoderInfo(1920, 1200, "stub", Codec);
                        host.UpdateGeometry(1920, 1080, 1920, 1200);
                        host.BroadcastVideoConfig(1920, 1200, 30);
                        host.NotifyStateChanged();
                    }
                    if (FrameGate is { IsCompleted: false }) await FrameGate.WaitAsync(ct);
                    host.OnEncodedFrame(Codec == ScreenShare.Media.VideoCodec.H264 ? [0, 0, 0, 1, 0x65, 0x88, 0x84] : [0, 0, 0, 1, 0x26, 0x01, 0xAF], 0);
                    FirstFrameSent.TrySetResult();
                    await Task.Delay(30, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            return VideoStreamResult.Stopped;
        }

        public void Dispose()
        {
        }
    }

    internal sealed class RecordingInjector : IRemoteInputInjector
    {
        public List<(VideoCaptureTarget Target, double X, double Y, uint Flags, int Data)> Mice { get; } = [];
        public List<(ushort Scan, bool Extended, bool Up)> Keys { get; } = [];

        public void InjectMouse(VideoCaptureTarget target, double sourceX, double sourceY, uint flags, int mouseData)
        {
            lock (Mice) Mice.Add((target, sourceX, sourceY, flags, mouseData));
        }

        public void InjectKey(ushort scanCode, bool extended, bool keyUp)
        {
            lock (Keys) Keys.Add((scanCode, extended, keyUp));
        }
    }
}
