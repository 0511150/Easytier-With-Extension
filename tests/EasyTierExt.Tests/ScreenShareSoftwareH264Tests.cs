using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Linux;
using ScreenShare.Platform.MacOS;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>
/// H.264 软件回退（2.0.3 起，三平台共用的部分与 Linux / macOS）：软件编码的帧率 / 尺寸上限与界面文字、
/// ffmpeg 的 libx264 / libopenh264 编码模板与软件解码命令、硬件优先的编码器顺序、能力描述与提示。
/// Windows 的软件 MFT 见 <c>WindowsH264SoftwareTests</c>。
/// </summary>
public class ScreenShareSoftwareH264Tests(ITestOutputHelper output)
{
    // ---------------- 公共：上限与文字 ----------------

    [Fact]
    public void SoftwareLimits_CapFpsAt30_AndSizeWithin1080p()
    {
        Assert.Equal(VideoCodec.H264, VideoCodecs.SoftwareCodec);
        Assert.Equal(30, VideoCodecs.SoftwareFps(60));
        Assert.Equal(30, VideoCodecs.SoftwareFps(30));
        Assert.Equal(15, VideoCodecs.SoftwareFps(15));
        Assert.Equal((1920, 1080), VideoCodecs.SoftwareSize(3840, 2160));
        Assert.Equal((1728, 1080), VideoCodecs.SoftwareSize(2560, 1600)); // 16:10 按高度限制
        Assert.Equal((1280, 720), VideoCodecs.SoftwareSize(1280, 720));   // 不放大
        Assert.Equal((1366 & ~1, 768), VideoCodecs.SoftwareSize(1366, 768));
        var (w, h) = VideoCodecs.SoftwareSize(5120, 1440);
        Assert.True(w <= 1920 && h <= 1080 && w % 2 == 0 && h % 2 == 0);
    }

    [Fact]
    public void Descriptions_SaySoftwareClearly()
    {
        Assert.Equal("H.264 软件编码（CPU 占用较高）", VideoCodecs.EncoderDescriptionOf(VideoCodec.H264, software: true));
        Assert.Equal("H.264 硬件编码", VideoCodecs.EncoderDescriptionOf(VideoCodec.H264, software: false));
        Assert.Equal("H.264 软件解码", VideoCodecs.DecoderDescriptionOf(VideoCodec.H264, software: true));
        Assert.Equal("H.264 硬解", VideoCodecs.DecoderDescriptionOf(VideoCodec.H264, software: false));
        Assert.Equal("H.264 软件编码（CPU 占用较高）", new VideoEncoderInfo(1920, 1080, "libx264", VideoCodec.H264, Software: true, Fps: 30).Description);
        Assert.Equal("H.265 硬件编码", new VideoEncoderInfo(1920, 1080).Description);

        // 状态行用编码器的实际帧率（软件编码限 30fps）
        var status = ScreenShareUi.SharingStatus(1, new VideoEncoderInfo(1920, 1080, "libx264", VideoCodec.H264, true, 30), 60, 8, 1);
        Assert.Equal("共享中 · 1920x1080@30fps · 8 Mbps · 观众 1 人 · H.264 软件编码（CPU 占用较高）", status);
        Assert.Contains("@60fps", ScreenShareUi.SharingStatus(1, new VideoEncoderInfo(1920, 1080), 60, 8, 1));

        Assert.Equal("H.264 软件解码失败，已断开。", ScreenShareProtocol.DecodeFailedMessageFor(VideoCodec.H264, software: true));
        Assert.Equal(ScreenShareProtocol.HardwareDecodeFailedMessageFor(VideoCodec.H264), ScreenShareProtocol.DecodeFailedMessageFor(VideoCodec.H264, software: false));
        Assert.Contains("硬件与软件均不可用", ScreenShareProtocol.NoDecoderMessage);
        Assert.Contains("H.264 软件编码", VideoEncoderPolicy.NoAnyEncoderMessage);
        Assert.Contains("软件编码也无法启动", VideoEncoderPolicy.NoEncoderMessageFor(VideoCodec.H264));
        Assert.Equal(VideoEncoderPolicy.NoHardwareEncoderMessage, VideoEncoderPolicy.NoEncoderMessageFor(VideoCodec.Hevc));
        Assert.Equal("本机不支持 H.265 / H.264 解码", ScreenShareNotices.Brief(ScreenShareProtocol.NoDecoderMessage));
    }

