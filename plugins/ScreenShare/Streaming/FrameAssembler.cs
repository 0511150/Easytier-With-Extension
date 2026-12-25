using System.Diagnostics;
using ScreenShare.Media;

namespace ScreenShare.Streaming;

/// <summary>拼好的一帧；<see cref="Data"/> 为 null 表示这一帧丢了（重传也没补齐）。</summary>
public readonly record struct AssembledFrame(uint FrameId, byte[]? Data, long PtsUs, VideoCodec Codec)
{
    public bool Lost => Data is null;
}

/// <summary>
/// 观看端视频分片重组（插件 2.0.16 起）：同时重组多帧，容忍乱序（中继 / 代理链路上常见），按帧号顺序交出；
/// 缺分片时生成 <c>nack</c>（<see cref="CollectNacks"/>，共享端插队重发），重试用完或超过 <see cref="GiveUpUs"/> 仍不完整才判为丢帧。
/// 中间整帧没收到（帧号跳过）时同样请求重传整帧。收到校验包（<see cref="AddParity"/>，2.0.25 起）时，一组缺的分片不多于校验包数就直接还原，
/// 重传只请求校验包补不回来的那部分。不是线程安全的，调用方加锁。
/// </summary>
public sealed class FrameAssembler
{
    /// <summary>同时等待中的帧数上限：超过时最早的一帧直接判丢。</summary>
    public const int MaxPendingFrames = 120;

    /// <summary>帧号一下子超前这么多（共享端重启编码等）时放弃之前的帧，从新帧号重新开始。</summary>
    public const uint MaxAheadFrames = 600;

    private readonly Func<long> _nowUs;
    private readonly SortedDictionary<uint, Pending> _frames = [];
    private bool _started;
    private uint _next;
    private bool _resyncLost;
    // 单向排队延迟追踪：记录滑动窗口内 (arrivalUs - ptsUs) 的最小基准，自动抵消两端时钟偏移
    private const long DelayWindowUs = 30_000_000;
    private const long DelayIdleResetUs = 3_000_000;
    private bool _hasDelayBase;
    private long _minDeltaUs;
    private long _windowMinDeltaUs;
    private long _delayWindowStartUs;
    private long _lastDelaySampleUs;
    private double _smoothedQueueDelayMs;

    public FrameAssembler(Func<long>? nowUs = null)
    {
        _nowUs = nowUs ?? (() => Stopwatch.GetElapsedTime(0).Ticks / 10);
    }

    /// <summary>一帧最后一个分片之后这么久没有新分片，就请求重传缺的分片。</summary>
    public long NackDelayUs { get; set; } = 15_000;

    /// <summary>同一帧两次重传请求的最短间隔；测出重传往返时间后按 <see cref="EffectiveNackIntervalUs"/> 加长。</summary>
    public long NackIntervalUs { get; set; } = 60_000;

    /// <summary>重传请求间隔的上限。</summary>
    public const long MaxNackIntervalUs = 500_000;

    /// <summary>每帧最多请求重传的次数（判丢由 <see cref="GiveUpUs"/> 决定，次数只防止无限请求）。</summary>
    public int MaxNacks { get; set; } = 10;

    /// <summary>
    /// 平滑后的重传往返时间（微秒，0 = 还没测到）：发出第一次 nack 到补发的分片到达。
    /// 中继 / 弱网下往返常有 100~300ms，重传请求的间隔必须长于它，否则补发还在路上就又请求一次、次数很快用完。
    /// </summary>
    public long SmoothedRttUs { get; private set; }

    /// <summary>实际的重传请求间隔：往返时间的 1.5 倍加 20ms，介于 <see cref="NackIntervalUs"/> 与 <see cref="MaxNackIntervalUs"/> 之间。</summary>
    public long EffectiveNackIntervalUs =>
        SmoothedRttUs <= 0 ? NackIntervalUs : Math.Clamp(SmoothedRttUs * 3 / 2 + 20_000, NackIntervalUs, MaxNackIntervalUs);

    /// <summary>一帧从第一次见到（或发现缺失）起最多等这么久，之后判为丢帧（远控时应调短，减少卡顿）。</summary>
    public long GiveUpUs { get; set; } = 600_000;

    /// <summary>等待中的帧数（测试 / 诊断用）。</summary>
    public int PendingCount => _frames.Count;

    /// <summary>判为丢帧的累计数（诊断用）。</summary>
    public long LostFrames { get; private set; }

    /// <summary>请求过重传的分片累计数（诊断用；整帧请求按 1 计）。</summary>
    public long NackedSlices { get; private set; }

    /// <summary>已交出（或判丢）的帧应有的分片累计数（丢包统计的分母；没见过分片数的丢帧按 1 计）。</summary>
    public long ExpectedSlices { get; private set; }

