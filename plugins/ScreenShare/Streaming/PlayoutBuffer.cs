using System.Diagnostics;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Streaming;

/// <summary>观看端直播缓存的可选时长（秒）。0 为不缓存（2.0.23 起可选；远控开始时自动切换到 0）。</summary>
public static class PlayoutBufferSeconds
{
    public const int Default = 1;

    public static IReadOnlyList<int> Options { get; } = [0, 1, 2, 3, 5];

    public static bool IsValid(int seconds) => seconds is 0 or 1 or 2 or 3 or 5;

    public static int Normalize(int seconds) => IsValid(seconds) ? seconds : Default;

    /// <summary>工具栏下拉里的写法，如“缓存 2s”。</summary>
    public static string Label(int seconds) => Tr($"缓存 {seconds}s", $"Buffer {seconds}s");
}

/// <summary>
/// 音视频共享的直播时钟对齐基准：视频与音频共用同一发送端单调时钟时，用同一个 <c>base = min(now - ptsUs)</c>
/// 把两条流对齐到同一本机时间轴，消除各自独立对齐导致的音画不同步。
/// 若某条流的时间戳与共享基准相差超过 <see cref="EpochMismatchUs"/>（例如兼容旧版共享端从 0 开始的视频 PTS），
/// 该流自动退回独立基准，互不干扰。
/// </summary>
public sealed class PlayoutClock
{
    public const long EpochMismatchUs = 2_000_000;

    private readonly object _lock = new();
    private bool _hasBase;
    private long _base;
    private long _windowStartUs;
    private long _windowMin;

    public void Reset()
    {
        lock (_lock) _hasBase = false;
    }

    /// <summary>尝试用共享基准对齐；时间戳来自不同纪元（相差超过 <see cref="EpochMismatchUs"/>）时返回 false，由调用方退回独立基准。</summary>
    public bool TryAlign(long offset, long now, long delayUs, out long alignedBase)
    {
        lock (_lock)
        {
            if (!_hasBase)
            {
                _hasBase = true;
                _base = offset;
                _windowStartUs = now;
                _windowMin = offset;
                alignedBase = _base;
                return true;
            }
            long diff = offset - _base;
            if (Math.Abs(diff) > Math.Max(EpochMismatchUs, delayUs + PlayoutBuffer<object>.ResyncSlackUs))
            {
                alignedBase = 0;
                return false;
            }
            if (offset < _base) _base = offset;
            if (offset < _windowMin) _windowMin = offset;
            if (now - _windowStartUs >= PlayoutBuffer<object>.BaseWindowUs)
            {
                _base = _windowMin;
                _windowStartUs = now;
                _windowMin = offset;
            }
            alignedBase = _base;
            return true;
        }
    }
}

/// <summary>
/// 直播缓存：按发送端时间戳把收到的帧 / 音频包推迟固定时长再交出，抹平网络抖动（帧忽快忽慢到达时画面卡顿、撕裂）。
/// 发送端时钟与本机无关，按“到达时刻 − 时间戳”的最小值（最近 <see cref="BaseWindowUs"/> 内）对齐到本机时钟：
/// 最早到达的那批帧视为没有排队，其余帧按时间戳间隔依次交出。按到达顺序交出（视频帧不能乱序送进解码器）。
/// <see cref="Delay"/> 为 0 时直接在调用线程交出（远控时不缓存）。
/// </summary>
public sealed class PlayoutBuffer<T> : IDisposable
{
    /// <summary>时钟对齐基准的统计窗口：窗口结束时改用窗口内的最小值（容忍两端时钟的微小漂移）。</summary>
    public const long BaseWindowUs = 10_000_000;

    /// <summary>某帧比基准晚到这么多（超出缓存时长之外）时视为发送端时间戳跳变（重启编码器等），重新对齐。</summary>
    public const long ResyncSlackUs = 3_000_000;

    /// <summary>队列上限：超出时最早的项立即交出（不丢弃，视频帧丢了要等下一个关键帧）。</summary>
    public const int MaxQueued = 1000;

    // 音频可以跳过过期包追上画面，视频必须保留参考帧。
    internal long MaxLatenessUs { get; init; } = long.MaxValue;

    private readonly Action<T> _output;
    private readonly Func<long> _nowUs;
    private readonly PlayoutClock? _sharedClock;
    private readonly object _lock = new();
    private readonly Queue<(T Item, long DueLocalUs)> _queue = new();
    private readonly Thread? _thread;
    private long _delayUs;
    private bool _hasBase;
    private long _base;
    private long _windowStartUs;
    private long _windowMin;
    private bool _disposed;

