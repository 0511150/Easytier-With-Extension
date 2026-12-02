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
/// H.265 首选、H.264 备用：码流辅助判断、整场格式选择（纯函数）、共享端按观众协商 / 恢复 / 编码器故障时换格式，
/// 以及观看端跟随格式变化换解码器并提示。
/// </summary>
public class ScreenShareCodecNegotiationTests
{
    private static readonly VideoCodec[] Both = [VideoCodec.Hevc, VideoCodec.H264];
    private static readonly VideoCodec[] HevcOnly = [VideoCodec.Hevc];
    private static readonly VideoCodec[] H264Only = [VideoCodec.H264];

    // ---------------- 码流与线路 ----------------

    [Fact]
    public void H264_KeyFrameAndParameterSets()
    {
        byte[] idr = [0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE, 0, 0, 1, 0x65, 0x88];
        byte[] pFrame = [0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, 0x41, 0x9A];
        Assert.True(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, idr));
        Assert.True(VideoCodecs.ContainsParameterSets(VideoCodec.H264, idr));
        Assert.False(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, pFrame));
        Assert.False(VideoCodecs.ContainsParameterSets(VideoCodec.H264, pFrame));
        // 同一段数据按 H.265 解读不是关键帧：两种格式不能混用判断
        Assert.False(VideoCodecs.ContainsKeyFrame(VideoCodec.Hevc, idr));
        Assert.True(VideoCodecs.ContainsKeyFrame(VideoCodec.Hevc, [0, 0, 0, 1, 0x26, 0x01, 0xAF]));
    }

    [Fact]
    public void WireNamesPacketTypesAndDecoderLists()
    {
        Assert.Equal(("hevc", "h264"), (VideoCodecs.WireName(VideoCodec.Hevc), VideoCodecs.WireName(VideoCodec.H264)));
        Assert.Equal((0x03, 0x04), ((int)VideoCodecs.PacketType(VideoCodec.Hevc), (int)VideoCodecs.PacketType(VideoCodec.H264)));
        Assert.True(VideoCodecs.TryParseWire(null, out var c) && c == VideoCodec.Hevc); // 2.0.0 的 welcome 恒为 hevc
        Assert.True(VideoCodecs.TryParseWire("H264", out c) && c == VideoCodec.H264);
        Assert.False(VideoCodecs.TryParseWire("av1", out _));
        Assert.True(VideoCodecs.TryFromPacketType(0x04, out c) && c == VideoCodec.H264);
        Assert.False(VideoCodecs.TryFromPacketType(0x01, out _)); // 1.x 的 H.264 包类型不认
        Assert.False(VideoCodecs.TryFromPacketType(VideoCodecs.AudioPacketType, out _));

        Assert.Equal(HevcOnly, VideoCodecs.ParseWireList(null)); // 2.0.0 观看端不带 decoders
        Assert.Equal(Both, VideoCodecs.ParseWireList(["h264", "hevc", "av1", "h264"]));
        Assert.Empty(VideoCodecs.ParseWireList([]));
        Assert.Equal(["hevc", "h264"], VideoCodecs.ToWireList([VideoCodec.H264, VideoCodec.Hevc]));
    }

    // ---------------- 整场格式选择 ----------------

    [Fact]
    public void Choose_PrefersHevc_FallsBackToH264_OrNone()
    {
        Assert.Equal(VideoCodec.Hevc, VideoCodecNegotiation.Choose(Both, []));
        Assert.Equal(VideoCodec.H264, VideoCodecNegotiation.Choose(H264Only, []));
        Assert.Equal(VideoCodec.Hevc, VideoCodecNegotiation.Choose(Both, [Both, HevcOnly]));
        Assert.Equal(VideoCodec.H264, VideoCodecNegotiation.Choose(Both, [Both, H264Only]));
        Assert.Null(VideoCodecNegotiation.Choose(Both, [HevcOnly, H264Only]));
        Assert.Null(VideoCodecNegotiation.Choose(HevcOnly, [H264Only]));
        Assert.Null(VideoCodecNegotiation.Choose([], []));
    }

    [Fact]
    public void Notes_ExplainWhyH264IsUsed()
    {
        Assert.Null(VideoCodecNegotiation.Note(VideoCodec.Hevc, Both, []));
        Assert.Contains("共享端没有可用的 H.265 硬件编码器", VideoCodecNegotiation.Note(VideoCodec.H264, H264Only, []));
        Assert.Contains("硬件编码器无法使用", VideoCodecNegotiation.Note(VideoCodec.H264, Both, [], encoderFailed: true));
        string note = VideoCodecNegotiation.Note(VideoCodec.H264, Both,
            [new("甲", Both), new("乙", H264Only), new("丙", H264Only)])!;
        Assert.StartsWith("乙、丙 不支持 H.265 硬件解码，整场改用 H.264", note);
        Assert.Contains("等 4 位观看者", VideoCodecNegotiation.Note(VideoCodec.H264, Both,
            [new("a", H264Only), new("b", H264Only), new("c", H264Only), new("d", H264Only)]));
        Assert.Equal("已恢复 H.265。", VideoCodecNegotiation.RestoredNote(VideoCodec.Hevc));

        Assert.Contains("没有共同支持", VideoCodecNegotiation.RejectMessage(HevcOnly, H264Only, current: null));
        Assert.Contains("正在用 H.265 给其他观看者共享", VideoCodecNegotiation.RejectMessage(Both, H264Only, VideoCodec.Hevc));
        // 拒绝说明不再限定“硬件”（H.264 可以是软件编解码）
        Assert.DoesNotContain("硬件", VideoCodecNegotiation.RejectMessage(HevcOnly, H264Only, current: null));
        Assert.Equal("双方没有共同支持的视频格式：共享端能编码 H.265，本机能解码 H.264。",
            VideoCodecNegotiation.RejectMessage(HevcOnly, H264Only, current: null));
    }

    [Fact]
    public void Choose_PrefersHardwareHevc_EvenWhenH264IsSoftware_AndFallsBackToSoftwareH264()
    {
        // 线路上不区分软硬件：H.265（只有硬件）始终优先；H.264 软件编码只在 H.265 用不上时才会被选中
        Assert.Equal(VideoCodec.Hevc, VideoCodecNegotiation.Choose(Both, [Both, Both]));
        Assert.Equal(VideoCodec.H264, VideoCodecNegotiation.Choose(Both, [Both, H264Only]));
        Assert.Equal(VideoCodec.H264, VideoCodecNegotiation.Choose(H264Only, [Both]));
        // 只能软件编码 H.264 的共享端遇到只认 H.265 的 2.0.0 观看端（decoders 缺失）：没有共同格式
        Assert.Null(VideoCodecNegotiation.Choose(H264Only, [VideoCodecs.ParseWireList(null)]));
    }

    [Fact]
    public void Notes_SayWhenSharerEncodesH264InSoftware()
    {
        string onlySoftware = VideoCodecNegotiation.Note(VideoCodec.H264, H264Only, [], softwareEncodable: H264Only)!;
        Assert.Equal("共享端没有可用的 H.265 / H.264 硬件编码器，使用 H.264 软件编码（CPU 占用较高）。", onlySoftware);
        Assert.DoesNotContain('\n', onlySoftware);

        string forViewer = VideoCodecNegotiation.Note(VideoCodec.H264, Both, [new("甲", Both), new("乙", H264Only)], softwareEncodable: H264Only)!;
        Assert.Equal("乙 不支持 H.265 硬件解码，整场改用 H.264 软件编码（CPU 占用较高）。", forViewer);

        Assert.Equal("共享端的 H.265 硬件编码器无法使用，已改用 H.264 软件编码（CPU 占用较高）。",
            VideoCodecNegotiation.Note(VideoCodec.H264, Both, [], encoderFailed: true, softwareEncodable: H264Only));

        // H.264 有硬件编码器时措辞不变；H.265 时没有说明
        Assert.Equal("共享端没有可用的 H.265 硬件编码器，使用 H.264（同码率下画质略低）。", VideoCodecNegotiation.Note(VideoCodec.H264, H264Only, []));
        Assert.Null(VideoCodecNegotiation.Note(VideoCodec.Hevc, Both, [], softwareEncodable: H264Only));
    }

    [Fact]
    public async Task Server_SoftwareOnlyH264_CodecNoteSaysSoftware()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0)
        {
            EncodeCodecs = H264Only,
            SoftwareEncodeCodecs = H264Only
        };
        server.Start(["127.0.0.1"]);
        Assert.Equal(VideoCodec.H264, server.SessionCodec);
        Assert.Contains("H.264 软件编码（CPU 占用较高）", server.CodecNote);

        await using var a = await TestViewer.ConnectAsync(server, Hello("甲", "hevc", "h264"));
        using var w = JsonDocument.Parse(await a.ReadAsync("welcome"));
        Assert.Equal("h264", w.RootElement.GetProperty("codec").GetString());
        Assert.Contains("软件编码", w.RootElement.GetProperty("codec_note").GetString());
    }

    [Fact]
    public async Task Client_SoftwareH264Viewer_AdvertisesH264_AndLabelsSoftwareDecode()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false, CaptureSource = "fullscreen", TargetMonitorId = 1 },
            new StubScreenSharePlatform(), controlPort: 0) { EncodeCodecs = Both };
        server.Start(["127.0.0.1"]);

        // 本机不能硬解任何格式，但能软件解码 H.264：仍声明 h264，共享端整场改用 H.264
        var viewer = new CodecViewer(H264Only, softwareH264: true);
        Assert.Equal(H264Only, ScreenShareClient.ProbeDecodable(viewer));
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        await client.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value, "127.0.0.1", "peer");

        Assert.Equal(VideoCodec.H264, client.StreamCodec);
        Assert.True(await TestWait.UntilAsync(() => viewer.Decoded(VideoCodec.H264) >= 3, TimeSpan.FromSeconds(10)), "没有解出 H.264 帧");
        Assert.True(await TestWait.UntilAsync(() => client.RemoteLabel.Contains("H.264 软件解码"), TimeSpan.FromSeconds(5)), client.RemoteLabel);
        Assert.DoesNotContain("硬解", client.RemoteLabel.Split('\n')[0]);
    }

    // ---------------- 共享端 ----------------

    [Fact]
    public async Task Server_SwitchesWholeSessionToH264_ForViewerWithoutHevc_AndRestoresAfterItLeaves()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0) { EncodeCodecs = Both };
        server.Start(["127.0.0.1"]);
        Assert.Equal(VideoCodec.Hevc, server.SessionCodec);

        await using var a = await TestViewer.ConnectAsync(server, Hello("甲", "hevc", "h264"));
        using (var w = JsonDocument.Parse(await a.ReadAsync("welcome")))
        {
            Assert.Equal("hevc", w.RootElement.GetProperty("codec").GetString());
            Assert.False(w.RootElement.TryGetProperty("codec_note", out _));
        }
        string? changed = null;
        server.CodecChanged += n => changed = n;

        // 只能解 H.264 的观众加入：整场改用 H.264，在场观众收到带说明的 video_config，新观众的 welcome 也是 H.264
        var b = await TestViewer.ConnectAsync(server, Hello("乙", "h264"));
        using (var w = JsonDocument.Parse(await b.ReadAsync("welcome")))
        {
            Assert.Equal("h264", w.RootElement.GetProperty("codec").GetString());
            Assert.Contains("乙 不支持 H.265 硬件解码", w.RootElement.GetProperty("codec_note").GetString());
        }
        // 甲加入时可能先收到一条普通的 video_config（H.265），跳过它
        Assert.Contains("整场改用 H.264", await ReadVideoConfigWithCodecAsync(a, "h264"));
        Assert.Equal(VideoCodec.H264, server.SessionCodec);
        Assert.Contains("乙", server.CodecNote);
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer?.Codec == VideoCodec.H264, TimeSpan.FromSeconds(5)));
        Assert.True(await TestWait.UntilAsync(() => changed is not null, TimeSpan.FromSeconds(5)));
        Assert.Equal(VideoCodec.H264, server.CurrentEncoder?.Codec ?? VideoCodec.H264);

        // 乙离开：甲能解 H.265，恢复 H.265 并提示
        await b.DisposeAsync();
        string restored = await ReadVideoConfigWithCodecAsync(a, "hevc");
        Assert.Contains("已恢复 H.265", restored);
        Assert.True(await TestWait.UntilAsync(() => server.SessionCodec == VideoCodec.Hevc && server.CodecNote is null, TimeSpan.FromSeconds(5)));
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer?.Codec == VideoCodec.Hevc, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Server_RejectsViewer_WithNoCodecInCommonWithViewersPresent()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0) { EncodeCodecs = Both };
        server.Start(["127.0.0.1"]);

        // 2.0.0 观众（不带 decoders，只能解 H.265）在场
        await using var old = await TestViewer.ConnectAsync(server, new { type = "hello", viewer_name = "旧版", udp_port = 49999, proto = 2 });
        await old.ReadAsync("welcome");

        await using var h264 = await TestViewer.ConnectAsync(server, Hello("新", "h264"));
        using var err = JsonDocument.Parse(await h264.ReadLineAsync());
        Assert.Equal("error", err.RootElement.GetProperty("type").GetString());
        Assert.Contains("正在用 H.265", err.RootElement.GetProperty("message").GetString());
        Assert.Null(await h264.TryReadLineAsync());
        Assert.Equal(1, server.ActiveViewerCount);
        Assert.Equal(VideoCodec.Hevc, server.SessionCodec);
    }

    [Fact]
    public async Task Server_SharerWithoutHevcEncoder_UsesH264_AndRejectsHevcOnlyViewer()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0) { EncodeCodecs = H264Only };
        server.Start(["127.0.0.1"]);
        Assert.Equal(VideoCodec.H264, server.SessionCodec);
        Assert.Contains("共享端没有可用的 H.265 硬件编码器", server.CodecNote);

        await using var old = await TestViewer.ConnectAsync(server, new { type = "hello", viewer_name = "旧版", udp_port = 49999, proto = 2 });
        using var err = JsonDocument.Parse(await old.ReadLineAsync());
        Assert.Equal("error", err.RootElement.GetProperty("type").GetString());
        Assert.Contains("没有共同支持", err.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Server_HevcEncoderFails_SwitchesToH264_InsteadOfStoppingShare()
    {
        var platform = new StubScreenSharePlatform { FailingCodecs = [VideoCodec.Hevc] };
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0) { EncodeCodecs = Both };
        string? unavailable = null;
        server.CaptureUnavailable += m => unavailable = m;
        server.Start(["127.0.0.1"]);

        Assert.True(await TestWait.UntilAsync(() => server.SessionCodec == VideoCodec.H264, TimeSpan.FromSeconds(5)));
        Assert.Contains("硬件编码器无法使用", server.CodecNote);
        Assert.True(server.IsRunning);
        Assert.Null(unavailable);

        // 只能解 H.265 的观众此时加入：共享端已没有能用的 H.265 编码器，拒绝
        await using var old = await TestViewer.ConnectAsync(server, new { type = "hello", viewer_name = "旧版", udp_port = 49999, proto = 2 });
        using var err = JsonDocument.Parse(await old.ReadLineAsync());
        Assert.Equal("error", err.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Server_AllCodecsFail_StopsShareWithMessage()
    {
        var platform = new StubScreenSharePlatform { FailingCodecs = [VideoCodec.Hevc, VideoCodec.H264] };
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0) { EncodeCodecs = Both };
        string? unavailable = null;
        server.CaptureUnavailable += m => unavailable = m;
        server.Start(["127.0.0.1"]);
        Assert.True(await TestWait.UntilAsync(() => unavailable is not null, TimeSpan.FromSeconds(5)));
        Assert.Contains("H264", unavailable);
        lock (platform.RequestedCodecs) Assert.Equal(Both, platform.RequestedCodecs);
    }

    // ---------------- 观看端 ----------------

    [Fact]
    public async Task Client_H264OnlyViewer_DecodesH264_AndShowsNotice()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false, CaptureSource = "fullscreen", TargetMonitorId = 1 },
            new StubScreenSharePlatform(), controlPort: 0) { EncodeCodecs = Both };
        server.Start(["127.0.0.1"]);

        var viewer = new CodecViewer(H264Only);
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        await client.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value, "127.0.0.1", "peer");

        Assert.Equal(VideoCodec.H264, client.StreamCodec);
        Assert.Contains("H.264", client.CodecNotice);
        Assert.True(await TestWait.UntilAsync(() => viewer.Decoded(VideoCodec.H264) >= 5, TimeSpan.FromSeconds(10)), "没有解出 H.264 帧");
        Assert.Equal(0, viewer.Decoded(VideoCodec.Hevc));
        Assert.True(await TestWait.UntilAsync(() => client.RemoteLabel.Contains("H.264 硬解") && client.RemoteLabel.Contains("不支持 H.265 硬件解码"),
            TimeSpan.FromSeconds(5)), client.RemoteLabel);
    }

    [Fact]
    public async Task Client_FollowsSessionSwitch_ToH264AndBack()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false, CaptureSource = "fullscreen", TargetMonitorId = 1 },
            new StubScreenSharePlatform(), controlPort: 0) { EncodeCodecs = Both };
        server.Start(["127.0.0.1"]);

        var viewer = new CodecViewer(Both);
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        await client.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value, "127.0.0.1", "peer");
        Assert.Null(client.CodecNotice);
        Assert.True(await TestWait.UntilAsync(() => viewer.Decoded(VideoCodec.Hevc) >= 3, TimeSpan.FromSeconds(10)));

        // 另一位只能解 H.264 的观众加入：本端换成 H.264 解码器并提示原因
        var other = await TestViewer.ConnectAsync(server, Hello("乙", "h264"));
        await other.ReadAsync("welcome");
        Assert.True(await TestWait.UntilAsync(() => viewer.Decoded(VideoCodec.H264) >= 3, TimeSpan.FromSeconds(10)), "没有换成 H.264 解码");
        Assert.True(await TestWait.UntilAsync(() => client.CodecNotice?.Contains("乙 不支持 H.265 硬件解码") == true, TimeSpan.FromSeconds(5)), client.CodecNotice);
        Assert.Equal(VideoCodec.H264, client.StreamCodec);

        // 乙离开：恢复 H.265
        await other.DisposeAsync();
        int hevcBefore = viewer.Decoded(VideoCodec.Hevc);
        Assert.True(await TestWait.UntilAsync(() => viewer.Decoded(VideoCodec.Hevc) > hevcBefore + 2, TimeSpan.FromSeconds(10)), "没有恢复 H.265 解码");
        Assert.True(await TestWait.UntilAsync(() => client.CodecNotice == "已恢复 H.265。", TimeSpan.FromSeconds(5)), client.CodecNotice);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Client_H264OnlyViewer_RefusesOldHevcSharer_WithExplanation()
    {
        var (port, _) = FakeWelcomeSharer(new { type = "welcome", session_id = "s", width = 1920, height = 1080, fps = 30, codec = "hevc", proto = 2 });
        await using var client = new ScreenShareClient(new CodecViewer(H264Only), new NullAudioPlayer()) { BufferSeconds = 0 };
        var ex = await Assert.ThrowsAsync<ScreenShareConnectException>(() => client.ConnectAsync("127.0.0.1", port, null, "old"));
        Assert.Equal(ScreenShareProtocol.SharerCodecUnsupportedMessage(VideoCodec.Hevc), ex.Message);
        Assert.Contains("2.0.1", ex.Message);
    }

    [Fact]
    public async Task Client_SendsDecodersInHello_AndRefusesWithoutAnyDecoder()
    {
        await using (var none = new ScreenShareClient(new CodecViewer([]), new NullAudioPlayer()) { BufferSeconds = 0 })
        {
            var ex = await Assert.ThrowsAsync<ScreenShareConnectException>(() => none.ConnectAsync("127.0.0.1", 1, null, "x"));
            Assert.Equal(ScreenShareProtocol.NoDecoderMessage, ex.Message);
        }

        string? hello = null;
        var (port, _) = FakeWelcomeSharer(new { type = "error", message = "bye" }, line => hello = line);
        await using var client = new ScreenShareClient(new CodecViewer(Both), new NullAudioPlayer()) { BufferSeconds = 0 };
        await Assert.ThrowsAsync<ScreenShareConnectException>(() => client.ConnectAsync("127.0.0.1", port, null, "x"));
        using var doc = JsonDocument.Parse(hello!);
        Assert.Equal(["hevc", "h264"], doc.RootElement.GetProperty("decoders").EnumerateArray().Select(e => e.GetString()));
    }

    // ---------------- 辅助 ----------------

    private static object Hello(string name, params string[] decoders) =>
        new { type = "hello", viewer_name = name, udp_port = 49999, proto = ScreenShareProtocol.Version, decoders };

    /// <summary>读到 codec 为 <paramref name="codec"/> 的 video_config，返回它的 codec_note。</summary>
    private static async Task<string> ReadVideoConfigWithCodecAsync(TestViewer viewer, string codec)
    {
        for (int i = 0; i < 20; i++)
        {
            using var doc = JsonDocument.Parse(await viewer.ReadAsync("video_config"));
            if (doc.RootElement.GetProperty("codec").GetString() == codec)
            {
                return doc.RootElement.TryGetProperty("codec_note", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            }
        }
        throw new Xunit.Sdk.XunitException($"没有收到 codec={codec} 的 video_config");
    }

    /// <summary>只回一行握手响应的假共享端。</summary>
    private static (int Port, Task Done) FakeWelcomeSharer(object reply, Action<string>? onHello = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var done = Task.Run(async () =>
        {
            try
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                var stream = tcp.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync();
                if (line is not null) onHello?.Invoke(line);
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply));
                await Task.Delay(500);
            }
            finally
            {
                listener.Stop();
            }
        });
        return (port, done);
    }

    /// <summary>按格式分别计数的假观看端；解码器检查帧的 NAL 类型与格式一致。</summary>
    /// <param name="softwareH264">H.264 只能软件解码（不算硬件解码，但仍声明能解 H.264，解码器 IsSoftware）。</param>
    private sealed class CodecViewer(IReadOnlyList<VideoCodec> decodable, bool softwareH264 = false) : IVideoViewer
    {
        private readonly int[] _decoded = new int[2];

        public int Decoded(VideoCodec codec) => Volatile.Read(ref _decoded[(int)codec]);

        public bool ControlEnabled { get; set; }

        public event Action<double, double, uint, int>? MouseEvent { add { } remove { } }
        public event Action<ushort, bool, bool>? KeyEvent { add { } remove { } }
        public event Action? ControlEscapePressed { add { } remove { } }
        public event Action? DoubleClicked { add { } remove { } }

        public void Resize(int width, int height, bool visible)
        {
        }

        public void SetCursorShape(RemoteCursorShape shape)
        {
        }

        public void UpdateCursor(RemoteCursorState? state)
        {
        }

        public void ResetCursor()
        {
        }

        public bool SupportsHardwareDecoding() => decodable.Contains(VideoCodec.Hevc);

        public IVideoDecoder? CreateDecoder(int width, int height) => CreateDecoder(VideoCodec.Hevc, width, height);

        public bool SupportsHardwareDecoding(VideoCodec codec) => decodable.Contains(codec) && !(softwareH264 && codec == VideoCodec.H264);

        public bool SupportsDecoding(VideoCodec codec) => decodable.Contains(codec);

        public IVideoDecoder? CreateDecoder(VideoCodec codec, int width, int height) =>
            decodable.Contains(codec) ? new Decoder(this, codec, softwareH264 && codec == VideoCodec.H264) : throw new InvalidOperationException($"不应创建 {codec} 解码器");

        public void Dispose()
        {
        }

        private sealed class Decoder(CodecViewer owner, VideoCodec codec, bool software) : IVideoDecoder
        {
            public bool IsSoftware => software;

            public bool IsFaulted => false;

            public int Decode(byte[] annexB, long ptsHns)
            {
                Assert.True(VideoCodecs.ContainsKeyFrame(codec, annexB), $"{codec} 解码器收到了别的格式的帧");
                Interlocked.Increment(ref owner._decoded[(int)codec]);
                return 1;
            }

            public void Dispose()
            {
            }
        }
    }
}
