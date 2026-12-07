using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Media;

/// <summary>
/// 视频格式。首选 H.265（HEVC）；共享端没有 H.265 硬件编码器、或有观众不能硬解 H.265 时，整场改用 H.264 作为备用。
/// 硬件编解码优先；只有 H.264 有软件回退（没有可用的 H.264 硬件编码器 / 解码时改用 CPU，见 <see cref="VideoCodecs.SoftwareCodec"/>）。
/// 顺序即优先级（见 <see cref="VideoCodecs.Preference"/>）。
/// </summary>
public enum VideoCodec
{
    Hevc,
    H264
}

/// <summary>线路上的格式名、UDP 包类型、界面文字与码流辅助判断（三平台共用，协议 v2）。</summary>
public static class VideoCodecs
{
    /// <summary>welcome / video_config 的 codec 字段：H.265。</summary>
    public const string HevcWire = "hevc";

    /// <summary>welcome / video_config 的 codec 字段：H.264。</summary>
    public const string H264Wire = "h264";

    /// <summary>UDP 视频包类型（H.265）。</summary>
    public const byte HevcPacketType = 0x03;

    /// <summary>
    /// UDP 视频包类型（H.264，2.0.1 起）。不复用 1.x 的 0x01：2.0.0 观看端只认 0x03，收到 0x04 直接丢弃；
    /// 共享端只在全部观众都声明能解 H.264 时才发送这种包。
    /// </summary>
    public const byte H264PacketType = 0x04;

    /// <summary>UDP 音频包类型（Opus）。</summary>
    public const byte AudioPacketType = 0x02;

    /// <summary>UDP 音频冗余包类型（2.0.25 起，只发给 hello 声明 audio_red 的观众）：15 字节头同 0x02，之后 u16 上一包长度、上一包 Opus、本包 Opus。</summary>
    public const byte AudioRedPacketType = 0x06;

    /// <summary>优先顺序：先 H.265，再 H.264。</summary>
    public static IReadOnlyList<VideoCodec> Preference { get; } = [VideoCodec.Hevc, VideoCodec.H264];

    /// <summary>格式显示名（H.265）。</summary>
    public const string Name = "H.265";

    /// <summary>共享状态里显示的编码方式（H.265）。</summary>
    public static string EncoderDescription => Tr("H.265 硬件编码", "H.265 hardware encoding");

    /// <summary>观看状态里显示的解码方式（H.265）。</summary>
    public static string DecoderDescription => Tr("H.265 硬解", "H.265 hardware decoding");

    public static string DisplayName(VideoCodec codec) => codec == VideoCodec.H264 ? "H.264" : "H.265";

    /// <summary>有软件回退的格式（只有 H.264；H.265 只用硬件）。</summary>
    public const VideoCodec SoftwareCodec = VideoCodec.H264;

    /// <summary>软件编码的帧率上限（CPU 编码 60fps 代价太高）。</summary>
    public const int SoftwareMaxFps = 30;

    /// <summary>软件编码的尺寸上限（超过时等比缩小）。</summary>
    public const int SoftwareMaxWidth = 1920;

    public const int SoftwareMaxHeight = 1080;

    public static string EncoderDescriptionOf(VideoCodec codec) => Tr($"{DisplayName(codec)} 硬件编码", $"{DisplayName(codec)} hardware encoding");

    /// <summary>如“H.264 硬件编码”或“H.264 软件编码（CPU 占用较高）”。</summary>
    public static string EncoderDescriptionOf(VideoCodec codec, bool software) =>
        software ? Tr($"{DisplayName(codec)} 软件编码（CPU 占用较高）", $"{DisplayName(codec)} software encoding (higher CPU usage)") : EncoderDescriptionOf(codec);

    public static string DecoderDescriptionOf(VideoCodec codec) => Tr($"{DisplayName(codec)} 硬解", $"{DisplayName(codec)} hardware decoding");

    /// <summary>如“H.264 硬解”或“H.264 软件解码”。</summary>
    public static string DecoderDescriptionOf(VideoCodec codec, bool software) =>
        software ? Tr($"{DisplayName(codec)} 软件解码", $"{DisplayName(codec)} software decoding") : DecoderDescriptionOf(codec);

    /// <summary>软件编码的实际帧率：不超过 <see cref="SoftwareMaxFps"/>。</summary>
    public static int SoftwareFps(int fps) => Math.Clamp(fps, 1, SoftwareMaxFps);

