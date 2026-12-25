using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 屏幕共享协议 v2：旧版观众被拒、观看端拒绝旧版共享端、set_bitrate / bitrate_state、cursor 与 cursor_shape（每位观众每个形状只发一次）、
/// 观看端的硬解检查与解码故障处理，以及观看页 Schema / 状态文字。服务端都用系统分配的端口，测试之间不会冲突。
/// </summary>
public class ScreenShareProtocolV2Tests
{
    // ---------------- 共享端 ----------------

    [Fact]
    public async Task Server_RejectsViewersWithoutProto2_WithErrorThenDisconnect()
    {
        await using var server = new ScreenShareServer(new ShareSettings(), new StubScreenSharePlatform(), controlPort: 0);
        server.Start(["127.0.0.1"]);

        // 1.x 观众：hello 不带 proto（带 codecs）
        foreach (var hello in new object[]
                 {
                     new { type = "hello", viewer_name = "old", udp_port = 49990, codecs = new[] { "hevc", "h264" } },
                     new { type = "hello", viewer_name = "old", udp_port = 49990, proto = 1 }
                 })
        {
            await using var viewer = await TestViewer.ConnectAsync(server, hello);
            using var doc = JsonDocument.Parse(await viewer.ReadLineAsync());
            Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(ScreenShareProtocol.ViewerTooOldMessage, doc.RootElement.GetProperty("message").GetString());
            Assert.Null(await viewer.TryReadLineAsync()); // 随后断开
        }
        Assert.Equal(0, server.ActiveViewerCount);
    }