    [Fact]
    public void CapabilityEntries_OnlyBlockWhenNeitherHardwareNorSoftwareWorks()
    {
        var software = new ScreenShareCapabilities
        {
            CanShareScreen = true,
            CanShareWindow = true,
            CanView = true,
            EncodeCodecs = [VideoCodec.H264],
            DecodeCodecs = [VideoCodec.H264],
            SoftwareEncodeCodecs = [VideoCodec.H264],
            SoftwareDecodeCodecs = [VideoCodec.H264]
        };
        var entries = ScreenShareUi.CapabilityEntries(software);
        Assert.Equal(["仅支持 H.264 软件编码（CPU 占用较高）", "仅支持 H.264 软件解码"], entries.Select(e => e["value"]));
        Assert.DoesNotContain(entries, e => e["value"].StartsWith("无法", StringComparison.Ordinal));

        var none = new ScreenShareCapabilities { EncodeCodecs = [], DecodeCodecs = [] };
        var blocked = ScreenShareUi.CapabilityEntries(none);
        Assert.Equal("无法共享：" + ScreenShareUi.OneLine(VideoEncoderPolicy.NoAnyEncoderMessage), blocked[0]["value"]);
        Assert.Equal("无法观看：" + ScreenShareUi.OneLine(ScreenShareProtocol.NoDecoderMessage), blocked[1]["value"]);
    }

    // ---------------- ffmpeg 模板与命令 ----------------

    [Fact]
    public void SoftwareEncoderProfiles_AreH264_Libx264First()
    {
        Assert.Equal(["libx264", "libopenh264"], FfmpegEncoderProfiles.SoftwareH264.Select(p => p.Name));
        Assert.All(FfmpegEncoderProfiles.SoftwareH264, p =>
        {
            Assert.Equal(VideoCodec.H264, p.Codec);
            Assert.True(p.IsSoftware);
            Assert.Equal("yuv420p", p.PixelFormat);
            Assert.Null(p.UploadFilter);
            Assert.Empty(p.GlobalArgs);
        });
        Assert.Equal(["-preset", "ultrafast", "-tune", "zerolatency"], FfmpegEncoderProfiles.Libx264.CodecArgs);
        Assert.Same(FfmpegEncoderProfiles.Libx264, FfmpegEncoderProfiles.ForName("libx264"));
        Assert.Same(FfmpegEncoderProfiles.Libopenh264, FfmpegEncoderProfiles.ForName("libopenh264"));
        // 硬件模板不受影响
        Assert.False(FfmpegEncoderProfiles.H264Vaapi().IsSoftware);
        Assert.False(FfmpegEncoderProfiles.H264VideoToolbox.IsSoftware);
        Assert.Equal(VideoCodec.Hevc, FfmpegEncoderProfiles.CodecOfName("libx265"));
        Assert.Equal(VideoCodec.H264, FfmpegEncoderProfiles.CodecOfName("libx264"));
        // VideoToolbox 仍禁止系统内部的软件编码（软件回退由插件自己选 libx264）
        Assert.Contains("-allow_sw", FfmpegEncoderProfiles.H264VideoToolbox.CodecArgs);
    }

    [Fact]
    public void SoftwareH264Available_FollowsFfmpegEncoderList()
    {
        Assert.Empty(FfmpegEncoderProfiles.SoftwareH264Available(Ffmpeg(encoders: ["h264_vaapi"])));
        Assert.Equal(["libopenh264"], FfmpegEncoderProfiles.SoftwareH264Available(Ffmpeg(encoders: ["libopenh264"])).Select(p => p.Name));
        Assert.Equal(["libx264", "libopenh264"], FfmpegEncoderProfiles.SoftwareH264Available(Ffmpeg(encoders: ["libopenh264", "libx264"])).Select(p => p.Name));
    }

