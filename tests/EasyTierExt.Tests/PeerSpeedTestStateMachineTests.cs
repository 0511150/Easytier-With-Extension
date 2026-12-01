using PeerSpeedTest;
using PeerSpeedTest.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>对端测速状态机：合法 / 非法转换、超时、取消、失败、完成后再测，以及过期回调被忽略。</summary>
public sealed class PeerSpeedTestStateMachineTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 10, 0, 0);

    private static SpeedTestTarget Target(string id = "net|10.0.0.2", int maxStreams = 8) =>
        new(id, "OSAKASTAR", "10.0.0.2", "relay", "home", "190 ms", maxStreams);

    private static PhaseResult Result(double bps) => new() { AverageBps = bps, TotalBytes = 1_000_000 };

    private static (SpeedTestStateMachine M, int RunId) Running(int streams = 4)
    {
        var m = new SpeedTestStateMachine();
        Assert.True(m.Configure(Target()));
        int runId = m.Start(streams, T0)!.Value;
        Assert.True(m.Accept(runId));
        return (m, runId);
    }

    [Fact]
    public void HappyPath_IdleToCompleted_ThenRetestAndDismiss()
    {
        var m = new SpeedTestStateMachine();
        Assert.Equal(SpeedTestPhase.Idle, m.Phase);

        Assert.True(m.Configure(Target()));
        Assert.Equal(SpeedTestPhase.Configuring, m.Phase);
        int runId = m.Start(8, T0)!.Value;
        Assert.Equal(SpeedTestPhase.Pending, m.Phase);
        Assert.Equal(T0, m.PendingSince);
        Assert.Equal(8, m.Streams);

        Assert.True(m.Accept(runId));
        Assert.Equal(SpeedTestPhase.Running, m.Phase);
        Assert.Equal(SpeedTestStage.Ping, m.Stage);
        Assert.True(m.SetPing(runId, new PingResult(20, 20, 12, 10, 15, 0.8)));
        Assert.True(m.Advance(runId, SpeedTestStage.Upload));
        Assert.True(m.AddSample(runId, SpeedTestStage.Upload, new SpeedSample(0.1, 1e6)));
        Assert.False(m.AddSample(runId, SpeedTestStage.Download, new SpeedSample(0.1, 1e6)));
        Assert.True(m.SetUpload(runId, Result(40e6)));
        Assert.False(m.Complete(runId)); // 还没有下载结果
        Assert.True(m.Advance(runId, SpeedTestStage.Download));
        Assert.False(m.Advance(runId, SpeedTestStage.Upload)); // 只能向后
        Assert.True(m.AddSample(runId, SpeedTestStage.Download, new SpeedSample(0.1, 2e6)));
        Assert.True(m.SetDownload(runId, Result(180e6)));
        Assert.True(m.Complete(runId));
        Assert.Equal(SpeedTestPhase.Completed, m.Phase);

        var snap = m.Snapshot();
        Assert.Single(snap.UpSamples);
        Assert.Single(snap.DownSamples);
        Assert.True(snap.IsTerminal);

        // 完成后再测：重新配置、新的 runId，旧数据清空
        Assert.True(m.Configure(Target()));
        int second = m.Start(8, T0.AddMinutes(1))!.Value;
        Assert.NotEqual(runId, second);
        Assert.Empty(m.Snapshot().UpSamples);
        Assert.Null(m.Up);

        // 旧任务的迟到回调被忽略
        Assert.False(m.Accept(runId));
        Assert.False(m.Fail(runId, "x"));
        Assert.Equal(SpeedTestPhase.Pending, m.Phase);
    }

    [Fact]
    public void IllegalTransitions_AreRejected_WithoutChangingState()
    {
        var m = new SpeedTestStateMachine();
        Assert.Null(m.Start(4, T0));                 // 空闲不能直接开始
        Assert.False(m.Accept(1));
        Assert.False(m.Cancel());
        Assert.False(m.CancelConfigure());
        Assert.False(m.Dismiss());
        Assert.False(m.Timeout(0));
        Assert.False(m.Complete(0));
        Assert.Equal(SpeedTestPhase.Idle, m.Phase);

        m.Configure(Target());
        Assert.False(m.Accept(m.RunId));             // 配置中不能被“同意”
        Assert.False(m.Dismiss());
        int runId = m.Start(4, T0)!.Value;
        Assert.False(m.Configure(Target("other"))); // 测速进行中不能换节点
        Assert.Null(m.Start(4, T0));
        Assert.False(m.Advance(runId, SpeedTestStage.Upload)); // 等待中不能推进阶段
        Assert.False(m.Complete(runId));
        Assert.False(m.Dismiss());
        Assert.Equal(SpeedTestPhase.Pending, m.Phase);

        m.Accept(runId);
        Assert.False(m.Accept(runId));
        Assert.False(m.Timeout(runId));              // 测速中不再是“等待超时”
        Assert.Equal(SpeedTestPhase.Running, m.Phase);
    }

    [Fact]
    public void Configure_CanRetarget_AndCancelRestoresPreviousResult()
    {
        var (m, runId) = Running();
        m.SetUpload(runId, Result(1e6));
        m.SetDownload(runId, Result(2e6));
        m.Complete(runId);

        Assert.True(m.Configure(Target("b")));
        Assert.True(m.Configure(Target("c")));       // 配置中可以换节点
        Assert.Equal("c", m.Target!.PeerId);
        Assert.True(m.Cancel());                     // 配置中取消 = 放弃配置
        Assert.Equal(SpeedTestPhase.Completed, m.Phase);
        Assert.Equal("net|10.0.0.2", m.Target!.PeerId);
        Assert.NotNull(m.Up);

        var idle = new SpeedTestStateMachine();
        idle.Configure(Target());
        Assert.True(idle.CancelConfigure());
        Assert.Equal(SpeedTestPhase.Idle, idle.Phase);
        Assert.Null(idle.Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancel_FromPendingOrRunning_IsCancelled_AndLateResultsIgnored(bool running)
    {
        var m = new SpeedTestStateMachine();
        m.Configure(Target());
        int runId = m.Start(4, T0)!.Value;
        if (running) m.Accept(runId);

        Assert.False(m.Cancel(runId + 1));           // 不是当前任务
        Assert.True(m.Cancel(runId));
        Assert.Equal(SpeedTestPhase.Cancelled, m.Phase);
        Assert.Null(m.PendingSince);

        Assert.False(m.Accept(runId));
        Assert.False(m.SetUpload(runId, Result(1)));
        Assert.False(m.Complete(runId));
        Assert.False(m.Fail(runId, "连接中断"));
        Assert.Equal(SpeedTestPhase.Cancelled, m.Phase);

        Assert.True(m.Dismiss());
        Assert.Equal(SpeedTestPhase.Idle, m.Phase);
        Assert.Null(m.Target);
    }

    [Fact]
    public void Fail_And_Timeout_GoToFailed_ThenCanRetest()
    {
        var (m, runId) = Running();
        Assert.True(m.Fail(runId, "上传过程中连接中断"));
        Assert.Equal(SpeedTestPhase.Failed, m.Phase);
        Assert.False(m.TimedOut);
        Assert.Equal("上传过程中连接中断", m.Message);

        Assert.True(m.Configure(Target()));
        int second = m.Start(1, T0)!.Value;
        Assert.True(m.Timeout(second, "对方 30 秒内未同意，请求已失效"));
        Assert.Equal(SpeedTestPhase.Failed, m.Phase);
        Assert.True(m.TimedOut);

        Assert.True(m.Configure(Target()));
        Assert.NotNull(m.Start(4, T0));
        Assert.False(m.TimedOut);
        Assert.Null(m.Message);
    }

    [Fact]
    public void CheckTimeout_FailsOnlyAfterPendingLimit()
    {
        var m = new SpeedTestStateMachine();
        m.Configure(Target());
        m.Start(4, T0);
        Assert.False(m.CheckTimeout(T0.AddSeconds(30)));
        Assert.Equal(SpeedTestPhase.Pending, m.Phase);
        Assert.True(m.CheckTimeout(T0 + SpeedTestStateMachine.PendingTimeout));
        Assert.Equal(SpeedTestPhase.Failed, m.Phase);
        Assert.True(m.TimedOut);
        Assert.False(m.CheckTimeout(T0.AddHours(1)));

        // 测速中不做等待超时
        var (running, _) = Running();
        Assert.False(running.CheckTimeout(T0.AddHours(1)));
        Assert.Equal(SpeedTestPhase.Running, running.Phase);
    }

    [Theory]
    [InlineData(1, 8, 1, 1)]
    [InlineData(4, 8, 8, 8)]   // 旧版的 4 线程归为多线程
    [InlineData(8, 8, 8, 8)]
    [InlineData(8, 1, 8, 1)]   // 旧对端只能 1 线程：按 1 线程测速并说明
    [InlineData(8, 4, 8, 4)]
    [InlineData(5, 8, 8, 8)]   // 只有单线程 / 多线程两档
    [InlineData(0, 8, 1, 1)]
    public void Start_NormalizesStreams_AndRespectsPeerLimit(int requested, int max, int expectedRequested, int expectedStreams)
    {
        var m = new SpeedTestStateMachine();
        m.Configure(Target(maxStreams: max));
        m.Start(requested, T0);
        Assert.Equal(expectedRequested, m.RequestedStreams);
        Assert.Equal(expectedStreams, m.Streams);
        var note = m.Snapshot().StreamsNote;
        if (expectedStreams < expectedRequested) Assert.Contains($"{expectedStreams} 线程", note);
        else Assert.Null(note);
    }

    [Fact]
    public void Snapshot_IsImmutableCopy()
    {
        var (m, runId) = Running();
        m.Advance(runId, SpeedTestStage.Upload);
        m.AddSample(runId, SpeedTestStage.Upload, new SpeedSample(0.1, 1));
        var snap = m.Snapshot();
        m.AddSample(runId, SpeedTestStage.Upload, new SpeedSample(0.2, 2));
        Assert.Single(snap.UpSamples);
        Assert.Equal(2, m.Snapshot().UpSamples.Count);
        Assert.Equal(m.Snapshot().Phase, snap.Phase);
    }
}
