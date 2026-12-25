using ScreenShare.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform;

/// <summary>共享端采集目标（由 <see cref="Streaming.ShareSettings.ToCaptureTarget"/> 生成）。</summary>
/// <param name="Source">"window"（程序窗口）或 "fullscreen"（整块显示器）。</param>
/// <param name="WindowId">程序窗口标识（<see cref="CapturableWindowInfo.Id"/>），未选择时为 0。</param>
/// <param name="MonitorId">显示器标识（<see cref="CapturableMonitorInfo.Id"/>），未选择时为 0。</param>
/// <param name="MonitorDevice">显示器设备名（<see cref="CapturableMonitorInfo.DeviceName"/>），句柄失效时据此重新匹配。</param>
/// <param name="CaptureApi">Windows 屏幕采集方式 "wgc" / "dxgi"，其他平台忽略。</param>
public sealed record VideoCaptureTarget(string Source, long WindowId, long MonitorId, string MonitorDevice, string CaptureApi)
{
    public bool IsWindow => string.Equals(Source, "window", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 一次共享的视频参数（分辨率预设见 <see cref="Streaming.ResolutionPresets"/>，帧率 15/30/60）。
/// 码率不在这里：由观看端在运行中选择，见 <see cref="IVideoStreamHost.BitrateMbps"/>。
/// </summary>
/// <param name="Codec">本次编码使用的格式（服务端按观众协商；H.265 首选，H.264 备用）。</param>
public sealed record VideoStreamOptions(VideoCaptureTarget Target, string Resolution, int Fps, VideoCodec Codec = VideoCodec.Hevc);

/// <summary>
/// 码率（Mbps）。每次开始共享从 <see cref="Default"/> 起步，观看端在顶栏输入框里实时调整（2.0.27 起）：
/// 输入 <see cref="Auto"/>~<see cref="InputMax"/> 的整数，0 为自动（不设上限，按网络在 1~<see cref="InputMax"/> 之间调整），其他为上限。
/// 网络拥塞时共享端在上限以下按 <see cref="Ladder"/> 逐档自动降低（见 <c>BitrateAdapter</c>）。
/// </summary>
public static class VideoBitrates
{
    public const int Default = 5;

    /// <summary>观众选“自动”（输入 0）：不设上限，共享端按网络在 1~<see cref="InputMax"/> 之间调整。</summary>
    public const int Auto = 0;

    /// <summary>选“自动”时从这个码率起步，网络干净时逐档升高。</summary>
    public const int AutoStart = 5;

    public const int Min = 1;

    /// <summary>输入框允许的最大值。</summary>
    public const int InputMax = 99;

    /// <summary>协议里合法的最大值（2.0.26 的观众可能发 100，按 <see cref="InputMax"/> 处理）。</summary>
    public const int Max = 100;

    /// <summary>宿主顶栏不支持输入框时（主程序 3.0.7 及更早）下拉里的档位，0 为自动。</summary>
    public static IReadOnlyList<int> Options { get; } = [Auto, 2, 5, 8, 12, 16, 20];

    /// <summary>自动码率逐档调整用的阶梯（不超过观众选的上限）。</summary>
    public static IReadOnlyList<int> Ladder { get; } = [1, 2, 3, 4, 5, 6, 8, 10, 12, 16, 20, 25, 30, 40, 50, 60, 80, InputMax];

    /// <summary>实际编码码率是否合法（1~100）。</summary>
    public static bool IsValid(int mbps) => mbps is >= Min and <= Max;

    /// <summary>观众的选择是否合法：0（自动）或 1~100。</summary>
    public static bool IsValidSelection(int mbps) => mbps == Auto || IsValid(mbps);

    /// <summary>输入框里的数（可能带小数或超出范围）换成固定码率：禁止 0，四舍五入截到 <see cref="Min"/>~<see cref="InputMax"/>。</summary>
    public static int NormalizeInput(double mbps) =>
        double.IsFinite(mbps) ? (int)Math.Clamp(Math.Round(mbps), Min, InputMax) : Default;

    /// <summary>选择规范化：四舍五入，截到 0~<see cref="InputMax"/>。</summary>
    public static int NormalizeSelection(double mbps) =>
        double.IsFinite(mbps) ? (int)Math.Clamp(Math.Round(mbps), Auto, InputMax) : Default;

    /// <summary>选择对应的上限：自动为 <see cref="InputMax"/>，超过 <see cref="InputMax"/> 的按 <see cref="InputMax"/>。</summary>
    public static int CapOf(int selection) => selection == Auto ? InputMax : Math.Clamp(selection, Min, InputMax);

    /// <summary>2.0.24 及更早版本只接受的码率。</summary>
    public static IReadOnlyList<int> LegacyOptions { get; } = [2, 4, 8, 12, 16, 20];

    /// <summary>
    /// 换成旧版本接受的码率：不超过 <paramref name="mbps"/> 的最大一档（最低 2）。发给旧版观众（显示用）与旧版共享端（set_bitrate）。
    /// </summary>
    public static int ToLegacy(int mbps)
    {
        int result = LegacyOptions[0];
        foreach (int o in LegacyOptions)
        {
            if (o <= mbps) result = o;
        }
        return result;
    }

    /// <summary>下拉的选项：常用档位，加上当前值（其他观众输入的值不在档位里时），从小到大（自动在最前）。</summary>
    public static List<int> OptionsWith(int current)
    {
        var list = Options.ToList();
        if (IsValid(current) && !list.Contains(current)) list.Add(current);
        list.Sort();
        return list;
    }

    /// <summary>界面与状态行里的写法，如“8 Mbps”；0 为“自动”。</summary>
    public static string Label(int mbps) => mbps == Auto ? Tr("自动", "Auto") : $"{mbps} Mbps";
}

/// <summary>当前在用的编码器。<see cref="Width"/> × <see cref="Height"/> 为实际编码尺寸（即发给观众的 video_config）。</summary>
/// <param name="Name">编码器名（诊断用，如 hevc_vaapi、libx264、“Intel® Quick Sync Video H.265 Encoder MFT”），未知时为 null。</param>
/// <param name="Codec">编码格式。</param>
/// <param name="Software">软件编码（CPU，只有 H.264）：没有可用的硬件编码器时的回退。</param>
/// <param name="Fps">实际编码帧率（软件编码不超过 <see cref="VideoCodecs.SoftwareMaxFps"/>）；0 为与共享设置相同。</param>
public readonly record struct VideoEncoderInfo(
    int Width, int Height, string? Name = null, VideoCodec Codec = VideoCodec.Hevc, bool Software = false, int Fps = 0)
{
    /// <summary>如“H.265 硬件编码”或“H.264 软件编码（CPU 占用较高）”。</summary>
    public string Description => VideoCodecs.EncoderDescriptionOf(Codec, Software);
}

public enum VideoStreamEndReason
{
    /// <summary>共享被停止（取消），或出现无需提示的内部错误。</summary>
    Stopped,

    /// <summary>共享的窗口已关闭（或窗口采集无法开始）：服务端停止共享并通知界面“共享窗口已关闭”。</summary>
    TargetClosed,

    /// <summary>平台无法采集 / 编码（如缺少 ffmpeg、没有 H.265 硬件编码器）：服务端停止共享，界面显示 <see cref="VideoStreamResult.Message"/>。</summary>
    Unavailable
}

public sealed record VideoStreamResult(VideoStreamEndReason Reason, string? Message = null)
{
    public static VideoStreamResult Stopped { get; } = new(VideoStreamEndReason.Stopped);

    public static VideoStreamResult TargetClosed { get; } = new(VideoStreamEndReason.TargetClosed);

    public static VideoStreamResult Unavailable(string message) => new(VideoStreamEndReason.Unavailable, message);
}

/// <summary>
/// <see cref="IVideoStreamer"/> 回调共享端服务（由 <see cref="Streaming.ScreenShareServer"/> 实现）。所有成员线程安全，可在任意线程调用。
/// </summary>
public interface IVideoStreamHost
{
    /// <summary>当前是否有观众；没有观众时应暂停编码（可以停止采集进程以节省资源）。</summary>
    bool HasViewers { get; }

    /// <summary>当前码率（Mbps，<see cref="VideoBitrates.Options"/> 之一）。每次开始共享为 <see cref="VideoBitrates.Default"/>。</summary>
    int BitrateMbps { get; }

    /// <summary>
    /// 观看端改了码率后返回一次 true（读取即清除），此时应按新的 <see cref="BitrateMbps"/> 调整编码器（不得断开观众、不算编码器故障），
    /// 之后强制输出关键帧。创建编码器前也应调用一次以清除之前的标志。
    /// </summary>
    bool ConsumeBitrateChanged();

    /// <summary>
    /// 处理完一次码率变化后回报编码器实际生效的码率（<paramref name="requestedMbps"/> 为处理时读到的 <see cref="BitrateMbps"/>）。
    /// 两者不同（如编码器不支持运行中改码率、按新码率重建也失败而保留了旧编码器）时，服务端把当前码率改回实际值并广播 bitrate_state，
    /// 观众工具栏与共享端状态显示的码率与实际一致；期间又有新的码率请求时忽略（由下一次处理回报）。默认什么也不做。
    /// </summary>
    void ReportEffectiveBitrate(int requestedMbps, int effectiveMbps)
    {
    }

    /// <summary>
    /// 送出一个完整的访问单元（H.265 Annex B，含起始码；关键帧必须带 VPS/SPS/PPS）。
    /// <paramref name="ptsUs"/> 为单调递增的微秒时间戳。服务端负责 UDP 分片（协议见 README）。
    /// </summary>
    void OnEncodedFrame(byte[] annexB, long ptsUs);

    /// <summary>
    /// 编码尺寸变化（含编码器重建）时调用：服务端向全部已握手的观众广播 video_config。
    /// 调用前必须先更新 <see cref="IVideoStreamer.CurrentEncoder"/>，新观众的 welcome 据此填写尺寸。
    /// </summary>
    void BroadcastVideoConfig(int width, int height, int fps);

    /// <summary>
    /// 更新远控与光标坐标换算所需的几何：采集源尺寸与编码输出尺寸（源按 <see cref="ColorConvert.ComputeLetterboxFit"/> 等比居中填黑）。
    /// </summary>
    void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight);

    /// <summary>编码器重建等需要刷新界面状态（共享状态里的编码尺寸 / 码率）时调用。</summary>
    void NotifyStateChanged();
}

/// <summary>
/// 共享端视频管线：采集（不含光标，光标由 <see cref="ICursorSource"/> 单独发送）→ 缩放 / 填黑 → H.265 硬件编码，持续运行到取消或目标关闭。
/// 由 <see cref="IScreenSharePlatform.CreateVideoStreamer"/> 每次开始共享时新建，<see cref="RunAsync"/> 结束后由服务端 Dispose。
/// </summary>
public interface IVideoStreamer : IDisposable
{
    /// <summary>
    /// 运行采集循环。取消时返回 <see cref="VideoStreamEndReason.Stopped"/>；不得因采集 / 编码错误抛异常，而是返回相应结果。
    /// 本机没有可用的 H.265 硬件编码器时返回 <see cref="VideoStreamResult.Unavailable"/>（<see cref="VideoEncoderPolicy.NoHardwareEncoderMessage"/>，可补充原因）。
    /// </summary>
    Task<VideoStreamResult> RunAsync(IVideoStreamHost host, CancellationToken ct);

