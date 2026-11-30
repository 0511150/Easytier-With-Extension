using System.Globalization;
using ScreenShare.Media;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// 一种 ffmpeg H.265 / H.264 编码器的参数模板：硬件编码器，或 H.264 的软件编码器（libx264 / libopenh264，只在没有可用硬件编码器时使用）。
/// </summary>
/// <param name="Name">ffmpeg 编码器名（-c:v），如 hevc_vaapi、hevc_nvenc、hevc_videotoolbox。</param>
/// <param name="GlobalArgs">放在输入之前的参数（如 VAAPI 的 <c>-vaapi_device /dev/dri/renderD128</c>）。</param>
/// <param name="PixelFormat">缩放滤镜输出的像素格式（format 滤镜），硬件编码器多为 nv12。</param>
/// <param name="UploadFilter">追加在滤镜链末尾的上传滤镜（VAAPI 为 hwupload），不需要时为 null。</param>
/// <param name="CodecArgs">-c:v 之后的编码器私有参数（码率、GOP、B 帧由构建器统一添加，不要放在这里）。</param>
public sealed record FfmpegEncoderProfile(
    string Name,
    IReadOnlyList<string> GlobalArgs,
    string PixelFormat,
    string? UploadFilter,
    IReadOnlyList<string> CodecArgs)
{
    /// <summary>编码器输出的格式：名称以 <c>h264_</c> 开头或为 H.264 软件编码器时为 H.264，其余按 H.265。</summary>
    public VideoCodec Codec => FfmpegEncoderProfiles.CodecOfName(Name);

    /// <summary>软件编码器（libx264 / libopenh264）。</summary>
    public bool IsSoftware => FfmpegEncoderProfiles.IsSoftwareName(Name);
}

/// <summary>常见 H.265 / H.264 硬件编码器的低延迟参数模板。平台实现按偏好顺序选取，可用 <c>with</c> 改写个别参数。</summary>
public static class FfmpegEncoderProfiles
{
    /// <summary>默认 VAAPI 渲染节点。</summary>
    public const string DefaultVaapiDevice = "/dev/dri/renderD128";

    /// <summary>
    /// NVIDIA NVENC（ffmpeg 4.3+ 的 p1–p7 预设与 -tune；更早的 ffmpeg 由 <see cref="CodecArgsFor"/> 换成旧预设）。
    /// </summary>
    public static FfmpegEncoderProfile Nvenc { get; } = new(
        "hevc_nvenc", [], "yuv420p", null,
        ["-preset", "p1", "-tune", "ull", "-zerolatency", "1", "-delay", "0", "-rc", "cbr", "-forced-idr", "1"]);

    /// <summary>NVENC H.264（与 <see cref="Nvenc"/> 同一套低延迟参数，档次 high）。</summary>
    public static FfmpegEncoderProfile H264Nvenc { get; } = new(
        "h264_nvenc", [], "yuv420p", null,
        ["-preset", "p1", "-tune", "ull", "-zerolatency", "1", "-delay", "0", "-rc", "cbr", "-forced-idr", "1", "-profile:v", "high"]);

    /// <summary>NVENC 的 p1–p7 预设与 -tune 从这个 ffmpeg 版本（接入 NVENC SDK 10）开始提供。</summary>
    public static readonly Version NvencNewPresetsVersion = new(4, 3);

    /// <summary>
    /// 按 ffmpeg 版本调整编码器私有参数（纯函数）。NVENC 的 p1–p7 预设与 <c>-tune</c> 是 ffmpeg 4.3 才加的，
    /// 4.2 及更早版本（如 Ubuntu 20.04 的 4.2、Debian 10 的 4.1）无法解析 <c>-preset p1</c>，试编码直接失败，
    /// 界面会误报“没有 H.265 硬件编码器”。低于 4.3 时换成对应的旧预设（<see cref="LegacyNvencPreset"/>）并去掉 <c>-tune</c>；
    /// 其他编码器、4.3 及以上、版本未知（git 快照，按新版本处理）时原样返回。
    /// </summary>
    public static IReadOnlyList<string> CodecArgsFor(FfmpegEncoderProfile encoder, Version? ffmpegVersion)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        var args = encoder.CodecArgs;
        if (ffmpegVersion is null || ffmpegVersion >= NvencNewPresetsVersion ||
            !encoder.Name.EndsWith("_nvenc", StringComparison.Ordinal))
        {
            return args;
        }

