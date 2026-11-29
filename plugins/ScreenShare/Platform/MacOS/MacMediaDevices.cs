// ============================================================================================
// macOS 声音设备与 H.265 / H.264 硬件编解码（H.265 优先，H.264 备用）：
//   - 系统声音采集：macOS 没有系统回环。只有装了 BlackHole 等虚拟声卡（并把系统输出设为它或包含它的多输出设备）时，
//     用 avfoundation 从该设备采集：-f avfoundation -i ":<音频序号>"；否则不支持（能力描述里说明）。
//     注意：从音频输入设备采集需要主程序 Info.plist 带 NSMicrophoneUsageDescription，首次采集时系统会询问“麦克风”权限。
//   - 声音播放：ffmpeg -f audiotoolbox（ffmpeg 4.4+，输出到系统默认输出设备；不用 -audio_device_index，
//     它是全部音频设备（含输入设备）的序号，0 不一定是默认输出）。ffmpeg 没有 audiotoolbox 或启动后很快退出时，
//     改用 ffplay -nodisp 从标准输入播放（见 MacAudioPlayback）。
//   - H.265 硬件编解码（只用硬件，没有软件编码 / 解码）：插件启动时在后台用 ffmpeg 子进程实测一次（按 ffmpeg 路径缓存；
//     进入页面检测能力时重新实测失败的一项，至少间隔 10 秒），解码与编码两项并行：
//       解码：先看静态条件——ffmpeg 有 videotoolbox 硬件加速与 hevc 解码器、VTIsHardwareDecodeSupported('hvc1') 为真
//             （无法查询时只认 Apple 芯片）；满足时用内置的 320×240 H.265 单帧样本以
//             -hwaccel videotoolbox -hwaccel_output_format videotoolbox_vld 解码再 hwdownload：VideoToolbox 初始化失败时
//             ffmpeg 退回软件解码，软件帧过不了 hwdownload，因此输出完整一帧即确认 VideoToolbox 可用。观看时用同样的强制硬件帧参数。
//             局限：ffmpeg 对 H.265 的 VideoToolbox 会话只“启用”（EnableHardwareAcceleratedVideoDecoder）而非“要求”硬件解码，
//             硬件只覆盖部分分辨率 / 档次时（如较早的 Intel Mac），VideoToolbox 可能在内部改用软件解码，帧仍是 videotoolbox_vld，
//             hwdownload 拦不住，样本解码成功也不能证明观看时的码流走的是硬件。要严格只用硬件，需要自己创建设置了
//             RequireHardwareAcceleratedVideoDecoder 的 VTDecompressionSession（不再经 ffmpeg 解码），目前没有这样做。
//       编码：hevc_videotoolbox（-realtime 1 -allow_sw 0）用与正式共享完全相同的命令行编 0.5 秒黑场，失败即不能共享。
//       H.264 同样处理：h264_videotoolbox 编码（-allow_sw 0）、VTIsHardwareDecodeSupported(avc1) + 强制硬件帧试解码，
//       样本是 H264ProbeSample 生成的 I_PCM 单帧。
//     探测在子进程中进行，失败只会让对应功能不可用。
// 参数构建为纯函数；设备列表与实测结果缓存，所有方法不抛异常。
// ============================================================================================

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ScreenShare.Media;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.MacOS;

/// <summary>一种 PCM 播放命令（s16le 48 kHz 立体声从标准输入写入）。</summary>
/// <param name="Name">诊断用名称（“ffmpeg audiotoolbox” / “ffplay”）。</param>
public sealed record PcmPlaybackCommand(string Name, string FileName, IReadOnlyList<string> Arguments);

