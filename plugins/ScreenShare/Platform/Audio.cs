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

    /// <summary>在网络接收线程上调用，不得长时间阻塞。</summary>
    void PlayOpusPacket(byte[] opus);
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
