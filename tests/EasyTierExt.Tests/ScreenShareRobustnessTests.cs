using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>
/// 屏幕共享 2.0 的健壮性回归测试：宿主通知按序处理、远控开关与输入互斥、退出 / 开始观看时独立窗口以宿主为准、丢包时等关键帧不算解码器故障、
/// 显卡不支持的码流直接说明原因、码率广播不被卡住的观众阻塞、编码器没换成码率时回报实际值、
/// 非故障重启失败时重试同一编码器、光标形状随画面缩放。
/// </summary>
public class ScreenShareRobustnessTests(ITestOutputHelper output)
{
    // ---------------- 宿主通知按到达顺序处理 ----------------

    [Fact]
    public void HostEvents_InputSizeAndPopout_AreOrdered()
    {
        Assert.Contains(IpcMethods.EventViewportInput, ScreenShareHostEvents.Ordered);
        Assert.Contains(IpcMethods.EventViewportChanged, ScreenShareHostEvents.Ordered);
        Assert.Contains(IpcMethods.EventViewportPopoutChanged, ScreenShareHostEvents.Ordered);
        // 页面操作等其他通知仍并发处理（处理函数里会等待请求响应）
        Assert.DoesNotContain(IpcMethods.EventUiAction, ScreenShareHostEvents.Ordered);
    }

    [Fact]
    public async Task HostEvents_ViewportInputAndSize_ArriveInOrder_EvenWhenHandlersTakeVaryingTime()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var pluginTcp = new TcpClient();
        await pluginTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var hostTcp = await listener.AcceptTcpClientAsync();

        const int count = 300;
        var seen = new List<int>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var random = new Random(7);
        await using var plugin = new JsonRpcPipeConnection(pluginTcp.GetStream());
        plugin.Start(null, (method, @params) =>
        {
            int seq = method == IpcMethods.EventViewportInput
                ? (int)@params!.Value.Deserialize<EventViewportInputParams>(IpcJsonContext.Options)!.X
                : @params!.Value.Deserialize<EventViewportChangedParams>(IpcJsonContext.Options)!.Width;
            int delay;
            lock (random) delay = random.Next(3);
            if (delay > 0) Thread.Sleep(delay);
            lock (seen)
            {
                seen.Add(seq);
                if (seen.Count == count) done.TrySetResult();
            }
            return Task.CompletedTask;
        }, ScreenShareHostEvents.Ordered);

        await using var host = new JsonRpcPipeConnection(hostTcp.GetStream());
        host.Start(null, null);
        for (int i = 0; i < count; i++)
        {
            if (i % 3 == 0)
            {
                await host.SendNotificationAsync(IpcMethods.EventViewportChanged, new EventViewportChangedParams { MenuId = "main", Visible = true, Width = i, Height = 1 });
            }
            else
            {
                await host.SendNotificationAsync(IpcMethods.EventViewportInput, new EventViewportInputParams { MenuId = "main", Kind = ViewportInputKinds.KeyDown, X = i, ScanCode = 0x1E });
            }
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        lock (seen) Assert.Equal(Enumerable.Range(0, count), seen);
    }

    // ---------------- 远控开关与输入互斥（shared_memory 呈现面） ----------------

    [Fact]
    public async Task Presenter_DisablingControlWhileInputArrives_ReleasesKeys_AndNothingLeaksAfterwards()
    {
        for (int round = 0; round < 50; round++)
        {
            using var presenter = new SharedMemoryViewportPresenter(new NullChannel(), TempDir());
            var events = new List<(ushort Scan, bool Up)>();
            int afterDisable = -1;
            presenter.KeyEvent += (scan, _, up) =>
            {
                lock (events) events.Add((scan, up));
            };
            presenter.ControlEnabled = true;

            using var stop = new ManualResetEventSlim();
            var typing = Task.Run(() =>
            {
                ushort scan = 0x10;
                while (!stop.IsSet)
                {
                    presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = scan });
                    scan = scan == 0x19 ? (ushort)0x10 : (ushort)(scan + 1);
                }
            });
            Thread.Sleep(2);
            presenter.ControlEnabled = false;
            lock (events) afterDisable = events.Count;
            Thread.Sleep(2);
            stop.Set();
            await typing.WaitAsync(TimeSpan.FromSeconds(5));

