using System.Diagnostics;
using ScreenShare.Media;
using ScreenShare.Streaming;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Unix;

/// <summary>ffmpeg 采集输入：平台给出的设备参数（含 -i）与采集画面尺寸（物理像素）。</summary>
/// <param name="InputArgs">采集输入参数（含 -i），如 <c>-f x11grab -framerate 30 -draw_mouse 0 -video_size 1920x1080 -i :0.0+0,0</c>。采集一律不含光标。</param>
/// <param name="SourceWidth">经 <paramref name="InputFilter"/> 处理后的画面宽（物理像素），缩放与远控 / 光标换算以此为准。</param>
/// <param name="SourceHeight">经 <paramref name="InputFilter"/> 处理后的画面高。</param>
/// <param name="InputFilter">可选的前置滤镜，放在缩放之前，如只能整屏采集的设备用 <c>crop=W:H:X:Y</c> 裁出窗口区域；不需要时为 null。</param>
/// <param name="StallTimeout">
/// 编码进程输出过画面后，多久没有新帧就判定为卡死并换下一个编码器；null 为默认 5 秒。
/// 画面静止时不出帧的采集设备应给更长的时间（或在 <paramref name="InputArgs"/> 里让设备按固定帧率输出）。
/// </param>
public sealed record FfmpegCaptureInput(
    IReadOnlyList<string> InputArgs,
    int SourceWidth,
    int SourceHeight,
    string? InputFilter = null,
    TimeSpan? StallTimeout = null);

/// <summary>
/// <see cref="IFfmpegCaptureBackend.CreateCaptureInput"/> 的结果：成功时 <see cref="Input"/> 非空；
/// 目标窗口已不存在时 <see cref="TargetClosed"/>；其他无法采集的情况给出中文原因 <see cref="Error"/>（界面直接显示）。
/// </summary>
public sealed record FfmpegCaptureInputResult(FfmpegCaptureInput? Input, string? Error = null, bool TargetClosed = false)
{
    public static FfmpegCaptureInputResult Success(FfmpegCaptureInput input) => new(input);

    public static FfmpegCaptureInputResult Failure(string error) => new(null, error);

    public static FfmpegCaptureInputResult Closed { get; } = new(null, null, true);
}

/// <summary>
/// 平台采集后端（Linux：x11grab；macOS：avfoundation）。<see cref="FfmpegVideoStreamer"/> 负责编码器选择、进程管理与码流切分，
/// 平台只需给出采集参数、目标尺寸与 H.265 硬件编码器偏好。所有方法不得抛异常。
/// </summary>
public interface IFfmpegCaptureBackend
{
    /// <summary>为采集目标生成 ffmpeg 输入参数（<paramref name="fps"/> 为目标帧率，设备支持时应按此采集；采集不含光标）。</summary>
    FfmpegCaptureInputResult CreateCaptureInput(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg);

    /// <summary>采集目标当前的位置与尺寸（物理像素）；窗口已关闭或无法获取时返回 null。尺寸变化时会重启采集。</summary>
    ScreenRect? GetTargetBounds(VideoCaptureTarget target);

    /// <summary>目标窗口是否已关闭（屏幕采集返回 false）。</summary>
    bool IsTargetClosed(VideoCaptureTarget target);

