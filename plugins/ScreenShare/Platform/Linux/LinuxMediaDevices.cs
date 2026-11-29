// ============================================================================================
// Linux 声音设备与硬件编解码
//   - 系统声音：PulseAudio / PipeWire（pipewire-pulse）默认输出的监听源 “@DEFAULT_MONITOR@”（服务器端解析为当前默认输出的 .monitor，
//     跟随用户切换的输出设备，不需要 pactl），ffmpeg 输出 48 kHz s16le 立体声，再由 OpusPcmEncoder 编成 20 ms 一包的 Opus。
//   - 声音播放：ffmpeg -f pulse（有 PulseAudio / PipeWire 时）或 -f alsa default。
//   - 硬件编解码（只用 H.265 硬件）：插件启动时在后台用 ffmpeg 子进程实际试一次（按 ffmpeg 路径缓存；进入页面检测能力时
//     重新实测失败的一项，装好驱动后不必重启插件），解码与编码两项并行：
//       解码：VAAPI（逐个 /dev/dri/renderD*）、CUDA（NVDEC）。用内置的 320×240 H.265 单帧样本，
//             -hwaccel_output_format 强制输出硬件帧再 hwdownload：解码器退回软件时 hwdownload 会失败，因此能可靠确认硬解。
//             确认能硬解 H.265 时给出该方式（观看时同样强制硬件帧：VAAPI 为 -hwaccel vaapi -hwaccel_device 节点
//             -hwaccel_output_format vaapi，CUDA 为 -hwaccel cuda -hwaccel_output_format cuda，滤镜以 hwdownload,format=nv12 开头）；
//             否则不能观看（没有软件解码）。
//       编码：H.265 的 VAAPI / NVENC / QSV，用与正式共享完全相同的命令行（FfmpegArgs.BuildEncode）编 0.5 秒黑场，
//             只把成功的编码器交给 FfmpegVideoStreamer，避免每次开始共享都逐个试错、向观众反复广播 video_config。没有软件编码。
//     探测在子进程中进行（显卡驱动不会加载进本进程），失败只会让对应硬件不可用。
// ============================================================================================

using System.Diagnostics;
using ScreenShare.Media;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.Linux;

/// <summary>一种硬件解码方式：解码时附加的 ffmpeg 参数（如 <c>-hwaccel vaapi -hwaccel_device /dev/dri/renderD128</c>）与强制输出的硬件帧格式。</summary>
public sealed record LinuxHwDecodeCandidate(string Name, IReadOnlyList<string> Args, string HardwareFormat);

/// <summary>
/// 一次后台硬件实测（<see cref="LinuxMediaDevices.StartHardwareProbe"/>）：H.265 / H.264 硬件解码与硬件编码两项并行进行，各自完成后即可取用。
/// 两个任务都不会以异常结束（失败时分别为 <see cref="FfmpegDecoderOptions.None"/> 与空列表）。
/// </summary>
public sealed class LinuxHardwareProbe
{
    public LinuxHardwareProbe(Task<FfmpegDecoderOptions> decoder, Task<IReadOnlyList<FfmpegEncoderProfile>> encoders)
    {
        Decoder = decoder;
        Encoders = encoders;
    }

    /// <summary>可用的硬件解码方式（H.265 与 H.264 各一项，强制硬件帧）；都不能硬解时为 <see cref="FfmpegDecoderOptions.None"/>。</summary>
    public Task<FfmpegDecoderOptions> Decoder { get; }

    /// <summary>按偏好排序、确认可用的硬件编码器（先 H.265 后 H.264，用 <see cref="FfmpegEncoderProfile.Codec"/> 区分）。</summary>
    public Task<IReadOnlyList<FfmpegEncoderProfile>> Encoders { get; }

    /// <summary>H.265 解码实测状态（还没测完为 <see cref="LinuxProbeState.Pending"/>）。</summary>
    public LinuxProbeState DecoderState => DecoderStateOf(VideoCodec.Hevc);

    /// <summary>H.265 编码实测状态（还没测完为 <see cref="LinuxProbeState.Pending"/>）。</summary>
    public LinuxProbeState EncoderState => EncoderStateOf(VideoCodec.Hevc);

