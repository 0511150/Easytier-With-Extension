using System.Diagnostics;
using ScreenShare.Media;
using static EasyTierExt.Contracts.Localization.Lang;
using ScreenShare.Streaming;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// Windows 视频管线：WGC / DXGI 采集到 D3D11 纹理（不含光标）→ 拷到暂存纹理 → BGRA 转 NV12（等比缩放填黑）→ Media Foundation H.265 / H.264 编码。
/// 硬件编码优先；所选格式为 H.264 且没有可用的硬件编码器时改用系统自带的软件编码器（帧率不超过 30fps、尺寸不超过 1920×1080），
/// 本次共享之后都用软件编码。H.265 没有硬件编码器时共享失败并提示。
/// <list type="bullet">
///   <item>观看端改码率：先经 ICodecAPI 实时设置（<see cref="MfVideoEncoder.TrySetBitrate"/>），编码器不支持时按新码率重建；之后强制关键帧。不断开观众、不算故障。</item>
///   <item>关键帧请求（新观众、pli）：<see cref="RequestKeyFrame"/> 只置标志，由采集循环处理；画面静止（DXGI 不出新帧）时重新编码上一帧，让关键帧立即产生。</item>
///   <item>编码器故障时重建，本次共享中故障超过 <see cref="MaxEncoderFaults"/> 次则停止共享。</item>
/// </list>
/// 有观众时把系统定时器精度提到 1ms（timeBeginPeriod），帧间隔与服务端 60Hz 光标采样的节奏才准确；没有观众时释放（<see cref="TimerResolutionHold"/>）。
/// </summary>
public sealed class WindowsVideoStreamer : IVideoStreamer
{
    /// <summary>编码器故障的重建次数上限。</summary>
    private const int MaxEncoderFaults = 3;

    /// <summary>画面静止时重发上一帧的间隔（毫秒）。</summary>
    internal const int StaticRefreshIntervalMs = 1000;

    private string EncoderFaultMessage =>
        Tr($"{VideoCodecs.DisplayName(_options.Codec)} {(_software ? "软件" : "硬件")}编码器多次出错，已停止共享。", $"The {VideoCodecs.DisplayName(_options.Codec)} {(_software ? "software" : "hardware")} encoder failed repeatedly. Sharing has stopped.");

    private readonly VideoStreamOptions _options;
    private volatile MfVideoEncoder? _encoder;
    // 已回退到软件编码（H.264 没有可用的硬件编码器）：本次共享之后不再尝试硬件
    private bool _software;
    private int _keyFrameRequested;
    private int _bitrateUpdates;
    private int _encoderRebuilds;

    public WindowsVideoStreamer(VideoStreamOptions options)
    {
        _options = options;
    }

    public VideoEncoderInfo? CurrentEncoder =>
        _encoder is { } e ? new VideoEncoderInfo(e.Width, e.Height, e.Name, e.Codec, e.IsSoftware, e.Fps) : null;

    /// <summary>经 ICodecAPI 实时改码率成功的次数（诊断用）。</summary>
    public int BitrateUpdates => Volatile.Read(ref _bitrateUpdates);

    /// <summary>因改码率失败或编码器故障而重建编码器的次数（诊断用）。</summary>
    public int EncoderRebuilds => Volatile.Read(ref _encoderRebuilds);

    /// <summary>任意线程调用，只置标志；采集循环在下一轮（最多一个帧间隔）强制关键帧。</summary>
    public void RequestKeyFrame() => Interlocked.Exchange(ref _keyFrameRequested, 1);

