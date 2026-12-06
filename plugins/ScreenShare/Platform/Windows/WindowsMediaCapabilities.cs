using ScreenShare.Media;
using static EasyTierExt.Contracts.Localization.Lang;
using ScreenShare.Streaming;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// 一项能力的探测结果；不支持时 <see cref="Reason"/> 说明原因（中文，可直接显示）。
/// <see cref="Software"/> 为 true 表示硬件不可用、只能用 H.264 软件编解码（此时 <see cref="Reason"/> 为硬件不可用的原因）。
/// </summary>
public readonly record struct MediaProbeResult(bool Supported, string? Reason, bool Software = false)
{
    public static MediaProbeResult Ok { get; } = new(true, null);

    public static MediaProbeResult Fail(string reason) => new(false, reason);

    /// <summary>硬件不可用（<paramref name="hardwareReason"/>），但 H.264 软件编解码可用。</summary>
    public static MediaProbeResult SoftwareOnly(string? hardwareReason) => new(true, hardwareReason, Software: true);
}

/// <summary>
/// Windows 的 H.265 / H.264 编解码能力：能否共享取决于有没有可用的 HEVC / H.264 硬件编码器 MFT（H.264 都不行时回退到系统自带的
/// Microsoft H.264 软件编码器），能否观看取决于显卡的 D3D11 解码配置与系统解码器能否接受 D3D11 设备（H.264 都不行时回退到软件解码）。
/// 探测成功后在进程内缓存（避免每次进入页面都占用显卡编码会话），失败的结果下次重新探测
/// （用户装好驱动 / HEVC 视频扩展后重新进入页面即可生效）。
/// </summary>
public static class WindowsMediaCapabilities
{
    /// <summary>DXVA 解码配置 D3D11_DECODER_PROFILE_HEVC_VLD_MAIN（d3d11.h）。</summary>
    public static readonly Guid HevcMainDecoderProfile = new("5B11D51B-2F4C-4452-BCC3-09F2A1160CC0");

    /// <summary>DXVA 解码配置 D3D11_DECODER_PROFILE_H264_VLD_NOFGT（d3d11.h，H.264 High 及以下的通用配置）。</summary>
    public static readonly Guid H264DecoderProfile = new("1B81BE68-A0C7-11D3-B984-00C04F2E73C5");

    public static string NoEncoderReason => Tr("未找到显卡的 H.265 硬件编码器，请确认显卡支持 H.265 编码并已安装显卡驱动。", "No H.265 hardware encoder found on the GPU. Make sure the GPU supports H.265 encoding and its driver is installed.");
    public static string EncoderInitFailedReason => Tr("显卡的 H.265 硬件编码器（{0}）无法启动，请更新显卡驱动后重试。", "The GPU's H.265 hardware encoder ({0}) failed to start. Update the GPU driver and try again.");
    public static string NoVideoDeviceReason => Tr("无法创建支持视频解码的 Direct3D 11 设备，请更新显卡驱动。", "Could not create a Direct3D 11 device that supports video decoding. Update the GPU driver.");
    public static string NoHevcProfileReason => Tr("显卡不支持 H.265（HEVC Main）硬件解码。", "The GPU does not support H.265 (HEVC Main) hardware decoding.");
    public static string NoHevcDecoderReason => Tr("系统的 H.265 解码器不可用，请在 Microsoft Store 安装“HEVC 视频扩展”后重试。", "The system H.265 decoder is unavailable. Install \"HEVC Video Extensions\" from the Microsoft Store and try again.");

    public static string NoH264EncoderReason => Tr("未找到显卡的 H.264 硬件编码器，请确认显卡支持 H.264 编码并已安装显卡驱动。", "No H.264 hardware encoder found on the GPU. Make sure the GPU supports H.264 encoding and its driver is installed.");
    public static string H264EncoderInitFailedReason => Tr("显卡的 H.264 硬件编码器（{0}）无法启动，请更新显卡驱动后重试。", "The GPU's H.264 hardware encoder ({0}) failed to start. Update the GPU driver and try again.");
    public static string NoH264ProfileReason => Tr("显卡不支持 H.264 硬件解码。", "The GPU does not support H.264 hardware decoding.");
    public static string NoH264DecoderReason => Tr("系统的 H.264 解码器不可用。", "The system H.264 decoder is unavailable.");

    /// <summary>只能用 H.264 共享时的提示标题。</summary>
    public static string H264ShareNoticeTitle => Tr("将使用 H.264 共享", "Sharing with H.264");

