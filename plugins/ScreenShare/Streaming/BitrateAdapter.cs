using System.Diagnostics;
using ScreenShare.Platform;

namespace ScreenShare.Streaming;

/// <summary>
/// 自动码率（插件 2.0.25 起，共享端）：观众选的码率（<see cref="Cap"/>）是上限，按观众每秒回报的接收统计（<c>rx_stats</c>）
/// 与发送积压沿 <see cref="VideoBitrates.Ladder"/> 逐档调整实际编码码率（<see cref="Effective"/>）：
/// <list type="bullet">
///   <item>降：某位观众连续 2 次回报拥塞（丢包率 ≥ 15%，或积压 ≥ 400ms，或丢帧且丢包率 ≥ 3%；随机丢包靠纠错与重传补，不降码率），且距上次调整 ≥ 8 秒，降一档。</item>
///   <item>升：全部观众连续 30 秒干净（丢包率 &lt; 2%、积压 &lt; 50ms、没有丢帧），且距上次调整 ≥ 30 秒，升一档，不超过上限。</item>
///   <item>观众改码率时上限与实际都改为新值；最后一位回报统计的观众离开时恢复到上限。</item>
///   <item>观众选“自动”（<see cref="VideoBitrates.Auto"/>，2.0.27 起）：上限为 <see cref="VideoBitrates.InputMax"/>，从 <see cref="VideoBitrates.AutoStart"/> 起步，
///   观众离开时也回到起步值（不会因为没有统计就直接用最高码率）。</item>
/// </list>
/// 每次改码率编码器都会出一个关键帧，所以调整很克制。只统计回报 <c>rx_stats</c> 的观众（旧版观众不影响码率）。不是线程安全的，调用方加锁。
/// </summary>
public sealed class BitrateAdapter
{
    public const long DecreaseHoldUs = 8_000_000;
    public const long IncreaseCleanUs = 30_000_000;
    /// <summary>超过这么久没有回报的观众不参与判断。</summary>
    public const long StaleUs = 5_000_000;
    public const double CongestedLoss = 0.15;
    public const double LossWithFrameDrops = 0.03;
    public const double CleanLoss = 0.02;
    public const double CongestedBacklogMs = 400;
    public const double CleanBacklogMs = 50;
    /// <summary>一次回报的分片数少于它时不更新丢包率（画面静止时样本太少，不可信）。</summary>
    public const long MinSamples = 10;
    /// <summary>丢包率的平滑系数（新样本的权重）。</summary>
    public const double Alpha = 0.3;

    private readonly Func<long> _nowUs;
    private readonly Dictionary<string, Viewer> _viewers = new(StringComparer.Ordinal);
    private long _lastChangeUs;
    private long _cleanSinceUs = -1;

