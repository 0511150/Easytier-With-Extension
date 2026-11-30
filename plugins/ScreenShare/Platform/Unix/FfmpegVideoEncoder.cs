using System.Diagnostics;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// 一个 ffmpeg 采集 + 硬件编码子进程（H.265 / H.264，按编码器）：从标准输出读取 Annex B 码流，切分为访问单元，保证关键帧带参数集后回调。
/// 进程意外退出、启动后长时间没有输出或中途停止输出时 <see cref="IsFaulted"/> 变为 true，由上层换下一个编码器。
/// </summary>
public sealed class FfmpegVideoEncoder : IDisposable
{
    /// <summary>
    /// 输出暂停多久后把缓冲中的最后一帧当作完整的一帧送出（毫秒）。ffmpeg 每帧一次写出（-flush_packets 1），
    /// 帧内的数据之间不会有这么长的停顿；画面静止不出帧时最后一帧不必等下一帧。
    /// </summary>
    public const int IdleFlushMilliseconds = 30;

    private readonly string _ffmpegPath;
    private readonly IReadOnlyList<string> _arguments;
    private readonly Action<EncodedAccessUnit, long> _onAccessUnit;
    private readonly TimeSpan _startupTimeout;
    private readonly TimeSpan _stallTimeout;
    private readonly AnnexBAccessUnitSplitter _splitter;
    private readonly object _splitterLock = new();
    private long _readCount;
    private long _flushedAtReadCount;
    private FfmpegProcess? _process;
    private Thread? _readerThread;
    private long _startedTimestamp;
    private long _lastOutputTimestamp;
    private long _framesOutput;
    private volatile bool _exited;
    private volatile bool _disposed;

    /// <param name="onAccessUnit">在读取线程上回调：访问单元与单调递增的微秒时间戳。</param>
    public FfmpegVideoEncoder(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        FfmpegEncoderProfile profile,
        int width,
        int height,
        Action<EncodedAccessUnit, long> onAccessUnit,
        TimeSpan? startupTimeout = null,
        TimeSpan? stallTimeout = null,
        int fps = 0)
    {
        _ffmpegPath = ffmpegPath;
        _arguments = arguments;
        Profile = profile;
        Width = width;
        Height = height;
        _onAccessUnit = onAccessUnit;
        _startupTimeout = startupTimeout ?? TimeSpan.FromSeconds(10);
        _stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(5);
        _splitter = new AnnexBAccessUnitSplitter(profile.Codec);
        Fps = fps;
    }

    public FfmpegEncoderProfile Profile { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>编码帧率（启动参数里的值；0 为未知，按共享设置）。</summary>
    public int Fps { get; }

    public VideoEncoderInfo Info => new(Width, Height, Profile.Name, Profile.Codec, Profile.IsSoftware, Fps);

    public long FramesOutput => Interlocked.Read(ref _framesOutput);

    /// <summary>最近一次输出访问单元的时刻（<see cref="Stopwatch.GetTimestamp"/>）；还没有输出时为 0。</summary>
    public long LastOutputTimestamp => Interlocked.Read(ref _lastOutputTimestamp);

    /// <summary>进程已退出、启动超时（<c>startupTimeout</c> 内没有任何输出）或输出停滞超过 <c>stallTimeout</c>。</summary>
    public bool IsFaulted
    {
        get
        {
            if (_disposed || _process is null) return false;
            if (_exited) return true;
            long now = Stopwatch.GetTimestamp();
            long last = Interlocked.Read(ref _lastOutputTimestamp);
            return last == 0
                ? Stopwatch.GetElapsedTime(_startedTimestamp, now) > _startupTimeout
                : Stopwatch.GetElapsedTime(last, now) > _stallTimeout;
        }
    }

    /// <summary>失败原因（ffmpeg 标准错误的最后一行），没有时为 null。</summary>
    public string? FaultReason => _process?.LastErrorLine;

    /// <summary>完整的标准错误尾部（诊断用）。</summary>
    public string StandardErrorTail => _process?.StandardErrorTail ?? string.Empty;

    /// <summary>启动进程；ffmpeg 无法启动时抛出异常。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process is not null) return;
        _startedTimestamp = Stopwatch.GetTimestamp();
        _process = FfmpegProcess.Start(_ffmpegPath, _arguments, redirectInput: false, redirectOutput: true);
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = $"ffmpeg {Profile.Name} 输出" };
        _readerThread.Start();
    }

    private void ReadLoop()
    {
        var process = _process!;
        var buffer = new byte[64 * 1024];
        var units = new List<EncodedAccessUnit>();
        using var idleTimer = new Timer(_ => FlushIdlePicture(), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            var stdout = process.StandardOutput;
            while (!_disposed)
            {
                int read = stdout.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                lock (_splitterLock)
                {
                    _readCount++;
                    _splitter.Push(buffer.AsSpan(0, read), units);
                    Deliver(units);
                }
                // 一段时间没有新数据时把缓冲中的最后一帧送出（画面静止时采集设备不再出帧，否则要等下一帧到达）
                idleTimer.Change(IdleFlushMilliseconds, Timeout.Infinite);
            }
            idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (!_disposed)
            {
                lock (_splitterLock)
                {
                    _splitter.Flush(units);
                    Deliver(units);
                }
            }
        }
        catch
        {
        }
        finally
        {
            _exited = true;
        }
    }

    /// <summary>空闲计时到期：期间没有新数据就把缓冲中的图像当作完整的一帧送出。</summary>
    private void FlushIdlePicture()
    {
        if (_disposed) return;
        lock (_splitterLock)
        {
            if (_readCount == _flushedAtReadCount) return;
            _flushedAtReadCount = _readCount;
            var units = new List<EncodedAccessUnit>(1);
            if (_splitter.TryCompletePicture(units))
            {
                Deliver(units);
            }
        }
    }

    private void Deliver(List<EncodedAccessUnit> units)
    {
        if (units.Count == 0) return;
        foreach (var unit in units)
        {
            var fixedUnit = AnnexB.EnsureParameterSets(unit, _splitter.CachedParameterSets);
            Interlocked.Exchange(ref _lastOutputTimestamp, Stopwatch.GetTimestamp());
            Interlocked.Increment(ref _framesOutput);
            if (_disposed) break;
            try
            {
                _onAccessUnit(fixedUnit, MonotonicMicroseconds());
            }
            catch
            {
            }
        }
        units.Clear();
    }

    /// <summary>进程级单调时钟（微秒），跨编码器重建保持递增。</summary>
    public static long MonotonicMicroseconds() =>
        (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _process?.Dispose();
        _readerThread?.Join(TimeSpan.FromSeconds(2));
    }
}
