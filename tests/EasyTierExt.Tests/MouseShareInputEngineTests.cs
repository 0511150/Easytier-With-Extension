using System.Collections.Concurrent;
using MouseShare.Engine;
using MouseShare.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>跨屏状态机（与平台无关）：用假的捕获端 / 注入器驱动 <see cref="InputEngine"/>。</summary>
public class MouseShareInputEngineTests
{
    private static MonitorInfo Mon(string id, int x, int y, int w, int h, double scale = 1, bool primary = false) =>
        new() { Id = id, X = x, Y = y, W = w, H = h, Scale = scale, Primary = primary };

    /// <summary>本机 L（1920×1080）右侧紧挨 R（1920×1080），可选再在 R 右侧放 S。</summary>
    private static LayoutSnapshot SideBySide(bool withThird = false, double localScale = 1, int localW = 1920, int localH = 1080)
    {
        var doc = new LayoutDoc();
        doc.Devices["L"] = new DeviceEntry { X = 0, Y = 0, Monitors = [Mon("L1", 0, 0, localW, localH, localScale, primary: true)] };
        doc.Devices["R"] = new DeviceEntry { X = 1920, Y = 0, Monitors = [Mon("R1", 0, 0, 1920, 1080, primary: true)] };
        var ids = new List<string> { "L", "R" };
        if (withThird)
        {
            doc.Devices["S"] = new DeviceEntry { X = 3840, Y = 0, Monitors = [Mon("S1", 0, 0, 1280, 1024, primary: true)] };
            ids.Add("S");
        }
        return new LayoutSnapshot("L", Geometry.PlaceAll(doc, ids));
    }

    private sealed class Harness
    {
        private readonly object _lock = new();
        private readonly List<(string Peer, MsgType Type, byte[] Payload)> _sent = [];

        public Harness(bool injectorAvailable = true, int edgePushPixels = 0)
        {
            Injector = new RecordingInjector(injectorAvailable);
            Engine = new InputEngine(Capture, Injector, Capture, Send) { EdgePushPixels = edgePushPixels };
        }

        public FakeCapture Capture { get; } = new();
        public RecordingInjector Injector { get; }
        public InputEngine Engine { get; }
        public bool Accept { get; set; } = true;

        public IReadOnlyList<(string Peer, MsgType Type, byte[] Payload)> Sent
        {
            get
            {
                lock (_lock) return [.. _sent];
            }
        }

        public (string Peer, MsgType Type, byte[] Payload) Last => Sent[^1];

        public void ClearSent()
        {
            lock (_lock) _sent.Clear();
        }

        private bool Send(string peer, byte[] frame)
        {
            if (!Accept) return false;
            lock (_lock) _sent.Add((peer, Protocol.TypeOf(frame), frame[5..]));
            return true;
        }

        /// <summary>装好排列并开启监听。</summary>
        public Harness Ready(LayoutSnapshot snapshot)
        {
            Engine.UpdateSnapshot(snapshot);
            Engine.SetListening(true);
            Capture.Pump();
            return this;
        }

        /// <summary>从 L 的右边缘 (1919, y) 进入 R。</summary>
        public void EnterRight(int y = 500, int edgeX = 1919)
        {
            Capture.Move(edgeX, y);
            Assert.True(Capture.Remote);
        }
    }

    [Fact]
    public void LocalEdge_EntersNeighbor_ParksAndHidesCursor()
    {
        var h = new Harness().Ready(SideBySide());
        Assert.True(h.Capture.Listening);
        Assert.True(h.Engine.IsListening);

        h.Capture.Move(1000, 500);
        Assert.Empty(h.Sent);
        Assert.False(h.Capture.Remote);
        Assert.Equal("L", h.Engine.Current.ActiveDevice);

        h.Capture.Move(1919, 500);
        var (peer, type, payload) = h.Last;
        Assert.Equal(("R", MsgType.Enter), (peer, type));
        Assert.Equal((1, 500), Protocol.ReadPoint(payload));
        Assert.True(h.Capture.Remote);
        Assert.Equal((960, 540), h.Capture.Park);
        var state = h.Engine.Current;
        Assert.True(state.Remote);
        Assert.Equal("R", state.TargetDevice);
        Assert.Equal(("R", "R1"), (state.ActiveDevice, state.ActiveMonitor));
    }