/// <summary>
/// 一次后台硬件实测（<see cref="MacMediaDevices.StartHardwareProbe"/>）：H.265 / H.264 硬件解码与硬件编码两项并行进行，各自完成后即可取用。
/// 两个任务都不会以异常结束（失败时分别为 <see cref="FfmpegDecoderOptions.None"/> 与空列表）。
/// </summary>
public sealed class MacHardwareProbe
{
    public MacHardwareProbe(Task<FfmpegDecoderOptions> decoder, Task<IReadOnlyList<FfmpegEncoderProfile>> encoders)
    {
        Decoder = decoder;
        Encoders = encoders;
    }

    /// <summary>可用的硬件解码方式（H.265 与 H.264 各一项，强制硬件帧）；都不能硬解时为 <see cref="FfmpegDecoderOptions.None"/>。</summary>
    public Task<FfmpegDecoderOptions> Decoder { get; }

    /// <summary>确认可用的硬件编码器（hevc_videotoolbox、h264_videotoolbox；先 H.265 后 H.264），不可用时为空。</summary>
    public Task<IReadOnlyList<FfmpegEncoderProfile>> Encoders { get; }

    /// <summary>H.265 解码实测状态。</summary>
    public MacProbeState DecoderState => DecoderStateOf(VideoCodec.Hevc);

    /// <summary>H.265 编码实测状态。</summary>
    public MacProbeState EncoderState => EncoderStateOf(VideoCodec.Hevc);

    /// <summary>指定格式的解码实测状态。</summary>
    public MacProbeState DecoderStateOf(VideoCodec codec) => StateOf(Decoder, d => d.Supports(codec));

    /// <summary>指定格式的编码实测状态（<see cref="Encoders"/> 里有该格式的编码器即为成功）。</summary>
    public MacProbeState EncoderStateOf(VideoCodec codec) => StateOf(Encoders, e => e.Any(p => p.Codec == codec));

    /// <summary>任一格式能硬解即为成功（用于决定是否重新实测）。</summary>
    public MacProbeState DecoderAnyState => StateOf(Decoder, d => d.Hevc is not null || d.H264 is not null);

    /// <summary>任一格式有可用硬件编码器即为成功。</summary>
    public MacProbeState EncoderAnyState => StateOf(Encoders, e => e.Count > 0);

    /// <summary>等待两项实测都完成，最多 <paramref name="timeout"/>；都完成时返回 true。</summary>
    public bool Wait(TimeSpan timeout)
    {
        try
        {
            return Task.WaitAll([Decoder, Encoders], timeout <= TimeSpan.Zero ? TimeSpan.Zero : timeout);
        }
        catch
        {
            return Decoder.IsCompleted && Encoders.IsCompleted;
        }
    }

    /// <summary>任务状态 → 实测状态（纯函数）：未完成为 Pending；完成且结果可用为 Succeeded；否则（含异常、取消）为 Failed。</summary>
    public static MacProbeState StateOf<T>(Task<T> task, Func<T, bool> succeeded)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(succeeded);
        if (!task.IsCompleted) return MacProbeState.Pending;
        if (!task.IsCompletedSuccessfully) return MacProbeState.Failed;
        try
        {
            return succeeded(task.Result) ? MacProbeState.Succeeded : MacProbeState.Failed;
        }
        catch
        {
            return MacProbeState.Failed;
        }
    }
}

/// <summary>macOS 声音采集 / 播放的 ffmpeg 设备参数与 H.265 硬件编解码。</summary>
public static class MacMediaDevices
{
    /// <summary>CMVideoCodecType 'hvc1'（kCMVideoCodecType_HEVC）。</summary>
    public const uint CodecTypeHevc = 0x68766331;

    /// <summary>CMVideoCodecType avc1（kCMVideoCodecType_H264）。</summary>
    public const uint CodecTypeH264 = 0x61766331;

    /// <summary>探测样本尺寸。</summary>
    public const int ProbeSampleWidth = 320;
    public const int ProbeSampleHeight = 240;

    /// <summary>观看前等待 H.265 硬解实测结果的上限（实测通常一秒内完成）。</summary>
    public static readonly TimeSpan DecoderProbeWait = TimeSpan.FromSeconds(10);

