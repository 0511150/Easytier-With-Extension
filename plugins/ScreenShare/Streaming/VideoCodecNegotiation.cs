using ScreenShare.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Streaming;

/// <summary>
/// 整场视频格式的选择（共享端只有一路编码，所有观众收同一路码流）：按 <see cref="VideoCodecs.Preference"/>（先 H.265 再 H.264）
/// 取共享端能编码、且全部观众都能解码的第一个（硬件优先；H.264 可为软件编解码，线路上不区分，由各端自行先试硬件）。纯函数，便于测试。
/// </summary>
public static class VideoCodecNegotiation
{
    /// <summary>一位观众：名字（用于提示）与能解码的格式。</summary>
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
    /// <paramref name="softwareEncodable"/> 为共享端只能软件编码的格式（见 <see cref="Platform.ScreenShareCapabilities.SoftwareEncodeCodecs"/>）：
    /// 选中的格式在其中时注明“软件编码（CPU 占用较高）”。
    /// </summary>
    public static string? Note(
        VideoCodec chosen,
        IReadOnlyCollection<VideoCodec> encodable,
        IEnumerable<Viewer> viewers,
        bool encoderFailed = false,
        IReadOnlyCollection<VideoCodec>? softwareEncodable = null)
    {
        if (chosen == VideoCodecs.Preference[0]) return null;
        string preferred = VideoCodecs.DisplayName(VideoCodecs.Preference[0]);
        bool software = softwareEncodable?.Contains(chosen) == true;
        string how = software
            ? Tr($"{VideoCodecs.DisplayName(chosen)} 软件编码（CPU 占用较高）", $"{VideoCodecs.DisplayName(chosen)} software encoding (higher CPU usage)")
            : Tr($"{VideoCodecs.DisplayName(chosen)}（同码率下画质略低）", $"{VideoCodecs.DisplayName(chosen)} (slightly lower quality at the same bitrate)");
        if (encoderFailed) return Tr($"共享端的 {preferred} 硬件编码器无法使用，已改用 {how}。", $"The sharer's {preferred} hardware encoder can't be used. Switched to {how}.");
        if (!encodable.Contains(VideoCodecs.Preference[0]))
        {
            return software
                ? Tr($"共享端没有可用的 H.265 / H.264 硬件编码器，使用 {how}。", $"The sharer has no H.265 / H.264 hardware encoder. Using {how}.")
                : Tr($"共享端没有可用的 {preferred} 硬件编码器，使用 {how}。", $"The sharer has no {preferred} hardware encoder. Using {how}.");
        }
        var lacking = viewers.Where(v => !v.Decoders.Contains(VideoCodecs.Preference[0])).Select(v => v.Name).Distinct().ToList();
        if (lacking.Count == 0) return Tr($"使用 {how}。", $"Using {how}.");
        string who = lacking.Count <= 3
            ? string.Join(Tr("、", ", "), lacking)
            : Tr($"{string.Join("、", lacking.Take(3))} 等 {lacking.Count} 位观看者", $"{string.Join(", ", lacking.Take(3))} and others ({lacking.Count} viewers)");
        return Tr($"{who} 不支持 {preferred} 硬件解码，整场改用 {how}。",
            lacking.Count == 1 ? $"{who} doesn't support {preferred} hardware decoding, so everyone switched to {how}."
                : $"{who} don't support {preferred} hardware decoding, so everyone switched to {how}.");
    }

    /// <summary>从备用格式恢复到首选格式时的提示。</summary>
    public static string RestoredNote(VideoCodec chosen) => Tr($"已恢复 {VideoCodecs.DisplayName(chosen)}。", $"Back to {VideoCodecs.DisplayName(chosen)}.");

    /// <summary>新观众与共享端 / 在场观众没有共同格式时，回给新观众的 error。</summary>
    /// <param name="current">在场观众时整场当前的格式（新观众与他们无法共用一路码流）；没有其他观众时为 null。</param>
    public static string RejectMessage(IReadOnlyCollection<VideoCodec> encodable, IReadOnlyCollection<VideoCodec> newViewer, VideoCodec? current)
    {
        string Names(IEnumerable<VideoCodec> codecs) =>
            string.Join(" / ", VideoCodecs.Preference.Where(codecs.Contains).Select(VideoCodecs.DisplayName)) is { Length: > 0 } s ? s : Tr("无", "none");
        if (current is { } c && VideoCodecs.Preference.Any(x => encodable.Contains(x) && newViewer.Contains(x)))
        {
            string name = VideoCodecs.DisplayName(c);
            return Tr($"对方正在用 {name} 给其他观看者共享（他们不支持别的格式），本机不支持 {name} 解码，暂时无法同时观看。",
                $"The other device is sharing in {name} with other viewers (they don't support other formats), and this device can't decode {name}, so you can't watch at the same time right now.");
        }
        return Tr($"双方没有共同支持的视频格式：共享端能编码 {Names(encodable)}，本机能解码 {Names(newViewer)}。",
            $"No video format is supported by both devices: the sharer can encode {Names(encodable)}, this device can decode {Names(newViewer)}.");
    }
}