    [Fact]
    public void RelativeMotion_MapsToTarget_AndCrossingBackReturnsLocal()
    {
        var h = new Harness().Ready(SideBySide());
        h.EnterRight();

        h.Capture.Relative(10, 5);
        Assert.Equal(("R", MsgType.MouseMove), (h.Last.Peer, h.Last.Type));
        Assert.Equal((11, 505), Protocol.ReadPoint(h.Last.Payload));

        h.Capture.Relative(-20, 0);
        Assert.Equal(("R", MsgType.Leave), (h.Last.Peer, h.Last.Type));
        Assert.False(h.Capture.Remote);
        Assert.Equal((1918, 505), h.Capture.LastExit);
        Assert.False(h.Engine.Current.Remote);
        Assert.Null(h.Engine.Current.TargetDevice);
        Assert.Equal("L", h.Engine.Current.ActiveDevice);
    }

    [Fact]
    public void RelativeMotion_ScalesByLayoutFactor_AcrossDensities()
    {
        // 本机 4K@200%（布局 1920×1080），对方 1080p@100%：本机移动 10 像素，对方移动 5 像素
        var h = new Harness().Ready(SideBySide(localScale: 2, localW: 3840, localH: 2160));
        h.Capture.Move(3839, 1000);
        Assert.Equal(MsgType.Enter, h.Last.Type);
        Assert.Equal((1, 500), Protocol.ReadPoint(h.Last.Payload));
        Assert.Equal((1920, 1080), h.Capture.Park);

        h.Capture.Relative(10, 0);
        Assert.Equal((6, 500), Protocol.ReadPoint(h.Last.Payload));
    }

    [Fact]
    public void HeldButton_BlocksCrossing_UntilReleased()
    {
        var h = new Harness().Ready(SideBySide());
        h.EnterRight();

        h.Capture.Button(1, down: true);
        Assert.Equal(MsgType.MouseButton, h.Last.Type);
        Assert.Equal((1, true), Protocol.ReadButton(h.Last.Payload));

        h.Capture.Relative(-20, 0);
        Assert.True(h.Capture.Remote);
        Assert.Equal(MsgType.MouseMove, h.Last.Type);
        Assert.Equal((0, 500), Protocol.ReadPoint(h.Last.Payload));

        h.Capture.Button(1, down: false);
        h.Capture.Relative(-5, 0);
        Assert.False(h.Capture.Remote);
        Assert.Equal(MsgType.Leave, h.Last.Type);
    }

    [Fact]
    public void LocalButtonHeld_PreventsLeaving()
    {
        var h = new Harness().Ready(SideBySide());
        h.Capture.Button(1, down: true);
        h.Capture.Move(1919, 500);
        Assert.False(h.Capture.Remote);
        h.Capture.Button(1, down: false);
        h.Capture.Move(1919, 500);
        Assert.True(h.Capture.Remote);
    }

    [Fact]
    public void CrossingFarEdge_SwitchesToNextDevice()
    {
        var h = new Harness().Ready(SideBySide(withThird: true));
        h.EnterRight(y: 540);
        h.ClearSent();

        h.Capture.Relative(1920, 0);
        var sent = h.Sent;
        Assert.Equal(("R", MsgType.Leave), (sent[0].Peer, sent[0].Type));
        Assert.Equal(("S", MsgType.Enter), (sent[1].Peer, sent[1].Type));
        // 布局 y = 540.5 落在 S（高 1024）的第 540 行
        Assert.Equal((1, 540), Protocol.ReadPoint(sent[1].Payload));
        Assert.True(h.Capture.Remote);
        Assert.Equal("S", h.Engine.Current.TargetDevice);
    }