    [Fact]
    public async Task Server_Welcome_IsV2_AndIgnoresLegacyCodecsMessage()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);

        await using var viewer = await TestViewer.ConnectAsync(server);
        using (var welcome = JsonDocument.Parse(await viewer.ReadAsync("welcome")))
        {
            var root = welcome.RootElement;
            Assert.Equal(2, root.GetProperty("proto").GetInt32());
            Assert.Equal("hevc", root.GetProperty("codec").GetString());
            // 旧版观众（不声明 features）只认旧档位：默认 Auto（上限 99）发成 20
            Assert.Equal(VideoBitrates.ToLegacy(VideoBitrates.CapOf(VideoBitrates.Auto)), root.GetProperty("bitrate_mbps").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("plugin_version").GetString()));
            Assert.False(root.TryGetProperty("message", out _)); // null 字段不序列化
            Assert.False(root.TryGetProperty("png", out _));
        }

        // 旧版的 codecs 消息忽略，连接保持
        await viewer.SendAsync(new { type = "codecs", codecs = new[] { "h264" } });
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer is not null, TimeSpan.FromSeconds(5)));
        int before = platform.Streamer!.KeyFrameRequests;
        await viewer.SendAsync(new { type = "pli" });
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer.KeyFrameRequests > before, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, server.ActiveViewerCount);
    }

    [Fact]
    public async Task Server_SetBitrate_BroadcastsStateToAllViewers_AndEncoderUsesNewRate()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);

        await using var a = await TestViewer.ConnectAsync(server, name: "a");
        await a.ReadAsync("welcome");
        await using var b = await TestViewer.ConnectAsync(server, name: "b");
        await b.ReadAsync("welcome");
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer?.Bitrates.Count > 0, TimeSpan.FromSeconds(5)));
        Assert.Equal(VideoBitrates.Default, platform.Streamer!.Bitrates[0]);

        // 只接受 0（自动）与 1~100：其他值忽略
        await a.SendAsync(new { type = "set_bitrate", bitrate_mbps = -1 });
        await a.SendAsync(new { type = "set_bitrate", bitrate_mbps = 101 });
        await a.SendAsync(new { type = "set_bitrate", bitrate_mbps = 16 });
        foreach (var viewer in new[] { a, b })
        {
            using var state = JsonDocument.Parse(await viewer.ReadAsync("bitrate_state"));
            Assert.Equal(16, state.RootElement.GetProperty("bitrate_mbps").GetInt32());
        }
        Assert.Equal(16, server.BitrateMbps);
        // 不断开观众、不重启共享：编码器按新码率重建
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer.Bitrates.Contains(16), TimeSpan.FromSeconds(5)));
        Assert.Equal(2, server.ActiveViewerCount);

        // 任何观众都可以改，最后一次生效
        await b.SendAsync(new { type = "set_bitrate", bitrate_mbps = 2 });
        foreach (var viewer in new[] { a, b })
        {
            using var state = JsonDocument.Parse(await viewer.ReadAsync("bitrate_state"));
            Assert.Equal(2, state.RootElement.GetProperty("bitrate_mbps").GetInt32());
        }
        Assert.Equal(2, server.BitrateMbps);

        // 重新开始共享：从 8 Mbps 起步
        server.Start(["127.0.0.1"]);
        Assert.Equal(VideoBitrates.Default, server.BitrateMbps);
    }

    [Fact]
    public async Task Server_SendsCursorShapeOncePerViewer_AndCursorOnlyOnChange()
    {
        var cursor = new FakeCursorSource();
        cursor.Set(new CursorSample(true, 0.5, 0.0, 0xA));
        var platform = new StubScreenSharePlatform { CursorSource = cursor };
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false, CaptureSource = "fullscreen", TargetMonitorId = 1 }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);

        await using var a = await TestViewer.ConnectAsync(server, name: "a");
        await a.ReadAsync("welcome");

        // 新形状先发 cursor_shape，再发 cursor；坐标按 letterbox 换算到编码画面（源 1920x1080 → 画面 1920x1200）
        var skipped = new List<string>();
        using (var shape = JsonDocument.Parse(await a.ReadAsync("cursor_shape", skipped)))
        {
            var root = shape.RootElement;
            Assert.Equal(1, root.GetProperty("shape_id").GetInt64());
            Assert.Equal((12, 20, 2, 3), (root.GetProperty("width").GetInt32(), root.GetProperty("height").GetInt32(),
                root.GetProperty("hotspot_x").GetInt32(), root.GetProperty("hotspot_y").GetInt32()));
            var decoded = CursorShapeCodec.Decode(1, 12, 20, 2, 3, root.GetProperty("png").GetString());
            Assert.NotNull(decoded);
            Assert.Equal(FakeCursorSource.ShapeFor(0xA).Bgra, decoded!.Bgra);
        }
        Assert.DoesNotContain(skipped, l => l.Contains("\"cursor\"", StringComparison.Ordinal));
        using (var first = JsonDocument.Parse(await a.ReadAsync("cursor")))
        {
            var root = first.RootElement;
            Assert.Equal(1, root.GetProperty("shape_id").GetInt64());
            Assert.True(root.GetProperty("visible").GetBoolean());
            Assert.Equal(0.5, root.GetProperty("x").GetDouble(), 5);
            Assert.Equal(60.0 / 1200, root.GetProperty("y").GetDouble(), 5);
        }

        // 只移动：只有 cursor
        cursor.Set(new CursorSample(true, 0.25, 0.5, 0xA));
        var moved = await ReadCursorAsync(a, skippedShapes: skipped = []);
        Assert.Equal(0.25, moved.X, 5);
        Assert.Empty(skipped);

        // 换形状 B：先 cursor_shape(2)；再换回 A：不再发形状
        cursor.Set(new CursorSample(true, 0.25, 0.5, 0xB));
        var toB = await ReadCursorAsync(a, skippedShapes: skipped = []);
        Assert.Equal(2, toB.ShapeId);
        Assert.Single(skipped);
        cursor.Set(new CursorSample(true, 0.25, 0.5, 0xA));
        var backToA = await ReadCursorAsync(a, skippedShapes: skipped = []);
        Assert.Equal(1, backToA.ShapeId);
        Assert.Empty(skipped);

        // 取不到形状 → shape_id 0（观看端用默认箭头）
        cursor.Set(new CursorSample(true, 0.25, 0.5, FakeCursorSource.NoShapeKey));
        Assert.Equal(0, (await ReadCursorAsync(a)).ShapeId);

        // 隐藏 / 移出共享区域：不可见，坐标保持
        cursor.Set(new CursorSample(false, 0.9, 0.9, 0xA));
        var hidden = await ReadCursorAsync(a);
        Assert.False(hidden.Visible);
        Assert.Equal(0.25, hidden.X, 5);

        // 采样失败（null）：不发新消息；状态不变：不发新消息
        cursor.Set(null);
        await Task.Delay(200);
        cursor.Set(new CursorSample(false, 0.9, 0.9, 0xA));
        await Task.Delay(200);

        // 第二位观众加入：welcome 后立即补发当前状态，并收到它还没收到过的形状
        await using var b = await TestViewer.ConnectAsync(server, name: "b");
        await b.ReadAsync("welcome");
        cursor.Set(new CursorSample(true, 0.75, 0.5, 0xB));
        var forB = new List<string>();
        var bCursor = await ReadCursorAsync(b, skippedShapes: forB, until: s => s.Visible && s.ShapeId == 2);
        Assert.Equal(0.75, bCursor.X, 5);
        Assert.Contains(forB, l => l.Contains("\"shape_id\":2", StringComparison.Ordinal));

        // a 在隐藏期间没有收到额外的 cursor
        var aNext = await ReadCursorAsync(a, skippedShapes: skipped = []);
        Assert.Equal((true, 0.75, 2L), (aNext.Visible, aNext.X, aNext.ShapeId));
        Assert.Empty(skipped); // a 已经有形状 2
    }

    // ---------------- 观看端 ----------------

    [Fact]
    public async Task Client_RefusesToConnect_WithoutHardwareDecoding()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var viewer = new FakeViewer { HardwareDecoding = false };
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };

        var ex = await Assert.ThrowsAsync<ScreenShareConnectException>(() => client.ConnectAsync("127.0.0.1", port, "127.0.0.1", "test"));
        Assert.Equal(ScreenShareProtocol.NoDecoderMessage, ex.Message);
        Assert.False(listener.Pending()); // 不连接
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Client_RejectsOldSharer_AndShowsSharerError()
    {
        // 1.x 共享端：welcome 不带 proto
        var (oldPort, oldServer) = FakeSharer(hello =>
        {
            Assert.Equal(2, hello.RootElement.GetProperty("proto").GetInt32());
            Assert.False(hello.RootElement.TryGetProperty("codecs", out _));
            return JsonSerializer.Serialize(new { type = "welcome", session_id = "x", width = 1920, height = 1080, fps = 30, codec = "hevc" });
        });
        await using (var client = new ScreenShareClient(new FakeViewer(), new NullAudioPlayer()) { BufferSeconds = 0 })
        {
            var ex = await Assert.ThrowsAsync<ScreenShareConnectException>(() => client.ConnectAsync("127.0.0.1", oldPort, null, "old"));
            Assert.Equal(ScreenShareProtocol.SharerTooOldMessage, ex.Message);
            Assert.False(client.IsConnected);
        }
        await oldServer;

        // 共享端拒绝：显示它给的说明
        var (errPort, errServer) = FakeSharer(_ => JsonSerializer.Serialize(new { type = "error", message = "共享端已满" }));
        await using (var client = new ScreenShareClient(new FakeViewer(), new NullAudioPlayer()) { BufferSeconds = 0 })
        {
            var ex = await Assert.ThrowsAsync<ScreenShareConnectException>(() => client.ConnectAsync("127.0.0.1", errPort, null, "x"));
            Assert.Equal("共享端已满", ex.Message);
        }
        await errServer;

        // 连不上
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        await using (var client = new ScreenShareClient(new FakeViewer(), new NullAudioPlayer()) { BufferSeconds = 0 })
        {
            var ex = await Assert.ThrowsAsync<ScreenShareConnectException>(() => client.ConnectAsync("127.0.0.1", closedPort, null, "x"));
            Assert.Equal(ScreenShareProtocol.ConnectFailedMessage, ex.Message);
        }
    }

    [Fact]
    public async Task Client_EndToEnd_DecodesHevc_FollowsBitrateState_AndForwardsCursor()
    {
        var cursor = new FakeCursorSource();
        cursor.Set(new CursorSample(true, 0.5, 0.0, 0xA));
        var platform = new StubScreenSharePlatform { CursorSource = cursor };
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false, CaptureSource = "fullscreen", TargetMonitorId = 1 }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);
        Assert.NotNull(server.BoundControlPort);

        var viewer = new FakeViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        await client.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value, "127.0.0.1", "peer (127.0.0.1)");
        Assert.True(client.IsConnected);
        Assert.Equal(VideoBitrates.Auto, client.BitrateMbps);
        Assert.Equal(VideoBitrates.AutoStart, client.EffectiveBitrateMbps);
        Assert.False(string.IsNullOrWhiteSpace(client.SharerVersion));
        Assert.True(viewer.UpdatedWithUnknownCursor); // 连接后先是“已连接、光标未知”

        // H.265 视频经 UDP 0x03 到达，由硬件解码器解码
        Assert.True(await TestWait.UntilAsync(() => viewer.DecodedFrames >= 5, TimeSpan.FromSeconds(10)), "没有收到视频帧");
        // video_config（TCP）与视频帧（UDP）先后不定：等两者都反映到状态文字
        Assert.True(await TestWait.UntilAsync(() => client.RemoteLabel.Contains("H.265 硬解") && client.RemoteLabel.Contains("1920x1200@30fps"),
            TimeSpan.FromSeconds(5)), client.RemoteLabel);
        Assert.DoesNotContain("软", client.RemoteLabel);

        // 光标：形状一次、状态按 letterbox 换算
        Assert.True(await TestWait.UntilAsync(() => viewer.LastCursor is { Visible: true }, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Assert.Single(viewer.Shapes).ShapeId);
        Assert.Equal(new RemoteCursorState(true, 0.5, 0.05, 1), viewer.LastCursor);
        cursor.Set(new CursorSample(true, 1.0, 1.0, 0xA));
        Assert.True(await TestWait.UntilAsync(() => viewer.LastCursor?.X == 1.0, TimeSpan.FromSeconds(5)));
        Assert.Equal(0.95, viewer.LastCursor!.Value.Y, 5); // (60 + 1080) / 1200
        Assert.Single(viewer.Shapes);

        // 码率：请求后不乐观改值，等 bitrate_state
        int changes = 0;
        client.StateChanged += () => Interlocked.Increment(ref changes);
        await client.SetBitrateAsync(-1); // 不合法，不发送
        await client.SetBitrateAsync(20);
        // 客户端先赋值 BitrateMbps 再触发 StateChanged：两者都要等，否则负载高时会在两步之间检查
        Assert.True(await TestWait.UntilAsync(() => client.BitrateMbps == 20 && Volatile.Read(ref changes) > 0, TimeSpan.FromSeconds(5)),
            $"码率 {client.BitrateMbps}，状态变化 {Volatile.Read(ref changes)} 次");
        Assert.Equal(20, server.BitrateMbps);

        // 主动断开：恢复默认光标，不触发 Disconnected
        string? reason = null;
        client.Disconnected += r => reason = r;
        await client.DisconnectAsync();
        Assert.True(viewer.CursorReset);
        Assert.False(client.IsConnected);
        await Task.Delay(200);
        Assert.Null(reason);
    }

    [Fact]
    public async Task Client_HardwareDecoderKeepsFailing_RebuildsThreeTimes_ThenDisconnects()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);

        var viewer = new FakeViewer { DecoderAlwaysFaulted = true };
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += r => disconnected.TrySetResult(r);
        await client.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value, "127.0.0.1", "peer");

        Assert.Equal(ScreenShareProtocol.HardwareDecodeFailedMessage, await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        // 初次创建 + 3 次重建，没有软件回退（码流尺寸从 welcome 的 1920x1080 变为 video_config 的 1920x1200 时
        // 可能多重建一次，那一次不算故障）
        Assert.InRange(viewer.DecodersCreated, 1 + ScreenShareClient.MaxDecoderRebuilds, 2 + ScreenShareClient.MaxDecoderRebuilds);
        Assert.False(client.IsConnected);
        Assert.True(await TestWait.UntilAsync(() => server.ActiveViewerCount == 0, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Client_ShowsMessage_WhenSharerSendsErrorOrCloses()
    {
        var (port, sharer) = FakeSharer(
            _ => JsonSerializer.Serialize(new { type = "welcome", session_id = "x", width = 1280, height = 720, fps = 30, codec = "hevc", proto = 2, bitrate_mbps = 12 }),
            afterWelcome: JsonSerializer.Serialize(new { type = "error", message = "共享端出错了" }));
        await using var client = new ScreenShareClient(new FakeViewer(), new NullAudioPlayer()) { BufferSeconds = 0 };
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += r => disconnected.TrySetResult(r);
        await client.ConnectAsync("127.0.0.1", port, null, "x");
        Assert.Equal(12, client.BitrateMbps);
        Assert.Equal("共享端出错了", await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await sharer;

        // 对方直接关闭连接
        var (port2, sharer2) = FakeSharer(_ => JsonSerializer.Serialize(new { type = "welcome", width = 1280, height = 720, fps = 30, codec = "hevc", proto = 2 }), afterWelcome: null);
        await using var client2 = new ScreenShareClient(new FakeViewer(), new NullAudioPlayer()) { BufferSeconds = 0 };
        var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client2.Disconnected += r => closed.TrySetResult(r);
        await client2.ConnectAsync("127.0.0.1", port2, null, "x");
        Assert.Equal(ScreenShareProtocol.RemoteClosedMessage, await closed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await sharer2;
    }

    // ---------------- 界面 ----------------

    [Fact]
    public void Ui_ViewerToolbar_HasBitrateInput_ControlHint_AndPopoutOnlyWhenSupported()
    {
        var schema = ScreenShareUi.BuildViewerSchema(supportsPopout: true, bitrateMbps: 12);
        var toolbar = Assert.Single(schema.Sections, s => s.Id == "toolbar");
        Assert.True(toolbar.Compact);
        var bitrate = Assert.Single(toolbar.Items, i => i.Key == "bitrate");
        Assert.Equal(("number", "码率（Mbps）"), (bitrate.Type, bitrate.Label));
        Assert.Equal((1.0, 99.0, 1.0, "Mbps"), (bitrate.Min!.Value, bitrate.Max!.Value, bitrate.Step!.Value, bitrate.Unit));
        Assert.Equal(12, bitrate.Value!.Value.GetInt32());
        Assert.Null(bitrate.Options);
        Assert.Equal(VideoBitrates.AutoStart, ScreenShareUi.BuildViewerSchema(supportsPopout: false, bitrateMbps: 0).Sections[0].Items.Single(i => i.Key == "bitrate").Value!.Value.GetInt32());
        // 直播缓存：紧跟码率，默认 1 秒
        var buffer = Assert.Single(toolbar.Items, i => i.Key == "buffer");
        Assert.Equal(("select", "缓存"), (buffer.Type, buffer.Label));
        Assert.Equal(1, buffer.Value!.Value.GetInt32());
        Assert.Equal(["缓存 0s", "缓存 1s", "缓存 2s", "缓存 3s", "缓存 5s"], buffer.Options!.Select(o => o.Label));
        Assert.Equal([0, 1, 2, 3, 5], buffer.Options!.Select(o => o.Value.GetInt32()));
        Assert.Equal(toolbar.Items.IndexOf(bitrate) + 1, toolbar.Items.IndexOf(buffer));
        Assert.Equal(5, ScreenShareUi.BuildViewerSchema(false, 8, bufferSeconds: 5).Sections[0].Items.Single(i => i.Key == "buffer").Value!.Value.GetInt32());
        Assert.Equal("使用主控端鼠标：跟手性更好，部分软件或游戏不兼容。", Assert.Single(toolbar.Items, i => i.Key == "control_hint").Value!.Value.GetString());
        Assert.Equal("独立窗口", Assert.Single(toolbar.Items, i => i.Key == "btn_popout").Label);
        // 远控说明紧挨在远控按钮之前（紧凑工具栏里说明在左、按钮在右）
        var keys = toolbar.Items.Select(i => i.Key).ToList();
        Assert.True(keys.IndexOf("btn_control") < keys.IndexOf("btn_popout") && keys.IndexOf("btn_popout") < keys.IndexOf("btn_disconnect"));
        Assert.Single(schema.Sections, s => s.Items.Any(i => i.Type == "viewport"));

        var noPopout = ScreenShareUi.BuildViewerSchema(supportsPopout: false, bitrateMbps: 5);
        Assert.DoesNotContain(noPopout.Sections.SelectMany(s => s.Items), i => i.Key == "btn_popout");
        Assert.Equal(VideoBitrates.Default, noPopout.Sections[0].Items.Single(i => i.Key == "bitrate").Value!.Value.GetInt32());

        Assert.Equal("收回到页面", ScreenShareUi.PopoutButtonLabel(true));
        Assert.Equal("独立窗口", ScreenShareUi.PopoutButtonLabel(false));
    }

    [Fact]
    public void Ui_SharingStatus_ShowsSizeBitrateViewersAndHardwareEncoder()
    {
        Assert.Equal("共享中 · 1920x1080@30fps · 8 Mbps · 观众 2 人 · H.265 硬件编码",
            ScreenShareUi.SharingStatus(1, new VideoEncoderInfo(1920, 1080), 30, 8, 2));
        Assert.Equal("共享中 · 2 个虚拟网络在线 · 16 Mbps · 观众 0 人",
            ScreenShareUi.SharingStatus(2, null, 60, 16, 0));
    }

    [Fact]
    public void Ui_CapabilityEntries_ExplainSharingAndViewingSeparately()
    {
        // 都正常时不显示“本机能力”
        Assert.Empty(ScreenShareUi.CapabilityEntries(ScreenShareCapabilities.Full));

        // 有问题时每项一行：取原因第一句，去掉重复的结论
        var none = ScreenShareUi.CapabilityEntries(new ScreenShareCapabilities
        {
            CanView = false,
            ScreenShareHint = VideoEncoderPolicy.NoAnyEncoderMessage + "未找到显卡的硬件编码器。",
            ViewHint = ScreenShareProtocol.NoDecoderMessage + "\n请安装显卡驱动。"
        });
        Assert.Equal(["共享", "观看"], none.Select(e => e["label"]));
        Assert.Equal("无法共享：本机没有可用的 H.265 / H.264 硬件编码器，也无法使用 H.264 软件编码", none[0]["value"]);
        Assert.Equal("无法观看：本机不支持 H.265 / H.264 解码（硬件与软件均不可用）", none[1]["value"]);
        Assert.All(none, e => Assert.DoesNotContain('\n', e["value"]));

        // 只能用 H.264 时注明
        var h264Only = ScreenShareUi.CapabilityEntries(ScreenShareCapabilities.Full with
        {
            EncodeCodecs = [VideoCodec.H264],
            DecodeCodecs = [VideoCodec.H264]
        });
        Assert.Equal(["仅支持 H.264 硬件编码（画质略低）", "仅支持 H.264 硬件解码"], h264Only.Select(e => e["value"]));
    }

    // ---------------- 辅助 ----------------

    private static async Task<RemoteCursorState> ReadCursorAsync(TestViewer viewer, List<string>? skippedShapes = null, Func<RemoteCursorState, bool>? until = null)
    {
        while (true)
        {
            var line = await viewer.ReadLineAsync();
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string? type = root.GetProperty("type").GetString();
            if (type == "cursor_shape")
            {
                skippedShapes?.Add(line);
                continue;
            }
            if (type != "cursor") continue;
            var state = new RemoteCursorState(
                root.GetProperty("visible").GetBoolean(),
                root.GetProperty("x").GetDouble(),
                root.GetProperty("y").GetDouble(),
                root.GetProperty("shape_id").GetInt64());
            if (until is null || until(state)) return state;
        }
    }

    /// <summary>只握手一次的假共享端：读 hello、回 <paramref name="reply"/>，可再发一行后关闭。</summary>
    private static (int Port, Task Done) FakeSharer(Func<JsonDocument, string> reply, string? afterWelcome = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var done = Task.Run(async () =>
        {
            try
            {
                using var tcp = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var stream = tcp.GetStream();
                var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
                var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var hello = JsonDocument.Parse((await reader.ReadLineAsync())!);
                Assert.Equal("hello", hello.RootElement.GetProperty("type").GetString());
                await writer.WriteLineAsync(reply(hello));
                if (afterWelcome is not null)
                {
                    await Task.Delay(200);
                    await writer.WriteLineAsync(afterWelcome);
                }
                await Task.Delay(300);
            }
            finally
            {
                listener.Stop();
            }
        });
        return (port, done);
    }

    /// <summary>可控的光标来源：形状按 ShapeKey 生成 12x20、热点 (2, 3) 的位图。</summary>
    private sealed class FakeCursorSource : ICursorSource
    {
        public const long NoShapeKey = 0xDEAD;
        private readonly object _lock = new();
        private CursorSample? _sample;

        public void Set(CursorSample? sample)
        {
            lock (_lock) _sample = sample;
        }

        public CursorSample? Sample(VideoCaptureTarget target)
        {
            Assert.False(target.IsWindow);
            lock (_lock) return _sample;
        }

        public CursorShapeImage? GetShape(long shapeKey) => shapeKey == NoShapeKey ? null : ShapeFor(shapeKey);

        public static CursorShapeImage ShapeFor(long key)
        {
            var px = new byte[12 * 20 * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i] = (byte)key;
                px[i + 1] = (byte)(i / 4);
                px[i + 2] = 200;
                px[i + 3] = (byte)(i % 3 == 0 ? 255 : 90);
            }
            return new CursorShapeImage(12, 20, 2, 3, px);
        }
    }

    /// <summary>记录调用的观看端：硬件解码器按需“出帧”或一直故障。</summary>
    private sealed class FakeViewer : IVideoViewer
    {
        private readonly List<RemoteCursorShape> _shapes = [];
        private int _decoded;
        private int _created;
        private RemoteCursorState? _last;

        public bool HardwareDecoding { get; init; } = true;
        public bool DecoderAlwaysFaulted { get; init; }
        public bool ControlEnabled { get; set; }
        public bool UpdatedWithUnknownCursor { get; private set; }
        public bool CursorReset { get; private set; }
        public int DecodedFrames => Volatile.Read(ref _decoded);
        public int DecodersCreated => Volatile.Read(ref _created);

        public RemoteCursorState? LastCursor
        {
            get
            {
                lock (_shapes) return _last;
            }
        }

        public List<RemoteCursorShape> Shapes
        {
            get
            {
                lock (_shapes) return [.. _shapes];
            }
        }

        public event Action<double, double, uint, int>? MouseEvent { add { } remove { } }
        public event Action<ushort, bool, bool>? KeyEvent { add { } remove { } }
        public event Action? ControlEscapePressed { add { } remove { } }
        public event Action? DoubleClicked { add { } remove { } }

        public void Resize(int width, int height, bool visible)
        {
        }

        public void SetCursorShape(RemoteCursorShape shape)
        {
            lock (_shapes) _shapes.Add(shape);
        }

        public void UpdateCursor(RemoteCursorState? state)
        {
            lock (_shapes)
            {
                if (state is null) UpdatedWithUnknownCursor = true;
                _last = state;
            }
        }

        public void ResetCursor() => CursorReset = true;

        public bool SupportsHardwareDecoding() => HardwareDecoding;

        public IVideoDecoder? CreateDecoder(int width, int height)
        {
            Interlocked.Increment(ref _created);
            return new FakeDecoder(this, DecoderAlwaysFaulted);
        }

        public void Dispose()
        {
        }

        private sealed class FakeDecoder(FakeViewer owner, bool faulted) : IVideoDecoder
        {
            public bool IsFaulted => faulted;

            public int Decode(byte[] annexB, long ptsHns)
            {
                if (faulted) return 0;
                Assert.Equal(0x26, annexB[4]); // H.265 IDR（桩共享端的数据）
                Interlocked.Increment(ref owner._decoded);
                return 1;
            }

            public void Dispose()
            {
            }
        }
    }
}