    public static string H264ShareNoticeMessage => Tr("本机没有可用的 H.265 硬件编码器，共享时使用 H.264（同码率下画质略低）。", "This device has no usable H.265 hardware encoder, so sharing uses H.264 (slightly lower quality at the same bitrate).");

    /// <summary>只能用 H.264 观看时的提示标题。</summary>
    public static string H264ViewNoticeTitle => Tr("将使用 H.264 观看", "Watching with H.264");

    public static string H264ViewNoticeMessage => Tr("本机不能硬解 H.265，共享端会为你切换到 H.264（同码率下画质略低）。", "This device cannot hardware-decode H.265, so the sharer will switch to H.264 for you (slightly lower quality at the same bitrate).");

    public static string H264ViewNoticeInstallSuffix => Tr("在 Microsoft Store 安装“HEVC 视频扩展”后即可使用 H.265。", "Install \"HEVC Video Extensions\" from the Microsoft Store to use H.265.");

    /// <summary>只能用 H.264 软件编码共享时的提示标题。</summary>
    public static string SoftwareShareNoticeTitle => Tr("将使用 H.264 软件编码共享", "Sharing with H.264 software encoding");

    public static string SoftwareShareNoticeMessage => Tr("本机没有可用的 H.265 / H.264 硬件编码器，共享时使用 H.264 软件编码（CPU 占用较高）。", "This device has no usable H.265 / H.264 hardware encoder, so sharing uses H.264 software encoding (high CPU usage).");

    /// <summary>只能用 H.264 软件解码观看时的提示标题。</summary>
    public static string SoftwareViewNoticeTitle => Tr("将使用 H.264 软件解码观看", "Watching with H.264 software decoding");

    public static string SoftwareViewNoticeMessage => Tr("本机不支持 H.265 / H.264 硬件解码，观看时使用 H.264 软件解码（CPU 占用较高）。", "This device does not support H.265 / H.264 hardware decoding, so viewing uses H.264 software decoding (high CPU usage).");

    public static string NoSoftwareEncoderReason => Tr("系统的 H.264 软件编码器也无法启动。", "The system H.264 software encoder cannot start either.");

    public static string NoSoftwareDecoderReason => Tr("系统的 H.264 软件解码器也不可用。", "The system H.264 software decoder is unavailable either.");

    /// <summary>H.265 / H.264 硬件解码与 H.264 软件解码都不可用时的开头（后接各自原因）。</summary>
    public static string NoAnyDecoderMessage => Streaming.ScreenShareProtocol.NoDecoderMessage;

    /// <summary>码流分辨率超出显卡 H.265 硬解上限时观看端断开的提示（{0} × {1} 为码流尺寸）。</summary>
    public static string DecoderSizeUnsupportedMessage => Tr("显卡的 H.265 硬件解码不支持 {0}x{1} 的画面，已断开。请让共享端选择较低的分辨率后重新观看。", "The GPU's H.265 hardware decoding does not support {0}x{1} video, so you were disconnected. Ask the sharer to choose a lower resolution, then watch again.");

    /// <summary>H.264 版本的 <see cref="DecoderSizeUnsupportedMessage"/>。</summary>
    public static string H264DecoderSizeUnsupportedMessage => Tr("显卡的 H.264 硬件解码不支持 {0}x{1} 的画面，已断开。请让共享端选择较低的分辨率后重新观看。", "The GPU's H.264 hardware decoding does not support {0}x{1} video, so you were disconnected. Ask the sharer to choose a lower resolution, then watch again.");

    public static string DecoderSizeUnsupportedMessageFor(VideoCodec codec) =>
        codec == VideoCodec.H264 ? H264DecoderSizeUnsupportedMessage : DecoderSizeUnsupportedMessage;

    /// <summary>指定格式的 DXVA 解码配置。</summary>
    public static Guid DecoderProfileOf(VideoCodec codec) => codec == VideoCodec.H264 ? H264DecoderProfile : HevcMainDecoderProfile;

    private static volatile bool _encoderConfirmed;
    private static volatile bool _decoderConfirmed;
    private static volatile bool _h264EncoderConfirmed;
    private static volatile bool _h264DecoderConfirmed;
    private static volatile bool _softwareEncoderConfirmed;
    private static volatile bool _softwareDecoderConfirmed;

