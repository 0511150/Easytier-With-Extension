using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using EasyTierExt.Contracts.Ipc;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Linux;
using ScreenShare.Platform.Unix;
using Xunit;
using EasyTierExt.PluginKit.Imaging;

namespace EasyTierExt.Tests;

/// <summary>Linux / macOS 共用的 ffmpeg 设施、码流切分、PNG、shared_memory 呈现与输入转换（纯托管部分在任何系统上都能测）。</summary>
public class ScreenShareUnixInfraTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // ---------------- FfmpegLocator ----------------

    [Fact]
    public void FfmpegLocator_UnixCandidates_FollowPathThenHomebrewAndSystemDirs()
    {
        var candidates = FfmpegLocator.CandidatePaths("ffmpeg", "/usr/local/sbin:/usr/bin::relative/bin:/usr/bin/", isWindows: false);
        Assert.Equal(
            ["/usr/local/sbin/ffmpeg", "/usr/bin/ffmpeg", "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/snap/bin/ffmpeg"],
            candidates);

        // macOS GUI 程序的 PATH 只有 /usr/bin:/bin，Homebrew 安装在 /opt/homebrew/bin 也要找到
        var found = FfmpegLocator.Resolve("ffmpeg", "/usr/bin:/bin", null, isWindows: false, p => p == "/opt/homebrew/bin/ffmpeg");
        Assert.Equal("/opt/homebrew/bin/ffmpeg", found);
        Assert.Null(FfmpegLocator.Resolve("ffmpeg", "/usr/bin", null, isWindows: false, _ => false));
    }

    [Fact]
    public void FfmpegLocator_OverrideAndWindowsPathRules()
    {
        Assert.Equal("/custom/ffmpeg", FfmpegLocator.Resolve("ffmpeg", "/usr/bin", "/custom/ffmpeg", false, p => p is "/custom/ffmpeg" or "/usr/bin/ffmpeg"));
        // 覆盖路径不存在时按常规顺序继续找
        Assert.Equal("/usr/bin/ffmpeg", FfmpegLocator.Resolve("ffmpeg", "/usr/bin", "/missing/ffmpeg", false, p => p == "/usr/bin/ffmpeg"));

        var win = FfmpegLocator.CandidatePaths("ffmpeg", @"C:\tools;C:\Tools\;relative;""C:\Program Files\ff""", isWindows: true);
        Assert.Equal([@"C:\tools\ffmpeg.exe", @"C:\Program Files\ff\ffmpeg.exe"], win);
        Assert.DoesNotContain(win, p => p.StartsWith("/opt", StringComparison.Ordinal));
    }

    [Fact]
    public void FfmpegToolchain_CachesUntilRefreshFindsNewInstall()
    {
        int locateCalls = 0;
        string? path = null;
        var toolchain = new FfmpegToolchain(() => { locateCalls++; return path; }, p => FfmpegInfo.Minimal(p));
        Assert.Null(toolchain.Get());
        Assert.Null(toolchain.Get());
        Assert.Equal(1, locateCalls);

        path = Environment.ProcessPath!; // 任意存在的文件，模拟“刚装好 ffmpeg”
        var info = toolchain.Refresh();
        Assert.NotNull(info);
        Assert.Equal(path, info!.Path);
        Assert.Same(info, toolchain.Refresh());
    }

    // ---------------- FfmpegProbe ----------------

    [Fact]
    public void FfmpegProbe_ParsesVersionCodecsHwAccelsAndDevices()
    {
        Assert.Equal(new Version(6, 1, 1), FfmpegProbe.ParseVersion("ffmpeg version 6.1.1-3ubuntu5 Copyright (c) 2000-2023"));
        Assert.Equal(new Version(4, 4, 2), FfmpegProbe.ParseVersion("ffmpeg version 4.4.2-0ubuntu0.22.04.1 Copyright"));
        Assert.Equal(new Version(7, 0, 0), FfmpegProbe.ParseVersion("ffmpeg version n7.0 Copyright"));
        Assert.Equal(new Version(8, 0, 1), FfmpegProbe.ParseVersion("ffmpeg version 8.0.1-essentials_build-www.gyan.dev"));
        Assert.Null(FfmpegProbe.ParseVersion("ffmpeg version N-112345-g0123abcd Copyright"));

        const string encoders = """
            Encoders:
             V..... = Video
             A..... = Audio
             ------
             V....D libx264              libx264 H.264 / AVC / MPEG-4 AVC (codec h264)
             V....D h264_vaapi           H.264/AVC (VAAPI) (codec h264)
             V..... hevc_videotoolbox    VideoToolbox H.265 Encoder (codec hevc)
             A....D libopus              libopus Opus (codec opus)
            """;
        var video = FfmpegProbe.ParseCodecList(encoders, 'V');
        Assert.Equal(["h264_vaapi", "hevc_videotoolbox", "libx264"], video.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["libopus"], FfmpegProbe.ParseCodecList(encoders, 'A').ToArray());

        var hw = FfmpegProbe.ParseHwAccels("Hardware acceleration methods:\nvaapi\nvdpau\n\n");
        Assert.True(hw.SetEquals(["vaapi", "vdpau"]));

        const string devices = """
            Devices:
             D. = Demuxing supported
             .E = Muxing supported
             ---
             D  avfoundation    AVFoundation input device
              E audiotoolbox    AudioToolbox output device
             DE pulse           Pulse audio output
              E sdl,sdl2        SDL2 output device
             D  x11grab         X11 screen capture, using XCB
            """;
        var (inputs, outputs) = FfmpegProbe.ParseDevices(devices);
        Assert.True(inputs.SetEquals(["avfoundation", "pulse", "x11grab"]));
        Assert.True(outputs.SetEquals(["audiotoolbox", "pulse", "sdl", "sdl2"]));
    }

    // ---------------- FfmpegArgs ----------------

    [Fact]
    public void BuildEncode_Nvenc_ScalesWithSameLetterboxAsWindows_AndOutputsHevcAnnexB()
    {
        var input = new[] { "-f", "x11grab", "-framerate", "30", "-draw_mouse", "0", "-video_size", "1920x1080", "-i", ":0.0+0,0" };
        var args = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
            FfmpegEncoderProfiles.Nvenc, input, 1920, 1080, 1920, 1200, 30, 8, 1.0, new Version(6, 1)));

        Assert.Equal(["-hide_banner", "-loglevel", "error", "-nostdin"], args.Take(4).ToArray());
        int inputIndex = args.IndexOf("x11grab") - 1;
        Assert.Equal(input, args.Skip(inputIndex).Take(input.Length).ToArray());
        // 与 ColorConvert.ComputeLetterboxFit 一致：1920x1080 放进 1920x1200，上下各 60 像素黑边
        Assert.Equal("scale=1920:1080:flags=bilinear,pad=1920:1200:0:60:black,format=yuv420p", ValueAfter(args, "-vf"));
        Assert.Equal("passthrough", ValueAfter(args, "-fps_mode"));
        Assert.Equal("hevc_nvenc", ValueAfter(args, "-c:v"));
        Assert.Equal("ull", ValueAfter(args, "-tune"));
        Assert.Equal("8000k", ValueAfter(args, "-b:v"));
        Assert.Equal("8000k", ValueAfter(args, "-maxrate"));
        Assert.Equal("4000k", ValueAfter(args, "-bufsize"));
        Assert.Equal("30", ValueAfter(args, "-g"));
        Assert.Equal("0", ValueAfter(args, "-bf"));
        Assert.Equal("1", ValueAfter(args, "-flush_packets"));
        Assert.Equal("expr:gte(t,n_forced*1)", ValueAfter(args, "-force_key_frames"));
        Assert.Equal(["-f", "hevc", "pipe:1"], args.TakeLast(3).ToArray());
        Assert.True(args.IndexOf("-vf") > inputIndex);

        // 每档码率都写进命令行（运行中改码率靠重启子进程）
        foreach (int mbps in VideoBitrates.Ladder)
        {
            var withRate = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
                FfmpegEncoderProfiles.Nvenc, input, 1920, 1080, 1920, 1080, 30, mbps, 1.0, null));
            Assert.Equal($"{mbps * 1000}k", ValueAfter(withRate, "-b:v"));
        }
    }

    [Fact]
    public void BuildEncode_HardwareProfiles_PlaceDeviceArgsBeforeInput_AndUploadFrames()
    {
        var input = new[] { "-f", "lavfi", "-i", "testsrc2" };
        var vaapi = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
            FfmpegEncoderProfiles.Vaapi(), input, 2560, 1600, 1920, 1080, 60, 12, 2.0, new Version(4, 4),
            InputFilter: "crop=800:600:10:20"));
        Assert.True(vaapi.IndexOf("-vaapi_device") < vaapi.IndexOf("lavfi"));
        Assert.Equal(FfmpegEncoderProfiles.DefaultVaapiDevice, ValueAfter(vaapi, "-vaapi_device"));
        Assert.Equal("crop=800:600:10:20,scale=1728:1080:flags=bilinear,pad=1920:1080:96:0:black,format=nv12,hwupload", ValueAfter(vaapi, "-vf"));
        Assert.Equal("passthrough", ValueAfter(vaapi, "-vsync")); // ffmpeg 4.4 没有 -fps_mode
        Assert.Equal("hevc_vaapi", ValueAfter(vaapi, "-c:v"));
        Assert.Equal("120", ValueAfter(vaapi, "-g"));
        Assert.Equal(["-f", "hevc", "pipe:1"], vaapi.TakeLast(3).ToArray());

        // 只有 H.265 硬件编码器模板；VideoToolbox 不允许退回软件编码
        Assert.Equal(["hevc_nvenc", "hevc_qsv", "hevc_videotoolbox"],
            new[] { FfmpegEncoderProfiles.Nvenc, FfmpegEncoderProfiles.Qsv, FfmpegEncoderProfiles.VideoToolbox }.Select(p => p.Name));
        var vt = FfmpegEncoderProfiles.ForName("hevc_videotoolbox");
        Assert.Same(FfmpegEncoderProfiles.VideoToolbox, vt);
        Assert.Equal("nv12", vt.PixelFormat);
        Assert.Equal(["-allow_sw", "0"], vt.CodecArgs.SkipWhile(a => a != "-allow_sw").Take(2));
        Assert.Equal(["-vaapi_device", "/dev/dri/renderD129"], FfmpegEncoderProfiles.ForName("hevc_vaapi", "/dev/dri/renderD129").GlobalArgs);
        var unknown = FfmpegEncoderProfiles.ForName("hevc_amf");
        Assert.Equal(("hevc_amf", "yuv420p"), (unknown.Name, unknown.PixelFormat));
        Assert.Empty(unknown.CodecArgs);
    }

    [Fact]
    public void BuildDecode_ForcesHardwareFrames_ThenDownloadsBeforeScaling()
    {
        // macOS：-hwaccel videotoolbox -hwaccel_output_format videotoolbox_vld，滤镜以 hwdownload,format=nv12 开头
        var vt = new FfmpegHardwareDecoder("videotoolbox", ["-hwaccel", "videotoolbox"], "videotoolbox_vld");
        var decode = FfmpegArgs.BuildDecode(1280, 720, vt, null);
        Assert.Equal("low_delay", ValueAfter(decode, "-flags"));
        Assert.DoesNotContain("nobuffer", decode); // 裸码流输入下 nobuffer 会导致解不出画面
        Assert.True(decode.IndexOf("-hwaccel") < decode.IndexOf("-i"));
        Assert.Equal("videotoolbox", ValueAfter(decode, "-hwaccel"));
        Assert.Equal("videotoolbox_vld", ValueAfter(decode, "-hwaccel_output_format"));
        Assert.True(decode.IndexOf("-hwaccel_output_format") < decode.IndexOf("-i"));
        Assert.Equal("hevc", decode[decode.IndexOf("-i") - 1]);
        Assert.Equal("pipe:0", ValueAfter(decode, "-i"));
        Assert.Equal("hwdownload,format=nv12,scale=1280:720:flags=bilinear,format=bgra", ValueAfter(decode, "-vf"));
        Assert.DoesNotContain("h264", decode);

        // Linux：VAAPI 带设备、CUDA
        var vaapi = FfmpegArgs.BuildDecode(640, 360, new FfmpegHardwareDecoder("vaapi:/dev/dri/renderD128", ["-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128"], "vaapi"), new Version(6, 1));
        Assert.Equal(["-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128", "-hwaccel_output_format", "vaapi", "-f", "hevc", "-i", "pipe:0"],
            vaapi.SkipWhile(a => a != "-hwaccel").Take(10));
        var cuda = FfmpegArgs.BuildDecode(640, 360, new FfmpegHardwareDecoder("cuda", ["-hwaccel", "cuda"], "cuda", "nv12"), null);
        Assert.Equal("cuda", ValueAfter(cuda, "-hwaccel_output_format"));
        Assert.StartsWith("hwdownload,format=nv12,", ValueAfter(cuda, "-vf"));
        Assert.Equal("hwdownload,format=p010,scale=2:2:flags=bilinear,format=bgra", FfmpegArgs.BuildHardwareDownloadFilter(1, 1, "p010"));
        // 输出端 rawvideo 必须单线程：帧级多线程会压住一帧，实时码流下画面总是慢一帧
        int outputCodec = decode.IndexOf("-c:v");
        Assert.True(outputCodec > decode.IndexOf("-i"));
        Assert.Equal("rawvideo", decode[outputCodec + 1]);
        Assert.Equal("1", ValueAfter(decode, "-threads"));
        Assert.True(decode.IndexOf("-threads") > decode.IndexOf("-i"));
        Assert.Equal(["-f", "rawvideo", "pipe:1"], decode.TakeLast(3).ToArray());

        var snapshot = FfmpegArgs.BuildSnapshot(["-f", "avfoundation", "-i", "1:none"], 288, 162);
        Assert.Equal("1", ValueAfter(snapshot, "-frames:v"));
        Assert.StartsWith("scale=288:162:force_original_aspect_ratio=decrease", ValueAfter(snapshot, "-vf"));
        Assert.EndsWith("pad=288:162:(ow-iw)/2:(oh-ih)/2:black,format=bgra", ValueAfter(snapshot, "-vf"));

        var capture = FfmpegArgs.BuildPcmCapture(["-f", "pulse", "-i", "sink.monitor"]);
        Assert.Equal(["-ac", "2"], capture.Skip(capture.IndexOf("-ac")).Take(2).ToArray());
        Assert.Equal("48000", ValueAfter(capture, "-ar"));
        Assert.Equal(["-f", "s16le", "-flush_packets", "1", "pipe:1"], capture.TakeLast(5).ToArray());

        var playback = FfmpegArgs.BuildPcmPlayback(["-f", "pulse", "default"]);
        Assert.Equal("s16le", playback[playback.IndexOf("-i") - 5]);
        Assert.Equal(["-i", "pipe:0", "-f", "pulse", "default"], playback.TakeLast(5).ToArray());
    }

    // ---------------- Annex B ----------------

    [Fact]
    public void AnnexB_FindStartCode_HandlesThreeAndFourByteCodes()
    {
        byte[] data = [0xAA, 0, 0, 1, 0x67, 0x11, 0, 0, 0, 1, 0x68, 0x22];
        Assert.Equal(1, AnnexB.FindStartCode(data, 0, out int h1));
        Assert.Equal(4, h1);
        Assert.Equal(6, AnnexB.FindStartCode(data, h1, out int h2));
        Assert.Equal(10, h2);
        Assert.Equal(-1, AnnexB.FindStartCode(data, h2, out _));

        var nals = AnnexB.SplitNalUnits(data);
        Assert.Equal(2, nals.Count);
        Assert.Equal((1, 5, 4), nals[0]);
        Assert.Equal((6, 6, 10), nals[1]);
    }

    [Fact]
    public void AccessUnitSplitter_Hevc_SplitsFramesAtAnyChunkBoundary()
    {
        byte[] vps = [0, 0, 0, 1, 0x40, 0x01, 0x0C, 0xAA];
        byte[] sps = [0, 0, 0, 1, 0x42, 0x01, 0x01, 0xBB];
        byte[] pps = [0, 0, 0, 1, 0x44, 0x01, 0xC1, 0xCC];
        byte[] idr = [0, 0, 0, 1, 0x26, 0x01, 0xAF, 0x12];       // IDR_W_RADL，首个片
        byte[] p1 = [0, 0, 1, 0x02, 0x01, 0xD0, 0x34];            // TRAIL_R，首个片（三字节起始码）
        byte[] p2a = [0, 0, 0, 1, 0x02, 0x01, 0xD0, 0x44];
        byte[] p2b = [0, 0, 0, 1, 0x02, 0x01, 0x50, 0x66];         // first_slice_segment_in_pic_flag = 0：同一帧的第二个片
        byte[] stream = [.. vps, .. sps, .. pps, .. idr, .. p1, .. p2a, .. p2b];

        foreach (int chunk in new[] { 1, 2, 3, 5, 7, 64 })
        {
            var splitter = new AnnexBAccessUnitSplitter();
            var units = new List<EncodedAccessUnit>();
            for (int i = 0; i < stream.Length; i += chunk)
            {
                splitter.Push(stream.AsSpan(i, Math.Min(chunk, stream.Length - i)), units);
            }
            Assert.Equal(2, units.Count); // 最后一帧要等 Flush
            splitter.Flush(units);
            Assert.Equal(3, units.Count);

            Assert.True(units[0].IsKeyFrame);
            Assert.True(units[0].HasParameterSets);
            Assert.Equal((byte[])[.. vps, .. sps, .. pps, .. idr], units[0].Data);
            Assert.False(units[1].IsKeyFrame);
            Assert.Equal(p1, units[1].Data);
            Assert.Equal((byte[])[.. p2a, .. p2b], units[2].Data);
            Assert.Equal((byte[])[.. vps, .. sps, .. pps], splitter.CachedParameterSets);
        }

        // 输入暂停（画面静止、编码器不再出帧）：缓冲中的最后一帧不必等下一帧
        var idle = new AnnexBAccessUnitSplitter();
        var got = new List<EncodedAccessUnit>();
        idle.Push([.. vps, .. sps], got);
        Assert.False(idle.TryCompletePicture(got)); // 只有参数集：继续等
        idle.Push([.. pps, .. idr], got);
        Assert.Empty(got);
        Assert.True(idle.TryCompletePicture(got));
        Assert.Equal((byte[])[.. vps, .. sps, .. pps, .. idr], Assert.Single(got).Data);
        Assert.True(got[0].IsKeyFrame && got[0].HasParameterSets);
        Assert.False(idle.TryCompletePicture(got));
        idle.Push(p1, got);
        Assert.True(idle.TryCompletePicture(got));
        Assert.Equal(p1, got[1].Data);
        // 之后的数据从新的访问单元开始
        idle.Push([.. p2a, .. p2b], got);
        idle.Flush(got);
        Assert.Equal((byte[])[.. p2a, .. p2b], got[2].Data);
    }

    [Fact]
    public void AccessUnitSplitter_Hevc_DetectsIrapAndParameterSets_AndRepairsKeyFrames()
    {
        byte[] vps = [0, 0, 0, 1, 0x40, 0x01, 0x0C, 0xAA];
        byte[] sps = [0, 0, 0, 1, 0x42, 0x01, 0x01, 0xBB];
        byte[] pps = [0, 0, 0, 1, 0x44, 0x01, 0xC1, 0xCC];
        byte[] idr = [0, 0, 0, 1, 0x26, 0x01, 0xAF, 0x12];   // IDR_W_RADL，首个片
        byte[] trail = [0, 0, 0, 1, 0x02, 0x01, 0xD0, 0x34]; // TRAIL_R，首个片
        byte[] idrOnly = [0, 0, 0, 1, 0x28, 0x01, 0xAF, 0x56]; // IDR_N_LP，缺参数集
        byte[] stream = [.. vps, .. sps, .. pps, .. idr, .. trail, .. idrOnly];

        var splitter = new AnnexBAccessUnitSplitter();
        var units = new List<EncodedAccessUnit>();
        splitter.Push(stream, units);
        splitter.Flush(units);

        Assert.Equal(3, units.Count);
        Assert.True(units[0].IsKeyFrame && units[0].HasParameterSets);
        Assert.False(units[1].IsKeyFrame);
        Assert.True(units[2].IsKeyFrame);
        Assert.False(units[2].HasParameterSets);
        Assert.Equal((byte[])[.. vps, .. sps, .. pps], splitter.CachedParameterSets);

        var repaired = AnnexB.EnsureParameterSets(units[2], splitter.CachedParameterSets);
        Assert.True(repaired.HasParameterSets);
        Assert.Equal((byte[])[.. vps, .. sps, .. pps, .. idrOnly], repaired.Data);
        Assert.True(VideoCodecs.ContainsParameterSets(repaired.Data));
        // 非关键帧不补
        Assert.Same(units[1].Data, AnnexB.EnsureParameterSets(units[1], splitter.CachedParameterSets).Data);
    }

    [Fact]
    public void AnnexB_AccessUnitDelimiters_AreRecognizedAndStripped()
    {
        Assert.True(AnnexB.IsAccessUnitDelimiter(AnnexB.NalType(AnnexB.AccessUnitDelimiter[4])));
        Assert.Equal(35, AnnexB.NalType(AnnexB.AccessUnitDelimiter[4]));

        byte[] frame = [0, 0, 0, 1, 0x02, 0x01, 0xD0, 0x22];
        byte[] withAud = [.. AnnexB.AccessUnitDelimiter, .. frame];
        Assert.Equal(frame, AnnexB.StripLeadingAccessUnitDelimiter(withAud).ToArray());
        Assert.Equal(frame, AnnexB.StripLeadingAccessUnitDelimiter(frame).ToArray());
        Assert.True(AnnexB.StripLeadingAccessUnitDelimiter(AnnexB.AccessUnitDelimiter).IsEmpty);

        // 分隔符开始新的访问单元
        var splitter = new AnnexBAccessUnitSplitter();
        var units = new List<EncodedAccessUnit>();
        splitter.Push([.. frame, .. AnnexB.AccessUnitDelimiter, .. frame], units);
        Assert.Single(units);
        Assert.Equal(frame, units[0].Data);
    }

    // ---------------- PNG / 缩放 ----------------

    [Fact]
    public void PngEncoder_OutputDecodesToSamePixels()
    {
        const int w = 37, h = 23;
        int stride = w * 4 + 8; // 带行尾填充
        var bgra = new byte[stride * h];
        var rng = new Random(42);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = y * stride + x * 4;
                bgra[o] = (byte)(x * 7);
                bgra[o + 1] = (byte)(y * 11);
                bgra[o + 2] = (byte)rng.Next(256);
                bgra[o + 3] = (byte)rng.Next(256);
            }
        }

        foreach (bool alpha in new[] { false, true })
        {
            var png = PngEncoder.EncodeBgra(bgra, w, h, stride, includeAlpha: alpha);
            var (dw, dh, rgba) = TestPngDecoder.Decode(png);
            Assert.Equal((w, h), (dw, dh));
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int s = y * stride + x * 4;
                    int d = (y * w + x) * 4;
                    Assert.Equal(bgra[s + 2], rgba[d]);
                    Assert.Equal(bgra[s + 1], rgba[d + 1]);
                    Assert.Equal(bgra[s], rgba[d + 2]);
                    Assert.Equal(alpha ? bgra[s + 3] : (byte)255, rgba[d + 3]);
                }
            }
        }
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));
    }

