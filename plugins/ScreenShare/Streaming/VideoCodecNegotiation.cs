using ScreenShare.Media;

namespace ScreenShare.Streaming;

/// <summary>
/// 整场视频格式的选择（共享端只有一路编码，所有观众收同一路码流）：按 <see cref="VideoCodecs.Preference"/>（先 H.265 再 H.264）
/// 取共享端能硬件编码、且全部观众都能硬件解码的第一个。纯函数，便于测试。
/// </summary>
public static class VideoCodecNegotiation
{
    /// <summary>一位观众：名字（用于提示）与能硬件解码的格式。</summary>
    public sealed record Viewer(string Name, IReadOnlyList<VideoCodec> Decoders);

    /// <summary>选择整场格式；没有共同格式时返回 null。没有观众时为共享端能编码的首选格式。</summary>
    public static VideoCodec? Choose(IReadOnlyCollection<VideoCodec> encodable, IEnumerable<IReadOnlyCollection<VideoCodec>> viewerDecoders)
    {
        var viewers = viewerDecoders.ToList();
        foreach (var codec in VideoCodecs.Preference)
        {
            if (encodable.Contains(codec) && viewers.All(v => v.Contains(codec))) return codec;
        }
        return null;
    }

    /// <summary>
    /// 整场格式不是首选（H.265）时给用户看的原因；是首选时为 null（从 H.264 恢复时调用方另外提示）。
    /// </summary>
    public static string? Note(VideoCodec chosen, IReadOnlyCollection<VideoCodec> encodable, IEnumerable<Viewer> viewers, bool encoderFailed = false)
    {
        if (chosen == VideoCodecs.Preference[0]) return null;
        string preferred = VideoCodecs.DisplayName(VideoCodecs.Preference[0]);
        string name = VideoCodecs.DisplayName(chosen);
        if (encoderFailed) return $"共享端的 {preferred} 硬件编码器无法使用，已改用 {name}（同码率下画质略低）。";
        if (!encodable.Contains(VideoCodecs.Preference[0])) return $"共享端没有可用的 {preferred} 硬件编码器，使用 {name}（同码率下画质略低）。";
        var lacking = viewers.Where(v => !v.Decoders.Contains(VideoCodecs.Preference[0])).Select(v => v.Name).Distinct().ToList();
        if (lacking.Count == 0) return $"使用 {name}（同码率下画质略低）。";
        string who = lacking.Count <= 3 ? string.Join("、", lacking) : $"{string.Join("、", lacking.Take(3))} 等 {lacking.Count} 位观看者";
        return $"{who} 不支持 {preferred} 硬件解码，整场改用 {name}（同码率下画质略低）。";
    }

    /// <summary>从备用格式恢复到首选格式时的提示。</summary>
    public static string RestoredNote(VideoCodec chosen) => $"已恢复 {VideoCodecs.DisplayName(chosen)}。";

    /// <summary>新观众与共享端 / 在场观众没有共同格式时，回给新观众的 error。</summary>
    /// <param name="current">在场观众时整场当前的格式（新观众与他们无法共用一路码流）；没有其他观众时为 null。</param>
    public static string RejectMessage(IReadOnlyCollection<VideoCodec> encodable, IReadOnlyCollection<VideoCodec> newViewer, VideoCodec? current)
    {
        string Names(IEnumerable<VideoCodec> codecs) =>
            string.Join(" / ", VideoCodecs.Preference.Where(codecs.Contains).Select(VideoCodecs.DisplayName)) is { Length: > 0 } s ? s : "无";
        if (current is { } c && VideoCodecs.Preference.Any(x => encodable.Contains(x) && newViewer.Contains(x)))
        {
            string name = VideoCodecs.DisplayName(c);
            return $"对方正在用 {name} 给其他观看者共享（他们不支持别的格式），本机不支持 {name} 硬件解码，暂时无法同时观看。";
        }
        return $"双方没有共同支持的硬件视频格式：共享端能硬件编码 {Names(encodable)}，本机能硬件解码 {Names(newViewer)}。";
    }
}
