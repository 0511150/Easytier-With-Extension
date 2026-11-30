using EasyTierExt.Contracts.Ipc;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Linux;
using ScreenShare.Platform.MacOS;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// Linux / macOS（ffmpeg 子进程）的 H.264 备用格式：Annex B 切分与关键帧判断、ffmpeg 命令行、能力判断（只有 H.265 / 只有 H.264 / 两者 / 都没有）、
/// 提示文字，以及 <see cref="H264ProbeSample"/> 生成的 I_PCM 探测样本的码流结构。这些代码在 Windows 上只做编译与单元测试验证。
/// </summary>
public class ScreenShareH264UnixTests
{
    // ---------------- Annex B（H.264） ----------------

    private static byte[] Nal(params byte[] bytes) => [0, 0, 0, 1, .. bytes];

    private static readonly byte[] Sps = Nal(0x67, 0x42, 0xC0, 0x1E, 0xDA);
    private static readonly byte[] Pps = Nal(0x68, 0xCE, 0x3C, 0x80 | 0x01);
    // first_mb_in_slice = 0 → NAL 头之后首位为 1
    private static readonly byte[] IdrFirst = Nal(0x65, 0x88, 0x84, 0x21);
    // 同一幅图像的第二个片：first_mb_in_slice > 0 → 首位为 0
    private static readonly byte[] IdrSecond = Nal(0x65, 0x04, 0x11);
    private static readonly byte[] PFirst = Nal(0x41, 0x9A, 0x24, 0x6C);
    private static readonly byte[] Sei = Nal(0x06, 0x05, 0x01, 0x80);

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    [Fact]
    public void AnnexB_H264_NalClassification()
    {
        var h = VideoCodec.H264;
        Assert.Equal(7, AnnexB.NalType(h, 0x67));
        Assert.Equal(8, AnnexB.NalType(h, 0x68));
        Assert.Equal(5, AnnexB.NalType(h, 0x65));
        Assert.Equal(9, AnnexB.NalType(h, 0x09));
        Assert.True(AnnexB.IsVcl(h, 1) && AnnexB.IsVcl(h, 5));
        Assert.False(AnnexB.IsVcl(h, 6) || AnnexB.IsVcl(h, 7) || AnnexB.IsVcl(h, 9) || AnnexB.IsVcl(h, 0));
        Assert.True(AnnexB.IsKeyFrameNal(h, 5));
        Assert.False(AnnexB.IsKeyFrameNal(h, 1));
        Assert.True(AnnexB.IsParameterSet(h, 7) && AnnexB.IsParameterSet(h, 8));
        Assert.False(AnnexB.IsParameterSet(h, 33));
        Assert.True(AnnexB.IsLeadingParameterSet(h, 7));
        Assert.False(AnnexB.IsLeadingParameterSet(h, 8));
        Assert.True(AnnexB.IsAccessUnitDelimiter(h, 9));
        Assert.False(AnnexB.IsAccessUnitDelimiter(h, 35));
        foreach (int t in new[] { 6, 7, 8, 9, 14, 15, 16, 17, 18 }) Assert.True(AnnexB.StartsNewAccessUnit(h, t), $"type {t}");
        foreach (int t in new[] { 1, 5, 10, 12 }) Assert.False(AnnexB.StartsNewAccessUnit(h, t), $"type {t}");

        // H.264 的 AUD：00 00 00 01 09 F0
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x09, 0xF0 }, AnnexB.H264AccessUnitDelimiter);
        Assert.Same(AnnexB.H264AccessUnitDelimiter, AnnexB.AccessUnitDelimiterOf(VideoCodec.H264));
        Assert.Same(AnnexB.AccessUnitDelimiter, AnnexB.AccessUnitDelimiterOf(VideoCodec.Hevc));

        // “图像的第一个片”：一字节 NAL 头之后的首位
        Assert.True(AnnexB.IsFirstSliceOfPicture(h, new byte[] { 0x65, 0x88 }));
        Assert.False(AnnexB.IsFirstSliceOfPicture(h, new byte[] { 0x65, 0x04 }));
        Assert.False(AnnexB.IsFirstSliceOfPicture(h, new byte[] { 0x65 }));
        // H.265 行为不变：两字节 NAL 头之后的首位
        Assert.True(AnnexB.IsFirstSliceOfPicture(new byte[] { 0x26, 0x01, 0x80 }));
        Assert.False(AnnexB.IsFirstSliceOfPicture(new byte[] { 0x26, 0x01, 0x00 }));
        Assert.Equal(AnnexB.NalType(0x26), AnnexB.NalType(VideoCodec.Hevc, 0x26));
    }

    [Fact]
    public void AnnexB_H264_AuDelimiterStripped()
    {
        var frame = Concat(Sps, Pps, IdrFirst);
        byte[] withAud = [.. AnnexB.H264AccessUnitDelimiter, .. frame];
        Assert.Equal(frame, AnnexB.StripLeadingAccessUnitDelimiter(VideoCodec.H264, withAud).ToArray());
        Assert.Equal(frame, AnnexB.StripLeadingAccessUnitDelimiter(VideoCodec.H264, frame).ToArray());
        Assert.True(AnnexB.StripLeadingAccessUnitDelimiter(VideoCodec.H264, AnnexB.H264AccessUnitDelimiter).IsEmpty);
        // 按 H.265 解释时 H.264 的 AUD（类型 9 → H.265 类型 4）不是分隔符，原样保留
        Assert.Equal(withAud, AnnexB.StripLeadingAccessUnitDelimiter(VideoCodec.Hevc, withAud).ToArray());
    }

    [Fact]
    public void VideoCodecs_H264_KeyFrameAndParameterSetDetection_AgreeWithSplitter()
    {
        var key = Concat(Sps, Pps, IdrFirst);
        Assert.True(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, key));
        Assert.True(VideoCodecs.ContainsParameterSets(VideoCodec.H264, key));
        Assert.False(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, PFirst));
        Assert.False(VideoCodecs.ContainsParameterSets(VideoCodec.H264, PFirst));
        // 只有 IDR、没有参数集：关键帧但没有参数集
        Assert.True(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, IdrFirst));
        Assert.False(VideoCodecs.ContainsParameterSets(VideoCodec.H264, IdrFirst));
    }

    private static List<EncodedAccessUnit> SplitH264(byte[] stream, int chunk, bool flush = true)
    {
        var splitter = new AnnexBAccessUnitSplitter(VideoCodec.H264);
        var units = new List<EncodedAccessUnit>();
        for (int i = 0; i < stream.Length; i += chunk)
        {
            splitter.Push(stream.AsSpan(i, Math.Min(chunk, stream.Length - i)), units);
        }
        if (flush) splitter.Flush(units);
        return units;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(1000)]
    public void Splitter_H264_SplitsAccessUnitsAtAnyChunking(int chunk)
    {
        // AU0：SPS PPS IDR（两个片）；AU1：P；AU2：SEI + P（SEI 开始新访问单元）；AU3：AUD + IDR（无参数集）
        var au0 = Concat(Sps, Pps, IdrFirst, IdrSecond);
        var au1 = PFirst;
        var au2 = Concat(Sei, PFirst);
        var au3 = Concat(AnnexB.H264AccessUnitDelimiter, IdrFirst);
        var units = SplitH264(Concat(au0, au1, au2, au3), chunk);

        Assert.Equal(4, units.Count);
        Assert.Equal(au0, units[0].Data);
        Assert.True(units[0].IsKeyFrame);
        Assert.True(units[0].HasParameterSets);
        Assert.Equal(au1, units[1].Data);
        Assert.False(units[1].IsKeyFrame);
        Assert.False(units[1].HasParameterSets);
        Assert.Equal(au2, units[2].Data);
        Assert.False(units[2].IsKeyFrame);
        Assert.Equal(au3, units[3].Data);
        Assert.True(units[3].IsKeyFrame);
        Assert.False(units[3].HasParameterSets);
    }

    [Fact]
    public void Splitter_H264_CachesParameterSets_AndRepairsKeyFramesWithoutThem()
    {
        var splitter = new AnnexBAccessUnitSplitter(VideoCodec.H264);
        Assert.Equal(VideoCodec.H264, splitter.Codec);
        var units = new List<EncodedAccessUnit>();
        splitter.Push(Concat(Sps, Pps, IdrFirst, PFirst, IdrFirst), units);
        splitter.Flush(units);
        Assert.Equal(3, units.Count);

        // SPS(7) + PPS(8) 按类型顺序拼接，各带四字节起始码
        Assert.Equal(Concat(Sps, Pps), splitter.CachedParameterSets);

        var repaired = AnnexB.EnsureParameterSets(units[2], splitter.CachedParameterSets);
        Assert.True(repaired.HasParameterSets);
        Assert.Equal(Concat(Sps, Pps, IdrFirst), repaired.Data);
        Assert.True(VideoCodecs.ContainsParameterSets(VideoCodec.H264, repaired.Data));
        // 已带参数集的关键帧与非关键帧原样返回
        Assert.Same(units[0].Data, AnnexB.EnsureParameterSets(units[0], splitter.CachedParameterSets).Data);
        Assert.Same(units[1].Data, AnnexB.EnsureParameterSets(units[1], splitter.CachedParameterSets).Data);

        // 只有 SPS 没有 PPS 时不算完整
        var partial = new AnnexBAccessUnitSplitter(VideoCodec.H264);
        partial.Push(Concat(Sps, IdrFirst), []);
        partial.Flush([]);
        Assert.Null(partial.CachedParameterSets);
    }

    [Fact]
    public void Splitter_H264_TryCompletePicture_EmitsPendingSliceWithoutWaitingForNextFrame()
    {
        var splitter = new AnnexBAccessUnitSplitter(VideoCodec.H264);
        var units = new List<EncodedAccessUnit>();
        splitter.Push(Concat(Sps, Pps, IdrFirst), units);
        Assert.Empty(units);
        Assert.True(splitter.TryCompletePicture(units));
        var unit = Assert.Single(units);
        Assert.True(unit.IsKeyFrame);
        Assert.True(unit.HasParameterSets);
        Assert.Equal(Concat(Sps, Pps, IdrFirst), unit.Data);

        // 只有参数集（没有图像数据）时保持不动
        var idle = new AnnexBAccessUnitSplitter(VideoCodec.H264);
        idle.Push(Concat(Sps, Pps), []);
        Assert.False(idle.TryCompletePicture([]));
    }

    [Fact]
    public void Splitter_Hevc_BehaviourUnchanged()
    {
        // H.265：VPS(40 01) SPS(42 01) PPS(44 01) IDR_W_RADL(26 01，first_slice=1) | TRAIL_R(02 01，first_slice=1)
        byte[] vps = Nal(0x40, 0x01, 0x0C), sps = Nal(0x42, 0x01, 0x01), pps = Nal(0x44, 0x01, 0xC1);
        byte[] idr = Nal(0x26, 0x01, 0xAF, 0x08), trail = Nal(0x02, 0x01, 0xD0, 0x09);
        var splitter = new AnnexBAccessUnitSplitter();
        Assert.Equal(VideoCodec.Hevc, splitter.Codec);
        var units = new List<EncodedAccessUnit>();
        splitter.Push(Concat(vps, sps, pps, idr, trail), units);
        splitter.Flush(units);
        Assert.Equal(2, units.Count);
        Assert.True(units[0].IsKeyFrame);
        Assert.True(units[0].HasParameterSets);
        Assert.False(units[1].IsKeyFrame);
        Assert.Equal(Concat(vps, sps, pps), splitter.CachedParameterSets);
    }

    // ---------------- ffmpeg 命令行 ----------------

    private static FfmpegEncodeRequest EncodeRequest(FfmpegEncoderProfile profile) => new(
        profile,
        ["-f", "x11grab", "-framerate", "30", "-video_size", "1920x1080", "-i", ":0.0+0,0"],
        1920, 1080, 1920, 1080, 30, 8,
        FfmpegVideoStreamer.KeyFrameIntervalSeconds, new Version(6, 1));

    [Fact]
    public void EncoderProfiles_H264_MirrorHevcWithHighProfile()
    {
        var pairs = new (FfmpegEncoderProfile Hevc, FfmpegEncoderProfile H264, string Name)[]
        {
            (FfmpegEncoderProfiles.Nvenc, FfmpegEncoderProfiles.H264Nvenc, "h264_nvenc"),
            (FfmpegEncoderProfiles.Vaapi(), FfmpegEncoderProfiles.H264Vaapi(), "h264_vaapi"),
            (FfmpegEncoderProfiles.Qsv, FfmpegEncoderProfiles.H264Qsv, "h264_qsv"),
            (FfmpegEncoderProfiles.VideoToolbox, FfmpegEncoderProfiles.H264VideoToolbox, "h264_videotoolbox"),
        };
        foreach (var (hevc, h264, name) in pairs)
        {
            Assert.Equal(name, h264.Name);
            Assert.Equal(VideoCodec.H264, h264.Codec);
            Assert.Equal(VideoCodec.Hevc, hevc.Codec);
            Assert.Equal(hevc.GlobalArgs, h264.GlobalArgs);
            Assert.Equal(hevc.PixelFormat, h264.PixelFormat);
            Assert.Equal(hevc.UploadFilter, h264.UploadFilter);
            // 私有参数 = HEVC 的 + 档次 high
            Assert.Equal([.. hevc.CodecArgs, "-profile:v", "high"], h264.CodecArgs);
            // ForName 能按 h264_* 名取回
            Assert.Equal(h264.Name, FfmpegEncoderProfiles.ForName(name).Name);
            Assert.Equal(h264.CodecArgs, FfmpegEncoderProfiles.ForName(name).CodecArgs);
            Assert.Equal(VideoCodec.H264, FfmpegEncoderProfiles.ForName(name).Codec);
        }
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD129"], FfmpegEncoderProfiles.ForName("h264_vaapi", "/dev/dri/renderD129").GlobalArgs);
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD129"], FfmpegEncoderProfiles.H264Vaapi("/dev/dri/renderD129").GlobalArgs);
        Assert.Equal(VideoCodec.Hevc, FfmpegEncoderProfiles.ForName("something_else").Codec);

        Assert.Equal("h264", FfmpegEncoderProfiles.FormatName(VideoCodec.H264));
        Assert.Equal("hevc", FfmpegEncoderProfiles.FormatName(VideoCodec.Hevc));
        Assert.Equal("h264_nvenc", FfmpegEncoderProfiles.EncoderName(VideoCodec.H264, "nvenc"));
        Assert.Equal("hevc_qsv", FfmpegEncoderProfiles.EncoderName(VideoCodec.Hevc, "qsv"));
    }

    [Fact]
    public void BuildEncode_H264_OutputsAnnexBH264_PerVendor()
    {
        foreach (var profile in new[]
        {
            FfmpegEncoderProfiles.H264Nvenc, FfmpegEncoderProfiles.H264Vaapi(), FfmpegEncoderProfiles.H264Qsv, FfmpegEncoderProfiles.H264VideoToolbox
        })
        {
            var args = FfmpegArgs.BuildEncode(EncodeRequest(profile));
            string joined = string.Join(' ', args);
            Assert.Contains($"-c:v {profile.Name} ", joined);
            Assert.Contains("-profile:v high", joined);
            Assert.EndsWith("-f h264 pipe:1", joined);
            Assert.DoesNotContain("hevc", joined);
            Assert.Contains("-bf 0", joined);
            Assert.Contains("-force_key_frames", joined);
            Assert.Contains("-b:v 8000k", joined);
        }

        // VAAPI：设备参数在输入之前，滤镜链末尾上传
        var vaapi = string.Join(' ', FfmpegArgs.BuildEncode(EncodeRequest(FfmpegEncoderProfiles.H264Vaapi())));
        Assert.True(vaapi.IndexOf("-vaapi_device", StringComparison.Ordinal) < vaapi.IndexOf("-f x11grab", StringComparison.Ordinal));
        Assert.Contains("format=nv12,hwupload", vaapi);
        // NVENC：yuv420p + 低延迟参数（H.264 与 H.265 相同）
        var nvenc = string.Join(' ', FfmpegArgs.BuildEncode(EncodeRequest(FfmpegEncoderProfiles.H264Nvenc)));
        Assert.Contains("-preset p1 -tune ull -zerolatency 1 -delay 0 -rc cbr -forced-idr 1", nvenc);
        Assert.Contains("format=yuv420p", nvenc);
        // VideoToolbox：实时、不允许软件编码
        Assert.Contains("-c:v h264_videotoolbox -realtime 1 -allow_sw 0 -profile:v high", string.Join(' ', FfmpegArgs.BuildEncode(EncodeRequest(FfmpegEncoderProfiles.H264VideoToolbox))));

        // H.265 命令行不变
        var hevc = string.Join(' ', FfmpegArgs.BuildEncode(EncodeRequest(FfmpegEncoderProfiles.Nvenc)));
        Assert.EndsWith("-f hevc pipe:1", hevc);
        Assert.DoesNotContain("-profile:v", hevc);
    }

    [Fact]
    public void BuildEncode_H264Nvenc_OldFfmpegUsesLegacyPresetAndKeepsProfile()
    {
        var args = FfmpegEncoderProfiles.CodecArgsFor(FfmpegEncoderProfiles.H264Nvenc, new Version(4, 2));
        Assert.Equal(["-preset", "llhp", "-zerolatency", "1", "-delay", "0", "-rc", "cbr", "-forced-idr", "1", "-profile:v", "high"], args);
        Assert.Equal(FfmpegEncoderProfiles.H264Nvenc.CodecArgs, FfmpegEncoderProfiles.CodecArgsFor(FfmpegEncoderProfiles.H264Nvenc, new Version(6, 0)));
    }

    [Fact]
    public void BuildDecode_H264_UsesH264InputAndSameHardwareSetup()
    {
        var vaapi = new FfmpegHardwareDecoder("vaapi:/dev/dri/renderD128", ["-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128"], "vaapi");
        var cuda = new FfmpegHardwareDecoder("cuda", ["-hwaccel", "cuda"], "cuda");
        var vt = new FfmpegHardwareDecoder("videotoolbox", ["-hwaccel", "videotoolbox"], "videotoolbox_vld");
        foreach (var hw in new[] { vaapi, cuda, vt })
        {
            string h264 = string.Join(' ', FfmpegArgs.BuildDecode(1920, 1080, hw, new Version(6, 1), VideoCodec.H264));
            string hevc = string.Join(' ', FfmpegArgs.BuildDecode(1920, 1080, hw, new Version(6, 1)));
            Assert.Contains("-f h264 -i pipe:0", h264);
            Assert.DoesNotContain("hevc", h264);
            Assert.Contains($"-hwaccel_output_format {hw.HardwareFormat}", h264);
            Assert.Contains("-vf hwdownload,format=nv12,scale=1920:1080:flags=bilinear,format=bgra", h264); // 强制硬件帧再下载：不会静默软解
            Assert.Contains(string.Join(' ', hw.Args), h264);
            Assert.Contains("-flags low_delay", h264);
            // 除封装名外与 H.265 的命令行完全相同
            Assert.Equal(hevc.Replace("-f hevc", "-f h264"), h264);
            Assert.Contains("-f hevc -i pipe:0", hevc);
        }
    }

    [Fact]
    public void DecoderOptions_PerCodec()
    {
        var hw = new FfmpegHardwareDecoder("cuda", ["-hwaccel", "cuda"], "cuda");
        Assert.False(FfmpegDecoderOptions.None.Supports(VideoCodec.Hevc));
        Assert.False(FfmpegDecoderOptions.None.Supports(VideoCodec.H264));
        Assert.Null(FfmpegDecoderOptions.None.For(VideoCodec.H264));

        var onlyHevc = new FfmpegDecoderOptions(hw);
        Assert.True(onlyHevc.SupportsHardware);
        Assert.True(onlyHevc.Supports(VideoCodec.Hevc));
        Assert.False(onlyHevc.Supports(VideoCodec.H264));

        var onlyH264 = new FfmpegDecoderOptions(null, hw);
        Assert.False(onlyH264.SupportsHardware); // 旧成员只看 H.265
        Assert.True(onlyH264.Supports(VideoCodec.H264));
        Assert.Same(hw, onlyH264.For(VideoCodec.H264));
        Assert.Null(onlyH264.For(VideoCodec.Hevc));

        var both = new FfmpegDecoderOptions(hw, hw);
        Assert.True(both.Supports(VideoCodec.Hevc) && both.Supports(VideoCodec.H264));
    }

    [Fact]
    public void FfmpegInfo_Minimal_HasHevcAndH264Decoders()
    {
        var info = FfmpegInfo.Minimal("ffmpeg");
        Assert.True(info.HasDecoder("hevc"));
        Assert.True(info.HasDecoder("h264"));
        Assert.False(info.HasEncoder("h264_nvenc"));
    }

    [Fact]
    public void FfmpegVideoViewer_SupportsAndCreatesDecodersPerCodec()
    {
        var ffmpeg = new FfmpegInfo("/no/such/ffmpeg", new Version(7, 1),
            new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(["hevc", "h264"], StringComparer.Ordinal),
            new HashSet<string>(["vaapi"], StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        var hw = new FfmpegHardwareDecoder("vaapi:/dev/dri/renderD128", ["-hwaccel", "vaapi"], "vaapi");
        var dir = Path.Combine(Path.GetTempPath(), "easytier-h264-viewer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var viewer = new FfmpegVideoViewer(new SharedMemoryViewportPresenter(new NullViewportChannel(), dir), ffmpeg, new FfmpegDecoderOptions(null, hw));
            Assert.False(viewer.SupportsHardwareDecoding());
            Assert.False(viewer.SupportsHardwareDecoding(VideoCodec.Hevc));
            Assert.True(viewer.SupportsHardwareDecoding(VideoCodec.H264));
            // 旧成员只管 H.265；不能硬解的格式不创建解码器；能硬解但 ffmpeg 无法启动时返回 null（不抛异常）
            Assert.Null(viewer.CreateDecoder(1280, 720));
            Assert.Null(viewer.CreateDecoder(VideoCodec.Hevc, 1280, 720));
            Assert.Null(viewer.CreateDecoder(VideoCodec.H264, 1280, 720));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class NullViewportChannel : IViewportChannel
    {
        public Task AttachSurfaceAsync(string path) => Task.CompletedTask;

        public void NotifyFrame(int slot, long seq, int width, int height)
        {
        }

        public void SendCursor(UiViewportCursorParams cursor)
        {
        }
    }

    // ---------------- Linux ----------------

    private static LinuxCapabilityInputs LinuxBase() => new()
    {
        IsLinux = true,
        FfmpegFound = true,
        HasX11Grab = true,
        HasVaapiHwAccel = true,
        RenderNodeCount = 1,
        Session = LinuxDisplayServer.X11,
        Display = ":0",
        X11 = LinuxX11Status.Connected,
        HasXTest = true,
        HasPulseInput = true,
        PulseServerAvailable = true,
        EncoderProbe = LinuxProbeState.Failed,
        DecoderProbe = LinuxProbeState.Failed,
        H264EncoderProbe = LinuxProbeState.Failed,
        H264DecoderProbe = LinuxProbeState.Failed
    };

    private static LinuxCapabilityInputs LinuxHevcOk(LinuxCapabilityInputs i) => i with
    {
        HasHevcVaapiEncoder = true,
        HasHevcDecoder = true,
        EncoderProbe = LinuxProbeState.Succeeded,
        DecoderProbe = LinuxProbeState.Succeeded
    };

    private static LinuxCapabilityInputs LinuxH264Ok(LinuxCapabilityInputs i) => i with
    {
        HasH264VaapiEncoder = true,
        HasH264Decoder = true,
        H264EncoderProbe = LinuxProbeState.Succeeded,
        H264DecoderProbe = LinuxProbeState.Succeeded
    };

    private static void AssertCodecListsConsistent(ScreenShareCapabilities caps, bool windowShare = true)
    {
        Assert.Equal(caps.CanShareScreen, caps.EncodeCodecs.Count > 0);
        if (windowShare) Assert.Equal(caps.CanShareWindow, caps.EncodeCodecs.Count > 0); // macOS 首版不支持共享窗口
        Assert.Equal(caps.CanView, caps.DecodeCodecs.Count > 0);
    }

    [Fact]
    public void LinuxCapabilities_OnlyHevc()
    {
        var caps = LinuxCapabilities.Build(LinuxHevcOk(LinuxBase()));
        Assert.True(caps.CanShare);
        Assert.True(caps.CanView);
        Assert.Equal([VideoCodec.Hevc], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc], caps.DecodeCodecs);
        Assert.DoesNotContain(LinuxHints.H264ShareNotice, caps.Notices);
        Assert.DoesNotContain(LinuxHints.H264ViewNotice, caps.Notices);
        AssertCodecListsConsistent(caps);
    }

    [Fact]
    public void LinuxCapabilities_OnlyH264_SharesAndViewsWithInfoNotices()
    {
        var caps = LinuxCapabilities.Build(LinuxH264Ok(LinuxBase()));
        Assert.True(caps.CanShare);
        Assert.True(caps.CanView);
        Assert.Null(caps.ScreenShareHint);
        Assert.Null(caps.ViewHint);
        Assert.Equal([VideoCodec.H264], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.DecodeCodecs);
        Assert.Contains(LinuxHints.H264ShareNotice, caps.Notices);
        Assert.Contains(LinuxHints.H264ViewNotice, caps.Notices);
        Assert.Equal(NoticeSeverity.Info, LinuxHints.H264ShareNotice.Severity);
        Assert.Equal(NoticeSeverity.Info, LinuxHints.H264ViewNotice.Severity);
        Assert.Contains("H.264", LinuxHints.H264ShareNotice.Message);
        Assert.Contains("没有可用的 H.265 硬件编码", LinuxHints.H264ShareNotice.Message);
        Assert.Contains("没有可用的 H.265 硬件解码", LinuxHints.H264ViewNotice.Message);
        Assert.Contains("画质略低", LinuxHints.H264ShareNotice.Message);
        // 不需要驱动提示
        Assert.DoesNotContain(LinuxHints.HardwareDriverNotice, caps.Notices);
        AssertCodecListsConsistent(caps);
    }

    [Fact]
    public void LinuxCapabilities_Both_ListsHevcFirst()
    {
        var caps = LinuxCapabilities.Build(LinuxH264Ok(LinuxHevcOk(LinuxBase())));
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], caps.DecodeCodecs);
        Assert.DoesNotContain(LinuxHints.H264ShareNotice, caps.Notices);
        Assert.DoesNotContain(LinuxHints.H264ViewNotice, caps.Notices);
        AssertCodecListsConsistent(caps);
    }

    [Fact]
    public void LinuxCapabilities_HevcEncodeButOnlyH264Decode_MixedLists()
    {
        var inputs = LinuxBase() with
        {
            HasHevcVaapiEncoder = true,
            EncoderProbe = LinuxProbeState.Succeeded,
            HasH264Decoder = true,
            H264DecoderProbe = LinuxProbeState.Succeeded
        };
        var caps = LinuxCapabilities.Build(inputs);
        Assert.Equal([VideoCodec.Hevc], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.DecodeCodecs);
        Assert.DoesNotContain(LinuxHints.H264ShareNotice, caps.Notices);
        Assert.Contains(LinuxHints.H264ViewNotice, caps.Notices);
        AssertCodecListsConsistent(caps);
    }

    [Fact]
    public void LinuxCapabilities_Neither_KeepsGuidanceAndMentionsBothCodecs()
    {
        // ffmpeg 两种编码器 / 解码器都没有：换 ffmpeg，不提示装驱动
        var lacks = LinuxCapabilities.Build(LinuxBase());
        Assert.False(lacks.CanShare);
        Assert.False(lacks.CanView);
        Assert.Empty(lacks.EncodeCodecs);
        Assert.Empty(lacks.DecodeCodecs);
        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + LinuxHints.FfmpegNoAnyHardwareEncoder + UnixDependencyHints.SoftwareEncoderHint, lacks.ScreenShareHint);
        Assert.Contains("H.265 / H.264", lacks.ScreenShareHint);
        Assert.StartsWith(ScreenShareProtocol.NoDecoderMessage, lacks.ViewHint);
        Assert.Contains("H.265 / H.264", ScreenShareProtocol.NoDecoderMessage);
        Assert.DoesNotContain(LinuxHints.HardwareDriverNotice, lacks.Notices);
        AssertCodecListsConsistent(lacks);

        // 两种都编译了、实测都失败：与驱动有关，提示装驱动
        var failed = LinuxCapabilities.Build(LinuxBase() with
        {
            HasHevcVaapiEncoder = true,
            HasHevcDecoder = true,
            HasH264VaapiEncoder = true,
            HasH264Decoder = true
        });
        Assert.False(failed.CanShare);
        Assert.StartsWith(VideoEncoderPolicy.NoAnyEncoderMessage, failed.ScreenShareHint);
        Assert.Contains("均无法进行 H.265 编码", failed.ScreenShareHint);
        Assert.Contains(LinuxHints.HardwareDriverNotice, failed.Notices);
        // 2.0.3 起：硬件解码都失败但 ffmpeg 有 h264 解码器，改用 H.264 软件解码观看
        Assert.True(failed.CanView);
        Assert.Null(failed.ViewHint);
        Assert.Equal([VideoCodec.H264], failed.DecodeCodecs);
        Assert.Equal([VideoCodec.H264], failed.SoftwareDecodeCodecs);
        Assert.Contains(LinuxHints.SoftwareViewNotice, failed.Notices);
        AssertCodecListsConsistent(failed);

        // 只有 H.264 的 ffmpeg 组件、实测失败：原因按 H.264 说明
        var h264Failed = LinuxCapabilities.Build(LinuxBase() with { HasH264VaapiEncoder = true, HasH264Decoder = true });
        Assert.Contains("均无法进行 H.264 编码", h264Failed.ScreenShareHint);
        Assert.Null(h264Failed.ViewHint); // 有 h264 解码器：改用软件解码观看
        Assert.Equal([VideoCodec.H264], h264Failed.SoftwareDecodeCodecs);
    }

    [Fact]
    public void LinuxCapabilities_PendingProbes_UseCandidatesPerCodec()
    {
        var pending = LinuxBase() with
        {
            EncoderProbe = LinuxProbeState.Pending,
            DecoderProbe = LinuxProbeState.Pending,
            H264EncoderProbe = LinuxProbeState.Pending,
            H264DecoderProbe = LinuxProbeState.Pending,
            HasH264NvencEncoder = true,
            HasH264Decoder = true
        };
        Assert.True(pending.HasH264HardwareEncoderCandidates);
        Assert.True(pending.HasH264HardwareDecoderCandidates);
        Assert.True(pending.CanEncodeH264Hardware);
        Assert.True(pending.CanDecodeH264Hardware);
        Assert.False(pending.CanEncodeHevcHardware);
        Assert.False(pending.CanDecodeHevcHardware);
        Assert.Equal([VideoCodec.H264], pending.EncodeCodecs);

        // 实测结果优先于候选
        Assert.False((pending with { H264EncoderProbe = LinuxProbeState.Failed }).CanEncodeH264Hardware);
        Assert.True((LinuxBase() with { H264DecoderProbe = LinuxProbeState.Succeeded }).CanDecodeH264Hardware);
        // 没有渲染节点时 VAAPI 候选不算
        Assert.False((LinuxBase() with { H264EncoderProbe = LinuxProbeState.Pending, HasH264VaapiEncoder = true, RenderNodeCount = 0 }).CanEncodeH264Hardware);
    }

    [Fact]
    public void LinuxCapabilities_WaylandWithBoth_CannotShareButCanView()
    {
        var caps = LinuxCapabilities.Build(LinuxH264Ok(LinuxHevcOk(LinuxBase() with { Session = LinuxDisplayServer.Wayland })));
        Assert.False(caps.CanShare);
        Assert.True(caps.CanView);
        Assert.Empty(caps.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], caps.DecodeCodecs);
        AssertCodecListsConsistent(caps);
    }

    [Fact]
    public void LinuxHints_ProblemTextsFollowCodec()
    {
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoHardwareEncoder, false), LinuxHints.HardwareEncoderProblem(false, false, false, 1));
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoH264HardwareEncoder, false), LinuxHints.HardwareEncoderProblem(false, false, false, 1, VideoCodec.H264));
        Assert.Contains("h264_vaapi / h264_nvenc / h264_qsv", LinuxHints.FfmpegNoH264HardwareEncoder);
        Assert.Contains("hevc_vaapi", LinuxHints.FfmpegNoAnyHardwareEncoder);
        Assert.Contains("h264_nvenc", LinuxHints.FfmpegNoAnyHardwareEncoder);
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.NoRenderNode, true), LinuxHints.HardwareEncoderProblem(true, false, false, 0, VideoCodec.H264));
        Assert.StartsWith("已尝试 VAAPI / NVENC 硬件编码，均无法进行 H.264 编码：", LinuxHints.HardwareEncoderProblem(true, true, false, 1, VideoCodec.H264).Reason);

        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoH264Decoder, false), LinuxHints.HardwareDecoderProblem(false, true, true, 1, VideoCodec.H264));
        Assert.Equal(new LinuxHardwareCodecProblem(LinuxHints.FfmpegNoHevcDecoder, false), LinuxHints.HardwareDecoderProblem(false, true, true, 1));
        Assert.StartsWith("已尝试 CUDA 硬件解码，均无法解码 H.264：", LinuxHints.HardwareDecoderProblem(true, true, true, 0, VideoCodec.H264).Reason);

        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + "原因" + UnixDependencyHints.SoftwareEncoderHint, LinuxHints.EncoderMissingAny(new LinuxHardwareCodecProblem("原因", false)));
        Assert.Contains("H.264", LinuxHints.HardwareDriverAdvice);
        Assert.Contains("HEVC", LinuxHints.HardwareDriverAdvice);
    }

    private static FfmpegInfo LinuxFfmpeg(string[] encoders, string[]? hwaccels = null, string[]? inputs = null) =>
        new("/usr/bin/ffmpeg", new Version(6, 1),
            new HashSet<string>(encoders, StringComparer.Ordinal),
            new HashSet<string>(["hevc", "h264"], StringComparer.Ordinal),
            new HashSet<string>(hwaccels ?? ["vaapi"], StringComparer.Ordinal),
            new HashSet<string>(inputs ?? ["x11grab"], StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal));

    [Fact]
    public void LinuxMediaDevices_H264Candidates_FollowPreferenceOrder()
    {
        var ffmpeg = LinuxFfmpeg(["hevc_vaapi", "h264_vaapi", "h264_nvenc", "h264_qsv", "hevc_nvenc"]);
        string[] nodes = ["/dev/dri/renderD128", "/dev/dri/renderD129"];

        Assert.Equal(
            ["h264_vaapi", "h264_vaapi", "h264_nvenc", "h264_qsv"],
            LinuxMediaDevices.HardwareEncoderCandidates(ffmpeg, nodes, VideoCodec.H264).Select(p => p.Name));
        Assert.Equal(
            ["hevc_vaapi", "hevc_vaapi", "hevc_nvenc"],
            LinuxMediaDevices.HardwareEncoderCandidates(ffmpeg, nodes).Select(p => p.Name));
        Assert.All(LinuxMediaDevices.HardwareEncoderCandidates(ffmpeg, nodes, VideoCodec.H264), p => Assert.Equal(VideoCodec.H264, p.Codec));
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD129"], LinuxMediaDevices.HardwareEncoderCandidates(ffmpeg, nodes, VideoCodec.H264)[1].GlobalArgs);
        Assert.Empty(LinuxMediaDevices.HardwareEncoderCandidates(LinuxFfmpeg(["hevc_nvenc"]), nodes, VideoCodec.H264));

        // 没有 lavfi 时不实测：给出未经确认的候选（VAAPI 只给第一个渲染节点），两种格式分别处理
        var unconfirmed = LinuxMediaDevices.ProbeAllHardwareEncoders(ffmpeg, nodes);
        Assert.Equal(["hevc_vaapi", "hevc_nvenc", "h264_vaapi", "h264_nvenc", "h264_qsv"], unconfirmed.Select(p => p.Name));
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD128"], unconfirmed.First(p => p.Name == "h264_vaapi").GlobalArgs);
        // 旧入口仍只给 H.265
        Assert.Equal(["hevc_vaapi", "hevc_nvenc"], LinuxMediaDevices.ProbeHardwareEncoders(ffmpeg, nodes).Select(p => p.Name));

        // 没有可用的 ffmpeg 组件时的原因（按格式）
        Assert.Equal(LinuxHints.FfmpegNoH264HardwareEncoder, LinuxMediaDevices.DescribeMissingHardwareEncoder(LinuxFfmpeg(["hevc_vaapi"]), VideoCodec.H264));
        Assert.Equal(LinuxHints.FfmpegNoHardwareEncoder, LinuxMediaDevices.DescribeMissingHardwareEncoder(LinuxFfmpeg(["h264_vaapi"])));
    }

    [Fact]
    public void LinuxMediaDevices_H264DecodeProbeArgsAndSample()
    {
        var candidate = new LinuxHwDecodeCandidate("vaapi:/dev/dri/renderD128", ["-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128"], "vaapi");
        string h264 = string.Join(' ', LinuxMediaDevices.BuildDecodeProbeArgs(candidate, "/tmp/sample.h264", VideoCodec.H264));
        Assert.Contains("-hwaccel_output_format vaapi -f h264 -i /tmp/sample.h264", h264);
        Assert.Contains("-vf hwdownload,format=nv12", h264);
        string hevc = string.Join(' ', LinuxMediaDevices.BuildDecodeProbeArgs(candidate, "/tmp/sample.hevc"));
        Assert.Contains("-f hevc -i /tmp/sample.hevc", hevc);

        // 编码探测：与正式共享同一套参数，H.264 输出 -f h264
        string encode = string.Join(' ', LinuxMediaDevices.BuildEncodeProbeArgs(FfmpegEncoderProfiles.H264Qsv, new Version(6, 1)));
        Assert.Contains("-c:v h264_qsv", encode);
        Assert.EndsWith("-f h264 pipe:1", encode);

        // 探测样本：H.264 为生成的 I_PCM 单帧，尺寸与 H.265 样本相同
        var sample = LinuxMediaDevices.ProbeSample(VideoCodec.H264);
        Assert.Equal(H264ProbeSample.Create(LinuxMediaDevices.ProbeSampleWidth, LinuxMediaDevices.ProbeSampleHeight), sample);
        Assert.Equal(LinuxMediaDevices.ProbeSample(), LinuxMediaDevices.ProbeSample(VideoCodec.Hevc));
    }

    [Fact]
    public async Task LinuxHardwareProbe_StatesPerCodec()
    {
        var hw = new FfmpegHardwareDecoder("cuda", ["-hwaccel", "cuda"], "cuda");
        var probe = new LinuxHardwareProbe(
            Task.FromResult(new FfmpegDecoderOptions(null, hw)),
            Task.FromResult<IReadOnlyList<FfmpegEncoderProfile>>([FfmpegEncoderProfiles.H264Nvenc]));
        await Task.WhenAll(probe.Decoder, probe.Encoders);
        Assert.Equal(LinuxProbeState.Failed, probe.DecoderState);
        Assert.Equal(LinuxProbeState.Succeeded, probe.DecoderStateOf(VideoCodec.H264));
        Assert.Equal(LinuxProbeState.Succeeded, probe.DecoderAnyState);
        Assert.Equal(LinuxProbeState.Failed, probe.EncoderState);
        Assert.Equal(LinuxProbeState.Succeeded, probe.EncoderStateOf(VideoCodec.H264));
        Assert.Equal(LinuxProbeState.Succeeded, probe.EncoderAnyState);

        var none = new LinuxHardwareProbe(Task.FromResult(FfmpegDecoderOptions.None), Task.FromResult<IReadOnlyList<FfmpegEncoderProfile>>([]));
        await Task.WhenAll(none.Decoder, none.Encoders);
        Assert.Equal(LinuxProbeState.Failed, none.DecoderAnyState);
        Assert.Equal(LinuxProbeState.Failed, none.EncoderAnyState);
        var pending = new LinuxHardwareProbe(new TaskCompletionSource<FfmpegDecoderOptions>().Task, new TaskCompletionSource<IReadOnlyList<FfmpegEncoderProfile>>().Task);
        Assert.Equal(LinuxProbeState.Pending, pending.DecoderStateOf(VideoCodec.H264));
    }

    // ---------------- macOS ----------------

    private static MacCapabilityInputs MacBase() => new()
    {
        IsMacOS = true,
        IsArm64 = true,
        FfmpegFound = true,
        HasAvFoundation = true,
        HasVideoToolboxHwAccel = true,
        EncoderProbe = MacProbeState.Failed,
        DecoderProbe = MacProbeState.Failed,
        H264EncoderProbe = MacProbeState.Failed,
        H264DecoderProbe = MacProbeState.Failed,
        NativeAvailable = true,
        DisplayCount = 1,
        ScreenRecording = true,
        Accessibility = true
    };

    private static MacCapabilityInputs MacHevcOk(MacCapabilityInputs i) => i with
    {
        HasHevcVideoToolboxEncoder = true,
        HasHevcDecoder = true,
        HevcHardwareDecode = true,
        EncoderProbe = MacProbeState.Succeeded,
        DecoderProbe = MacProbeState.Succeeded
    };

    private static MacCapabilityInputs MacH264Ok(MacCapabilityInputs i) => i with
    {
        HasH264VideoToolboxEncoder = true,
        HasH264Decoder = true,
        H264HardwareDecode = true,
        H264EncoderProbe = MacProbeState.Succeeded,
        H264DecoderProbe = MacProbeState.Succeeded
    };

    [Fact]
    public void MacCapabilities_OnlyHevc_Both_OnlyH264()
    {
        var onlyHevc = MacCapabilities.Build(MacHevcOk(MacBase()));
        Assert.Equal([VideoCodec.Hevc], onlyHevc.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc], onlyHevc.DecodeCodecs);
        Assert.DoesNotContain(MacHints.H264ShareNotice, onlyHevc.Notices);
        Assert.DoesNotContain(MacHints.H264ViewNotice, onlyHevc.Notices);
        AssertCodecListsConsistent(onlyHevc, windowShare: false);

        var both = MacCapabilities.Build(MacH264Ok(MacHevcOk(MacBase())));
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], both.EncodeCodecs);
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], both.DecodeCodecs);
        Assert.DoesNotContain(MacHints.H264ShareNotice, both.Notices);
        AssertCodecListsConsistent(both, windowShare: false);

        var onlyH264 = MacCapabilities.Build(MacH264Ok(MacBase()));
        Assert.True(onlyH264.CanShareScreen);
        Assert.True(onlyH264.CanView);
        Assert.Null(onlyH264.ScreenShareHint);
        Assert.Null(onlyH264.ViewHint);
        Assert.Equal([VideoCodec.H264], onlyH264.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], onlyH264.DecodeCodecs);
        Assert.Contains(MacHints.H264ShareNotice, onlyH264.Notices);
        Assert.Contains(MacHints.H264ViewNotice, onlyH264.Notices);
        Assert.Equal(NoticeSeverity.Info, MacHints.H264ShareNotice.Severity);
        AssertCodecListsConsistent(onlyH264, windowShare: false);

        // 混合：能 H.265 编码、只能 H.264 解码
        var mixed = MacCapabilities.Build(MacBase() with
        {
            HasHevcVideoToolboxEncoder = true,
            EncoderProbe = MacProbeState.Succeeded,
            HasH264Decoder = true,
            H264HardwareDecode = true,
            H264DecoderProbe = MacProbeState.Succeeded
        });
        Assert.Equal([VideoCodec.Hevc], mixed.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], mixed.DecodeCodecs);
        Assert.Contains(MacHints.H264ViewNotice, mixed.Notices);
        Assert.DoesNotContain(MacHints.H264ShareNotice, mixed.Notices);
        AssertCodecListsConsistent(mixed, windowShare: false);
    }

    [Fact]
    public void MacCapabilities_Neither_KeepsGuidanceAndMentionsBothCodecs()
    {
        // ffmpeg 两种 VideoToolbox 编码器都没有：重装 ffmpeg
        var lacks = MacCapabilities.Build(MacBase());
        Assert.False(lacks.CanShareScreen);
        Assert.False(lacks.CanView);
        Assert.Empty(lacks.EncodeCodecs);
        Assert.Empty(lacks.DecodeCodecs);
        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + MacHints.FfmpegNoAnyHardwareEncoder + UnixDependencyHints.SoftwareEncoderHint, lacks.ScreenShareHint);
        Assert.Contains("hevc_videotoolbox / h264_videotoolbox", MacHints.FfmpegNoAnyHardwareEncoder);
        Assert.Contains(lacks.Notices, n => n.Title == MacHints.FfmpegNoAnyHardwareEncoderTitle);
        Assert.StartsWith(ScreenShareProtocol.NoDecoderMessage, lacks.ViewHint);
        Assert.Contains(lacks.Notices, n => n.Title == MacHints.FfmpegNoHardwareDecodeTitle);
        AssertCodecListsConsistent(lacks, windowShare: false);

        // 两种编码器都有但试编码都失败：只说明，不加顶部提示
        var failed = MacCapabilities.Build(MacBase() with
        {
            HasHevcVideoToolboxEncoder = true,
            HasH264VideoToolboxEncoder = true,
            HasHevcDecoder = true,
            HasH264Decoder = true,
            HevcHardwareDecode = true,
            H264HardwareDecode = true
        });
        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + MacHints.HardwareEncodeUnsupported + UnixDependencyHints.SoftwareEncoderHint, failed.ScreenShareHint);
        // 2.0.3 起：硬件试解码失败时改用 H.264 软件解码观看
        Assert.Null(failed.ViewHint);
        Assert.Equal([VideoCodec.H264], failed.SoftwareDecodeCodecs);
        Assert.Equal([MacHints.SoftwareViewNotice], failed.Notices);
        AssertCodecListsConsistent(failed, windowShare: false);

        // 只有 H.264 组件、试编码 / 试解码失败：原因按 H.264 说明
        var h264Failed = MacCapabilities.Build(MacBase() with
        {
            HasH264VideoToolboxEncoder = true,
            HasH264Decoder = true,
            H264HardwareDecode = true
        });
        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + MacHints.HardwareEncodeUnsupportedH264 + UnixDependencyHints.SoftwareEncoderHint, h264Failed.ScreenShareHint);
        // 有 h264 解码器：硬件试解码失败时改用软件解码，仍可观看
        Assert.True(h264Failed.CanView);
        Assert.Equal([VideoCodec.H264], h264Failed.SoftwareDecodeCodecs);
    }

    [Fact]
    public void MacHints_H264ProblemTexts()
    {
        Assert.Equal(MacHints.FfmpegNoH264HardwareEncoder, MacHints.HardwareEncoderProblem(false, VideoCodec.H264));
        Assert.Equal(MacHints.HardwareEncodeUnsupportedH264, MacHints.HardwareEncoderProblem(true, VideoCodec.H264));
        Assert.Equal(MacHints.FfmpegNoHardwareEncoder, MacHints.HardwareEncoderProblem(false));
        Assert.Equal(MacHints.FfmpegNoAnyHardwareEncoder, MacHints.AnyEncoderProblem(false, false));
        Assert.Equal(MacHints.HardwareEncodeUnsupported, MacHints.AnyEncoderProblem(true, true));
        Assert.Equal(MacHints.HardwareEncodeUnsupported, MacHints.AnyEncoderProblem(true, false));
        Assert.Equal(MacHints.HardwareEncodeUnsupportedH264, MacHints.AnyEncoderProblem(false, true));

        Assert.Null(MacHints.HardwareDecoderProblem(true, true, true, false, probeFailed: false, VideoCodec.H264));
        Assert.Equal(MacHints.FfmpegNoH264Decoder, MacHints.HardwareDecoderProblem(false, true, true, true, false, VideoCodec.H264));
        Assert.Equal(MacHints.FfmpegNoVideoToolbox, MacHints.HardwareDecoderProblem(true, false, true, true, false, VideoCodec.H264));
        Assert.Equal(MacHints.HardwareDecodeUnsupportedH264, MacHints.HardwareDecoderProblem(true, true, false, true, false, VideoCodec.H264));
        Assert.Equal(MacHints.HardwareDecodeUnknownH264, MacHints.HardwareDecoderProblem(true, true, null, false, false, VideoCodec.H264));
        Assert.Equal(MacHints.HardwareDecodeProbeFailedH264, MacHints.HardwareDecoderProblem(true, true, true, true, true, VideoCodec.H264));
        // H.265 文字不变
        Assert.Equal(MacHints.HardwareDecodeUnsupported, MacHints.HardwareDecoderProblem(true, true, false, true, false));

        Assert.Equal(VideoEncoderPolicy.NoAnyEncoderMessage + "x" + UnixDependencyHints.SoftwareEncoderHint, MacHints.EncoderMissingAny("x"));
        Assert.Equal(UnixDependencyHints.H264ShareNotice, MacHints.H264ShareNotice);
        Assert.Equal(UnixDependencyHints.H264ViewNotice, MacHints.H264ViewNotice);
    }

    private static string FourCc(uint value)
    {
        var bytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return System.Text.Encoding.ASCII.GetString(bytes);
    }

    private static FfmpegInfo MacFfmpeg(string[] encoders, string[]? decoders = null, string[]? hwaccels = null, string[]? inputs = null) =>
        new("/no/such/ffmpeg", new Version(7, 1),
            new HashSet<string>(encoders, StringComparer.Ordinal),
            new HashSet<string>(decoders ?? ["hevc", "h264"], StringComparer.Ordinal),
            new HashSet<string>(hwaccels ?? ["videotoolbox"], StringComparer.Ordinal),
            new HashSet<string>(inputs ?? ["avfoundation"], StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal));

    [Fact]
    public void MacMediaDevices_H264Support()
    {
        // VTIsHardwareDecodeSupported 的编码类型 'avc1'
        Assert.Equal((uint)0x61766331, MacMediaDevices.CodecTypeH264);
        Assert.Equal("avc1", FourCc(MacMediaDevices.CodecTypeH264));
        Assert.Equal("hvc1", FourCc(MacMediaDevices.CodecTypeHevc));

        // 静态条件：H.265 与 H.264 各自判断
        Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.BuildDecoderOptions(false, true, true, true, true, true));
        var h264Only = MacMediaDevices.BuildDecoderOptions(true, hasHevcDecoder: true, hevcHardware: false, hasH264Decoder: true, h264Hardware: true, isArm64: false);
        Assert.Null(h264Only.Hevc);
        Assert.NotNull(h264Only.H264);
        Assert.Equal(["-hwaccel", "videotoolbox"], h264Only.H264!.Args);
        Assert.Equal("videotoolbox_vld", h264Only.H264.HardwareFormat);
        var both = MacMediaDevices.BuildDecoderOptions(true, true, null, true, null, isArm64: true);
        Assert.True(both.Supports(VideoCodec.Hevc) && both.Supports(VideoCodec.H264));
        Assert.False(MacMediaDevices.BuildDecoderOptions(true, true, null, true, null, isArm64: false).Supports(VideoCodec.H264));
        Assert.False(MacMediaDevices.BuildDecoderOptions(true, true, true, false, true, isArm64: true).Supports(VideoCodec.H264));
        // 旧签名只看 H.265
        Assert.Null(MacMediaDevices.BuildDecoderOptions(true, true, true, isArm64: true).H264);

        // 探测命令
        string decode = string.Join(' ', MacMediaDevices.BuildDecodeProbeArgs(MacMediaDevices.VideoToolboxH264Decoder, "/tmp/s.h264", VideoCodec.H264));
        Assert.Contains("-hwaccel videotoolbox -hwaccel_output_format videotoolbox_vld -f h264 -i /tmp/s.h264", decode);
        Assert.Contains("-vf hwdownload,format=nv12", decode);
        string encode = string.Join(' ', MacMediaDevices.BuildEncodeProbeArgs(new Version(7, 1), VideoCodec.H264));
        Assert.Contains("-c:v h264_videotoolbox -realtime 1 -allow_sw 0 -profile:v high", encode);
        Assert.EndsWith("-f h264 pipe:1", encode);
        Assert.EndsWith("-f hevc pipe:1", string.Join(' ', MacMediaDevices.BuildEncodeProbeArgs(new Version(7, 1))));

        // 样本与编码器
        Assert.Equal(H264ProbeSample.Create(MacMediaDevices.ProbeSampleWidth, MacMediaDevices.ProbeSampleHeight), MacMediaDevices.ProbeSample(VideoCodec.H264));
        Assert.Equal(MacMediaDevices.ProbeSample(), MacMediaDevices.ProbeSample(VideoCodec.Hevc));
        Assert.Same(FfmpegEncoderProfiles.H264VideoToolbox, MacMediaDevices.VideoToolboxProfile(VideoCodec.H264));
        Assert.Same(FfmpegEncoderProfiles.VideoToolbox, MacMediaDevices.VideoToolboxProfile(VideoCodec.Hevc));

        if (!OperatingSystem.IsMacOS())
        {
            // 非 macOS 不实测：给出未经确认的 VideoToolbox 编码器
            var backend = new MacCaptureBackend();
            Assert.Same(FfmpegEncoderProfiles.H264VideoToolbox, Assert.Single(backend.GetHardwareEncoders(FfmpegInfo.Minimal("ffmpeg"), VideoCodec.H264)));
            Assert.Same(FfmpegEncoderProfiles.VideoToolbox, Assert.Single(backend.GetHardwareEncoders(FfmpegInfo.Minimal("ffmpeg"), VideoCodec.Hevc)));
            Assert.Equal(MacHints.FfmpegNoH264HardwareEncoder, backend.DescribeMissingHardwareEncoder(FfmpegInfo.Minimal("ffmpeg"), VideoCodec.H264));
            Assert.Equal(MacHints.HardwareEncodeUnsupportedH264, backend.DescribeMissingHardwareEncoder(MacFfmpeg(["h264_videotoolbox"]), VideoCodec.H264));
            Assert.Equal(MacHints.FfmpegNoHardwareEncoder, backend.DescribeMissingHardwareEncoder(FfmpegInfo.Minimal("ffmpeg")));
            Assert.Null(MacMediaDevices.H264HardwareDecodeSupported);
            // 静态条件不满足时不运行 ffmpeg（路径不存在也不会出错）
            Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.ProbeHardwareDecoder(MacFfmpeg([], hwaccels: []), true, true, true));
            Assert.Same(FfmpegDecoderOptions.None, MacMediaDevices.ProbeHardwareDecoder(MacFfmpeg([]), false, false, true));
        }

        // 没有 lavfi 时给出未经确认的编码器；没有该编码器时为空
        Assert.Equal(["h264_videotoolbox"], MacMediaDevices.ProbeHardwareEncoders(MacFfmpeg(["h264_videotoolbox"]), VideoCodec.H264).Select(p => p.Name));
        Assert.Empty(MacMediaDevices.ProbeHardwareEncoders(MacFfmpeg(["hevc_videotoolbox"]), VideoCodec.H264));
        Assert.Equal(["hevc_videotoolbox", "h264_videotoolbox"], MacMediaDevices.ProbeAllHardwareEncoders(MacFfmpeg(["hevc_videotoolbox", "h264_videotoolbox"])).Select(p => p.Name));
        Assert.Equal(["hevc_videotoolbox"], MacMediaDevices.ProbeHardwareEncoders(MacFfmpeg(["hevc_videotoolbox", "h264_videotoolbox"])).Select(p => p.Name));
    }

    [Fact]
    public async Task MacHardwareProbe_StatesPerCodec()
    {
        var hw = MacMediaDevices.VideoToolboxH264Decoder;
        var probe = new MacHardwareProbe(
            Task.FromResult(new FfmpegDecoderOptions(null, hw)),
            Task.FromResult<IReadOnlyList<FfmpegEncoderProfile>>([FfmpegEncoderProfiles.H264VideoToolbox]));
        await Task.WhenAll(probe.Decoder, probe.Encoders);
        Assert.Equal(MacProbeState.Failed, probe.DecoderState);
        Assert.Equal(MacProbeState.Succeeded, probe.DecoderStateOf(VideoCodec.H264));
        Assert.Equal(MacProbeState.Succeeded, probe.DecoderAnyState);
        Assert.Equal(MacProbeState.Failed, probe.EncoderState);
        Assert.Equal(MacProbeState.Succeeded, probe.EncoderStateOf(VideoCodec.H264));
        Assert.Equal(MacProbeState.Succeeded, probe.EncoderAnyState);
    }

    // ---------------- H264ProbeSample ----------------

    /// <summary>去掉防竞争字节（00 00 03 → 00 00）后的 RBSP 位读取器。</summary>
    private sealed class BitReader(byte[] rbsp)
    {
        private int _pos;

        public int BitPosition => _pos;

        public int BitsLeft => rbsp.Length * 8 - _pos;

        public int ReadBit()
        {
            int bit = (rbsp[_pos >> 3] >> (7 - (_pos & 7))) & 1;
            _pos++;
            return bit;
        }

        public int ReadBits(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++) v = (v << 1) | ReadBit();
            return v;
        }

        public int ReadUe()
        {
            int zeros = 0;
            while (ReadBit() == 0) zeros++;
            return (1 << zeros) - 1 + (zeros == 0 ? 0 : ReadBits(zeros));
        }

        public int ReadSe()
        {
            int k = ReadUe();
            return (k & 1) != 0 ? (k + 1) / 2 : -(k / 2);
        }

        public void AlignToByte()
        {
            while ((_pos & 7) != 0)
            {
                Assert.Equal(0, ReadBit()); // pcm_alignment_zero_bit
            }
        }
    }

    private static byte[] Unescape(ReadOnlySpan<byte> payload)
    {
        var result = new List<byte>(payload.Length);
        int zeros = 0;
        foreach (byte b in payload)
        {
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            result.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return [.. result];
    }

    /// <summary>NAL 列表：(类型, nal_ref_idc, 去掉防竞争字节后的 RBSP)。</summary>
    private static List<(int Type, int RefIdc, byte[] Rbsp)> ParseNals(byte[] annexB)
    {
        Assert.True(annexB.Length > 4);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, annexB[..4]); // 起始码都是四字节
        var nals = new List<(int, int, byte[])>();
        foreach (var (offset, length, header) in AnnexB.SplitNalUnits(annexB))
        {
            Assert.Equal(offset + 4, header); // 四字节起始码
            byte h = annexB[header];
            Assert.Equal(0, h >> 7); // forbidden_zero_bit
            // 防竞争：NAL 内部不能出现 00 00 00 / 00 00 01 / 00 00 02
            var body = annexB.AsSpan(header + 1, offset + length - header - 1);
            for (int i = 0; i + 2 < body.Length; i++)
            {
                Assert.False(body[i] == 0 && body[i + 1] == 0 && body[i + 2] <= 2, $"NAL 内出现起始码样式字节（偏移 {i}）");
            }
            nals.Add((h & 0x1F, (h >> 5) & 3, Unescape(body)));
        }
        return nals;
    }

    [Theory]
    [InlineData(320, 240)]
    [InlineData(640, 368)]
    [InlineData(640, 360)]
    [InlineData(64, 48)]
    [InlineData(1920, 1080)]
    public void H264ProbeSample_BitstreamStructure(int width, int height)
    {
        var sample = H264ProbeSample.Create(width, height);
        var nals = ParseNals(sample);
        Assert.Equal([7, 8, 5], nals.Select(n => n.Type));
        Assert.Equal([3, 3, 3], nals.Select(n => n.RefIdc));
        var split = AnnexB.SplitNalUnits(sample);
        Assert.Equal(new byte[] { 0x67, 0x68, 0x65 }, split.Select(n => sample[n.HeaderOffset]).ToArray());

        int mbW = (width + 15) / 16, mbH = (height + 15) / 16;

        // SPS
        var sps = new BitReader(nals[0].Rbsp);
        Assert.Equal(66, sps.ReadBits(8)); // Baseline
        Assert.Equal(0xC0, sps.ReadBits(8)); // constraint_set0/1：Constrained Baseline
        int level = sps.ReadBits(8);
        Assert.True(level is 30 or 31 or 40 or 50 or 51);
        Assert.Equal(0, sps.ReadUe()); // seq_parameter_set_id
        Assert.Equal(0, sps.ReadUe()); // log2_max_frame_num_minus4
        Assert.Equal(2, sps.ReadUe()); // pic_order_cnt_type
        Assert.Equal(1, sps.ReadUe()); // max_num_ref_frames
        Assert.Equal(0, sps.ReadBit()); // gaps_in_frame_num_value_allowed_flag
        Assert.Equal(mbW - 1, sps.ReadUe());
        Assert.Equal(mbH - 1, sps.ReadUe());
        Assert.Equal(1, sps.ReadBit()); // frame_mbs_only_flag
        Assert.Equal(1, sps.ReadBit()); // direct_8x8_inference_flag
        int cropRight = (mbW * 16 - width) / 2, cropBottom = (mbH * 16 - height) / 2;
        int cropFlag = sps.ReadBit();
        Assert.Equal(cropRight > 0 || cropBottom > 0 ? 1 : 0, cropFlag);
        if (cropFlag == 1)
        {
            Assert.Equal(0, sps.ReadUe());
            Assert.Equal(cropRight, sps.ReadUe());
            Assert.Equal(0, sps.ReadUe());
            Assert.Equal(cropBottom, sps.ReadUe());
        }
        Assert.Equal(0, sps.ReadBit()); // vui_parameters_present_flag
        Assert.Equal(1, sps.ReadBit()); // rbsp_stop_one_bit
        while (sps.BitsLeft > 0) Assert.Equal(0, sps.ReadBit());

        // PPS
        var pps = new BitReader(nals[1].Rbsp);
        Assert.Equal(0, pps.ReadUe()); // pps id
        Assert.Equal(0, pps.ReadUe()); // sps id
        Assert.Equal(0, pps.ReadBit()); // CAVLC
        Assert.Equal(0, pps.ReadBit()); // bottom_field_pic_order_in_frame_present_flag
        Assert.Equal(0, pps.ReadUe()); // num_slice_groups_minus1
        Assert.Equal(0, pps.ReadUe());
        Assert.Equal(0, pps.ReadUe());
        Assert.Equal(0, pps.ReadBit()); // weighted_pred_flag
        Assert.Equal(0, pps.ReadBits(2)); // weighted_bipred_idc
        Assert.Equal(0, pps.ReadSe());
        Assert.Equal(0, pps.ReadSe());
        Assert.Equal(0, pps.ReadSe());
        Assert.Equal(1, pps.ReadBit()); // deblocking_filter_control_present_flag
        Assert.Equal(0, pps.ReadBit()); // constrained_intra_pred_flag
        Assert.Equal(0, pps.ReadBit()); // redundant_pic_cnt_present_flag
        Assert.Equal(1, pps.ReadBit());
        while (pps.BitsLeft > 0) Assert.Equal(0, pps.ReadBit());

        // IDR 片：首片（first_mb_in_slice = 0 → NAL 头后首位为 1），整幅图像一个片
        var slice = new BitReader(nals[2].Rbsp);
        Assert.True(AnnexB.IsFirstSliceOfPicture(VideoCodec.H264, sample.AsSpan(split[2].HeaderOffset, 3)));
        Assert.Equal(0, slice.ReadUe()); // first_mb_in_slice
        Assert.Equal(7, slice.ReadUe()); // slice_type：I
        Assert.Equal(0, slice.ReadUe()); // pps id
        Assert.Equal(0, slice.ReadBits(4)); // frame_num
        Assert.Equal(0, slice.ReadUe()); // idr_pic_id
        Assert.Equal(0, slice.ReadBit()); // no_output_of_prior_pics_flag
        Assert.Equal(0, slice.ReadBit()); // long_term_reference_flag
        Assert.Equal(0, slice.ReadSe()); // slice_qp_delta
        Assert.Equal(1, slice.ReadUe()); // disable_deblocking_filter_idc

        // 每个宏块：mb_type = 25（I_PCM）→ 对齐 → 256 亮度 + 128 色度字节
        var rbsp = nals[2].Rbsp;
        for (int mb = 0; mb < mbW * mbH; mb++)
        {
            Assert.Equal(25, slice.ReadUe());
            slice.AlignToByte();
            int start = slice.BitPosition / 8;
            for (int i = 0; i < 256; i++)
            {
                int v = slice.ReadBits(8);
                Assert.InRange(v, 16, 235);
            }
            for (int i = 0; i < 128; i++) Assert.Equal(128, slice.ReadBits(8));
            Assert.Equal(start + 384, slice.BitPosition / 8);
        }
        Assert.Equal(1, slice.ReadBit()); // rbsp_slice_trailing_bits
        while (slice.BitsLeft > 0) Assert.Equal(0, slice.ReadBit());
        Assert.Equal(rbsp.Length * 8, slice.BitPosition);
    }

    [Fact]
    public void H264ProbeSample_IsDeterministic_AndRecognizedByCodecHelpers()
    {
        var a = H264ProbeSample.Create(320, 240);
        Assert.Equal(a, H264ProbeSample.Create(320, 240));
        Assert.NotEqual(a, H264ProbeSample.Create(640, 368));
        Assert.True(VideoCodecs.ContainsParameterSets(VideoCodec.H264, a));
        Assert.True(VideoCodecs.ContainsKeyFrame(VideoCodec.H264, a));

        // 前三个字节恰好是起始码 + SPS 头
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x67, 66, 0xC0 }, a[..7]);

        // 切分器：一整幅图像 = 一个关键帧访问单元，带参数集，且能补参数集
        var units = new List<EncodedAccessUnit>();
        var splitter = new AnnexBAccessUnitSplitter(VideoCodec.H264);
        for (int i = 0; i < a.Length; i += 4096) splitter.Push(a.AsSpan(i, Math.Min(4096, a.Length - i)), units);
        splitter.Flush(units);
        var unit = Assert.Single(units);
        Assert.Equal(a, unit.Data);
        Assert.True(unit.IsKeyFrame);
        Assert.True(unit.HasParameterSets);
        Assert.NotNull(splitter.CachedParameterSets);

        // 640×360 用 SPS 裁剪（编码尺寸 640×368）：宏块数据相同，只多 SPS 里的裁剪字段（几个比特）
        Assert.InRange(H264ProbeSample.Create(640, 360).Length - H264ProbeSample.Create(640, 368).Length, 0, 2);
        Assert.NotEqual(H264ProbeSample.Create(640, 368), H264ProbeSample.Create(640, 360));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(15, 16)]
    [InlineData(16, 15)]
    [InlineData(320, 241)]
    [InlineData(100000, 100000)]
    public void H264ProbeSample_RejectsInvalidSizes(int width, int height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => H264ProbeSample.Create(width, height));
    }
}