    /// <summary>
    /// H.265 硬件编码器偏好（按顺序尝试，ffmpeg 未编译进来的会被跳过），如 Linux <c>[hevc_vaapi, hevc_nvenc, hevc_qsv]</c>、
    /// macOS <c>[hevc_videotoolbox]</c>。没有可用硬件编码器时返回空列表（共享失败并提示，不用软件编码）。
    /// </summary>
    IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg);

    /// <summary>
    /// 指定格式的硬件编码器偏好。默认：H.265 取 <see cref="GetHardwareEncoders(FfmpegInfo)"/>，其他格式没有。
    /// 平台实现应覆盖本成员以提供 H.264 编码器（如 Linux <c>[h264_vaapi, h264_nvenc, h264_qsv]</c>、macOS <c>[h264_videotoolbox]</c>）。
    /// </summary>
    IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg, VideoCodec codec) =>
        codec == VideoCodec.Hevc ? GetHardwareEncoders(ffmpeg) : [];

    /// <summary>
    /// 没有可用的 H.265 硬件编码器时补充在 <see cref="VideoEncoderPolicy.NoHardwareEncoderMessage"/> 之后的原因
    /// （如“未找到 VAAPI 渲染节点，请安装显卡驱动”）；没有补充时返回 null。
    /// </summary>
    string? DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg) => null;

    /// <summary>指定格式没有可用硬件编码器时补充的原因。默认：H.265 取 <see cref="DescribeMissingHardwareEncoder(FfmpegInfo)"/>，其他格式没有。</summary>
    string? DescribeMissingHardwareEncoder(FfmpegInfo ffmpeg, VideoCodec codec) =>
        codec == VideoCodec.Hevc ? DescribeMissingHardwareEncoder(ffmpeg) : null;
}

/// <summary>
/// 基于 ffmpeg 子进程的共享端视频管线（Linux / macOS 共用）：
/// 有观众时启动“采集 + 缩放填黑 + 编码（H.265 或 H.264，按 <see cref="VideoStreamOptions.Codec"/>）”进程，编码器故障时换下一个编码器，采集尺寸变化时重启；没有观众时停止进程。
/// 硬件编码器优先；H.264 的硬件编码器都不可用时改用软件编码器（libx264 / libopenh264，帧率不超过 30fps、尺寸不超过 1920×1080）。
/// <list type="bullet">
///   <item>码率：观看端改码率后（<see cref="IVideoStreamHost.ConsumeBitrateChanged"/>）重启编码子进程，新进程从 IDR 开始；不计入编码器失败、不断开观众。</item>
///   <item>关键帧：ffmpeg 子进程无法按请求插入关键帧，平时每 <see cref="KeyFrameIntervalSeconds"/> 秒一个关键帧；
///   请求关键帧后 <see cref="VideoEncoderPolicy.KeyFrameStallTimeout"/> 内没有输出任何新帧（如 avfoundation 静止画面不出帧）时重启编码子进程以产生 IDR。</item>
///   <item>这类非故障重启（码率、关键帧、采集尺寸变化）后新进程起不来时，先用同一编码器重试（<see cref="SoftRestartAttempts"/> 次），不立刻计入编码器失败。</item>
/// </list>
/// </summary>
public sealed class FfmpegVideoStreamer : IVideoStreamer
{
    /// <summary>关键帧间隔（秒）。</summary>
    public const double KeyFrameIntervalSeconds = 1.0;

    /// <summary>非故障重启（码率 / 关键帧 / 采集尺寸）后新进程起不来时，同一编码器最多尝试的次数（含最后一次按首次启动处理的尝试）。</summary>
    public const int SoftRestartAttempts = 3;

    /// <summary>非故障重启的重试间隔。</summary>
    public static readonly TimeSpan SoftRestartRetryDelay = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan BoundsPollInterval = TimeSpan.FromSeconds(1);

    private readonly FfmpegToolchain _toolchain;
    private readonly IFfmpegCaptureBackend _backend;
    private readonly VideoStreamOptions _options;
    private readonly HashSet<string> _failedEncoders = new(StringComparer.Ordinal);
    private readonly object _encoderLock = new();
    private FfmpegVideoEncoder? _encoder;
    // 待处理的关键帧请求时刻（Stopwatch 时间戳），0 表示没有
    private long _keyFrameRequestedAt;
    private int _encoderStarts;
    private int _bitrateRestarts;
    private int _keyFrameRestarts;
    private int _softRestartRetries;
    private bool _disposed;

