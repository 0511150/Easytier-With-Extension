using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Models;
using MouseShare.Engine;
using MouseShare.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 共享鼠标多组连通域控制权、合并/拆分规则、全网写入锁、InputEngine 控制门禁，
/// 以及宿主 ScreenLayoutView 多组自由排列与标题栏胶囊标签的测试。
/// </summary>
public sealed class MouseShareDomainAndLockTests
{
    private static MonitorInfo Mon(string id, int w = 1920, int h = 1080) =>
        new() { Id = id, X = 0, Y = 0, W = w, H = h, Scale = 1, Primary = true };

    private static DeviceEntry Dev(double x, double y, bool joined = true, string monId = "M1", int w = 1920, int h = 1080) =>
        new() { X = x, Y = y, Joined = joined, Rev = 10, MRev = 10, Monitors = [Mon(monId, w, h)] };

    private static HashSet<string> Online(params string[] ids) => new(ids, StringComparer.Ordinal);

    // ---------------- 多域划分与控制权 ----------------

    [Fact]
    public void MultiDomains_IsolatedDeviceCannotAcquire_AndControlIsScopedToDomain()
    {
        var doc = new LayoutDoc();
        // 域 {1,2} 相接，域 {3,4} 相接，设备 5 单独，设备 6 未加入画布
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        doc.Devices["3"] = Dev(6000, 0);
        doc.Devices["4"] = Dev(7920, 0);
        doc.Devices["5"] = Dev(0, 3000);
        doc.Devices["6"] = Dev(0, 0, joined: false);
        var online = Online("1", "2", "3", "4", "5", "6");

        var initial = DomainControl.Compute(doc, online);
        Assert.True(initial.CanAcquireControl("1"));
        Assert.True(initial.CanAcquireControl("3"));
        Assert.False(initial.CanAcquireControl("5"));
        Assert.False(initial.CanAcquireControl("6"));

        // 5 与 6 无法获取控制权
        Assert.False(DomainControl.ToggleControl(doc, online, "5").Changed);
        Assert.False(DomainControl.ToggleControl(doc, online, "6").Changed);

        // 1 获取 {1,2} 的控制权：只能控 2，不能控 3/4/5/6
        var r1 = DomainControl.ToggleControl(doc, online, "1");
        Assert.True(r1.Changed && r1.Acquired);

        var after1 = DomainControl.Compute(doc, online);
        Assert.Equal("1", after1.ControllerOf("1"));
        Assert.Equal("1", after1.ControllerOf("2"));
        Assert.Null(after1.ControllerOf("3"));
        Assert.Null(after1.ControllerOf("5"));
        Assert.True(after1.CanControl("1", "2"));
        Assert.False(after1.CanControl("2", "1"));
        Assert.False(after1.CanControl("1", "3"));
        Assert.False(after1.CanControl("1", "4"));
        Assert.False(after1.CanControl("1", "5"));

        // 3 独立获取 {3,4} 的控制权，与 {1,2} 互不干扰
        var r3 = DomainControl.ToggleControl(doc, online, "3");
        Assert.True(r3.Changed && r3.Acquired);
        var after3 = DomainControl.Compute(doc, online);
        Assert.True(after3.CanControl("1", "2"));
        Assert.True(after3.CanControl("3", "4"));
        Assert.False(after3.CanControl("3", "1"));
    }

    [Fact]
    public void SameDomain_PreemptAndRelease_WorkCleanly()
    {
        var doc = new LayoutDoc();
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        var online = Online("1", "2");

        Assert.True(DomainControl.ToggleControl(doc, online, "1").Acquired);

        // 2 抢占 1 的控制权
        var preempt = DomainControl.ToggleControl(doc, online, "2");
        Assert.True(preempt.Changed && preempt.Acquired);
        Assert.Equal("1", preempt.Preempted);

        var state = DomainControl.Compute(doc, online);
        Assert.True(state.CanControl("2", "1"));
        Assert.False(state.CanControl("1", "2"));

        // 2 再次点击主动释放
        var release = DomainControl.ToggleControl(doc, online, "2");
        Assert.True(release.Changed && !release.Acquired);
        var released = DomainControl.Compute(doc, online);
        Assert.Null(released.ControllerOf("1"));
        Assert.Null(released.ControllerOf("2"));
    }