    /// <summary>
    /// 第一次传输就没收到的分片累计数（丢包统计的分子）：靠校验包还原的，加上第一次请求重传时还缺的。迟到超过请求延迟的分片也算在内。
    /// </summary>
    public long LostSlices { get; private set; }

    /// <summary>已交出或判丢的帧中靠校验包还原的分片累计数。</summary>
    public long FecRecoveredSlices { get; private set; }

    /// <summary>平滑后的单向排队延迟（毫秒，相对最近滑动窗口的最小延迟基准；0 = 尚未测到或画面长时间静止）。</summary>
    public double QueueDelayMs =>
        !_hasDelayBase || _nowUs() - _lastDelaySampleUs >= DelayIdleResetUs ? 0 : _smoothedQueueDelayMs;

    /// <summary>用首次到达帧的第一个分片更新单向排队延迟估计（排除重传分片，避免把重传等待算进排队）。</summary>
    private void SampleOneWayDelay(long nowUs, long ptsUs)
    {
        if (ptsUs <= 0) return;
        long delta = nowUs - ptsUs;
        if (!_hasDelayBase)
        {
            _hasDelayBase = true;
            _minDeltaUs = _windowMinDeltaUs = delta;
            _delayWindowStartUs = nowUs;
            _lastDelaySampleUs = nowUs;
            _smoothedQueueDelayMs = 0;
            return;
        }
        if (nowUs - _delayWindowStartUs >= DelayWindowUs)
        {
            // 滑动窗口滚转：允许基准随慢速时钟漂移或路由切换缓慢上移
            _minDeltaUs = _windowMinDeltaUs;
            _windowMinDeltaUs = delta;
            _delayWindowStartUs = nowUs;
        }
        else if (delta < _windowMinDeltaUs)
        {
            _windowMinDeltaUs = delta;
        }
        if (delta < _minDeltaUs) _minDeltaUs = delta;
        double sampleMs = Math.Clamp((delta - _minDeltaUs) / 1000.0, 0, 2000);
        // 按时间间隔自适应衰减（τ = 1s）：正常帧率下与 0.2 接近；画面静止 1~2 秒后旧的延迟尖峰迅速衰减，不会持续误报拥塞
        double dtSec = Math.Max(0, (nowUs - _lastDelaySampleUs) / 1_000_000.0);
        _lastDelaySampleUs = nowUs;
        double alpha = Math.Clamp(1.0 - Math.Exp(-dtSec), 0.2, 0.9);
        _smoothedQueueDelayMs = _smoothedQueueDelayMs * (1.0 - alpha) + sampleMs * alpha;
    }

    /// <summary>收到一个分片（<paramref name="payload"/> 归本对象所有）。</summary>
    public void Add(uint frameId, ushort sliceIndex, ushort sliceCount, long ptsUs, VideoCodec codec, byte[] payload)
    {
        if (sliceCount == 0 || sliceIndex >= sliceCount) return;
        long now = _nowUs();
        if (FrameFor(frameId, sliceCount, ptsUs, codec, now) is not { } frame) return;
        frame.LastUs = now;
        if (frame.Slices![sliceIndex] is not null) return;
        if (frame.Received == 0 && frame.Nacks == 0) SampleOneWayDelay(now, ptsUs);
        frame.Slices[sliceIndex] = payload;
        frame.Received++;
        if (frame.Nacks == 1 && !frame.RttSampled)
        {
            // 只请求过一次：补到的分片一定是对这次请求的回应，往返时间可信
            frame.RttSampled = true;
            long sample = now - frame.LastNackUs;
            if (sample > 0) SmoothedRttUs = SmoothedRttUs == 0 ? sample : (SmoothedRttUs * 7 + sample) / 8;
        }
        if (frame.Parity is { } groups)
        {
            foreach (var (start, group) in groups)
            {
                if (sliceIndex >= start && sliceIndex < start + group.Size)
                {
                    TryRecoverGroup(frame, start, group);
                    break;
                }
            }
        }
        CheckBacklog();
    }

