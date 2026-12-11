using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using PeerSpeedTest;
using PeerSpeedTest.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>对端测速页面由状态派生：各状态显示哪些区域、值内容、旧主程序降级，以及同一状态重复构建结果一致。</summary>
public sealed class PeerSpeedTestUiTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 10, 0, 0);

    internal static PeerView Peer(string id = "n|10.0.0.2", string host = "OSAKASTAR", bool compatible = true, int maxStreams = 8) =>
        new(id, "home", host, "10.0.0.2", "relay", "190 ms", compatible, maxStreams, null);

    internal static SpeedTestTarget TargetOf(PeerView p) => new(p.Id, p.Hostname, p.Ipv4, p.RouteType, p.NetworkName, p.Latency, p.MaxStreams);

    internal static SpeedPageModel Model(SpeedTestStateMachine m, IReadOnlyList<PeerView>? peers = null, IReadOnlyList<HistoryEntry>? history = null,
        bool? curve = null, string? expanded = null, IncomingView? incoming = null, string? notice = null, DateTime? now = null) =>
        new(m.Snapshot(), peers ?? [Peer(), Peer("n|10.0.0.3", "DESKTOP-PC")], incoming, incoming is not null, notice,
            history ?? [], curve, expanded, 8, now ?? T0.AddSeconds(5));

    internal static (SpeedTestStateMachine M, int RunId) Machine(SpeedTestPhase phase)
    {
        var m = new SpeedTestStateMachine();
        if (phase == SpeedTestPhase.Idle) return (m, 0);
        m.Configure(TargetOf(Peer()));
        if (phase == SpeedTestPhase.Configuring) return (m, 0);
        int runId = m.Start(4, T0)!.Value;
        if (phase == SpeedTestPhase.Pending) return (m, runId);
        if (phase == SpeedTestPhase.Failed)
        {
            m.Fail(runId, "对方拒绝了测速请求");
            return (m, runId);
        }
        if (phase == SpeedTestPhase.Cancelled)
        {
            m.Cancel(runId);
            return (m, runId);
        }
        m.Accept(runId);
        m.SetPing(runId, new PingResult(20, 20, 134, 120, 150, 0.8));
        m.Advance(runId, SpeedTestStage.Upload);
        for (int i = 1; i <= 90; i++) m.AddSample(runId, SpeedTestStage.Upload, new SpeedSample(i / 10.0, 42.8e6));
        if (phase == SpeedTestPhase.Running) return (m, runId);
        m.SetUpload(runId, new PhaseResult { AverageBps = 42.8e6, TotalBytes = 80_000_000 });
        m.Advance(runId, SpeedTestStage.Download);
        m.AddSample(runId, SpeedTestStage.Download, new SpeedSample(0.1, 185e6));
        m.SetDownload(runId, new PhaseResult { AverageBps = 185e6, TotalBytes = 300_000_000 });
        m.Complete(runId);
        return (m, runId);
    }

    private static string Json(object? v) => JsonSerializer.Serialize(v);

    private static JsonElement El(object? v) => JsonSerializer.SerializeToElement(v);

    [Fact]
    public void Idle_ShowsOnlyPeerList_NoConsoleChartOrStop()
    {
        var (m, _) = Machine(SpeedTestPhase.Idle);
        var model = Model(m);
        var vis = SpeedTestUi.Visibility(model);
        Assert.True(vis[SpeedTestUi.KeyPeers]);
        Assert.False(vis[SpeedTestUi.KeyNotice]);
        Assert.False(vis[SpeedTestUi.SectionConsole]);
        Assert.False(vis[SpeedTestUi.KeyChart]);
        Assert.False(vis[SpeedTestUi.KeyMetrics]);
        Assert.False(vis[SpeedTestUi.KeyTask]);

        var values = SpeedTestUi.BuildValues(model, modern: true);
        var rows = El(values[SpeedTestUi.KeyPeers]).EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.True(r.GetProperty("can_single").GetBoolean());
            Assert.True(r.GetProperty("can_multi").GetBoolean());
        });
        Assert.Equal("RELAY · 190 ms", rows[0].GetProperty("subtitle").GetString());
        Assert.Equal(UiTones.Success, rows[0].GetProperty("dot").GetString());

        // 新布局：全部区域都在 Schema 里，按状态隐藏
        var schema = SpeedTestUi.BuildSchema(model, modern: true);
        var peerActions = schema.Sections[0].Items.Single(i => i.Key == SpeedTestUi.KeyPeers).RowActions!;
        Assert.Equal(["单线程", "多线程"], peerActions.Select(a => a.Label));
        Assert.Equal([SpeedTestUi.ActionTestSingle, SpeedTestUi.ActionTestMulti], peerActions.Select(a => a.Id));
        var console = schema.Sections.Single(s => s.Id == SpeedTestUi.SectionConsole);
        Assert.True(console.Hidden);
        // 测速记录收在“测速记录”按钮里：平时不在页面上，打开后是锚在按钮下的浮层；当前测速占满剩余高度
        Assert.DoesNotContain(schema.Sections, s => s.Id == SpeedTestUi.SectionHistory);
        Assert.True(console.Fill);
        Assert.Contains(schema.Sections[0].HeaderItems!, i => i.Key == SpeedTestUi.KeyHistoryButton);
        var open = SpeedTestUi.BuildSchema(model with { HistoryOpen = true }, modern: true);
        Assert.Equal(SpeedTestUi.KeyHistoryButton, open.Sections.Single(s => s.Id == SpeedTestUi.SectionHistory).Overlay);
        Assert.True(console.Items.Single(i => i.Key == SpeedTestUi.KeyChart).Hidden);

        // 支持顶栏控件时：刷新 / 测速记录移到顶栏，节点卡片不显示“网络测速”标题与 HeaderItems
        var titled = SpeedTestUi.BuildSchema(model with { TitleBarTools = true, HistoryOpen = true }, modern: true);
        var tools = titled.Sections.Single(s => s.Id == SpeedTestUi.SectionTitleTools);
        Assert.Equal("title", tools.Layout);
        Assert.Equal([SpeedTestUi.KeyRefresh, SpeedTestUi.KeyHistoryButton], tools.Items.Select(i => i.Key));
        var speed = titled.Sections.Single(s => s.Id == SpeedTestUi.SectionSpeed);
        Assert.Equal(string.Empty, speed.Title);
        Assert.Null(speed.HeaderItems);
        Assert.Equal(SpeedTestUi.KeyHistoryButton, titled.Sections.Single(s => s.Id == SpeedTestUi.SectionHistory).Overlay);
    }

    [Fact]
    public void NoPeers_ShowsCompactNotice_NotAnEmptyList()
    {
        var (m, _) = Machine(SpeedTestPhase.Idle);
        var model = Model(m, peers: []);
        var vis = SpeedTestUi.Visibility(model);
        Assert.True(vis[SpeedTestUi.KeyNotice]);
        Assert.False(vis[SpeedTestUi.KeyPeers]);
        Assert.Contains("暂无可测速节点", (string)SpeedTestUi.BuildValues(model, true)[SpeedTestUi.KeyNotice]!);

        // 旧布局：没有节点时不放表格
        var legacy = SpeedTestUi.BuildSchema(model, modern: false);
        var keys = legacy.Sections.SelectMany(s => s.Items).Select(i => i.Key).ToList();
        Assert.DoesNotContain(SpeedTestUi.KeyPeersTable, keys);
        Assert.Contains(SpeedTestUi.KeyNotice, keys);

        // 服务异常提示优先
        var bad = Model(m, peers: [], notice: "暂无在线虚拟网络");
        Assert.Equal("暂无在线虚拟网络", SpeedTestUi.BuildValues(bad, true)[SpeedTestUi.KeyNotice]);
    }

    [Fact]
    public void Pending_ShowsOnlyWaitCardAndTargetRow()
    {
        var (m, _) = Machine(SpeedTestPhase.Pending);
        var model = Model(m);
        var vis = SpeedTestUi.Visibility(model);
        Assert.True(vis[SpeedTestUi.SectionConsole]);
        Assert.True(vis[SpeedTestUi.KeyTask]);
        Assert.False(vis[SpeedTestUi.KeyMetrics]);
        Assert.False(vis[SpeedTestUi.KeyChart]);

        var values = SpeedTestUi.BuildValues(model, true);
        var task = El(values[SpeedTestUi.KeyTask]);
        Assert.True(task.GetProperty("busy").GetBoolean());
        Assert.Equal("等待对端接受测速请求", task.GetProperty("text").GetString());
        Assert.Contains("25 秒后失效", task.GetProperty("sub").GetString());
        Assert.Equal(SpeedTestUi.TaskCancel, task.GetProperty("actions")[0].GetProperty("id").GetString());

        var rows = El(values[SpeedTestUi.KeyPeers]).EnumerateArray().ToList();
        var row = Assert.Single(rows);
        Assert.False(row.GetProperty("can_single").GetBoolean());
        Assert.False(row.GetProperty("can_multi").GetBoolean());
        Assert.Equal("等待确认", row.GetProperty("status").GetProperty("text").GetString());
    }

    [Fact]
    public void Running_ExpandsLiveMetricsChartProgressAndStop()
    {
        var (m, _) = Machine(SpeedTestPhase.Running);
        var model = Model(m);
        var vis = SpeedTestUi.Visibility(model);
        Assert.True(vis[SpeedTestUi.KeyTask]);
        Assert.True(vis[SpeedTestUi.KeyMetrics]);
        Assert.True(vis[SpeedTestUi.KeyChart]);

        var values = SpeedTestUi.BuildValues(model, true);
        var task = El(values[SpeedTestUi.KeyTask]);
        Assert.Equal("上传阶段 · 9 / 15 秒", task.GetProperty("text").GetString());
        Assert.Equal(60, task.GetProperty("progress").GetDouble(), 1);
        Assert.Equal(SpeedTestUi.TaskStop, task.GetProperty("actions")[0].GetProperty("id").GetString());

        var metrics = El(values[SpeedTestUi.KeyMetrics]);
        var items = metrics.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal("实时上传", items[0].GetProperty("label").GetString());
        Assert.Equal("43", items[0].GetProperty("value").GetString());
        Assert.Equal("Mbps", items[0].GetProperty("unit").GetString());
        Assert.Equal("—", items[1].GetProperty("value").GetString());

        // 用户在测速中收起曲线：只影响界面
        var collapsed = Model(m, curve: false);
        Assert.False(SpeedTestUi.Visibility(collapsed)[SpeedTestUi.KeyChart]);
        Assert.Equal(SpeedTestPhase.Running, collapsed.Test.Phase);
    }

    [Fact]
    public void Completed_CollapsesToSummary_UnlessUserExpandedCurve()
    {
        var (m, _) = Machine(SpeedTestPhase.Completed);
        var model = Model(m);
        var vis = SpeedTestUi.Visibility(model);
        Assert.False(vis[SpeedTestUi.KeyTask]);
        Assert.True(vis[SpeedTestUi.KeyMetrics]);
        Assert.False(vis[SpeedTestUi.KeyChart]);

        var metrics = El(SpeedTestUi.BuildValues(model, true)[SpeedTestUi.KeyMetrics]);
        Assert.Equal("测速完成", metrics.GetProperty("title").GetString());
        Assert.Equal("success", metrics.GetProperty("severity").GetString());
        var items = metrics.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("label").GetString(), i.GetProperty("value").GetString())).ToList();
        Assert.Equal([("上传", "43"), ("下载", "185"), ("延迟", "134")], items);
        Assert.Equal("查看曲线 ⌄", metrics.GetProperty("actions")[0].GetProperty("label").GetString());

        // 用户正在看曲线（明确展开过）时完成不会强制收起
        var expanded = Model(m, curve: true);
        Assert.True(SpeedTestUi.Visibility(expanded)[SpeedTestUi.KeyChart]);
        Assert.Equal("收起曲线 ⌃", El(SpeedTestUi.BuildValues(expanded, true)[SpeedTestUi.KeyMetrics]).GetProperty("actions")[0].GetProperty("label").GetString());

        // 测速完成后节点行仍可直接点“单线程”或“多线程”重新测速
        var rows = El(SpeedTestUi.BuildValues(model, true)[SpeedTestUi.KeyPeers]).EnumerateArray().ToList();
        Assert.All(rows, r =>
        {
            Assert.True(r.GetProperty("can_single").GetBoolean());
            Assert.True(r.GetProperty("can_multi").GetBoolean());
        });
    }

    [Theory]
    [InlineData(SpeedTestPhase.Cancelled, "warning", "已取消测速")]
    [InlineData(SpeedTestPhase.Failed, "error", "测速失败")]
    public void CancelledOrFailed_ReleaseChartAndMetrics(SpeedTestPhase phase, string severity, string text)
    {
        var (m, _) = Machine(phase);
        var model = Model(m);
        var vis = SpeedTestUi.Visibility(model);
        Assert.True(vis[SpeedTestUi.KeyTask]);
        Assert.False(vis[SpeedTestUi.KeyMetrics]);
        Assert.False(vis[SpeedTestUi.KeyChart]);
        var task = El(SpeedTestUi.BuildValues(model, true)[SpeedTestUi.KeyTask]);
        Assert.Equal(severity, task.GetProperty("severity").GetString());
        Assert.Equal(text, task.GetProperty("text").GetString());
        var ids = task.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList();
        Assert.Equal([SpeedTestUi.TaskRetry, SpeedTestUi.TaskDismiss], ids);

        // 旧布局同样不放曲线 / 指标
        var keys = SpeedTestUi.BuildSchema(model, false).Sections.SelectMany(s => s.Items).Select(i => i.Key).ToList();
        Assert.DoesNotContain(SpeedTestUi.KeyChart, keys);
        Assert.DoesNotContain(SpeedTestUi.KeyLive, keys);
        Assert.Contains(SpeedTestUi.KeyDismiss, keys);
    }

    [Fact]
    public void Timeout_ShowsWaitTimeout()
    {
        var (m, runId) = Machine(SpeedTestPhase.Pending);
        m.Timeout(runId, "对方 30 秒内未同意，请求已失效");
        var task = El(SpeedTestUi.BuildValues(Model(m), true)[SpeedTestUi.KeyTask]);
        Assert.Equal("等待超时", task.GetProperty("text").GetString());
        Assert.Contains("30 秒内未同意", task.GetProperty("sub").GetString());
    }

    [Fact]
    public void SameState_BuildsIdenticalSchemaAndValues()
    {
        foreach (var phase in Enum.GetValues<SpeedTestPhase>())
        {
            var (m, _) = Machine(phase);
            var h = new HistoryEntry { Id = "a", Hostname = "X", Time = T0, UpMbps = 1, DownMbps = 2 };
            foreach (bool modern in new[] { true, false })
            {
                var a = Model(m, history: [h], expanded: "a");
                var b = Model(m, history: [h], expanded: "a");
                Assert.Equal(Json(SpeedTestUi.BuildSchema(a, modern)), Json(SpeedTestUi.BuildSchema(b, modern)));
                Assert.Equal(Json(SpeedTestUi.BuildValues(a, modern)), Json(SpeedTestUi.BuildValues(b, modern)));
                Assert.Equal(SpeedTestUi.StructureSignature(a), SpeedTestUi.StructureSignature(b));
            }
        }
    }

    [Fact]
    public void Configuring_ModernFallbackShowsThreadButtons_LegacyShowsInlineRow()
    {
        var (m, _) = Machine(SpeedTestPhase.Configuring);
        var model = Model(m);
        var task = El(SpeedTestUi.BuildValues(model, true)[SpeedTestUi.KeyTask]);
        var ids = task.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList();
        Assert.Equal(["streams:1", "streams:8", "cancel"], ids);

        var legacy = SpeedTestUi.BuildSchema(model, false);
        var config = legacy.Sections.Single(s => s.Id == SpeedTestUi.SectionConfig);
        Assert.Equal(["cfg_status", "cfg_streams", "btn_start", "btn_cancel"], config.Items.Select(i => i.Key));
        Assert.Equal(["单线程", "多线程"], config.Items[1].Options!.Select(o => o.Label));

        // 对端只支持 1 线程：行操作只显示“单线程”，隐藏“多线程”
        var old = Peer(maxStreams: 1);
        var m2 = new SpeedTestStateMachine();
        m2.Configure(TargetOf(old));
        var model2 = Model(m2, peers: [old]);
        var task2 = El(SpeedTestUi.BuildValues(model2, true)[SpeedTestUi.KeyTask]);
        Assert.Contains("最多支持 1 线程", task2.GetProperty("sub").GetString());
        Assert.True(task2.GetProperty("actions")[1].GetProperty("disabled").GetBoolean());
        var idleOld = El(SpeedTestUi.BuildValues(Model(new SpeedTestStateMachine(), peers: [old]), true)[SpeedTestUi.KeyPeers]).EnumerateArray().Single();
        Assert.True(idleOld.GetProperty("can_single").GetBoolean());
        Assert.False(idleOld.GetProperty("can_multi").GetBoolean());

        // 对端最多 4 条：多线程仍可选，按 4 条测速
        var mid = new SpeedTestStateMachine();
        var midPeer = Peer(maxStreams: 4);
        mid.Configure(TargetOf(midPeer));
        mid.Start(8, T0);
        Assert.Equal(4, mid.Streams);
        var idleMid = El(SpeedTestUi.BuildValues(Model(new SpeedTestStateMachine(), peers: [midPeer]), true)[SpeedTestUi.KeyPeers]).EnumerateArray().Single();
        Assert.True(idleMid.GetProperty("can_multi").GetBoolean());
    }

    [Fact]
    public void LegacyLayout_SubmitsOnlyCurrentSections_AndRecentHistory()
    {
        var history = Enumerable.Range(0, 60).Select(i => new HistoryEntry { Id = $"h{i}", Hostname = "X", Time = T0.AddMinutes(-i) }).ToList();
        var (idle, _) = Machine(SpeedTestPhase.Idle);
        var idleModel = Model(idle, history: history);
        var ids = SpeedTestUi.BuildSchema(idleModel, false).Sections.Select(s => s.Id).ToList();
        Assert.Equal([SpeedTestUi.SectionSpeed, SpeedTestUi.SectionHistory], ids);
        Assert.Equal(SpeedTestUi.LegacyHistoryRows, El(SpeedTestUi.BuildValues(idleModel, false)[SpeedTestUi.KeyHistory]).GetArrayLength());
        // 新布局发全部记录（宿主虚拟化滚动）
        Assert.Equal(60, El(SpeedTestUi.BuildValues(idleModel, true)[SpeedTestUi.KeyHistory]).GetArrayLength());

        var (running, _) = Machine(SpeedTestPhase.Running);
        var runningModel = Model(running, history: history);
        var keys = SpeedTestUi.BuildSchema(runningModel, false).Sections.SelectMany(s => s.Items).Select(i => i.Key).ToList();
        Assert.Contains(SpeedTestUi.KeyChart, keys);
        Assert.Contains(SpeedTestUi.KeyCancel, keys);
        Assert.Contains(SpeedTestUi.KeyPhase, keys);
        Assert.NotEqual(SpeedTestUi.StructureSignature(idleModel), SpeedTestUi.StructureSignature(runningModel));
        // 采样刷新不改变结构（不重新提交 Schema）
        running.AddSample(running.RunId, SpeedTestStage.Upload, new SpeedSample(9.1, 1));
        Assert.Equal(SpeedTestUi.StructureSignature(runningModel), SpeedTestUi.StructureSignature(Model(running, history: history)));
    }

    [Fact]
    public void HistoryDetail_UsesSavedSamplesOnly_AndMarksMissingCurves()
    {
        var old = new HistoryEntry { Id = "old", Hostname = "X", Ipv4 = "10.0.0.2", Time = T0, UpMbps = 18, DownMbps = 45, PingMs = 12, JitterMs = 1 };
        var fresh = new HistoryEntry
        {
            Id = "new", Hostname = "Y", Ipv4 = "10.0.0.3", Time = T0, UpMbps = 42.8, DownMbps = 185,
            UpCurve = HistoryEntry.ToCurve([new SpeedSample(0.1, 40e6), new SpeedSample(0.2, 42.8e6)]),
            DownCurve = HistoryEntry.ToCurve([new SpeedSample(0.1, 185e6)])
        };

        var oldDetail = El(SpeedTestUi.HistoryDetail(old));
        Assert.False(oldDetail.TryGetProperty("chart", out _));
        Assert.Contains("无曲线数据", oldDetail.GetProperty("note").GetString());

        var newDetail = El(SpeedTestUi.HistoryDetail(fresh));
        var series = newDetail.GetProperty("chart").GetProperty("series");
        Assert.Equal(2, series[0].GetProperty("points").GetArrayLength());
        Assert.Equal(42.8e6, series[0].GetProperty("points")[1][1].GetDouble(), 0);
        Assert.Equal(1, series[1].GetProperty("points").GetArrayLength());

        // 只有展开的那一行带详情
        var (m, _) = Machine(SpeedTestPhase.Idle);
        var rows = El(SpeedTestUi.BuildValues(Model(m, history: [old, fresh], expanded: "new"), true)[SpeedTestUi.KeyHistory]).EnumerateArray().ToList();
        Assert.False(rows[0].TryGetProperty("detail", out _));
        Assert.True(rows[1].TryGetProperty("detail", out _));
        Assert.Equal("↑ 43 Mbps", rows[1].GetProperty("up").GetString());
    }

    [Fact]
    public void Curve_IsBoundedAndRoundTrips()
    {
        var samples = Enumerable.Range(1, 1000).Select(i => new SpeedSample(i / 10.0, 1e6 * i)).ToList();
        var curve = HistoryEntry.ToCurve(samples)!;
        Assert.Equal(HistoryEntry.MaxCurvePoints, curve.Count);
        var back = HistoryEntry.FromCurve(curve);
        Assert.Equal(samples[5].Bps, back[5].Bps, 0);
        Assert.Null(HistoryEntry.ToCurve([]));
        Assert.Empty(HistoryEntry.FromCurve(null));
    }

    [Fact]
    public void Incoming_ShowsAbortCard_AndBlocksTesting()
    {
        var (m, _) = Machine(SpeedTestPhase.Idle);
        var model = Model(m, incoming: new IncomingView("GAMING", "10.0.0.9"));
        var vis = SpeedTestUi.Visibility(model);
        Assert.True(vis[SpeedTestUi.SectionConsole]);
        Assert.True(vis[SpeedTestUi.KeyIncoming]);
        var values = SpeedTestUi.BuildValues(model, true);
        Assert.Equal("正在被 GAMING 测速", El(values[SpeedTestUi.KeyIncoming]).GetProperty("text").GetString());
        Assert.All(El(values[SpeedTestUi.KeyPeers]).EnumerateArray(), r =>
        {
            Assert.False(r.GetProperty("can_single").GetBoolean());
            Assert.False(r.GetProperty("can_multi").GetBoolean());
        });
    }

    [Fact]
    public void ModernLayout_RequiresAllFeatures()
    {
        Assert.True(SpeedTestUi.SupportsModern(f => UiFeatures.All.Contains(f)));
        Assert.False(SpeedTestUi.SupportsModern(_ => false));
        Assert.False(SpeedTestUi.SupportsModern(f => f != UiFeatures.ItemList && UiFeatures.All.Contains(f)));
        // 2.0.1 主程序只声明 item_style 等少数能力：走旧布局
        var oldHello = new PluginHelloResult { UiFeatures = [UiFeatures.ItemStyle] };
        Assert.False(SpeedTestUi.SupportsModern(oldHello.HasUiFeature));
    }
}
