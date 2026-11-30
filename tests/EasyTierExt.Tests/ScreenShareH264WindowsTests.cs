#if WINDOWS
using System.Runtime.InteropServices;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Windows;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>Windows H.264 备用格式：能力构建（纯函数）、MFT 参数与真实硬件编解码（本机没有硬件时跳过）。</summary>
public class WindowsH264CapabilityTests(ITestOutputHelper output)
{
    private static readonly MediaProbeResult Ok = MediaProbeResult.Ok;
    private static MediaProbeResult HevcNoEnc => MediaProbeResult.Fail(WindowsMediaCapabilities.NoEncoderReason);
    private static MediaProbeResult H264NoEnc => MediaProbeResult.Fail(WindowsMediaCapabilities.NoH264EncoderReason);
    private static MediaProbeResult HevcNoDec => MediaProbeResult.Fail(WindowsMediaCapabilities.NoHevcDecoderReason);
    private static MediaProbeResult H264NoDec => MediaProbeResult.Fail(WindowsMediaCapabilities.NoH264DecoderReason);

    [Fact]
    public void Build_BothCodecs_ListsHevcFirst_WithoutHintsOrNotices()
    {
        var caps = WindowsMediaCapabilities.Build(Ok, Ok, Ok, Ok);
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], caps.DecodeCodecs);
        Assert.True(caps.CanShare && caps.CanView);
        Assert.Null(caps.ScreenShareHint);
        Assert.Null(caps.ViewHint);
        Assert.Empty(caps.Notices);
    }

    [Fact]
    public void Build_OnlyH264Encoder_CanShare_WithInfoNotice()
    {
        var caps = WindowsMediaCapabilities.Build(HevcNoEnc, Ok, Ok, Ok);
        Assert.True(caps.CanShareScreen && caps.CanShareWindow && caps.CanShare);
        Assert.Equal([VideoCodec.H264], caps.EncodeCodecs);
        Assert.Null(caps.ScreenShareHint);
        Assert.Null(caps.WindowShareHint);
        var notice = Assert.Single(caps.Notices);
        Assert.Equal(NoticeSeverity.Info, notice.Severity);
        Assert.Equal("将使用 H.264 共享", notice.Title);
        Assert.Equal("本机没有可用的 H.265 硬件编码器，共享时使用 H.264（同码率下画质略低）。", notice.Message);
    }

    [Fact]
    public void Build_OnlyH264Decoder_CanView_AndMentionsHevcExtension()
    {
        var caps = WindowsMediaCapabilities.Build(Ok, HevcNoDec, Ok, Ok);
        Assert.True(caps.CanView);
        Assert.Equal([VideoCodec.H264], caps.DecodeCodecs);
        Assert.Null(caps.ViewHint);
        var notice = Assert.Single(caps.Notices);
        Assert.Equal(NoticeSeverity.Info, notice.Severity);
        Assert.Contains("H.264", notice.Message);
        Assert.Contains("HEVC 视频扩展", notice.Message);

        // 不是缺扩展而是显卡不支持 H.265 时，不建议装扩展
        var noProfile = WindowsMediaCapabilities.Build(Ok, MediaProbeResult.Fail(WindowsMediaCapabilities.NoHevcProfileReason), Ok, Ok);
        Assert.True(noProfile.CanView);
        Assert.DoesNotContain("HEVC 视频扩展", Assert.Single(noProfile.Notices).Message);
    }

    [Fact]
    public void Build_NeitherCodec_ExplainsBoth_AndKeepsCanFlagsConsistent()
    {
        var caps = WindowsMediaCapabilities.Build(HevcNoEnc, HevcNoDec, H264NoEnc, H264NoDec);
        Assert.False(caps.CanShare);
        Assert.False(caps.CanView);
        Assert.Empty(caps.EncodeCodecs);
        Assert.Empty(caps.DecodeCodecs);
        Assert.True(caps.CanShareAudio && caps.CanBeControlled);
        Assert.StartsWith(VideoEncoderPolicy.NoAnyEncoderMessage, caps.ScreenShareHint);
        Assert.Contains("H.264 软件编码", caps.ScreenShareHint);
        Assert.Contains(WindowsMediaCapabilities.NoEncoderReason, caps.ScreenShareHint);
        Assert.Contains(WindowsMediaCapabilities.NoH264EncoderReason, caps.WindowShareHint);
        Assert.StartsWith(WindowsMediaCapabilities.NoAnyDecoderMessage, caps.ViewHint);
        Assert.Contains("硬件与软件均不可用", caps.ViewHint);
        Assert.Contains("HEVC 视频扩展", caps.ViewHint);
        Assert.Contains("H.264", caps.ViewHint);
        Assert.Empty(caps.Notices);
        Assert.Empty(caps.SoftwareEncodeCodecs);
        Assert.Empty(caps.SoftwareDecodeCodecs);
    }

    [Fact]
    public void Build_OnlySoftwareH264_CanShareAndView_WithSoftwareNotices()
    {
        var caps = WindowsMediaCapabilities.Build(
            HevcNoEnc, HevcNoDec,
            MediaProbeResult.SoftwareOnly(WindowsMediaCapabilities.NoH264EncoderReason),
            MediaProbeResult.SoftwareOnly(WindowsMediaCapabilities.NoH264ProfileReason));
        Assert.True(caps.CanShare && caps.CanView);
        Assert.Equal([VideoCodec.H264], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.DecodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareEncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareDecodeCodecs);
        Assert.Null(caps.ScreenShareHint);
        Assert.Null(caps.ViewHint);
        Assert.Equal(2, caps.Notices.Count);
        Assert.Equal(WindowsMediaCapabilities.SoftwareShareNoticeTitle, caps.Notices[0].Title);
        Assert.Contains("H.264 软件编码（CPU 占用较高）", caps.Notices[0].Message);
        Assert.Equal(WindowsMediaCapabilities.SoftwareViewNoticeTitle, caps.Notices[1].Title);
        Assert.Contains("H.264 软件解码", caps.Notices[1].Message);
        Assert.All(caps.Notices, n => Assert.DoesNotContain('\n', n.Message));
        Assert.Equal(
            [
                new Dictionary<string, string> { ["label"] = "共享", ["value"] = "仅支持 H.264 软件编码（CPU 占用较高）" },
                new Dictionary<string, string> { ["label"] = "观看", ["value"] = "仅支持 H.264 软件解码" }
            ],
            ScreenShare.Streaming.ScreenShareUi.CapabilityEntries(caps));
    }

    [Fact]
    public void Build_HardwareHevc_WithSoftwareH264_ListsBoth_WithoutNotices()
    {
        // H.265 硬件可用、H.264 只能软件：H.264 只在有观众不能解 H.265 时才会用到，不另加提示
        var caps = WindowsMediaCapabilities.Build(Ok, Ok, MediaProbeResult.SoftwareOnly(null), MediaProbeResult.SoftwareOnly(null));
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], caps.DecodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareEncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareDecodeCodecs);
        Assert.Empty(caps.Notices);
        Assert.Empty(ScreenShare.Streaming.ScreenShareUi.CapabilityEntries(caps));
    }

    [Fact]
    public void Build_TwoArgOverload_TreatsH264AsUnavailable()
    {
        var caps = WindowsMediaCapabilities.Build(Ok, Ok);
        Assert.Equal([VideoCodec.Hevc], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc], caps.DecodeCodecs);
        Assert.Empty(caps.Notices);
    }

    [Fact]
    public void H264_Constants_MatchMediaFoundation()
    {
        Assert.Equal(new Guid("34363248-0000-0010-8000-00AA00389B71"), MfVideoEncoder.OutputSubtypeOf(VideoCodec.H264)); // MFVideoFormat_H264
        Assert.Equal(new Guid("43564548-0000-0010-8000-00AA00389B71"), MfVideoEncoder.OutputSubtypeOf(VideoCodec.Hevc));
        Assert.Equal(100u, MfVideoEncoder.H264ProfileHigh);
        Assert.Equal(77u, MfVideoEncoder.H264ProfileMain);
        Assert.Equal(new Guid("1B81BE68-A0C7-11D3-B984-00C04F2E73C5"), WindowsMediaCapabilities.H264DecoderProfile);
        Assert.Equal(WindowsMediaCapabilities.HevcMainDecoderProfile, WindowsMediaCapabilities.DecoderProfileOf(VideoCodec.Hevc));
        Assert.Equal(WindowsMediaCapabilities.H264DecoderProfile, WindowsMediaCapabilities.DecoderProfileOf(VideoCodec.H264));
        Assert.Contains("H.264", WindowsMediaCapabilities.DecoderSizeUnsupportedMessageFor(VideoCodec.H264));
    }

    [Fact]
    public void H264Probes_MatchTheMachine_AndNeverThrow()
    {
        var encoders = MfVideoEncoder.EnumerateHardwareEncoders(VideoCodec.H264);
        var encoder = WindowsMediaCapabilities.ProbeH264Encoder();
        var decoder = WindowsMediaCapabilities.ProbeH264Decoder();
        output.WriteLine($"H.264 硬件编码：{(encoder.Supported ? string.Join("、", encoders) : encoder.Reason)}；H.264 硬件解码：{(decoder.Supported ? "可用" : decoder.Reason)}");
        if (encoders.Count == 0)
        {
            // 没有硬件编码器：只能是软件回退（Software）或不可用
            Assert.True(!encoder.Supported || encoder.Software);
            Assert.StartsWith(WindowsMediaCapabilities.NoH264EncoderReason, encoder.Reason);
            Assert.Null(MfVideoEncoder.TryCreate(640, 360, 30, VideoBitrates.Default, static (_, _) => { }, VideoCodec.H264));
        }
        if (decoder.Supported && decoder.Software || !decoder.Supported)
        {
            Assert.Contains(new[]
            {
                WindowsMediaCapabilities.NoVideoDeviceReason,
                WindowsMediaCapabilities.NoH264ProfileReason,
                WindowsMediaCapabilities.NoH264DecoderReason
            }, r => (decoder.Reason ?? string.Empty).StartsWith(r, StringComparison.Ordinal));
        }

        var caps = new WindowsScreenSharePlatform().GetCapabilities();
        Assert.Equal(encoder.Supported, caps.EncodeCodecs.Contains(VideoCodec.H264));
        Assert.Equal(decoder.Supported, caps.DecodeCodecs.Contains(VideoCodec.H264));
        Assert.Equal(caps.EncodeCodecs.Count > 0, caps.CanShare);
        Assert.Equal(caps.DecodeCodecs.Count > 0, caps.CanView);
    }

    [Fact]
    public async Task HevcStreamer_WithoutHardwareEncoder_FailsWithCodecSpecificHint()
    {
        // H.265 没有软件回退：没有硬件编码器时直接失败
        if (MfVideoEncoder.EnumerateHardwareEncoders(VideoCodec.Hevc).Count > 0)
        {
            output.WriteLine("跳过：本机有 H.265 硬件编码器");
            return;
        }
        using var streamer = new WindowsVideoStreamer(
            new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 0, "", "dxgi"), "original", 30, VideoCodec.Hevc));
        var result = await streamer.RunAsync(new Host(), CancellationToken.None);
        Assert.Equal(VideoStreamEndReason.Unavailable, result.Reason);
        Assert.StartsWith(VideoEncoderPolicy.NoHardwareEncoderMessageFor(VideoCodec.Hevc), result.Message);
        Assert.Null(streamer.CurrentEncoder);
    }

    [Fact]
    public async Task H264Streamer_WithoutHardwareEncoder_FallsBackToSoftware()
    {
        if (MfVideoEncoder.EnumerateHardwareEncoders(VideoCodec.H264).Count > 0)
        {
            output.WriteLine("跳过：本机有 H.264 硬件编码器");
            return;
        }
        if (!WindowsMediaCapabilities.ProbeH264SoftwareEncoder().Supported)
        {
            output.WriteLine("跳过：系统没有可用的 H.264 软件编码器");
            return;
        }
        var host = new Host();
        using var streamer = new WindowsVideoStreamer(
            new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 0, "", "dxgi"), "original", 60, VideoCodec.H264));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = streamer.RunAsync(host, cts.Token);
        // 采集需要桌面会话：建起编码器（或采集失败结束）为止
        while (!run.IsCompleted && streamer.CurrentEncoder is null) await Task.Delay(20);
        if (streamer.CurrentEncoder is not { } info)
        {
            var ended = await run;
            output.WriteLine($"跳过：无法采集屏幕（{ended.Reason} {ended.Message}）");
            Assert.DoesNotContain("硬件编码器", ended.Message ?? string.Empty);
            return;
        }
        cts.Cancel();
        Assert.Equal(VideoStreamEndReason.Stopped, (await run).Reason);

        Assert.True(info.Software);
        Assert.Equal(VideoCodec.H264, info.Codec);
        Assert.Equal(VideoCodecs.SoftwareMaxFps, info.Fps); // 60fps 限到 30fps
        Assert.True(info.Width <= VideoCodecs.SoftwareMaxWidth && info.Height <= VideoCodecs.SoftwareMaxHeight);
        Assert.Equal("H.264 软件编码（CPU 占用较高）", info.Description);
        output.WriteLine($"软件编码：{info.Width}x{info.Height}@{info.Fps}fps，收到 {host.Frames} 帧");
    }

    private sealed class Host : IVideoStreamHost
    {
        public bool HasViewers => true;

        public int BitrateMbps => VideoBitrates.Default;

        public bool ConsumeBitrateChanged() => false;

        public int Frames;

        public void OnEncodedFrame(byte[] annexB, long ptsUs) => Interlocked.Increment(ref Frames);

        public void BroadcastVideoConfig(int width, int height, int fps)
        {
        }

        public void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight)
        {
        }

        public void NotifyStateChanged()
        {
        }
    }
}