    [Fact]
    public void Merge_IntoControlledDomain_NewcomerLosesControlEvenIfPreviouslyControlled()
    {
        var doc = new LayoutDoc();
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        doc.Devices["3"] = Dev(6000, 0);
        doc.Devices["4"] = Dev(7920, 0);
        var online = Online("1", "2", "3", "4");

        // 1 控制 {1,2}，3 控制 {3,4}
        Assert.True(DomainControl.ToggleControl(doc, online, "1").Acquired);
        Assert.True(DomainControl.ToggleControl(doc, online, "3").Acquired);
        var before = DomainControl.Compute(doc, online);

        // 把原持控的 1 直接拖到 {3,4} 旁边（与 4 相接）：原域 {3,4} 已有控制权，3 保留，1 失去控制权
        doc.Devices["1"].X = 9840;
        doc.Devices["1"].Y = 0;
        DomainControl.ReconcileAfterLayoutEdit(doc, online, before, "1");

        var after = DomainControl.Compute(doc, online);
        Assert.Equal("3", after.ControllerOf("1"));
        Assert.Equal("3", after.ControllerOf("3"));
        Assert.Equal("3", after.ControllerOf("4"));
        Assert.True(after.CanControl("3", "1"));
        Assert.False(after.CanControl("1", "3"));
        Assert.Null(after.ControllerOf("2"));
    }

    [Fact]
    public void Merge_IntoUncontrolledDomain_ControlledNewcomerGainsControl()
    {
        var doc = new LayoutDoc();
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        doc.Devices["3"] = Dev(6000, 0);
        doc.Devices["4"] = Dev(7920, 0);
        var online = Online("1", "2", "3", "4");

        // 1 控制 {1,2}；{3,4} 无控制权
        Assert.True(DomainControl.ToggleControl(doc, online, "1").Acquired);
        var before = DomainControl.Compute(doc, online);

        // 把 1 直接拖到无控制权的 {3,4} 旁：1 获得合并后域 {1,3,4} 的控制权
        doc.Devices["1"].X = 9840;
        doc.Devices["1"].Y = 0;
        DomainControl.ReconcileAfterLayoutEdit(doc, online, before, "1");

        var after = DomainControl.Compute(doc, online);
        Assert.Equal("1", after.ControllerOf("1"));
        Assert.Equal("1", after.ControllerOf("3"));
        Assert.Equal("1", after.ControllerOf("4"));
        Assert.True(after.CanControl("1", "3"));
        Assert.True(after.CanControl("1", "4"));
        Assert.Null(after.ControllerOf("2"));
    }

    [Fact]
    public void DetachToStandalone_RevokesControlImmediately_AndSubsequentJoinDoesNotInherit()
    {
        var doc = new LayoutDoc();
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        doc.Devices["3"] = Dev(6000, 0);
        doc.Devices["4"] = Dev(7920, 0);
        var online = Online("1", "2", "3", "4");

        Assert.True(DomainControl.ToggleControl(doc, online, "1").Acquired);

        // 第一次拖动：1 拖到空白处变单独 -> 立即失去控制权
        var beforeDetach = DomainControl.Compute(doc, online);
        doc.Devices["1"].X = 0;
        doc.Devices["1"].Y = 3000;
        DomainControl.ReconcileAfterLayoutEdit(doc, online, beforeDetach, "1");
        Assert.False(doc.EnsureControls()["1"].Active);

        // 第二次拖动：已失去控制权的 1 再拖入无控域 {3,4} -> 合并后仍无控制权
        var beforeJoin = DomainControl.Compute(doc, online);
        doc.Devices["1"].X = 9840;
        doc.Devices["1"].Y = 0;
        DomainControl.ReconcileAfterLayoutEdit(doc, online, beforeJoin, "1");
        Assert.Null(DomainControl.Compute(doc, online).ControllerOf("1"));
    }