            lock (events)
            {
                // 关闭远控之后不再有任何按键发出
                Assert.Equal(afterDisable, events.Count);
                // 每个按下过的键最后都是抬起
                foreach (var group in events.GroupBy(e => e.Scan))
                {
                    Assert.True(group.Last().Up, $"第 {round} 轮：键 0x{group.Key:X2} 关闭远控后仍处于按下状态");
                }
            }
        }
    }

    // ---------------- 观看端独立窗口：退出 / 开始观看时以宿主为准 ----------------

    [Fact]
    public async Task Popout_ExitWhilePopoutRequestInFlight_HostProcessesInOrder_EndsRetracted()
    {
        var host = new FakePopoutHost { Hold = true };
        bool inViewer = true;
        var state = host.Attach(() => inViewer);

        // 双击画面（弹出请求已发出、宿主还没处理），紧接着点“断开并返回”
        var toggle = state.ToggleAsync("屏幕共享 - a");
        var exit = state.ExitAsync(() => inViewer = false);
        Assert.False(state.PoppedOut);
        Assert.Equal(new[] { true, false }, host.Requested); // 本地仍是“未弹出”，退出时照样发收回

        host.ProcessAll();
        await exit.WaitAsync(TimeSpan.FromSeconds(5));
        await toggle.WaitAsync(TimeSpan.FromSeconds(5));
        host.ProcessAll();

        Assert.False(host.PoppedOut);
        Assert.False(state.PoppedOut);
    }

    [Fact]
    public async Task Popout_ExitWhilePopoutRequestInFlight_HostPopsOutAfterTheRetract_RetractsAgain()
    {
        var host = new FakePopoutHost { Hold = true };
        bool inViewer = true;
        var state = host.Attach(() => inViewer);

        var toggle = state.ToggleAsync("屏幕共享 - a");
        var exit = state.ExitAsync(() => inViewer = false);
        // 宿主先处理收回（本来没弹出：返回 false、不发通知），退出流程结束
        host.Process(1);
        await exit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(inViewer);

        // 宿主随后才处理弹出请求：通知到达时已退出观看，立即收回
        host.Process(0);
        await toggle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await TestWait.UntilAsync(() =>
        {
            host.ProcessAll();
            return !host.PoppedOut && !state.PoppedOut;
        }, TimeSpan.FromSeconds(5)), "独立窗口没有被收回");
        Assert.Equal(new[] { true, false, false }, host.Requested);
    }

    [Fact]
    public async Task Popout_StartWatching_RetractsALeftoverWindow_EvenThoughLocalStateSaysRetracted()
    {
        // 上次观看留下了独立窗口（如收回请求失败），本地状态却是“未弹出”
        var host = new FakePopoutHost { PoppedOut = true };
        var state = host.Attach(() => true);
        Assert.False(state.PoppedOut);

        await state.RetractAsync();
        Assert.False(host.PoppedOut);
        Assert.False(state.PoppedOut);

        // 之后的切换按宿主的实际状态进行
        await state.ToggleAsync("屏幕共享 - b");
        Assert.True(host.PoppedOut);
        Assert.True(state.PoppedOut);
        Assert.Equal(new[] { false, true }, host.Requested);
        Assert.Equal("屏幕共享 - b", host.LastTitle);
    }

    [Fact]
    public async Task Popout_FailedRequests_AndUnsupportedHost()
    {
        var failing = new ViewerPopoutState(() => true, (_, _) => Task.FromException<bool?>(new IOException("pipe")));
        failing.OnHostChanged(true, inViewerMode: true);
        await failing.ToggleAsync("t");
        Assert.True(failing.PoppedOut); // 切换失败：保持原状态
        await failing.RetractAsync();
        Assert.False(failing.PoppedOut); // 收回失败：按已收回处理

        int sent = 0;
        var unsupported = new ViewerPopoutState(() => false, (_, _) =>
        {
            sent++;
            return Task.FromResult<bool?>(true);
        });
        await unsupported.ToggleAsync("t");
        await unsupported.ExitAsync(() => { });
        Assert.Equal(0, sent);
        Assert.False(unsupported.PoppedOut);
    }

    // ---------------- 关键帧判断 ----------------

    [Fact]
    public void ContainsKeyFrame_LooksAtTheFirstPictureNal()
    {
        byte[] idrWithParameterSets = [0, 0, 0, 1, 0x40, 0x01, 0x0C, 0, 0, 0, 1, 0x42, 0x01, 0x01, 0, 0, 1, 0x26, 0x01, 0xAF];
        byte[] cra = [0, 0, 1, 0x2A, 0x01, 0xAF];
        byte[] trailing = [0, 0, 0, 1, 0x46, 0x01, 0x50, 0, 0, 0, 1, 0x02, 0x01, 0xAF];
        byte[] parameterSetsOnly = [0, 0, 0, 1, 0x40, 0x01, 0x0C, 0, 0, 0, 1, 0x42, 0x01, 0x01];
        Assert.True(VideoCodecs.ContainsKeyFrame(idrWithParameterSets));
        Assert.True(VideoCodecs.ContainsKeyFrame(cra));
        Assert.False(VideoCodecs.ContainsKeyFrame(trailing));
        Assert.False(VideoCodecs.ContainsKeyFrame(parameterSetsOnly));
        Assert.False(VideoCodecs.ContainsKeyFrame([]));
    }

    // ---------------- 观看端：丢包等关键帧 / 解码器故障 / 不支持的码流 ----------------

    private static readonly byte[] IdrFrame = [0, 0, 0, 1, 0x40, 0x01, 0x0C, 0, 0, 0, 1, 0x26, 0x01, 0xAF];
    private static readonly byte[] PFrame = [0, 0, 0, 1, 0x02, 0x01, 0xAF];

    [Fact]
    public async Task Client_LongWaitForKeyFrame_IsNotADecoderFailure_AndRecoversWhenTheKeyFrameArrives()
    {
        await using var sharer = new UdpFakeSharer();
        var viewer = new KeyFrameAwareViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        string? reason = null;
        client.Disconnected += r => reason = r;
        var accept = sharer.AcceptAsync();
        await client.ConnectAsync("127.0.0.1", sharer.Port, "127.0.0.1", "lossy");
        await accept;

        // 关键帧一直收不全，只有 P 帧完整到达：5 秒、约 3000 帧（旧实现约 3.6 秒后按“硬件解码失败”断开）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            for (int i = 0; i < 10; i++) sharer.SendFrame(PFrame);
            await Task.Delay(10);
        }
        Assert.Null(reason);
        Assert.True(client.IsConnected);
        Assert.Equal(1, viewer.DecodersCreated); // 没有当作故障重建
        Assert.Equal(0, viewer.FramesFedBeforeKeyFrame); // 关键帧之前的帧不送入解码器
        Assert.True(await TestWait.UntilAsync(() => sharer.PliCount >= 3, TimeSpan.FromSeconds(5)), $"等待期间应反复请求关键帧（{sharer.PliCount} 次）");
        Assert.Contains(ScreenShareProtocol.WaitingForKeyFrameHint, client.RemoteLabel);

        // 关键帧到达：恢复解码，提示消失
        sharer.SendFrame(IdrFrame);
        for (int i = 0; i < 5; i++) sharer.SendFrame(PFrame);
        Assert.True(await TestWait.UntilAsync(() => viewer.Presented >= 6, TimeSpan.FromSeconds(5)), $"只解出 {viewer.Presented} 帧");
        Assert.True(await TestWait.UntilAsync(() => !client.RemoteLabel.Contains(ScreenShareProtocol.WaitingForKeyFrameHint), TimeSpan.FromSeconds(5)), client.RemoteLabel);
        Assert.Contains(VideoCodecs.DecoderDescription, client.RemoteLabel);
        Assert.Null(reason);
    }

    [Fact]
    public async Task Client_NoVideoYet_RequestsKeyFrames_HintsInLabel_AndClearsOnFirstFrame()
    {
        await using var sharer = new UdpFakeSharer();
        var viewer = new KeyFrameAwareViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer())
        {
            FirstFrameKeyFrameInterval = TimeSpan.FromMilliseconds(100),
            BufferSeconds = 0,
            NoVideoHintAfter = TimeSpan.FromMilliseconds(400)
        };
        var accept = sharer.AcceptAsync();
        await client.ConnectAsync("127.0.0.1", sharer.Port, "127.0.0.1", "static");
        await accept;
        // 观众在 hello 里报自己的组网地址（TCP 经代理转发时共享端据此发送画面）
        Assert.Equal("127.0.0.1", sharer.HelloUdpHost);

        // 共享端画面静止、一个视频包都没发：观众反复请求关键帧，并在状态行说明
        Assert.True(await TestWait.UntilAsync(() => sharer.PliCount >= 3, TimeSpan.FromSeconds(5)), $"PLI {sharer.PliCount}");
        Assert.True(await TestWait.UntilAsync(() => client.RemoteLabel.Contains(ScreenShareProtocol.NoVideoYetHint), TimeSpan.FromSeconds(5)), client.RemoteLabel);
        Assert.True(client.IsConnected);

        // 第一帧出现：提示消失，不再请求关键帧
        sharer.SendFrame(IdrFrame);
        Assert.True(await TestWait.UntilAsync(() => viewer.Presented >= 1 && !client.RemoteLabel.Contains(ScreenShareProtocol.NoVideoYetHint), TimeSpan.FromSeconds(5)), client.RemoteLabel);
        await Task.Delay(300);
        int plis = sharer.PliCount;
        await Task.Delay(500);
        Assert.Equal(plis, sharer.PliCount);
    }

    [Fact]
    public async Task Client_PlayoutBuffer_DelaysFrames_NoExtraKeyFrameRequests_AndBypassedWhileControlling()
    {
        await using var sharer = new UdpFakeSharer();
        var viewer = new KeyFrameAwareViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer())
        {
            FirstFrameKeyFrameInterval = TimeSpan.FromMilliseconds(100),
            BufferSeconds = 1
        };
        Assert.Equal(TimeSpan.FromSeconds(1), client.EffectiveBufferDelay);
        var accept = sharer.AcceptAsync();
        await client.ConnectAsync("127.0.0.1", sharer.Port, "127.0.0.1", "buffered");
        await accept;

        // 关键帧收全后先在缓存里等 1 秒：期间不显示、也不再请求关键帧
        var sw = System.Diagnostics.Stopwatch.StartNew();
        sharer.SendFrame(IdrFrame);
        await Task.Delay(200);
        int plis = sharer.PliCount;
        Assert.True(await TestWait.UntilAsync(() => viewer.Presented >= 1, TimeSpan.FromSeconds(5)), "缓存到期后应显示");
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(900), $"{sw.ElapsedMilliseconds} ms 就显示了");
        // 不缓存时每 100 ms 请求一次（约 8 次）；最多容许一次与收帧同时发出的请求
        Assert.True(sharer.PliCount - plis <= 1, $"缓存期间又请求了 {sharer.PliCount - plis} 次关键帧");

        // 远控时不缓存
        Assert.Equal(TimeSpan.Zero, TimeSpanWhileControlling(client));
    }

    /// <summary>2.0.23 起：共享端同意远控时触发一次 ControlStarted（插件据此把缓存切到 0s 并通知），重复同意不再触发。</summary>
    [Fact]
    public async Task Client_ControlStarted_FiresOnceWhenControlGranted()
    {
        await using var client = new ScreenShareClient(new KeyFrameAwareViewer(), new NullAudioPlayer()) { BufferSeconds = 2 };
        int started = 0;
        client.ControlStarted += () => started++;
        client.ApplyControlResult(true);
        Assert.Equal(0, started); // 对方没开放被控
        typeof(ScreenShareClient).GetProperty(nameof(ScreenShareClient.RemoteAllowsControl))!.SetValue(client, true);
        client.ApplyControlResult(true);
        client.ApplyControlResult(true);
        Assert.Equal(1, started);
        Assert.True(client.IsControlling);
        client.ApplyControlResult(false);
        client.ApplyControlResult(true);
        Assert.Equal(2, started);
        client.BufferSeconds = 0;
        Assert.Equal(0, client.BufferSeconds);
    }

    /// <summary>远控中的生效缓存时长（通过与 ControlResult 相同的路径设置 IsControlling）。</summary>
    private static TimeSpan TimeSpanWhileControlling(ScreenShareClient client)
    {
        typeof(ScreenShareClient).GetProperty(nameof(ScreenShareClient.IsControlling))!.SetValue(client, true);
        return client.EffectiveBufferDelay;
    }

    [Fact]
    public async Task Client_HintsInViewport_ShowsCenterMessage_KeepsLabelShort()
    {
        await using var sharer = new UdpFakeSharer();
        var viewer = new KeyFrameAwareViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer())
        {
            FirstFrameKeyFrameInterval = TimeSpan.FromMilliseconds(100),
            BufferSeconds = 0,
            NoVideoHintAfter = TimeSpan.FromMilliseconds(400),
            HintsInViewport = true
        };
        Assert.Equal(ScreenShareUi.ViewerConnectingMessage, client.CenterMessage);
        var accept = sharer.AcceptAsync();
        await client.ConnectAsync("127.0.0.1", sharer.Port, "127.0.0.1", "static");
        await accept;
        Assert.Equal(ScreenShareProtocol.WaitingForVideoMessage, client.CenterMessage);

        // 一直没有视频包：原因显示在画面中间，状态行不带长提示
        Assert.True(await TestWait.UntilAsync(() => client.CenterMessage == ScreenShareProtocol.NoVideoYetCenterMessage, TimeSpan.FromSeconds(5)), client.CenterMessage);
        Assert.DoesNotContain(ScreenShareProtocol.NoVideoYetHint, client.RemoteLabel);
        Assert.DoesNotContain("UDP", client.RemoteLabel);

        // 出画面：居中提示消失
        sharer.SendFrame(IdrFrame);
        Assert.True(await TestWait.UntilAsync(() => viewer.Presented >= 1 && client.CenterMessage is null, TimeSpan.FromSeconds(5)), client.CenterMessage);
    }

    [Fact]
    public async Task Client_ForeignMediaSource_ExplainedInCenterMessage()
    {
        // 画面从另一个地址发来（组网转发改了来源地址）：按安全规则丢弃，但画面中间说明原因而不是笼统地“没收到”
        await using var sharer = new UdpFakeSharer(IPAddress.Parse("127.0.0.2"));
        var viewer = new KeyFrameAwareViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer())
        {
            FirstFrameKeyFrameInterval = TimeSpan.FromMilliseconds(100),
            BufferSeconds = 0,
            NoVideoHintAfter = TimeSpan.FromMilliseconds(300),
            HintsInViewport = true
        };
        var accept = sharer.AcceptAsync();
        await client.ConnectAsync("127.0.0.1", sharer.Port, "127.0.0.1", "foreign");
        await accept;
        sharer.SendFrame(IdrFrame);
        string expected = ScreenShareProtocol.ForeignSourceMessage("127.0.0.2", "127.0.0.1");
        Assert.True(await TestWait.UntilAsync(() => client.CenterMessage == expected, TimeSpan.FromSeconds(5)), client.CenterMessage);
        Assert.Equal(0, viewer.Presented);
    }

    [Fact]
    public void ShareLog_WritesTimestampedLinesToDataDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ss_log_{Guid.NewGuid():N}");
        var previous = ShareLog.FilePath;
        try
        {
            ShareLog.Init(dir);
            ShareLog.Write("观众接入：测试");
            var text = File.ReadAllText(Path.Combine(dir, "screen-share.log"));
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} 观众接入：测试", text);
        }
        finally
        {
            if (previous is not null) ShareLog.Init(Path.GetDirectoryName(previous)!);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Server_MediaAddress_FollowsViewerReportOnlyWhenTcpLooksLocal()
    {
        var viewerIp = IPAddress.Parse("10.10.10.100");
        var self = IPAddress.Parse("10.10.10.10");
        bool IsLocal(IPAddress ip) => ip.Equals(self) || IPAddress.IsLoopback(ip);

        // 正常：按 TCP 来源发送，不理会观众报的地址（不能把画面引到第三方）
        Assert.Equal(viewerIp, ScreenShareServer.ResolveViewerMediaAddress(viewerIp, "8.8.8.8", IsLocal));
        // TCP 经代理转发、来源是本机地址：改发到观众报的地址
        Assert.Equal(viewerIp, ScreenShareServer.ResolveViewerMediaAddress(self, "10.10.10.100", IsLocal));
        Assert.Equal(viewerIp, ScreenShareServer.ResolveViewerMediaAddress(IPAddress.Parse("::ffff:10.10.10.10"), "10.10.10.100", IsLocal));
        // 观众没报或报了无效地址：照旧
        Assert.Equal(self, ScreenShareServer.ResolveViewerMediaAddress(self, null, IsLocal));
        foreach (var bad in new[] { "127.0.0.1", "0.0.0.0", "255.255.255.255", "224.0.0.1", "not-an-ip", "10.10.10.10" })
        {
            Assert.Equal(self, ScreenShareServer.ResolveViewerMediaAddress(self, bad, IsLocal));
        }
        // 代理把来源改成了其他外部地址：观众报的地址在本机所在的组网网段里时按它发送，网段外仍按来源
        bool OnVirtualNet(IPAddress ip) => ip.ToString().StartsWith("10.10.10.", StringComparison.Ordinal);
        var proxied = IPAddress.Parse("100.64.0.5");
        Assert.Equal(viewerIp, ScreenShareServer.ResolveViewerMediaAddress(proxied, "10.10.10.100", IsLocal, OnVirtualNet));
        Assert.Equal(proxied, ScreenShareServer.ResolveViewerMediaAddress(proxied, "8.8.8.8", IsLocal, OnVirtualNet));
        Assert.True(ScreenShareServer.IsLocalAddress(IPAddress.Loopback));
        Assert.False(ScreenShareServer.IsOnLocalSubnet(IPAddress.Parse("203.0.113.7")));
    }

    [Fact]
    public async Task Client_DecoderGetsKeyFramesButNeverOutputs_StillRebuildsThenDisconnects()
    {
        await using var sharer = new UdpFakeSharer();
        var viewer = new KeyFrameAwareViewer { NeverOutputs = true };
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += r => disconnected.TrySetResult(r);
        var accept = sharer.AcceptAsync();
        await client.ConnectAsync("127.0.0.1", sharer.Port, "127.0.0.1", "broken-gpu");
        await accept;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!disconnected.Task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            for (int i = 0; i < 10; i++) sharer.SendFrame(IdrFrame);
            await Task.Delay(10);
        }
        Assert.Equal(ScreenShareProtocol.HardwareDecodeFailedMessage, await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(1 + ScreenShareClient.MaxDecoderRebuilds, viewer.DecodersCreated);
    }

    [Fact]
    public async Task Client_StreamTheGpuCannotDecode_DisconnectsWithTheReason_WithoutRebuilding()
    {
        await using var sharer = new UdpFakeSharer();
        const string why = "显卡的 H.265 硬件解码不支持 3840x2400 的画面，已断开。";
        var viewer = new KeyFrameAwareViewer { UnsupportedMessage = why };
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += r => disconnected.TrySetResult(r);
        var accept = sharer.AcceptAsync(3840, 2400);
        await client.ConnectAsync("127.0.0.1", sharer.Port, "127.0.0.1", "4k");
        await accept;

        sharer.SendFrame(IdrFrame);
        Assert.Equal(why, await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, viewer.DecodersCreated);
        Assert.Equal((3840, 2400), viewer.LastRequestedSize);
    }

    // ---------------- 共享端：码率 ----------------

    [Fact]
    public async Task Server_SetBitrate_IsNotBlockedByAViewerWhoseConnectionIsStuck()
    {
        var cursor = new NoisyCursorSource();
        var platform = new StubScreenSharePlatform { CursorSource = cursor };
        var settings = new ShareSettings { ShareAudio = false, CaptureSource = "fullscreen", TargetMonitorId = 1, AllowRemoteControl = true };
        await using var server = new ScreenShareServer(settings, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);
        Assert.True(await TestWait.UntilAsync(() => server.BoundControlPort is not null, TimeSpan.FromSeconds(5)));

        // 观众 B：接收缓冲很小、从不读取（如合盖断网）。光标形状不断变化，很快写满它的连接，它的发送一直挂起
        using var stuck = new TcpClient { ReceiveBufferSize = 4096 };
        await stuck.ConnectAsync(IPAddress.Loopback, server.BoundControlPort!.Value);
        var stuckWriter = new StreamWriter(stuck.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };
        await stuckWriter.WriteLineAsync(JsonSerializer.Serialize(new { type = "hello", viewer_name = "stuck", udp_port = 49998, proto = 2 }));

        await using var a = await TestViewer.ConnectAsync(server, name: "a");
        await a.ReadAsync("welcome");
        Assert.True(await TestWait.UntilAsync(() => cursor.Samples > 90, TimeSpan.FromSeconds(10)), "光标线程没有运行");

        // 观众 A 改码率后紧接着申请远控：A 的读循环不能被 B 卡住
        await a.SendAsync(new { type = "set_bitrate", bitrate_mbps = 16 });
        await a.SendAsync(new { type = "acquire_control" });
        var reply = Task.Run(async () =>
        {
            using var state = JsonDocument.Parse(await a.ReadAsync("bitrate_state"));
            Assert.Equal(16, state.RootElement.GetProperty("bitrate_mbps").GetInt32());
            using var result = JsonDocument.Parse(await a.ReadAsync("control_result"));
            return result.RootElement.GetProperty("granted").GetBoolean();
        });
        Assert.True(await reply.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(16, server.BitrateMbps);
    }

    [Fact]
    public async Task Server_BitrateChangedWhileANewViewerIsHandshaking_IsResentToItAfterTheWelcome()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);
        await using var a = await TestViewer.ConnectAsync(server, name: "a");
        await a.ReadAsync("welcome");
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer is not null, TimeSpan.FromSeconds(5)));

        // 观众 C 握手：welcome 的码率（8）已经读好、welcome 还没发出时，观众 A 把码率改成 16。
        // 广播时 C 还没握手完成而被跳过；等 A 收到广播后再让 C 的握手继续
        int armed = 1;
        platform.Streamer!.OnCurrentEncoderRead = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1) SetBitrateAndWaitForBroadcast(a, 16);
        };

        await using var c = await TestViewer.ConnectAsync(server, name: "c");
        using (var welcome = JsonDocument.Parse(await c.ReadAsync("welcome")))
        {
            Assert.Equal(VideoBitrates.ToLegacy(VideoBitrates.CapOf(VideoBitrates.Auto)), welcome.RootElement.GetProperty("bitrate_mbps").GetInt32());
        }
        Assert.Equal(0, Volatile.Read(ref armed));
        // welcome 之后补发当前码率，C 的工具栏不会一直停在旧值
        using (var state = JsonDocument.Parse(await c.ReadAsync("bitrate_state")))
        {
            Assert.Equal(16, state.RootElement.GetProperty("bitrate_mbps").GetInt32());
        }
        Assert.Equal(16, server.BitrateMbps);
    }

    [Fact]
    public async Task Server_EncoderKeepsTheOldBitrate_BroadcastsTheEffectiveBitrateBack()
    {
        var platform = new StubScreenSharePlatform { KeepBitrateOnChange = true };
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);
        await using var a = await TestViewer.ConnectAsync(server, name: "a");
        await a.ReadAsync("welcome");
        await using var b = await TestViewer.ConnectAsync(server, name: "b");
        await b.ReadAsync("welcome");
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer?.Bitrates.Count > 0, TimeSpan.FromSeconds(5)));

        await a.SendAsync(new { type = "set_bitrate", bitrate_mbps = 20 });
        foreach (var viewer in new[] { a, b })
        {
            using var requested = JsonDocument.Parse(await viewer.ReadAsync("bitrate_state"));
            Assert.Equal(20, requested.RootElement.GetProperty("bitrate_mbps").GetInt32());
            // 编码器没换成：改回实际生效的默认码率
            using var effective = JsonDocument.Parse(await viewer.ReadAsync("bitrate_state"));
            Assert.Equal(VideoBitrates.ToLegacy(VideoBitrates.Default), effective.RootElement.GetProperty("bitrate_mbps").GetInt32());
            Assert.Equal(VideoBitrates.Default, effective.RootElement.GetProperty("effective_mbps").GetInt32());
        }
        Assert.True(await TestWait.UntilAsync(() => server.BitrateMbps == VideoBitrates.Default, TimeSpan.FromSeconds(5)));
        Assert.Equal([VideoBitrates.Default], platform.Streamer!.Bitrates);
    }

    // ---------------- 光标形状随画面缩放 ----------------

    [Theory]
    [InlineData(3840, 2160, 1920, 1080, 0.5)]
    [InlineData(1920, 1080, 1920, 1200, 1.0)]
    [InlineData(2560, 1600, 1920, 1080, 0.68)] // 左右黑边：按高度缩放 1080 / 1600
    [InlineData(1280, 720, 1920, 1080, 1.5)]
    public void ShapeScale_IsTheSourceToPictureScale(int srcW, int srcH, int dstW, int dstH, double expected)
    {
        Assert.Equal(expected, CursorGeometry.ShapeScale(srcW, srcH, dstW, dstH), 2);
    }

    [Fact]
    public void CursorShape_IsScaledWithThePicture_KeepingTheHotspot_AndNotBelow16Pixels()
    {
        var big = Checker(48, 48, 10, 20);
        var half = CursorShapeCodec.Encode(1, big, 0.5)!;
        Assert.Equal((24, 24, 5, 10), (half.Width, half.Height, half.HotspotX, half.HotspotY));
        Assert.NotNull(CursorShapeCodec.Decode(1, half.Width, half.Height, half.HotspotX, half.HotspotY, half.PngBase64));

        // 缩小后较长边不小于 16（观看端显示时最小也是 16）
        var small = CursorShapeCodec.Encode(2, Checker(32, 32, 0, 0), 0.25)!;
        Assert.Equal((16, 16), (small.Width, small.Height));
        var tall = CursorShapeCodec.Encode(3, Checker(12, 20, 2, 3), 0.25)!;
        Assert.Equal((10, 16, 2, 2), (tall.Width, tall.Height, tall.HotspotX, tall.HotspotY));
        // 原图较长边本来就不到 16：保持原尺寸
        var tiny = CursorShapeCodec.Encode(6, Checker(12, 14, 2, 3), 0.25)!;
        Assert.Equal((12, 14, 2, 3), (tiny.Width, tiny.Height, tiny.HotspotX, tiny.HotspotY));

        // 放大（编码画面比采集源大）同样按比例
        var up = CursorShapeCodec.Encode(4, Checker(32, 32, 4, 4), 1.5)!;
        Assert.Equal((48, 48, 6, 6), (up.Width, up.Height, up.HotspotX, up.HotspotY));

        // 比例为 1：原样
        Assert.Equal(32, CursorShapeCodec.Encode(5, Checker(32, 32, 0, 0), 1.0)!.Width);
    }

    [Fact]
    public void ShapeRegistry_ScaleChange_ReencodesWithANewId()
    {
        var registry = new CursorShapeRegistry();
        var image = Checker(48, 48, 0, 0);
        long first = registry.Resolve(0xA, _ => image, 1.0);
        Assert.Equal(48, registry.Get(first)!.Width);
        Assert.Equal(first, registry.Resolve(0xA, _ => image, 1.0));

        long scaled = registry.Resolve(0xA, _ => image, 0.5);
        Assert.NotEqual(first, scaled);
        Assert.Equal(24, registry.Get(scaled)!.Width);
        Assert.Null(registry.Get(first));
    }

    [Fact]
    public void Presenter_ScalesShapesFromStreamPixelsToFramePixels_BeforeAttachingThemToTheHost()
    {
        var dir = TempDir();
        var channel = new RecordingCursorChannel();
        var presenter = new SharedMemoryViewportPresenter(channel, dir, hostSupportsCursor: true);
        try
        {
            var frame = new byte[32 * 16 * 4];
            presenter.PresentBgra(frame, 32, 16, 32 * 4);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                presenter.PresentBgra(frame, 32, 16, 32 * 4);
                return channel.Frames > 0;
            }, TimeSpan.FromSeconds(5)));

            var wire = CursorShapeCodec.Encode(7, Checker(48, 48, 12, 24))!;
            var shape = CursorShapeCodec.Decode(7, wire.Width, wire.Height, wire.HotspotX, wire.HotspotY, wire.PngBase64)!;
            presenter.SetCursorShape(shape);
            presenter.UpdateCursor(new RemoteCursorState(true, 0.5, 0.5, 7));
            var original = channel.WaitLast(c => c.ShapeId == 7 && c.Shape is not null);
            Assert.Equal((48, 48), (original.Shape!.Width, original.Shape.Height));

            // 码流 3840 宽、解码输出 2560 宽：形状按 2/3 附带，并重新附带给宿主
            int before = channel.Count;
            presenter.SetCursorShapeScale(2560.0 / 3840);
            var scaled = channel.WaitLast(c => c.ShapeId == 7 && c.Shape is not null, before);
            Assert.Equal((32, 32, 8, 16), (scaled.Shape!.Width, scaled.Shape.Height, scaled.Shape.HotspotX, scaled.Shape.HotspotY));
            Assert.True(ViewportCursorShapeIsValidPng(scaled.Shape));
        }
        finally
        {
            presenter.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------- Unix 编码子进程：非故障重启失败时重试同一编码器 ----------------

    [Fact]
    public async Task RealFfmpeg_RestartForBitrateFailsTwice_RetriesTheSameEncoder_InsteadOfStoppingTheShare()
    {
        var path = FfmpegLocator.Find();
        if (path is null)
        {
            output.WriteLine($"跳过：未找到 ffmpeg（可设置环境变量 {FfmpegLocator.OverrideVariable}）");
            return;
        }
        var ffmpeg = new FfmpegToolchain(() => path).Get();
        if (ffmpeg is null || !ffmpeg.HasEncoder("libx265") || !ffmpeg.HasInputDevice("lavfi"))
        {
            output.WriteLine("跳过：ffmpeg 没有 libx265 或 lavfi");
            return;
        }
        var toolchain = new FfmpegToolchain(() => ffmpeg.Path, _ => ffmpeg);

        // 第 2、3 次启动的进程立即退出（如上一个进程还没释放设备），第 4 次起正常
        var backend = new FlakyRestartBackend(failingStarts: [2, 3]);
        var host = new BitrateHost();
        using var cts = new CancellationTokenSource();
        using var streamer = new FfmpegVideoStreamer(toolchain, backend, new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 1, "lavfi", "wgc"), "original", 30));
        var run = streamer.RunAsync(host, cts.Token);
        try
        {
            Assert.True(await TestWait.UntilAsync(() => streamer.EncoderStarts >= 1 || run.IsCompleted, TimeSpan.FromSeconds(30)), "编码器没有启动");
            Assert.False(run.IsCompleted, run.IsCompleted ? (await run).Message : null);

            host.ChangeBitrate(12);
            Assert.True(await TestWait.UntilAsync(() => streamer.EncoderStarts >= 2 || run.IsCompleted, TimeSpan.FromSeconds(60)),
                $"改码率后没有重新启动：启动 {streamer.EncoderStarts} 次，重试 {streamer.SoftRestartRetries} 次");
            Assert.False(run.IsCompleted, run.IsCompleted ? (await run).Message : null);
            Assert.Equal(1, streamer.BitrateRestarts);
            Assert.Equal(2, streamer.SoftRestartRetries);
            Assert.Equal(4, backend.Starts);
            Assert.Equal(new VideoEncoderInfo(320, 240, "libx265"), streamer.CurrentEncoder);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // ---------------- 辅助 ----------------

    /// <summary>经观众 <paramref name="viewer"/> 改码率，阻塞到它收到 bitrate_state 广播（在服务端线程上调用，见握手中途改码率的测试）。</summary>
    private static void SetBitrateAndWaitForBroadcast(TestViewer viewer, int mbps)
    {
        viewer.SendAsync(new { type = "set_bitrate", bitrate_mbps = mbps }).GetAwaiter().GetResult();
        using var broadcast = JsonDocument.Parse(viewer.ReadAsync("bitrate_state").GetAwaiter().GetResult());
        Assert.Equal(mbps, broadcast.RootElement.GetProperty("bitrate_mbps").GetInt32());
        // 广播对其余观众的检查紧接着完成
        Thread.Sleep(50);
    }

    private static bool ViewportCursorShapeIsValidPng(ViewportCursorShape shape)
    {
        var decoded = CursorPngDecoder.Decode(Convert.FromBase64String(shape.Png!), 256);
        return decoded is { } d && d.Width == shape.Width && d.Height == shape.Height;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_ss_robust_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>半透明棋盘格（非预乘 BGRA）。</summary>
    private static CursorShapeImage Checker(int w, int h, int hotspotX, int hotspotY)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool dark = ((x / 2) + (y / 2)) % 2 == 0;
                px[o] = (byte)(dark ? 10 : 240);
                px[o + 1] = (byte)(x * 7);
                px[o + 2] = (byte)(y * 5);
                px[o + 3] = (byte)(dark ? 255 : 128);
            }
        }
        return new CursorShapeImage(w, h, hotspotX, hotspotY, px);
    }

    /// <summary>
    /// 宿主 ui.setViewportPopout 的模型：收回幂等（没弹出时返回 false、不发通知）；状态变化时先发 event.viewportPopoutChanged 再响应。
    /// 通知的处理同 Program：已退出观看时收到“已弹出”立即收回。<see cref="Hold"/> 为 true 时请求先排队，由测试决定处理顺序
    /// （模拟请求在途、宿主乱序处理）。
    /// </summary>
    private sealed class FakePopoutHost
    {
        private readonly object _lock = new();
        private readonly List<(bool Want, string? Title, TaskCompletionSource<bool?> Done)?> _pending = [];
        private readonly List<bool> _requested = [];
        private ViewerPopoutState? _state;
        private Func<bool> _inViewer = () => true;

        public bool Hold { get; init; }
        public bool PoppedOut { get; set; }
        public string? LastTitle { get; private set; }

        /// <summary>收到的请求（popped_out），按发出的先后。</summary>
        public bool[] Requested
        {
            get
            {
                lock (_lock) return [.. _requested];
            }
        }

        public ViewerPopoutState Attach(Func<bool> inViewer)
        {
            _inViewer = inViewer;
            _state = new ViewerPopoutState(() => true, SetPopoutAsync);
            return _state;
        }

        private Task<bool?> SetPopoutAsync(bool want, string? title)
        {
            var done = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _requested.Add(want);
                _pending.Add((want, title, done));
            }
            if (!Hold) ProcessAll();
            return done.Task;
        }

        /// <summary>处理第 <paramref name="index"/> 个请求（按发出的先后从 0 编号）。</summary>
        public void Process(int index)
        {
            (bool Want, string? Title, TaskCompletionSource<bool?> Done) request;
            lock (_lock)
            {
                request = _pending[index] ?? throw new InvalidOperationException($"请求 {index} 已处理");
                _pending[index] = null;
            }
            if (request.Want) LastTitle = request.Title;
            bool changed = request.Want != PoppedOut;
            PoppedOut = request.Want;
            bool result = PoppedOut;
            if (changed && _state!.OnHostChanged(result, _inViewer()))
            {
                _ = _state.RetractAsync();
            }
            request.Done.SetResult(result);
        }

        public void ProcessAll()
        {
            while (true)
            {
                int index;
                lock (_lock) index = _pending.FindIndex(p => p is not null);
                if (index < 0) return;
                Process(index);
            }
        }
    }

    private sealed class NullChannel : IViewportChannel
    {
        public Task AttachSurfaceAsync(string path) => Task.CompletedTask;

        public void NotifyFrame(int slot, long seq, int width, int height)
        {
        }

        public void SendCursor(UiViewportCursorParams cursor)
        {
        }
    }

    /// <summary>记录 ui.viewportCursor（复制一份参数）。</summary>
    private sealed class RecordingCursorChannel : IViewportChannel
    {
        private readonly List<UiViewportCursorParams> _cursors = [];
        private int _frames;

        public int Frames => Volatile.Read(ref _frames);

        public int Count
        {
            get
            {
                lock (_cursors) return _cursors.Count;
            }
        }

        public Task AttachSurfaceAsync(string path) => Task.CompletedTask;

        public void NotifyFrame(int slot, long seq, int width, int height) => Interlocked.Increment(ref _frames);

        public void SendCursor(UiViewportCursorParams cursor)
        {
            lock (_cursors)
            {
                _cursors.Add(new UiViewportCursorParams
                {
                    Mode = cursor.Mode,
                    Visible = cursor.Visible,
                    X = cursor.X,
                    Y = cursor.Y,
                    ShapeId = cursor.ShapeId,
                    Shape = cursor.Shape
                });
            }
        }

        public UiViewportCursorParams WaitLast(Func<UiViewportCursorParams, bool> predicate, int afterIndex = 0)
        {
            UiViewportCursorParams? found = null;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                lock (_cursors) found = _cursors.Skip(afterIndex).LastOrDefault(predicate);
                return found is not null;
            }, TimeSpan.FromSeconds(5)), "没有等到预期的 ui.viewportCursor");
            return found!;
        }
    }

    /// <summary>
    /// 观看端：解码器像真实硬件解码器一样必须先收到关键帧才出画面；可设为“收到关键帧也不出画面”（显卡坏了）
    /// 或“显卡不支持这路码流”（创建时抛 <see cref="VideoDecoderUnsupportedException"/>）。
    /// </summary>
    private sealed class KeyFrameAwareViewer : IVideoViewer
    {
        private int _created;
        private int _presented;
        private int _fedBeforeKeyFrame;

        public bool NeverOutputs { get; init; }
        public string? UnsupportedMessage { get; init; }
        public int DecodersCreated => Volatile.Read(ref _created);
        public int Presented => Volatile.Read(ref _presented);
        public int FramesFedBeforeKeyFrame => Volatile.Read(ref _fedBeforeKeyFrame);
        public (int, int) LastRequestedSize { get; private set; }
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

        public IVideoDecoder? CreateDecoder(int width, int height)
        {
            Interlocked.Increment(ref _created);
            LastRequestedSize = (width, height);
            if (UnsupportedMessage is not null) throw new VideoDecoderUnsupportedException(UnsupportedMessage);
            return new Decoder(this);
        }

        public void Dispose()
        {
        }

        private sealed class Decoder(KeyFrameAwareViewer owner) : IVideoDecoder
        {
            private bool _hasKeyFrame;

            public bool IsFaulted => false;

            public int Decode(byte[] annexB, long ptsHns)
            {
                if (VideoCodecs.ContainsKeyFrame(annexB)) _hasKeyFrame = true;
                if (!_hasKeyFrame)
                {
                    Interlocked.Increment(ref owner._fedBeforeKeyFrame);
                    return 0;
                }
                if (owner.NeverOutputs) return 0;
                Interlocked.Increment(ref owner._presented);
                return 1;
            }

            public void Dispose()
            {
            }
        }
    }

    /// <summary>只握手的假共享端：回 welcome 后保持连接、统计 pli，并能经 UDP 发送单分片的视频帧。</summary>
    private sealed class UdpFakeSharer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly UdpClient _udp;
        private TcpClient? _tcp;
        private IPEndPoint? _viewer;
        private uint _frameId;
        private int _plis;

        /// <param name="udpSource">画面从哪个地址发出（缺省 127.0.0.1，与 TCP 相同）。</param>
        public UdpFakeSharer(IPAddress? udpSource = null)
        {
            _udp = new UdpClient(new IPEndPoint(udpSource ?? IPAddress.Loopback, 0));
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int Port { get; }

        public int PliCount => Volatile.Read(ref _plis);

        /// <summary>观众在 hello 里报的媒体地址（udp_host）。</summary>
        public string? HelloUdpHost { get; private set; }

        public async Task AcceptAsync(int width = 1280, int height = 720)
        {
            _tcp = await _listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var stream = _tcp.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
            var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using (var hello = JsonDocument.Parse((await reader.ReadLineAsync())!))
            {
                _viewer = new IPEndPoint(IPAddress.Loopback, hello.RootElement.GetProperty("udp_port").GetInt32());
                HelloUdpHost = hello.RootElement.TryGetProperty("udp_host", out var h) ? h.GetString() : null;
            }
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { type = "welcome", session_id = "x", width, height, fps = 30, codec = "hevc", proto = 2, bitrate_mbps = 8 }));
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (line.Contains("\"pli\"", StringComparison.Ordinal)) Interlocked.Increment(ref _plis);
                    }
                }
                catch
                {
                }
            });
        }

        public void SendFrame(byte[] annexB)
        {
            uint id = ++_frameId;
            var packet = new byte[19 + annexB.Length];
            packet[0] = 0x45;
            packet[1] = 0x54;
            packet[2] = VideoCodecs.HevcPacketType;
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(3, 4), id);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9, 2), 1);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(11, 8), id * 33_333L);
            annexB.CopyTo(packet, 19);
            _udp.Send(packet, packet.Length, _viewer);
        }

        public ValueTask DisposeAsync()
        {
            _tcp?.Dispose();
            _udp.Dispose();
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>每次采样都是新形状（128×128 噪声，PNG 约 90 KB）：持续产生大量光标数据。</summary>
    private sealed class NoisyCursorSource : ICursorSource
    {
        private long _key;
        private int _samples;

        public int Samples => Volatile.Read(ref _samples);

        public CursorSample? Sample(VideoCaptureTarget target)
        {
            Interlocked.Increment(ref _samples);
            long key = Interlocked.Increment(ref _key);
            return new CursorSample(true, (key % 100) / 100.0, 0.5, key);
        }

        public CursorShapeImage? GetShape(long shapeKey)
        {
            var px = new byte[128 * 128 * 4];
            new Random((int)shapeKey).NextBytes(px);
            for (int i = 3; i < px.Length; i += 4) px[i] = 255;
            return new CursorShapeImage(128, 128, 0, 0, px);
        }
    }

    private sealed class BitrateHost : IVideoStreamHost
    {
        private int _bitrate = VideoBitrates.Default;
        private int _changed;

        public bool HasViewers => true;
        public int BitrateMbps => Volatile.Read(ref _bitrate);

        public void ChangeBitrate(int mbps)
        {
            Volatile.Write(ref _bitrate, mbps);
            Interlocked.Exchange(ref _changed, 1);
        }

        public bool ConsumeBitrateChanged() => Interlocked.Exchange(ref _changed, 0) == 1;
        public void OnEncodedFrame(byte[] annexB, long ptsUs) { }
        public void BroadcastVideoConfig(int width, int height, int fps) { }
        public void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight) { }
        public void NotifyStateChanged() { }
    }

    /// <summary>lavfi 测试图案 + libx265（代替显卡编码器）；指定序号的启动给出一个让 ffmpeg 立即退出的输入。</summary>
    private sealed class FlakyRestartBackend(int[] failingStarts) : IFfmpegCaptureBackend
    {
        private static readonly FfmpegEncoderProfile TestHevcEncoder = new(
            "libx265", [], "yuv420p", null,
            ["-preset", "ultrafast", "-tune", "zerolatency", "-x265-params", "log-level=error:repeat-headers=1:scenecut=0:bframes=0"]);

        private int _starts;

        public int Starts => Volatile.Read(ref _starts);

        public FfmpegCaptureInputResult CreateCaptureInput(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg)
        {
            int n = Interlocked.Increment(ref _starts);
            return failingStarts.Contains(n)
                ? FfmpegCaptureInputResult.Success(new FfmpegCaptureInput(["-f", "lavfi", "-i", "no_such_source_for_test"], 320, 240))
                : FfmpegCaptureInputResult.Success(new FfmpegCaptureInput(["-re", "-f", "lavfi", "-i", $"testsrc2=size=320x240:rate={fps}"], 320, 240));
        }

        public ScreenRect? GetTargetBounds(VideoCaptureTarget target) => new ScreenRect(0, 0, 320, 240);

        public bool IsTargetClosed(VideoCaptureTarget target) => false;

        public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => [TestHevcEncoder];
    }
}