        string? tune = null;
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "-tune") tune = args[i + 1];
        }

        var result = new List<string>(args.Count);
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "-tune" && i + 1 < args.Count)
            {
                i++;
                continue;
            }
            result.Add(args[i]);
            if (args[i] == "-preset" && i + 1 < args.Count)
            {
                result.Add(LegacyNvencPreset(args[++i], tune));
            }
        }
        return result;
    }

    /// <summary>
    /// ffmpeg 4.3 之前的 NVENC 预设（纯函数）：p1–p7 配低延迟调优（ull / ll）时 p1–p4 → llhp、p5–p7 → llhq；
    /// 其他调优时 p1–p3 → fast、p4 → medium、p5–p7 → slow。不是 p1–p7 的名称（旧版本本来就认识）原样返回。
    /// </summary>
    public static string LegacyNvencPreset(string preset, string? tune)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (preset.Length != 2 || preset[0] != 'p' || preset[1] < '1' || preset[1] > '7')
        {
            return preset;
        }
        int level = preset[1] - '0';
        bool lowLatency = tune is "ull" or "ll";
        if (lowLatency)
        {
            return level <= 4 ? "llhp" : "llhq";
        }
        return level <= 3 ? "fast" : level == 4 ? "medium" : "slow";
    }

    /// <summary>VAAPI（Intel / AMD），<paramref name="device"/> 为渲染节点。</summary>
    public static FfmpegEncoderProfile Vaapi(string device = DefaultVaapiDevice) => new(
        "hevc_vaapi", ["-vaapi_device", device], "nv12", "hwupload",
        ["-rc_mode", "CBR"]);

    /// <summary>VAAPI H.264（Intel / AMD），档次 high。</summary>
    public static FfmpegEncoderProfile H264Vaapi(string device = DefaultVaapiDevice) => new(
        "h264_vaapi", ["-vaapi_device", device], "nv12", "hwupload",
        ["-rc_mode", "CBR", "-profile:v", "high"]);

    /// <summary>Intel Quick Sync。</summary>
    public static FfmpegEncoderProfile Qsv { get; } = new(
        "hevc_qsv", [], "nv12", null,
        ["-preset", "veryfast", "-async_depth", "1", "-look_ahead", "0"]);

    /// <summary>Intel Quick Sync H.264，档次 high。</summary>
    public static FfmpegEncoderProfile H264Qsv { get; } = new(
        "h264_qsv", [], "nv12", null,
        ["-preset", "veryfast", "-async_depth", "1", "-look_ahead", "0", "-profile:v", "high"]);

    /// <summary>macOS VideoToolbox：<c>-allow_sw 0</c> 禁止退回软件编码。</summary>
    public static FfmpegEncoderProfile VideoToolbox { get; } = new(
        "hevc_videotoolbox", [], "nv12", null,
        ["-realtime", "1", "-allow_sw", "0"]);

    /// <summary>macOS VideoToolbox H.264：<c>-allow_sw 0</c> 禁止退回软件编码，档次 high。</summary>
    public static FfmpegEncoderProfile H264VideoToolbox { get; } = new(
        "h264_videotoolbox", [], "nv12", null,
        ["-realtime", "1", "-allow_sw", "0", "-profile:v", "high"]);

    /// <summary>
    /// H.264 软件编码器 libx264（首选）：最快预设与零延迟调优（无前瞻、无 B 帧、逐帧输出）；码率、GOP、B 帧与硬件模板一样由构建器统一添加。
    /// </summary>
    public static FfmpegEncoderProfile Libx264 { get; } = new(
        "libx264", [], "yuv420p", null,
        ["-preset", "ultrafast", "-tune", "zerolatency"]);

    /// <summary>H.264 软件编码器 libopenh264（没有 libx264 时的备选，Cisco OpenH264，默认档次 Constrained Baseline）。</summary>
    public static FfmpegEncoderProfile Libopenh264 { get; } = new(
        "libopenh264", [], "yuv420p", null, []);

    /// <summary>H.264 软件编码器的偏好顺序（只在硬件编码器都不可用时使用）。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> SoftwareH264 { get; } = [Libx264, Libopenh264];

    /// <summary>是否为 H.264 软件编码器名（libx264 / libopenh264）。</summary>
    public static bool IsSoftwareName(string name) => name is "libx264" or "libopenh264";

    /// <summary>该 ffmpeg 编译进来的 H.264 软件编码器（按偏好顺序）。</summary>
    public static IReadOnlyList<FfmpegEncoderProfile> SoftwareH264Available(FfmpegInfo ffmpeg) =>
        [.. SoftwareH264.Where(p => ffmpeg.HasEncoder(p.Name))];

    /// <summary>编码器名对应的输出格式：<c>h264_</c> 开头或 H.264 软件编码器为 H.264，其余为 H.265。</summary>
    public static VideoCodec CodecOfName(string name) =>
        name.StartsWith("h264_", StringComparison.Ordinal) || IsSoftwareName(name) ? VideoCodec.H264 : VideoCodec.Hevc;

    /// <summary>ffmpeg 裸码流封装名（-f）：hevc / h264。</summary>
    public static string FormatName(VideoCodec codec) => codec == VideoCodec.H264 ? "h264" : "hevc";

    /// <summary>ffmpeg 解码器名（-c:v 输入侧 / -decoders 列表）：hevc / h264。</summary>
    public static string DecoderName(VideoCodec codec) => FormatName(codec);

    /// <summary>某格式、某后端（nvenc / vaapi / qsv / videotoolbox）的编码器名，如 <c>h264_nvenc</c>。</summary>
    public static string EncoderName(VideoCodec codec, string backend) => FormatName(codec) + "_" + backend;

    /// <summary>按编码器名取模板；未知名称按通用参数处理（yuv420p、无私有参数）。</summary>
    public static FfmpegEncoderProfile ForName(string name, string? vaapiDevice = null) => name switch
    {
        "hevc_nvenc" => Nvenc,
        "hevc_vaapi" => Vaapi(vaapiDevice ?? DefaultVaapiDevice),
        "hevc_qsv" => Qsv,
        "hevc_videotoolbox" => VideoToolbox,
        "h264_nvenc" => H264Nvenc,
        "h264_vaapi" => H264Vaapi(vaapiDevice ?? DefaultVaapiDevice),
        "h264_qsv" => H264Qsv,
        "h264_videotoolbox" => H264VideoToolbox,
        "libx264" => Libx264,
        "libopenh264" => Libopenh264,
        _ => new FfmpegEncoderProfile(name, [], "yuv420p", null, [])
    };
}

