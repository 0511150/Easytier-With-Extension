using ScreenShare.Media;
using ScreenShare.Platform;
using Xunit;
#if WINDOWS
using System.Runtime.InteropServices;
using EasyTierExt.Contracts.Ipc;
using ScreenShare.Platform.Windows;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
#endif

namespace EasyTierExt.Tests;

/// <summary>只有 H.265：线路常量、界面文字、码流判断、编码尺寸回退（平台无关）。</summary>
public class ScreenShareCodecPolicyTests
{
    [Fact]
    public void Wire_And_Ui_Text_AreHardwareOnly()
    {
        Assert.Equal("hevc", VideoCodecs.HevcWire);
        Assert.Equal(0x03, VideoCodecs.HevcPacketType);
        Assert.Equal(0x02, VideoCodecs.AudioPacketType);
        Assert.Equal("H.265 硬件编码", VideoCodecs.EncoderDescription);
        Assert.Equal("H.265 硬解", VideoCodecs.DecoderDescription);
        Assert.Equal("H.265", VideoCodecs.DisplayName(VideoCodec.Hevc));
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], Enum.GetValues<VideoCodec>());
        Assert.Equal("H.265 硬件编码", new VideoEncoderInfo(1920, 1080).Description);
        Assert.Contains("H.265 硬件编码器", VideoEncoderPolicy.NoHardwareEncoderMessage);
        Assert.Contains("仍可观看", VideoEncoderPolicy.NoHardwareEncoderMessage);
    }

    [Fact]
    public void EncoderFallbackSize_FitsWithin1920x1200_EvenAligned()
    {
        Assert.False(VideoEncoderPolicy.NeedsFallback(1920, 1200));
        Assert.True(VideoEncoderPolicy.NeedsFallback(3840, 2160));
        Assert.Equal((1920, 1080), VideoEncoderPolicy.FallbackSize(3840, 2160));
        Assert.Equal((1920, 1200), VideoEncoderPolicy.FallbackSize(3840, 2400));
        var (w, h) = VideoEncoderPolicy.FallbackSize(3441, 1441);
        Assert.Equal(0, w % 2);
        Assert.Equal(0, h % 2);
        Assert.True(w <= 1920 && h <= 1200);
        Assert.Equal(TimeSpan.FromSeconds(1), VideoEncoderPolicy.KeyFrameStallTimeout);
    }

    [Fact]
    public void ContainsParameterSets_DetectsVpsAndSps()
    {
        byte[] hevcIdr = [0, 0, 0, 1, 0x40, 0x01, 0x0C, 0, 0, 1, 0x26, 0x01];
        byte[] hevcSpsOnly = [0, 0, 0, 1, 0x42, 0x01, 0x01, 0, 0, 1, 0x26, 0x01];
        byte[] hevcIdrNoVps = [0, 0, 0, 1, 0x26, 0x01];
        // H.264 的 SPS（0x67）在 H.265 里是普通 NAL，不算参数集
        byte[] h264Sps = [0, 0, 0, 1, 0x67, 0x42];

        Assert.True(VideoCodecs.ContainsParameterSets(hevcIdr));
        Assert.True(VideoCodecs.ContainsParameterSets(VideoCodec.Hevc, hevcSpsOnly));
        Assert.False(VideoCodecs.ContainsParameterSets(hevcIdrNoVps));
        Assert.False(VideoCodecs.ContainsParameterSets(h264Sps));
        Assert.True(VideoCodecs.StartsWithStartCode(hevcIdr));
        Assert.False(VideoCodecs.StartsWithStartCode([0, 1, 0x26]));
    }

    [Fact]
    public void Bitrates_DefaultFive_PresetsAndCustomRange()
    {
        Assert.Equal(5, VideoBitrates.Default);
        Assert.Equal([0, 2, 5, 8, 12, 16, 20], VideoBitrates.Options);
        Assert.All(VideoBitrates.Options, mbps => Assert.True(VideoBitrates.IsValidSelection(mbps)));
        Assert.All(VideoBitrates.Ladder, mbps => Assert.True(VideoBitrates.IsValid(mbps)));
        Assert.True(VideoBitrates.IsValid(1));
        Assert.True(VideoBitrates.IsValid(7));
        Assert.True(VideoBitrates.IsValid(100));
        Assert.False(VideoBitrates.IsValid(0));
        Assert.False(VideoBitrates.IsValid(101));
        Assert.Equal("12 Mbps", VideoBitrates.Label(12));
        Assert.Equal("自动", VideoBitrates.Label(0));
        // 旧宿主的下拉：其他观众输入的值列进下拉
        Assert.Equal([0, 2, 5, 7, 8, 12, 16, 20], VideoBitrates.OptionsWith(7));
        Assert.Equal([0, 2, 5, 8, 12, 16, 20], VideoBitrates.OptionsWith(8));
        Assert.Equal([0, 2, 5, 8, 12, 16, 20], VideoBitrates.OptionsWith(0));
        // 旧版本只认 2/4/8/12/16/20：取不超过它的最大一档
        Assert.Equal(2, VideoBitrates.ToLegacy(1));
        Assert.Equal(4, VideoBitrates.ToLegacy(5));
        Assert.Equal(12, VideoBitrates.ToLegacy(15));
        Assert.Equal(20, VideoBitrates.ToLegacy(100));
    }
}