    [Theory]
    [InlineData("libx264")]
    [InlineData("libopenh264")]
    public void BuildEncode_Software_SameRateGopAndBFrameConventions(string name)
    {
        var profile = FfmpegEncoderProfiles.ForName(name);
        var args = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
            profile, ["-f", "x11grab", "-i", ":0.0"], 1920, 1080, 1920, 1080, 30, 8, 1.0, new Version(7, 1)));
        string line = string.Join(' ', args);
        output.WriteLine(line);
        Assert.Contains($"-c:v {name}", line);
        Assert.Contains("format=yuv420p", line);
        Assert.DoesNotContain("hwupload", line);
        Assert.DoesNotContain("-vaapi_device", line);
        Assert.Contains("-b:v 8000k -maxrate 8000k -bufsize 4000k", line);
        Assert.Contains("-g 30", line);
        Assert.Contains("-bf 0", line);
        Assert.Contains("-force_key_frames expr:gte(t,n_forced*1)", line);
        Assert.EndsWith("-f h264 pipe:1", line);
        if (name == "libx264")
        {
            Assert.Contains("-c:v libx264 -preset ultrafast -tune zerolatency -b:v", line);
        }
    }

    [Fact]
    public void BuildDecode_Software_HasNoHwaccelOrHwdownload_AndOutputsBgra()
    {
        var software = FfmpegHardwareDecoder.Software;
        Assert.True(software.IsSoftware);
        Assert.False(new FfmpegHardwareDecoder("cuda", ["-hwaccel", "cuda"], "cuda").IsSoftware);

        var args = FfmpegArgs.BuildDecode(1280, 720, software, new Version(7, 1), VideoCodec.H264);
        string line = string.Join(' ', args);
        output.WriteLine(line);
        Assert.DoesNotContain("-hwaccel", line);
        Assert.DoesNotContain("hwdownload", line);
        Assert.Contains("-flags low_delay -probesize 32 -analyzeduration 0 -f h264 -i pipe:0", line);
        Assert.Contains("-vf scale=1280:720:flags=bilinear,format=bgra", line);
        Assert.EndsWith("-c:v rawvideo -threads 1 -flush_packets 1 -f rawvideo pipe:1", line);

        // 输出部分与硬件解码相同（观看端管线不变）
        var hardware = FfmpegArgs.BuildDecode(1280, 720, new FfmpegHardwareDecoder("cuda", ["-hwaccel", "cuda"], "cuda"), new Version(7, 1), VideoCodec.H264);
        Assert.Equal(hardware[^9..], args[^9..]);
        Assert.Contains("hwdownload,format=nv12,scale=1280:720", string.Join(' ', hardware));
    }

    [Fact]
    public void DecoderOptions_AddSoftwareH264_OnlyWhenHardwareMissing()
    {
        var withH264 = Ffmpeg(decoders: ["hevc", "h264"]);
        var cuda = new FfmpegHardwareDecoder("cuda", ["-hwaccel", "cuda"], "cuda");

        var none = FfmpegDecoderOptions.None.WithSoftwareH264(withH264);
        Assert.Same(FfmpegHardwareDecoder.Software, none.H264);
        Assert.Null(none.Hevc); // H.265 没有软件解码
        Assert.True(none.Supports(VideoCodec.H264));
        Assert.False(none.SupportsHardwareFor(VideoCodec.H264));
        Assert.False(none.Supports(VideoCodec.Hevc));

        var hw = new FfmpegDecoderOptions(cuda, cuda);
        Assert.Same(hw, hw.WithSoftwareH264(withH264)); // 有硬解时不替换
        Assert.True(hw.SupportsHardwareFor(VideoCodec.H264));

        // ffmpeg 没有 h264 解码器：仍不能解码
        Assert.False(FfmpegDecoderOptions.None.WithSoftwareH264(Ffmpeg(decoders: ["hevc"])).Supports(VideoCodec.H264));
    }

    [Fact]
    public void FfmpegViewer_AdvertisesSoftwareH264_WithoutClaimingHardware()
    {
        var dir = Path.Combine(Path.GetTempPath(), "easytier-sw264-viewer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var viewer = new FfmpegVideoViewer(
                new SharedMemoryViewportPresenter(new NullViewportChannel(), dir), Ffmpeg(decoders: ["hevc", "h264"]), FfmpegDecoderOptions.None);
            Assert.False(viewer.SupportsHardwareDecoding(VideoCodec.H264));
            Assert.True(viewer.SupportsDecoding(VideoCodec.H264));
            Assert.False(viewer.SupportsDecoding(VideoCodec.Hevc));
            Assert.Equal([VideoCodec.H264], ScreenShareClient.ProbeDecodable(viewer));
            // ffmpeg 无法启动（路径不存在）时返回 null，不抛异常
            Assert.Null(viewer.CreateDecoder(VideoCodec.H264, 1280, 720));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------------- ffmpeg 共享端：硬件优先，失败后回退软件 ----------------

    [Fact]
    public async Task Streamer_TriesHardwareFirst_ThenSoftwareAt30FpsWithin1080p()
    {
        // ffmpeg 路径不存在：每个编码器都启动失败，借此观察尝试的顺序与参数
        var ffmpeg = Ffmpeg(encoders: ["h264_vaapi", "libx264", "libopenh264"]);
        var backend = new RecordingBackend([FfmpegEncoderProfiles.H264Vaapi()]);
        var host = new ConfigHost();
        using var streamer = new FfmpegVideoStreamer(new FfmpegToolchain(() => ffmpeg.Path, _ => ffmpeg), backend,
            new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 1, "", ""), "original", 60, VideoCodec.H264));
        var result = await streamer.RunAsync(host, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(VideoStreamEndReason.Unavailable, result.Reason);
        Assert.StartsWith(VideoEncoderPolicy.NoEncoderMessageFor(VideoCodec.H264), result.Message);
        Assert.DoesNotContain(UnixDependencyHints.SoftwareEncoderHint, result.Message);
        // 采集：硬件按设置的 60fps，软件按 30fps 重新生成
        Assert.Equal([60, 30], backend.FpsRequests);
        // 硬件 h264_vaapi 按原尺寸 60fps（进程起不来时不再试回退尺寸）；之后 libx264、libopenh264 按 1080p 以内、30fps
        Assert.Equal(
            [(3840, 2160, 60), (1920, 1080, 30), (1920, 1080, 30)],
            host.Configs);
    }

    [Fact]
    public async Task Streamer_WithoutSoftwareEncoder_SuggestsLibx264()
    {
        var ffmpeg = Ffmpeg(encoders: ["h264_vaapi"]);
        var backend = new RecordingBackend([FfmpegEncoderProfiles.H264Vaapi()]);
        using var streamer = new FfmpegVideoStreamer(new FfmpegToolchain(() => ffmpeg.Path, _ => ffmpeg), backend,
            new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 1, "", ""), "1920x1080", 30, VideoCodec.H264));
        var result = await streamer.RunAsync(new ConfigHost(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(VideoStreamEndReason.Unavailable, result.Reason);
        Assert.StartsWith(VideoEncoderPolicy.NoHardwareEncoderMessageFor(VideoCodec.H264), result.Message);
        Assert.Contains(UnixDependencyHints.SoftwareEncoderHint, result.Message);
        Assert.Equal([30], backend.FpsRequests);
    }

    [Fact]
    public async Task Streamer_Hevc_NeverUsesSoftwareEncoders()
    {
        var ffmpeg = Ffmpeg(encoders: ["libx264", "libopenh264"]);
        var backend = new RecordingBackend([]);
        var host = new ConfigHost();
        using var streamer = new FfmpegVideoStreamer(new FfmpegToolchain(() => ffmpeg.Path, _ => ffmpeg), backend,
            new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 1, "", ""), "1920x1080", 30, VideoCodec.Hevc));
        var result = await streamer.RunAsync(host, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(VideoStreamEndReason.Unavailable, result.Reason);
        Assert.StartsWith(VideoEncoderPolicy.NoHardwareEncoderMessage, result.Message);
        Assert.Empty(host.Configs);
    }

    // ---------------- Linux 能力 ----------------

    private static LinuxCapabilityInputs LinuxNoHardware() => new()
    {
        IsLinux = true,
        FfmpegFound = true,
        HasX11Grab = true,
        RenderNodeCount = 0,
        Session = LinuxDisplayServer.X11,
        Display = ":0",
        X11 = LinuxX11Status.Connected,
        HasXTest = true,
        HasPulseInput = true,
        PulseServerAvailable = true,
        HasHevcDecoder = true,
        HasH264Decoder = true,
        EncoderProbe = LinuxProbeState.Failed,
        DecoderProbe = LinuxProbeState.Failed,
        H264EncoderProbe = LinuxProbeState.Failed,
        H264DecoderProbe = LinuxProbeState.Failed
    };

    [Fact]
    public void Linux_NoHardware_WithLibx264_SharesAndViewsInSoftware()
    {
        var caps = LinuxCapabilities.Build(LinuxNoHardware() with { HasSoftwareH264Encoder = true });
        Assert.True(caps.CanShare && caps.CanView && caps.CanBeControlled && caps.CanShareAudio);
        Assert.Equal([VideoCodec.H264], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.DecodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareEncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareDecodeCodecs);
        Assert.Null(caps.ScreenShareHint);
        Assert.Null(caps.ViewHint);
        Assert.Contains(UnixDependencyHints.SoftwareShareNotice, caps.Notices);
        Assert.Contains(UnixDependencyHints.SoftwareViewNotice, caps.Notices);
        Assert.DoesNotContain(UnixDependencyHints.H264ShareNotice, caps.Notices);
        Assert.DoesNotContain(UnixDependencyHints.H264ViewNotice, caps.Notices);
    }

    [Fact]
    public void Linux_NoHardware_WithoutSoftwareEncoder_CannotShare_AndSuggestsLibx264()
    {
        var caps = LinuxCapabilities.Build(LinuxNoHardware());
        Assert.False(caps.CanShare);
        Assert.True(caps.CanView); // 软件解码仍可观看
        Assert.StartsWith(VideoEncoderPolicy.NoAnyEncoderMessage, caps.ScreenShareHint);
        Assert.EndsWith(UnixDependencyHints.SoftwareEncoderHint, caps.ScreenShareHint);
        Assert.Empty(caps.SoftwareEncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareDecodeCodecs);

        // ffmpeg 连 h264 解码器都没有：不能观看
        var noDecoder = LinuxCapabilities.Build(LinuxNoHardware() with { HasH264Decoder = false });
        Assert.False(noDecoder.CanView);
        Assert.StartsWith(ScreenShareProtocol.NoDecoderMessage, noDecoder.ViewHint);
    }

    [Fact]
    public void Linux_HardwarePreferred_SoftwareOnlyForMissingH264()
    {
        // H.265 / H.264 都有硬件：不标软件，即使 ffmpeg 带 libx264
        var allHardware = LinuxCapabilities.Build(LinuxNoHardware() with
        {
            RenderNodeCount = 1,
            HasVaapiHwAccel = true,
            HasHevcVaapiEncoder = true,
            HasH264VaapiEncoder = true,
            HasSoftwareH264Encoder = true,
            EncoderProbe = LinuxProbeState.Succeeded,
            DecoderProbe = LinuxProbeState.Succeeded,
            H264EncoderProbe = LinuxProbeState.Succeeded,
            H264DecoderProbe = LinuxProbeState.Succeeded
        });
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], allHardware.EncodeCodecs);
        Assert.Empty(allHardware.SoftwareEncodeCodecs);
        Assert.Empty(allHardware.SoftwareDecodeCodecs);

        // 只有 H.265 硬件：H.264 由软件补上（给不能解 H.265 的观众用），不另加提示
        var hevcOnly = LinuxCapabilities.Build(LinuxNoHardware() with
        {
            RenderNodeCount = 1,
            HasVaapiHwAccel = true,
            HasHevcVaapiEncoder = true,
            HasSoftwareH264Encoder = true,
            EncoderProbe = LinuxProbeState.Succeeded,
            DecoderProbe = LinuxProbeState.Succeeded
        });
        Assert.Equal([VideoCodec.Hevc, VideoCodec.H264], hevcOnly.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], hevcOnly.SoftwareEncodeCodecs);
        Assert.DoesNotContain(UnixDependencyHints.SoftwareShareNotice, hevcOnly.Notices);
        Assert.DoesNotContain(UnixDependencyHints.SoftwareViewNotice, hevcOnly.Notices);
    }

    // ---------------- macOS 能力 ----------------

    private static MacCapabilityInputs MacNoHardware() => new()
    {
        IsMacOS = true,
        IsArm64 = false,
        FfmpegFound = true,
        HasAvFoundation = true,
        HasHevcDecoder = true,
        HasH264Decoder = true,
        HasVideoToolboxHwAccel = false,
        NativeAvailable = true,
        DisplayCount = 1,
        ScreenRecording = true,
        Accessibility = true,
        EncoderProbe = MacProbeState.Failed,
        DecoderProbe = MacProbeState.Failed,
        H264EncoderProbe = MacProbeState.Failed,
        H264DecoderProbe = MacProbeState.Failed
    };

    [Fact]
    public void Mac_NoVideoToolbox_WithLibx264_SharesAndViewsInSoftware()
    {
        var caps = MacCapabilities.Build(MacNoHardware() with { HasSoftwareH264Encoder = true });
        Assert.True(caps.CanShareScreen && caps.CanView);
        Assert.Equal([VideoCodec.H264], caps.EncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareEncodeCodecs);
        Assert.Equal([VideoCodec.H264], caps.SoftwareDecodeCodecs);
        Assert.Contains(MacHints.SoftwareShareNotice, caps.Notices);
        Assert.Contains(MacHints.SoftwareViewNotice, caps.Notices);

        var noX264 = MacCapabilities.Build(MacNoHardware());
        Assert.False(noX264.CanShareScreen);
        Assert.EndsWith(UnixDependencyHints.SoftwareEncoderHint, noX264.ScreenShareHint);
        Assert.True(noX264.CanView);
    }

    [Fact]
    public void Hints_AreConciseOneLiners()
    {
        foreach (var text in new[]
                 {
                     UnixDependencyHints.SoftwareShareInfo, UnixDependencyHints.SoftwareViewInfo, UnixDependencyHints.SoftwareEncoderHint,
                     UnixDependencyHints.SoftwareShareTitle, UnixDependencyHints.SoftwareViewTitle
                 })
        {
            Assert.DoesNotContain('\n', text);
            Assert.True(text.Length <= 60, text);
        }
        Assert.Contains("libx264", UnixDependencyHints.SoftwareEncoderHint);
        Assert.Contains("CPU", UnixDependencyHints.SoftwareShareInfo);
    }

    // ---------------- 辅助 ----------------

    private static FfmpegInfo Ffmpeg(string[]? encoders = null, string[]? decoders = null) => new(
        "/no/such/ffmpeg-sw264",
        new Version(7, 1),
        new HashSet<string>(encoders ?? [], StringComparer.Ordinal),
        new HashSet<string>(decoders ?? ["hevc", "h264"], StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));

    /// <summary>4K 源；记录每次生成采集参数时的帧率。</summary>
    private sealed class RecordingBackend(IReadOnlyList<FfmpegEncoderProfile> hardware) : IFfmpegCaptureBackend
    {
        public List<int> FpsRequests { get; } = [];

        public FfmpegCaptureInputResult CreateCaptureInput(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg)
        {
            FpsRequests.Add(fps);
            return FfmpegCaptureInputResult.Success(new FfmpegCaptureInput(["-f", "lavfi", "-i", $"testsrc2=size=3840x2160:rate={fps}"], 3840, 2160));
        }

        public ScreenRect? GetTargetBounds(VideoCaptureTarget target) => new ScreenRect(0, 0, 3840, 2160);

        public bool IsTargetClosed(VideoCaptureTarget target) => false;

        public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => [.. hardware.Where(p => p.Codec == VideoCodec.Hevc)];

        public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg, VideoCodec codec) => [.. hardware.Where(p => p.Codec == codec)];
    }

    private sealed class ConfigHost : IVideoStreamHost
    {
        public List<(int W, int H, int Fps)> Configs { get; } = [];

        public bool HasViewers => true;

        public int BitrateMbps => VideoBitrates.Default;

        public bool ConsumeBitrateChanged() => false;

        public void OnEncodedFrame(byte[] annexB, long ptsUs)
        {
        }

        public void BroadcastVideoConfig(int width, int height, int fps)
        {
            lock (Configs) Configs.Add((width, height, fps));
        }

        public void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight)
        {
        }

        public void NotifyStateChanged()
        {
        }
    }

    private sealed class NullViewportChannel : IViewportChannel
    {
        public Task AttachSurfaceAsync(string path) => Task.CompletedTask;

        public void NotifyFrame(int slot, long seq, int width, int height)
        {
        }

        public void SendCursor(EasyTierExt.Contracts.Ipc.UiViewportCursorParams cursor)
        {
        }
    }
}