    /// <summary>任一格式能硬解即为成功；都不行才算失败（用于决定是否重新实测）。</summary>
    public LinuxProbeState DecoderAnyState => StateOf(Decoder, d => d.Hevc is not null || d.H264 is not null);

    /// <summary>任一格式有可用硬件编码器即为成功。</summary>
    public LinuxProbeState EncoderAnyState => StateOf(Encoders, e => e.Count > 0);

    /// <summary>指定格式的解码实测状态。</summary>
    public LinuxProbeState DecoderStateOf(VideoCodec codec) => StateOf(Decoder, d => d.Supports(codec));

    /// <summary>指定格式的编码实测状态（<see cref="Encoders"/> 里有该格式的编码器即为成功）。</summary>
    public LinuxProbeState EncoderStateOf(VideoCodec codec) => StateOf(Encoders, e => e.Any(p => p.Codec == codec));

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
    public static LinuxProbeState StateOf<T>(Task<T> task, Func<T, bool> succeeded)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(succeeded);
        if (!task.IsCompleted) return LinuxProbeState.Pending;
        if (!task.IsCompletedSuccessfully) return LinuxProbeState.Failed;
        try
        {
            return succeeded(task.Result) ? LinuxProbeState.Succeeded : LinuxProbeState.Failed;
        }
        catch
        {
            return LinuxProbeState.Failed;
        }
    }
}

/// <summary>Linux 声音采集 / 播放的 ffmpeg 设备参数与硬件编解码参数（结果缓存）。所有方法不抛异常。</summary>
public static class LinuxMediaDevices
{
    /// <summary>PulseAudio 客户端名（pavucontrol 等音量控制里显示）。</summary>
    public const string PulseClientName = "EasyTier with Extension";

    /// <summary>PulseAudio / PipeWire 的特殊源名：当前默认输出设备的监听源。</summary>
    public const string DefaultMonitorSource = "@DEFAULT_MONITOR@";

    /// <summary>采集缓冲：10 ms（48 kHz × 2 声道 × 2 字节 × 0.01 秒）。</summary>
    public const int CaptureFragmentBytes = 1920;

    /// <summary>播放缓冲（毫秒）：越小延迟越低，太小容易断续。</summary>
    public const int PlaybackBufferMilliseconds = 60;

    /// <summary>探测样本尺寸（NVDEC 解 H.265 的最小尺寸为 144×144）。</summary>
    public const int ProbeSampleWidth = 320;
    public const int ProbeSampleHeight = 240;

    /// <summary>观看前等待 H.265 硬解实测结果的上限（实测通常一秒内完成；每个候选最多 8 秒）。</summary>
    public static readonly TimeSpan DecoderProbeWait = TimeSpan.FromSeconds(10);

    /// <summary>能力检测时重新实测失败项的最短间隔。</summary>
    public static readonly TimeSpan ProbeRetryInterval = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan DecodeProbeTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan EncodeProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PulseCacheDuration = TimeSpan.FromSeconds(10);

    // 320×240 黑色单帧（Annex B，去掉了编码器 SEI）：H.265 Main（libx265）
    private const string HevcSampleBase64 =
        "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAPJWYCQAAAAFCAQEBYAAAAwCQAAADAAADADygCggPFllZpJMrwFoCAAADAAIAAAMAAhAAAAABRAHBcrRiQAAAASgBrxMhZpPA5mjj//0Xz8f2QC1YmO2u+AJAFzCl73K4BcAfImERkwKEKkAACqiHAAADAAADAARM";

    private static readonly object ProbeLock = new();
    private static string? _probeKey;
    private static LinuxHardwareProbe? _probe;
    private static long _probeStartedTimestamp;

    private static readonly object PulseLock = new();
    private static bool? _pulseCached;
    private static long _pulseCheckedTimestamp;

    // ---------------- 声音 ----------------