/// <summary>Media Foundation H.264 硬件编码 → D3D11 硬件解码的往返（本机没有对应硬件时跳过）。</summary>
public class WindowsH264RoundTripTests(ITestOutputHelper output)
{
    private const int W = 640;
    private const int H = 360;
    private const byte Y = 120;
    private const byte U = 70;
    private const byte V = 190;

    [Fact]
    public void HardwareH264Encoder_WhenPresent_ProducesH264StreamWithSpsAndIdr()
    {
        var frames = EncodeSolidFrames();
        if (frames is null)
        {
            output.WriteLine("跳过：本机没有可用的 H.264 硬件编码器");
            return;
        }
        Assert.NotEmpty(frames);
        Assert.True(VideoCodecs.ContainsParameterSets(VideoCodec.H264, frames[0]), "首帧缺少 SPS");
        Assert.True(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, frames[0]), "首帧不是 IDR");
        Assert.True(VideoCodecs.StartsWithStartCode(frames[0]));
        output.WriteLine($"H.264 编码输出 {frames.Count} 帧，首帧 {frames[0].Length} 字节");
    }

    [Fact]
    public void HardwareH264Encoder_ReportsCodec()
    {
        using var encoder = MfVideoEncoder.TryCreate(W, H, 30, VideoBitrates.Default, static (_, _) => { }, VideoCodec.H264);
        if (encoder is null)
        {
            output.WriteLine("跳过：本机没有可用的 H.264 硬件编码器");
            return;
        }
        Assert.Equal(VideoCodec.H264, encoder.Codec);
        Assert.Equal("H.264 硬件编码", encoder.Description);
    }

    [Fact]
    public void HardwareH264_RoundTrip_DecodesFrames()
    {
        if (D3D11.D3D11CreateDevice(null, DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? device).Failure || device is null)
        {
            output.WriteLine("跳过：无法创建带视频支持的 D3D11 设备");
            return;
        }

        using (device)
        {
            using (var mt = device.QueryInterfaceOrNull<ID3D11Multithread>())
            {
                mt?.SetMultithreadProtected(true);
            }

            bool profile = WindowsMediaCapabilities.DeviceSupportsDecoderProfile(device, WindowsMediaCapabilities.H264DecoderProfile);
            if (!profile || !MfVideoDecoder.ProbeD3D11(device.NativePointer, VideoCodec.H264))
            {
                output.WriteLine("跳过：本机不支持 H.264 D3D11 硬件解码");
                Assert.False(MfVideoDecoder.ProbeD3D11(IntPtr.Zero, VideoCodec.H264));
                Assert.Throws<NotSupportedException>(() => MfVideoDecoder.Create(W, H, IntPtr.Zero, VideoCodec.H264));
                return;
            }
            var frames = EncodeSolidFrames();
            if (frames is null)
            {
                output.WriteLine("跳过：本机没有可用的 H.264 硬件编码器（无法生成测试码流）");
                return;
            }

            var sink = new CapturingSink(device);
            using (var decoder = MfVideoDecoder.Create(W, H, device.NativePointer, VideoCodec.H264))
            {
                int presented = frames.Select((f, i) => decoder.Decode(f, i * 333_333L, sink)).Sum();
                Assert.True(presented > 0, "H.264 D3D11 硬件解码没有输出画面");
                Assert.True(decoder.IsHardwareOutput);
                output.WriteLine($"H.264 往返：编码 {frames.Count} 帧 → 解码 {presented} 帧（显存纹理 {sink.TextureFrames}）");
            }

            Assert.Equal((W, H), (sink.Width, sink.Height));
            Assert.InRange(sink.CenterY, Y - 8, Y + 8);
            Assert.InRange(sink.CenterU, U - 8, U + 8);
            Assert.InRange(sink.CenterV, V - 8, V + 8);
        }
    }

    private static List<byte[]>? EncodeSolidFrames()
    {
        var frames = new List<byte[]>();
        var gotOutput = new ManualResetEventSlim();
        using var encoder = MfVideoEncoder.TryCreate(W, H, 30, VideoBitrates.Default, (data, _) =>
        {
            lock (frames) frames.Add(data);
            gotOutput.Set();
        }, VideoCodec.H264);
        if (encoder is null) return null;

        Array.Fill(encoder.Nv12Buffer, Y, 0, encoder.Width * encoder.Height);
        for (int i = encoder.Width * encoder.Height; i + 1 < encoder.Nv12Buffer.Length; i += 2)
        {
            encoder.Nv12Buffer[i] = U;
            encoder.Nv12Buffer[i + 1] = V;
        }
        for (int i = 0; i < 15; i++)
        {
            encoder.EncodeNv12(i * 333_333L, 333_333L);
            Thread.Sleep(30);
        }
        gotOutput.Wait(TimeSpan.FromSeconds(2));
        Assert.False(encoder.IsFaulted);
        lock (frames) return [.. frames];
    }

    private sealed class CapturingSink(ID3D11Device device) : IVideoFrameSink
    {
        public int TextureFrames;
        public int Width;
        public int Height;
        public byte CenterY;
        public byte CenterU;
        public byte CenterV;

        public void PresentNv12Texture(IntPtr texture, uint subresource, int width, int height)
        {
            TextureFrames++;
            Width = width;
            Height = height;

            Marshal.AddRef(texture);
            using var src = new ID3D11Texture2D(texture);
            using var staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read
            });
            var ctx = device.ImmediateContext;
            ctx.CopySubresourceRegion(staging, 0, 0, 0, 0, src, subresource, new Vortice.Mathematics.Box(0, 0, 0, width, height, 1));
            var mapped = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int stride = (int)mapped.RowPitch;
                int cx = width / 2 & ~1;
                int cy = height / 2 & ~1;
                CenterY = Marshal.ReadByte(mapped.DataPointer, cy * stride + cx);
                int uv = stride * height + cy / 2 * stride + cx;
                CenterU = Marshal.ReadByte(mapped.DataPointer, uv);
                CenterV = Marshal.ReadByte(mapped.DataPointer, uv + 1);
            }
            finally
            {
                ctx.Unmap(staging, 0);
            }
        }

        /// <summary>D3D11 硬件解码不应输出内存帧。</summary>
        public void PresentNv12Frame(IntPtr data, int stride, int planeHeight, int width, int height) =>
            throw new InvalidOperationException("硬件解码不应输出内存帧");
    }
}

