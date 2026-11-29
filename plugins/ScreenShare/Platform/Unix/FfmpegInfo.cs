using System.Text;
using System.Text.RegularExpressions;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// 一个可用的 ffmpeg：路径、版本与编译进来的编码器 / 解码器 / 硬件加速 / 设备。
/// 平台实现据此挑选采集设备（x11grab、avfoundation、pulse…）与硬件编码器（*_vaapi、*_nvenc、*_videotoolbox…）。
/// </summary>
public sealed record FfmpegInfo(
    string Path,
    Version? Version,
    IReadOnlySet<string> Encoders,
    IReadOnlySet<string> Decoders,
    IReadOnlySet<string> HwAccels,
    IReadOnlySet<string> InputDevices,
    IReadOnlySet<string> OutputDevices)
{
    public bool HasEncoder(string name) => Encoders.Contains(name);

    public bool HasDecoder(string name) => Decoders.Contains(name);

    public bool HasHwAccel(string name) => HwAccels.Contains(name);

    public bool HasInputDevice(string name) => InputDevices.Contains(name);

    public bool HasOutputDevice(string name) => OutputDevices.Contains(name);

    /// <summary>不探测、只知道路径的实例（测试或探测失败时的保守假设：版本未知、没有硬件编码器、只有 hevc / h264 解码器）。</summary>
    public static FfmpegInfo Minimal(string path) => new(
        path,
        null,
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(["hevc", "h264"], StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>运行 ffmpeg 的 -version / -encoders / -decoders / -hwaccels / -devices 并解析输出。解析函数为纯函数。</summary>
public static partial class FfmpegProbe
{
    /// <summary>探测 <paramref name="path"/> 处的 ffmpeg；无法运行（不存在、不是 ffmpeg、超时）时返回 null。</summary>
    public static FfmpegInfo? Probe(string path, TimeSpan timeout)
    {
        try
        {
            var version = Run(path, ["-hide_banner", "-version"], timeout);
            if (version is null || !version.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            var encoders = Run(path, ["-hide_banner", "-encoders"], timeout) ?? string.Empty;
            var decoders = Run(path, ["-hide_banner", "-decoders"], timeout) ?? string.Empty;
            var hwaccels = Run(path, ["-hide_banner", "-hwaccels"], timeout) ?? string.Empty;
            var devices = Run(path, ["-hide_banner", "-devices"], timeout) ?? string.Empty;
            var (inputs, outputs) = ParseDevices(devices);
            return new FfmpegInfo(
                path,
                ParseVersion(version),
                ParseCodecList(encoders, 'V').Concat(ParseCodecList(encoders, 'A')).ToHashSet(StringComparer.Ordinal),
                ParseCodecList(decoders, 'V').Concat(ParseCodecList(decoders, 'A')).ToHashSet(StringComparer.Ordinal),
                ParseHwAccels(hwaccels),
                inputs,
                outputs);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从 “ffmpeg version 6.1.1-3ubuntu5 …” / “ffmpeg version n7.0 …” / “ffmpeg version 8.0.1-essentials_build …” 中取主次版本；
    /// git 快照（“ffmpeg version N-112345-g…”）等无法识别时返回 null（调用方按新版本处理）。
    /// </summary>
    public static Version? ParseVersion(string versionOutput)
    {
        var match = VersionRegex().Match(versionOutput ?? string.Empty);
        if (!match.Success)
        {
            return null;
        }
        int major = int.Parse(match.Groups[1].Value);
        int minor = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
        int patch = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
        return new Version(major, minor, patch);
    }

    /// <summary>
    /// 解析 -encoders / -decoders 列表，返回指定类型（'V' 视频、'A' 音频、'S' 字幕）的名称。
    /// 行格式：“ V....D libx264              libx264 H.264 / AVC …”，表头 “ V..... = Video” 与分隔线 “ ------” 之前的内容忽略。
    /// </summary>
    public static IReadOnlySet<string> ParseCodecList(string output, char kind)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        bool inList = false;
        foreach (var raw in SplitLines(output))
        {
            var line = raw.Trim();
            if (!inList)
            {
                if (line.StartsWith("---", StringComparison.Ordinal)) inList = true;
                continue;
            }
            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0].Length != 6) continue;
            if (parts[0][0] == kind)
            {
                result.Add(parts[1]);
            }
        }
        return result;
    }

    /// <summary>解析 -hwaccels：“Hardware acceleration methods:” 之后每行一个名称。</summary>
    public static IReadOnlySet<string> ParseHwAccels(string output)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        bool inList = false;
        foreach (var raw in SplitLines(output))
        {
            var line = raw.Trim();
            if (!inList)
            {
                if (line.StartsWith("Hardware acceleration methods", StringComparison.OrdinalIgnoreCase)) inList = true;
                continue;
            }
            if (line.Length > 0 && !line.Contains(' ')) result.Add(line);
        }
        return result;
    }

    /// <summary>
    /// 解析 -devices：分隔线 “ ---” 之后，“ D  x11grab  …” 为输入设备，“  E alsa …” 为输出设备，“ DE …” 两者皆是；
    /// 名称可能写成 “sdl,sdl2” 这样的别名列表。
    /// </summary>
    public static (IReadOnlySet<string> Inputs, IReadOnlySet<string> Outputs) ParseDevices(string output)
    {
        var inputs = new HashSet<string>(StringComparer.Ordinal);
        var outputs = new HashSet<string>(StringComparer.Ordinal);
        bool inList = false;
        foreach (var raw in SplitLines(output))
        {
            if (!inList)
            {
                if (raw.Trim().StartsWith("---", StringComparison.Ordinal)) inList = true;
                continue;
            }
            // 固定列：第 1、2 个字符是 D / E 标志（可能为空格或 '.'），之后是名称
            var line = raw.TrimEnd();
            if (line.Length < 4 || line[0] != ' ') continue;
            bool demux = line[1] == 'D';
            bool mux = line[2] == 'E';
            var rest = line[3..].TrimStart();
            var name = rest.Split(' ', 2)[0];
            if (name.Length == 0) continue;
            foreach (var alias in name.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (demux) inputs.Add(alias);
                if (mux) outputs.Add(alias);
            }
        }
        return (inputs, outputs);
    }

    private static IEnumerable<string> SplitLines(string text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');

    private static string? Run(string path, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var result = FfmpegProcess.RunAsync(path, args, timeout).GetAwaiter().GetResult();
        if (result.TimedOut) return null;
        // -encoders 等列表输出到 stdout；部分旧版本把 -version 写到 stderr
        var text = Encoding.UTF8.GetString(result.StandardOutput);
        return string.IsNullOrWhiteSpace(text) ? result.StandardError : text;
    }

    [GeneratedRegex(@"ffmpeg\s+version\s+n?(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();
}
