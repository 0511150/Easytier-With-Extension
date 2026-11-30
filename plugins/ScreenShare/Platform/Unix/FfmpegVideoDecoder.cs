using System.Collections.Concurrent;
using ScreenShare.Media;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// 基于 ffmpeg 子进程的 H.265 / H.264 解码器：访问单元经写入线程送进标准输入（每帧后补一个访问单元分隔符，让 ffmpeg 立即输出这一帧，
/// 不必等下一帧到达），标准输出读取固定尺寸的 BGRA 帧交给 <see cref="IBgraFrameSink"/>。
/// 输入积压（ffmpeg 跟不上）或进程退出（含硬件帧下载失败）时 <see cref="IsFaulted"/> 变为 true，观看端会重建解码器并请求关键帧。
/// 观看端只用 <see cref="CreateHardware"/>（强制硬件帧；H.264 硬件解码不可用时为软件解码）；构造函数接受现成的命令行，供测试验证进程管线。
/// </summary>
public sealed class FfmpegVideoDecoder : IVideoDecoder
{
    /// <summary>写入队列上限（帧）。超过说明解码跟不上，丢弃会破坏参考帧链，因此直接判定故障。</summary>
    public const int MaxQueuedFrames = 60;

    private readonly FfmpegProcess _process;
    private readonly IBgraFrameSink _sink;
    private readonly BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>());
    private readonly Thread _writerThread;
    private readonly Thread _readerThread;
    private readonly VideoCodec _codec;
    private readonly int _width;
    private readonly int _height;
    private int _presentedSinceLastCall;
    private long _framesPresented;
    private volatile bool _faulted;
    private volatile bool _disposed;

    /// <param name="arguments">完整的 ffmpeg 命令行：标准输入读 <paramref name="codec"/> 格式的 Annex B，标准输出写 <paramref name="outputWidth"/>×<paramref name="outputHeight"/> 的 BGRA 裸帧。</param>
    /// <exception cref="Exception">ffmpeg 无法启动时抛出。</exception>
    public FfmpegVideoDecoder(string ffmpegPath, IReadOnlyList<string> arguments, int outputWidth, int outputHeight, IBgraFrameSink sink, VideoCodec codec = VideoCodec.Hevc)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        _codec = codec;
        _width = Math.Max(2, outputWidth);
        _height = Math.Max(2, outputHeight);
        _sink = sink;
        _process = FfmpegProcess.Start(ffmpegPath, arguments, redirectInput: true, redirectOutput: true);
        _writerThread = new Thread(WriteLoop) { IsBackground = true, Name = "ffmpeg 解码输入" };
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "ffmpeg 解码输出" };
        _writerThread.Start();
        _readerThread.Start();
    }

    /// <summary>H.265 / H.264 硬件解码器（强制硬件帧，见 <see cref="FfmpegArgs.BuildDecode"/>），或 <see cref="FfmpegHardwareDecoder.Software"/> 时的 H.264 软件解码器；ffmpeg 无法启动时抛出。</summary>
    public static FfmpegVideoDecoder CreateHardware(
        string ffmpegPath,
        FfmpegHardwareDecoder hardware,
        int outputWidth,
        int outputHeight,
        Version? ffmpegVersion,
        IBgraFrameSink sink, VideoCodec codec = VideoCodec.Hevc)
    {
        int w = Math.Max(2, outputWidth);
        int h = Math.Max(2, outputHeight);
        return new FfmpegVideoDecoder(ffmpegPath, FfmpegArgs.BuildDecode(w, h, hardware, ffmpegVersion, codec), w, h, sink, codec)
        {
            IsSoftware = hardware.IsSoftware
        };
    }

    /// <summary>已输出的帧数。</summary>
    public long FramesPresented => Interlocked.Read(ref _framesPresented);

    /// <summary>H.264 软件解码（<see cref="FfmpegHardwareDecoder.Software"/>，不加硬件加速）。</summary>
    public bool IsSoftware { get; init; }

    public bool IsFaulted => !_disposed && (_faulted || _process.HasExited);

    public int OutputWidth => _width;

    public int OutputHeight => _height;

    /// <summary>ffmpeg 标准错误尾部（诊断用）。</summary>
    public string StandardErrorTail => _process.StandardErrorTail;

    public int Decode(byte[] annexB, long ptsHns)
    {
        if (_disposed) return 0;
        if (!_faulted && annexB.Length > 0)
        {
            try
            {
                if (_queue.Count >= MaxQueuedFrames)
                {
                    _faulted = true;
                }
                else
                {
                    _queue.Add(annexB);
                }
            }
            catch
            {
                // 并发 Dispose：队列已关闭
            }
        }
        return Interlocked.Exchange(ref _presentedSinceLastCall, 0);
    }

    private void WriteLoop()
    {
        var delimiter = AnnexB.AccessUnitDelimiterOf(_codec);
        try
        {
            var stdin = _process.StandardInput;
            foreach (var unit in _queue.GetConsumingEnumerable())
            {
                if (_disposed) break;
                var payload = AnnexB.StripLeadingAccessUnitDelimiter(_codec, unit);
                if (payload.IsEmpty) continue;
                stdin.Write(payload);
                stdin.Write(delimiter);
                stdin.Flush();
            }
        }
        catch
        {
            if (!_disposed) _faulted = true;
        }
    }

    private void ReadLoop()
    {
        int frameBytes = _width * _height * 4;
        var frame = new byte[frameBytes];
        try
        {
            var stdout = _process.StandardOutput;
            while (!_disposed)
            {
                stdout.ReadExactly(frame, 0, frameBytes);
                if (_disposed) break;
                try
                {
                    _sink.PresentBgra(frame, _width, _height, _width * 4);
                }
                catch
                {
                }
                Interlocked.Increment(ref _presentedSinceLastCall);
                Interlocked.Increment(ref _framesPresented);
            }
        }
        catch
        {
            if (!_disposed) _faulted = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
        _process.Dispose();
        _writerThread.Join(TimeSpan.FromSeconds(1));
        _readerThread.Join(TimeSpan.FromSeconds(1));
        _queue.Dispose();
    }
}
