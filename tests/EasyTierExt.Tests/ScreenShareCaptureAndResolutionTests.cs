using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;
#if WINDOWS
using ScreenShare.Platform.Windows;
#endif

namespace EasyTierExt.Tests;

public class ScreenShareCaptureAndResolutionTests
{
    [Fact]
    public void ResolutionOptions_FollowMonitorAspect_AndOnlyDownscale()
    {
        // 16:10 屏幕（2560×1600）：只列 16:10，且比屏幕小
        var r1610 = ResolutionPresets.For(2560, 1600);
        Assert.Equal("原始分辨率（2560×1600）", r1610[0].Label);
        Assert.Equal(["original", "2240x1400", "1920x1200", "1680x1050", "1440x900", "1280x800"], r1610.Select(r => r.Key));
        Assert.Equal("1920×1200", r1610.Single(r => r.Key == "1920x1200").Label);

        // 16:9 屏幕（3840×2160）：只列 16:9
        var r169 = ResolutionPresets.For(3840, 2160);
        Assert.Equal(["original", "2560x1440", "1920x1080", "1600x900", "1366x768", "1280x720"], r169.Select(r => r.Key));
        Assert.Equal("2560×1440（2K）", r169[1].Label);
        Assert.Equal(ResolutionPresets.Aspect169, ResolutionPresets.AspectOf(1366, 768));

        // 其他比例（3:2）：两种比例都列出并标明
        var r32 = ResolutionPresets.For(3000, 2000);
        Assert.Contains(r32, r => r.Label == "16:9 · 1920×1080（1080p）");
        Assert.Contains(r32, r => r.Label == "16:10 · 1920×1200");

        // 换到另一种比例的屏幕：保存的分辨率不适用时回到原始分辨率
        Assert.Equal("original", ResolutionPresets.FitTo("1920x1200", 3840, 2160));
        Assert.Equal("1920x1080", ResolutionPresets.FitTo("1920x1080", 3840, 2160));
        Assert.Equal("original", ResolutionPresets.FitTo("2560x1440", 1920, 1080));
    }

    [Fact]
    public void ResolutionPresets_Include16By9And16By10_And_NormalizeLegacyValues()
    {
        Assert.Contains(ResolutionPresets.All, r => r.Key == "original");
        Assert.Contains(ResolutionPresets.All, r => r.Key == "3840x2160" && r.Label.StartsWith("16:9 · "));
        Assert.Contains(ResolutionPresets.All, r => r.Key == "2560x1440" && r.Label.StartsWith("16:9 · "));
        Assert.Contains(ResolutionPresets.All, r => r.Key == "1920x1080" && r.Label.StartsWith("16:9 · "));
        Assert.Contains(ResolutionPresets.All, r => r.Key == "2880x1800" && r.Label.StartsWith("16:10 · "));
        Assert.Contains(ResolutionPresets.All, r => r.Key == "2560x1600" && r.Label.StartsWith("16:10 · "));
        Assert.Contains(ResolutionPresets.All, r => r.Key == "1920x1200" && r.Label.StartsWith("16:10 · "));
        // 不写 WUXGA / WQXGA / FHD 之类的英文缩写
        Assert.DoesNotContain(ResolutionPresets.All, r => System.Text.RegularExpressions.Regex.IsMatch(r.Label, "XGA|FHD|HD\\+|\\(HD"));

        Assert.Equal("1920x1080", ResolutionPresets.Normalize("1080p"));
        Assert.Equal("1280x720", ResolutionPresets.Normalize("720p"));
        Assert.Equal("2560x1600", ResolutionPresets.Normalize("2560x1600"));
        Assert.Equal("original", ResolutionPresets.Normalize("unknown"));

        Assert.Equal((2560, 1600), ResolutionPresets.ResolveTargetSize(1920, 1080, "2560x1600", isWindowCapture: false));
        Assert.Equal((1920, 1080), ResolutionPresets.ResolveTargetSize(1920, 1080, "original", isWindowCapture: false));
        // Window capture always tracks the window's own aspect/dimensions (even-aligned)
        Assert.Equal((1000, 700), ResolutionPresets.ResolveTargetSize(1001, 701, "1920x1080", isWindowCapture: true));
    }

    [Fact]
    public void ColorConvert_ComputeLetterboxFit_PreservesAspectRatioWithoutStretching()
    {
        // 16:9 source (1920x1080) into 16:10 preset (1920x1200) -> vertical letterbox bars
        var (padX1, padY1, fitW1, fitH1) = ColorConvert.ComputeLetterboxFit(1920, 1080, 1920, 1200);
        Assert.Equal(0, padX1);
        Assert.True(padY1 > 0);
        Assert.Equal(1920, fitW1);
        Assert.Equal(1080, fitH1);

        // 16:10 source (2560x1600) into 16:9 preset (1920x1080) -> horizontal pillarbox bars
        var (padX2, padY2, fitW2, fitH2) = ColorConvert.ComputeLetterboxFit(2560, 1600, 1920, 1080);
        Assert.True(padX2 > 0);
        Assert.Equal(0, padY2);
        Assert.Equal(1728, fitW2);
        Assert.Equal(1080, fitH2);

        // Verify BgraToNv12 runs cleanly with letterbox padding
        byte[] src = new byte[1920 * 1080 * 4];
        byte[] dst = new byte[1920 * 1200 * 3 / 2];
        ColorConvert.FillNv12Black(dst, 1920, 1200);
        ColorConvert.BgraToNv12(src, 1920 * 4, 1920, 1080, dst, 1920, 1200);
        // Top letterbox row should remain studio-black Y = 16
        Assert.Equal(16, dst[0]);
    }