    /// <summary>
    /// 能否共享：枚举 HEVC 硬件编码器 MFT（没有就不必再试），首次还会实际创建一个 640×360 的编码器确认能启动。不抛异常。
    /// </summary>
    public static MediaProbeResult ProbeHevcEncoder() => ProbeEncoder(VideoCodec.Hevc);

    /// <summary>H.264 版本的 <see cref="ProbeHevcEncoder"/>；硬件编码器都不可用时再试软件编码器（<see cref="ProbeH264SoftwareEncoder"/>）。</summary>
    public static MediaProbeResult ProbeH264Encoder()
    {
        var hardware = ProbeEncoder(VideoCodec.H264);
        if (hardware.Supported) return hardware;
        return ProbeH264SoftwareEncoder().Supported
            ? MediaProbeResult.SoftwareOnly(hardware.Reason)
            : MediaProbeResult.Fail((hardware.Reason ?? NoH264EncoderReason) + NoSoftwareEncoderReason);
    }

    /// <summary>系统自带的 Microsoft H.264 软件编码器能否启动（实际创建一个 640×360 的编码器，成功后缓存）。不抛异常。</summary>
    public static MediaProbeResult ProbeH264SoftwareEncoder()
    {
        if (_softwareEncoderConfirmed) return MediaProbeResult.Ok;
        try
        {
            using var encoder = MfVideoEncoder.TryCreateSoftware(640, 360, 30, VideoBitrates.Default, static (_, _) => { });
            if (encoder is null) return MediaProbeResult.Fail(NoSoftwareEncoderReason);
            _softwareEncoderConfirmed = true;
            return MediaProbeResult.Ok;
        }
        catch
        {
            return MediaProbeResult.Fail(NoSoftwareEncoderReason);
        }
    }

    /// <summary>系统自带的 Microsoft H.264 解码器能否以软件模式创建（成功后缓存）。不抛异常。</summary>
    public static MediaProbeResult ProbeH264SoftwareDecoder()
    {
        if (_softwareDecoderConfirmed) return MediaProbeResult.Ok;
        if (!MfVideoDecoder.ProbeSoftware(VideoCodec.H264)) return MediaProbeResult.Fail(NoSoftwareDecoderReason);
        _softwareDecoderConfirmed = true;
        return MediaProbeResult.Ok;
    }

    private static MediaProbeResult ProbeEncoder(VideoCodec codec)
    {
        bool h264 = codec == VideoCodec.H264;
        string noEncoder = h264 ? NoH264EncoderReason : NoEncoderReason;
        try
        {
            var encoders = MfVideoEncoder.EnumerateHardwareEncoders(codec);
            if (encoders.Count == 0) return MediaProbeResult.Fail(noEncoder);
            if (h264 ? _h264EncoderConfirmed : _encoderConfirmed) return MediaProbeResult.Ok;

            using var encoder = MfVideoEncoder.TryCreate(640, 360, 30, VideoBitrates.Default, static (_, _) => { }, codec);
            if (encoder is null)
            {
                return MediaProbeResult.Fail(string.Format(h264 ? H264EncoderInitFailedReason : EncoderInitFailedReason, encoders[0]));
            }
            if (h264) _h264EncoderConfirmed = true; else _encoderConfirmed = true;
            return MediaProbeResult.Ok;
        }
        catch
        {
            return MediaProbeResult.Fail(noEncoder);
        }
    }

    /// <summary>
    /// 能否观看：建一个带视频支持的 D3D11 设备，确认显卡有 HEVC Main 解码配置（且能输出、采样 NV12），
    /// 再确认系统 H.265 解码器接受该设备（<see cref="MfVideoDecoder.ProbeD3D11"/>）。不抛异常。
    /// </summary>
    public static MediaProbeResult ProbeHevcDecoder() => ProbeDecoder(VideoCodec.Hevc);

    /// <summary>
    /// H.264 版本的 <see cref="ProbeHevcDecoder"/>（DXVA H.264 配置 + 系统自带的 H.264 解码器）；硬件解码不可用时再试软件解码（<see cref="ProbeH264SoftwareDecoder"/>）。
    /// </summary>
    public static MediaProbeResult ProbeH264Decoder()
    {
        var hardware = ProbeDecoder(VideoCodec.H264);
        if (hardware.Supported) return hardware;
        return ProbeH264SoftwareDecoder().Supported
            ? MediaProbeResult.SoftwareOnly(hardware.Reason)
            : MediaProbeResult.Fail((hardware.Reason ?? NoH264DecoderReason) + NoSoftwareDecoderReason);
    }