    [Fact]
    public async Task KeysAndWheel_ForwardedWhileRemote_AndHeldLocalKeysReleasedOnEnter()
    {
        var h = new Harness().Ready(SideBySide());
        var shift = new KeyStroke(0xA0, 0x2A, false);
        h.Capture.Key(shift, down: true);
        h.Capture.Wheel(120, horizontal: false); // 本地模式的滚轮不发送
        Assert.Empty(h.Sent);

        h.EnterRight();
        Assert.True(await RecordingInjector.WaitUntilAsync(() => h.Injector.Events.Contains($"key {shift} up")), "进入远程前应松开本机仍按着的键");

        var a = new KeyStroke(0x41, 0x1E, false);
        h.Capture.Key(a, down: true);
        Assert.Equal(MsgType.Key, h.Last.Type);
        Assert.Equal(((ushort)0x41, (ushort)0x1E, false, true), Protocol.ReadKey(h.Last.Payload));

        h.Capture.Wheel(-240, horizontal: true);
        Assert.Equal(MsgType.MouseWheel, h.Last.Type);
        Assert.Equal((-240, true), Protocol.ReadWheel(h.Last.Payload));
    }

    [Fact]
    public void SendFailure_ReturnsLocalAtReturnPoint()
    {
        var h = new Harness().Ready(SideBySide());
        h.EnterRight(y: 300);
        h.Accept = false;
        h.Capture.Relative(5, 0);
        Assert.False(h.Capture.Remote);
        Assert.Equal((1918, 300), h.Capture.LastExit);
    }

    [Fact]
    public void CaptureLost_ReturnsLocal()
    {
        var h = new Harness().Ready(SideBySide());
        h.EnterRight(y: 700);
        h.Capture.Lost();
        Assert.False(h.Capture.Remote);
        Assert.Equal((1918, 700), h.Capture.LastExit);
        Assert.Equal(MsgType.Leave, h.Last.Type);
    }

    [Fact]
    public void EdgeResistance_BlocksAccidentalTouchAndVerticalSlide_RequiresOutwardPush()
    {
        var h = new Harness(edgePushPixels: InputEngine.DefaultEdgePushPixels).Ready(SideBySide());

        // 仅贴边（如点击右上角关闭按钮）或沿边上下滑动滚动条，不触发跨屏，也不把光标瞬移到中心
        h.Capture.Move(1919, 500, dx: 10, dy: 0);
        h.Capture.Move(1919, 540, dx: 0, dy: 40);
        h.Capture.Move(1919, 580, dx: 0, dy: 40);
        Assert.False(h.Capture.Remote);
        Assert.Null(h.Capture.Park);
        Assert.Empty(h.Sent);

        // 轻微向外推未达阈值（10 < 18）仍不跨屏；离开边缘后累计清零
        h.Capture.Move(1919, 580, dx: 10, dy: 0);
        Assert.False(h.Capture.Remote);
        h.Capture.Move(1900, 580, dx: -19, dy: 0);
        h.Capture.Move(1919, 580, dx: 19, dy: 0);
        h.Capture.Move(1919, 580, dx: 10, dy: 0);
        Assert.False(h.Capture.Remote);

        // 连续向外推达到阈值（10 + 10 >= 18）顺利跨屏
        h.Capture.Move(1919, 580, dx: 10, dy: 0);
        Assert.True(h.Capture.Remote);
        Assert.Equal(("R", MsgType.Enter), (h.Last.Peer, h.Last.Type));
    }

    [Fact]
    public void EdgeResistance_FastOvershoot_CrossesImmediately()
    {
        var h = new Harness(edgePushPixels: InputEngine.DefaultEdgePushPixels).Ready(SideBySide());

        // Windows 低级钩子快速甩过边界（未截断目标坐标超出边界 >= 18px）直接跨屏
        h.Capture.Move(1919 + InputEngine.DefaultEdgePushPixels, 500, dx: 30, dy: 0);
        Assert.True(h.Capture.Remote);
        Assert.Equal(("R", MsgType.Enter), (h.Last.Peer, h.Last.Type));
    }