    [Fact]
    public void BridgeTwoControlledDomains_KeepsEarlierController()
    {
        var doc = new LayoutDoc();
        // {1,2} 占 [0, 3840]，{3,4} 占 [5760, 9600]，中间恰好留一个 1920 宽的空位给 5
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        doc.Devices["3"] = Dev(5760, 0);
        doc.Devices["4"] = Dev(7680, 0);
        doc.Devices["5"] = Dev(0, 3000);
        var online = Online("1", "2", "3", "4", "5");

        // 1 先获得控制权，3 后获得控制权
        Assert.True(DomainControl.ToggleControl(doc, online, "1").Acquired);
        Assert.True(DomainControl.ToggleControl(doc, online, "3").Acquired);
        Assert.True(doc.Controls!["1"].Since < doc.Controls["3"].Since);

        var before = DomainControl.Compute(doc, online);
        // 拖入 5 同时桥接 {1,2} 与 {3,4}
        doc.Devices["5"].X = 3840;
        doc.Devices["5"].Y = 0;
        DomainControl.ReconcileAfterLayoutEdit(doc, online, before, "5");

        var after = DomainControl.Compute(doc, online);
        Assert.Equal("1", after.ControllerOf("1"));
        Assert.Equal("1", after.ControllerOf("3"));
        Assert.Equal("1", after.ControllerOf("5"));
        Assert.False(doc.Controls["3"].Active);
    }

    [Fact]
    public void OfflinePeer_DropsLocalControlAndPrunesClaim()
    {
        var doc = new LayoutDoc();
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        Assert.True(DomainControl.ToggleControl(doc, Online("1", "2"), "1").Acquired);

        // 2 离线后 1 变单独：PruneInvalidLocalControl 撤销 1 的控制声明
        Assert.True(DomainControl.PruneInvalidLocalControl(doc, Online("1"), "1"));
        Assert.False(doc.Controls!["1"].Active);
        Assert.False(DomainControl.Compute(doc, Online("1")).CanAcquireControl("1"));
    }

    // ---------------- Geometry 孤立放置与不强制贴边 ----------------

    [Fact]
    public void PlaceIsolated_LeavesGapWithoutTouching_AndResolveNoOverlapKeepsIsolatedApart()
    {
        var doc = new LayoutDoc();
        doc.Devices["1"] = Dev(0, 0);
        doc.Devices["2"] = Dev(1920, 0);
        doc.Devices["5"] = Dev(0, 0, joined: false);

        var (x, y) = Geometry.PlaceIsolated(doc, ["1", "2"], "5");
        doc.Devices["5"].X = x;
        doc.Devices["5"].Y = y;
        doc.Devices["5"].Joined = true;

        var all = Geometry.PlaceAll(doc, ["1", "2", "5"]);
        var mine = all.Where(m => m.DeviceId == "5").ToList();
        var others = all.Where(m => m.DeviceId != "5").ToList();
        Assert.False(Geometry.Overlaps(mine, others, 0, 0));
        Assert.False(Geometry.Touching(mine, others, 0, 0));

        // 修改单独设备缩放时 ResolveNoOverlap 不应把它吸回 {1,2}
        Assert.Equal((0, 0), Geometry.ResolveNoOverlap(mine, others));
    }

    // ---------------- 分布式写入锁 ----------------

    [Fact]
    public void LayoutWriteLock_AcquireConflictLeaseAndDisconnect()
    {
        var lockA = new LayoutWriteLock("dev-a");
        var lockB = new LayoutWriteLock("dev-b");

        // A 获取锁，B 收到后被锁定
        Assert.True(lockA.TryAcquireLocal(1000, out var acqA));
        Assert.True(lockB.OnRemote("dev-a", acqA, 1000, out bool lostB, out _));
        Assert.False(lostB);
        Assert.True(lockB.IsLockedByOther(1000));
        Assert.False(lockB.TryAcquireLocal(1100, out _));

        // 续约后不超时，超过租期后自动过期
        Assert.False(lockA.TryRenewLocal(2000, out _));
        Assert.True(lockA.TryRenewLocal(3600, out var renewA));
        Assert.NotNull(renewA);
        lockB.OnRemote("dev-a", renewA!, 3600, out _, out _);
        Assert.True(lockB.IsLockedByOther(10_000));
        Assert.False(lockB.IsLockedByOther(12_000));

        // 并发争抢：双方同刻 Token=1，字典序小的 dev-a 在两端都胜出
        var raceA = new LayoutWriteLock("dev-a");
        var raceB = new LayoutWriteLock("dev-b");
        Assert.True(raceA.TryAcquireLocal(5000, out var mA));
        Assert.True(raceB.TryAcquireLocal(5000, out var mB));
        Assert.Equal(mA.Token, mB.Token);

        // A 收到 B：A 胜出并回发自身锁快照
        Assert.False(raceA.OnRemote("dev-b", mB, 5010, out bool aLost, out var replyA));
        Assert.False(aLost);
        Assert.NotNull(replyA);
        Assert.Equal("dev-a", raceA.CurrentHolder(5010));

        // B 收到 A：B 落败（localLost = true），收敛为 dev-a 持锁
        Assert.True(raceB.OnRemote("dev-a", mA, 5010, out bool bLost, out _));
        Assert.True(bLost);
        Assert.Equal("dev-a", raceB.CurrentHolder(5010));

        // A 断线：B 立即解锁
        Assert.True(raceB.OnPeerDisconnected("dev-a"));
        Assert.Null(raceB.CurrentHolder(5020));
    }