    /// <summary>尽快输出关键帧（新观众加入、观众丢包后发 pli）。可在任意线程调用，不得阻塞。</summary>
    void RequestKeyFrame();

    /// <summary>当前编码器；还没开始编码时为 null。</summary>
    VideoEncoderInfo? CurrentEncoder { get; }
}

/// <summary>平台无法共享时使用：立即以 <see cref="VideoStreamEndReason.Unavailable"/> 结束。</summary>
public sealed class UnavailableVideoStreamer(string message) : IVideoStreamer
{
    public VideoEncoderInfo? CurrentEncoder => null;

    public Task<VideoStreamResult> RunAsync(IVideoStreamHost host, CancellationToken ct) =>
        Task.FromResult(ct.IsCancellationRequested ? VideoStreamResult.Stopped : VideoStreamResult.Unavailable(message));

    public void RequestKeyFrame()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>编码器约定：硬件编码优先，H.264 可回退到软件编码；编码尺寸被拒绝时的回退尺寸；关键帧请求后的超时。</summary>
public static class VideoEncoderPolicy
{
    /// <summary>没有可用的 H.265 硬件编码器时的提示（平台可在后面补充原因，如缺驱动、缺 ffmpeg）。</summary>
    public static string NoHardwareEncoderMessage => Tr("本机没有可用的 H.265 硬件编码器，无法共享屏幕（仍可观看）。",
        "No H.265 hardware encoder is available on this device, so you can't share your screen (you can still watch).");

