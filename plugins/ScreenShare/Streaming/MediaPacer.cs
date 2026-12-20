using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;

namespace ScreenShare.Streaming;

/// <summary>
/// 共享端视频发送（插件 2.0.16 起）：
/// <list type="bullet">
///   <item>限速：每位观众一条发送队列，按令牌桶以 <see cref="PacingMbps"/> 匀速发出。关键帧（可达数百 KB）不再一次性涌出，
///   避免在组网的中继 / 代理链路上撑爆队列、成片丢包。</item>
///   <item>重传：最近 <see cref="HistoryFrames"/> 帧的分片留存，观看端 <c>nack</c> 时插队重发（只发给提出请求的观众）。</item>
///   <item>纠错（2.0.25 起）：支持的观众每组数据片后跟若干校验包（<see cref="VideoFec"/>），比例按该观众回报的丢包率定，关键帧总有。
///   校验包按全部观众里最高的比例生成一次，每位观众各取前若干个；不进重传留存。</item>
/// </list>
/// 队列积压超过 <see cref="MaxQueueBytes"/>（链路长期跟不上）时丢弃最早的待发分片，观看端按丢包处理（重传或请求关键帧）。
/// 线程安全；<paramref name="send"/> 在发送线程上调用，异常由调用方处理。
/// </summary>
public sealed class MediaPacer : IDisposable
{
    /// <summary>留存供重传的帧数（30fps 约 3 秒，60fps 约 1.5 秒）。</summary>
    public const int HistoryFrames = 90;

    /// <summary>留存分片的总字节上限。</summary>
    public const long MaxHistoryBytes = 24L * 1024 * 1024;

    /// <summary>每位观众待发字节上限（约为 20 Mbps 下 2.5 秒的量）。</summary>
    public const long MaxQueueBytes = 6L * 1024 * 1024;

    /// <summary>限速的下限（Mbps）：码率很低时也给关键帧留出足够的发送速度。</summary>
    public const int MinPacingMbps = 8;

    /// <summary>限速相对视频码率的倍数：编码器的瞬时码率（尤其关键帧）远高于平均码率。</summary>
    public const double PacingFactor = 2.5;

    /// <summary>令牌桶最多攒下的时长（发送线程被推迟时允许补发的量；同时是最大突发）。</summary>
    public const int BurstMs = 20;

    private readonly Action<byte[], IPEndPoint>? _send;
    private readonly Action<byte[], string, IPEndPoint>? _sendTo;
    private readonly Func<long> _nowUs;
    private readonly object _lock = new();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, byte[][]> _history = [];
    private readonly Queue<uint> _historyOrder = new();
    private long _historyBytes;
    private int _bitrateMbps = 2;
    private readonly Thread? _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _disposed;

    /// <param name="send">发出一个 UDP 包（在发送线程上调用）。</param>
    /// <param name="nowUs">单调时钟（微秒），测试用。</param>
    /// <param name="startThread">false 时不启动发送线程，由测试调用 <see cref="Pump"/>。</param>
    public MediaPacer(Action<byte[], IPEndPoint> send, Func<long>? nowUs = null, bool startThread = true)
        : this(send, null, nowUs, startThread)
    {
    }

    /// <param name="sendTo">发出一个 UDP 包并带上观众 id（经统一端口网关时多位观众可能共用同一地址，需按 id 找到各自的频道）。</param>
    public MediaPacer(Action<byte[], string, IPEndPoint> sendTo, Func<long>? nowUs = null, bool startThread = true)
        : this(null, sendTo, nowUs, startThread)
    {
    }