    /// <param name="output">交出一项（在缓存线程上调用；缓存时长为 0 时在 <see cref="Enqueue"/> 的调用线程上）。异常被忽略。</param>
    /// <param name="name">缓存线程名（诊断用）。</param>
    /// <param name="nowUs">本机单调时钟（微秒），测试用；默认 <see cref="Stopwatch"/>。</param>
    /// <param name="startThread">false 时不启动缓存线程，由测试调用 <see cref="Pump"/>。</param>
    /// <param name="sharedClock">可选的音视频共享时钟基准（同一发送端单调时钟时保持音画同步）。</param>
    public PlayoutBuffer(Action<T> output, string name, Func<long>? nowUs = null, bool startThread = true, PlayoutClock? sharedClock = null)
    {
        _output = output;
        _nowUs = nowUs ?? (() => Stopwatch.GetElapsedTime(0).Ticks / 10);
        _sharedClock = sharedClock;
        if (startThread)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = name };
            _thread.Start();
        }
    }

    /// <summary>缓存时长。改动立即对已排队的项生效（改短时到期的项马上交出）。</summary>
    public TimeSpan Delay
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _delayUs) * 10);
        set
        {
            Interlocked.Exchange(ref _delayUs, Math.Max(0, value.Ticks / 10));
            lock (_lock) Monitor.PulseAll(_lock);
        }
    }

    /// <summary>当前排队的项数。</summary>
    public int Count
    {
        get
        {
            lock (_lock) return _queue.Count;
        }
    }

    /// <summary>放入一项。<paramref name="ptsUs"/> 为发送端时间戳（微秒，单调递增）。</summary>
    public void Enqueue(T item, long ptsUs)
    {
        long now = _nowUs();
        bool direct;
        lock (_lock)
        {
            if (_disposed) return;
            long delayUs = Interlocked.Read(ref _delayUs);
            long offset = now - ptsUs;
            long effectiveBase;
            if (_sharedClock is not null && _sharedClock.TryAlign(offset, now, delayUs, out long sharedBase))
            {
                effectiveBase = sharedBase;
                _hasBase = false;
            }
            else
            {
                if (!_hasBase)
                {
                    ResetBase(offset, now);
                }
                else
                {
                    if (offset < _base) _base = offset; // 比基准还早到：之前的帧都在排队，基准随之提前
                    else if (offset - _base > delayUs + ResyncSlackUs) ResetBase(offset, now); // 时间戳跳变
                    if (offset < _windowMin) _windowMin = offset;
                    if (now - _windowStartUs >= BaseWindowUs)
                    {
                        _base = _windowMin;
                        _windowStartUs = now;
                        _windowMin = offset;
                    }
                }
                effectiveBase = _base;
            }

            direct = delayUs == 0 && _queue.Count == 0;
            if (!direct)
            {
                _queue.Enqueue((item, ptsUs + effectiveBase));
                Monitor.Pulse(_lock);
            }
        }
        if (direct) Output(item);
    }

    /// <summary>丢弃排队的项并重新对齐时钟（换会话、断开时）。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _queue.Clear();
            _hasBase = false;
        }
    }

    /// <summary>交出所有到期的项；返回距离下一项到期的时长（微秒），队列空时为 -1。</summary>
    public long Pump()
    {
        while (true)
        {
            T item;
            lock (_lock)
            {
                if (_queue.Count == 0) return -1;
                var head = _queue.Peek();
                long wait = head.DueLocalUs + Interlocked.Read(ref _delayUs) - _nowUs();
                if (wait > 0 && _queue.Count <= MaxQueued) return wait;
                item = _queue.Dequeue().Item;
                if (wait < -MaxLatenessUs) continue;
            }
            Output(item);
        }
    }

    private void ResetBase(long offset, long now)
    {
        _hasBase = true;
        _base = offset;
        _windowStartUs = now;
        _windowMin = offset;
    }

    private void Output(T item)
    {
        try
        {
            _output(item);
        }
        catch
        {
        }
    }

    private void Run()
    {
        while (true)
        {
            long wait = Pump();
            lock (_lock)
            {
                if (_disposed) return;
                // 等待期间有新项、改了时长或释放时被唤醒
                if (_queue.Count == 0) Monitor.Wait(_lock);
                else if (wait > 0) Monitor.Wait(_lock, TimeSpan.FromTicks(Math.Clamp(wait, 1000, 100_000) * 10));
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _queue.Clear();
            Monitor.PulseAll(_lock);
        }
    }
}
