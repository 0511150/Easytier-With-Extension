// ============================================================================================
// ffmpeg avfoundation 设备（屏幕采集与系统声音回环）：
//   - 设备列表：ffmpeg -f avfoundation -list_devices true -i ""，输出在标准错误（info 级别，所以不能加 -loglevel error）：
//       [AVFoundation indev @ 0x7f…] AVFoundation video devices:
//       [AVFoundation indev @ 0x7f…] [0] FaceTime HD Camera
//       [AVFoundation indev @ 0x7f…] [1] Capture screen 0
//       [AVFoundation indev @ 0x7f…] AVFoundation audio devices:
//       [AVFoundation indev @ 0x7f…] [0] BlackHole 2ch
//     视频设备序号 = 摄像头在前、屏幕在后，“Capture screen N” 的 N 是 CGGetActiveDisplayList 中的位置。
//     插拔摄像头会改变屏幕的设备序号，所以每次开始采集都重新列举；列举失败时改用设备名 “Capture screen N”（ffmpeg 同样接受）。
//   - 屏幕采集输入：-f avfoundation -capture_cursor 0 -pixel_format nv12 -framerate N -i "<序号>:none"（不采集声音）。
//     画面不含光标（“使用主控端鼠标”：光标位置与形状由 MacCursorSource 单独采样发送）。
//     nv12 由系统直接转换（VideoToolbox 编码也用 nv12），设备不支持时 ffmpeg 自动改用支持的格式。
//   - 系统声音：macOS 没有内置的回环采集，只有装了 BlackHole 等虚拟声卡（并把系统输出设为它）时才能采集：-f avfoundation -i ":<音频序号>"。
// 解析与参数构建为纯函数（Windows 上也能单元测试）。
// ============================================================================================

using System.Globalization;
using System.Text.RegularExpressions;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.MacOS;

/// <summary>avfoundation 设备（序号与名称）。</summary>
public sealed record AvFoundationDevice(int Index, string Name);

/// <summary>avfoundation 视频 / 音频设备列表。</summary>
public sealed record AvFoundationDeviceList(IReadOnlyList<AvFoundationDevice> Video, IReadOnlyList<AvFoundationDevice> Audio)
{
    public static AvFoundationDeviceList Empty { get; } = new([], []);

    public bool IsEmpty => Video.Count == 0 && Audio.Count == 0;

    /// <summary>屏幕数量（“Capture screen N” 设备）。</summary>
    public int ScreenCount => Video.Count(d => MacAvFoundation.TryParseScreenNumber(d.Name, out _));

    /// <summary>“Capture screen <paramref name="screenIndex"/>” 的视频设备序号；没有时返回 null。</summary>
    public int? FindScreenDeviceIndex(int screenIndex)
    {
        foreach (var device in Video)
        {
            if (MacAvFoundation.TryParseScreenNumber(device.Name, out int n) && n == screenIndex) return device.Index;
        }
        return null;
    }
}

/// <summary>avfoundation 设备列表解析与 ffmpeg 输入参数构建（纯函数）。</summary>
public static partial class MacAvFoundation
{
    public const string FormatName = "avfoundation";

    /// <summary>屏幕采集时 ffmpeg 输出的像素格式（avfoundation 的 -pixel_format）。</summary>
    public const string ScreenPixelFormat = "nv12";

    /// <summary>常见的系统声音回环虚拟声卡（名称包含其一即视为回环设备，按此顺序优先）。</summary>
    public static readonly IReadOnlyList<string> LoopbackDeviceKeywords =
        ["BlackHole", "Loopback Audio", "Soundflower", "VB-Cable", "Background Music", "eqMac"];

    /// <summary>列举设备的参数（输出在标准错误；ffmpeg 随后以“无法打开输入”退出，属正常现象）。</summary>
    public static IReadOnlyList<string> ListDevicesArgs { get; } =
        ["-hide_banner", "-nostdin", "-f", FormatName, "-list_devices", "true", "-i", ""];

