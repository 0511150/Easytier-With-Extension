using PeerSpeedTest.Engine;
using static EasyTierExt.Contracts.Localization.Lang;

namespace PeerSpeedTest;

/// <summary>测速状态（本机发起方视角）。</summary>
public enum SpeedTestPhase
{
    /// <summary>空闲：只显示节点列表与记录。</summary>
    Idle,
    /// <summary>已选节点，正在选择并发线程（新主程序为节点按钮旁的弹出菜单，旧主程序为页面内的选择行）。</summary>
    Configuring,
    /// <summary>已发出请求，等待对方同意。</summary>
    Pending,
    /// <summary>对方已同意，正在测速（延迟 → 上传 → 下载）。</summary>
    Running,
    Completed,
    Cancelled,
    Failed
}

/// <summary>测速进行中的阶段。</summary>
public enum SpeedTestStage
{
    Ping,
    Upload,
    Download
}

/// <summary>被测节点（发起测速时的快照）。</summary>
public sealed record SpeedTestTarget(
    string PeerId,
    string Hostname,
    string Ipv4,
    string RouteType,
    string NetworkName,
    string Latency,
    int MaxStreams = SpeedProtocol.MaxStreams);

/// <summary>某一时刻的状态快照（不可变），界面只由它派生。</summary>
public sealed record SpeedTestSnapshot(
    SpeedTestPhase Phase,
    int RunId,
    SpeedTestTarget? Target,
    int RequestedStreams,
    int Streams,
    SpeedTestStage Stage,
    DateTime? PendingSince,
    string? Message,
    bool TimedOut,
    PingResult? Ping,
    IReadOnlyList<SpeedSample> UpSamples,
    IReadOnlyList<SpeedSample> DownSamples,
    PhaseResult? Up,
    PhaseResult? Down)
{
    public bool IsActive => Phase is SpeedTestPhase.Pending or SpeedTestPhase.Running;

    public bool IsTerminal => Phase is SpeedTestPhase.Completed or SpeedTestPhase.Cancelled or SpeedTestPhase.Failed;

    /// <summary>线程数被对端上限降低时的说明。</summary>
    public string? StreamsNote => Streams < RequestedStreams
        ? Tr($"对方最多支持 {Streams} 线程，已按 {Streams} 线程测速", Streams == 1
            ? "The other device supports only 1 stream, so 1 stream was used"
            : $"The other device supports up to {Streams} streams, so {Streams} streams were used")
        : null;
}

/// <summary>
/// 测速状态机（纯逻辑，不做网络与界面操作，调用方负责加锁）：
/// <code>
/// Idle / Completed / Cancelled / Failed --Configure--> Configuring --Start--> Pending --Accept--> Running --Complete--> Completed
///                     Configuring --CancelConfigure--> 配置前的状态
///                     Pending / Running --Cancel--> Cancelled；--Fail--> Failed；Pending --Timeout / CheckTimeout--> Failed(TimedOut)
///                     Completed / Cancelled / Failed --Dismiss--> Idle
/// </code>
/// 每次 <see cref="Start"/> 分配新的 <see cref="SpeedTestSnapshot.RunId"/>；后台测速任务的回调都带 runId，
/// 与当前不一致（已取消、已开始下一次）时被忽略。界面的展开 / 收起不经过状态机，不会影响测速任务。
/// </summary>
public sealed class SpeedTestStateMachine
{
    /// <summary>等待同意的上限：对方 30 秒内不处理即自动拒绝，再留 10 秒网络余量。</summary>
    public static readonly TimeSpan PendingTimeout = TimeSpan.FromMilliseconds(SpeedProtocol.ConsentTimeoutMs + 10_000);

    private readonly List<SpeedSample> _up = [];
    private readonly List<SpeedSample> _down = [];
    private SpeedTestSnapshot? _beforeConfigure;

    public SpeedTestPhase Phase { get; private set; } = SpeedTestPhase.Idle;
    public int RunId { get; private set; }
    public SpeedTestTarget? Target { get; private set; }
    public int RequestedStreams { get; private set; }
    public int Streams { get; private set; }
    public SpeedTestStage Stage { get; private set; }
    public DateTime? PendingSince { get; private set; }
    public string? Message { get; private set; }
    public bool TimedOut { get; private set; }
    public PingResult? Ping { get; private set; }
    public PhaseResult? Up { get; private set; }
    public PhaseResult? Down { get; private set; }

    public bool IsActive => Phase is SpeedTestPhase.Pending or SpeedTestPhase.Running;

    /// <summary>当前状态的不可变快照（采样列表为副本）。</summary>
    public SpeedTestSnapshot Snapshot() => new(Phase, RunId, Target, RequestedStreams, Streams, Stage, PendingSince, Message, TimedOut,
        Ping, _up.ToArray(), _down.ToArray(), Up, Down);

    /// <summary>选择节点：空闲或上一次已结束时进入配置；配置中可以换一个节点。测速进行中返回 false。</summary>
    public bool Configure(SpeedTestTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        switch (Phase)
        {
            case SpeedTestPhase.Idle or SpeedTestPhase.Completed or SpeedTestPhase.Cancelled or SpeedTestPhase.Failed:
                _beforeConfigure = Snapshot();
                break;
            case SpeedTestPhase.Configuring:
                break;
            default:
                return false;
        }
        Phase = SpeedTestPhase.Configuring;
        Target = target;
        return true;
    }

    /// <summary>放弃配置，回到配置前的状态（保留上一次的结果摘要）。</summary>
    public bool CancelConfigure()
    {
        if (Phase != SpeedTestPhase.Configuring) return false;
        if (_beforeConfigure is { } before)
        {
            Restore(before);
        }
        else
        {
            ResetToIdle();
        }
        _beforeConfigure = null;
        return true;
    }

