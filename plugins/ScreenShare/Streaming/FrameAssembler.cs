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
/// 中间整帧没收到（帧号跳过）时同样请求重传整帧。不是线程安全的，调用方加锁。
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

    public FrameAssembler(Func<long>? nowUs = null)
    {
        _nowUs = nowUs ?? (() => Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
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

    /// <summary>收到一个分片（<paramref name="payload"/> 归本对象所有）。</summary>
    public void Add(uint frameId, ushort sliceIndex, ushort sliceCount, long ptsUs, VideoCodec codec, byte[] payload)
    {
        if (sliceCount == 0 || sliceIndex >= sliceCount) return;
        long now = _nowUs();
        if (!_started)
        {
            _started = true;
            _next = frameId;
        }
        if (frameId < _next) return; // 已交出或已判丢的帧迟到的分片（含重复的重传）

        if (frameId - _next > MaxAheadFrames)
        {
            // 帧号跳变：之前的全部放弃
            _frames.Clear();
            _next = frameId;
            _resyncLost = true;
        }

        // 中间没见过的帧号先占位，好请求整帧重传并按时判丢
        for (uint id = _next; id < frameId; id++)
        {
            if (!_frames.ContainsKey(id)) _frames[id] = new Pending(now);
        }

        if (!_frames.TryGetValue(frameId, out var frame))
        {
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
            return;
        }
        frame.LastUs = now;
        if (frame.Slices[sliceIndex] is not null) return;
        frame.Slices[sliceIndex] = payload;
        frame.Received++;
        if (frame.Nacks == 1 && !frame.RttSampled)
        {
            // 只请求过一次：补到的分片一定是对这次请求的回应，往返时间可信
            frame.RttSampled = true;
            long sample = now - frame.LastNackUs;
            if (sample > 0) SmoothedRttUs = SmoothedRttUs == 0 ? sample : (SmoothedRttUs * 7 + sample) / 8;
        }

        if (_frames.Count > MaxPendingFrames)
        {
            // 积压太多：最早的一帧（即下一帧）判丢，TryTake 会交出丢帧标记
            _frames.First().Value.ForceLost = true;
        }
    }

    /// <summary>按帧号顺序取出下一帧（完整的帧，或判丢的标记）；下一帧还在等待时返回 false。</summary>
    public bool TryTake(out AssembledFrame frame)
    {
        frame = default;
        if (_resyncLost)
        {
            _resyncLost = false;
            LostFrames++;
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
            int total = 0;
            foreach (var s in slices) total += s!.Length;
            var data = new byte[total];
            int pos = 0;
            foreach (var s in slices)
            {
                Buffer.BlockCopy(s!, 0, data, pos, s!.Length);
                pos += s.Length;
            }
            frame = new AssembledFrame(_next, data, pending.PtsUs, pending.Codec);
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
                for (int i = 0; i < slices.Length; i++)
                {
                    if (slices[i] is null) list.Add(i);
                }
                missing = [.. list];
            }
            frame.Nacks++;
            frame.LastNackUs = now;
            NackedSlices += missing?.Length ?? 1;
            result.Add((id, missing));
        }
        return result;
    }

    private sealed class Pending(long nowUs)
    {
        public byte[]?[]? Slices;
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