#if WINDOWS
    [Fact]
    public async Task PngEncoder_OutputIsAcceptedByWindowsImagingDecoder()
    {
        const int w = 64, h = 40;
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 10;
            bgra[i + 1] = 200;
            bgra[i + 2] = 30;
            bgra[i + 3] = 255;
        }
        var png = PngEncoder.EncodeBgra(bgra, w, h, w * 4);

        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(stream))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        Assert.Equal((uint)w, decoder.PixelWidth);
        Assert.Equal((uint)h, decoder.PixelHeight);
        var pixels = (await decoder.GetPixelDataAsync(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
            new Windows.Graphics.Imaging.BitmapTransform(),
            Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage)).DetachPixelData();
        Assert.Equal([10, 200, 30], pixels.Take(3).ToArray());
    }
#endif

    [Fact]
    public void BgraImage_FitInto_LetterboxesAndAveragesWhenShrinking()
    {
        // 200x100 纯红 → 288x162：等比 288x144，上下各 9 行黑边
        var red = new byte[200 * 100 * 4];
        for (int i = 0; i < red.Length; i += 4) { red[i + 2] = 255; red[i + 3] = 255; }
        var thumb = BgraImage.FitInto(red, 200, 100, 200 * 4, 288, 162);
        Assert.Equal((0, 9, 288, 144), BgraImage.ComputeFit(200, 100, 288, 162));
        Assert.Equal([0, 0, 0, 255], thumb.AsSpan(0, 4).ToArray());                       // 黑边
        int center = (81 * 288 + 144) * 4;
        Assert.Equal([0, 0, 255, 255], thumb.AsSpan(center, 4).ToArray());

        // 2x2 黑白棋盘缩成 1x1：面积平均为灰
        byte[] checker = [0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 255];
        var gray = BgraImage.FitInto(checker, 2, 2, 8, 1, 1);
        Assert.InRange(gray[0], 126, 128);

        var b64 = BgraImage.ToThumbnailPngBase64(red, 200, 100, 800, 288, 162);
        var (tw, th, _) = TestPngDecoder.Decode(Convert.FromBase64String(b64!));
        Assert.Equal((288, 162), (tw, th));
        Assert.Null(BgraImage.ToThumbnailPngBase64(red, 0, 100, 800, 288, 162));
    }

    // ---------------- 远控输入 ----------------

    [Fact]
    public void ViewportInputTranslator_MapsHostInputToRemoteControlMessages()
    {
        static TranslatedInput One(EventViewportInputParams p) => Assert.Single(ViewportInputTranslator.Translate(p));

        var move = One(new EventViewportInputParams { Kind = ViewportInputKinds.MouseMove, X = 0.25, Y = 1.4 });
        Assert.Equal((TranslatedInputKind.Mouse, 0.25, 1.4, RemoteMouseFlags.Move, 0), (move.Kind, move.X, move.Y, move.Flags, move.MouseData));

        var left = One(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.5, Y = 0.5, Button = "left" });
        Assert.Equal(RemoteMouseFlags.Move | RemoteMouseFlags.LeftDown, left.Flags);
        var outside = One(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = -0.1, Y = 0.5, Button = "left" });
        Assert.Equal((-0.1, 0.5), (outside.X, outside.Y));
        var x2 = One(new EventViewportInputParams { Kind = ViewportInputKinds.MouseUp, X = 0.5, Y = 0.5, Button = "x2" });
        Assert.Equal((RemoteMouseFlags.Move | RemoteMouseFlags.XUp, RemoteMouseFlags.XButton2), (x2.Flags, x2.MouseData));
        Assert.Empty(ViewportInputTranslator.Translate(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, Button = "x9" }));
        Assert.Empty(ViewportInputTranslator.Translate(new EventViewportInputParams { Kind = ViewportInputKinds.MouseMove, X = double.NaN }));

        var wheel = ViewportInputTranslator.Translate(new EventViewportInputParams { Kind = ViewportInputKinds.Wheel, X = 0.1, Y = 0.2, DeltaY = 1, DeltaX = -0.5 });
        Assert.Equal(2, wheel.Count);
        Assert.Equal((RemoteMouseFlags.Move | RemoteMouseFlags.Wheel, 120), (wheel[0].Flags, wheel[0].MouseData));
        Assert.Equal((RemoteMouseFlags.Move | RemoteMouseFlags.HWheel, -60), (wheel[1].Flags, wheel[1].MouseData));

        var enter = One(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0x1C, Extended = true });
        Assert.Equal((TranslatedInputKind.Key, (ushort)0x1C, true, false), (enter.Kind, enter.ScanCode, enter.Extended, enter.KeyUp));
        var up = One(new EventViewportInputParams { Kind = ViewportInputKinds.KeyUp, ScanCode = 0x1E });
        Assert.True(up.KeyUp);

        // Ctrl + Alt + Esc 释放远控；单独的 Esc 照常发送
        var release = One(new EventViewportInputParams
        {
            Kind = ViewportInputKinds.KeyDown,
            ScanCode = 0x01,
            Modifiers = ViewportModifiers.Control | ViewportModifiers.Alt
        });
        Assert.Equal(TranslatedInputKind.ReleaseControl, release.Kind);
        Assert.Equal(TranslatedInputKind.Key, One(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0x01 }).Kind);
        Assert.Equal(TranslatedInputKind.FocusLost, One(new EventViewportInputParams { Kind = ViewportInputKinds.FocusLost }).Kind);
        Assert.Empty(ViewportInputTranslator.Translate(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0 }));
    }

    [Fact]
    public void RemoteInputDecoder_SplitsWindowsMouseFlagsInOrder()
    {
        var actions = RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Move | RemoteMouseFlags.LeftDown | RemoteMouseFlags.RightUp, 0);
        Assert.Equal(
            [new RemoteMouseAction(RemoteMouseActionKind.Move), new(RemoteMouseActionKind.ButtonDown, RemoteMouseButton.Left), new(RemoteMouseActionKind.ButtonUp, RemoteMouseButton.Right)],
            actions);
        Assert.Equal([new RemoteMouseAction(RemoteMouseActionKind.ButtonDown, RemoteMouseButton.X2)], RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.XDown, 2));
        Assert.Equal([new RemoteMouseAction(RemoteMouseActionKind.Wheel, WheelDelta: -240)], RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.Wheel, -240));
        Assert.Equal([new RemoteMouseAction(RemoteMouseActionKind.HorizontalWheel, WheelDelta: 120)], RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.HWheel, 120));
        // 不带 Move 的按键不移动光标（与 Windows SendInput 一致）
        Assert.DoesNotContain(RemoteInputDecoder.DecodeMouse(RemoteMouseFlags.LeftUp, 0), a => a.Kind == RemoteMouseActionKind.Move);
    }

    [Fact]
    public void SharedMemoryPresenter_ForwardsInputOnlyWhileControlling_AndReleasesPressedKeys()
    {
        var channel = new RecordingChannel();
        using var presenter = new SharedMemoryViewportPresenter(channel, TempDir());
        var mice = new List<(double X, double Y, uint Flags, int Data)>();
        var keys = new List<(ushort Scan, bool Ext, bool Up)>();
        int escapes = 0;
        presenter.MouseEvent += (x, y, f, d) => mice.Add((x, y, f, d));
        presenter.KeyEvent += (s, e, u) => keys.Add((s, e, u));
        presenter.ControlEscapePressed += () => escapes++;

        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0x1E });
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0x01, Modifiers = ViewportModifiers.Control | ViewportModifiers.Alt });
        Assert.Empty(keys);
        Assert.Equal(0, escapes);

        presenter.ControlEnabled = true;
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0x1D });            // Ctrl
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.3, Y = 0.6, Button = "right" });
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0x01, Modifiers = ViewportModifiers.Control | ViewportModifiers.Alt });
        Assert.Equal(1, escapes);
        Assert.Equal([((ushort)0x1D, false, false)], keys);
        Assert.Equal((0.3, 0.6, RemoteMouseFlags.Move | RemoteMouseFlags.RightDown, 0), mice.Single());

        // 关闭远控：为仍按下的 Ctrl 与右键补发抬起，之后的输入不再转发
        presenter.ControlEnabled = false;
        Assert.Equal(((ushort)0x1D, false, true), keys.Last());
        Assert.Equal((0.3, 0.6, RemoteMouseFlags.RightUp, 0), mice.Last());
        int count = keys.Count + mice.Count;
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseMove, X = 0.1, Y = 0.1 });
        Assert.Equal(count, keys.Count + mice.Count);

        // 失去焦点同样释放
        presenter.ControlEnabled = true;
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.KeyDown, ScanCode = 0x2A });
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.FocusLost });
        Assert.Equal(((ushort)0x2A, false, true), keys.Last());

        // X1 / X2 共用 XUp 标志：同时按下时两个都要补发抬起
        mice.Clear();
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.2, Y = 0.2, Button = "x1" });
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.2, Y = 0.2, Button = "x2" });
        presenter.ControlEnabled = false;
        var released = mice.Skip(2).ToList();
        Assert.Equal(2, released.Count);
        Assert.All(released, m => Assert.Equal(RemoteMouseFlags.XUp, m.Flags));
        Assert.Equal([RemoteMouseFlags.XButton1, RemoteMouseFlags.XButton2], released.Select(m => m.Data).Order().ToArray());
    }

    [Fact]
    public void SharedMemoryPresenter_WritesFramesHostCanRead_AndReattachesForLargerFrames()
    {
        var dir = TempDir();
        var channel = new RecordingChannel();
        var presenter = new SharedMemoryViewportPresenter(channel, dir);
        try
        {
            var small = Solid(64, 32, 10, 20, 30);
            presenter.PresentBgra(small, 64, 32, 64 * 4);   // 首帧触发登记，登记完成前的帧丢弃
            Assert.True(channel.Attached.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => { presenter.PresentBgra(small, 64, 32, 64 * 4); return channel.Frames.Count > 0; }, TimeSpan.FromSeconds(5)));

            string path = Assert.Single(channel.Paths);
            Assert.StartsWith(Path.GetFullPath(dir), Path.GetFullPath(path));
            var (slot, seq, w, h) = channel.Frames.Last();
            Assert.Equal((64, 32), (w, h));
            using (var reader = ViewportSharedBuffer.OpenReader(path))
            {
                var pixels = new byte[64 * 32 * 4];
                Assert.True(reader.TryReadFrame(slot, seq, pixels, 64 * 4, out int rw, out int rh));
                Assert.Equal((64, 32), (rw, rh));
                Assert.Equal([10, 20, 30, 255], pixels.AsSpan(0, 4).ToArray());
            }

            // 隐藏时不写帧
            int before = channel.Frames.Count;
            presenter.Resize(1, 1, visible: false);
            presenter.PresentBgra(small, 64, 32, 64 * 4);
            Assert.Equal(before, channel.Frames.Count);

            // 重新可见后重新登记；更大的帧换新文件
            presenter.Resize(800, 600, visible: true);
            var large = Solid(320, 200, 1, 2, 3);
            Assert.True(SpinWait.SpinUntil(() => { presenter.PresentBgra(large, 320, 200, 320 * 4); return channel.Frames.Last().Width == 320; }, TimeSpan.FromSeconds(5)));
            Assert.True(channel.Paths.Count >= 2);
            Assert.NotEqual(path, channel.Paths.Last());
            Assert.False(File.Exists(path)); // 旧帧文件已删除
        }
        finally
        {
            presenter.Dispose();
            Assert.Empty(Directory.GetFiles(dir));
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void FfmpegVideoViewer_OutputSize_IsCappedAndEven()
    {
        Assert.Equal((1920, 1080), FfmpegVideoViewer.ComputeOutputSize(1920, 1080));
        Assert.Equal((2560, 1440), FfmpegVideoViewer.ComputeOutputSize(3840, 2160));
        Assert.Equal((2560, 1600), FfmpegVideoViewer.ComputeOutputSize(3840, 2400));
        Assert.Equal((1000, 700), FfmpegVideoViewer.ComputeOutputSize(1001, 701));

        // 没有 ffmpeg / 没有硬件解码：不能观看，也不会创建软件解码器
        using var viewer = new FfmpegVideoViewer(new SharedMemoryViewportPresenter(new RecordingChannel(), TempDir()), null, FfmpegDecoderOptions.None);
        Assert.False(viewer.SupportsHardwareDecoding());
        Assert.Null(viewer.CreateDecoder(640, 360));

        var hw = new FfmpegHardwareDecoder("vaapi", ["-hwaccel", "vaapi"], "vaapi");
        using var noFfmpeg = new FfmpegVideoViewer(new SharedMemoryViewportPresenter(new RecordingChannel(), TempDir()), null, new FfmpegDecoderOptions(hw));
        Assert.False(noFfmpeg.SupportsHardwareDecoding());
        Assert.Null(noFfmpeg.CreateDecoder(640, 360));

        using var noHardware = new FfmpegVideoViewer(new SharedMemoryViewportPresenter(new RecordingChannel(), TempDir()), FfmpegInfo.Minimal("ffmpeg"), FfmpegDecoderOptions.None);
        Assert.False(noHardware.SupportsHardwareDecoding());
        Assert.Null(noHardware.CreateDecoder(640, 360));

        // 每次检查都重新取硬件解码方式（用户装好驱动后不必重启插件）
        int calls = 0;
        using var refreshing = new FfmpegVideoViewer(new SharedMemoryViewportPresenter(new RecordingChannel(), TempDir()),
            () => FfmpegInfo.Minimal("ffmpeg"),
            _ => ++calls >= 2 ? new FfmpegDecoderOptions(hw) : FfmpegDecoderOptions.None);
        Assert.False(refreshing.SupportsHardwareDecoding());
        Assert.True(refreshing.SupportsHardwareDecoding());
        Assert.True(new FfmpegDecoderOptions(hw).SupportsHardware);
        Assert.False(FfmpegDecoderOptions.None.SupportsHardware);
    }

    // ---------------- 音频 ----------------

    [Fact]
    public void OpusPcmEncoder_Produces20msPackets_ThatDecodeBackToTone()
    {
        var packets = new List<byte[]>();
        var encoder = new OpusPcmEncoder(packets.Add);
        var pcm = new byte[OpusAudioFormat.SampleRate * 4]; // 1 秒
        for (int i = 0; i < OpusAudioFormat.SampleRate; i++)
        {
            short s = (short)(Math.Sin(2 * Math.PI * 440 * i / OpusAudioFormat.SampleRate) * 8000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), s);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2), s);
        }
        // 奇数字节切分，验证跨块拼接
        for (int i = 0; i < pcm.Length; i += 777)
        {
            encoder.WriteBytes(pcm.AsSpan(i, Math.Min(777, pcm.Length - i)));
        }
        Assert.Equal(50, packets.Count);

        var decoder = new OpusPcmDecoder();
        double energy = 0;
        int samples = 0;
        foreach (var packet in packets.Skip(5))
        {
            var decoded = decoder.Decode(packet);
            Assert.Equal(OpusAudioFormat.FrameSamplesPerChannel * 2, decoded.Length);
            foreach (var s in decoded) { energy += (double)s * s; samples++; }
        }
        double rms = Math.Sqrt(energy / samples);
        Assert.InRange(rms, 4000, 7500); // 正弦幅值 8000 → RMS ≈ 5657
        _ = decoder.Decode([0xFF, 0x00]); // 损坏的包不抛异常
    }

    // ---------------- 子进程 ----------------

    [Fact]
    public async Task FfmpegProcess_RunAsync_CollectsOutputErrorAndExitCode_AndKillsOnTimeout()
    {
        var (shell, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "echo hello& echo boom 1>&2& exit 3" })
            : ("/bin/sh", new[] { "-c", "printf hello; echo boom 1>&2; exit 3" });
        var result = await FfmpegProcess.RunAsync(shell, args, TimeSpan.FromSeconds(20));
        Assert.False(result.TimedOut);
        Assert.Equal(3, result.ExitCode);
        Assert.StartsWith("hello", Encoding.UTF8.GetString(result.StandardOutput));
        Assert.Contains("boom", result.StandardError);

        var (sleeper, sleepArgs) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "ping -n 30 127.0.0.1 >nul" })
            : ("/bin/sh", new[] { "-c", "sleep 30" });
        var started = DateTime.UtcNow;
        var timedOut = await FfmpegProcess.RunAsync(sleeper, sleepArgs, TimeSpan.FromMilliseconds(500));
        Assert.True(timedOut.TimedOut);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));

        var missing = await FfmpegProcess.RunAsync(Path.Combine(TempDir(), "no-such-ffmpeg"), [], TimeSpan.FromSeconds(5));
        Assert.Equal(-1, missing.ExitCode);
    }

    [Fact]
    public async Task UnixPlatforms_WithoutFfmpeg_ReportMissingDependency_WithoutThrowing()
    {
        // 平台实现的构造与能力探测在任何系统上都不得抛异常（构造函数里不能调用 X11 / CoreGraphics）
        var noFfmpeg = new FfmpegToolchain(() => null);
        IScreenSharePlatform[] platforms =
        [
            new LinuxScreenSharePlatform(noFfmpeg),
            new ScreenShare.Platform.MacOS.MacScreenSharePlatform(noFfmpeg)
        ];
        foreach (var platform in platforms)
        {
            var caps = platform.GetCapabilities();
            Assert.False(caps.CanShare);
            Assert.False(caps.CanView);
            Assert.Contains(caps.Notices, n => n.Title == UnixDependencyHints.FfmpegMissingTitle);

            using var streamer = platform.CreateVideoStreamer(new VideoStreamOptions(
                new VideoCaptureTarget("fullscreen", 0, 1, "", "wgc"), "original", 30));
            var result = await streamer.RunAsync(new NullStreamHost(), CancellationToken.None);
            Assert.Equal(VideoStreamEndReason.Unavailable, result.Reason);
            Assert.Contains("ffmpeg", result.Message);

            Assert.Null(platform.CreateAudioCapturer(_ => { }));
            Assert.IsType<NullAudioPlayer>(platform.CreateAudioPlayer());
            Assert.Null(platform.CreateViewer(new ViewerHostInfo(ViewportModes.Hwnd, 123, 800, 600, true), new RecordingChannel()));
            using var viewer = platform.CreateViewer(new ViewerHostInfo(ViewportModes.SharedMemory, 0, 800, 600, true), new RecordingChannel());
            Assert.NotNull(viewer);
            Assert.False(viewer!.SupportsHardwareDecoding());
            Assert.Null(viewer.CreateDecoder(640, 360));
            Assert.NotNull(platform.CursorSource);
            Assert.NotNull(platform.Sources.GetMonitors());
            platform.InputInjector.InjectKey(0x1E, false, false);
        }
    }

    [Fact]
    public void LinuxSession_DetectsWaylandAndX11()
    {
        Assert.Equal(LinuxDisplayServer.Wayland, LinuxSession.Detect("wayland", null, ":0"));
        Assert.Equal(LinuxDisplayServer.X11, LinuxSession.Detect("x11", "wayland-0", ":0"));
        Assert.Equal(LinuxDisplayServer.Wayland, LinuxSession.Detect(null, "wayland-0", ":0"));
        Assert.Equal(LinuxDisplayServer.X11, LinuxSession.Detect("", null, ":1"));
        Assert.Equal(LinuxDisplayServer.Unknown, LinuxSession.Detect("tty", null, null));
        Assert.Contains("sudo apt install ffmpeg", UnixDependencyHints.FfmpegMissing(isMacOS: false));
        Assert.Contains("sudo dnf install ffmpeg", UnixDependencyHints.FfmpegMissing(isMacOS: false));
        Assert.Contains("brew install ffmpeg", UnixDependencyHints.FfmpegMissing(isMacOS: true));
    }

    // ---------------- 真实 ffmpeg（本机没有时跳过） ----------------

    /// <summary>测试用的“硬件编码器”：本机通常没有显卡编码器，用 libx265 代替，验证编码管线本身（产品代码不使用软件编码）。</summary>
    private static FfmpegEncoderProfile TestHevcEncoder { get; } = new(
        "libx265", [], "yuv420p", null,
        ["-preset", "ultrafast", "-tune", "zerolatency", "-x265-params", "log-level=error:repeat-headers=1:scenecut=0:bframes=0"]);

    /// <summary>测试用的软件解码命令（与 <see cref="FfmpegArgs.BuildDecode"/> 相同，只是不强制硬件帧），验证解码进程管线本身。</summary>
    private static List<string> SoftwareDecodeArgsForTest(int width, int height, Version? version)
    {
        var args = new List<string>(FfmpegArgs.CommonPrefix) { "-flags", "low_delay", "-probesize", "32", "-analyzeduration", "0", "-f", "hevc", "-i", "pipe:0", "-an", "-sn", "-dn", "-vf", $"scale={width}:{height}:flags=bilinear,format=bgra" };
        args.AddRange(FfmpegArgs.PassthroughFrameArgs(version));
        args.AddRange(["-c:v", "rawvideo", "-threads", "1", "-flush_packets", "1", "-f", "rawvideo", "pipe:1"]);
        return args;
    }

    private FfmpegInfo? FindFfmpegWithLibx265()
    {
        var path = FfmpegLocator.Find();
        if (path is null)
        {
            output.WriteLine($"跳过：未找到 ffmpeg（可设置环境变量 {FfmpegLocator.OverrideVariable}）");
            return null;
        }
        var ffmpeg = new FfmpegToolchain(() => path).Get();
        if (ffmpeg is null || !ffmpeg.HasEncoder("libx265") || !ffmpeg.HasInputDevice("lavfi"))
        {
            output.WriteLine("跳过：ffmpeg 没有 libx265 或 lavfi");
            return null;
        }
        output.WriteLine($"ffmpeg {ffmpeg.Version} @ {ffmpeg.Path}");
        return ffmpeg;
    }

    [Fact]
    public async Task RealFfmpeg_EncodesLavfiSource_RestartsOnBitrateChange_DecodesBack_AndCapturesSnapshotAndAudio()
    {
        var ffmpeg = FindFfmpegWithLibx265();
        if (ffmpeg is null) return;
        var toolchain = new FfmpegToolchain(() => ffmpeg.Path, _ => ffmpeg);

        // 1. 采集 + H.265 编码（libx265 代替显卡编码器）
        var host = new RecordingStreamHost { HasViewers = true };
        var options = new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 1, "lavfi", "wgc"), "original", 30);
        using var cts = new CancellationTokenSource();
        using var streamer = new FfmpegVideoStreamer(toolchain, new LavfiBackend(), options);
        var run = streamer.RunAsync(host, cts.Token);
        // EncoderStarts 在启动循环看到第一帧后才加 1（每 20ms 检查一次）：负载高时帧可能先到，所以两者都要等
        Assert.True(await TestWait.UntilAsync(() => (host.FrameCount >= 45 && streamer.EncoderStarts >= 1) || run.IsCompleted, TimeSpan.FromSeconds(30)),
            $"30 秒内没有得到 45 帧（已得到 {host.FrameCount} 帧，编码器启动 {streamer.EncoderStarts} 次）");
        if (run.IsCompleted)
        {
            Assert.Fail($"编码管线提前结束：{(await run).Message}");
        }
        Assert.Equal(new VideoEncoderInfo(640, 360, "libx265"), streamer.CurrentEncoder);
        Assert.Contains((640, 360, 30), host.Configs);
        Assert.Equal((640, 360, 640, 360), host.Geometry); // “原始分辨率”：编码尺寸等于裁剪后的源尺寸
        Assert.Equal(1, streamer.EncoderStarts);

        var frames = host.FramesSnapshot();
        Assert.True(VideoCodecs.ContainsParameterSets(frames[0].Data), "首帧应带 VPS / SPS");
        Assert.True(frames.Zip(frames.Skip(1)).All(p => p.Second.Pts >= p.First.Pts), "时间戳应单调递增");
        // 每秒一个关键帧（IRAP），且每个关键帧都带参数集
        var keyFrames = frames.Where(f => IsIrap(f.Data)).ToList();
        Assert.True(keyFrames.Count >= 2, $"关键帧 {keyFrames.Count} 个");
        Assert.All(keyFrames, f => Assert.True(VideoCodecs.ContainsParameterSets(f.Data)));

        // 2. 观看端改码率：重启编码子进程（不算故障、不停止共享），新进程从带参数集的关键帧开始
        int before = host.FrameCount;
        host.ChangeBitrate(12);
        Assert.True(await TestWait.UntilAsync(() => streamer.EncoderStarts >= 2 && host.FrameCount > before + 5, TimeSpan.FromSeconds(30)),
            $"改码率后没有重启编码器：启动 {streamer.EncoderStarts} 次");
        Assert.Equal(1, streamer.BitrateRestarts);
        Assert.False(run.IsCompleted);
        var afterRestart = host.FramesSnapshot().Skip(before).First(f => f.Config >= 2);
        Assert.True(IsIrap(afterRestart.Data) && VideoCodecs.ContainsParameterSets(afterRestart.Data), "重启后的第一帧应是带参数集的关键帧");

        // 没有观众时停止编码
        host.HasViewers = false;
        await Task.Delay(400);
        Assert.Null(streamer.CurrentEncoder);
        cts.Cancel();
        Assert.Equal(VideoStreamEndReason.Stopped, (await run.WaitAsync(TimeSpan.FromSeconds(10))).Reason);

        // 3. 解码进程管线：从第一帧开始送入，输出固定尺寸 BGRA（测试用软件解码命令，产品只用强制硬件帧的命令）
        var sink = new RecordingSink();
        using (var decoder = new FfmpegVideoDecoder(ffmpeg.Path, SoftwareDecodeArgsForTest(320, 180, ffmpeg.Version), 320, 180, sink))
        {
            // 每帧后补的访问单元分隔符让 ffmpeg 立即输出：送入 10 帧就应解出 10 帧（不必等第 11 帧）
            foreach (var frame in frames.Take(10))
            {
                decoder.Decode(frame.Data, frame.Pts * 10);
            }
            Assert.True(await TestWait.UntilAsync(() => sink.Count >= 10, TimeSpan.FromSeconds(15)), $"只解出 {sink.Count} 帧：{decoder.StandardErrorTail}");
            int presented = 0;
            foreach (var frame in frames.Skip(10).Take(20))
            {
                presented += decoder.Decode(frame.Data, frame.Pts * 10);
                await Task.Delay(5);
            }
            Assert.True(await TestWait.UntilAsync(() => sink.Count >= 30, TimeSpan.FromSeconds(15)), $"只解出 {sink.Count} 帧：{decoder.StandardErrorTail}");
            Assert.True(presented + decoder.Decode([], 0) > 0, "Decode 应返回期间呈现的帧数");
            Assert.False(decoder.IsFaulted, decoder.StandardErrorTail);
            Assert.Equal((320, 180), (sink.Width, sink.Height));
        }

        // 4. 缩略图
        var thumb = await FfmpegSnapshot.CaptureThumbnailAsync(ffmpeg.Path, ["-f", "lavfi", "-i", "testsrc2=size=320x240:rate=1"], 288, 162, TimeSpan.FromSeconds(20));
        Assert.NotNull(thumb);
        var (tw, th, rgba) = TestPngDecoder.Decode(Convert.FromBase64String(thumb!));
        Assert.Equal((288, 162), (tw, th));
        Assert.Equal(0, rgba[0] + rgba[1] + rgba[2]); // 4:3 画面放进 16:9：左侧是黑边

        // 5. 声音采集 → Opus
        var packets = new List<byte[]>();
        using (var capturer = new FfmpegAudioCapturer(ffmpeg.Path, ["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000"], p => { lock (packets) packets.Add(p); }))
        {
            capturer.Start();
            Assert.True(await TestWait.UntilAsync(() => { lock (packets) return packets.Count >= 10; }, TimeSpan.FromSeconds(20)));
        }
    }

    [Fact]
    public async Task RealFfmpeg_KeyFrameRequest_WithoutNewFrames_RestartsEncoderForIdr()
    {
        var ffmpeg = FindFfmpegWithLibx265();
        if (ffmpeg is null) return;
        var toolchain = new FfmpegToolchain(() => ffmpeg.Path, _ => ffmpeg);

        // 采集设备 5 秒才出一帧（模拟 avfoundation 静止画面不出帧）：请求关键帧后 1 秒内没有新帧，应重启编码进程
        var backend = new LavfiBackend("testsrc2=size=320x240:rate=0.2");
        var host = new RecordingStreamHost { HasViewers = true };
        using var cts = new CancellationTokenSource();
        using var streamer = new FfmpegVideoStreamer(toolchain, backend, new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 1, "lavfi", "wgc"), "original", 30));
        var run = streamer.RunAsync(host, cts.Token);
        try
        {
            Assert.True(await TestWait.UntilAsync(() => streamer.EncoderStarts >= 1 || run.IsCompleted, TimeSpan.FromSeconds(30)), "编码器没有启动");
            Assert.False(run.IsCompleted, run.IsCompleted ? (await run).Message : null);
            int frames = host.FrameCount;
            streamer.RequestKeyFrame();
            Assert.True(await TestWait.UntilAsync(() => streamer.KeyFrameRestarts >= 1 && streamer.EncoderStarts >= 2, TimeSpan.FromSeconds(15)),
                $"请求关键帧后没有重启：重启 {streamer.KeyFrameRestarts} 次，启动 {streamer.EncoderStarts} 次");
            Assert.Equal(0, streamer.BitrateRestarts);
            // 新进程的第一帧是关键帧
            Assert.True(await TestWait.UntilAsync(() => host.FrameCount > frames, TimeSpan.FromSeconds(10)));
            Assert.True(IsIrap(host.FramesSnapshot()[frames].Data));
            Assert.False(run.IsCompleted);
        }
        finally
        {
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void KeyFramePolicy_RestartsOnlyWhenNoFrameFollowsTheRequest()
    {
        long f = System.Diagnostics.Stopwatch.Frequency;
        var timeout = TimeSpan.FromSeconds(1);
        // 请求之后有新帧：周期关键帧会很快到达
        Assert.Equal(KeyFrameDecision.Satisfied, KeyFramePolicy.Evaluate(10 * f, 10 * f + 1, 10 * f + 2, timeout));
        // 请求之后还没有新帧：未超时继续等，超时重启
        Assert.Equal(KeyFrameDecision.Wait, KeyFramePolicy.Evaluate(10 * f, 9 * f, 10 * f + f / 2, timeout));
        Assert.Equal(KeyFrameDecision.Restart, KeyFramePolicy.Evaluate(10 * f, 9 * f, 11 * f + 1, timeout));
        Assert.Equal(KeyFrameDecision.Restart, KeyFramePolicy.Evaluate(10 * f, 0, 12 * f, timeout));
    }

    [Fact]
    public async Task RealFfmpeg_HevcDecoder_OutputsEachFrameWithoutWaitingForNext_AndForcedHardwareNeverFallsBackToSoftware()
    {
        var ffmpeg = FindFfmpegWithLibx265();
        if (ffmpeg is null) return;

        // 生成一段 H.265 裸码流（模拟共享端的硬件 H.265），按访问单元切开后逐帧送入解码器
        var encoded = await FfmpegProcess.RunAsync(ffmpeg.Path,
        [
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30", "-frames:v", "12",
            "-c:v", "libx265", "-preset", "ultrafast", "-tune", "zerolatency",
            "-x265-params", "log-level=error:repeat-headers=1:bframes=0", "-f", "hevc", "pipe:1"
        ], TimeSpan.FromSeconds(30));
        Assert.Equal(0, encoded.ExitCode);
        var splitter = new AnnexBAccessUnitSplitter();
        var units = new List<EncodedAccessUnit>();
        splitter.Push(encoded.StandardOutput, units);
        splitter.Flush(units);
        Assert.Equal(12, units.Count);
        Assert.True(units[0].IsKeyFrame && units[0].HasParameterSets);

        var sink = new RecordingSink();
        using (var decoder = new FfmpegVideoDecoder(ffmpeg.Path, SoftwareDecodeArgsForTest(320, 180, ffmpeg.Version), 320, 180, sink))
        {
            for (int i = 0; i < units.Count; i++)
            {
                decoder.Decode(units[i].Data, i * 333_333L);
                // 实时码流：每送入一帧都应很快输出这一帧，而不是等下一帧到达
                int expected = i + 1;
                Assert.True(await TestWait.UntilAsync(() => sink.Count >= expected, TimeSpan.FromSeconds(10)),
                    $"送入第 {expected} 帧后只输出了 {sink.Count} 帧：{decoder.StandardErrorTail}");
            }
            Assert.False(decoder.IsFaulted, decoder.StandardErrorTail);
        }

        // 强制硬件帧：不给 -hwaccel 时解码器只能软解，软件帧过不了 hwdownload → 进程出错退出、一帧也不输出（不会静默软解）
        var softwareSink = new RecordingSink();
        var notHardware = new FfmpegHardwareDecoder("software", [], "vaapi");
        using (var forced = FfmpegVideoDecoder.CreateHardware(ffmpeg.Path, notHardware, 320, 180, ffmpeg.Version, softwareSink))
        {
            foreach (var unit in units)
            {
                forced.Decode(unit.Data, 0);
                await Task.Delay(10);
            }
            Assert.True(await TestWait.UntilAsync(() => forced.IsFaulted, TimeSpan.FromSeconds(15)), "软件解码的帧不应通过 hwdownload");
            Assert.Equal(0, softwareSink.Count);
            Assert.Equal(0, forced.FramesPresented);
        }
    }

    // ---------------- 辅助 ----------------

    private static string ValueAfter(List<string> args, string key)
    {
        int index = args.IndexOf(key);
        Assert.True(index >= 0 && index + 1 < args.Count, $"缺少参数 {key}");
        return args[index + 1];
    }

    /// <summary>访问单元含 IRAP 图像（H.265 关键帧）。</summary>
    private static bool IsIrap(byte[] annexB) =>
        AnnexB.SplitNalUnits(annexB).Any(n => AnnexB.IsKeyFrameNal(AnnexB.NalType(annexB[n.HeaderOffset])));

    private static byte[] Solid(int w, int h, byte b, byte g, byte r)
    {
        var data = new byte[w * h * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = b;
            data[i + 1] = g;
            data[i + 2] = r;
            data[i + 3] = 255;
        }
        return data;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_ss_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class RecordingChannel : IViewportChannel
    {
        public ManualResetEventSlim Attached { get; } = new();
        public List<string> Paths { get; } = [];
        public List<(int Slot, long Seq, int Width, int Height)> Frames { get; } = [];

        public Task AttachSurfaceAsync(string path)
        {
            // 与宿主一样校验：必须是能打开的帧文件
            using (ViewportSharedBuffer.OpenReader(path))
            {
            }
            lock (Paths) Paths.Add(path);
            Attached.Set();
            return Task.CompletedTask;
        }

        public void NotifyFrame(int slot, long seq, int width, int height)
        {
            lock (Frames) Frames.Add((slot, seq, width, height));
        }

        public void SendCursor(UiViewportCursorParams cursor)
        {
        }
    }

    private sealed class RecordingSink : IBgraFrameSink
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public int Width;
        public int Height;

        public void PresentBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
        {
            Assert.True(bgra.Length >= stride * height);
            Width = width;
            Height = height;
            Interlocked.Increment(ref _count);
        }
    }

    private sealed class RecordingStreamHost : IVideoStreamHost
    {
        private readonly List<(byte[] Data, long Pts, int Config)> _frames = [];
        private volatile bool _hasViewers;
        private int _bitrate = VideoBitrates.Default;
        private int _bitrateChanged;
        private int _configCount;

        public bool HasViewers { get => _hasViewers; set => _hasViewers = value; }
        public int BitrateMbps => Volatile.Read(ref _bitrate);
        public List<(int, int, int)> Configs { get; } = [];
        public (int, int, int, int) Geometry { get; private set; }

        public int FrameCount
        {
            get
            {
                lock (_frames) return _frames.Count;
            }
        }

        /// <summary>收到的帧与当时已广播的 video_config 次数（编码器每次启动都会广播一次）。</summary>
        public List<(byte[] Data, long Pts, int Config)> FramesSnapshot()
        {
            lock (_frames) return [.. _frames];
        }

        public void ChangeBitrate(int mbps)
        {
            Volatile.Write(ref _bitrate, mbps);
            Interlocked.Exchange(ref _bitrateChanged, 1);
        }

        public bool ConsumeBitrateChanged() => Interlocked.Exchange(ref _bitrateChanged, 0) == 1;

        public void OnEncodedFrame(byte[] annexB, long ptsUs)
        {
            lock (_frames) _frames.Add((annexB, ptsUs, Volatile.Read(ref _configCount)));
        }

        public void BroadcastVideoConfig(int width, int height, int fps)
        {
            lock (Configs) Configs.Add((width, height, fps));
            Interlocked.Increment(ref _configCount);
        }

        public void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight) =>
            Geometry = (sourceWidth, sourceHeight, outputWidth, outputHeight);

        public void NotifyStateChanged()
        {
        }
    }

    private sealed class NullStreamHost : IVideoStreamHost
    {
        public bool HasViewers => true;
        public int BitrateMbps => VideoBitrates.Default;
        public bool ConsumeBitrateChanged() => false;
        public void OnEncodedFrame(byte[] annexB, long ptsUs) { }
        public void BroadcastVideoConfig(int width, int height, int fps) { }
        public void UpdateGeometry(int sourceWidth, int sourceHeight, int outputWidth, int outputHeight) { }
        public void NotifyStateChanged() { }
    }

    /// <summary>用 lavfi 测试图案代替屏幕采集，用 libx265 代替显卡 H.265 编码器。</summary>
    /// <param name="source">lavfi 源；为 null 时为 800x450、按目标帧率的 testsrc2（经 crop 裁成 640x360）。</param>
    private sealed class LavfiBackend(string? source = null) : IFfmpegCaptureBackend
    {
        public FfmpegCaptureInputResult CreateCaptureInput(VideoCaptureTarget target, int fps, FfmpegInfo ffmpeg) =>
            source is null
                // 模拟“只能整屏采集、靠前置 crop 裁出区域”的设备：800x450 裁成 640x360
                ? FfmpegCaptureInputResult.Success(new FfmpegCaptureInput(["-re", "-f", "lavfi", "-i", $"testsrc2=size=800x450:rate={fps}"], 640, 360, "crop=640:360:0:0"))
                // 很少出帧的设备：不算卡死
                : FfmpegCaptureInputResult.Success(new FfmpegCaptureInput(["-re", "-f", "lavfi", "-i", source], 320, 240, StallTimeout: TimeSpan.FromMinutes(5)));

        public ScreenRect? GetTargetBounds(VideoCaptureTarget target) => source is null ? new ScreenRect(0, 0, 640, 360) : new ScreenRect(0, 0, 320, 240);

        public bool IsTargetClosed(VideoCaptureTarget target) => false;

        public IReadOnlyList<FfmpegEncoderProfile> GetHardwareEncoders(FfmpegInfo ffmpeg) => [TestHevcEncoder];
    }
}