    /// <summary>
    /// 开始测速：只允许从配置状态进入；单线程为 1 条、多线程为 8 条连接，多线程按对端上限降级。
    /// 返回本次的 runId；非法转换返回 null。
    /// </summary>
    public int? Start(int streams, DateTime now)
    {
        if (Phase != SpeedTestPhase.Configuring || Target is null) return null;
        RequestedStreams = NormalizeStreams(streams);
        Streams = Math.Min(RequestedStreams, Math.Max(1, Target.MaxStreams)); // 多线程按对端上限降级（如对方最多 4 条）
        RunId++;
        Phase = SpeedTestPhase.Pending;
        PendingSince = now;
        Stage = SpeedTestStage.Ping;
        Message = null;
        TimedOut = false;
        Ping = null;
        Up = Down = null;
        _up.Clear();
        _down.Clear();
        _beforeConfigure = null;
        return RunId;
    }

    /// <summary>对方同意：等待 → 测速中。</summary>
    public bool Accept(int runId)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Pending)) return false;
        Phase = SpeedTestPhase.Running;
        Stage = SpeedTestStage.Ping;
        return true;
    }

    /// <summary>进入下一阶段（只能向后：延迟 → 上传 → 下载）。</summary>
    public bool Advance(int runId, SpeedTestStage stage)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Running) || stage < Stage) return false;
        Stage = stage;
        return true;
    }

    /// <summary>记录一次采样（只在对应阶段接受）。</summary>
    public bool AddSample(int runId, SpeedTestStage stage, SpeedSample sample)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Running) || stage != Stage || stage == SpeedTestStage.Ping) return false;
        (stage == SpeedTestStage.Upload ? _up : _down).Add(sample);
        return true;
    }

    public bool SetPing(int runId, PingResult ping)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Running)) return false;
        Ping = ping;
        return true;
    }

    public bool SetUpload(int runId, PhaseResult result)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Running)) return false;
        Up = result;
        return true;
    }

    public bool SetDownload(int runId, PhaseResult result)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Running)) return false;
        Down = result;
        return true;
    }

    /// <summary>测速完成：需要上传与下载结果都已记录。</summary>
    public bool Complete(int runId)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Running) || Up is null || Down is null) return false;
        Phase = SpeedTestPhase.Completed;
        PendingSince = null;
        return true;
    }

    /// <summary>
    /// 用户取消：配置中 → 回到配置前；等待 / 测速中 → 已取消。<paramref name="runId"/> 为 null 时取消当前任务。
    /// </summary>
    public bool Cancel(int? runId = null)
    {
        if (Phase == SpeedTestPhase.Configuring && runId is null) return CancelConfigure();
        if (!IsActive || (runId is { } id && id != RunId)) return false;
        Phase = SpeedTestPhase.Cancelled;
        Message = Tr("已取消", "Canceled");
        PendingSince = null;
        return true;
    }

    public bool Fail(int runId, string message)
    {
        if (!IsActive || runId != RunId) return false;
        Phase = SpeedTestPhase.Failed;
        Message = string.IsNullOrWhiteSpace(message) ? Tr("测速失败", "Speed test failed") : message;
        PendingSince = null;
        return true;
    }

    /// <summary>等待同意超时（对方拒绝超时或未响应）。只在等待状态有效。</summary>
    public bool Timeout(int runId, string? message = null)
    {
        if (!IsCurrent(runId, SpeedTestPhase.Pending)) return false;
        Phase = SpeedTestPhase.Failed;
        TimedOut = true;
        Message = message ?? Tr("对方 30 秒内未同意，请求已失效", "The other device didn't accept within 30 seconds, the request expired");
        PendingSince = null;
        return true;
    }

    /// <summary>兜底超时检查：等待超过 <see cref="PendingTimeout"/> 时转为失败并返回 true（调用方随后取消后台任务）。</summary>
    public bool CheckTimeout(DateTime now) =>
        Phase == SpeedTestPhase.Pending && PendingSince is { } since && now - since >= PendingTimeout && Timeout(RunId, Tr("等待对方响应超时", "Timed out waiting for the other device"));

    /// <summary>关闭结果 / 错误提示，回到空闲。</summary>
    public bool Dismiss()
    {
        if (Phase is not (SpeedTestPhase.Completed or SpeedTestPhase.Cancelled or SpeedTestPhase.Failed)) return false;
        ResetToIdle();
        return true;
    }

    /// <summary>只有单线程（1）与多线程（<see cref="SpeedProtocol.MaxStreams"/>）两档：1 及以下为单线程，其余为多线程。</summary>
    public static int NormalizeStreams(int streams) => streams <= 1 ? 1 : SpeedProtocol.MaxStreams;

    private bool IsCurrent(int runId, SpeedTestPhase phase) => runId == RunId && Phase == phase;

    private void ResetToIdle()
    {
        Phase = SpeedTestPhase.Idle;
        Target = null;
        Message = null;
        TimedOut = false;
        PendingSince = null;
        Ping = null;
        Up = Down = null;
        _up.Clear();
        _down.Clear();
    }

    private void Restore(SpeedTestSnapshot s)
    {
        Phase = s.Phase;
        Target = s.Target;
        RequestedStreams = s.RequestedStreams;
        Streams = s.Streams;
        Stage = s.Stage;
        PendingSince = s.PendingSince;
        Message = s.Message;
        TimedOut = s.TimedOut;
        Ping = s.Ping;
        Up = s.Up;
        Down = s.Down;
        _up.Clear();
        _up.AddRange(s.UpSamples);
        _down.Clear();
        _down.AddRange(s.DownSamples);
    }
}