/// <summary>
/// H.264 软件回退（2.0.3 起）：Microsoft H.264 软件编码器 → 软件解码（内存 NV12 帧）的真实往返，
/// 以及软件模式的参数与能力。系统没有这两个 MFT（如 Windows N 版未装媒体功能包）时跳过。
/// </summary>
public class ScreenShareWindowsSoftwareH264Tests(ITestOutputHelper output)
{
    private const int W = 640;
    private const int H = 360;
    private const byte Y = 120;
    private const byte U = 70;
    private const byte V = 190;

    [Fact]
    public void SoftwareEncoder_ProducesH264WithSpsAndIdr_AndReportsSoftware()
    {
        var frames = EncodeSolidFrames(out var name, out var description, out bool software);
        if (frames is null)
        {
            output.WriteLine("跳过：系统没有可用的 Microsoft H.264 软件编码器");
            return;
        }
        Assert.True(software);
        Assert.Equal(MfVideoEncoder.SoftwareEncoderName, name);
        Assert.Equal("H.264 软件编码（CPU 占用较高）", description);
        Assert.NotEmpty(frames);
        Assert.True(VideoCodecs.StartsWithStartCode(frames[0]));
        Assert.True(VideoCodecs.ContainsParameterSets(VideoCodec.H264, frames[0]), "首帧缺少 SPS");
        Assert.True(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, frames[0]), "首帧不是 IDR");
        output.WriteLine($"H.264 软件编码输出 {frames.Count} 帧，首帧 {frames[0].Length} 字节");
    }

    [Fact]
    public void SoftwareEncoder_ThenSoftwareDecoder_RoundTrip_PresentsMemoryFrames()
    {
        var frames = EncodeSolidFrames(out _, out _, out _);
        if (frames is null)
        {
            output.WriteLine("跳过：系统没有可用的 Microsoft H.264 软件编码器");
            return;
        }
        if (!MfVideoDecoder.ProbeSoftware(VideoCodec.H264))
        {
            output.WriteLine("跳过：系统没有可用的 Microsoft H.264 解码器");
            return;
        }

        var sink = new MemorySink();
        using (var decoder = MfVideoDecoder.CreateSoftware(W, H, VideoCodec.H264))
        {
            Assert.True(decoder.IsSoftware);
            int presented = frames.Select((f, i) => decoder.Decode(f, i * 333_333L, sink)).Sum();
            Assert.True(presented >= frames.Count - 1, $"H.264 软件解码只输出 {presented} / {frames.Count} 帧");
            Assert.False(decoder.IsHardwareOutput);
            output.WriteLine($"H.264 软件往返：编码 {frames.Count} 帧 → 解码 {presented} 帧（内存帧 {sink.Frames}，行距 {sink.Stride}，平面高 {sink.PlaneHeight}）");
        }

        Assert.Equal(0, sink.TextureFrames);
        Assert.Equal((W, H), (sink.Width, sink.Height));
        Assert.True(sink.Stride >= W);
        Assert.True(sink.PlaneHeight >= H);
        Assert.InRange(sink.CenterY, Y - 8, Y + 8);
        Assert.InRange(sink.CenterU, U - 8, U + 8);
        Assert.InRange(sink.CenterV, V - 8, V + 8);
    }

    [Fact]
    public void SoftwareDecoder_OnlyForH264()
    {
        Assert.Throws<NotSupportedException>(() => MfVideoDecoder.CreateSoftware(W, H, VideoCodec.Hevc));
        Assert.False(MfVideoDecoder.ProbeSoftware(VideoCodec.Hevc));
    }

    [Fact]
    public void SoftwareProbes_MatchTheMachine_AndCapabilitiesMarkSoftware()
    {
        var encoder = WindowsMediaCapabilities.ProbeH264SoftwareEncoder();
        var decoder = WindowsMediaCapabilities.ProbeH264SoftwareDecoder();
        output.WriteLine($"H.264 软件编码：{(encoder.Supported ? "可用" : encoder.Reason)}；H.264 软件解码：{(decoder.Supported ? "可用" : decoder.Reason)}");

        var h264Enc = WindowsMediaCapabilities.ProbeH264Encoder();
        var h264Dec = WindowsMediaCapabilities.ProbeH264Decoder();
        if (MfVideoEncoder.EnumerateHardwareEncoders(VideoCodec.H264).Count == 0)
        {
            // 没有硬件编码器：H.264 能否共享完全取决于软件编码器
            Assert.Equal(encoder.Supported, h264Enc.Supported);
            if (h264Enc.Supported) Assert.True(h264Enc.Software);
        }
        if (h264Dec.Supported && h264Dec.Software) Assert.True(decoder.Supported);
        if (encoder.Supported) Assert.True(h264Enc.Supported);
        if (decoder.Supported) Assert.True(h264Dec.Supported);

        var caps = new WindowsScreenSharePlatform().GetCapabilities();
        Assert.Equal(h264Enc.Supported && h264Enc.Software, caps.SoftwareEncodeCodecs.Contains(VideoCodec.H264));
        Assert.Equal(h264Dec.Supported && h264Dec.Software, caps.SoftwareDecodeCodecs.Contains(VideoCodec.H264));
        Assert.DoesNotContain(VideoCodec.Hevc, caps.SoftwareEncodeCodecs);
        Assert.DoesNotContain(VideoCodec.Hevc, caps.SoftwareDecodeCodecs);
    }

    private static List<byte[]>? EncodeSolidFrames(out string? name, out string? description, out bool software)
    {
        var frames = new List<byte[]>();
        using var encoder = MfVideoEncoder.TryCreateSoftware(W, H, 30, VideoBitrates.Default, (data, _) =>
        {
            lock (frames) frames.Add(data);
        });
        name = encoder?.Name;
        description = encoder?.Description;
        software = encoder?.IsSoftware == true;
        if (encoder is null) return null;
        Assert.Equal(VideoCodec.H264, encoder.Codec);
        Assert.Equal(30, encoder.Fps);

        Array.Fill(encoder.Nv12Buffer, Y, 0, encoder.Width * encoder.Height);
        for (int i = encoder.Width * encoder.Height; i + 1 < encoder.Nv12Buffer.Length; i += 2)
        {
            encoder.Nv12Buffer[i] = U;
            encoder.Nv12Buffer[i + 1] = V;
        }
        // 同步 MFT：每次 EncodeNv12 内即取走输出
        encoder.RequestKeyFrame(force: true);
        for (int i = 0; i < 15; i++)
        {
            encoder.EncodeNv12(i * 333_333L, 333_333L);
        }
        Assert.False(encoder.IsFaulted);
        lock (frames) return [.. frames];
    }

    /// <summary>记录软件解码的内存帧（取画面中心的 Y / U / V）。</summary>
    private sealed class MemorySink : IVideoFrameSink
    {
        public int Frames;
        public int TextureFrames;
        public int Width;
        public int Height;
        public int Stride;
        public int PlaneHeight;
        public byte CenterY;
        public byte CenterU;
        public byte CenterV;

        public void PresentNv12Texture(IntPtr texture, uint subresource, int width, int height) => TextureFrames++;

        public void PresentNv12Frame(IntPtr data, int stride, int planeHeight, int width, int height)
        {
            Frames++;
            Width = width;
            Height = height;
            Stride = stride;
            PlaneHeight = planeHeight;
            int cx = width / 2 & ~1;
            int cy = height / 2 & ~1;
            CenterY = Marshal.ReadByte(data, cy * stride + cx);
            int uv = stride * planeHeight + cy / 2 * stride + cx;
            CenterU = Marshal.ReadByte(data, uv);
            CenterV = Marshal.ReadByte(data, uv + 1);
        }
    }
}
#endif