    public async Task<VideoStreamResult> RunAsync(IVideoStreamHost host, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return VideoStreamResult.Stopped;

        // 没有所选格式的硬件编码器就不必建采集：直接提示（H.264 可回退到软件编码，继续）
        var codec = _options.Codec;
        bool softwareAllowed = codec == VideoCodecs.SoftwareCodec;
        var encoders = MfVideoEncoder.EnumerateHardwareEncoders(codec);
        if (encoders.Count == 0)
        {
            if (!softwareAllowed)
            {
                return VideoStreamResult.Unavailable(WindowsMediaCapabilities.EncoderUnavailableMessage(codec, WindowsMediaCapabilities.NoEncoderReason));
            }
            _software = true;
        }

        var device = CreateCaptureDevice();
        if (device is null)
        {
            return VideoStreamResult.Unavailable(Tr("无法创建 Direct3D 11 设备，无法采集屏幕。请更新显卡驱动后重试。", "Could not create a Direct3D 11 device, so the screen cannot be captured. Update the GPU driver and try again."));
        }
        var context = device.ImmediateContext;
        // 只在有观众时持有 1ms 定时器精度（服务端光标采样线程同样只在有观众时工作）
        using var timerResolution = new TimerResolutionHold(1);

        var target = _options.Target;
        // 实际编码帧率：软件编码不超过 30fps（随编码器更新）
        int fps = _options.Fps;
        IScreenCapturer? capturer = null;
        ID3D11Texture2D? staging = null;
        MfVideoEncoder? encoder = null;
        bool notifyTargetClosed = false;
        string? unavailable = null;
        bool isWindowMode = target.IsWindow;
        int srcW = 0, srcH = 0, targetW = 0, targetH = 0, dstW = 0, dstH = 0;

        // 按当前码率（重新）创建编码器：先建新的再释放旧的（显卡编码会话不够时释放旧的再试一次）；
        // 成功后更新编码尺寸、几何与填黑，编码尺寸变了且 broadcast 为 true 时通知观众。
        // keepOldOnFailure：只为改码率而重建时，建不出新编码器就保留旧的（码率不变）继续共享，不断开观众。
        bool RebuildEncoder(bool broadcast, bool keepOldOnFailure = false)
        {
            var old = encoder;
            // 旧编码器还在时先不回退软件：硬件建不出来可能只是编码会话不够，释放旧的再试（这次才允许回退）
            var created = CreateEncoder(host, targetW, targetH, allowSoftware: old is null || _software);
            if (created is null && old is not null)
            {
                if (keepOldOnFailure) return true;
                encoder = null;
                _encoder = null;
                old.Dispose();
                old = null;
                created = CreateEncoder(host, targetW, targetH, allowSoftware: true);
            }
            if (created is null)
            {
                encoder = null;
                _encoder = null;
                return false;
            }
            if (old is not null)
            {
                // 新编码器已就绪：旧编码器放后台释放，避免 COM / 事件线程退出阻塞采集循环造成换码率卡顿
                var toDispose = old;
                _ = Task.Run(() => { try { toDispose.Dispose(); } catch { } });
            }
            encoder = created;
            _encoder = created;
            bool sizeChanged = created.Width != dstW || created.Height != dstH || created.Fps != fps;
            dstW = created.Width;
            dstH = created.Height;
            fps = created.Fps;
            host.UpdateGeometry(srcW, srcH, dstW, dstH);
            ColorConvert.FillNv12Black(created.Nv12Buffer, dstW, dstH);
            if (sizeChanged && broadcast) host.BroadcastVideoConfig(dstW, dstH, fps);
            return true;
        }

        try
        {
            if (isWindowMode)
            {
                try
                {
                    if (target.WindowId == 0) return VideoStreamResult.TargetClosed;
                    capturer = new WgcScreenCapturer(device, new IntPtr(target.WindowId));
                }
                catch
                {
                    notifyTargetClosed = true;
                    return VideoStreamResult.TargetClosed;
                }
            }
            else
            {
                try
                {
                    capturer = target.CaptureApi == "dxgi"
                        ? new DxgiScreenCapturer(device, target.MonitorDevice)
                        : new WgcScreenCapturer(device, targetMonitorHandle: new IntPtr(target.MonitorId));
                }
                catch
                {
                    capturer = new DxgiScreenCapturer(device, target.MonitorDevice);
                }
            }

            srcW = Math.Max(2, capturer.Width);
            srcH = Math.Max(2, capturer.Height);
            (targetW, targetH) = ResolutionPresets.ResolveTargetSize(srcW, srcH, _options.Resolution, isWindowMode);

            host.ConsumeBitrateChanged();
            int encoderFaults = 0;
            if (!RebuildEncoder(broadcast: false))
            {
                unavailable = softwareAllowed
                    ? VideoEncoderPolicy.NoEncoderMessageFor(codec)
                    : WindowsMediaCapabilities.EncoderUnavailableMessage(codec, string.Format(WindowsMediaCapabilities.EncoderInitFailedReason, encoders[0]));
                return VideoStreamResult.Unavailable(unavailable);
            }

            staging = CreateStagingTexture(device, srcW, srcH);
            Streaming.ShareLog.Write($"开始采集：{capturer.GetType().Name} {srcW}x{srcH} → {encoder!.Width}x{encoder.Height}@{fps} {encoder.Description}");
            bool hasCapturedFrame = false;
            long lastPtsHns = 0;
            long NextVideoPtsHns()
            {
                // 与音频（ScreenShareServer.OnOpusAudioPacket）共用 Stopwatch.GetElapsedTime(0) 单调时钟：
                // 1. 画面静止或帧率低于设定 fps 时视频时间戳不再慢于真实时间，彻底消除音画渐进漂移；
                // 2. 观看端 FrameAssembler.SampleOneWayDelay 不再因虚假时间差误判拥塞而无限降码率。
                long nowHns = Stopwatch.GetElapsedTime(0).Ticks;
                if (nowHns <= lastPtsHns) nowHns = lastPtsHns + 10_000;
                lastPtsHns = nowHns;
                return nowHns;
            }
            long lastEncodeTick = Environment.TickCount64;

            while (!ct.IsCancellationRequested)
            {
                if (capturer.IsTargetClosed)
                {
                    notifyTargetClosed = true;
                    break;
                }

                var startTick = Environment.TickCount64;
                int frameIntervalMs = Math.Max(10, 1000 / Math.Max(1, fps));
                long frameDurationHns = 10_000_000L / Math.Max(1, fps);
                if (!host.HasViewers)
                {
                    timerResolution.Set(false);
                    await Task.Delay(50, ct);
                    continue;
                }
                timerResolution.Set(true);

                // 以下检查不依赖新画面：画面静止（DXGI 不出帧）时改码率、故障与关键帧请求也能及时处理
                bool repeatLastFrame = false;
                if (host.ConsumeBitrateChanged())
                {
                    int mbps = CurrentBitrate(host);
                    bool applied = mbps == encoder!.BitrateMbps;
                    if (!applied && encoder.TrySetBitrate(mbps))
                    {
                        applied = true;
                        Interlocked.Increment(ref _bitrateUpdates);
                    }
                    if (!applied)
                    {
                        // 编码器不支持运行中改码率：按新码率重建（新编码器自带 IDR）；建不出来时保留旧编码器继续共享
                        Interlocked.Increment(ref _encoderRebuilds);
                        RebuildEncoder(broadcast: true, keepOldOnFailure: true);
                        encoder!.RequestKeyFrame(force: true);
                        repeatLastFrame = true;
                    }
                    // 保留了旧编码器时实际码率仍是旧值：回报给服务端，观众与状态行显示实际码率
                    host.ReportEffectiveBitrate(mbps, encoder!.BitrateMbps);
                    host.NotifyStateChanged();
                }

                if (encoder!.IsFaulted)
                {
                    if (++encoderFaults > MaxEncoderFaults)
                    {
                        unavailable = EncoderFaultMessage;
                        break;
                    }
                    Interlocked.Increment(ref _encoderRebuilds);
                    if (!RebuildEncoder(broadcast: true))
                    {
                        unavailable = WindowsMediaCapabilities.EncoderUnavailableMessage(codec, null);
                        break;
                    }
                    host.NotifyStateChanged();
                    repeatLastFrame = true;
                }

                if (Interlocked.Exchange(ref _keyFrameRequested, 0) != 0)
                {
                    encoder!.RequestKeyFrame();
                    repeatLastFrame = true;
                }

                // 画面长时间静止（DXGI 不出新帧）：每秒重发一次上一帧，码流不中断，观众丢了关键帧也能及时发现并重新请求
                if (Environment.TickCount64 - lastEncodeTick >= StaticRefreshIntervalMs)
                {
                    repeatLastFrame = true;
                }

                if (capturer.TryAcquireFrame(out var gpuTex) && gpuTex is not null)
                {
                    int curSrcW = Math.Max(2, capturer.Width);
                    int curSrcH = Math.Max(2, capturer.Height);
                    if (curSrcW != srcW || curSrcH != srcH)
                    {
                        srcW = curSrcW;
                        srcH = curSrcH;
                        staging.Dispose();
                        staging = CreateStagingTexture(device, srcW, srcH);

                        var (nextW, nextH) = ResolutionPresets.ResolveTargetSize(srcW, srcH, _options.Resolution, isWindowMode);
                        if (nextW != targetW || nextH != targetH)
                        {
                            targetW = nextW;
                            targetH = nextH;
                            if (!RebuildEncoder(broadcast: true))
                            {
                                unavailable = WindowsMediaCapabilities.EncoderUnavailableMessage(codec, null);
                                break;
                            }
                            host.NotifyStateChanged();
                        }
                        else
                        {
                            // 编码尺寸不变、源尺寸变了：黑边位置变化，重新填黑
                            host.UpdateGeometry(srcW, srcH, dstW, dstH);
                            ColorConvert.FillNv12Black(encoder!.Nv12Buffer, dstW, dstH);
                        }
                    }

                    context.CopyResource(staging, gpuTex);
                    hasCapturedFrame = true;
                    ConvertStagingToNv12(context, staging, srcW, srcH, encoder!.Nv12Buffer, dstW, dstH);
                    encoder.EncodeNv12(NextVideoPtsHns(), frameDurationHns);
                    lastEncodeTick = Environment.TickCount64;
                }
                else if (repeatLastFrame && hasCapturedFrame)
                {
                    // 画面静止：暂存纹理里还是上一帧，重新编码一次，关键帧 / 新码率立即生效
                    ConvertStagingToNv12(context, staging, srcW, srcH, encoder!.Nv12Buffer, dstW, dstH);
                    encoder.EncodeNv12(NextVideoPtsHns(), frameDurationHns);
                    lastEncodeTick = Environment.TickCount64;
                }

                int elapsed = (int)(Environment.TickCount64 - startTick);
                int sleep = frameIntervalMs - elapsed;
                if (sleep > 1)
                {
                    await Task.Delay(sleep, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Streaming.ShareLog.Write($"采集 / 编码出错：{ex.GetType().Name} {ex.Message}");
            if (isWindowMode)
            {
                notifyTargetClosed = true;
            }
            else
            {
                unavailable ??= Tr($"屏幕采集出错，已停止共享：{ex.Message}", $"Screen capture failed. Sharing has stopped: {ex.Message}");
            }
        }
        finally
        {
            _encoder = null;
            encoder?.Dispose();
            staging?.Dispose();
            capturer?.Dispose();
            context.Dispose();
            device.Dispose();
        }

        if (ct.IsCancellationRequested) return VideoStreamResult.Stopped;
        if (unavailable is not null) return VideoStreamResult.Unavailable(unavailable);
        return notifyTargetClosed ? VideoStreamResult.TargetClosed : VideoStreamResult.Stopped;
    }

    /// <summary>采集用 D3D11 设备：优先带视频支持，个别驱动不支持时退回普通设备（采集与暂存不需要视频支持）。失败返回 null。</summary>
    private static ID3D11Device? CreateCaptureDevice()
    {
        try
        {
            if (D3D11.D3D11CreateDevice(
                    null, DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    [FeatureLevel.Level_11_0],
                    out ID3D11Device? device).Success && device is not null)
            {
                return device;
            }
            if (D3D11.D3D11CreateDevice(
                    null, DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0],
                    out device).Success && device is not null)
            {
                return device;
            }
        }
        catch
        {
        }
        return null;
    }

    private static int CurrentBitrate(IVideoStreamHost host) =>
        VideoBitrates.IsValid(host.BitrateMbps) ? host.BitrateMbps : VideoBitrates.Default;

    private static ID3D11Texture2D CreateStagingTexture(ID3D11Device device, int width, int height) =>
        device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read
        });