/// <summary>
/// 一种 H.265 / H.264 硬件解码方式。解码时强制输出硬件帧（<c>-hwaccel_output_format</c>），再用 <c>hwdownload</c> 取回内存：
/// 硬件解码初始化失败时 ffmpeg 会退回软件解码，而软件帧过不了 hwdownload，进程随即出错退出——从而杜绝 ffmpeg 层面的静默软解。
/// 例外（macOS）：ffmpeg 为 H.265 创建 VideoToolbox 会话时只“启用”（EnableHardwareAcceleratedVideoDecoder）而不是“要求”硬件解码，
/// 硬件不支持当前分辨率 / 档次时 VideoToolbox 可能在内部改用自己的软件解码器，输出的仍是 videotoolbox_vld 帧，hwdownload 拦不住；
/// 那里唯一的前置判断是 VTIsHardwareDecodeSupported('hvc1')（只看编码类型）。
/// </summary>
/// <param name="Name">诊断用名称，如 <c>vaapi:/dev/dri/renderD128</c>、<c>cuda</c>、<c>videotoolbox</c>。</param>
/// <param name="Args">输入之前的硬件加速参数（不含 -hwaccel_output_format），如 <c>-hwaccel vaapi -hwaccel_device /dev/dri/renderD128</c>。</param>
/// <param name="HardwareFormat">-hwaccel_output_format 的值：vaapi / cuda / videotoolbox_vld。</param>
/// <param name="DownloadFormat">hwdownload 之后的像素格式（8 位 H.265 Main / H.264 High 为 nv12）。</param>
/// <remarks>
/// <see cref="Software"/> 是例外：H.264 硬件解码不可用时的软件解码（ffmpeg 自带的 h264 解码器，不加 -hwaccel / hwdownload），
/// 只用于 H.264，<see cref="IsSoftware"/> 为 true。
/// </remarks>
public sealed record FfmpegHardwareDecoder(string Name, IReadOnlyList<string> Args, string HardwareFormat, string DownloadFormat = "nv12")
{
    /// <summary>H.264 软件解码（没有硬件加速参数与硬件帧格式）。</summary>
    public static FfmpegHardwareDecoder Software { get; } = new("software", [], string.Empty);