    private static MediaProbeResult ProbeDecoder(VideoCodec codec)
    {
        bool h264 = codec == VideoCodec.H264;
        if (h264 ? _h264DecoderConfirmed : _decoderConfirmed) return MediaProbeResult.Ok;
        try
        {
            if (D3D11.D3D11CreateDevice(
                    null, DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                    out ID3D11Device? device).Failure || device is null)
            {
                return MediaProbeResult.Fail(NoVideoDeviceReason);
            }

            using (device)
            {
                using (var multithread = device.QueryInterfaceOrNull<ID3D11Multithread>())
                {
                    multithread?.SetMultithreadProtected(true);
                }
                if (!DeviceSupportsDecoderProfile(device, DecoderProfileOf(codec)) || !CanSampleNv12(device))
                {
                    return MediaProbeResult.Fail(h264 ? NoH264ProfileReason : NoHevcProfileReason);
                }
                if (!MfVideoDecoder.ProbeD3D11(device.NativePointer, codec))
                {
                    return MediaProbeResult.Fail(h264 ? NoH264DecoderReason : NoHevcDecoderReason);
                }
            }
            if (h264) _h264DecoderConfirmed = true; else _decoderConfirmed = true;
            return MediaProbeResult.Ok;
        }
        catch
        {
            return MediaProbeResult.Fail(NoVideoDeviceReason);
        }
    }

    /// <summary>纯函数：只有 H.265 探测结果时的便捷重载（H.264 视为不可用）。</summary>
    public static ScreenShareCapabilities Build(MediaProbeResult encoder, MediaProbeResult decoder) =>
        Build(encoder, decoder, MediaProbeResult.Fail(NoH264EncoderReason), MediaProbeResult.Fail(NoH264DecoderReason));

    /// <summary>
    /// 纯函数：由四项探测结果生成平台能力（声音、远控在 Windows 上总是可用）。
    /// 编码 / 解码格式列表按 H.265、H.264 排序；任一格式可用（H.264 含软件回退，<see cref="MediaProbeResult.Software"/>）即可共享 / 观看。
    /// </summary>
    public static ScreenShareCapabilities Build(
        MediaProbeResult hevcEncoder, MediaProbeResult hevcDecoder, MediaProbeResult h264Encoder, MediaProbeResult h264Decoder)
    {
        var encodeCodecs = new List<VideoCodec>();
        if (hevcEncoder.Supported) encodeCodecs.Add(VideoCodec.Hevc);
        if (h264Encoder.Supported) encodeCodecs.Add(VideoCodec.H264);
        var decodeCodecs = new List<VideoCodec>();
        if (hevcDecoder.Supported) decodeCodecs.Add(VideoCodec.Hevc);
        if (h264Decoder.Supported) decodeCodecs.Add(VideoCodec.H264);
        bool canShare = encodeCodecs.Count > 0;
        bool canView = decodeCodecs.Count > 0;
        bool softwareEncode = h264Encoder.Supported && h264Encoder.Software;
        bool softwareDecode = h264Decoder.Supported && h264Decoder.Software;

        string? shareHint = null;
        if (!canShare)
        {
            shareHint = VideoEncoderPolicy.NoAnyEncoderMessage + Sep(hevcEncoder.Reason) + Sep(h264Encoder.Reason);
        }
        string? viewHint = null;
        if (!canView)
        {
            viewHint = NoAnyDecoderMessage + Sep(hevcDecoder.Reason) + Sep(h264Decoder.Reason);
        }

        var notices = new List<PlatformNotice>();
        if (!hevcEncoder.Supported && h264Encoder.Supported)
        {
            notices.Add(softwareEncode
                ? new PlatformNotice(NoticeSeverity.Info, SoftwareShareNoticeTitle, SoftwareShareNoticeMessage)
                : new PlatformNotice(NoticeSeverity.Info, H264ShareNoticeTitle, H264ShareNoticeMessage));
        }
        if (!hevcDecoder.Supported && h264Decoder.Supported)
        {
            string message = softwareDecode ? SoftwareViewNoticeMessage : H264ViewNoticeMessage;
            if (hevcDecoder.Reason == NoHevcDecoderReason) message += H264ViewNoticeInstallSuffix;
            notices.Add(new PlatformNotice(NoticeSeverity.Info, softwareDecode ? SoftwareViewNoticeTitle : H264ViewNoticeTitle, message));
        }

        return new ScreenShareCapabilities
        {
            CanShareScreen = canShare,
            CanShareWindow = canShare,
            CanShareAudio = true,
            CanBeControlled = true,
            CanView = canView,
            ScreenShareHint = shareHint,
            WindowShareHint = shareHint,
            ViewHint = viewHint,
            Notices = notices,
            EncodeCodecs = encodeCodecs,
            DecodeCodecs = decodeCodecs,
            SoftwareEncodeCodecs = softwareEncode ? [VideoCodec.H264] : [],
            SoftwareDecodeCodecs = softwareDecode ? [VideoCodec.H264] : []
        };
    }