    [Fact]
    public void ColorConvert_Nv12ToBgra_RoundTripsBgraToNv12()
    {
        // 纯色 BGRA → NV12 → BGRA，误差应在有限范围量化之内
        const int w = 64, h = 32;
        byte[] bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 40;      // B
            bgra[i + 1] = 160; // G
            bgra[i + 2] = 220; // R
            bgra[i + 3] = 255;
        }
        byte[] nv12 = new byte[w * h * 3 / 2];
        ColorConvert.BgraToNv12(bgra, w * 4, w, h, nv12, w, h);

        byte[] back = new byte[w * h * 4];
        ColorConvert.Nv12ToBgra(nv12, w, h, w, h, back, w * 4);
        int center = (h / 2 * w + w / 2) * 4;
        Assert.InRange(back[center], 40 - 6, 40 + 6);
        Assert.InRange(back[center + 1], 160 - 6, 160 + 6);
        Assert.InRange(back[center + 2], 220 - 6, 220 + 6);
        Assert.Equal(255, back[center + 3]);
    }

    [Fact]
    public async Task CurrentPlatform_SourceProvider_And_ShareSettings_Defaults_AreSafe()
    {
        var platform = ScreenSharePlatform.Current;
        Assert.False(string.IsNullOrWhiteSpace(platform.DisplayName));
        Assert.NotNull(platform.GetCapabilities());

        var sources = platform.Sources;
        Assert.NotNull(sources.GetWindows());
        Assert.NotNull(sources.GetMonitors());
        Assert.False(sources.IsValidWindow(0));
        Assert.Null(await sources.CaptureWindowThumbnailAsync(0, 288, 162));

        var defaults = new ShareSettings();
        Assert.Equal("window", defaults.CaptureSource);
        Assert.Equal(30, defaults.Fps);
        Assert.True(defaults.ShareAudio);
        Assert.False(defaults.AllowRemoteControl);

        Assert.Equal(15, ShareSettings.NormalizeFps(15));
        Assert.Equal(30, ShareSettings.NormalizeFps(30));
        Assert.Equal(60, ShareSettings.NormalizeFps(60));
        Assert.Equal(30, ShareSettings.NormalizeFps(144));

        // 码率与帧率不再持久化：旧配置里的 bitrate_mbps / fps 读取时忽略，也不再写出（每次启动默认 30fps）
        var legacy = System.Text.Json.JsonSerializer.Deserialize<ShareSettings>("""{"capture_source":"fullscreen","fps":60,"bitrate_mbps":6}""");
        Assert.NotNull(legacy);
        Assert.Equal(("fullscreen", 30), (legacy!.CaptureSource, legacy.Fps));
        var serialized = System.Text.Json.JsonSerializer.Serialize(legacy);
        Assert.DoesNotContain("\"bitrate_mbps\"", serialized);
        Assert.DoesNotContain("\"fps\"", serialized);
        Assert.Null(typeof(ShareSettings).GetProperty("BitrateMbps"));

        var target = new ShareSettings { CaptureSource = "fullscreen", TargetMonitorId = 7, TargetMonitorDevice = "HDMI-1" }.ToCaptureTarget();
        Assert.False(target.IsWindow);
        Assert.Equal(7, target.MonitorId);
        Assert.Equal("HDMI-1", target.MonitorDevice);
    }

    [Fact]
    public void MonitorListing_PutsPrimaryFirst_ThenLeftToRight_WithWindowsStyleLabels()
    {
        var sorted = MonitorListing.SortAndLabel(
        [
            new CapturableMonitorInfo(3, "DP-2", 3840, 0, 1920, 1080, false, ""),
            new CapturableMonitorInfo(1, "HDMI-1", 1920, 0, 1920, 1080, true, ""),
            new CapturableMonitorInfo(2, "DP-1", 0, 0, 2560, 1440, false, "")
        ]);

        Assert.Equal([1L, 2L, 3L], sorted.Select(m => m.Id).ToArray());
        Assert.Equal("屏幕 1 · 主屏 (1920×1080)", sorted[0].DisplayLabel);
        Assert.Equal("屏幕 2 (2560×1440)", sorted[1].DisplayLabel);
        Assert.Equal("[firefox] " + new string('a', 44) + "...", MonitorListing.WindowLabel("firefox", new string('a', 50)));
    }

#if WINDOWS
    [Fact]
    public async Task WindowEnumerator_And_ThumbnailCapturer_Defaults_AreSafe()
    {
        var windows = WindowEnumerator.GetCapturableWindows();
        Assert.NotNull(windows);
        Assert.False(WindowEnumerator.IsValidWindow(IntPtr.Zero));

        var monitors = WindowEnumerator.GetCapturableMonitors();
        Assert.NotNull(monitors);
        Assert.False(WindowEnumerator.IsValidMonitor(IntPtr.Zero));

        Assert.Null(await ThumbnailCapturer.CaptureWindowJpegBase64Async(IntPtr.Zero));

        Assert.IsType<WindowsScreenSharePlatform>(ScreenSharePlatform.Current);
        Assert.NotNull(ScreenSharePlatform.Current.GetCapabilities());
    }
#endif
}