    /// <summary>
    /// 收到一个校验包（<paramref name="symbol"/> 为包头之后的部分，归本对象所有）。<paramref name="codec"/> 为该帧数据包的格式。
    /// 一组收齐“数据片 + 校验包 ≥ 组大小”时立即还原缺的数据片。
    /// </summary>
    public void AddParity(VideoFec.Header header, byte[] symbol, VideoCodec codec)
    {
        if (symbol.Length != header.SymbolLength || header.GroupSize > VideoFec.MaxGroupSize || header.ParityIndex >= VideoFec.MaxParityPerGroup) return;
        long now = _nowUs();
        if (FrameFor(header.FrameId, header.SliceCount, header.PtsUs, codec, now) is not { } frame) return;
        frame.LastUs = now;
        frame.Parity ??= [];
        if (!frame.Parity.TryGetValue(header.GroupStart, out var group))
        {
            // 分组不能重叠（不是同一次编码的校验包忽略）
            foreach (var (start, g) in frame.Parity)
            {
                if (header.GroupStart < start + g.Size && start < header.GroupStart + header.GroupSize) return;
            }
            group = new ParityGroup(header.GroupSize, header.SymbolLength);
            frame.Parity[header.GroupStart] = group;
        }
        else if (group.Size != header.GroupSize || group.SymbolLength != header.SymbolLength)
        {
            return;
        }
        if (group.Symbols[header.ParityIndex] is not null) return;
        group.Symbols[header.ParityIndex] = symbol;
        group.Count++;
        TryRecoverGroup(frame, header.GroupStart, group);
        CheckBacklog();
    }

    /// <summary>
    /// 找到（或建立）帧 <paramref name="frameId"/> 的重组状态；已交出 / 判丢的帧、分片数与之前不一致时返回 null。
    /// 帧号跳得太远时放弃之前的帧；中间没见过的帧号先占位，好请求整帧重传并按时判丢。
    /// </summary>
    private Pending? FrameFor(uint frameId, int sliceCount, long ptsUs, VideoCodec codec, long now)
    {
        if (!_started)
        {
            _started = true;
            _next = frameId;
        }
        if (frameId < _next) return null; // 已交出或已判丢的帧迟到的分片（含重复的重传）

        if (frameId - _next > MaxAheadFrames)
        {
            // 帧号跳变：之前的全部放弃
            _frames.Clear();
            _next = frameId;
            _resyncLost = true;
        }

        // 只在首次遇到新帧时检查缺口，同一帧的后续分片直接复用已有记录。
        if (!_frames.TryGetValue(frameId, out var frame))
        {
            for (uint id = _next; id < frameId; id++)
            {
                if (!_frames.ContainsKey(id)) _frames[id] = new Pending(now);
            }
            frame = new Pending(now);
            _frames[frameId] = frame;
        }
        if (frame.Slices is null)
        {
            frame.Slices = new byte[]?[sliceCount];
            frame.PtsUs = ptsUs;
            frame.Codec = codec;
        }
        else if (frame.Slices.Length != sliceCount)
        {
            return null;
        }
        return frame;
    }

    private void CheckBacklog()
    {
        if (_frames.Count > MaxPendingFrames)
        {
            // 积压太多：最早的一帧（即下一帧）判丢，TryTake 会交出丢帧标记
            _frames.First().Value.ForceLost = true;
        }
    }

    private void TryRecoverGroup(Pending frame, int start, ParityGroup group)
    {
        if (frame.Complete || group.Count == 0) return;
        int n = VideoFec.TryRecover(frame.Slices!, start, group.Size, group.Symbols, group.SymbolLength);
        if (n <= 0) return;
        frame.Received += n;
        frame.FecRecoveredTotal += n;
        if (frame.Nacks == 0) frame.FecBeforeNack += n;
    }

    /// <summary>按帧号顺序取出下一帧（完整的帧，或判丢的标记）；下一帧还在等待时返回 false。</summary>
    public bool TryTake(out AssembledFrame frame)
    {
        frame = default;
        if (_resyncLost)
        {
            _resyncLost = false;
            LostFrames++;
            ExpectedSlices++;
            LostSlices++;
            frame = new AssembledFrame(_next == 0 ? 0 : _next - 1, null, 0, VideoCodec.Hevc);
            return true;
        }
        if (!_started || !_frames.TryGetValue(_next, out var pending))
        {
            return false;
        }

        if (pending.Complete)
        {
            _frames.Remove(_next);
            var slices = pending.Slices!;
            byte[] data;
            if (slices.Length == 1)
            {
                data = slices[0]!;
            }
            else
            {
                int total = 0;
                foreach (var s in slices) total += s!.Length;
                data = new byte[total];
                int pos = 0;
                foreach (var s in slices)
                {
                    Buffer.BlockCopy(s!, 0, data, pos, s!.Length);
                    pos += s.Length;
                }
            }
            frame = new AssembledFrame(_next, data, pending.PtsUs, pending.Codec);
            // 与应收、丢失计数同时结算，避免校验恢复计入前一个统计周期。
            FecRecoveredSlices += pending.FecRecoveredTotal;
            ExpectedSlices += slices.Length;
            LostSlices += pending.Nacks == 0 ? pending.FecBeforeNack
                : pending.FirstNackWhole ? slices.Length
                : pending.FirstNackMissing + pending.FecBeforeNack;
            _next++;
            return true;
        }

        long now = _nowUs();
        // 只在等满 GiveUpUs（或重传次数用完且最后一次也已超过两倍间隔）后判丢：之前的版本 5 次请求在约 0.3 秒内用完就判丢，直播缓存用不上
        bool expired = pending.ForceLost ||
                       now - pending.FirstUs > GiveUpUs ||
                       (pending.Nacks >= MaxNacks && now - pending.LastNackUs > 2 * EffectiveNackIntervalUs);
        if (!expired) return false;

        _frames.Remove(_next);
        LostFrames++;
        if (pending.Slices is { } known)
        {
            FecRecoveredSlices += pending.FecRecoveredTotal;
            ExpectedSlices += known.Length;
            LostSlices += known.Length - (pending.Received - pending.FecRecoveredTotal);
        }
        else
        {
            ExpectedSlices++;
            LostSlices++;
        }
        frame = new AssembledFrame(_next, null, pending.PtsUs, pending.Codec);
        _next++;
        return true;
    }

