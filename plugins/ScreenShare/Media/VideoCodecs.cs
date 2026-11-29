namespace ScreenShare.Media;

/// <summary>
/// 视频格式。屏幕共享 2.0 只用 H.265（HEVC）：编码只用硬件编码器，观看只用硬件解码，没有 H.264 与格式协商。
/// 保留这个只含 <see cref="Hevc"/> 的枚举，便于平台实现（如 Media Foundation 封装）沿用按格式选择 GUID 的写法。
/// </summary>
public enum VideoCodec
{
    Hevc
}

/// <summary>线路上的格式名、UDP 包类型、界面文字与码流辅助判断（三平台共用，协议 v2）。</summary>
public static class VideoCodecs
{
    /// <summary>welcome / video_config 的 codec 字段，恒为 "hevc"。</summary>
    public const string HevcWire = "hevc";

    /// <summary>UDP 视频包类型（H.265）。观看端忽略其他视频包类型（如旧版的 0x01 H.264）。</summary>
    public const byte HevcPacketType = 0x03;

    /// <summary>UDP 音频包类型（Opus）。</summary>
    public const byte AudioPacketType = 0x02;

    /// <summary>格式显示名。</summary>
    public const string Name = "H.265";

    /// <summary>共享状态里显示的编码方式。</summary>
    public const string EncoderDescription = "H.265 硬件编码";

    /// <summary>观看状态里显示的解码方式。</summary>
    public const string DecoderDescription = "H.265 硬解";

    /// <summary>格式显示名（只有 H.265）。</summary>
    public static string DisplayName(VideoCodec codec) => Name;

    /// <summary>Annex B 码流里是否带参数集（H.265 VPS 或 SPS）。</summary>
    public static bool ContainsParameterSets(ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0 || annexB[i + 2] != 1) continue;
            int type = (annexB[i + 3] >> 1) & 0x3F;
            if (type is 32 or 33) return true;
            i += 2;
        }
        return false;
    }

    /// <summary>
    /// 一个访问单元（Annex B）的图像是否为 IRAP（H.265 NAL 16~21：BLA / IDR / CRA），即解码器可以从这一帧开始解码。
    /// 只看第一个图像 NAL（同一幅图像的各个片类型相同），前面的参数集 / SEI 跳过。
    /// </summary>
    public static bool ContainsKeyFrame(ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0 || annexB[i + 2] != 1) continue;
            int type = (annexB[i + 3] >> 1) & 0x3F;
            if (type <= 31) return type is >= 16 and <= 21;
            i += 2;
        }
        return false;
    }

    /// <summary>同 <see cref="ContainsParameterSets(ReadOnlySpan{byte})"/>（只有 H.265）。</summary>
    public static bool ContainsParameterSets(VideoCodec codec, ReadOnlySpan<byte> annexB) => ContainsParameterSets(annexB);

    public static bool StartsWithStartCode(ReadOnlySpan<byte> data) =>
        (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1) ||
        (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1);
}