    /// <summary>开始共享时等待编码实测结果的上限；还没测完时先按未经确认的候选尝试。</summary>
    public static readonly TimeSpan EncoderProbeWait = TimeSpan.FromMilliseconds(200);

    /// <summary>能力检测时重新实测失败项的最短间隔。</summary>
    public static readonly TimeSpan ProbeRetryInterval = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan DecodeProbeTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan EncodeProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>采集时允许使用的设备列表缓存时长（能力探测时会刷新）。</summary>
    private static readonly TimeSpan AudioDeviceCacheDuration = TimeSpan.FromSeconds(30);

    // 320×240 黑色单帧（Annex B，去掉了编码器 SEI）：H.265 Main（libx265），与 Linux 探测用的样本相同
    private const string HevcSampleBase64 =
        "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAPJWYCQAAAAFCAQEBYAAAAwCQAAADAAADADygCggPFllZpJMrwFoCAAADAAIAAAMAAhAAAAABRAHBcrRiQAAAASgBrxMhZpPA5mjj//0Xz8f2QC1YmO2u+AJAFzCl73K4BcAfImERkwKEKkAACqiHAAADAAADAARM";

    /// <summary>VideoToolbox 的 H.265 硬件解码方式（强制硬件帧）。</summary>
    public static FfmpegHardwareDecoder VideoToolboxHevcDecoder { get; } = new("videotoolbox", ["-hwaccel", "videotoolbox"], "videotoolbox_vld");

    /// <summary>VideoToolbox 的 H.264 硬件解码方式（强制硬件帧，参数与 H.265 相同）。</summary>
    public static FfmpegHardwareDecoder VideoToolboxH264Decoder { get; } = new("videotoolbox", ["-hwaccel", "videotoolbox"], "videotoolbox_vld");

    private static readonly Lazy<bool?> HevcHardwareDecodeQuery = new(() => QueryHardwareDecode(CodecTypeHevc), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<bool?> H264HardwareDecodeQuery = new(() => QueryHardwareDecode(CodecTypeH264), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly object ProbeLock = new();
    private static string? _probeKey;
    private static MacHardwareProbe? _probe;
    private static long _probeStartedTimestamp;

    // ---------------- 系统声音采集 ----------------

    /// <summary>回环设备（BlackHole 等）的 avfoundation 采集参数；没有回环设备或非 macOS 时返回 null。</summary>
    public static IReadOnlyList<string>? GetAudioCaptureInputArgs(FfmpegInfo ffmpeg)
    {
        var device = FindLoopbackAudioDevice(ffmpeg, AudioDeviceCacheDuration);
        return device is null ? null : MacAvFoundation.BuildAudioCaptureInput(device.Index);
    }

    /// <summary>查找系统声音回环设备（会运行 ffmpeg 列举设备，<paramref name="maxAge"/> 内用缓存）。</summary>
    public static AvFoundationDevice? FindLoopbackAudioDevice(FfmpegInfo ffmpeg, TimeSpan maxAge)
    {
        if (!OperatingSystem.IsMacOS() || ffmpeg is null || !ffmpeg.HasInputDevice(MacAvFoundation.FormatName)) return null;
        return MacAvFoundation.FindLoopbackAudioDevice(MacAvFoundationDevices.Query(ffmpeg.Path, maxAge));
    }

    // ---------------- 声音播放 ----------------

    /// <summary>ffmpeg audiotoolbox 输出参数（系统默认输出设备）；ffmpeg 没有 audiotoolbox 时返回 null。</summary>
    public static IReadOnlyList<string>? GetAudioPlaybackOutputArgs(FfmpegInfo ffmpeg) =>
        ffmpeg is not null && ffmpeg.HasOutputDevice("audiotoolbox") ? BuildAudioToolboxOutput() : null;

    /// <summary><c>-f audiotoolbox -</c>：输出名不是数字时使用默认输出设备。</summary>
    public static IReadOnlyList<string> BuildAudioToolboxOutput() => ["-f", "audiotoolbox", "-"];

    /// <summary>
    /// ffplay 从标准输入播放 s16le 48 kHz 立体声（不开窗口，输入结束即退出）。
    /// 原始 PCM 的采样率 / 声道是解复用器选项：ffmpeg 5.1 起为 -ch_layout，更早为 -channels（版本未知时按新版本处理）。
    /// </summary>
    public static List<string> BuildFfplayPcmArgs(Version? ffmpegVersion)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-nodisp", "-autoexit",
            "-probesize", "32", "-analyzeduration", "0",
            "-f", "s16le",
            "-sample_rate", OpusAudioFormat.SampleRate.ToString(CultureInfo.InvariantCulture)
        };
        if (ffmpegVersion is not null && ffmpegVersion < new Version(5, 1))
        {
            args.AddRange(["-channels", OpusAudioFormat.Channels.ToString(CultureInfo.InvariantCulture)]);
        }
        else
        {
            args.AddRange(["-ch_layout", "stereo"]);
        }
        args.Add("pipe:0");
        return args;
    }