    /// <summary>软件编码的实际尺寸：超过 1920×1080 时等比缩到以内（宽高取偶数，至少 64）。</summary>
    public static (int Width, int Height) SoftwareSize(int width, int height)
    {
        width = Math.Max(2, width);
        height = Math.Max(2, height);
        if (width <= SoftwareMaxWidth && height <= SoftwareMaxHeight) return (width & ~1, height & ~1);
        double scale = Math.Min((double)SoftwareMaxWidth / width, (double)SoftwareMaxHeight / height);
        return (Math.Max(64, (int)Math.Round(width * scale) & ~1), Math.Max(64, (int)Math.Round(height * scale) & ~1));
    }

    public static string WireName(VideoCodec codec) => codec == VideoCodec.H264 ? H264Wire : HevcWire;

    public static byte PacketType(VideoCodec codec) => codec == VideoCodec.H264 ? H264PacketType : HevcPacketType;

    /// <summary>线路格式名转枚举；null / 空按 H.265（2.0.0 的 welcome 恒为 "hevc"）；不认识的格式返回 false。</summary>
    public static bool TryParseWire(string? wire, out VideoCodec codec)
    {
        codec = VideoCodec.Hevc;
        if (string.IsNullOrWhiteSpace(wire) || string.Equals(wire, HevcWire, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(wire, H264Wire, StringComparison.OrdinalIgnoreCase))
        {
            codec = VideoCodec.H264;
            return true;
        }
        return false;
    }

    /// <summary>UDP 视频包类型转格式；不是视频包时返回 false。</summary>
    public static bool TryFromPacketType(byte type, out VideoCodec codec)
    {
        codec = type == H264PacketType ? VideoCodec.H264 : VideoCodec.Hevc;
        return type is HevcPacketType or H264PacketType;
    }

    /// <summary>
    /// hello 的 decoders 字段转格式列表（按 <see cref="Preference"/> 排序、去重、忽略不认识的）。
    /// 字段缺失（2.0.0 观看端）时为只有 H.265。
    /// </summary>
    public static IReadOnlyList<VideoCodec> ParseWireList(IEnumerable<string>? wires)
    {
        if (wires is null) return [VideoCodec.Hevc];
        var set = new HashSet<VideoCodec>();
        foreach (var w in wires)
        {
            if (!string.IsNullOrWhiteSpace(w) && TryParseWire(w, out var c)) set.Add(c);
        }
        return [.. Preference.Where(set.Contains)];
    }

    public static List<string> ToWireList(IEnumerable<VideoCodec> codecs) => [.. Preference.Where(codecs.Contains).Select(WireName)];

    /// <summary>Annex B 码流里是否带参数集（H.265 VPS 或 SPS）。</summary>
    public static bool ContainsParameterSets(ReadOnlySpan<byte> annexB) => ContainsParameterSets(VideoCodec.Hevc, annexB);

    /// <summary>一个访问单元的图像是否为 H.265 IRAP（见 <see cref="ContainsKeyFrame(VideoCodec, ReadOnlySpan{byte})"/>）。</summary>
    public static bool ContainsKeyFrame(ReadOnlySpan<byte> annexB) => ContainsKeyFrame(VideoCodec.Hevc, annexB);

    /// <summary>NAL 类型：H.265 为头两字节中的 6 位，H.264 为头一字节的低 5 位。</summary>
    public static int NalType(VideoCodec codec, byte firstHeaderByte) =>
        codec == VideoCodec.H264 ? firstHeaderByte & 0x1F : (firstHeaderByte >> 1) & 0x3F;

    /// <summary>Annex B 码流里是否带参数集（H.265 VPS / SPS；H.264 SPS）。</summary>
    public static bool ContainsParameterSets(VideoCodec codec, ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0 || annexB[i + 2] != 1) continue;
            int type = NalType(codec, annexB[i + 3]);
            if (codec == VideoCodec.H264 ? type == 7 : type is 32 or 33) return true;
            i += 2;
        }
        return false;
    }

    /// <summary>
    /// 一个访问单元（Annex B）的图像是否可以作为解码起点：H.265 为 IRAP（NAL 16~21：BLA / IDR / CRA），H.264 为 IDR（NAL 5）。
    /// 只看第一个图像 NAL（同一幅图像的各个片类型相同），前面的参数集 / SEI / AUD 跳过。
    /// </summary>
    public static bool ContainsKeyFrame(VideoCodec codec, ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0 || annexB[i + 2] != 1) continue;
            int type = NalType(codec, annexB[i + 3]);
            if (codec == VideoCodec.H264)
            {
                if (type is >= 1 and <= 5) return type == 5;
            }
            else if (type <= 31)
            {
                return type is >= 16 and <= 21;
            }
            i += 2;
        }
        return false;
    }

    public static bool StartsWithStartCode(ReadOnlySpan<byte> data) =>
        (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1) ||
        (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1);
}
