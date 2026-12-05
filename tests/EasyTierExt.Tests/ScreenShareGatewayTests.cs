using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 屏幕共享接入统一端口网关（65000）：hello 的 udp_channel 协议字段、共享端经网关 TCP 接入并经网关 UDP 频道发送媒体、
/// 观看端经网关握手并从 UDP 频道收到画面，以及频道名无效 / 共享端没有网关时回退到旧的 udp_port。
/// 两个假节点（127.0.0.1 共享端、127.0.0.2 观看端）用 <see cref="GatewayTestNode"/>，插件 ID 取 screen-share。
/// </summary>
public class ScreenShareGatewayTests
{
    // ---------------- 协议 ----------------

    [Fact]
    public void Hello_UdpChannel_IsSerializedOnlyWhenSet()
    {
        var withChannel = JsonSerializer.Serialize(new ControlMsg
        {
            Type = ScreenShareProtocol.Types.Hello, UdpPort = 0, UdpChannel = "screen-share.v0a1b2c3d", Proto = ScreenShareProtocol.Version
        });
        using (var doc = JsonDocument.Parse(withChannel))
        {
            Assert.Equal("screen-share.v0a1b2c3d", doc.RootElement.GetProperty("udp_channel").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("udp_port").GetInt32());
        }

        var legacy = JsonSerializer.Serialize(new ControlMsg { Type = ScreenShareProtocol.Types.Hello, UdpPort = 5000 });
        Assert.DoesNotContain("udp_channel", legacy);

        // 旧版观众的 hello（没有该字段）反序列化为 null；新字段被旧版忽略（旧版只读 udp_port）
        Assert.Null(JsonSerializer.Deserialize<ControlMsg>(legacy)!.UdpChannel);
        Assert.Equal("screen-share.vab", JsonSerializer.Deserialize<ControlMsg>("{\"type\":\"hello\",\"udp_channel\":\"screen-share.vab\"}")!.UdpChannel);
    }