    /// <summary>
    /// 播放命令的候选（按顺序尝试）：ffmpeg audiotoolbox（有时）→ ffplay（找得到时）。
    /// <paramref name="ffplayPath"/> 为 null 表示没有 ffplay。
    /// </summary>
    public static List<PcmPlaybackCommand> BuildPlaybackCommands(FfmpegInfo ffmpeg, string? ffplayPath)
    {
        var commands = new List<PcmPlaybackCommand>();
        if (GetAudioPlaybackOutputArgs(ffmpeg) is { } output)
        {
            commands.Add(new PcmPlaybackCommand("ffmpeg audiotoolbox", ffmpeg.Path, FfmpegArgs.BuildPcmPlayback(output)));
        }
        if (!string.IsNullOrWhiteSpace(ffplayPath))
        {
            commands.Add(new PcmPlaybackCommand("ffplay", ffplayPath, BuildFfplayPcmArgs(ffmpeg.Version)));
        }
        return commands;
    }

    /// <summary>查找 ffplay：先找 ffmpeg 所在目录，再按 PATH 与 Homebrew 目录查找。找不到返回 null。</summary>
    public static string? FindFfplay(string ffmpegPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(ffmpegPath);
            if (!string.IsNullOrEmpty(directory))
            {
                var sibling = Path.Combine(directory, OperatingSystem.IsWindows() ? "ffplay.exe" : "ffplay");
                if (FfmpegLocator.IsExecutableFile(sibling)) return sibling;
            }
            return FfmpegLocator.Find("ffplay");
        }
        catch
        {
            return null;
        }
    }

    // ---------------- H.265 硬件解码 ----------------

    /// <summary>VTIsHardwareDecodeSupported('hvc1') 的结果（缓存）；非 macOS 或无法查询时为 null。</summary>
    public static bool? HevcHardwareDecodeSupported => OperatingSystem.IsMacOS() ? HevcHardwareDecodeQuery.Value : null;

    /// <summary>VTIsHardwareDecodeSupported(avc1) 的结果（缓存）；非 macOS 或无法查询时为 null。</summary>
    public static bool? H264HardwareDecodeSupported => OperatingSystem.IsMacOS() ? H264HardwareDecodeQuery.Value : null;

    private static bool IsArm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>
    /// 观看用的 H.265 硬件解码方式（强制硬件帧）：等待后台实测最多 <see cref="DecoderProbeWait"/>；
    /// 非 macOS、静态条件不满足、实测失败或超时都返回 <see cref="FfmpegDecoderOptions.None"/>（观看端据此判定不能观看，不会软解）。
    /// </summary>
    public static FfmpegDecoderOptions GetDecoderOptions(FfmpegInfo ffmpeg)
    {
        if (!OperatingSystem.IsMacOS() || ffmpeg is null) return FfmpegDecoderOptions.None;
        try
        {
            var task = StartHardwareProbe(ffmpeg).Decoder;
            return task.Wait(DecoderProbeWait) ? task.Result : FfmpegDecoderOptions.None;
        }
        catch
        {
            return FfmpegDecoderOptions.None;
        }
    }

    /// <summary>
    /// 静态条件（纯函数）：ffmpeg 有 videotoolbox 与 hevc 解码器，且系统确认能硬解（无法查询时只认 Apple 芯片）时给出
    /// <see cref="VideoToolboxHevcDecoder"/>，否则 <see cref="FfmpegDecoderOptions.None"/>。最终是否可用还要看强制硬件帧的试解码。
    /// </summary>
    public static FfmpegDecoderOptions BuildDecoderOptions(bool hasVideoToolboxHwAccel, bool hasHevcDecoder, bool? hevcHardware, bool isArm64) =>
        BuildDecoderOptions(hasVideoToolboxHwAccel, hasHevcDecoder, hevcHardware, hasH264Decoder: false, h264Hardware: null, isArm64);

    /// <summary>静态条件（纯函数）：H.265 与 H.264 各自判断（ffmpeg 有该格式解码器、系统确认能硬解，无法查询时只认 Apple 芯片）。</summary>
    public static FfmpegDecoderOptions BuildDecoderOptions(
        bool hasVideoToolboxHwAccel, bool hasHevcDecoder, bool? hevcHardware, bool hasH264Decoder, bool? h264Hardware, bool isArm64)
    {
        bool hevcOk = hasVideoToolboxHwAccel && hasHevcDecoder && (hevcHardware ?? isArm64);
        bool h264Ok = hasVideoToolboxHwAccel && hasH264Decoder && (h264Hardware ?? isArm64);
        return hevcOk || h264Ok
            ? new FfmpegDecoderOptions(hevcOk ? VideoToolboxHevcDecoder : null, h264Ok ? VideoToolboxH264Decoder : null)
            : FfmpegDecoderOptions.None;
    }

    /// <summary>
    /// 硬解探测命令（纯函数）：强制输出硬件帧（<c>-hwaccel_output_format</c>）再 hwdownload 成 nv12，
    /// ffmpeg 自己的软件解码帧过不了 hwdownload，因此输出完整一帧即表示 VideoToolbox 解码可用
    /// （VideoToolbox 内部的软件回退除外，见文件头）。
    /// </summary>
    public static List<string> BuildDecodeProbeArgs(FfmpegHardwareDecoder decoder, string sampleFile, VideoCodec codec = VideoCodec.Hevc)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        var args = new List<string>(FfmpegArgs.CommonPrefix);
        args.AddRange(decoder.Args);
        args.AddRange([
            "-hwaccel_output_format", decoder.HardwareFormat,
            "-f", FfmpegEncoderProfiles.FormatName(codec),
            "-i", sampleFile,
            "-frames:v", "1",
            "-an", "-sn", "-dn",
            "-vf", "hwdownload,format=" + (string.IsNullOrWhiteSpace(decoder.DownloadFormat) ? "nv12" : decoder.DownloadFormat),
            "-f", "rawvideo",
            "pipe:1"
        ]);
        return args;
    }

    /// <summary>内置的 H.265 探测样本（Annex B 单帧，320×240）。</summary>
    public static byte[] ProbeSample() => Convert.FromBase64String(HevcSampleBase64);

    /// <summary>指定格式的探测样本（Annex B 单帧，320×240）：H.264 为 <see cref="H264ProbeSample"/> 生成的 I_PCM 单帧。</summary>
    public static byte[] ProbeSample(VideoCodec codec) =>
        codec == VideoCodec.H264 ? H264ProbeSample.Create(ProbeSampleWidth, ProbeSampleHeight) : ProbeSample();

    /// <summary>用 <paramref name="decoder"/> 解一帧样本；进程正常结束且输出了完整的 nv12 帧（确认是硬件帧）时返回 true。</summary>
    public static bool ProbeDecoder(string ffmpegPath, FfmpegHardwareDecoder decoder, string sampleFile, VideoCodec codec = VideoCodec.Hevc)
    {
        int frameBytes = ProbeSampleWidth * ProbeSampleHeight * 3 / 2;
        var result = FfmpegProcess.RunAsync(ffmpegPath, BuildDecodeProbeArgs(decoder, sampleFile, codec), DecodeProbeTimeout, maxOutputBytes: frameBytes * 2)
            .GetAwaiter().GetResult();
        return !result.TimedOut && result.ExitCode == 0 && result.StandardOutput.Length >= frameBytes;
    }

    /// <summary>
    /// 实测 H.265 硬件解码（同步，通常一秒内）：静态条件不满足时直接返回 <see cref="FfmpegDecoderOptions.None"/>（不运行 ffmpeg）；
    /// 否则用内置样本强制硬件帧试解码，成功才返回 VideoToolbox 解码方式。
    /// </summary>
    public static FfmpegDecoderOptions ProbeHardwareDecoder(FfmpegInfo ffmpeg, bool? hevcHardware, bool isArm64) =>
        ProbeHardwareDecoder(ffmpeg, hevcHardware, hevcHardware, isArm64);

    /// <summary>同 <see cref="ProbeHardwareDecoder(FfmpegInfo, bool?, bool)"/>，H.265 与 H.264 各自判断静态条件并试解码，任一成功即可观看。</summary>
    public static FfmpegDecoderOptions ProbeHardwareDecoder(FfmpegInfo ffmpeg, bool? hevcHardware, bool? h264Hardware, bool isArm64)
    {
        var options = BuildDecoderOptions(
            ffmpeg.HasHwAccel("videotoolbox"), ffmpeg.HasDecoder("hevc"), hevcHardware, ffmpeg.HasDecoder("h264"), h264Hardware, isArm64);
        if (!options.Supports(VideoCodec.Hevc) && !options.Supports(VideoCodec.H264)) return FfmpegDecoderOptions.None;

        // 每次实测用独立目录：与其他实例并行时互不删除对方的样本
        string dir = Path.Combine(Path.GetTempPath(), $"easytier-screenshare-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            FfmpegHardwareDecoder? hevc = null;
            FfmpegHardwareDecoder? h264 = null;
            foreach (var codec in VideoCodecs.Preference)
            {
                if (options.For(codec) is not { } decoder) continue;
                string file = Path.Combine(dir, "sample." + FfmpegEncoderProfiles.FormatName(codec));
                File.WriteAllBytes(file, ProbeSample(codec));
                if (!ProbeDecoder(ffmpeg.Path, decoder, file, codec)) continue;
                if (codec == VideoCodec.H264) h264 = decoder;
                else hevc = decoder;
            }
            return hevc is not null || h264 is not null ? new FfmpegDecoderOptions(hevc, h264) : FfmpegDecoderOptions.None;
        }
        catch
        {
            return FfmpegDecoderOptions.None;
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static bool? QueryHardwareDecode(uint codecType)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            return MacNative.IsHardwareDecodeSupported(codecType);
        }
        catch
        {
            return null;
        }
    }

    // ---------------- H.265 硬件编码 ----------------

    /// <summary>
    /// 开始共享时使用的 H.265 硬件编码器：实测完成时只给确认可用的（失败为空列表，共享随即提示原因）；
    /// 实测还没结束（最多等 <see cref="EncoderProbeWait"/>）或非 macOS 时给未经确认的 hevc_videotoolbox
    /// （FfmpegVideoStreamer 会跳过 ffmpeg 没有或启动失败的编码器）。
    /// </summary>
    public static IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => GetHardwareEncoders(ffmpeg, VideoCodec.Hevc);

    /// <summary>指定格式的硬件编码器（规则同 <see cref="GetHardwareEncoders(FfmpegInfo)"/>，hevc_videotoolbox / h264_videotoolbox）。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg, VideoCodec codec)
    {
        FfmpegEncoderProfile[] unconfirmed = [VideoToolboxProfile(codec)];
        if (!OperatingSystem.IsMacOS() || ffmpeg is null) return unconfirmed;
        try
        {
            var task = StartHardwareProbe(ffmpeg).Encoders;
            return task.Wait(EncoderProbeWait) ? [.. task.Result.Where(p => p.Codec == codec)] : unconfirmed;
        }
        catch
        {
            return unconfirmed;
        }
    }

    /// <summary>指定格式的 VideoToolbox 编码器模板。</summary>
    public static FfmpegEncoderProfile VideoToolboxProfile(VideoCodec codec) =>
        codec == VideoCodec.H264 ? FfmpegEncoderProfiles.H264VideoToolbox : FfmpegEncoderProfiles.VideoToolbox;

    /// <summary>没有可用 H.265 硬件编码器时补充的原因（接在 <see cref="VideoEncoderPolicy.NoHardwareEncoderMessage"/> 之后）。</summary>
    public static string DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg) => DescribeMissingHardwareEncoder(ffmpeg, VideoCodec.Hevc);

    /// <summary>指定格式没有可用硬件编码器时补充的原因（接在 <see cref="VideoEncoderPolicy.NoHardwareEncoderMessageFor"/> 之后）。</summary>
    public static string DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg, VideoCodec codec) =>
        MacHints.HardwareEncoderProblem(ffmpeg is not null && ffmpeg.HasEncoder(VideoToolboxProfile(codec).Name), codec);

    /// <summary>编码探测命令（纯函数）：与正式共享相同的编码参数（hevc_videotoolbox，-allow_sw 0），输入换成 0.5 秒 640×360 的黑场。</summary>
    public static List<string> BuildEncodeProbeArgs(Version? ffmpegVersion) => BuildEncodeProbeArgs(ffmpegVersion, VideoCodec.Hevc);

    /// <summary>指定格式的编码探测命令（纯函数，hevc_videotoolbox / h264_videotoolbox）。</summary>
    public static List<string> BuildEncodeProbeArgs(Version? ffmpegVersion, VideoCodec codec) =>
        FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
            VideoToolboxProfile(codec),
            ["-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=0.5"],
            640, 360, 640, 360, 30, 2,
            FfmpegVideoStreamer.KeyFrameIntervalSeconds,
            ffmpegVersion));

    /// <summary>用正式参数试编 0.5 秒；进程正常结束且输出了 Annex B 码流时返回 true。</summary>
    public static bool ProbeEncoder(string ffmpegPath, Version? ffmpegVersion, VideoCodec codec = VideoCodec.Hevc)
    {
        var result = FfmpegProcess.RunAsync(ffmpegPath, BuildEncodeProbeArgs(ffmpegVersion, codec), EncodeProbeTimeout, maxOutputBytes: 4 * 1024 * 1024)
            .GetAwaiter().GetResult();
        return !result.TimedOut && result.ExitCode == 0 && ContainsStartCode(result.StandardOutput);
    }

    /// <summary>
    /// 实测 H.265 硬件编码器（同步，约半秒）：ffmpeg 没有 hevc_videotoolbox 时为空；没有 lavfi（无法生成试编画面）时不实测，
    /// 给出未经确认的 hevc_videotoolbox；否则试编成功才给出。
    /// </summary>
    public static IReadOnlyList<FfmpegEncoderProfile> ProbeHardwareEncoders(FfmpegInfo ffmpeg) => ProbeHardwareEncoders(ffmpeg, VideoCodec.Hevc);

    /// <summary>实测指定格式的硬件编码器（规则同 <see cref="ProbeHardwareEncoders(FfmpegInfo)"/>）。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> ProbeHardwareEncoders(FfmpegInfo ffmpeg, VideoCodec codec)
    {
        var profile = VideoToolboxProfile(codec);
        if (!ffmpeg.HasEncoder(profile.Name)) return [];
        if (!ffmpeg.HasInputDevice("lavfi")) return [profile];
        return ProbeEncoder(ffmpeg.Path, ffmpeg.Version, codec) ? [profile] : [];
    }

    /// <summary>实测 H.265 与 H.264 硬件编码器：先 H.265 后 H.264（用 <see cref="FfmpegEncoderProfile.Codec"/> 区分）。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> ProbeAllHardwareEncoders(FfmpegInfo ffmpeg) =>
        [.. VideoCodecs.Preference.SelectMany(c => ProbeHardwareEncoders(ffmpeg, c))];

    private static bool ContainsStartCode(byte[] data)
    {
        var span = data.AsSpan();
        return span.Length >= 8 && span.IndexOf((ReadOnlySpan<byte>)[0, 0, 1]) >= 0;
    }

    // ---------------- 后台实测 ----------------

    /// <summary>
    /// 在后台开始实测（解码与编码并行），结果按 ffmpeg 路径缓存；两个任务都不会以异常结束。
    /// <paramref name="retryFailed"/> 为 true（能力检测，即每次进入页面）时，已完成且失败的一项会重新实测（距上次开始至少
    /// <see cref="ProbeRetryInterval"/>），用户重装 ffmpeg 后不必重启插件；成功的一项沿用缓存。只应在 macOS 上调用。
    /// </summary>
    public static MacHardwareProbe StartHardwareProbe(FfmpegInfo ffmpeg, bool retryFailed = false)
    {
        lock (ProbeLock)
        {
            if (_probe is not null && _probeKey == ffmpeg.Path)
            {
                if (!retryFailed || Stopwatch.GetElapsedTime(_probeStartedTimestamp) < ProbeRetryInterval)
                {
                    return _probe;
                }
                bool retryDecoder = _probe.DecoderAnyState == MacProbeState.Failed;
                bool retryEncoder = _probe.EncoderAnyState == MacProbeState.Failed;
                if (!retryDecoder && !retryEncoder)
                {
                    return _probe;
                }
                _probe = new MacHardwareProbe(
                    retryDecoder ? RunDecoderProbe(ffmpeg) : _probe.Decoder,
                    retryEncoder ? RunEncoderProbe(ffmpeg) : _probe.Encoders);
                _probeStartedTimestamp = Stopwatch.GetTimestamp();
                return _probe;
            }

            _probeKey = ffmpeg.Path;
            _probe = new MacHardwareProbe(RunDecoderProbe(ffmpeg), RunEncoderProbe(ffmpeg));
            _probeStartedTimestamp = Stopwatch.GetTimestamp();
            return _probe;
        }
    }

    private static Task<FfmpegDecoderOptions> RunDecoderProbe(FfmpegInfo ffmpeg) => Task.Run(() =>
    {
        try
        {
            return ProbeHardwareDecoder(ffmpeg, HevcHardwareDecodeSupported, H264HardwareDecodeSupported, IsArm64);
        }
        catch
        {
            return FfmpegDecoderOptions.None;
        }
    });

    private static Task<IReadOnlyList<FfmpegEncoderProfile>> RunEncoderProbe(FfmpegInfo ffmpeg) => Task.Run(() =>
    {
        try
        {
            return ProbeAllHardwareEncoders(ffmpeg);
        }
        catch
        {
            return (IReadOnlyList<FfmpegEncoderProfile>)[];
        }
    });
}