    /// <summary>系统声音采集参数；ffmpeg 没有 pulse 输入设备或找不到 PulseAudio / PipeWire 服务时返回 null。</summary>
    public static IReadOnlyList<string>? GetAudioCaptureInputArgs(FfmpegInfo ffmpeg)
    {
        try
        {
            return ffmpeg.HasInputDevice("pulse") && IsPulseServerAvailable() ? PulseCaptureArgs() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// <c>-f pulse -name … -sample_rate 48000 -channels 2 -fragment_size 1920 -i @DEFAULT_MONITOR@</c>：
    /// 直接向服务器要 48 kHz 立体声（服务器端重采样），10 ms 一块以降低延迟。
    /// </summary>
    public static IReadOnlyList<string> PulseCaptureArgs() =>
    [
        "-f", "pulse",
        "-name", PulseClientName,
        "-stream_name", "屏幕共享 · 系统声音",
        "-sample_rate", OpusAudioFormat.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-channels", OpusAudioFormat.Channels.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-fragment_size", CaptureFragmentBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-i", DefaultMonitorSource
    ];

    /// <summary>声音播放的输出参数；ffmpeg 既没有 pulse 也没有 alsa 输出设备时返回 null。</summary>
    public static IReadOnlyList<string>? GetAudioPlaybackOutputArgs(FfmpegInfo ffmpeg)
    {
        try
        {
            bool hasPulse = ffmpeg.HasOutputDevice("pulse");
            bool hasAlsa = ffmpeg.HasOutputDevice("alsa");
            return SelectPlaybackArgs(hasPulse, hasAlsa, hasPulse && IsPulseServerAvailable());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 选择播放输出（纯函数）：有 PulseAudio / PipeWire 服务时用 pulse（或者没有 alsa 可选时也试 pulse）；否则 alsa 的 default 设备。
    /// </summary>
    public static IReadOnlyList<string>? SelectPlaybackArgs(bool ffmpegHasPulse, bool ffmpegHasAlsa, bool pulseServerAvailable)
    {
        if (ffmpegHasPulse && (pulseServerAvailable || !ffmpegHasAlsa))
        {
            return
            [
                "-f", "pulse",
                "-name", PulseClientName,
                "-stream_name", "屏幕共享",
                "-buffer_duration", PlaybackBufferMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "default"
            ];
        }
        if (ffmpegHasAlsa)
        {
            return ["-f", "alsa", "default"];
        }
        return null;
    }

    /// <summary>
    /// 是否有 PulseAudio / PipeWire（pipewire-pulse）服务（纯函数部分）：设置了 PULSE_SERVER，
    /// 或 $XDG_RUNTIME_DIR/pulse/native 套接字存在。
    /// </summary>
    public static bool IsPulseServerAvailable(string? pulseServerVariable, string? xdgRuntimeDir, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(pulseServerVariable)) return true;
        if (string.IsNullOrWhiteSpace(xdgRuntimeDir)) return false;
        string socket = xdgRuntimeDir.Trim().TrimEnd('/') + "/pulse/native";
        try
        {
            return exists(socket);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>当前是否有 PulseAudio / PipeWire 服务：先看环境与套接字，找不到时再试 <c>pactl info</c>（结果缓存 10 秒）。</summary>
    public static bool IsPulseServerAvailable()
    {
        lock (PulseLock)
        {
            if (_pulseCached is { } cached && Stopwatch.GetElapsedTime(_pulseCheckedTimestamp) < PulseCacheDuration)
            {
                return cached;
            }
        }

        bool available = IsPulseServerAvailable(
            Environment.GetEnvironmentVariable("PULSE_SERVER"),
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"),
            File.Exists);
        if (!available && OperatingSystem.IsLinux())
        {
            var result = FfmpegProcess.RunAsync("pactl", ["info"], TimeSpan.FromSeconds(3), maxOutputBytes: 64 * 1024).GetAwaiter().GetResult();
            available = !result.TimedOut && result.ExitCode == 0;
        }

        lock (PulseLock)
        {
            _pulseCached = available;
            _pulseCheckedTimestamp = Stopwatch.GetTimestamp();
        }
        return available;
    }

    // ---------------- 硬件编解码 ----------------

    /// <summary>
    /// 观看用的 H.265 硬件解码方式（强制硬件帧，见 <see cref="ToHardwareDecoder"/>）：等待后台实测最多 <see cref="DecoderProbeWait"/>；
    /// 实测失败或超时都返回 <see cref="FfmpegDecoderOptions.None"/>（观看端据此判定不能观看，不会软解）。
    /// </summary>
    public static FfmpegDecoderOptions GetDecoderOptions(FfmpegInfo ffmpeg)
    {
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
    /// 按偏好排序的 H.265 硬件编码器：实测完成时只给确认可用的；实测还没结束（最多等 200 毫秒）时给未经确认的候选
    /// （FfmpegVideoStreamer 会跳过启动失败的）。
    /// </summary>
    public static IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => GetHardwareEncoders(ffmpeg, VideoCodec.Hevc);

    /// <summary>指定格式的硬件编码器：规则同 <see cref="GetHardwareEncoders(FfmpegInfo)"/>，只给该格式的。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg, VideoCodec codec)
    {
        try
        {
            var task = StartHardwareProbe(ffmpeg).Encoders;
            if (task.Wait(TimeSpan.FromMilliseconds(200)))
            {
                return [.. task.Result.Where(p => p.Codec == codec)];
            }
            var nodes = FindRenderNodes();
            return HardwareEncoderCandidates(ffmpeg, nodes.Count > 0 ? [nodes[0]] : [], codec);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 所有 H.265 硬件编码器都启动失败时补充的原因（接在 <see cref="VideoEncoderPolicy.NoHardwareEncoderMessage"/> 之后），
    /// 规则见 <see cref="LinuxHints.HardwareEncoderProblem"/>。
    /// </summary>
    public static string DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg) => DescribeMissingHardwareEncoder(ffmpeg, VideoCodec.Hevc);

    /// <summary>指定格式的硬件编码器都启动失败时补充的原因。</summary>
    public static string DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg, VideoCodec codec) =>
        LinuxHints.HardwareEncoderProblem(
            ffmpeg.HasEncoder(FfmpegEncoderProfiles.EncoderName(codec, "vaapi")),
            ffmpeg.HasEncoder(FfmpegEncoderProfiles.EncoderName(codec, "nvenc")),
            ffmpeg.HasEncoder(FfmpegEncoderProfiles.EncoderName(codec, "qsv")),
            FindRenderNodes().Count,
            codec).Reason;

    /// <summary>
    /// 在后台开始实测（解码与编码并行），结果按 ffmpeg 路径缓存；两个任务都不会以异常结束。
    /// <paramref name="retryFailed"/> 为 true（能力检测，即每次进入页面）时，已完成且失败的一项会重新实测（距上次开始至少
    /// <see cref="ProbeRetryInterval"/>），用户装好显卡驱动后不必重启插件；成功的一项沿用缓存。
    /// </summary>
    public static LinuxHardwareProbe StartHardwareProbe(FfmpegInfo ffmpeg, bool retryFailed = false)
    {
        lock (ProbeLock)
        {
            if (_probe is not null && _probeKey == ffmpeg.Path)
            {
                if (!retryFailed || Stopwatch.GetElapsedTime(_probeStartedTimestamp) < ProbeRetryInterval)
                {
                    return _probe;
                }
                bool retryDecoder = _probe.DecoderAnyState == LinuxProbeState.Failed;
                bool retryEncoder = _probe.EncoderAnyState == LinuxProbeState.Failed;
                if (!retryDecoder && !retryEncoder)
                {
                    return _probe;
                }
                var currentNodes = FindRenderNodes();
                _probe = new LinuxHardwareProbe(
                    retryDecoder ? RunDecoderProbe(ffmpeg, currentNodes) : _probe.Decoder,
                    retryEncoder ? RunEncoderProbe(ffmpeg, currentNodes) : _probe.Encoders);
                _probeStartedTimestamp = Stopwatch.GetTimestamp();
                return _probe;
            }

            var nodes = FindRenderNodes();
            _probeKey = ffmpeg.Path;
            _probe = new LinuxHardwareProbe(RunDecoderProbe(ffmpeg, nodes), RunEncoderProbe(ffmpeg, nodes));
            _probeStartedTimestamp = Stopwatch.GetTimestamp();
            return _probe;
        }
    }

    private static Task<FfmpegDecoderOptions> RunDecoderProbe(FfmpegInfo ffmpeg, IReadOnlyList<string> nodes) => Task.Run(() =>
    {
        try
        {
            return ProbeHardwareDecoder(ffmpeg, nodes);
        }
        catch
        {
            return FfmpegDecoderOptions.None;
        }
    });

    private static Task<IReadOnlyList<FfmpegEncoderProfile>> RunEncoderProbe(FfmpegInfo ffmpeg, IReadOnlyList<string> nodes) => Task.Run(() =>
    {
        try
        {
            return ProbeAllHardwareEncoders(ffmpeg, nodes);
        }
        catch
        {
            return (IReadOnlyList<FfmpegEncoderProfile>)[];
        }
    });

    /// <summary>/dev/dri 下的渲染节点（renderD128、renderD129…，按序号排序）；非 Linux 或没有时为空。</summary>
    public static IReadOnlyList<string> FindRenderNodes()
    {
        if (!OperatingSystem.IsLinux()) return [];
        try
        {
            return [.. Directory.GetFiles("/dev/dri", "renderD*").Order(StringComparer.Ordinal).Take(4)];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>硬件解码候选（纯函数）：ffmpeg 有 vaapi 时每个渲染节点一个 VAAPI 候选，有 cuda 时追加 NVDEC。</summary>
    public static IReadOnlyList<LinuxHwDecodeCandidate> HardwareDecodeCandidates(FfmpegInfo ffmpeg, IReadOnlyList<string> renderNodes)
    {
        var result = new List<LinuxHwDecodeCandidate>();
        if (ffmpeg.HasHwAccel("vaapi"))
        {
            foreach (var node in renderNodes)
            {
                result.Add(new LinuxHwDecodeCandidate($"vaapi:{node}", ["-hwaccel", "vaapi", "-hwaccel_device", node], "vaapi"));
            }
        }
        if (ffmpeg.HasHwAccel("cuda"))
        {
            result.Add(new LinuxHwDecodeCandidate("cuda", ["-hwaccel", "cuda"], "cuda"));
        }
        return result;
    }

    /// <summary>
    /// H.265 硬件编码器候选（纯函数，按偏好排序）：VAAPI（每个渲染节点）→ NVENC → QSV，只列 ffmpeg 编译进来的。
    /// </summary>
    public static IReadOnlyList<FfmpegEncoderProfile> HardwareEncoderCandidates(FfmpegInfo ffmpeg, IReadOnlyList<string> renderNodes) =>
        HardwareEncoderCandidates(ffmpeg, renderNodes, VideoCodec.Hevc);

    /// <summary>指定格式的硬件编码器候选（纯函数，按偏好排序）：VAAPI（每个渲染节点）→ NVENC → QSV，只列 ffmpeg 编译进来的。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> HardwareEncoderCandidates(FfmpegInfo ffmpeg, IReadOnlyList<string> renderNodes, VideoCodec codec)
    {
        bool h264 = codec == VideoCodec.H264;
        var result = new List<FfmpegEncoderProfile>();
        foreach (var node in renderNodes)
        {
            var vaapi = h264 ? FfmpegEncoderProfiles.H264Vaapi(node) : FfmpegEncoderProfiles.Vaapi(node);
            if (ffmpeg.HasEncoder(vaapi.Name)) result.Add(vaapi);
        }
        var nvenc = h264 ? FfmpegEncoderProfiles.H264Nvenc : FfmpegEncoderProfiles.Nvenc;
        if (ffmpeg.HasEncoder(nvenc.Name)) result.Add(nvenc);
        var qsv = h264 ? FfmpegEncoderProfiles.H264Qsv : FfmpegEncoderProfiles.Qsv;
        if (ffmpeg.HasEncoder(qsv.Name)) result.Add(qsv);
        return result;
    }

    /// <summary>探测候选 → 观看时使用的 H.265 硬件解码方式（同样强制硬件帧）。</summary>
    public static FfmpegHardwareDecoder ToHardwareDecoder(LinuxHwDecodeCandidate candidate) =>
        new(candidate.Name, candidate.Args, candidate.HardwareFormat);

    /// <summary>
    /// 硬解探测命令（纯函数）：强制输出硬件帧再 hwdownload 成 nv12，软件解码的帧过不了 hwdownload，因此输出完整一帧即表示硬解可用。
    /// </summary>
    public static List<string> BuildDecodeProbeArgs(LinuxHwDecodeCandidate candidate, string sampleFile, VideoCodec codec = VideoCodec.Hevc)
    {
        var args = new List<string>(FfmpegArgs.CommonPrefix);
        args.AddRange(candidate.Args);
        args.AddRange([
            "-hwaccel_output_format", candidate.HardwareFormat,
            "-f", FfmpegEncoderProfiles.FormatName(codec),
            "-i", sampleFile,
            "-frames:v", "1",
            "-an", "-sn", "-dn",
            "-vf", "hwdownload,format=nv12",
            "-f", "rawvideo",
            "pipe:1"
        ]);
        return args;
    }

    /// <summary>编码探测命令（纯函数）：与正式共享相同的编码参数，输入换成 0.5 秒 640×360 的黑场。</summary>
    public static List<string> BuildEncodeProbeArgs(FfmpegEncoderProfile profile, Version? ffmpegVersion) =>
        FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
            profile,
            ["-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=0.5"],
            640, 360, 640, 360, 30, 2,
            FfmpegVideoStreamer.KeyFrameIntervalSeconds,
            ffmpegVersion));

    /// <summary>内置的 H.265 探测样本（Annex B 单帧）。</summary>
    public static byte[] ProbeSample() => Convert.FromBase64String(HevcSampleBase64);

    /// <summary>指定格式的探测样本（Annex B 单帧，<see cref="ProbeSampleWidth"/>×<see cref="ProbeSampleHeight"/>）：H.264 为 <see cref="H264ProbeSample"/> 生成的 I_PCM 单帧。</summary>
    public static byte[] ProbeSample(VideoCodec codec) =>
        codec == VideoCodec.H264 ? H264ProbeSample.Create(ProbeSampleWidth, ProbeSampleHeight) : ProbeSample();

    /// <summary>试用一种硬件解码方式解一帧 H.265 样本；确认是硬件解码时返回 true。</summary>
    public static bool ProbeDecoder(string ffmpegPath, LinuxHwDecodeCandidate candidate, string sampleFile, VideoCodec codec = VideoCodec.Hevc)
    {
        int frameBytes = ProbeSampleWidth * ProbeSampleHeight * 3 / 2;
        var result = FfmpegProcess.RunAsync(ffmpegPath, BuildDecodeProbeArgs(candidate, sampleFile, codec), DecodeProbeTimeout, maxOutputBytes: frameBytes * 2)
            .GetAwaiter().GetResult();
        return !result.TimedOut && result.ExitCode == 0 && result.StandardOutput.Length >= frameBytes;
    }

    /// <summary>用正式参数试编 0.5 秒；进程正常结束且输出了 Annex B 码流时返回 true。</summary>
    public static bool ProbeEncoder(string ffmpegPath, FfmpegEncoderProfile profile, Version? ffmpegVersion)
    {
        var result = FfmpegProcess.RunAsync(ffmpegPath, BuildEncodeProbeArgs(profile, ffmpegVersion), EncodeProbeTimeout, maxOutputBytes: 4 * 1024 * 1024)
            .GetAwaiter().GetResult();
        return !result.TimedOut && result.ExitCode == 0 && ContainsStartCode(result.StandardOutput);
    }

    /// <summary>
    /// 实测 H.265 / H.264 硬件解码（同步，通常一两秒内）：每种格式按 <see cref="HardwareDecodeCandidates"/> 的顺序逐个解内置样本，
    /// 第一个确认是硬件解码的方式即为观看时使用的方式；两种格式都不行时返回 <see cref="FfmpegDecoderOptions.None"/>。
    /// </summary>
    public static FfmpegDecoderOptions ProbeHardwareDecoder(FfmpegInfo ffmpeg, IReadOnlyList<string> renderNodes)
    {
        var decodeCandidates = HardwareDecodeCandidates(ffmpeg, renderNodes);
        if (decodeCandidates.Count == 0)
        {
            return FfmpegDecoderOptions.None;
        }
        var codecs = VideoCodecs.Preference.Where(c => ffmpeg.HasDecoder(FfmpegEncoderProfiles.DecoderName(c))).ToList();
        if (codecs.Count == 0)
        {
            return FfmpegDecoderOptions.None;
        }

        // 每次实测用独立目录：与其他实例并行时互不删除对方的样本
        string dir = Path.Combine(Path.GetTempPath(), $"easytier-screenshare-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            FfmpegHardwareDecoder? hevc = null;
            FfmpegHardwareDecoder? h264 = null;
            foreach (var codec in codecs)
            {
                string file = Path.Combine(dir, "sample." + FfmpegEncoderProfiles.FormatName(codec));
                File.WriteAllBytes(file, ProbeSample(codec));
                foreach (var candidate in decodeCandidates)
                {
                    if (!ProbeDecoder(ffmpeg.Path, candidate, file, codec)) continue;
                    if (codec == VideoCodec.H264) h264 = ToHardwareDecoder(candidate);
                    else hevc = ToHardwareDecoder(candidate);
                    break;
                }
            }
            if (hevc is not null || h264 is not null)
            {
                return new FfmpegDecoderOptions(hevc, h264);
            }
        }
        catch
        {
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
        return FfmpegDecoderOptions.None;
    }

    /// <summary>
    /// 实测 H.265 硬件编码器（同步，每个候选约半秒）：返回按偏好排序、确认可用的编码器；同名编码器（多块显卡的 VAAPI）只保留第一个可用的。
    /// ffmpeg 没有 lavfi（无法生成试编画面）时不实测，给出未经确认的候选（VAAPI 只给第一个渲染节点）。
    /// </summary>
    public static IReadOnlyList<FfmpegEncoderProfile> ProbeHardwareEncoders(FfmpegInfo ffmpeg, IReadOnlyList<string> renderNodes) =>
        ProbeHardwareEncoders(ffmpeg, renderNodes, VideoCodec.Hevc);

    /// <summary>实测 H.265 与 H.264 硬件编码器：先 H.265 后 H.264（用 <see cref="FfmpegEncoderProfile.Codec"/> 区分）。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> ProbeAllHardwareEncoders(FfmpegInfo ffmpeg, IReadOnlyList<string> renderNodes) =>
        [.. VideoCodecs.Preference.SelectMany(c => ProbeHardwareEncoders(ffmpeg, renderNodes, c))];

    /// <summary>实测指定格式的硬件编码器（规则同 <see cref="ProbeHardwareEncoders(FfmpegInfo, IReadOnlyList{string})"/>）。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> ProbeHardwareEncoders(FfmpegInfo ffmpeg, IReadOnlyList<string> renderNodes, VideoCodec codec)
    {
        var candidates = HardwareEncoderCandidates(ffmpeg, renderNodes, codec);
        if (!ffmpeg.HasInputDevice("lavfi"))
        {
            // 同名编码器失败一次后 FfmpegVideoStreamer 不会再试，因此 VAAPI 只给第一个渲染节点
            return [.. candidates.Where(p => !p.Name.EndsWith("_vaapi", StringComparison.Ordinal) || (renderNodes.Count > 0 && p.GlobalArgs.Contains(renderNodes[0])))];
        }
        var confirmed = new List<FfmpegEncoderProfile>();
        foreach (var profile in candidates)
        {
            if (confirmed.Any(p => p.Name == profile.Name)) continue;
            if (ProbeEncoder(ffmpeg.Path, profile, ffmpeg.Version)) confirmed.Add(profile);
        }
        return confirmed;
    }

    private static bool ContainsStartCode(byte[] data)
    {
        var span = data.AsSpan();
        return span.Length >= 8 && span.IndexOf((ReadOnlySpan<byte>)[0, 0, 1]) >= 0;
    }
}