    [Theory]
    [InlineData("screen-share.v0a1b2c3d", true)]
    [InlineData("screen-share.x", true)]
    [InlineData("screen-share.", false)] // 只有前缀
    [InlineData("screen-share", false)] // 服务名本身不是观看端频道
    [InlineData("clipboard-share.v1", false)] // 别的插件的频道
    [InlineData("host.discovery", false)]
    [InlineData("screen-share.V1", false)] // 非小写
    [InlineData("screen-share.v1 x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidViewerChannel_RequiresScreenSharePrefixAndGatewayNameRules(string? channel, bool expected)
    {
        Assert.Equal(expected, ScreenShareProtocol.IsValidViewerChannel(channel));
        if (expected) Assert.True(PortGatewayProtocol.IsValidServiceName(channel));
    }

    [Fact]
    public void IsValidViewerChannel_RejectsOverlongNames()
    {
        Assert.False(ScreenShareProtocol.IsValidViewerChannel("screen-share." + new string('a', PortGatewayProtocol.MaxServiceNameLength)));
    }

    // ---------------- 端到端：共享端 + 观看端经两个网关节点 ----------------

    [Fact]
    public async Task Viewer_HandshakesThroughGatewayTcp_AndReceivesMediaThroughGatewayUdpChannel()
    {
        int port = GatewayTestNode.FreePort();
        await using var sharerNode = new GatewayTestNode("127.0.0.1", port, "screen-share");
        await using var viewerNode = new GatewayTestNode("127.0.0.2", port, "screen-share");

        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0);
        await server.StartGatewayAsync(sharerNode.Registrar);
        Assert.True(server.GatewayTcpActive);
        Assert.True(server.GatewayUdpActive);
        Assert.True(sharerNode.Gateway.HasService("screen-share"));
        server.Start(["127.0.0.1"]);

        var viewer = new GatewayFakeViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { GatewayRegistrar = viewerNode.Registrar };
        string? reason = null;
        client.Disconnected += r => reason = r;

        // 观看端连的是共享端的网关端口，UDP 完全走频道（没有旧的 udp_port）
        await client.ConnectAsync("127.0.0.1", port, "127.0.0.2", "gateway", decodeCodecs: [ScreenShare.Media.VideoCodec.Hevc], viaGateway: true)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(client.IsConnected);
        Assert.True(await TestWait.UntilAsync(() => server.ActiveViewerCount == 1, TimeSpan.FromSeconds(5)));

        Assert.True(await TestWait.UntilAsync(() => viewer.DecodedFrames >= 3, TimeSpan.FromSeconds(10)), $"只解出 {viewer.DecodedFrames} 帧（媒体没有经网关 UDP 到达）");
        Assert.Null(reason);

        // 断开后观看端释放自己的频道登记
        await client.DisconnectAsync();
        Assert.True(await TestWait.UntilAsync(() => server.ActiveViewerCount == 0, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Server_GatewayAndLegacyViewers_CanWatchTheSameShare()
    {
        int port = GatewayTestNode.FreePort();
        await using var sharerNode = new GatewayTestNode("127.0.0.1", port, "screen-share");
        await using var viewerNode = new GatewayTestNode("127.0.0.2", port, "screen-share");

        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0);
        await server.StartGatewayAsync(sharerNode.Registrar);
        server.Start(["127.0.0.1"]);
        Assert.True(await TestWait.UntilAsync(() => server.BoundControlPort is not null, TimeSpan.FromSeconds(5)), "过渡期应仍监听旧端口");

        var gwViewer = new GatewayFakeViewer();
        await using var gw = new ScreenShareClient(gwViewer, new NullAudioPlayer()) { GatewayRegistrar = viewerNode.Registrar };
        await gw.ConnectAsync("127.0.0.1", port, "127.0.0.2", "gw", decodeCodecs: [ScreenShare.Media.VideoCodec.Hevc], viaGateway: true);

        // 旧版观众：旧端口 + 自己的 UDP 端口
        var legacyViewer = new GatewayFakeViewer();
        await using var legacy = new ScreenShareClient(legacyViewer, new NullAudioPlayer());
        await legacy.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value, "127.0.0.1", "legacy", decodeCodecs: [ScreenShare.Media.VideoCodec.Hevc]);

        Assert.True(await TestWait.UntilAsync(() => gwViewer.DecodedFrames >= 2 && legacyViewer.DecodedFrames >= 2, TimeSpan.FromSeconds(10)),
            $"网关观众 {gwViewer.DecodedFrames} 帧，旧版观众 {legacyViewer.DecodedFrames} 帧");
    }

    // ---------------- 回退：频道名无效 / 共享端没有网关 ----------------

    [Theory]
    [InlineData(true, "clipboard-share.v1")] // 共享端有网关，但频道名不属于屏幕共享
    [InlineData(false, "screen-share.vabcdef01")] // 共享端没有网关
    public async Task Server_FallsBackToLegacyUdpPort_WhenChannelUnusable(bool serverHasGateway, string channel)
    {
        int port = GatewayTestNode.FreePort();
        await using var sharerNode = new GatewayTestNode("127.0.0.1", port, "screen-share");
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0);
        if (serverHasGateway) await server.StartGatewayAsync(sharerNode.Registrar);
        server.Start(["127.0.0.1"]);

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        await using var viewer = await TestViewer.ConnectAsync(server, new
        {
            type = "hello", viewer_name = "t", udp_port = udpPort, udp_channel = channel, proto = ScreenShareProtocol.Version
        });
        await viewer.ReadAsync("welcome");

        var got = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(got.Buffer.Length > 15 && got.Buffer[0] == 0x45 && got.Buffer[1] == 0x54, "应从旧的 UDP 路径收到媒体包");
    }

    // ---------------- 辅助 ----------------

    /// <summary>每个“解码”出一帧就计数的观看端（桩共享端只发 H.265 IDR）。</summary>
    private sealed class GatewayFakeViewer : IVideoViewer
    {
        private int _decoded;

        public int DecodedFrames => Volatile.Read(ref _decoded);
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

        public bool SupportsHardwareDecoding() => true;

        public IVideoDecoder? CreateDecoder(int width, int height) => new Decoder(this);

        public void Dispose()
        {
        }

        private sealed class Decoder(GatewayFakeViewer owner) : IVideoDecoder
        {
            public bool IsFaulted => false;

            public int Decode(byte[] annexB, long ptsHns)
            {
                Interlocked.Increment(ref owner._decoded);
                return 1;
            }

            public void Dispose()
            {
            }
        }
    }
}