    /// <summary>接在提示后面的原因：中文直接相接，英文前面加空格。</summary>
    private static string Sep(string? reason) => string.IsNullOrEmpty(reason) ? string.Empty : Tr("", " ") + reason;

    /// <summary>共享失败时的完整提示（<see cref="VideoEncoderPolicy.NoHardwareEncoderMessage"/> + 原因）。</summary>
    public static string EncoderUnavailableMessage(string? reason) => VideoEncoderPolicy.NoHardwareEncoderMessage + Sep(reason);

    /// <summary>指定格式的共享失败提示（<see cref="VideoEncoderPolicy.NoHardwareEncoderMessageFor"/> + 原因）。</summary>
    public static string EncoderUnavailableMessage(VideoCodec codec, string? reason) =>
        VideoEncoderPolicy.NoHardwareEncoderMessageFor(codec) + Sep(reason);

    /// <summary>显卡是否有该 DXVA 解码配置且能输出 NV12（ID3D11VideoDevice 查询）。</summary>
    public static bool DeviceSupportsDecoderProfile(ID3D11Device device, Guid profile)
    {
        try
        {
            using var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
            if (videoDevice is null) return false;
            uint count = videoDevice.VideoDecoderProfileCount;
            for (uint i = 0; i < count; i++)
            {
                videoDevice.GetVideoDecoderProfile(i, out var p).CheckError();
                if (p != profile) continue;
                videoDevice.CheckVideoDecoderFormat(profile, Format.NV12, out var supported).CheckError();
                return supported;
            }
        }
        catch
        {
        }
        return false;
    }

    /// <summary>
    /// 显卡的该解码配置能否处理 <paramref name="width"/> × <paramref name="height"/> 的码流（ID3D11VideoDevice.GetVideoDecoderConfigCount，
    /// 尺寸按 16 对齐）。只有“这个尺寸查不到解码配置、而 1920×1080 查得到”时才返回 false（确实超出了硬解的分辨率上限，
    /// 如不少显卡 HEVC 最高 4096×2304，不支持 3840×2400）；查询本身不可用（1920×1080 也查不到或调用失败）时返回 true，交给解码器自己判断。
    /// </summary>
    public static bool DeviceSupportsDecoderSize(ID3D11Device device, Guid profile, int width, int height)
    {
        try
        {
            using var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
            if (videoDevice is null) return true;
            if (HasDecoderConfig(videoDevice, profile, width, height)) return true;
            return !HasDecoderConfig(videoDevice, profile, 1920, 1080);
        }
        catch
        {
            return true;
        }
    }

    private static bool HasDecoderConfig(ID3D11VideoDevice videoDevice, Guid profile, int width, int height)
    {
        try
        {
            var desc = new VideoDecoderDescription
            {
                Guid = profile,
                SampleWidth = (uint)AlignTo16(width),
                SampleHeight = (uint)AlignTo16(height),
                OutputFormat = Format.NV12
            };
            return videoDevice.GetVideoDecoderConfigCount(ref desc, out uint count).Success && count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>向上对齐到 16（至少 16），解码配置查询用的样本尺寸。</summary>
    public static int AlignTo16(int value) => (Math.Max(16, value) + 15) & ~15;

    /// <summary>实际建一张 NV12 纹理和 Y / UV 两个平面视图：成功才能在着色器里采样解码输出（比查格式支持位可靠）。</summary>
    public static bool CanSampleNv12(ID3D11Device device)
    {
        try
        {
            using var tex = device.CreateTexture2D(new Texture2DDescription
            {
                Width = 16,
                Height = 16,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource
            });
            using var y = device.CreateShaderResourceView(tex,
                new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.Texture2D, Format.R8_UNorm));
            using var uv = device.CreateShaderResourceView(tex,
                new ShaderResourceViewDescription(tex, ShaderResourceViewDimension.Texture2D, Format.R8G8_UNorm));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
