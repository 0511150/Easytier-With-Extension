using System.Diagnostics;
using System.Threading.Channels;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// 基于 ffmpeg 的 PCM 播放器：s16le 48 kHz 立体声写入 ffmpeg 标准输入，由平台给出的输出设备参数播放
/// （Linux 如 <c>-f pulse default</c> / <c>-f alsa default</c>，macOS 如 <c>-f audiotoolbox -audio_device_index 0 -</c>）。
/// 写入经有界队列交给后台线程，积压超过约 300 ms 时丢弃最旧的数据以控制延迟；进程退出后按需重启（至少间隔 2 秒）。
/// </summary>
public sealed class FfmpegPcmPlayer : IDisposable
{
    private const int MaxQueuedChunks = 15;

    private readonly string _ffmpegPath;
    private readonly IReadOnlyList<string> _arguments;
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxQueuedChunks)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true
    });
    private readonly Thread _writerThread;
    private FfmpegProcess? _process;
    private long _lastStartTimestamp;
    private volatile bool _disposed;

    public FfmpegPcmPlayer(string ffmpegPath, IReadOnlyList<string> outputArgs)
    {
        _ffmpegPath = ffmpegPath;
        _arguments = FfmpegArgs.BuildPcmPlayback(outputArgs);
        _writerThread = new Thread(WriteLoop) { IsBackground = true, Name = "ffmpeg 声音播放" };
        _writerThread.Start();
    }

    /// <summary>当前 ffmpeg 进程是否在运行（诊断用）。</summary>
    public bool IsRunning => _process is { HasExited: false };

    /// <summary>排队一段 s16le 数据（不阻塞）。</summary>
    public void Write(byte[] s16le)
    {
        if (_disposed || s16le.Length == 0) return;
        _queue.Writer.TryWrite(s16le);
    }

    private void WriteLoop()
    {
        var reader = _queue.Reader;
        try
        {
            while (!_disposed)
            {
                if (!reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) break;
                while (reader.TryRead(out var chunk))
                {
                    if (_disposed) return;
                    var process = EnsureProcess();
                    if (process is null) continue; // 启动失败或冷却中：丢弃
                    try
                    {
                        process.StandardInput.Write(chunk);
                        process.StandardInput.Flush();
                    }
                    catch
                    {
                        process.Dispose();
                        _process = null;
                    }
                }
            }
        }
        catch
        {
        }
    }

    private FfmpegProcess? EnsureProcess()
    {
        if (_process is { HasExited: false } running) return running;
        _process?.Dispose();
        _process = null;
        long now = Stopwatch.GetTimestamp();
        if (_lastStartTimestamp != 0 && Stopwatch.GetElapsedTime(_lastStartTimestamp, now) < TimeSpan.FromSeconds(2)) return null;
        _lastStartTimestamp = now;
        try
        {
            _process = FfmpegProcess.Start(_ffmpegPath, _arguments, redirectInput: true, redirectOutput: false);
        }
        catch
        {
            _process = null;
        }
        return _process;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Writer.TryComplete();
        _writerThread.Join(TimeSpan.FromSeconds(1));
        _process?.Dispose();
        _process = null;
    }
}

/// <summary>观看端声音：Opus（Concentus 解码）→ PCM → <see cref="FfmpegPcmPlayer"/>。首个声音包到达时才启动 ffmpeg。</summary>
public sealed class FfmpegOpusAudioPlayer : IAudioPlayer
{
    private readonly string _ffmpegPath;
    private readonly IReadOnlyList<string> _outputArgs;
    private readonly OpusPcmDecoder _decoder = new();
    private readonly object _lock = new();
    private FfmpegPcmPlayer? _player;
    private bool _disposed;

    public FfmpegOpusAudioPlayer(string ffmpegPath, IReadOnlyList<string> outputArgs)
    {
        _ffmpegPath = ffmpegPath;
        _outputArgs = outputArgs;
    }

    public bool Muted { get; set; }

    public void PlayOpusPacket(byte[] opus)
    {
        if (Muted || opus.Length == 0) return;
        lock (_lock)
        {
            if (_disposed) return;
            var pcm = _decoder.Decode(opus);
            if (pcm.IsEmpty) return;
            _player ??= new FfmpegPcmPlayer(_ffmpegPath, _outputArgs);
            _player.Write(OpusPcmDecoder.ToBytes(pcm));
        }
    }

    public void PlayPacketLoss()
    {
        if (Muted) return;
        lock (_lock)
        {
            if (_disposed || _player is null) return;
            var pcm = _decoder.DecodePacketLoss();
            if (!pcm.IsEmpty) _player.Write(OpusPcmDecoder.ToBytes(pcm));
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _player?.Dispose();
            _player = null;
        }
    }
}

/// <summary>
/// 共享端系统声音：ffmpeg 从平台给出的输入设备（Linux 如 PulseAudio / PipeWire 的 “&lt;默认输出&gt;.monitor”，
/// macOS 如 BlackHole 等回环设备）采集 s16le 48 kHz 立体声，编码为 Opus 包回调。进程退出后自动重启（至少间隔 2 秒），直到 Dispose。
/// </summary>
public sealed class FfmpegAudioCapturer : ISystemAudioCapturer
{
    private readonly string _ffmpegPath;
    private readonly IReadOnlyList<string> _arguments;
    private readonly Action<byte[]> _onOpusPacket;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private FfmpegProcess? _process;
    private volatile bool _disposed;

    public FfmpegAudioCapturer(string ffmpegPath, IReadOnlyList<string> inputArgs, Action<byte[]> onOpusPacket)
    {
        _ffmpegPath = ffmpegPath;
        _arguments = FfmpegArgs.BuildPcmCapture(inputArgs);
        _onOpusPacket = onOpusPacket;
    }

    public void Start()
    {
        if (_disposed || _thread is not null) return;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "ffmpeg 声音采集" };
        _thread.Start();
    }

    private void CaptureLoop()
    {
        var buffer = new byte[16 * 1024];
        while (!_disposed)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                var process = FfmpegProcess.Start(_ffmpegPath, _arguments, redirectInput: false, redirectOutput: true);
                _process = process;
                var encoder = new OpusPcmEncoder(_onOpusPacket);
                var stdout = process.StandardOutput;
                while (!_disposed)
                {
                    int read = stdout.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    encoder.WriteBytes(buffer.AsSpan(0, read));
                }
            }
            catch
            {
            }
            finally
            {
                _process?.Dispose();
                _process = null;
            }

            if (_disposed) break;
            var elapsed = Stopwatch.GetElapsedTime(started);
            var wait = TimeSpan.FromSeconds(2) - elapsed;
            if (wait > TimeSpan.Zero)
            {
                _cts.Token.WaitHandle.WaitOne(wait);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _process?.Dispose();
        _thread?.Join(TimeSpan.FromSeconds(2));
    }
}