    // ---------------- InputEngine 控制权门禁 ----------------

    [Fact]
    public void InputEngine_CanControl_BlocksEntryAndSwitch_AndReturnsOnRevoke()
    {
        var sent = new List<(string Peer, MsgType Type)>();
        var capture = new SimpleFakeCapture();
        var injector = new SimpleFakeInjector();
        using var engine = new InputEngine(capture, injector, capture, (p, f) =>
        {
            sent.Add((p, Protocol.TypeOf(f)));
            return true;
        }) { EdgePushPixels = 0 };

        var doc = new LayoutDoc();
        doc.Devices["L"] = Dev(0, 0);
        doc.Devices["R"] = Dev(1920, 0);
        doc.Devices["S"] = Dev(3840, 0);
        engine.UpdateSnapshot(new LayoutSnapshot("L", Geometry.PlaceAll(doc, ["L", "R", "S"])));
        engine.SetListening(true);
        capture.Pump();

        bool allowR = false;
        bool allowS = false;
        engine.CanControl = target => (target == "R" && allowR) || (target == "S" && allowS);

        // 无控制权时推右边缘无法跨入 R
        capture.Move(1919, 500);
        Assert.False(capture.Remote);
        Assert.Empty(sent);

        // 获得控制权后可进入 R，但 S 不在允许集合内时无法从 R 跨入 S
        allowR = true;
        capture.Move(1919, 500);
        Assert.True(capture.Remote);
        Assert.Equal("R", engine.Current.TargetDevice);

        capture.Relative(2500, 0);
        Assert.Equal("R", engine.Current.TargetDevice);

        // 控制权被撤销后调用 RecheckController 立即退回本机
        allowR = false;
        engine.RecheckController();
        capture.Pump();
        Assert.False(capture.Remote);
        Assert.Contains(sent, x => x == ("R", MsgType.Leave));
    }

    // ---------------- 宿主 Headless UI：多组画布、写入锁取消与标题栏胶囊 ----------------

