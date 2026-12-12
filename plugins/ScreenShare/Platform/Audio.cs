using System.Buffers.Binary;
using Concentus.Enums;
using Concentus.Structs;

namespace ScreenShare.Platform;

/// <summary>
/// 共享端系统声音采集。输出 20 ms 一包的 Opus（48 kHz 立体声，参数见 <see cref="OpusAudioFormat"/>），
/// 由服务端封装为 UDP 39601 音频包。PCM 来源的平台可用 <see cref="OpusPcmEncoder"/> 编码。
/// <see cref="Start"/> 后在后台线程持续回调，直到 Dispose；采集失败时静默停止，不得抛异常。
/// </summary>
public interface ISystemAudioCapturer : IDisposable
{
    void Start();
}

/// <summary>观看端声音播放：解码 Opus 并输出到默认播放设备。不得抛异常；设备不可用时静默丢弃。</summary>
public interface IAudioPlayer : IDisposable
{
    bool Muted { get; set; }

    /// <summary>从首包到攒够起播数据的等待时间，直播缓存提前交付以补偿。</summary>
    TimeSpan StartupDelay => TimeSpan.Zero;

    /// <summary>在网络接收线程上调用，不得长时间阻塞。</summary>
    void PlayOpusPacket(byte[] opus);

    /// <summary>缺失一包音频（20 ms）时调用，用于 Opus 丢包隐藏（PLC）。不支持的播放器忽略。</summary>
    void PlayPacketLoss()
    {
    }
}

/// <summary>不支持播放的平台：丢弃所有声音。</summary>
public sealed class NullAudioPlayer : IAudioPlayer
{
    public bool Muted { get; set; }

    public void PlayOpusPacket(byte[] opus)
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>音频格式（三平台一致，与 Windows 1.x 的 WASAPI + Opus 参数相同）。</summary>
public static class OpusAudioFormat
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    /// <summary>每包 20 ms，每声道 960 个采样。</summary>
    public const int FrameSamplesPerChannel = 960;

    public const int Bitrate = 96000;

    /// <summary>一包 PCM（s16 交错立体声）的字节数。</summary>
    public const int FrameBytes = FrameSamplesPerChannel * Channels * sizeof(short);
}