    [Fact]
    public void RemoteReceiveStateFalse_PreventsWarpingToCenter_AndExitsIfControlling()
    {
        var h = new Harness().Ready(SideBySide());

        // 对方通告关闭接收：本地触边既不发 Enter，也不调用 EnterRemote 把光标瞬移到中心
        h.Engine.HandleRemote("R", MsgType.ReceiveState, Payload(Protocol.ReceiveStateFrame(false)));
        h.Capture.Pump();
        h.Capture.Move(1919, 500, dx: 30, dy: 0);
        Assert.False(h.Capture.Remote);
        Assert.Null(h.Capture.Park);
        Assert.Empty(h.Sent);

        // 对方重新开启接收：恢复可跨屏
        h.Engine.HandleRemote("R", MsgType.ReceiveState, Payload(Protocol.ReceiveStateFrame(true)));
        h.Capture.Pump();
        h.EnterRight();
        Assert.True(h.Capture.Remote);

        // 控制中途对方关闭接收：立刻回到本机
        h.Engine.HandleRemote("R", MsgType.ReceiveState, Payload(Protocol.ReceiveStateFrame(false)));
        h.Capture.Pump();
        Assert.False(h.Capture.Remote);
    }

    [Fact]
    public void QuickTakeBack_TriggersRejectCooldown_PreventingCenterBorderPingPong()
    {
        var h = new Harness().Ready(SideBySide());
        h.EnterRight();
        h.Engine.HandleRemote("R", MsgType.TakeBack, []);
        h.Capture.Pump();
        Assert.False(h.Capture.Remote);
        h.ClearSent();

        // 刚被立即退回后短时间内不再反复触发 Enter/停放中心
        h.Capture.Move(1919, 500, dx: 30, dy: 0);
        Assert.False(h.Capture.Remote);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public void TakeBackAndPeerLost_ReturnLocal()
    {
        var h = new Harness().Ready(SideBySide());
        h.EnterRight();
        h.Engine.HandleRemote("R", MsgType.TakeBack, []);
        h.Capture.Pump();
        Assert.False(h.Capture.Remote);

        // PeerLost 清除拒绝冷却后可再次测试 PeerLost 退回
        h.Engine.PeerLost("R");
        h.Capture.Pump();
        h.EnterRight();
        h.Engine.PeerLost("R");
        h.Capture.Pump();
        Assert.False(h.Capture.Remote);
    }

    [Fact]
    public void Disabled_DoesNotLeave_AndStopListeningReturnsLocal()
    {
        var h = new Harness().Ready(SideBySide());
        h.Engine.SetEnabled(false);
        h.Capture.Pump();
        h.Capture.Move(1919, 500);
        Assert.False(h.Capture.Remote);

        h.Engine.SetEnabled(true);
        h.EnterRight();
        h.Engine.SetListening(false);
        h.Capture.Pump();
        Assert.False(h.Capture.Remote);
        Assert.False(h.Capture.Listening);
        Assert.False(h.Engine.IsListening);
        Assert.Null(h.Engine.Current.ActiveDevice);
        Assert.Equal(MsgType.Leave, h.Last.Type);
    }

    [Fact]
    public void RefreshListening_RetriesOnlyWhenWanted()
    {
        var h = new Harness();
        h.Capture.ListenResult = false;
        h.Engine.SetListening(true);
        h.Capture.Pump();
        Assert.Equal(1, h.Capture.StartListeningCalls);
        Assert.False(h.Engine.IsListening);

        h.Capture.ListenResult = true;
        h.Engine.RefreshListening();
        h.Capture.Pump();
        Assert.Equal(2, h.Capture.StartListeningCalls);
        Assert.True(h.Engine.IsListening);

        h.Engine.SetListening(false);
        h.Engine.RefreshListening();
        h.Capture.Pump();
        Assert.Equal(2, h.Capture.StartListeningCalls);
        Assert.False(h.Capture.Listening);
    }

    [Fact]
    public async Task Controlled_InjectsFromController_AndLocalMovementTakesBack()
    {
        var h = new Harness().Ready(SideBySide());
        h.Engine.HandleRemote("R", MsgType.Enter, Payload(Protocol.PointFrame(MsgType.Enter, 100, 200)));
        Assert.Equal("R", h.Engine.Current.ControlledBy);
        h.Engine.HandleRemote("R", MsgType.MouseMove, Payload(Protocol.PointFrame(MsgType.MouseMove, 110, 210)));
        h.Engine.HandleRemote("X", MsgType.MouseMove, Payload(Protocol.PointFrame(MsgType.MouseMove, 999, 999)));
        h.Engine.HandleRemote("R", MsgType.Key, Payload(Protocol.KeyFrame(0x41, 0x1E, false, true)));
        h.Engine.HandleRemote("R", MsgType.MouseButton, Payload(Protocol.ButtonFrame(2, true)));
        h.Engine.HandleRemote("R", MsgType.MouseWheel, Payload(Protocol.WheelFrame(120, false)));
        Assert.Equal(new[] { "move 100,200", "move 110,210", $"key {new KeyStroke(0x41, 0x1E, false)} down", "button 2 down", "wheel 120 v" },
            h.Injector.Events.ToArray());

        // 小幅抖动（<= 40 像素）不收回；累计超过 40 像素收回控制权并通知对方
        h.Capture.Move(500, 500, dx: 15);
        h.Capture.Move(515, 500, dx: 15);
        Assert.Equal("R", h.Engine.Current.ControlledBy);
        h.Capture.Move(530, 500, dx: 15);
        Assert.Null(h.Engine.Current.ControlledBy);
        Assert.Equal(("R", MsgType.TakeBack), (h.Last.Peer, h.Last.Type));
        Assert.True(await RecordingInjector.WaitUntilAsync(() => h.Injector.PressedKeys.Count == 0 && h.Injector.PressedButtons.Count == 0), "收回控制权时应松开注入的键");
    }

    [Fact]
    public void ReceiveOff_RejectsInputAndReleasesController()
    {
        var h = new Harness().Ready(SideBySide());
        var policy = new EasyTierExt.PluginKit.ReceivePolicy();
        h.Engine.CanReceive = policy.Allows;
        var enter = Payload(Protocol.PointFrame(MsgType.Enter, 1, 1));
        h.Engine.HandleRemote("R", MsgType.Enter, enter);
        Assert.Null(h.Engine.Current.ControlledBy);
        Assert.Equal(MsgType.TakeBack, h.Last.Type);
        policy.Set("R", true);
        h.Engine.HandleRemote("R", MsgType.Enter, enter);
        Assert.Equal("R", h.Engine.Current.ControlledBy);
        policy.Set("R", false);
        h.Engine.RecheckReceiver();
        Assert.Null(h.Engine.Current.ControlledBy);
        Assert.Equal(MsgType.TakeBack, h.Last.Type);
    }

    [Fact]
    public void Controlled_LocalClickTakesBack()
    {
        var h = new Harness().Ready(SideBySide());
        h.Engine.HandleRemote("R", MsgType.Enter, Payload(Protocol.PointFrame(MsgType.Enter, 1, 1)));
        h.Capture.Button(1, down: true);
        Assert.Null(h.Engine.Current.ControlledBy);
        Assert.Equal(MsgType.TakeBack, h.Last.Type);
    }

    [Fact]
    public void Enter_RejectedWhenDisabledOrInjectorUnavailable()
    {
        var disabled = new Harness().Ready(SideBySide());
        disabled.Engine.SetEnabled(false);
        disabled.Engine.HandleRemote("R", MsgType.Enter, Payload(Protocol.PointFrame(MsgType.Enter, 1, 1)));
        Assert.Null(disabled.Engine.Current.ControlledBy);
        Assert.Equal(("R", MsgType.TakeBack), (disabled.Last.Peer, disabled.Last.Type));

        var unavailable = new Harness(injectorAvailable: false).Ready(SideBySide());
        unavailable.Engine.HandleRemote("R", MsgType.Enter, Payload(Protocol.PointFrame(MsgType.Enter, 1, 1)));
        Assert.Null(unavailable.Engine.Current.ControlledBy);
        Assert.Equal(("R", MsgType.TakeBack), (unavailable.Last.Peer, unavailable.Last.Type));
        Assert.Empty(unavailable.Injector.Events);
    }

    [Fact]
    public void ShowIdentify_PassesLocalMonitorsOnly()
    {
        var h = new Harness().Ready(SideBySide());
        h.Engine.ShowIdentify(new Dictionary<string, string> { ["L1"] = "1", ["R1"] = "2" });
        h.Capture.Pump();
        var labels = Assert.Single(h.Capture.Identified);
        var label = Assert.Single(labels);
        Assert.Equal(new IdentifyLabel(new PixelRect(0, 0, 1920, 1080), "1"), label);
    }

    [Fact]
    public void Dispose_ReturnsLocal_StopsListening_AndReleasesInjectedKeys()
    {
        var h = new Harness().Ready(SideBySide());
        h.EnterRight();
        h.Injector.Key(new KeyStroke(0x41, 0x1E, false), down: true);
        h.Capture.Immediate = true;
        h.Engine.Dispose();
        Assert.False(h.Capture.Remote);
        Assert.False(h.Capture.Listening);
        Assert.Empty(h.Injector.PressedKeys);
    }

    private static byte[] Payload(byte[] frame) => frame[5..];

    /// <summary>假的捕获端：Post 进入队列，由测试线程 Pump（测试线程即“输入线程”）。</summary>
    [Fact]
    public void PointerPosition_FromPixel_NormalizesAndClamps()
    {
        var m = new PlacedMonitor("D", "M", new PixelRect(100, 50, 200, 100), new LayoutRect(10, 20, 400, 200), 2, true);
        var p = PointerPosition.FromPixel(m, 199, 99);
        Assert.Equal(("D", "M"), (p.DeviceId, p.MonitorId));
        Assert.Equal(0.4975, p.X, 6);
        Assert.Equal(0.495, p.Y, 6);
        Assert.Equal((10 + 0.4975 * 400, 20 + 0.495 * 200), p.ToLayout(m.Layout));

        var outside = PointerPosition.FromPixel(m, -500, 9999);
        Assert.Equal((0.0, 1.0), (outside.X, outside.Y));
    }

    [Fact]
    public void Pointer_TracksLocalRemoteAndReturn()
    {
        var h = new Harness();
        Assert.Null(h.Engine.Pointer);
        h.Ready(SideBySide());

        h.Capture.Move(960, 270);
        var p = h.Engine.Pointer!;
        Assert.Equal(("L", "L1"), (p.DeviceId, p.MonitorId));
        Assert.Equal(960.5 / 1920, p.X, 6);
        Assert.Equal(270.5 / 1080, p.Y, 6);

        // 切到远端：指针在远端显示器上，随相对移动更新
        h.EnterRight(y: 540);
        Assert.Equal(("R", "R1"), (h.Engine.Pointer!.DeviceId, h.Engine.Pointer.MonitorId));
        h.Capture.Relative(959, 0);
        Assert.Equal(960.5 / 1920, h.Engine.Pointer!.X, 6);
        Assert.Equal(540.5 / 1080, h.Engine.Pointer.Y, 6);

        // 回到本机
        h.Capture.Relative(-2000, 0);
        Assert.False(h.Capture.Remote);
        Assert.Equal("L", h.Engine.Pointer!.DeviceId);

        // 停止监听后不再显示
        h.Engine.SetListening(false);
        h.Capture.Pump();
        Assert.Null(h.Engine.Pointer);
    }

    [Fact]
    public void Pointer_FollowsInjectedPositionWhileControlled()
    {
        var h = new Harness();
        h.Engine.UpdateSnapshot(SideBySide());
        h.Engine.HandleRemote("R", MsgType.Enter, Protocol.PointFrame(MsgType.Enter, 100, 200)[5..]);
        Assert.Equal("R", h.Engine.Current.ControlledBy);
        Assert.Equal(("L", "L1"), (h.Engine.Pointer!.DeviceId, h.Engine.Pointer.MonitorId));
        Assert.Equal(100.5 / 1920, h.Engine.Pointer.X, 6);

        h.Engine.HandleRemote("R", MsgType.MouseMove, Protocol.PointFrame(MsgType.MouseMove, 1900, 1000)[5..]);
        Assert.Equal(1900.5 / 1920, h.Engine.Pointer!.X, 6);
        Assert.Equal(1000.5 / 1080, h.Engine.Pointer.Y, 6);

        // 没有监听时，对方离开后不再显示它最后注入的位置
        h.Engine.HandleRemote("R", MsgType.Leave, []);
        Assert.Null(h.Engine.Pointer);
    }

    [Fact]
    public void MonitorPanel_OpensOnContext_OrOnSelectForOldHosts()
    {
        var panel = new MonitorPanelState();
        Assert.False(panel.Open);
        // 新主程序：左键只选中
        Assert.False(panel.OnSelect(hostSupportsContext: true));
        Assert.False(panel.Open);
        Assert.True(panel.OnContext());
        Assert.True(panel.Open);
        Assert.False(panel.OnContext());
        Assert.False(panel.OnSelect(hostSupportsContext: true));
        Assert.True(panel.Open);
        Assert.True(panel.Close());
        Assert.False(panel.Close());

        // 旧主程序不回传右键：左键选中即显示
        Assert.True(panel.OnSelect(hostSupportsContext: false));
        Assert.True(panel.Open);
    }

    private sealed class FakeCapture : IInputCapture, IIdentifyOverlay
    {
        private readonly Queue<Action> _queue = new();
        private IInputCaptureSink? _sink;

        public bool Immediate { get; set; }
        public bool Listening { get; private set; }
        public bool ListenResult { get; set; } = true;
        public int StartListeningCalls { get; private set; }
        public bool Remote { get; private set; }
        public (int X, int Y)? Park { get; private set; }
        public (int X, int Y)? LastExit { get; private set; }
        public List<IReadOnlyList<IdentifyLabel>> Identified { get; } = [];

        private IInputCaptureSink Sink => _sink ?? throw new InvalidOperationException("未启动");

        public void Start(IInputCaptureSink sink) => _sink = sink;

        public void Post(Action action)
        {
            if (Immediate)
            {
                action();
                return;
            }
            lock (_queue) _queue.Enqueue(action);
        }

        public void Pump()
        {
            while (true)
            {
                Action? action;
                lock (_queue)
                {
                    if (!_queue.TryDequeue(out action)) return;
                }
                action();
            }
        }

        public bool IsListening => Listening;

        public bool StartListening()
        {
            StartListeningCalls++;
            Listening = ListenResult;
            return ListenResult;
        }

        public void StopListening() => Listening = false;

        public void EnterRemote(int parkX, int parkY)
        {
            Remote = true;
            Park = (parkX, parkY);
        }

        public void ExitRemote(int x, int y)
        {
            Remote = false;
            LastExit = (x, y);
        }

        public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels) => Identified.Add(labels);

        public void Dispose()
        {
        }

        // 模拟平台捕获端的回调（远程模式与本地模式的路由由捕获端决定）
        public void Move(int x, int y, int dx = 0, int dy = 0)
        {
            Sink.OnPointerMoved(x, y, dx, dy);
            Pump();
        }

        public void Relative(int dx, int dy)
        {
            Sink.OnRelativeMove(dx, dy);
            Pump();
        }

        public void Button(int button, bool down)
        {
            Sink.OnButton(button, down);
            Pump();
        }

        public void Wheel(int delta, bool horizontal)
        {
            Sink.OnWheel(delta, horizontal);
            Pump();
        }

        public void Key(KeyStroke key, bool down)
        {
            Sink.OnKey(key, down);
            Pump();
        }

        public void Lost()
        {
            Sink.OnCaptureLost();
            Pump();
        }
    }

    private sealed class RecordingInjector(bool available) : InjectorBase
    {
        public ConcurrentQueue<string> Events { get; } = new();

        public override bool IsAvailable => available;

        protected override void InjectMove(int x, int y) => Events.Enqueue($"move {x},{y}");

        protected override void InjectButton(int button, bool down) => Events.Enqueue($"button {button} {(down ? "down" : "up")}");

        protected override void InjectWheel(int delta, bool horizontal) => Events.Enqueue($"wheel {delta} {(horizontal ? "h" : "v")}");

        protected override void InjectKey(KeyStroke key, bool down) => Events.Enqueue($"key {key} {(down ? "down" : "up")}");

        /// <summary>等待线程池上的注入完成（最多 3 秒）。</summary>
        public static async Task<bool> WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return true;
                await Task.Delay(10);
            }
            return condition();
        }
    }
}