    /// <summary>
    /// 解析 -list_devices 的输出。识别 “video devices:” / “audio devices:” 两个小节，设备行为 “[序号] 名称”（前面的日志前缀可有可无）。
    /// 视频小节的标题若因输出过长被截掉，第一个音频标题之前的设备行仍按视频设备处理。
    /// </summary>
    public static AvFoundationDeviceList ParseDeviceList(string? output)
    {
        var video = new List<AvFoundationDevice>();
        var audio = new List<AvFoundationDevice>();
        bool inAudio = false;
        foreach (var raw in (output ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Contains("audio devices", StringComparison.OrdinalIgnoreCase))
            {
                inAudio = true;
                continue;
            }
            if (line.Contains("video devices", StringComparison.OrdinalIgnoreCase))
            {
                inAudio = false;
                continue;
            }
            var match = DeviceLineRegex().Match(line);
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) continue;
            string name = match.Groups[2].Value.Trim();
            if (name.Length == 0) continue;
            var list = inAudio ? audio : video;
            if (list.Any(d => d.Index == index)) continue;
            list.Add(new AvFoundationDevice(index, name));
        }
        return new AvFoundationDeviceList(video, audio);
    }

    /// <summary>“Capture screen 2” → 2。</summary>
    public static bool TryParseScreenNumber(string name, out int screenNumber)
    {
        screenNumber = -1;
        var match = ScreenNameRegex().Match(name ?? string.Empty);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out screenNumber);
    }

    /// <summary>
    /// 屏幕的视频设备说明：列表里有 “Capture screen N” 时用它的序号（如 “2”），否则用设备名 “Capture screen N”。
    /// </summary>
    public static string ScreenDeviceSpec(AvFoundationDeviceList? devices, int screenIndex)
    {
        if (devices?.FindScreenDeviceIndex(screenIndex) is { } index)
        {
            return index.ToString(CultureInfo.InvariantCulture);
        }
        return "Capture screen " + Math.Max(0, screenIndex).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>屏幕采集输入参数：<c>-f avfoundation -capture_cursor 0 -pixel_format nv12 -framerate N -i "&lt;设备&gt;:none"</c>（画面不含光标）。</summary>
    public static List<string> BuildScreenCaptureInput(string videoDeviceSpec, int fps) =>
    [
        "-f", FormatName,
        "-capture_cursor", "0",
        "-pixel_format", ScreenPixelFormat,
        "-framerate", Math.Clamp(fps, 1, 240).ToString(CultureInfo.InvariantCulture),
        "-i", videoDeviceSpec + ":none"
    ];

    /// <summary>系统声音（回环设备）采集输入参数：<c>-f avfoundation -i ":&lt;音频序号&gt;"</c>（不采集视频）。</summary>
    public static List<string> BuildAudioCaptureInput(int audioDeviceIndex) =>
        ["-f", FormatName, "-i", ":" + Math.Max(0, audioDeviceIndex).ToString(CultureInfo.InvariantCulture)];

    /// <summary>音频设备中的系统声音回环设备（BlackHole 等，按 <see cref="LoopbackDeviceKeywords"/> 的顺序优先）；没有时返回 null。</summary>
    public static AvFoundationDevice? FindLoopbackAudioDevice(AvFoundationDeviceList? devices)
    {
        if (devices is null) return null;
        foreach (var keyword in LoopbackDeviceKeywords)
        {
            var device = devices.Audio.FirstOrDefault(d => d.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (device is not null) return device;
        }
        return null;
    }

    [GeneratedRegex(@"\[(\d+)\]\s+(.+)$")]
    private static partial Regex DeviceLineRegex();

    [GeneratedRegex(@"^Capture screen (\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ScreenNameRegex();
}

/// <summary>
/// 运行 ffmpeg 列举 avfoundation 设备并缓存结果（进程内共享，线程安全）。不抛异常：ffmpeg 无法运行或超时时返回 null。
/// </summary>
public static class MacAvFoundationDevices
{
    /// <summary>列举超时：正常约 0.2~0.5 秒（主要是 AVFoundation 枚举设备）。</summary>
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);

    private static readonly object Lock = new();
    private static string? _cachedPath;
    private static long _cachedAt;
    private static AvFoundationDeviceList? _cached;

    /// <summary>
    /// 取设备列表：同一 ffmpeg 在 <paramref name="maxAge"/> 内列举过就用缓存，否则重新列举（阻塞，带超时）。
    /// 列举结果为空（ffmpeg 不支持 avfoundation 或输出无法识别）时返回 null。
    /// </summary>
    public static AvFoundationDeviceList? Query(string ffmpegPath, TimeSpan maxAge, TimeSpan? timeout = null)
    {
        try
        {
            lock (Lock)
            {
                if (_cached is not null && _cachedPath == ffmpegPath && Environment.TickCount64 - _cachedAt <= (long)maxAge.TotalMilliseconds)
                {
                    return _cached;
                }
            }

            var result = FfmpegProcess.RunAsync(ffmpegPath, MacAvFoundation.ListDevicesArgs, timeout ?? QueryTimeout, maxOutputBytes: 64 * 1024)
                .GetAwaiter().GetResult();
            if (result.TimedOut) return null;
            var list = MacAvFoundation.ParseDeviceList(result.StandardError);
            if (list.IsEmpty) return null;

            lock (Lock)
            {
                _cachedPath = ffmpegPath;
                _cachedAt = Environment.TickCount64;
                _cached = list;
            }
            return list;
        }
        catch
        {
            return null;
        }
    }
}