/// <summary>
/// PCM（s16le 交错立体声 48 kHz）→ Opus 包：攒满 20 ms 编码一包并回调（Concentus 托管实现，RESTRICTED_LOWDELAY，96 kbps）。
/// 不是线程安全的：同一实例只在一个线程上写入。
/// </summary>
public sealed class OpusPcmEncoder
{
    // 直接使用托管实现（与 Windows 版一致）；OpusCodecFactory 会在有系统 libopus 时改用原生库，行为随系统而变
#pragma warning disable CS0618
    private readonly OpusEncoder _encoder = new(OpusAudioFormat.SampleRate, OpusAudioFormat.Channels, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
#pragma warning restore CS0618
    private readonly Action<byte[]> _onPacket;
    private readonly short[] _frame = new short[OpusAudioFormat.FrameSamplesPerChannel * OpusAudioFormat.Channels];
    private readonly byte[] _opusOut = new byte[1276];
    private int _frameCount;
    private byte _pendingByte;
    private bool _hasPendingByte;

    public OpusPcmEncoder(Action<byte[]> onPacket)
    {
        _onPacket = onPacket;
        _encoder.Bitrate = OpusAudioFormat.Bitrate;
    }

    /// <summary>写入交错采样（左右声道交替）。</summary>
    public void Write(ReadOnlySpan<short> interleaved)
    {
        while (!interleaved.IsEmpty)
        {
            int toCopy = Math.Min(_frame.Length - _frameCount, interleaved.Length);
            interleaved[..toCopy].CopyTo(_frame.AsSpan(_frameCount));
            _frameCount += toCopy;
            interleaved = interleaved[toCopy..];
            if (_frameCount == _frame.Length)
            {
                EncodeFrame();
            }
        }
    }

    /// <summary>写入 s16le 字节流，允许在任意字节处断开（奇数字节留到下一次）。</summary>
    public void WriteBytes(ReadOnlySpan<byte> s16le)
    {
        if (s16le.IsEmpty) return;
        if (_hasPendingByte)
        {
            short sample = (short)(_pendingByte | (s16le[0] << 8));
            _hasPendingByte = false;
            Write([sample]);
            s16le = s16le[1..];
        }

        Span<short> chunk = stackalloc short[512];
        while (s16le.Length >= 2)
        {
            int count = Math.Min(chunk.Length, s16le.Length / 2);
            for (int i = 0; i < count; i++)
            {
                chunk[i] = BinaryPrimitives.ReadInt16LittleEndian(s16le.Slice(i * 2, 2));
            }
            Write(chunk[..count]);
            s16le = s16le[(count * 2)..];
        }

        if (s16le.Length == 1)
        {
            _pendingByte = s16le[0];
            _hasPendingByte = true;
        }
    }

    private void EncodeFrame()
    {
        _frameCount = 0;
        int encoded = _encoder.Encode(_frame, OpusAudioFormat.FrameSamplesPerChannel, _opusOut, _opusOut.Length);
        if (encoded <= 0) return;
        var packet = new byte[encoded];
        Buffer.BlockCopy(_opusOut, 0, packet, 0, encoded);
        try { _onPacket(packet); } catch { }
    }
}

/// <summary>Opus 包 → PCM（s16 交错立体声 48 kHz），供 PCM 输出的播放器使用。不是线程安全的。</summary>
public sealed class OpusPcmDecoder
{
#pragma warning disable CS0618 // 托管实现，理由同 OpusPcmEncoder
    private readonly OpusDecoder _decoder = new(OpusAudioFormat.SampleRate, OpusAudioFormat.Channels);
#pragma warning restore CS0618
    private readonly short[] _pcm = new short[OpusAudioFormat.FrameSamplesPerChannel * OpusAudioFormat.Channels * 6];

    /// <summary>解码一包，返回交错采样（数组复用，下次调用前有效）；解码失败返回空。</summary>
    public ReadOnlySpan<short> Decode(byte[] opus)
    {
        try
        {
            int frames = _decoder.Decode(opus, _pcm, _pcm.Length / OpusAudioFormat.Channels, false);
            return frames > 0 ? _pcm.AsSpan(0, frames * OpusAudioFormat.Channels) : ReadOnlySpan<short>.Empty;
        }
        catch
        {
            return ReadOnlySpan<short>.Empty;
        }
    }

    /// <summary>丢包隐藏（PLC）：根据前序音频状态合成一帧 20 ms 过渡采样，避免丢包时出现爆音或电音。</summary>
    public ReadOnlySpan<short> DecodePacketLoss()
    {
        try
        {
            int frames = _decoder.Decode(ReadOnlySpan<byte>.Empty, _pcm, OpusAudioFormat.FrameSamplesPerChannel, false);
            return frames > 0 ? _pcm.AsSpan(0, frames * OpusAudioFormat.Channels) : ReadOnlySpan<short>.Empty;
        }
        catch
        {
            return ReadOnlySpan<short>.Empty;
        }
    }

    /// <summary>交错采样转 s16le 字节。</summary>
    public static byte[] ToBytes(ReadOnlySpan<short> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);
        }
        return bytes;
    }
}

/// <summary>
/// 播放端 PCM（s16 交错立体声 48 kHz）帧缓冲环：
/// 先攒够 <see cref="PrebufferFrames"/> 帧再开始输出（吸收网络与系统定时器的微抖动，避免声卡播空出电音）；
/// 积压超过 <see cref="MaxQueuedFrames"/> 时丢弃最旧帧回落到 <see cref="TargetFrames"/>（防止溢出与晶振漂移累积延迟）。
/// 内部复用固定帧槽，无 GC 分配；线程安全。
/// </summary>
public sealed class AudioPlayoutRing
{
    public const int FrameSamples = OpusAudioFormat.FrameSamplesPerChannel * OpusAudioFormat.Channels;