    public BitrateAdapter(int capMbps, Func<long>? nowUs = null)
    {
        _nowUs = nowUs ?? (() => Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
        _lastChangeUs = _nowUs();
        Cap = Limit = VideoBitrates.Default;
        SetCap(capMbps);
    }

    /// <summary>观众选的是自动（不设上限）。</summary>
    public bool Auto { get; private set; }

    /// <summary>上限：观众选的码率，自动时为 <see cref="VideoBitrates.InputMax"/>。</summary>
    public int Cap { get; private set; }

    /// <summary>没有统计可依据时的码率：观众选的码率，自动时为 <see cref="VideoBitrates.AutoStart"/>。</summary>
    private int Baseline => Auto ? VideoBitrates.AutoStart : Cap;

    /// <summary>自动调整的限制。</summary>
    public int Limit { get; private set; }

    /// <summary>实际编码码率。</summary>
    public int Effective => Math.Min(Cap, Limit);

    /// <summary>观众改了码率（0 为自动）：上限与实际都改为新值（自动时实际从起步值开始），并从现在起重新计时。</summary>
    public void SetCap(int mbps)
    {
        if (!VideoBitrates.IsValidSelection(mbps)) return;
        Auto = mbps == VideoBitrates.Auto;
        Cap = VideoBitrates.CapOf(mbps);
        Limit = Baseline;
        _lastChangeUs = _nowUs();
        _cleanSinceUs = -1;
        foreach (var v in _viewers.Values) v.BadReports = 0;
    }

    /// <summary>该观众平滑后的丢包率（0~1；还没有可信样本时为 0）。</summary>
    public double LossOf(string id) => _viewers.TryGetValue(id, out var v) ? v.Loss : 0;

    /// <summary>
    /// 记录一次回报（区间内应收 <paramref name="expected"/> 片、首次传输丢 <paramref name="lost"/> 片、丢 <paramref name="lostFrames"/> 帧），
    /// <paramref name="backlogMs"/> 为此刻共享端给这位观众的发送积压。
    /// </summary>
    public void Report(string id, long expected, long lost, long lostFrames, double backlogMs)
    {
        expected = Math.Max(0, expected);
        lost = Math.Clamp(lost, 0, expected);
        lostFrames = Math.Max(0, lostFrames);
        if (!double.IsFinite(backlogMs) || backlogMs < 0) backlogMs = 0;
        if (!_viewers.TryGetValue(id, out var v))
        {
            v = new Viewer();
            _viewers[id] = v;
        }
        if (expected >= MinSamples)
        {
            double sample = (double)lost / expected;
            v.Loss = v.HasLoss ? v.Loss * (1 - Alpha) + sample * Alpha : sample;
            v.HasLoss = true;
        }
        v.LastReportUs = _nowUs();
        v.BacklogMs = backlogMs;
        v.RecentLostFrames = v.LastLostFrames + lostFrames;
        v.LastLostFrames = lostFrames;
        bool congested = v.Loss >= CongestedLoss || backlogMs >= CongestedBacklogMs || (lostFrames > 0 && v.Loss >= LossWithFrameDrops);
        v.BadReports = congested ? v.BadReports + 1 : 0;
    }

    /// <summary>观众离开。返回是否因此改变了 <see cref="Effective"/>（最后一位回报统计的观众离开时恢复到上限，自动时恢复到起步值）。</summary>
    public bool Remove(string id)
    {
        if (!_viewers.Remove(id) || _viewers.Count > 0 || Limit == Baseline) return false;
        Limit = Baseline;
        _lastChangeUs = _nowUs();
        _cleanSinceUs = -1;
        return true;
    }

    /// <summary>按当前统计判断是否调整；返回是否改变了 <see cref="Effective"/>。</summary>
    public bool Evaluate()
    {
        long now = _nowUs();
        bool any = false, congested = false, clean = true;
        foreach (var v in _viewers.Values)
        {
            if (now - v.LastReportUs > StaleUs) continue;
            any = true;
            if (v.BadReports >= 2) congested = true;
            if (v.Loss >= CleanLoss || v.BacklogMs >= CleanBacklogMs || v.RecentLostFrames > 0) clean = false;
        }
        if (!any)
        {
            _cleanSinceUs = -1;
            return false;
        }
        if (congested)
        {
            _cleanSinceUs = -1;
            int current = Effective;
            if (now - _lastChangeUs < DecreaseHoldUs || current <= VideoBitrates.Ladder[0]) return false;
            Limit = StepDown(current);
            _lastChangeUs = now;
            foreach (var v in _viewers.Values) v.BadReports = 0;
            return true;
        }
        if (!clean)
        {
            _cleanSinceUs = -1;
            return false;
        }
        if (_cleanSinceUs < 0) _cleanSinceUs = now;
        if (Limit >= Cap || now - _cleanSinceUs < IncreaseCleanUs || now - _lastChangeUs < IncreaseCleanUs) return false;
        Limit = Math.Min(Cap, StepUp(Limit));
        _lastChangeUs = now;
        _cleanSinceUs = now;
        return true;
    }

    /// <summary>阶梯（<see cref="VideoBitrates.Ladder"/>）上低一档（最低一档时不变）。</summary>
    public static int StepDown(int mbps)
    {
        int result = VideoBitrates.Ladder[0];
        foreach (int o in VideoBitrates.Ladder)
        {
            if (o < mbps) result = o;
        }
        return result;
    }

    /// <summary>阶梯上高一档（最高一档时不变；调用方再按上限截断）。</summary>
    public static int StepUp(int mbps)
    {
        foreach (int o in VideoBitrates.Ladder)
        {
            if (o > mbps) return o;
        }
        return VideoBitrates.Ladder[^1];
    }

    private sealed class Viewer
    {
        public double Loss;
        public bool HasLoss;
        public double BacklogMs;
        public long LastReportUs;
        public long LastLostFrames;
        public long RecentLostFrames;
        public int BadReports;
    }
}
