// ============================================================================================
// macOS 观看端声音播放：Opus（Concentus 解码）→ s16le 48 kHz 立体声 → 播放子进程的标准输入。
//   候选命令按顺序尝试（MacMediaDevices.BuildPlaybackCommands）：ffmpeg -f audiotoolbox → ffplay -nodisp。
//   某个命令连续两次启动后很快退出（3 秒内，如 ffmpeg 不支持 audiotoolbox、设备打不开），就改用下一个；
//   最后一个候选也失败时继续按 2 秒间隔重试它。写入经有界队列交给后台线程，积压超过约 300 ms 时丢弃最旧的数据以控制延迟。
//   与 FfmpegPcmPlayer（Linux 使用）行为一致，只多了候选切换。所有方法不抛异常。
// ============================================================================================

using System.Diagnostics;
using System.Threading.Channels;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.MacOS;

/// <summary>
/// 播放命令的选择策略（纯逻辑，便于测试）：记录每次进程退出时的存活时长，连续 <see cref="MaxQuickExits"/> 次“很快退出”就换下一个候选。
/// 不是线程安全的：只在播放线程上使用。
/// </summary>
public sealed class PlaybackCandidateSelector
{
    /// <summary>进程存活不到这么久就退出视为启动失败。</summary>
    public static readonly TimeSpan QuickExitThreshold = TimeSpan.FromSeconds(3);

    /// <summary>连续这么多次启动失败就换下一个候选。</summary>
    public const int MaxQuickExits = 2;

    private readonly int _count;
    private int _quickExits;

    public PlaybackCandidateSelector(int candidateCount)
    {
        _count = Math.Max(0, candidateCount);
    }

    /// <summary>当前候选序号；没有候选时为 -1。</summary>
    public int Current { get; private set; }

    public bool HasCandidate => _count > 0;

    /// <summary>当前进程退出：返回是否切换到了下一个候选（切换后应立即启动，不必等待重试间隔）。</summary>
    public bool OnExited(TimeSpan lifetime)
    {
        if (_count == 0) return false;
        if (lifetime >= QuickExitThreshold)
        {
            _quickExits = 0;
            return false;
        }
        _quickExits++;
        if (_quickExits >= MaxQuickExits && Current < _count - 1)
        {
            Current++;
            _quickExits = 0;
            return true;
        }
        return false;
    }
}

/// <summary>PCM 播放进程（s16le 48 kHz 立体声写入标准输入），失败时在候选命令间切换。</summary>
public sealed class MacPcmPipePlayer : IDisposable
{
    private const int MaxQueuedChunks = 15;
    private static readonly TimeSpan RestartInterval = TimeSpan.FromSeconds(2);

    private readonly IReadOnlyList<PcmPlaybackCommand> _commands;
    private readonly PlaybackCandidateSelector _selector;
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxQueuedChunks)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true
    });
    private readonly Thread _writerThread;
    private FfmpegProcess? _process;
    private long _startedTimestamp;
    private bool _restartImmediately;
    private volatile bool _disposed;

    public MacPcmPipePlayer(IReadOnlyList<PcmPlaybackCommand> commands)
    {
        _commands = commands;
        _selector = new PlaybackCandidateSelector(commands.Count);
        _writerThread = new Thread(WriteLoop) { IsBackground = true, Name = "macOS 声音播放" };
        _writerThread.Start();
    }

    /// <summary>当前使用的命令（诊断用）。</summary>
    public string? CurrentCommandName => _selector.HasCandidate ? _commands[_selector.Current].Name : null;

    /// <summary>排队一段 s16le 数据（不阻塞）。</summary>
    public void Write(byte[] s16le)
    {
        if (_disposed || s16le.Length == 0 || !_selector.HasCandidate) return;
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
                        RetireProcess();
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
        if (_process is not null) RetireProcess();

        long now = Stopwatch.GetTimestamp();
        if (!_restartImmediately && _startedTimestamp != 0 && Stopwatch.GetElapsedTime(_startedTimestamp, now) < RestartInterval) return null;
        _restartImmediately = false;
        _startedTimestamp = now;

        var command = _commands[_selector.Current];
        try
        {
            _process = FfmpegProcess.Start(command.FileName, command.Arguments, redirectInput: true, redirectOutput: false);
        }
        catch
        {
            _process = null;
            // 无法启动（文件不存在等）等同于立即退出
            _restartImmediately = _selector.OnExited(TimeSpan.Zero);
        }
        return _process;
    }

    /// <summary>结束当前进程并按存活时长更新候选。</summary>
    private void RetireProcess()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        var lifetime = _startedTimestamp == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_startedTimestamp);
        process.Dispose();
        _restartImmediately = _selector.OnExited(lifetime);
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

/// <summary>观看端声音：Opus → PCM → <see cref="MacPcmPipePlayer"/>。首个声音包到达时才启动播放进程。</summary>
public sealed class MacOpusAudioPlayer : IAudioPlayer
{
    private readonly IReadOnlyList<PcmPlaybackCommand> _commands;
    private readonly OpusPcmDecoder _decoder = new();
    private readonly object _lock = new();
    private MacPcmPipePlayer? _player;
    private bool _disposed;

    public MacOpusAudioPlayer(IReadOnlyList<PcmPlaybackCommand> commands)
    {
        _commands = commands;
    }

    public bool Muted { get; set; }

    /// <summary>播放候选命令（诊断与测试用）。</summary>
    public IReadOnlyList<PcmPlaybackCommand> Commands => _commands;

    public void PlayOpusPacket(byte[] opus)
    {
        if (Muted || opus is null || opus.Length == 0 || _commands.Count == 0) return;
        try
        {
            lock (_lock)
            {
                if (_disposed) return;
                var pcm = _decoder.Decode(opus);
                if (pcm.IsEmpty) return;
                _player ??= new MacPcmPipePlayer(_commands);
                _player.Write(OpusPcmDecoder.ToBytes(pcm));
            }
        }
        catch
        {
        }
    }

    public void PlayPacketLoss()
    {
        if (Muted || _commands.Count == 0) return;
        try
        {
            lock (_lock)
            {
                if (_disposed || _player is null) return;
                var pcm = _decoder.DecodePacketLoss();
                if (!pcm.IsEmpty) _player.Write(OpusPcmDecoder.ToBytes(pcm));
            }
        }
        catch
        {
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