    /// <summary>没有 <paramref name="codec"/> 硬件编码器时的提示。</summary>
    public static string NoHardwareEncoderMessageFor(VideoCodec codec) =>
        codec == VideoCodec.Hevc ? NoHardwareEncoderMessage
            : Tr($"本机没有可用的 {VideoCodecs.DisplayName(codec)} 硬件编码器。", $"No {VideoCodecs.DisplayName(codec)} hardware encoder is available on this device.");

    /// <summary><paramref name="codec"/> 的硬件编码器与软件编码器（只有 H.264 有）都不可用时的提示。</summary>
    public static string NoEncoderMessageFor(VideoCodec codec) =>
        codec == VideoCodecs.SoftwareCodec
            ? Tr($"本机没有可用的 {VideoCodecs.DisplayName(codec)} 硬件编码器，软件编码也无法启动。",
                $"No {VideoCodecs.DisplayName(codec)} hardware encoder is available on this device, and software encoding couldn't start either.")
            : NoHardwareEncoderMessageFor(codec);

    /// <summary>H.265 / H.264 硬件编码器与 H.264 软件编码器都不可用时的提示。</summary>
    public static string NoAnyEncoderMessage => Tr("本机没有可用的 H.265 / H.264 硬件编码器，也无法使用 H.264 软件编码，无法共享屏幕（仍可观看）。",
        "No H.265 / H.264 hardware encoder is available on this device and H.264 software encoding can't be used, so you can't share your screen (you can still watch).");

    /// <summary>
    /// 请求关键帧后多久仍没有任何新帧就重建编码器（Unix 重启 ffmpeg 子进程）以产生 IDR，
    /// 例如 macOS avfoundation 在画面静止时不出帧。重建不计入编码器故障。
    /// </summary>
    public static readonly TimeSpan KeyFrameStallTimeout = TimeSpan.FromSeconds(1);

    /// <summary>超过 1920×1200 的编码尺寸被编码器拒绝时，按比例缩到 1920×1200 以内再试（宽高取偶数）。</summary>
    public static (int Width, int Height) FallbackSize(int width, int height)
    {
        double scale = Math.Min(1920.0 / width, 1200.0 / height);
        int w = Math.Max(64, (int)Math.Round(width * scale) & ~1);
        int h = Math.Max(64, (int)Math.Round(height * scale) & ~1);
        return (w, h);
    }

    /// <summary>编码尺寸是否需要尝试 <see cref="FallbackSize"/>。</summary>
    public static bool NeedsFallback(int width, int height) => width > 1920 || height > 1200;
}