    /// <summary>软件解码：没有硬件帧格式。</summary>
    public bool IsSoftware => string.IsNullOrEmpty(HardwareFormat);
}

/// <summary>编码命令的输入：平台给出的采集设备参数与尺寸，以及本次共享的参数。</summary>
/// <param name="InputArgs">采集输入参数（含 -i），如 <c>-f x11grab -framerate 30 -video_size 1920x1080 -i :0.0+0,0</c>。</param>
/// <param name="SourceWidth">采集画面宽（物理像素）。</param>
/// <param name="SourceHeight">采集画面高。</param>
/// <param name="OutputWidth">编码尺寸（<see cref="Streaming.ResolutionPresets.ResolveTargetSize"/>），源等比缩放后居中填黑。</param>
/// <param name="KeyFrameIntervalSeconds">关键帧间隔：ffmpeg 子进程无法在运行中按请求插入关键帧，靠固定间隔保证新观众 / 丢包后尽快恢复。</param>
/// <param name="FfmpegVersion">用于选择 -fps_mode（5.1+）或 -vsync，以及 NVENC 的新旧预设（<see cref="FfmpegEncoderProfiles.CodecArgsFor"/>）；未知时按新版本处理。</param>
/// <param name="InputFilter">缩放之前的前置滤镜（如 crop），见 <see cref="FfmpegCaptureInput.InputFilter"/>。</param>
public sealed record FfmpegEncodeRequest(
    FfmpegEncoderProfile Encoder,
    IReadOnlyList<string> InputArgs,
    int SourceWidth,
    int SourceHeight,
    int OutputWidth,
    int OutputHeight,
    int Fps,
    int BitrateMbps,
    double KeyFrameIntervalSeconds,
    Version? FfmpegVersion,
    string? InputFilter = null);

/// <summary>ffmpeg 命令行构建（纯函数）。所有命令都带 -nostdin 与 -loglevel error，标准错误只用于失败提示。</summary>
public static class FfmpegArgs
{
    public static readonly IReadOnlyList<string> CommonPrefix = ["-hide_banner", "-loglevel", "error", "-nostdin"];

    /// <summary>
    /// 采集 + 编码：<c>[全局] [采集输入] -vf scale,pad,format[,hwupload] [fps 模式] -c:v … -b:v … -g … -bf 0 -flush_packets 1 -f hevc pipe:1</c>。
    /// 输出为 H.265 / H.264 Annex B 裸码流（-f hevc / h264，按编码器）；码率写在命令行里，运行中改码率需要重启子进程（见 <see cref="FfmpegVideoStreamer"/>）；缩放与填黑和 Windows 版 <see cref="ColorConvert.ComputeLetterboxFit"/> 完全一致，远控坐标换算因此相同。
    /// </summary>
    public static List<string> BuildEncode(FfmpegEncodeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var encoder = request.Encoder;
        int fps = Math.Clamp(request.Fps, 1, 240);
        int bitrateKbps = Math.Max(250, request.BitrateMbps * 1000);
        int gop = Math.Max(1, (int)Math.Round(fps * Math.Max(0.25, request.KeyFrameIntervalSeconds)));

        var args = new List<string>(CommonPrefix);
        args.AddRange(encoder.GlobalArgs);
        args.AddRange(request.InputArgs);
        args.AddRange(["-an", "-sn", "-dn"]);
        args.Add("-vf");
        string scale = BuildScaleFilter(request.SourceWidth, request.SourceHeight, request.OutputWidth, request.OutputHeight, encoder.PixelFormat, encoder.UploadFilter);
        args.Add(string.IsNullOrWhiteSpace(request.InputFilter) ? scale : request.InputFilter.Trim().TrimEnd(',') + "," + scale);
        args.AddRange(PassthroughFrameArgs(request.FfmpegVersion));
        args.AddRange(["-c:v", encoder.Name]);
        args.AddRange(FfmpegEncoderProfiles.CodecArgsFor(encoder, request.FfmpegVersion));
        args.AddRange([
            "-b:v", Kbps(bitrateKbps),
            "-maxrate", Kbps(bitrateKbps),
            "-bufsize", Kbps(Math.Max(250, bitrateKbps / 2)),
            "-g", gop.ToString(CultureInfo.InvariantCulture),
            "-bf", "0",
            "-force_key_frames", "expr:gte(t,n_forced*" + FormatSeconds(request.KeyFrameIntervalSeconds) + ")",
            "-flush_packets", "1",
            "-f", FfmpegEncoderProfiles.FormatName(encoder.Codec),
            "pipe:1"
        ]);
        return args;
    }