#if WINDOWS
/// <summary>Media Foundation H.265 硬件编解码（Windows 实现）。本机没有可用的显卡编解码器时跳过。</summary>
public class ScreenShareCodecTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData("VSMain", "vs_5_0")]
    [InlineData("PSMain", "ps_5_0")]
    [InlineData("PSCursor", "ps_5_0")]
    public void ViewerShader_CompilesCompleteSource(string entryPoint, string profile)
    {
        using var shader = EmbeddedD3D11Renderer.CompileShader(entryPoint, profile);
        Assert.True(shader.AsSpan().StartsWith("DXBC"u8));
    }

    // 640x360：高度不是 16 的倍数，解码器输出 368 行，可以验证显示区域裁剪
    private const int W = 640;
    private const int H = 360;
    private const byte Y = 120;
    private const byte U = 70;
    private const byte V = 190;

    [Fact]
    public void EncoderCandidates_AreHevcHardwareMftsOnly()
    {
        // 只枚举硬件 MFT（不含同步 / 本地注册的软件编码器），输入 NV12、输出 HEVC
        const uint hardware = 0x00000004, syncMft = 0x00000001, asyncMft = 0x00000002, localMft = 0x00000010, transcodeOnly = 0x00000020;
        Assert.NotEqual(0u, MfVideoEncoder.EnumFlags & hardware);
        Assert.Equal(0u, MfVideoEncoder.EnumFlags & (syncMft | asyncMft | localMft | transcodeOnly));
        Assert.Equal(new Guid("43564548-0000-0010-8000-00AA00389B71"), MfVideoEncoder.OutputSubtype); // MFVideoFormat_HEVC
        Assert.Equal(new Guid("3231564E-0000-0010-8000-00AA00389B71"), MfVideoEncoder.InputSubtype);  // MFVideoFormat_NV12
        Assert.Equal(new Guid("F79EAC7D-E545-4387-BDEE-D647D7BDE42A"), MfVideoEncoder.Category);      // MFT_CATEGORY_VIDEO_ENCODER

        // 没有可以选择编码格式或软件编码的入口
        foreach (var method in typeof(MfVideoEncoder).GetMethods().Where(m => m.Name == nameof(MfVideoEncoder.TryCreate)))
        {
            Assert.DoesNotContain(method.GetParameters(), p => p.ParameterType == typeof(bool)); // 只有“格式”可选，没有软件编码开关
        }
        Assert.Null(typeof(MfVideoEncoder).GetProperty("IsHardware"));
        Assert.Equal(VideoCodec.Hevc, typeof(MfVideoEncoder).GetMethod(nameof(MfVideoEncoder.TryCreate))!.GetParameters()[^1].DefaultValue);

        Assert.Equal(8_000_000u, MfVideoEncoder.ToBitsPerSecond(8));
        Assert.Equal(20_000_000u, MfVideoEncoder.ToBitsPerSecond(20));
        Assert.Equal(1u, MfVideoEncoder.ToBitsPerSecond(0));

        // 枚举结果与能力探测一致：没有硬件编码器时不能共享
        var encoders = MfVideoEncoder.EnumerateHardwareEncoders();
        output.WriteLine(encoders.Count == 0 ? "本机没有 H.265 硬件编码器 MFT" : $"H.265 硬件编码器：{string.Join("、", encoders)}");
        if (encoders.Count == 0)
        {
            Assert.Null(MfVideoEncoder.TryCreate(W, H, 30, VideoBitrates.Default, static (_, _) => { }));
        }
    }

    [Fact]
    public void HardwareHevcEncoder_WhenPresent_ProducesStreamWithParameterSets()
    {
        var frames = EncodeSolidFrames();
        if (frames is null)
        {
            output.WriteLine("跳过：本机没有可用的 H.265 硬件编码器");
            return;
        }
        Assert.NotEmpty(frames);
        Assert.True(VideoCodecs.ContainsParameterSets(frames[0]), "首帧缺少 VPS / SPS");
    }

    [Fact]
    public void HardwareHevcEncoder_WhenPresent_ChangesBitrateAtRuntime_AndKeepsEncoding()
    {
        var frames = new List<byte[]>();
        using var encoder = MfVideoEncoder.TryCreate(W, H, 30, VideoBitrates.Default, (data, _) =>
        {
            lock (frames) frames.Add(data);
        });
        if (encoder is null)
        {
            output.WriteLine("跳过：本机没有可用的 H.265 硬件编码器");
            return;
        }

        Assert.Equal(VideoBitrates.Default, encoder.BitrateMbps);
        FillSolid(encoder.Nv12Buffer, encoder.Width, encoder.Height);
        for (int i = 0; i < 10; i++)
        {
            encoder.EncodeNv12(i * 333_333L, 333_333L);
            Thread.Sleep(30);
        }

        bool changed = encoder.TrySetBitrate(16);
        output.WriteLine(changed ? $"{encoder.Name} 支持运行中改码率（ICodecAPI）" : $"{encoder.Name} 不支持运行中改码率，共享时会按新码率重建编码器");
        Assert.Equal(changed ? 16 : VideoBitrates.Default, encoder.BitrateMbps);
        encoder.RequestKeyFrame(force: true);

        int before;
        lock (frames) before = frames.Count;
        for (int i = 10; i < 25; i++)
        {
            encoder.EncodeNv12(i * 333_333L, 333_333L);
            Thread.Sleep(30);
        }
        Thread.Sleep(300);
        Assert.False(encoder.IsFaulted);
        lock (frames)
        {
            Assert.True(frames.Count > before, "改码率后编码器没有继续输出");
            if (changed)
            {
                // 强制关键帧：改码率之后的输出里有带参数集的关键帧
                Assert.Contains(frames.Skip(before), f => VideoCodecs.ContainsParameterSets(f));
            }
        }
    }

    [Fact]
    public void HardwareHevc_WithD3D11Device_DecodesIntoTextures()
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

            bool profile = WindowsMediaCapabilities.DeviceSupportsDecoderProfile(device, WindowsMediaCapabilities.HevcMainDecoderProfile);
            if (!profile || !MfVideoDecoder.ProbeD3D11(device.NativePointer))
            {
                output.WriteLine("跳过：本机不支持 H.265 D3D11 硬件解码");
                Assert.False(MfVideoDecoder.ProbeD3D11(IntPtr.Zero));
                Assert.Throws<NotSupportedException>(() => MfVideoDecoder.Create(W, H, IntPtr.Zero));
                return;
            }
            var frames = EncodeSolidFrames();
            if (frames is null)
            {
                output.WriteLine("跳过：本机没有可用的 H.265 硬件编码器（无法生成测试码流）");
                return;
            }

            var sink = new CapturingSink(device);
            using (var decoder = MfVideoDecoder.Create(W, H, device.NativePointer))
            {
                int presented = frames.Select((f, i) => decoder.Decode(f, i * 333_333L, sink)).Sum();
                Assert.True(presented > 0, "D3D11 硬件解码没有输出画面");
                Assert.True(decoder.IsHardwareOutput);
                output.WriteLine($"D3D11 硬件解码：{presented} 帧，全部为显存纹理（{sink.TextureFrames}）");
            }

            Assert.Equal((W, H), (sink.Width, sink.Height));
            AssertColor(sink.CenterY, sink.CenterU, sink.CenterV);
        }
    }

    [Fact]
    public void WindowsPlatform_HasNoSharedMemoryViewer_AndProvidesCursorSource()
    {
        var platform = new WindowsScreenSharePlatform();
        // Windows 主程序固定 hwnd 模式：shared_memory 模式不提供观看端（界面提示不支持）
        Assert.Null(platform.CreateViewer(new ViewerHostInfo(ViewportModes.SharedMemory, 0, 800, 600, true), new NullChannel()));
        Assert.Null(platform.CreateViewer(new ViewerHostInfo(ViewportModes.Hwnd, 0, 800, 600, true), new NullChannel()));
        Assert.IsType<WindowsCursorSource>(platform.CursorSource);
        Assert.Null(typeof(ScreenSharePlatform).Assembly.GetType("ScreenShare.Platform.Windows.WindowsSharedMemoryViewer"));
        // IVideoFrameSink：硬件解码的显存纹理入口 + H.264 软件解码的内存帧入口（2.0.3 起）
        Assert.Equal(
            [nameof(IVideoFrameSink.PresentNv12Frame), nameof(IVideoFrameSink.PresentNv12Texture)],
            typeof(IVideoFrameSink).GetMethods().Select(m => m.Name).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>用 H.265 硬件编码器编 15 帧纯色画面；本机没有硬件编码器时返回 null。</summary>
    private static List<byte[]>? EncodeSolidFrames()
    {
        var output = new List<byte[]>();
        var gotOutput = new ManualResetEventSlim();
        using var encoder = MfVideoEncoder.TryCreate(W, H, 30, VideoBitrates.Default, (data, _) =>
        {
            lock (output) output.Add(data);
            gotOutput.Set();
        });
        if (encoder is null) return null;

        FillSolid(encoder.Nv12Buffer, encoder.Width, encoder.Height);
        for (int i = 0; i < 15; i++)
        {
            encoder.EncodeNv12(i * 333_333L, 333_333L);
            Thread.Sleep(30); // 异步编码器在事件线程上输出
        }
        gotOutput.Wait(TimeSpan.FromSeconds(2));
        Assert.False(encoder.IsFaulted);
        lock (output) return [.. output];
    }

    private static void FillSolid(byte[] nv12, int width, int height)
    {
        Array.Fill(nv12, Y, 0, width * height);
        for (int i = width * height; i + 1 < nv12.Length; i += 2)
        {
            nv12[i] = U;
            nv12[i + 1] = V;
        }
    }

    private static void AssertColor(byte y, byte u, byte v)
    {
        Assert.InRange(y, Y - 8, Y + 8);
        Assert.InRange(u, U - 8, U + 8);
        Assert.InRange(v, V - 8, V + 8);
    }

    private sealed class NullChannel : IViewportChannel
    {
        public Task AttachSurfaceAsync(string path) => Task.CompletedTask;

        public void NotifyFrame(int slot, long seq, int width, int height)
        {
        }

        public void SendCursor(UiViewportCursorParams cursor)
        {
        }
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

        /// <summary>H.265 只走硬件解码，这里不应收到内存帧。</summary>
        public void PresentNv12Frame(IntPtr data, int stride, int planeHeight, int width, int height) =>
            throw new InvalidOperationException("H.265 解码不应输出内存帧");
    }
}
#endif