    /// <summary>起播/断流恢复时的预缓冲帧数（3 帧 = 60 ms）。</summary>
    public const int PrebufferFrames = 3;

    /// <summary>溢出回落后的目标缓冲帧数（4 帧 = 80 ms）。</summary>
    public const int TargetFrames = 4;

    /// <summary>最大缓冲帧数（12 帧 = 240 ms），超出时丢弃最旧帧。</summary>
    public const int MaxQueuedFrames = 12;

    /// <summary>连续这么多帧读空后才视为断流、重新预缓冲（避免偶尔晚到 1 ms 触发反复暂停）。</summary>
    public const int UnderrunGraceReads = 2;

    private readonly short[][] _slots;
    private readonly int[] _lengths;
    private readonly object _lock = new();
    private int _head;
    private int _tail;
    private int _count;
    private bool _primed;
    private int _emptyReads;

    public AudioPlayoutRing()
    {
        _slots = new short[MaxQueuedFrames][];
        _lengths = new int[MaxQueuedFrames];
        for (int i = 0; i < MaxQueuedFrames; i++) _slots[i] = new short[FrameSamples];
    }

    public int Count
    {
        get
        {
            lock (_lock) return _count;
        }
    }

    public bool IsPrimed
    {
        get
        {
            lock (_lock) return _primed;
        }
    }

    /// <summary>写入一帧交错采样（超过一帧长度时按帧切片写入）。</summary>
    public void Enqueue(ReadOnlySpan<short> pcm)
    {
        if (pcm.IsEmpty) return;
        lock (_lock)
        {
            while (!pcm.IsEmpty)
            {
                int len = Math.Min(pcm.Length, FrameSamples);
                if (_count >= MaxQueuedFrames)
                {
                    // 积压过深（突发或声卡时钟慢）：丢弃最旧帧回到目标水位，不累积延迟
                    int drop = _count - TargetFrames + 1;
                    _head = (_head + drop) % MaxQueuedFrames;
                    _count -= drop;
                }
                pcm[..len].CopyTo(_slots[_tail]);
                _lengths[_tail] = len;
                _tail = (_tail + 1) % MaxQueuedFrames;
                _count++;
                if (!_primed && _count >= PrebufferFrames) _primed = true;
                _emptyReads = 0;
                pcm = pcm[len..];
            }
        }
    }

    /// <summary>设备和软件队列合计超过 100 ms 时追到约 60 ms，保留最新音频。</summary>
    public void TrimBacklog(uint devicePadding)
    {
        const int samples = OpusAudioFormat.FrameSamplesPerChannel;
        lock (_lock)
        {
            if (devicePadding + _count * samples <= 5 * samples) return;
            int keep = Math.Max(1, PrebufferFrames - (int)(devicePadding / samples));
            if (_count <= keep) return;
            _head = (_head + _count - keep) % MaxQueuedFrames;
            _count = keep;
        }
    }

    /// <summary>取出一帧到 <paramref name="destination"/>；未达到预缓冲或队列空时返回 false。</summary>
    public bool TryDequeue(short[] destination, out int sampleCount, uint devicePadding = 0)
    {
        lock (_lock)
        {
            if (!_primed)
            {
                sampleCount = 0;
                return false;
            }
            if (_count == 0)
            {
                // 软件队列读空时，声卡中仍可能有几十毫秒的音频。
                if (devicePadding > 0) _emptyReads = 0;
                else if (++_emptyReads >= UnderrunGraceReads) _primed = false;
                sampleCount = 0;
                return false;
            }
            _emptyReads = 0;
            int len = Math.Min(_lengths[_head], destination.Length);
            Array.Copy(_slots[_head], 0, destination, 0, len);
            _head = (_head + 1) % MaxQueuedFrames;
            _count--;
            sampleCount = len;
            return true;
        }
    }

    /// <summary>清空缓冲并回到等待预缓冲状态（静音或重连时）。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _head = 0;
            _tail = 0;
            _count = 0;
            _primed = false;
            _emptyReads = 0;
        }
    }
}