    /// <summary>该请求重传的分片：帧号与缺的分片序号（null = 整帧都没收到）。每帧按 <see cref="NackDelayUs"/> / <see cref="NackIntervalUs"/> 节流。</summary>
    public List<(uint FrameId, int[]? Slices)> CollectNacks()
    {
        var result = new List<(uint, int[]?)>();
        long now = _nowUs();
        foreach (var (id, frame) in _frames)
        {
            if (frame.Complete || frame.ForceLost || frame.Nacks >= MaxNacks) continue;
            long wait = frame.Nacks == 0 ? now - frame.LastUs : now - frame.LastNackUs;
            if (wait < (frame.Nacks == 0 ? NackDelayUs : EffectiveNackIntervalUs)) continue;

            int[]? missing = null;
            if (frame.Slices is { } slices)
            {
                var list = new List<int>();
                int missingTotal = 0;
                for (int i = 0; i < slices.Length; i++)
                {
                    if (slices[i] is not null) continue;
                    missingTotal++;
                    // 有校验包的组：只请求校验包补不回来的那几片（补到后其余的由校验包还原）
                    if (ParityGroupOf(frame, i) is { } g && g.Spare > 0)
                    {
                        g.Spare--;
                        continue;
                    }
                    list.Add(i);
                }
                if (frame.Nacks == 0) frame.FirstNackMissing = missingTotal;
                if (frame.Parity is { } groups)
                {
                    foreach (var g in groups.Values) g.Spare = -1;
                }
                if (list.Count == 0)
                {
                    // 理论上不会发生（缺片不多于校验包时已还原）；保险起见整组照常请求
                    for (int i = 0; i < slices.Length; i++)
                    {
                        if (slices[i] is null) list.Add(i);
                    }
                }
                missing = [.. list];
            }
            else if (frame.Nacks == 0)
            {
                frame.FirstNackWhole = true;
            }
            frame.Nacks++;
            frame.LastNackUs = now;
            NackedSlices += missing?.Length ?? 1;
            result.Add((id, missing));
        }
        return result;
    }

    /// <summary>分片 <paramref name="index"/> 所在的校验组（准备好本轮可省下的请求数 <see cref="ParityGroup.Spare"/>）；没有时为 null。</summary>
    private static ParityGroup? ParityGroupOf(Pending frame, int index)
    {
        if (frame.Parity is not { } groups) return null;
        foreach (var (start, g) in groups)
        {
            if (index < start || index >= start + g.Size) continue;
            if (g.Spare < 0)
            {
                // 每轮第一次用到时：缺的比校验包多，收到几个校验包就能少请求几片；
                // 不多于校验包却没还原（数据不一致）时照常全部请求
                int missing = 0;
                for (int i = start; i < start + g.Size; i++)
                {
                    if (frame.Slices![i] is null) missing++;
                }
                g.Spare = missing > g.Count ? g.Count : 0;
            }
            return g;
        }
        return null;
    }

    private sealed class ParityGroup(int size, int symbolLength)
    {
        public readonly int Size = size;
        public readonly int SymbolLength = symbolLength;
        public readonly byte[]?[] Symbols = new byte[]?[VideoFec.MaxParityPerGroup];
        public int Count;
        /// <summary>本轮请求重传时还能少请求的片数（-1 = 本轮还没算）。</summary>
        public int Spare = -1;
    }

    private sealed class Pending(long nowUs)
    {
        public byte[]?[]? Slices;
        public Dictionary<int, ParityGroup>? Parity;
        public int FecBeforeNack;
        public int FecRecoveredTotal;
        public int FirstNackMissing;
        public bool FirstNackWhole;
        public int Received;
        public long FirstUs = nowUs;
        public long LastUs = nowUs;
        public long LastNackUs;
        public int Nacks;
        public bool RttSampled;
        public long PtsUs;
        public VideoCodec Codec;
        public bool ForceLost;

        public bool Complete => Slices is not null && Received == Slices.Length;
    }
}