    /// <summary>
    /// 按当前码率创建所选格式（H.265 / H.264）的编码器：先试硬件编码器（尺寸被拒绝时按 <see cref="VideoEncoderPolicy.FallbackSize"/> 再试）；
    /// H.264 的硬件编码器都不可用时改用软件编码器（尺寸 / 帧率按 <see cref="VideoCodecs.SoftwareSize"/> / <see cref="VideoCodecs.SoftwareFps"/> 限制），
    /// 之后本次共享一直用软件编码。没有可用的返回 null。
    /// </summary>
    private MfVideoEncoder? CreateEncoder(IVideoStreamHost host, int dstW, int dstH, bool allowSoftware)
    {
        void OnOutput(byte[] data, long ptsHns) => host.OnEncodedFrame(data, ptsHns / 10);

        int bitrate = CurrentBitrate(host);
        MfVideoEncoder? encoder = null;
        if (!_software)
        {
            encoder = MfVideoEncoder.TryCreate(dstW, dstH, _options.Fps, bitrate, OnOutput, _options.Codec);
            if (encoder is null && VideoEncoderPolicy.NeedsFallback(dstW, dstH))
            {
                var (fbW, fbH) = VideoEncoderPolicy.FallbackSize(dstW, dstH);
                encoder = MfVideoEncoder.TryCreate(fbW, fbH, _options.Fps, bitrate, OnOutput, _options.Codec);
            }
            if (encoder is not null || !allowSoftware || _options.Codec != VideoCodecs.SoftwareCodec) return encoder;
        }

        var (swW, swH) = VideoCodecs.SoftwareSize(dstW, dstH);
        encoder = MfVideoEncoder.TryCreateSoftware(swW, swH, VideoCodecs.SoftwareFps(_options.Fps), bitrate, OnOutput);
        if (encoder is not null) _software = true;
        return encoder;
    }

    private static unsafe void ConvertStagingToNv12(
        ID3D11DeviceContext context,
        ID3D11Texture2D staging,
        int srcW,
        int srcH,
        byte[] nv12Out,
        int dstW,
        int dstH)
    {
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            ColorConvert.BgraToNv12((byte*)mapped.DataPointer, (int)mapped.RowPitch, srcW, srcH, nv12Out, dstW, dstH);
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    public void Dispose()
    {
        // 资源在 RunAsync 结束时释放；这里只防止调用方在运行前 Dispose 时留下编码器
        var encoder = _encoder;
        _encoder = null;
        encoder?.Dispose();
    }
}