    public FfmpegVideoStreamer(FfmpegToolchain toolchain, IFfmpegCaptureBackend backend, VideoStreamOptions options)
    {
        _toolchain = toolchain;
        _backend = backend;
        _options = options;
    }

    public VideoEncoderInfo? CurrentEncoder
    {
        get
        {
            lock (_encoderLock)
            {
                return _encoder?.Info;
            }
        }
    }

    /// <summary>成功启动的编码子进程数（诊断 / 测试用）。</summary>
    public int EncoderStarts => Volatile.Read(ref _encoderStarts);

    /// <summary>因码率变化重启编码子进程的次数（诊断 / 测试用）。</summary>
    public int BitrateRestarts => Volatile.Read(ref _bitrateRestarts);

    /// <summary>因关键帧请求后迟迟没有新帧而重启编码子进程的次数（诊断 / 测试用）。</summary>
    public int KeyFrameRestarts => Volatile.Read(ref _keyFrameRestarts);

    /// <summary>非故障重启后新进程起不来、用同一编码器重试的次数（诊断 / 测试用）。</summary>
    public int SoftRestartRetries => Volatile.Read(ref _softRestartRetries);

    /// <summary>
    /// 记下关键帧请求：周期关键帧保证 1 秒内恢复；若请求后 1 秒内没有任何新帧，运行循环会重启编码子进程。可在任意线程调用。
    /// </summary>
    public void RequestKeyFrame()
    {
        long now = Stopwatch.GetTimestamp();
        Interlocked.CompareExchange(ref _keyFrameRequestedAt, now == 0 ? 1 : now, 0);
    }

    public async Task<VideoStreamResult> RunAsync(IVideoStreamHost host, CancellationToken ct)
    {
        var ffmpeg = _toolchain.Get();
        if (ffmpeg is null)
        {
            return VideoStreamResult.Unavailable(UnixDependencyHints.FfmpegMissing(OperatingSystem.IsMacOS()));
        }

        var target = _options.Target;
        int fps = ShareSettings.NormalizeFps(_options.Fps);
        ScreenRect? lastBounds = null;
        DateTime nextBoundsPoll = DateTime.MinValue;
        // 非故障重启时正在用的编码器：重启时先重试它，失败不立刻计入编码器失败
        string? softRestartProfile = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_backend.IsTargetClosed(target))
                {
                    return VideoStreamResult.TargetClosed;
                }

                if (!host.HasViewers)
                {
                    StopEncoder();
                    Interlocked.Exchange(ref _keyFrameRequestedAt, 0);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    continue;
                }

                var encoder = CurrentEncoderInstance();
                bool restart = false;
                bool faulted = false;

                if (encoder is not null && encoder.IsFaulted)
                {
                    // 运行中的编码器故障：换下一个硬件编码器
                    _failedEncoders.Add(encoder.Profile.Name);
                    restart = true;
                    faulted = true;
                }

                if (encoder is not null && host.ConsumeBitrateChanged() && !faulted)
                {
                    // 观看端改了码率：重启子进程（新进程从 IDR 开始），不算故障
                    restart = true;
                    Interlocked.Increment(ref _bitrateRestarts);
                }

                if (encoder is not null && !restart && ShouldRestartForKeyFrame(encoder))
                {
                    restart = true;
                    Interlocked.Increment(ref _keyFrameRestarts);
                }

                if (encoder is not null && DateTime.UtcNow >= nextBoundsPoll)
                {
                    nextBoundsPoll = DateTime.UtcNow + BoundsPollInterval;
                    var bounds = _backend.GetTargetBounds(target);
                    if (bounds is null && target.IsWindow)
                    {
                        return VideoStreamResult.TargetClosed;
                    }
                    if (bounds is { } b && lastBounds is { } lb && (b.Width != lb.Width || b.Height != lb.Height))
                    {
                        restart = true;
                    }
                    if (bounds is not null) lastBounds = bounds;
                }