/// <summary>测试用 PNG 解码器（独立实现：逐位 CRC、zlib 解压、五种滤波反变换），用来校验 <see cref="PngEncoder"/> 的输出。</summary>
internal static class TestPngDecoder
{
    public static (int Width, int Height, byte[] Rgba) Decode(byte[] png)
    {
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.Equal(signature, png.AsSpan(0, 8).ToArray());
        int pos = 8, width = 0, height = 0, colorType = 0;
        var idat = new MemoryStream();
        bool ended = false;
        while (pos < png.Length && !ended)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length);
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + length));
            Assert.Equal(BitwiseCrc(png.AsSpan(pos + 4, length + 4)), crc);
            switch (type)
            {
                case "IHDR":
                    width = BinaryPrimitives.ReadInt32BigEndian(data);
                    height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                    Assert.Equal(8, data[8]);
                    colorType = data[9];
                    Assert.Contains(colorType, new[] { 2, 6 });
                    Assert.Equal(0, data[12]);
                    break;
                case "IDAT":
                    idat.Write(data);
                    break;
                case "IEND":
                    ended = true;
                    break;
            }
            pos += 12 + length;
        }
        Assert.True(ended);

        int bpp = colorType == 6 ? 4 : 3;
        int rowBytes = width * bpp;
        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        var raw = new MemoryStream();
        zlib.CopyTo(raw);
        var bytes = raw.ToArray();
        Assert.Equal((rowBytes + 1) * height, bytes.Length);

        var rgba = new byte[width * height * 4];
        var prev = new byte[rowBytes];
        var cur = new byte[rowBytes];
        for (int y = 0; y < height; y++)
        {
            byte filter = bytes[y * (rowBytes + 1)];
            Array.Copy(bytes, y * (rowBytes + 1) + 1, cur, 0, rowBytes);
            for (int i = 0; i < rowBytes; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0;
                int b = prev[i];
                int c = i >= bpp ? prev[i - bpp] : 0;
                int predictor = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => throw new InvalidDataException($"未知滤波 {filter}")
                };
                cur[i] = (byte)(cur[i] + predictor);
            }
            for (int x = 0; x < width; x++)
            {
                int d = (y * width + x) * 4;
                rgba[d] = cur[x * bpp];
                rgba[d + 1] = cur[x * bpp + 1];
                rgba[d + 2] = cur[x * bpp + 2];
                rgba[d + 3] = bpp == 4 ? cur[x * bpp + 3] : (byte)255;
            }
            (prev, cur) = (cur, prev);
        }
        return (width, height, rgba);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static uint BitwiseCrc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }
        return ~crc;
    }
}