    private MediaPacer(Action<byte[], IPEndPoint>? send, Action<byte[], string, IPEndPoint>? sendTo, Func<long>? nowUs, bool startThread)
    {
        _send = send;
        _sendTo = sendTo;
        _nowUs = nowUs ?? (() => Stopwatch.GetElapsedTime(0).Ticks / 10);
        if (startThread)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "屏幕共享 · 媒体发送" };
            _thread.Start();
        }
    }

    /// <summary>当前视频码率（Mbps），决定限速。</summary>
    public int BitrateMbps
    {
        get => Volatile.Read(ref _bitrateMbps);
        set => Volatile.Write(ref _bitrateMbps, Math.Max(1, value));
    }

    /// <summary>每位观众的发送速率上限（Mbps）。</summary>
    public double PacingMbps => Math.Max(MinPacingMbps, BitrateMbps * PacingFactor);

    /// <summary>累计重传的分片数（诊断用）。</summary>
    public long Retransmitted => Interlocked.Read(ref _retransmitted);
    private long _retransmitted;

    /// <summary>因积压丢弃的分片数（诊断用）。</summary>
    public long Dropped => Interlocked.Read(ref _dropped);
    private long _dropped;

    /// <summary>累计排入的校验包数（诊断用）。</summary>
    public long ParitySent => Interlocked.Read(ref _paritySent);
    private long _paritySent;

    /// <summary>累计按需补发的 HARQ 增量校验包数（二次 NACK 或高丢包时生成新校验包，诊断用）。</summary>
    public long HarqRepairSent => Interlocked.Read(ref _harqRepairSent);
    private long _harqRepairSent;

    /// <summary>触发单次 NACK 即附加 HARQ 增量校验包的丢包率阈值。</summary>
    public const double HarqImmediateLossThreshold = 0.10;

    /// <summary>该观众是否接收校验包（观众 hello 声明支持时打开）。</summary>
    public void SetViewerFec(string id, bool enabled)
    {
        lock (_lock)
        {
            if (_lanes.TryGetValue(id, out var lane)) lane.Fec = enabled;
        }
    }

    /// <summary>该观众最近的丢包率（0~1，重传、纠错之前）与累计样本数，决定发给它的尾部目标校验包数。</summary>
    public void SetViewerLoss(string id, double loss, long samples = 0)
    {
        lock (_lock)
        {
            if (_lanes.TryGetValue(id, out var lane))
            {
                lane.Loss = double.IsFinite(loss) ? Math.Clamp(loss, 0, 1) : 0;
                lane.Samples = Math.Max(0, samples);
            }
        }
    }

    /// <summary>该观众当前普通帧 / 关键帧的冗余比例（测试 / 诊断用；不接收校验包时为 0）。</summary>
    public (double Delta, double Key) FecRatios(string id)
    {
        lock (_lock)
        {
            return _lanes.TryGetValue(id, out var lane) && lane.Fec
                ? (VideoFec.RatioFor(lane.Loss, keyFrame: false), VideoFec.RatioFor(lane.Loss, keyFrame: true))
                : (0, 0);
        }
    }

    /// <summary>该观众的积压按限速折算的时长（毫秒），用于判断链路是否跟不上。</summary>
    public double QueuedMs(string id)
    {
        double bytesPerMs = PacingMbps * 1000 / 8;
        return QueuedBytes(id) / Math.Max(1, bytesPerMs);
    }

    public void AddViewer(string id, IPEndPoint endPoint)
    {
        lock (_lock)
        {
            _lanes[id] = new Lane(id, endPoint, _nowUs());
        }
    }

    public void RemoveViewer(string id)
    {
        lock (_lock)
        {
            _lanes.Remove(id);
        }
    }

    /// <summary>该观众待发的字节数（测试 / 诊断用）。</summary>
    public long QueuedBytes(string id)
    {
        lock (_lock)
        {
            return _lanes.TryGetValue(id, out var lane) ? lane.Bytes : 0;
        }
    }

    /// <summary>一帧的全部分片：留存供重传，并排进每位观众的队列（支持纠错的观众每组数据片后跟尾部目标校验包）。</summary>
    public void SendFrame(uint frameId, byte[][] packets, bool keyFrame = false)
    {
        if (packets.Length == 0) return;
        List<(int Start, int Count)>? groups = null;
        int[]? maxParityPerGroup = null;
        lock (_lock)
        {
            foreach (var lane in _lanes.Values)
            {
                if (!lane.Fec) continue;
                groups ??= VideoFec.Groups(packets.Length);
                maxParityPerGroup ??= new int[groups.Count];
                for (int g = 0; g < groups.Count; g++)
                {
                    int m = VideoFec.ParityCountForTail(groups[g].Count, lane.Loss, keyFrame, lane.Samples);
                    if (m > maxParityPerGroup[g]) maxParityPerGroup[g] = m;
                }
            }
        }
        // 校验包在锁外生成（编码线程上，关键帧约 1~2ms）
        byte[][][]? parity = null;
        if (groups is not null && maxParityPerGroup is not null && packets[0].Length > VideoFec.DataHeaderSize && maxParityPerGroup.Any(m => m > 0))
        {
            parity = new byte[groups.Count][][];
            byte dataType = packets[0][2];
            long ptsUs = BinaryPrimitives.ReadInt64LittleEndian(packets[0].AsSpan(11, 8));
            for (int g = 0; g < groups.Count; g++)
            {
                var (start, count) = groups[g];
                parity[g] = maxParityPerGroup[g] > 0
                    ? VideoFec.BuildParity(packets, start, count, maxParityPerGroup[g], frameId, dataType, ptsUs)
                    : [];
            }
        }
        lock (_lock)
        {
            if (!_history.ContainsKey(frameId))
            {
                _history[frameId] = packets;
                _historyOrder.Enqueue(frameId);
                foreach (var p in packets) _historyBytes += p.Length;
                while (_historyOrder.Count > 0 && (_historyOrder.Count > HistoryFrames || _historyBytes > MaxHistoryBytes))
                {
                    uint old = _historyOrder.Dequeue();
                    if (_history.Remove(old, out var removed))
                    {
                        foreach (var p in removed) _historyBytes -= p.Length;
                    }
                    foreach (var l in _lanes.Values) l.ForgetFrame(old);
                }
            }
            foreach (var lane in _lanes.Values)
            {
                if (!lane.Fec || parity is null || groups is null)
                {
                    foreach (var p in packets) lane.Enqueue(p, priority: false);
                }
                else
                {
                    // 一组数据片后紧跟该组的尾部目标校验包：组内丢的片在这组的校验包到达时就能还原
                    for (int g = 0; g < groups.Count; g++)
                    {
                        var (start, count) = groups[g];
                        for (int i = start; i < start + count; i++) lane.Enqueue(packets[i], priority: false);
                        int m = Math.Min(VideoFec.ParityCountForTail(count, lane.Loss, keyFrame, lane.Samples), parity[g].Length);
                        for (int j = 0; j < m; j++) lane.Enqueue(parity[g][j], priority: false);
                        lane.RecordInitialParity(frameId, start, m);
                        Interlocked.Add(ref _paritySent, m);
                    }
                }
                TrimLocked(lane);
            }
        }
        _wake.Set();
    }

    /// <summary>
    /// 观众 <paramref name="viewerId"/> 请求重传 <paramref name="frameId"/> 的分片（null 或空为全部）。插到该观众队列的最前面；
    /// 已不在留存里的帧忽略。对支持 FEC 的观众，若同一帧二次及以上请求重传（或丢包率 ≥ 10%），
    /// 额外为受影响的分组按需生成新的增量校验包（HARQ），即使重传数据片再次丢失也能立即还原。
    /// 返回排入的分片数（含增量校验包）。
    /// </summary>
    public int Resend(string viewerId, uint frameId, IReadOnlyCollection<int>? slices)
    {
        int count = 0;
        List<(int Start, int Count, int ParityIndex, byte[][] Packets)>? harqRequests = null;
        lock (_lock)
        {
            if (!_lanes.TryGetValue(viewerId, out var lane) || !_history.TryGetValue(frameId, out var packets)) return 0;
            int nackAttempt = lane.IncrementFrameNack(frameId);
            HashSet<int>? affectedSlices = null;
            if (slices is null || slices.Count == 0)
            {
                foreach (var p in packets)
                {
                    if (!lane.EnqueueResend(p)) continue;
                    count++;
                }
            }
            else
            {
                foreach (int i in slices.Distinct())
                {
                    if (i < 0 || i >= packets.Length) continue;
                    if (!lane.EnqueueResend(packets[i])) continue;
                    count++;
                    (affectedSlices ??= []).Add(i);
                }
            }
            bool wantHarq = lane.Fec && packets.Length > 0 && packets[0].Length > VideoFec.DataHeaderSize &&
                            (nackAttempt >= 2 || lane.Loss >= HarqImmediateLossThreshold);
            if (wantHarq && (affectedSlices is { Count: > 0 } || (slices is null || slices.Count == 0)))
            {
                var groups = VideoFec.Groups(packets.Length);
                foreach (var (start, groupSize) in groups)
                {
                    bool hit = affectedSlices is null;
                    if (!hit)
                    {
                        foreach (int idx in affectedSlices!)
                        {
                            if (idx >= start && idx < start + groupSize) { hit = true; break; }
                        }
                    }
                    if (!hit) continue;
                    int nextIdx = lane.TakeNextParityIndex(frameId, start);
                    if (nextIdx >= 0)
                    {
                        (harqRequests ??= []).Add((start, groupSize, nextIdx, packets));
                    }
                }
            }
            TrimLocked(lane);
        }
        if (harqRequests is not null)
        {
            var generated = new List<byte[]>(harqRequests.Count);
            foreach (var (start, groupSize, parityIdx, packets) in harqRequests)
            {
                byte dataType = packets[0][2];
                long ptsUs = BinaryPrimitives.ReadInt64LittleEndian(packets[0].AsSpan(11, 8));
                if (VideoFec.BuildSingleParity(packets, start, groupSize, parityIdx, frameId, dataType, ptsUs) is { } repair)
                {
                    generated.Add(repair);
                }
            }
            if (generated.Count > 0)
            {
                lock (_lock)
                {
                    if (_lanes.TryGetValue(viewerId, out var lane))
                    {
                        foreach (var repair in generated)
                        {
                            lane.Enqueue(repair, priority: true);
                            count++;
                        }
                        TrimLocked(lane);
                        Interlocked.Add(ref _harqRepairSent, generated.Count);
                        Interlocked.Add(ref _paritySent, generated.Count);
                    }
                }
            }
        }
        Interlocked.Add(ref _retransmitted, count);
        if (count > 0) _wake.Set();
        return count;
    }

    private void TrimLocked(Lane lane)
    {
        // 积压太多：链路跟不上，丢掉最早的待发分片（先丢普通队列，重传最后丢）
        while (lane.Bytes > MaxQueueBytes && lane.DropOldest())
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>按令牌发出能发的分片；返回是否还有待发的分片。</summary>
    public bool Pump()
    {
        List<(byte[] Packet, string Id, IPEndPoint To)>? batch = null;
        bool pending = false;
        long now = _nowUs();
        double bytesPerUs = PacingMbps / 8.0;
        double burst = Math.Max(bytesPerUs * BurstMs * 1000, 8 * 1200);
        lock (_lock)
        {
            foreach (var lane in _lanes.Values)
            {
                long elapsed = Math.Max(0, now - lane.LastRefillUs);
                lane.LastRefillUs = now;
                lane.Tokens = Math.Min(burst, lane.Tokens + elapsed * bytesPerUs);
                while (lane.TryPeek(out var packet) && (lane.Tokens >= packet.Length || lane.Tokens >= burst))
                {
                    lane.Dequeue();
                    lane.Tokens -= packet.Length;
                    (batch ??= []).Add((packet, lane.Id, lane.EndPoint));
                }
                if (lane.Bytes > 0) pending = true;
            }
        }
        if (batch is not null)
        {
            foreach (var (packet, id, to) in batch)
            {
                try
                {
                    if (_sendTo is not null) _sendTo(packet, id, to);
                    else _send!(packet, to);
                }
                catch
                {
                }
            }
        }
        return pending;
    }

    private void Run()
    {
        while (!_disposed)
        {
            bool pending;
            try
            {
                pending = Pump();
            }
            catch
            {
                pending = false;
            }
            if (pending)
            {
                // 共享端有观众时定时器精度为 1ms（WindowsVideoStreamer），这里按约 1ms 的节奏补充令牌
                Thread.Sleep(1);
            }
            else
            {
                _wake.WaitOne(100);
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _wake.Set();
        _thread?.Join(500);
        _wake.Dispose();
        lock (_lock)
        {
            _lanes.Clear();
            _history.Clear();
            _historyOrder.Clear();
            _historyBytes = 0;
        }
    }

    private sealed class Lane(string id, IPEndPoint endPoint, long nowUs)
    {
        private readonly Queue<byte[]> _priority = new();
        private readonly Queue<byte[]> _normal = new();
        /// <summary>已在重传队列里的分片（同一分片被多次 nack 时只发一次，弱网下不再重复占用带宽）。</summary>
        private readonly HashSet<byte[]> _queuedResends = new(ReferenceEqualityComparer.Instance);

        /// <summary>排入重传队列；该分片已在队列里时返回 false。</summary>
        public bool EnqueueResend(byte[] packet)
        {
            if (!_queuedResends.Add(packet)) return false;
            Enqueue(packet, priority: true);
            return true;
        }

        public string Id { get; } = id;
        public IPEndPoint EndPoint { get; } = endPoint;
        public bool Fec { get; set; }
        public double Loss { get; set; }
        public long Samples { get; set; }
        public long LastRefillUs { get; set; } = nowUs;
        public double Tokens { get; set; }
        public long Bytes { get; private set; }
        private readonly Dictionary<uint, int> _frameNacks = [];
        private readonly Dictionary<(uint FrameId, int GroupStart), int> _nextParityIndex = [];

        public int IncrementFrameNack(uint frameId)
        {
            int next = _frameNacks.GetValueOrDefault(frameId) + 1;
            _frameNacks[frameId] = next;
            return next;
        }

        public void RecordInitialParity(uint frameId, int groupStart, int count)
        {
            _nextParityIndex[(frameId, groupStart)] = count;
        }

        public int TakeNextParityIndex(uint frameId, int groupStart)
        {
            int idx = _nextParityIndex.GetValueOrDefault((frameId, groupStart));
            if (idx >= VideoFec.MaxParityPerGroup) return -1;
            _nextParityIndex[(frameId, groupStart)] = idx + 1;
            return idx;
        }

        public void ForgetFrame(uint frameId)
        {
            _frameNacks.Remove(frameId);
            if (_nextParityIndex.Count == 0) return;
            List<(uint, int)>? stale = null;
            foreach (var key in _nextParityIndex.Keys)
            {
                if (key.FrameId == frameId) (stale ??= []).Add(key);
            }
            if (stale is not null)
            {
                foreach (var key in stale) _nextParityIndex.Remove(key);
            }
        }

        public void Enqueue(byte[] packet, bool priority)
        {
            (priority ? _priority : _normal).Enqueue(packet);
            Bytes += packet.Length;
        }

        public bool TryPeek(out byte[] packet)
        {
            if (_priority.TryPeek(out packet!)) return true;
            return _normal.TryPeek(out packet!);
        }

        public void Dequeue()
        {
            var packet = _priority.Count > 0 ? _priority.Dequeue() : _normal.Dequeue();
            _queuedResends.Remove(packet);
            Bytes -= packet.Length;
        }

        public bool DropOldest()
        {
            var queue = _normal.Count > 0 ? _normal : _priority;
            if (queue.Count == 0) return false;
            var packet = queue.Dequeue();
            _queuedResends.Remove(packet);
            Bytes -= packet.Length;
            return true;
        }
    }
}
