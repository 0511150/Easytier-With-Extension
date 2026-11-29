using ScreenShare.Streaming;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ScreenShare.Platform.Windows;

/// <summary>一项能力的探测结果；不支持时 <see cref="Reason"/> 说明原因（中文，可直接显示）。</summary>
public readonly record struct MediaProbeResult(bool Supported, string? Reason)
{
    public static MediaProbeResult Ok { get; } = new(true, null);

    public static MediaProbeResult Fail(string reason) => new(false, reason);
}

/// <summary>
/// Windows 的 H.265 硬件编解码能力：能否共享取决于有没有可用的 HEVC 硬件编码器 MFT，能否观看取决于显卡的 HEVC Main D3D11 解码配置
/// 与系统 H.265 解码器能否接受 D3D11 设备。探测成功后在进程内缓存（避免每次进入页面都占用显卡编码会话），失败的结果下次重新探测
/// （用户装好驱动 / HEVC 视频扩展后重新进入页面即可生效）。
/// </summary>
public static class WindowsMediaCapabilities
{
    /// <summary>DXVA 解码配置 D3D11_DECODER_PROFILE_HEVC_VLD_MAIN（d3d11.h）。</summary>
    public static readonly Guid HevcMainDecoderProfile = new("5B11D51B-2F4C-4452-BCC3-09F2A1160CC0");

    public const string NoEncoderReason = "未找到显卡的 H.265 硬件编码器，请确认显卡支持 H.265 编码并已安装显卡驱动。";
    public const string EncoderInitFailedReason = "显卡的 H.265 硬件编码器（{0}）无法启动，请更新显卡驱动后重试。";
    public const string NoVideoDeviceReason = "无法创建支持视频解码的 Direct3D 11 设备，请更新显卡驱动。";
    public const string NoHevcProfileReason = "显卡不支持 H.265（HEVC Main）硬件解码。";
    public const string NoHevcDecoderReason = "系统的 H.265 解码器不可用，请在 Microsoft Store 安装“HEVC 视频扩展”后重试。";

    /// <summary>码流分辨率超出显卡 H.265 硬解上限时观看端断开的提示（{0} × {1} 为码流尺寸）。</summary>
    public const string DecoderSizeUnsupportedMessage = "显卡的 H.265 硬件解码不支持 {0}x{1} 的画面，已断开。请让共享端选择较低的分辨率后重新观看。";

    private static volatile bool _encoderConfirmed;
    private static volatile bool _decoderConfirmed;

    /// <summary>
    /// 能否共享：枚举 HEVC 硬件编码器 MFT（没有就不必再试），首次还会实际创建一个 640×360 的编码器确认能启动。不抛异常。
    /// </summary>
    public static MediaProbeResult ProbeHevcEncoder()
    {
        try
        {
            var encoders = MfVideoEncoder.EnumerateHardwareEncoders();
            if (encoders.Count == 0) return MediaProbeResult.Fail(NoEncoderReason);
            if (_encoderConfirmed) return MediaProbeResult.Ok;

            using var encoder = MfVideoEncoder.TryCreate(640, 360, 30, VideoBitrates.Default, static (_, _) => { });
            if (encoder is null) return MediaProbeResult.Fail(string.Format(EncoderInitFailedReason, encoders[0]));
            _encoderConfirmed = true;
            return MediaProbeResult.Ok;
        }
        catch
        {
            return MediaProbeResult.Fail(NoEncoderReason);
        }
    }

    /// <summary>
    /// 能否观看：建一个带视频支持的 D3D11 设备，确认显卡有 HEVC Main 解码配置（且能输出、采样 NV12），
    /// 再确认系统 H.265 解码器接受该设备（<see cref="MfVideoDecoder.ProbeD3D11"/>）。不抛异常。
    /// </summary>
    public static MediaProbeResult ProbeHevcDecoder()
    {
        if (_decoderConfirmed) return MediaProbeResult.Ok;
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
                if (!DeviceSupportsDecoderProfile(device, HevcMainDecoderProfile) || !CanSampleNv12(device))
                {
                    return MediaProbeResult.Fail(NoHevcProfileReason);
                }
                if (!MfVideoDecoder.ProbeD3D11(device.NativePointer))
                {
                    return MediaProbeResult.Fail(NoHevcDecoderReason);
                }
            }
            _decoderConfirmed = true;
            return MediaProbeResult.Ok;
        }
        catch
        {
            return MediaProbeResult.Fail(NoVideoDeviceReason);
        }
    }

    /// <summary>纯函数：由两项探测结果生成平台能力（声音、远控在 Windows 上总是可用）。</summary>
    public static ScreenShareCapabilities Build(MediaProbeResult encoder, MediaProbeResult decoder)
    {
        string? shareHint = encoder.Supported ? null : VideoEncoderPolicy.NoHardwareEncoderMessage + (encoder.Reason ?? string.Empty);
        string? viewHint = decoder.Supported ? null : ScreenShareProtocol.NoHardwareDecoderMessage + (decoder.Reason ?? string.Empty);
        return new ScreenShareCapabilities
        {
            CanShareScreen = encoder.Supported,
            CanShareWindow = encoder.Supported,
            CanShareAudio = true,
            CanBeControlled = true,
            CanView = decoder.Supported,
            ScreenShareHint = shareHint,
            WindowShareHint = shareHint,
            ViewHint = viewHint
        };
    }

    /// <summary>共享失败时的完整提示（<see cref="VideoEncoderPolicy.NoHardwareEncoderMessage"/> + 原因）。</summary>
    public static string EncoderUnavailableMessage(string? reason) => VideoEncoderPolicy.NoHardwareEncoderMessage + (reason ?? string.Empty);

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