                if (restart)
                {
                    // 码率 / 关键帧 / 采集尺寸引起的重启不是编码器故障：新进程起不来时先用同一编码器重试（见 StartEncoderAsync）
                    if (!faulted) softRestartProfile = encoder!.Profile.Name;
                    StopEncoder();
                    encoder = null;
                }

                if (encoder is null)
                {
                    // 新进程总是从带参数集的 IDR 开始：之前的码率标志与关键帧请求都已满足
                    host.ConsumeBitrateChanged();
                    Interlocked.Exchange(ref _keyFrameRequestedAt, 0);
                    string? retryProfile = softRestartProfile;
                    softRestartProfile = null;
                    var result = await StartEncoderAsync(host, ffmpeg, target, fps, retryProfile, ct).ConfigureAwait(false);
                    if (result is not null)
                    {
                        return result;
                    }
                    lastBounds = _backend.GetTargetBounds(target) ?? lastBounds;
                    nextBoundsPoll = DateTime.UtcNow + BoundsPollInterval;
                    host.NotifyStateChanged();
                }

                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            return target.IsWindow ? VideoStreamResult.TargetClosed : VideoStreamResult.Stopped;
        }
        finally
        {
            StopEncoder();
        }

        return VideoStreamResult.Stopped;
    }

    /// <summary>
    /// 有待处理的关键帧请求时：请求之后已经输出过新帧（周期关键帧会在 1 秒内到达）就清除请求；
    /// 超过 <see cref="VideoEncoderPolicy.KeyFrameStallTimeout"/> 仍没有任何新帧则返回 true（应重启以产生 IDR）。
    /// </summary>
    private bool ShouldRestartForKeyFrame(FfmpegVideoEncoder encoder)
    {
        long requested = Interlocked.Read(ref _keyFrameRequestedAt);
        if (requested == 0) return false;
        var decision = KeyFramePolicy.Evaluate(requested, encoder.LastOutputTimestamp, Stopwatch.GetTimestamp(), VideoEncoderPolicy.KeyFrameStallTimeout);
        if (decision == KeyFrameDecision.Wait) return false;
        Interlocked.CompareExchange(ref _keyFrameRequestedAt, 0, requested);
        return decision == KeyFrameDecision.Restart;
    }

    /// <summary>
    /// 启动编码子进程。<paramref name="retryProfile"/> 为非故障重启（码率 / 关键帧 / 采集尺寸）前正在用的编码器：
    /// 新进程起不来时先隔 <see cref="SoftRestartRetryDelay"/> 用同一编码器重试，不计入编码器失败（上一个进程可能还没完全释放设备，
    /// 或采集设备一时没有出帧）；共 <see cref="SoftRestartAttempts"/> 次仍失败，才按首次启动处理（计入失败、换下一个编码器）。
    /// 成功返回 null；否则返回结束原因（窗口关闭 / 不可用）。
    /// </summary>
    private async Task<VideoStreamResult?> StartEncoderAsync(
        IVideoStreamHost host,
        FfmpegInfo ffmpeg,
        VideoCaptureTarget target,
        int fps,
        string? retryProfile,
        CancellationToken ct)
    {
        int attempts = retryProfile is null ? 1 : SoftRestartAttempts;
        for (int attempt = 1; ; attempt++)
        {
            bool lastAttempt = attempt >= attempts;
            var result = await TryStartEncoderAsync(host, ffmpeg, target, fps, lastAttempt ? null : retryProfile, ct).ConfigureAwait(false);
            if (result is null || result.Reason == VideoStreamEndReason.TargetClosed || lastAttempt)
            {
                return result;
            }
            Interlocked.Increment(ref _softRestartRetries);
            await Task.Delay(SoftRestartRetryDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 依次尝试 <see cref="VideoStreamOptions.Codec"/> 格式的硬件编码器，直到某个进程输出第一帧。成功返回 null；否则返回结束原因（窗口关闭 / 不可用）。
    /// <paramref name="onlyProfile"/> 不为 null 时只试这一个编码器，失败也不计入编码器失败（非故障重启的重试）。
    /// 每次启动前先登记为当前编码器并广播 video_config，保证观众先拿到新尺寸再收到新码流的第一个关键帧。
    /// </summary>
    private async Task<VideoStreamResult?> TryStartEncoderAsync(
        IVideoStreamHost host,
        FfmpegInfo ffmpeg,
        VideoCaptureTarget target,
        int fps,
        string? onlyProfile,
        CancellationToken ct)
    {
        int inputFps = fps;
        var inputResult = _backend.CreateCaptureInput(target, inputFps, ffmpeg);
        if (inputResult.TargetClosed)
        {
            return VideoStreamResult.TargetClosed;
        }
        if (inputResult.Input is not { } input)
        {
            return VideoStreamResult.Unavailable(inputResult.Error ?? Tr("无法开始采集。", "Can't start capture."));
        }

        string? lastError = null;
        var candidates = CandidateProfiles(ffmpeg).ToList();
        bool countFailures = true;
        if (onlyProfile is not null && candidates.FirstOrDefault(p => p.Name == onlyProfile) is { } retry)
        {
            candidates = [retry];
            countFailures = false;
        }

        foreach (var profile in candidates)
        {
            // 软件编码限 30fps：采集也按这个帧率重新生成参数（逐帧原样编码，采集帧率即编码帧率）
            int profileFps = profile.IsSoftware ? VideoCodecs.SoftwareFps(fps) : fps;
            if (profileFps != inputFps)
            {
                var again = _backend.CreateCaptureInput(target, profileFps, ffmpeg);
                if (again.TargetClosed) return VideoStreamResult.TargetClosed;
                if (again.Input is not { } nextInput)
                {
                    lastError = again.Error ?? lastError;
                    continue;
                }
                input = nextInput;
                inputFps = profileFps;
            }

            int srcW = Math.Max(2, input.SourceWidth);
            int srcH = Math.Max(2, input.SourceHeight);
            var (dstW, dstH) = ResolutionPresets.ResolveTargetSize(srcW, srcH, _options.Resolution, target.IsWindow);
            var sizes = new List<(int W, int H)>();
            if (profile.IsSoftware)
            {
                // 软件编码尺寸不超过 1920×1080
                sizes.Add(VideoCodecs.SoftwareSize(dstW, dstH));
            }
            else
            {
                sizes.Add((dstW, dstH));
                if (VideoEncoderPolicy.NeedsFallback(dstW, dstH))
                {
                    sizes.Add(VideoEncoderPolicy.FallbackSize(dstW, dstH));
                }
            }

            foreach (var (w, h) in sizes)
            {
                ct.ThrowIfCancellationRequested();
                int bitrate = VideoBitrates.IsValid(host.BitrateMbps) ? host.BitrateMbps : VideoBitrates.Default;
                var args = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
                    profile, input.InputArgs, srcW, srcH, w, h, profileFps, bitrate,
                    KeyFrameIntervalSeconds, ffmpeg.Version, input.InputFilter));
                var encoder = new FfmpegVideoEncoder(ffmpeg.Path, args, profile, w, h,
                    (unit, ptsUs) => host.OnEncodedFrame(unit.Data, ptsUs),
                    stallTimeout: input.StallTimeout, fps: profileFps);

                lock (_encoderLock)
                {
                    _encoder = encoder;
                }
                host.UpdateGeometry(srcW, srcH, w, h);
                host.BroadcastVideoConfig(w, h, profileFps);

                try
                {
                    encoder.Start();
                }
                catch (Exception ex)
                {
                    StopEncoder();
                    lastError = ex.Message;
                    break;
                }

                // 等第一帧或失败：参数不被接受、设备不可用的 ffmpeg 通常在一两秒内退出
                while (encoder.FramesOutput == 0 && !encoder.IsFaulted)
                {
                    await Task.Delay(20, ct).ConfigureAwait(false);
                }
                if (encoder.FramesOutput > 0)
                {
                    Interlocked.Increment(ref _encoderStarts);
                    return null;
                }

                lastError = encoder.FaultReason ?? lastError;
                StopEncoder();
                if (_backend.IsTargetClosed(target))
                {
                    return VideoStreamResult.TargetClosed;
                }
            }
            if (countFailures) _failedEncoders.Add(profile.Name);
        }

        bool triedSoftware = candidates.Any(p => p.IsSoftware);
        string message = triedSoftware
            ? VideoEncoderPolicy.NoEncoderMessageFor(_options.Codec)
            : VideoEncoderPolicy.NoHardwareEncoderMessageFor(_options.Codec);
        string? detail = null;
        try
        {
            detail = _backend.DescribeMissingHardwareEncoder(ffmpeg, _options.Codec);
        }
        catch
        {
        }
        if (!string.IsNullOrWhiteSpace(detail))
        {
            message += detail;
        }
        if (_options.Codec == VideoCodecs.SoftwareCodec && FfmpegEncoderProfiles.SoftwareH264Available(ffmpeg).Count == 0)
        {
            message += UnixDependencyHints.SoftwareEncoderHint;
        }
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            message += $"ffmpeg：{lastError}";
        }
        return VideoStreamResult.Unavailable(message);
    }

    /// <summary>
    /// 要尝试的编码器（只含 <see cref="VideoStreamOptions.Codec"/> 格式；跳过 ffmpeg 没有的与本次共享中失败过的）：先硬件编码器；
    /// H.264 再接软件编码器（libx264、libopenh264），只有硬件编码器都失败或没有时才会轮到。
    /// </summary>
    internal IEnumerable<FfmpegEncoderProfile> CandidateProfiles(FfmpegInfo ffmpeg)
    {
        IReadOnlyList<FfmpegEncoderProfile> profiles;
        try
        {
            profiles = _backend.GetHardwareEncoders(ffmpeg, _options.Codec);
        }
        catch
        {
            profiles = [];
        }
        if (_options.Codec == VideoCodecs.SoftwareCodec)
        {
            profiles = [.. profiles.Where(p => !p.IsSoftware), .. FfmpegEncoderProfiles.SoftwareH264];
        }
        foreach (var profile in profiles)
        {
            if (profile.Codec != _options.Codec || _failedEncoders.Contains(profile.Name) || !ffmpeg.HasEncoder(profile.Name)) continue;
            yield return profile;
        }
    }

    private FfmpegVideoEncoder? CurrentEncoderInstance()
    {
        lock (_encoderLock)
        {
            return _encoder;
        }
    }

    private void StopEncoder()
    {
        FfmpegVideoEncoder? encoder;
        lock (_encoderLock)
        {
            encoder = _encoder;
            _encoder = null;
        }
        encoder?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopEncoder();
    }
}

/// <summary><see cref="KeyFramePolicy.Evaluate"/> 的结果。</summary>
public enum KeyFrameDecision
{
    /// <summary>还在等（请求后不到超时，且还没有新帧）。</summary>
    Wait,

    /// <summary>请求之后已经有新帧输出：周期关键帧会很快到达，请求已满足。</summary>
    Satisfied,

    /// <summary>请求后超时仍没有任何新帧：重启编码子进程以产生 IDR。</summary>
    Restart
}

/// <summary>关键帧请求的处理规则（纯函数，时间均为 <see cref="Stopwatch.GetTimestamp"/>）。</summary>
public static class KeyFramePolicy
{
    public static KeyFrameDecision Evaluate(long requestedAt, long lastOutputAt, long now, TimeSpan timeout)
    {
        if (lastOutputAt > requestedAt) return KeyFrameDecision.Satisfied;
        return Stopwatch.GetElapsedTime(requestedAt, now) >= timeout ? KeyFrameDecision.Restart : KeyFrameDecision.Wait;
    }
}