    /// <summary>
    /// 等比缩放到 <see cref="ColorConvert.ComputeLetterboxFit"/> 的尺寸、居中填黑、转像素格式：
    /// <c>scale=fitW:fitH:flags=bilinear,pad=W:H:padX:padY:black,format=yuv420p[,hwupload]</c>（无需填黑时省略 pad）。
    /// </summary>
    public static string BuildScaleFilter(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight, string pixelFormat, string? uploadFilter = null)
    {
        outputWidth = Math.Max(2, outputWidth & ~1);
        outputHeight = Math.Max(2, outputHeight & ~1);
        var (padX, padY, fitW, fitH) = ColorConvert.ComputeLetterboxFit(sourceWidth, sourceHeight, outputWidth, outputHeight);
        var parts = new List<string> { $"scale={fitW}:{fitH}:flags=bilinear" };
        if (fitW != outputWidth || fitH != outputHeight)
        {
            parts.Add($"pad={outputWidth}:{outputHeight}:{padX}:{padY}:black");
        }
        parts.Add($"format={pixelFormat}");
        if (!string.IsNullOrWhiteSpace(uploadFilter))
        {
            parts.Add(uploadFilter);
        }
        return string.Join(',', parts);
    }

    /// <summary>
    /// 解码：标准输入读 Annex B，标准输出写固定尺寸 BGRA 裸帧（每帧 W×H×4 字节）。实时码流下逐帧输出（不等下一帧）需要同时满足：
    /// <list type="bullet">
    ///   <item>输入端 <c>-flags low_delay</c>：关闭解码器的帧级多线程（否则缓冲与线程数相同的帧）；
    ///   极小 probesize / analyzeduration 让第一帧尽快输出。</item>
    ///   <item>输出端 <c>-c:v rawvideo -threads 1</c>：较新的 ffmpeg 里 rawvideo“编码器”也支持帧级多线程，
    ///   默认线程数下总会压住一帧，直到下一帧到达才输出。</item>
    ///   <item>写入端在每个访问单元之后补一个访问单元分隔符（见 <see cref="FfmpegVideoDecoder"/>）：
    ///   裸码流解析器看到下一个访问单元的开头才会交出当前帧。</item>
    /// </list>
    /// 注意不能加 -fflags nobuffer：裸 H.265 / H.264 输入下它会丢掉探测阶段读到的数据，ffmpeg 8 上甚至一帧都解不出。
    /// <para>
    /// 只用硬件解码：<c>[硬件加速参数] -hwaccel_output_format &lt;硬件格式&gt;</c> 强制解码器输出硬件帧，滤镜链以
    /// <c>hwdownload,format=nv12</c> 开头取回内存再缩放、转 BGRA。硬件解码不可用时 ffmpeg 退回软件解码，软件帧过不了 hwdownload，
    /// 进程出错退出（观看端判定解码器故障），不会静默软解。macOS 的 VideoToolbox 内部软件回退除外（见 <see cref="FfmpegHardwareDecoder"/>）。
    /// <paramref name="codec"/> 选择输入封装（-f hevc / h264）；硬件加速参数与 H.265 相同。
    /// </para>
    /// <para>
    /// H.264 软件解码（<see cref="FfmpegHardwareDecoder.Software"/>，只在硬件解码不可用时使用）：不加 -hwaccel 与 hwdownload，
    /// 滤镜链直接缩放、转 BGRA（<see cref="BuildSoftwareScaleFilter"/>），输出与硬件解码相同。
    /// </para>
    /// </summary>
    public static List<string> BuildDecode(int outputWidth, int outputHeight, FfmpegHardwareDecoder hardware, Version? ffmpegVersion, VideoCodec codec = VideoCodec.Hevc)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        var args = new List<string>(CommonPrefix)
        {
            "-flags", "low_delay",
            "-probesize", "32",
            "-analyzeduration", "0"
        };
        if (!hardware.IsSoftware)
        {
            args.AddRange(hardware.Args);
            args.AddRange(["-hwaccel_output_format", hardware.HardwareFormat]);
        }
        args.AddRange([
            "-f", FfmpegEncoderProfiles.FormatName(codec),
            "-i", "pipe:0",
            "-an", "-sn", "-dn",
            "-vf", hardware.IsSoftware
                ? BuildSoftwareScaleFilter(outputWidth, outputHeight)
                : BuildHardwareDownloadFilter(outputWidth, outputHeight, hardware.DownloadFormat)
        ]);
        args.AddRange(PassthroughFrameArgs(ffmpegVersion));
        args.AddRange(["-c:v", "rawvideo", "-threads", "1", "-flush_packets", "1", "-f", "rawvideo", "pipe:1"]);
        return args;
    }

    /// <summary>硬件帧取回内存后缩放并转 BGRA：<c>hwdownload,format=nv12,scale=W:H:flags=bilinear,format=bgra</c>。</summary>
    public static string BuildHardwareDownloadFilter(int outputWidth, int outputHeight, string downloadFormat = "nv12") =>
        $"hwdownload,format={(string.IsNullOrWhiteSpace(downloadFormat) ? "nv12" : downloadFormat)}," +
        $"scale={Math.Max(2, outputWidth)}:{Math.Max(2, outputHeight)}:flags=bilinear,format=bgra";

    /// <summary>软件解码帧（已在内存）缩放并转 BGRA：<c>scale=W:H:flags=bilinear,format=bgra</c>。</summary>
    public static string BuildSoftwareScaleFilter(int outputWidth, int outputHeight) =>
        $"scale={Math.Max(2, outputWidth)}:{Math.Max(2, outputHeight)}:flags=bilinear,format=bgra";

    /// <summary>单帧截图（缩略图）：输出 <paramref name="width"/>×<paramref name="height"/> 的 BGRA，等比缩放居中填黑。</summary>
    public static List<string> BuildSnapshot(IReadOnlyList<string> inputArgs, int width, int height)
    {
        width = Math.Max(2, width);
        height = Math.Max(2, height);
        var args = new List<string>(CommonPrefix);
        args.AddRange(inputArgs);
        args.AddRange([
            "-frames:v", "1",
            "-an", "-sn", "-dn",
            "-vf", $"scale={width}:{height}:force_original_aspect_ratio=decrease:flags=area,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:black,format=bgra",
            "-f", "rawvideo",
            "pipe:1"
        ]);
        return args;
    }

    /// <summary>系统声音采集：平台给出输入设备参数，输出 s16le 48 kHz 立体声到标准输出。</summary>
    public static List<string> BuildPcmCapture(IReadOnlyList<string> inputArgs)
    {
        var args = new List<string>(CommonPrefix);
        args.AddRange(inputArgs);
        args.AddRange([
            "-vn", "-sn", "-dn",
            "-ac", OpusAudioFormat.Channels.ToString(CultureInfo.InvariantCulture),
            "-ar", OpusAudioFormat.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "s16le",
            "-flush_packets", "1",
            "pipe:1"
        ]);
        return args;
    }

    /// <summary>声音播放：标准输入读 s16le 48 kHz 立体声，平台给出输出设备参数（如 <c>-f pulse default</c>）。</summary>
    public static List<string> BuildPcmPlayback(IReadOnlyList<string> outputArgs)
    {
        var args = new List<string>(CommonPrefix)
        {
            "-probesize", "32",
            "-f", "s16le",
            "-ar", OpusAudioFormat.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-ac", OpusAudioFormat.Channels.ToString(CultureInfo.InvariantCulture),
            "-i", "pipe:0"
        };
        args.AddRange(outputArgs);
        return args;
    }

    /// <summary>逐帧原样输出、不补帧不丢帧：ffmpeg 5.1 起为 -fps_mode passthrough，更早版本为 -vsync passthrough。</summary>
    public static IReadOnlyList<string> PassthroughFrameArgs(Version? ffmpegVersion) =>
        ffmpegVersion is not null && ffmpegVersion < new Version(5, 1)
            ? ["-vsync", "passthrough"]
            : ["-fps_mode", "passthrough"];

    private static string Kbps(int kbps) => kbps.ToString(CultureInfo.InvariantCulture) + "k";

    private static string FormatSeconds(double seconds) =>
        Math.Max(0.25, seconds).ToString("0.###", CultureInfo.InvariantCulture);
}