    [AvaloniaFact]
    public void ScreenLayoutView_FreeGroups_AllowsDetaching_AndLockCancelsActiveDrag()
    {
        var actions = new List<(string Action, JsonElement Value)>();
        var view = new ScreenLayoutView(
            new UiItem { Key = "layout", Type = "screen_layout" },
            JsonSerializer.SerializeToElement(new
            {
                free_groups = true,
                drag_events = true,
                screens = new object[]
                {
                    new { id = "1|M1", group = "1", x = 0, y = 0, w = 1920, h = 1080, number = "1", title = "Gaming", tone = "self", badge = "主控", badge_severity = "success" },
                    new { id = "2|M1", group = "2", x = 1920, y = 0, w = 1920, h = 1080, number = "2", title = "OsakaStar", tone = "peer" }
                }
            }),
            (action, value) =>
            {
                actions.Add((action, value.Clone()));
                return Task.CompletedTask;
            });

        var window = new Window { Width = 900, Height = 500, Content = view.Root };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 初始相接有 1 条绿色连接边，且主控角标已绘制
            Assert.Single(view.EdgeBars);
            var tile1 = view.GetTile("1|M1")!;
            Assert.Contains(tile1.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "主控");

            // 拖动 2 向右远离 1 并松手：发出 drag_start 和 move，且松手后保持分离（不强制贴回 1）
            var tile2 = view.GetTile("2|M1")!;
            var start = tile2.TranslatePoint(new Point(tile2.Bounds.Width / 2, tile2.Bounds.Height / 2), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(start.X + 120, start.Y + 40));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(actions, a => a.Action == "drag_start");

            window.MouseUp(new Point(start.X + 120, start.Y + 40), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(actions, a => a.Action == "move");
            Assert.Empty(view.EdgeBars);

            // 拖动途中收到他人持锁的 locked: true -> 立即取消本机拖动并显示锁定提示
            var tile2After = view.GetTile("2|M1")!;
            var start2 = tile2After.TranslatePoint(new Point(tile2After.Bounds.Width / 2, tile2After.Bounds.Height / 2), window)!.Value;
            window.MouseDown(start2, MouseButton.Left);
            window.MouseMove(new Point(start2.X + 30, start2.Y));
            Dispatcher.UIThread.RunJobs();
            Assert.True(view.IsDragging);

            view.Update(JsonSerializer.SerializeToElement(new
            {
                free_groups = true,
                drag_events = true,
                locked = true,
                lock_hint = "Gaming 正在调整屏幕排列…",
                screens = new object[]
                {
                    new { id = "1|M1", group = "1", x = 0, y = 0, w = 1920, h = 1080, number = "1", title = "Gaming", tone = "self", locked = true }
                }
            }));
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.IsDragging);
            Assert.True(view.IsCanvasLocked);
            Assert.Equal("Gaming 正在调整屏幕排列…", view.LockHint);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void HeaderChips_RenderClickablePillsInlineWithTitle_AndClearWhenEmpty()
    {
        var clicks = new List<(string Key, string Action, string? RowId)>();
        var window = new Window { Width = 800, Height = 420 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, ev) =>
        {
            clicks.Add((ev.Key, ev.Action, ev.RowId));
            return Task.CompletedTask;
        }, viewport);

        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "arrange",
                    Title = "屏幕排列",
                    HeaderItems =
                    [
                        new UiItem
                        {
                            Key = "unjoined_devices",
                            Type = "chips",
                            Value = JsonSerializer.SerializeToElement(new object[]
                            {
                                new { id = "dev5", text = "MacBookKiller", pill = true, severity = "success", tip = "点击加入画布" }
                            })
                        },
                        new UiItem { Key = "btn_identify", Type = "button", Label = "识别" }
                    ],
                    Items = [new UiItem { Key = "layout", Type = "screen_layout" }]
                }
            ]
        };

        var root = renderer.Render("mouse-share", "main", schema, null);
        window.Content = root;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var chipText = root.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "MacBookKiller");
            var chipPos = chipText.TranslatePoint(new Point(chipText.Bounds.Width / 2, chipText.Bounds.Height / 2), window)!.Value;
            window.MouseDown(chipPos, MouseButton.Left);
            window.MouseUp(chipPos, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(clicks, c => c == ("unjoined_devices", "click", "dev5"));

            // 更新为空数组后胶囊消失
            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["unjoined_devices"] = JsonSerializer.SerializeToElement(Array.Empty<object>())
            });
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(root.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "MacBookKiller");
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class SimpleFakeCapture : IInputCapture, IIdentifyOverlay
    {
        private readonly Queue<Action> _queue = new();
        private IInputCaptureSink? _sink;
        public bool IsListening { get; private set; }
        public bool Remote { get; private set; }
        public void Start(IInputCaptureSink sink) => _sink = sink;
        public bool StartListening() => IsListening = true;
        public void StopListening() { IsListening = false; Remote = false; }
        public void EnterRemote(int parkX, int parkY) => Remote = true;
        public void ExitRemote(int x, int y) => Remote = false;
        public void Post(Action action) { lock (_queue) _queue.Enqueue(action); }
        public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels) { }
        public void Dispose() { }
        public void Pump()
        {
            while (true)
            {
                Action? a;
                lock (_queue) _queue.TryDequeue(out a);
                if (a is null) return;
                a();
            }
        }
        public void Move(int x, int y) { Pump(); _sink?.OnPointerMoved(x, y, 0, 0); Pump(); }
        public void Relative(int dx, int dy) { Pump(); _sink?.OnRelativeMove(dx, dy); Pump(); }
    }

    private sealed class SimpleFakeInjector : IInputInjector
    {
        public bool IsAvailable => true;
        public void MoveTo(int x, int y) { }
        public void Button(int button, bool down) { }
        public void Wheel(int delta, bool horizontal) { }
        public void Key(KeyStroke key, bool down) { }
        public void ReleaseKeys(IReadOnlyList<KeyStroke> keys) { }
        public void ReleaseAll() { }
    }
}
