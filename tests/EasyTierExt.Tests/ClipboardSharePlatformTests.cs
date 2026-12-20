using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using ClipboardShare.Clipboard;
using ClipboardShare.Engine;
using ClipboardShare.Platform.Linux;
using ClipboardShare.Platform.MacOS;
using EasyTierExt.PluginKit.Imaging;
#if WINDOWS
using ClipboardShare.Platform.Windows;
#endif
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

// =====================================================================================
// 剪贴板共享的跨平台部分：Linux 命令行参数与类型选择、会话与工具判断、变化去重、托管 PNG 编解码、
// 以假命令行驱动的 Linux 实现、命令运行器、平台选择与启动参数。全部可在 Windows 上运行。
// =====================================================================================

public class ClipboardShareLinuxCommandTests
{
    [Fact]
    public void Commands_UseExpectedArguments()
    {
        Assert.Equal(["--list-types"], LinuxClipboardCommands.WlListTypes().Arguments);
        Assert.Equal("wl-paste", LinuxClipboardCommands.WlListTypes().FileName);
        Assert.Equal(["--no-newline", "--type", "text/plain;charset=utf-8"], LinuxClipboardCommands.WlRead("text/plain;charset=utf-8").Arguments);
        Assert.Equal(["--no-newline", "--type", "image/png"], LinuxClipboardCommands.WlRead("image/png", "/usr/bin/wl-paste").Arguments);
        Assert.Equal("/usr/bin/wl-paste", LinuxClipboardCommands.WlRead("image/png", "/usr/bin/wl-paste").FileName);
        Assert.Equal(["--watch", "sh", "-c", LinuxClipboardCommands.WatchScript], LinuxClipboardCommands.WlWatch().Arguments);
        Assert.Equal(["--type", "image/png"], LinuxClipboardCommands.WlWrite("image/png").Arguments);
        Assert.Equal("wl-copy", LinuxClipboardCommands.WlWrite("image/png").FileName);

        Assert.Equal(["-selection", "clipboard", "-o", "-t", "TARGETS"], LinuxClipboardCommands.XclipTargets().Arguments);
        Assert.Equal(["-selection", "clipboard", "-o", "-t", "UTF8_STRING"], LinuxClipboardCommands.XclipRead("UTF8_STRING").Arguments);
        Assert.Equal(["-selection", "clipboard", "-o", "-t", "image/png"], LinuxClipboardCommands.XclipRead("image/png").Arguments);
        Assert.Equal(["-selection", "clipboard", "-i", "-t", "image/png"], LinuxClipboardCommands.XclipWrite("image/png").Arguments);
        Assert.Equal("xclip", LinuxClipboardCommands.XclipWrite("image/png").FileName);

        Assert.Equal(["--clipboard", "--output"], LinuxClipboardCommands.XselRead().Arguments);
        Assert.Equal(["--clipboard", "--input"], LinuxClipboardCommands.XselWrite().Arguments);
        Assert.Equal("xsel", LinuxClipboardCommands.XselWrite().FileName);
    }

    [Fact]
    public void WatchScript_DrainsContent_ThenNotifies_AndStopsWhenPluginIsGone()
    {
        // 读完内容（来源程序不会写入断开的管道）→ 输出一行 → 插件已退出时结束 wl-paste
        var script = LinuxClipboardCommands.WatchScript;
        Assert.Contains("trap '' PIPE", script);
        Assert.True(script.IndexOf("cat > /dev/null", StringComparison.Ordinal) < script.IndexOf("echo", StringComparison.Ordinal));
        Assert.EndsWith("kill $PPID", script);
    }

    [Fact]
    public void Command_ToString_QuotesShellSensitiveArguments()
    {
        var text = LinuxClipboardCommands.WlRead("text/plain;charset=utf-8").ToString();
        Assert.Equal("wl-paste --no-newline --type 'text/plain;charset=utf-8'", text);
        Assert.Equal("xclip -selection clipboard -o -t TARGETS", LinuxClipboardCommands.XclipTargets().ToString());
    }

    [Fact]
    public void ParseTypeList_TrimsLines_SkipsBlanksAndDuplicates()
    {
        Assert.Empty(LinuxClipboardFormats.ParseTypeList(null));
        Assert.Empty(LinuxClipboardFormats.ParseTypeList(""));
        Assert.Empty(LinuxClipboardFormats.ParseTypeList("\n\r\n  \n"));
        Assert.Equal(["TARGETS", "TIMESTAMP", "UTF8_STRING", "text/plain;charset=utf-8"],
            LinuxClipboardFormats.ParseTypeList("TARGETS\r\nTIMESTAMP\n\nUTF8_STRING\n  text/plain;charset=utf-8  \nUTF8_STRING\n"));
    }

    [Fact]
    public void Choose_PrefersUtf8Text_ThenPng()
    {
        var text = LinuxClipboardFormats.Choose(["TIMESTAMP", "STRING", "text/plain", "UTF8_STRING", "text/plain;charset=utf-8", "image/png"]);
        Assert.Equal(ClipboardFormatKind.Text, text.Kind);
        Assert.Equal("text/plain;charset=utf-8", text.Type);
        Assert.False(text.Latin1);

        // MIME 参数不区分大小写，返回原始写法用于读取
        var upper = LinuxClipboardFormats.Choose(["text/plain;charset=UTF-8"]);
        Assert.Equal("text/plain;charset=UTF-8", upper.Type);

        Assert.Equal("UTF8_STRING", LinuxClipboardFormats.Choose(["TARGETS", "UTF8_STRING", "STRING"]).Type);
        Assert.Equal("text/plain", LinuxClipboardFormats.Choose(["text/plain", "image/png"]).Type);

        var latin1 = LinuxClipboardFormats.Choose(["TARGETS", "STRING"]);
        Assert.Equal(ClipboardFormatKind.Text, latin1.Kind);
        Assert.True(latin1.Latin1);

        var png = LinuxClipboardFormats.Choose(["TARGETS", "TIMESTAMP", "image/png", "image/jpeg", "image/bmp"]);
        Assert.Equal(ClipboardFormatKind.Image, png.Kind);
        Assert.Equal("image/png", png.Type);
    }

    [Fact]
    public void Choose_PasswordHintIsIgnored_AndFilesFollowWindowsRules()
    {
        // 密码管理器附带的标记不影响同步：照常按文字同步
        Assert.Equal(ClipboardFormatKind.Text,
            LinuxClipboardFormats.Choose(["UTF8_STRING", "text/plain;charset=utf-8", "x-kde-passwordManagerHint"]).Kind);

        // 文件管理器复制文件：同时提供的路径文字不同步
        Assert.Equal(ClipboardFormatKind.Files,
            LinuxClipboardFormats.Choose(["x-special/gnome-copied-files", "text/uri-list", "UTF8_STRING"]).Kind);
        Assert.Equal(ClipboardFormatKind.Files,
            LinuxClipboardFormats.Choose(["text/uri-list", "application/x-kde4-urilist", "text/plain"]).Kind);

        // 只有 URI 列表时按文件处理；浏览器复制链接同时带文字时按文字处理
        Assert.Equal(ClipboardFormatKind.Files, LinuxClipboardFormats.Choose(["text/uri-list"]).Kind);
        Assert.Equal(ClipboardFormatKind.Text, LinuxClipboardFormats.Choose(["text/uri-list", "text/plain;charset=utf-8"]).Kind);

        // 没有可同步的格式
        Assert.Equal(ClipboardFormatKind.None, LinuxClipboardFormats.Choose(["TARGETS", "TIMESTAMP", "image/jpeg"]).Kind);
        Assert.Equal(ClipboardFormatKind.None, LinuxClipboardFormats.Choose([]).Kind);
    }

    [Fact]
    public void DecodeText_HandlesEncodingAndNul_LikeWindows()
    {
        Assert.Equal("你好 world", LinuxClipboardFormats.DecodeText(Encoding.UTF8.GetBytes("你好 world"), latin1: false));
        Assert.Equal("café", LinuxClipboardFormats.DecodeText([0x63, 0x61, 0x66, 0xE9], latin1: true));
        Assert.Equal("abc", LinuxClipboardFormats.DecodeText(Encoding.UTF8.GetBytes("abc\0def"), latin1: false));
        Assert.Null(LinuxClipboardFormats.DecodeText([], latin1: false));
        Assert.Null(LinuxClipboardFormats.DecodeText([0], latin1: false));
    }
}

public class ClipboardShareLinuxPlanTests
{
    private static Func<string, string?> Env(params (string Key, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Key, v => v.Value);
        return key => map.TryGetValue(key, out var value) ? value : null;
    }

    [Fact]
    public void Session_Detection()
    {
        Assert.Equal(LinuxDisplayServer.Wayland, LinuxClipboardSession.Detect(Env(("WAYLAND_DISPLAY", "wayland-0"))).Kind);
        var mixed = LinuxClipboardSession.Detect(Env(("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ":0")));
        Assert.Equal(LinuxDisplayServer.Wayland, mixed.Kind);
        Assert.True(mixed.HasX11Display);
        var x11 = LinuxClipboardSession.Detect(Env(("DISPLAY", ":1"), ("XDG_SESSION_TYPE", "x11")));
        Assert.Equal(LinuxDisplayServer.X11, x11.Kind);
        Assert.Equal(":1", x11.X11Display);
        Assert.Equal(LinuxDisplayServer.Wayland, LinuxClipboardSession.Detect(Env(("XDG_SESSION_TYPE", "wayland"))).Kind);
        Assert.Equal(LinuxDisplayServer.None, LinuxClipboardSession.Detect(Env(("WAYLAND_DISPLAY", "  "), ("XDG_SESSION_TYPE", "tty"))).Kind);
    }

    [Fact]
    public void Tools_AreFoundOnPath_AndInFallbackDirectories()
    {
        var files = new HashSet<string> { "/home/u/bin/xclip", "/usr/bin/wl-paste", "/usr/bin/wl-copy", "/usr/bin/xclip" };
        var tools = LinuxClipboardTools.Find("/home/u/bin:relative/dir:/opt/none", files.Contains);
        Assert.Equal("/home/u/bin/xclip", tools.Xclip); // PATH 优先
        Assert.Equal("/usr/bin/wl-paste", tools.WlPaste); // PATH 中没有时查找常见目录
        Assert.Equal("/usr/bin/wl-copy", tools.WlCopy);
        Assert.Null(tools.Xsel);
        Assert.True(tools.HasWlClipboard);

        var none = LinuxClipboardTools.Find(null, _ => throw new UnauthorizedAccessException());
        Assert.Equal(LinuxClipboardTools.None, none);
        Assert.False(new LinuxClipboardTools("/usr/bin/wl-paste", null, null, null).HasWlClipboard);
    }

    [Fact]
    public void Plan_Wayland_PrefersWlClipboard_WithXWaylandFallback()
    {
        var session = new LinuxClipboardSession(LinuxDisplayServer.Wayland, ":0");
        var plan = LinuxClipboardPlanner.Plan(session, new LinuxClipboardTools("/usr/bin/wl-paste", "/usr/bin/wl-copy", "/usr/bin/xclip", null));
        Assert.Equal(LinuxClipboardMode.WlClipboard, plan.Mode);
        Assert.Equal(LinuxClipboardMode.Xclip, plan.Fallback);
        Assert.False(plan.Capabilities.HasAttention);
        Assert.True(plan.Capabilities.SupportsImages);

        var noX = LinuxClipboardPlanner.Plan(session with { X11Display = null }, new LinuxClipboardTools("/w", "/c", "/usr/bin/xclip", null));
        Assert.Equal(LinuxClipboardMode.Unavailable, noX.Fallback); // 没有 XWayland 时 xclip 无法使用

        var xclipOnly = LinuxClipboardPlanner.Plan(session, new LinuxClipboardTools(null, null, "/usr/bin/xclip", "/usr/bin/xsel"));
        Assert.Equal(LinuxClipboardMode.Xclip, xclipOnly.Mode);
        Assert.Equal(LinuxClipboardPlanner.XclipXWaylandName, xclipOnly.Capabilities.BackendName);
        Assert.NotNull(xclipOnly.Capabilities.Notice);
        Assert.Equal(LinuxClipboardPlanner.WaylandInstallHint, xclipOnly.Capabilities.InstallHint);

        var xselOnly = LinuxClipboardPlanner.Plan(session, new LinuxClipboardTools(null, null, null, "/usr/bin/xsel"));
        Assert.Equal(LinuxClipboardMode.Xsel, xselOnly.Mode);
        Assert.False(xselOnly.Capabilities.SupportsImages);
        Assert.Contains("只能同步文字", xselOnly.Capabilities.Notice);
    }

    [Fact]
    public void Plan_MissingTools_ShowsInstallCommands()
    {
        var wayland = LinuxClipboardPlanner.Plan(new LinuxClipboardSession(LinuxDisplayServer.Wayland, ":0"), LinuxClipboardTools.None);
        Assert.Equal(LinuxClipboardMode.Unavailable, wayland.Mode);
        Assert.False(wayland.Capabilities.CanMonitor);
        Assert.False(wayland.Capabilities.CanWrite);
        Assert.Contains("wl-clipboard", wayland.Capabilities.Problem);
        Assert.Contains("sudo apt install wl-clipboard xclip", wayland.Capabilities.InstallHint);
        Assert.Contains("sudo dnf install wl-clipboard xclip", wayland.Capabilities.InstallHint);

        var x11 = LinuxClipboardPlanner.Plan(new LinuxClipboardSession(LinuxDisplayServer.X11, ":0"), LinuxClipboardTools.None);
        Assert.Equal(LinuxClipboardMode.Unavailable, x11.Mode);
        Assert.Contains("xclip", x11.Capabilities.Problem);
        Assert.Contains("sudo apt install xclip", x11.Capabilities.InstallHint);
        Assert.Contains("sudo dnf install xclip", x11.Capabilities.InstallHint);

        var xsel = LinuxClipboardPlanner.Plan(new LinuxClipboardSession(LinuxDisplayServer.X11, ":0"), new LinuxClipboardTools(null, null, null, "/usr/bin/xsel"));
        Assert.Equal(LinuxClipboardMode.Xsel, xsel.Mode);
        Assert.Equal(LinuxClipboardPlanner.X11InstallHint, xsel.Capabilities.InstallHint);

        var headless = LinuxClipboardPlanner.Plan(new LinuxClipboardSession(LinuxDisplayServer.None, null), new LinuxClipboardTools("/a", "/b", "/c", "/d"));
        Assert.Equal(LinuxClipboardMode.Unavailable, headless.Mode);
        Assert.Contains("图形界面", headless.Capabilities.Problem);
        Assert.Null(headless.Capabilities.InstallHint);
    }

    [Fact]
    public void AfterWaylandProbeFailed_DescribesFallbackOrProblem()
    {
        var viaXclip = LinuxClipboardPlanner.AfterWaylandProbeFailed(LinuxClipboardMode.Xclip, noDataControl: true, "Watch mode requires ...", hasX11Display: true);
        Assert.Equal(LinuxClipboardPlanner.XclipXWaylandName, viaXclip.BackendName);
        Assert.True(viaXclip.CanMonitor);
        Assert.Contains("GNOME", viaXclip.Notice);
        Assert.Null(viaXclip.Problem);

        var writeOnly = LinuxClipboardPlanner.AfterWaylandProbeFailed(LinuxClipboardMode.Unavailable, noDataControl: true, null, hasX11Display: true);
        Assert.False(writeOnly.CanMonitor);
        Assert.True(writeOnly.CanWrite);
        Assert.Contains("xclip", writeOnly.Problem);
        Assert.Equal(LinuxClipboardPlanner.X11InstallHint, writeOnly.InstallHint);

        var pureWayland = LinuxClipboardPlanner.AfterWaylandProbeFailed(LinuxClipboardMode.Unavailable, noDataControl: true, null, hasX11Display: false);
        Assert.Null(pureWayland.InstallHint);

        var broken = LinuxClipboardPlanner.AfterWaylandProbeFailed(LinuxClipboardMode.Unavailable, noDataControl: false, "Failed to connect to a Wayland server", hasX11Display: false);
        Assert.False(broken.CanWrite);
        Assert.Contains("Failed to connect to a Wayland server", broken.Problem);
    }

    [Fact]
    public void NoDataControlError_IsRecognized()
    {
        Assert.True(LinuxClipboardBackend.IsNoDataControlError("Watch mode requires a compositor that supports wlroots data-control protocol"));
        Assert.True(LinuxClipboardBackend.IsNoDataControlError("wl-clipboard: Watch mode requires a compositor that supports the wlr-data-control or ext-data-control protocol"));
        Assert.False(LinuxClipboardBackend.IsNoDataControlError("Failed to connect to a Wayland server"));
        Assert.False(LinuxClipboardBackend.IsNoDataControlError(null));
    }

    [Fact]
    public async Task CreateLinuxBackend_WithoutTools_GivesInstallHint_WithoutThrowing()
    {
        using var missing = ClipboardPlatform.CreateLinuxBackend(Env(("DISPLAY", ":0"), ("PATH", "/usr/bin")), _ => false);
        Assert.IsType<UnavailableClipboardBackend>(missing);
        missing.Start();
        Assert.False(missing.IsRunning);
        Assert.Equal(LinuxClipboardPlanner.X11InstallHint, missing.Capabilities.InstallHint);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => missing.WriteTextAsync("x"));
        Assert.Contains("xclip", ex.Message);

        using var found = ClipboardPlatform.CreateLinuxBackend(Env(("DISPLAY", ":0"), ("PATH", "/usr/bin")), p => p == "/usr/bin/xclip", new FakeClipboardRunner());
        var backend = Assert.IsType<LinuxClipboardBackend>(found);
        Assert.Equal(LinuxClipboardMode.Xclip, backend.Mode);
    }
}

public class ClipboardShareChangeTrackerTests
{
    [Fact]
    public void Baseline_IsNotNew_AndDuplicateContentIsIgnored()
    {
        var tracker = new ClipboardChangeTracker();
        tracker.SetBaseline("a");
        Assert.Equal(ClipboardObservation.Unchanged, tracker.Observe("a", null, 0));
        Assert.Equal(ClipboardObservation.New, tracker.Observe("b", null, 10));
        Assert.Equal(ClipboardObservation.Unchanged, tracker.Observe("b", null, 20));
        Assert.Equal(ClipboardObservation.New, tracker.Observe("a", null, 30));
        Assert.Equal("a", tracker.LastKey);
    }

    [Fact]
    public void OwnWrite_IsNotReportedAgain_IncludingStaleReadsAndReencodedImages()
    {
        var tracker = new ClipboardChangeTracker();
        tracker.SetBaseline("user");
        tracker.MarkOwnWrite("own", null, 1_000);
        // 写入尚未生效时读到的旧内容
        Assert.Equal(ClipboardObservation.Unchanged, tracker.Observe("user", null, 1_100));
        Assert.Equal(ClipboardObservation.Unchanged, tracker.Observe("own", null, 1_200));
        // 宽限期过后，用户再次复制之前的内容是新的复制
        Assert.Equal(ClipboardObservation.New, tracker.Observe("user", null, 1_000 + ClipboardChangeTracker.DefaultOwnWriteGraceMs + 1));

        // 剪贴板管理器接管后重新编码的同一张图片（尺寸相同、字节不同）
        tracker.MarkOwnWrite("img-original", (64, 32), 10_000);
        Assert.Equal(ClipboardObservation.OwnWrite, tracker.Observe("img-reencoded", (64, 32), 10_300));
        Assert.Equal(ClipboardObservation.Unchanged, tracker.Observe("img-reencoded", (64, 32), 10_400));
        // 不同尺寸的图片是新的复制
        Assert.Equal(ClipboardObservation.New, tracker.Observe("img-other", (10, 10), 10_500));
    }

    [Fact]
    public void ShouldReadContent_UsesTypesAndTimestamp_AndThrottlesImagesWithoutTimestamp()
    {
        var tracker = new ClipboardChangeTracker();
        Assert.True(tracker.ShouldReadContent("t1", "stamp1", isImage: false, 0));
        Assert.False(tracker.ShouldReadContent("t1", "stamp1", isImage: false, 10));
        Assert.True(tracker.ShouldReadContent("t1", "stamp2", isImage: false, 20));
        Assert.True(tracker.ShouldReadContent("t2", "stamp2", isImage: false, 30));

        // 没有时间戳：文字每次都读，图片限频
        Assert.True(tracker.ShouldReadContent("text", null, isImage: false, 100));
        Assert.True(tracker.ShouldReadContent("text", null, isImage: false, 110));
        Assert.True(tracker.ShouldReadContent("image", null, isImage: true, 200));
        Assert.False(tracker.ShouldReadContent("image", null, isImage: true, 200 + ClipboardChangeTracker.ImageRereadIntervalMs - 1));
        Assert.True(tracker.ShouldReadContent("image", null, isImage: true, 200 + ClipboardChangeTracker.ImageRereadIntervalMs));

        tracker.InvalidateContent();
        Assert.True(tracker.ShouldReadContent("image", null, isImage: true, 200 + ClipboardChangeTracker.ImageRereadIntervalMs + 1));

        // 本插件写入后下一次一定重新读取
        Assert.False(tracker.ShouldReadContent("t2", "stamp2", isImage: false, 5_000) && tracker.ShouldReadContent("t2", "stamp2", isImage: false, 5_001));
        tracker.MarkOwnWrite("k", null, 5_002);
        Assert.True(tracker.ShouldReadContent("t2", "stamp2", isImage: false, 5_003));
    }

    [Fact]
    public void ContentKeys_MatchHistoryIds()
    {
        var now = DateTime.UtcNow;
        Assert.Equal(ClipEntry.FromText("同一段文字", now, "dev", "A").Id, ClipboardChangeTracker.TextKey("同一段文字"));
        byte[] png = PngCodec.Encode(new byte[4 * 4], 2, 2);
        Assert.Equal(ClipEntry.FromImage(png, 2, 2, now, "dev", "A").Id, ClipboardChangeTracker.ImageKey(png));
        Assert.NotEqual(ClipboardChangeTracker.StateKey(ClipboardFormatKind.Files, "t", "1"), ClipboardChangeTracker.StateKey(ClipboardFormatKind.Files, "t", "2"));
    }
}

public class ClipboardSharePngCodecTests
{
    private static byte[] RandomRgba(int w, int h, int seed)
    {
        var rgba = new byte[w * h * 4];
        new Random(seed).NextBytes(rgba);
        // 加入大片平滑区域，覆盖各种过滤器
        for (int y = 0; y < h / 2; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                rgba[i] = (byte)x;
                rgba[i + 1] = (byte)y;
                rgba[i + 2] = (byte)(x + y);
                rgba[i + 3] = 255;
            }
        }
        return rgba;
    }

    [Fact]
    public void Encode_ThenDecode_RoundTripsRgbaExactly()
    {
        foreach (var (w, h) in new[] { (1, 1), (3, 2), (37, 23), (256, 3) })
        {
            var rgba = RandomRgba(w, h, w * 31 + h);
            var png = PngCodec.Encode(rgba, w, h);
            Assert.True(PngCodec.IsPng(png));
            Assert.Equal((w, h), PngCodec.ReadSize(png));
            var (back, bw, bh) = PngCodec.Decode(png);
            Assert.Equal((w, h), (bw, bh));
            Assert.Equal(rgba, back);
        }
    }

    [Fact]
    public void Decode_SupportsLowBitDepthGrayAndPaletteWithTransparency()
    {
        // 1 位灰度，13 × 3（行末有填充位）
        var gray1 = TestPng.Build(13, 3, colorType: 0, bitDepth: 1, (x, y) => [(x + y) % 2]);
        var (g, gw, gh) = PngCodec.Decode(gray1);
        Assert.Equal((13, 3), (gw, gh));
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 13; x++)
            {
                byte v = (byte)((x + y) % 2 == 1 ? 255 : 0);
                Assert.Equal(new byte[] { v, v, v, 255 }, g.AsSpan((y * 13 + x) * 4, 4).ToArray());
            }
        }

        // 4 位调色板 + tRNS
        byte[] plte = [255, 0, 0, 0, 255, 0, 0, 0, 255];
        byte[] trns = [255, 0];
        var pal = TestPng.Build(5, 2, colorType: 3, bitDepth: 4, (x, y) => [(x + y) % 3], plte: plte, trns: trns);
        var (p, _, _) = PngCodec.Decode(pal);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, p.AsSpan(0, 4).ToArray());      // 索引 0：红，不透明
        Assert.Equal(new byte[] { 0, 255, 0, 0 }, p.AsSpan(4, 4).ToArray());        // 索引 1：绿，全透明
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, p.AsSpan(8, 4).ToArray());      // 索引 2：蓝，tRNS 之外按不透明

        // 8 位灰度 + tRNS 透明色
        var keyed = TestPng.Build(2, 1, colorType: 0, bitDepth: 8, (x, _) => [x == 0 ? 7 : 200], trns: [0, 7]);
        var (k, _, _) = PngCodec.Decode(keyed);
        Assert.Equal(new byte[] { 7, 7, 7, 0, 200, 200, 200, 255 }, k);
    }

    [Fact]
    public void Decode_Supports16BitAndGrayAlpha()
    {
        var rgb16 = TestPng.Build(3, 2, colorType: 2, bitDepth: 16, (x, y) => [x * 0x1234, y * 0x8000 + 0xFF, 0xFFFF]);
        var (c, _, _) = PngCodec.Decode(rgb16);
        Assert.Equal(new byte[] { 0x24, 0x80, 0xFF, 255 }, c.AsSpan((1 * 3 + 2) * 4, 4).ToArray());

        var ga = TestPng.Build(2, 2, colorType: 4, bitDepth: 8, (x, y) => [x * 100 + y, 50 + x]);
        var (a, _, _) = PngCodec.Decode(ga);
        Assert.Equal(new byte[] { 101, 101, 101, 51 }, a.AsSpan((1 * 2 + 1) * 4, 4).ToArray());
    }

    [Fact]
    public void Decode_Adam7Interlaced_MatchesNonInterlaced()
    {
        const int w = 11, h = 9;
        var rgba = RandomRgba(w, h, 7);
        int[] Sample(int x, int y)
        {
            int i = (y * w + x) * 4;
            return [rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]];
        }
        var interlaced = TestPng.Build(w, h, colorType: 6, bitDepth: 8, Sample, interlaced: true);
        var plain = TestPng.Build(w, h, colorType: 6, bitDepth: 8, Sample);
        Assert.Equal(rgba, PngCodec.Decode(plain).Rgba);
        Assert.Equal(rgba, PngCodec.Decode(interlaced).Rgba);
        // 缩略图对隔行图片同样可用
        Assert.Equal((w, h), PngCodec.ReadSize(PngCodec.CreateThumbnail(interlaced)));
    }

    [Fact]
    public void Decode_RejectsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode([1, 2, 3]));
        Assert.Equal((0, 0), PngCodec.ReadSize([1, 2, 3]));
        Assert.False(PngCodec.IsPng(Encoding.ASCII.GetBytes("GIF89a....")));

        var png = PngCodec.Encode(RandomRgba(20, 20, 1), 20, 20);
        // 截掉图像数据的后半部分（保留 IEND 之前的结构不完整）
        var truncated = png.AsSpan(0, png.Length / 2).ToArray();
        Assert.ThrowsAny<Exception>(() => PngCodec.Decode(truncated));
    }

    [Fact]
    public void Thumbnail_FitsBox_KeepsAspect_AndWeightsByAlpha()
    {
        var big = PngCodec.Encode(RandomRgba(720, 400, 3), 720, 400);
        var thumb = PngCodec.CreateThumbnail(big);
        Assert.Equal((360, 200), PngCodec.ReadSize(thumb));
        var tall = PngCodec.CreateThumbnail(PngCodec.Encode(RandomRgba(50, 1000, 4), 50, 1000));
        Assert.Equal((10, 200), PngCodec.ReadSize(tall));
        // 小图不放大
        var small = PngCodec.CreateThumbnail(PngCodec.Encode(RandomRgba(30, 20, 5), 30, 20));
        Assert.Equal((30, 20), PngCodec.ReadSize(small));
        Assert.False(string.IsNullOrEmpty(PngCodec.ThumbnailBase64(big)));

        // 透明红 + 不透明蓝 → 蓝色、半透明（透明像素的颜色不参与混合）
        var mixed = PngCodec.Encode(new byte[] { 255, 0, 0, 0, 0, 0, 255, 255 }, 2, 1);
        var (px, pw, ph) = PngCodec.Decode(PngCodec.CreateThumbnail(mixed, 1, 1));
        Assert.Equal((1, 1), (pw, ph));
        Assert.Equal(new byte[] { 0, 0, 255, 128 }, px);
    }

#if WINDOWS
    [Fact]
    public async Task ManagedCodec_IsCompatibleWithWic()
    {
        const int w = 19, h = 7;
        var rgba = RandomRgba(w, h, 11);
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255; // DIB 比较只看不透明像素

        // 托管编码 → WIC 解码（PngToDib：32 位自下而上 BGRA）
        var dib = await ImageCodec.PngToDibAsync(PngCodec.Encode(rgba, w, h));
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4;
                int d = 40 + ((h - 1 - y) * w + x) * 4;
                Assert.Equal(new[] { rgba[s + 2], rgba[s + 1], rgba[s], rgba[s + 3] }, dib.AsSpan(d, 4).ToArray());
            }
        }

        // WIC 编码 → 托管解码
        var (wicPng, _, _) = await ImageCodec.DibToPngAsync(dib);
        Assert.Equal(rgba, PngCodec.Decode(wicPng).Rgba);
        Assert.Equal((w, h), ImageCodec.PngSize(wicPng));
    }
#endif
}

/// <summary>按指定颜色类型、位深与隔行方式构造 PNG（过滤器全为 None），用于测试解码器。</summary>
internal static class TestPng
{
    private static readonly (int X, int Y, int DX, int DY)[] Adam7 =
    [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)
    ];

    public static byte[] Build(int width, int height, byte colorType, byte bitDepth, Func<int, int, int[]> samples,
        bool interlaced = false, byte[]? plte = null, byte[]? trns = null)
    {
        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new ArgumentOutOfRangeException(nameof(colorType)) };
        using var raw = new MemoryStream();
        void WritePass(int x0, int y0, int dx, int dy)
        {
            int pw = (width - x0 + dx - 1) / dx, ph = (height - y0 + dy - 1) / dy;
            if (pw <= 0 || ph <= 0) return;
            for (int py = 0; py < ph; py++)
            {
                raw.WriteByte(0);
                var row = new byte[(pw * channels * bitDepth + 7) / 8];
                int bit = 0;
                for (int px = 0; px < pw; px++)
                {
                    foreach (int v in samples(x0 + px * dx, y0 + py * dy))
                    {
                        if (bitDepth == 16)
                        {
                            row[bit / 8] = (byte)(v >> 8);
                            row[bit / 8 + 1] = (byte)v;
                        }
                        else if (bitDepth == 8)
                        {
                            row[bit / 8] = (byte)v;
                        }
                        else
                        {
                            row[bit / 8] |= (byte)(v << (8 - bitDepth - bit % 8));
                        }
                        bit += bitDepth;
                    }
                }
                raw.Write(row);
            }
        }

        if (interlaced)
        {
            foreach (var (x, y, dx, dy) in Adam7) WritePass(x, y, dx, dy);
        }
        else
        {
            WritePass(0, 0, 1, 1);
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw.ToArray());

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;
        ihdr[12] = (byte)(interlaced ? 1 : 0);
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "gAMA", [0, 0, 0xB1, 0x8F]); // 辅助数据块应被忽略
        if (plte is not null) WriteChunk(png, "PLTE", plte);
        if (trns is not null) WriteChunk(png, "tRNS", trns);
        // 图像数据拆成两个 IDAT
        var data = compressed.ToArray();
        WriteChunk(png, "IDAT", data.AsSpan(0, data.Length / 2));
        WriteChunk(png, "IDAT", data.AsSpan(data.Length / 2));
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        Encoding.ASCII.GetBytes(type, header.AsSpan(4));
        stream.Write(header);
        stream.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFFu, header.AsSpan(4)), data) ^ 0xFFFFFFFFu;
        var crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return crc;
    }
}

public class ClipboardShareMacFormatTests
{
    [Fact]
    public void Choose_FollowsWindowsOrder()
    {
        Assert.Equal(ClipboardFormatKind.Own, MacPasteboardFormats.Choose([MacPasteboardFormats.Utf8PlainText, MacPasteboardFormats.OwnMarker]).Kind);
        // 密码管理器的隐藏标记不影响同步
        Assert.Equal(ClipboardFormatKind.Text,
            MacPasteboardFormats.Choose(["public.utf8-plain-text", "org.nspasteboard.ConcealedType"]).Kind);
        // Finder 复制文件时也会附带文件名文字
        Assert.Equal(ClipboardFormatKind.Files,
            MacPasteboardFormats.Choose(["public.file-url", "public.utf8-plain-text", "public.tiff"]).Kind);

        var text = MacPasteboardFormats.Choose(["public.html", "public.utf8-plain-text", "public.png"]);
        Assert.Equal((ClipboardFormatKind.Text, "public.utf8-plain-text"), (text.Kind, text.Type));
        Assert.Equal("public.png", MacPasteboardFormats.Choose(["public.tiff", "public.png"]).Type);
        Assert.Equal("public.tiff", MacPasteboardFormats.Choose(["com.apple.pict", "public.tiff"]).Type);
        Assert.Equal(ClipboardFormatKind.None, MacPasteboardFormats.Choose(["com.adobe.pdf"]).Kind);
        Assert.Equal(ClipboardFormatKind.None, MacPasteboardFormats.Choose([]).Kind);
    }

    [Fact]
    public void Backend_CanBeConstructedOnAnySystem_WithoutLoadingObjC()
    {
        // 构造时不加载 libobjc（Start 才会），在 Windows / Linux 上也不会抛出
        using var backend = new MacPasteboardBackend();
        Assert.Equal(MacPasteboardBackend.BackendDisplayName, backend.Capabilities.BackendName);
        Assert.False(backend.IsRunning);
    }
}

public class ClipboardShareCapabilityTests
{
    [Fact]
    public void Alerts_DescribeSeverity_AndAppendInstallHintOnce()
    {
        var none = new ClipboardCapabilities { BackendName = "Windows 剪贴板", CanMonitor = true, CanWrite = true };
        Assert.False(none.HasAttention);
        Assert.False(none.CanRetry);
        Assert.Empty(none.GetAlerts());

        var missing = new ClipboardCapabilities { BackendName = "xclip（X11）", Problem = "未找到 xclip。", InstallHint = "sudo apt install xclip" };
        var alert = Assert.Single(missing.GetAlerts());
        Assert.Equal(ClipboardAlert.SeverityError, alert.Severity);
        Assert.Equal("无法访问剪贴板", alert.Title);
        Assert.Contains("安装方法：sudo apt install xclip", alert.Message);
        Assert.True(missing.CanRetry);

        var writeOnly = new ClipboardCapabilities { BackendName = "wl", CanWrite = true, Problem = "不能监听。", Notice = "提示。", InstallHint = "cmd" };
        var alerts = writeOnly.GetAlerts();
        Assert.Equal(2, alerts.Count);
        Assert.Equal(("无法监听本机复制", ClipboardAlert.SeverityWarning), (alerts[0].Title, alerts[0].Severity));
        Assert.Contains("cmd", alerts[0].Message);
        Assert.Equal(ClipboardAlert.SeverityInfo, alerts[1].Severity);
        Assert.DoesNotContain("cmd", alerts[1].Message);

        var notice = new ClipboardCapabilities { BackendName = "xsel", CanMonitor = true, CanWrite = true, Notice = "只能同步文字。", InstallHint = "sudo dnf install xclip" };
        var info = Assert.Single(notice.GetAlerts());
        Assert.Equal(ClipboardAlert.SeverityInfo, info.Severity);
        Assert.Contains("sudo dnf install xclip", info.Message);
    }

    [Fact]
    public async Task UnavailableBackend_ExplainsWhyWritesFail()
    {
        using var backend = new UnavailableClipboardBackend("Linux", "未找到 xclip。", "sudo apt install xclip");
        backend.Copied += _ => { };
        backend.Start();
        Assert.False(backend.IsRunning);
        Assert.Null(await backend.ReadAsync());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => backend.WriteImageAsync([1]));
        Assert.Equal("未找到 xclip。", ex.Message);
        Assert.False(backend.Capabilities.CanWrite);
    }

    [Fact]
    public void Platform_ResolvesByOperatingSystem()
    {
        Assert.Equal(ClipboardPlatformKind.Windows, ClipboardPlatform.ResolveKind(true, false, false, true));
        Assert.Equal(ClipboardPlatformKind.Unsupported, ClipboardPlatform.ResolveKind(true, false, false, false));
        Assert.Equal(ClipboardPlatformKind.Linux, ClipboardPlatform.ResolveKind(false, true, false, false));
        Assert.Equal(ClipboardPlatformKind.MacOS, ClipboardPlatform.ResolveKind(false, false, true, false));
        Assert.Equal(ClipboardPlatformKind.Unsupported, ClipboardPlatform.ResolveKind(false, false, false, true));
#if WINDOWS
        Assert.True(ClipboardPlatform.HasWindowsImplementation);
        using var backend = ClipboardPlatform.CreateBackend();
        Assert.IsType<WindowsClipboardBackend>(backend);
        // Windows 上不显示“系统支持”（与 1.0 一致）
        Assert.False(backend.Capabilities.HasAttention);
#endif
    }

    [Fact]
    public async Task ThumbnailFromPlatform_ProducesPng()
    {
        var png = PngCodec.Encode(new byte[16 * 8 * 4], 16, 8);
        var thumb = Convert.FromBase64String(await ClipboardPlatform.ThumbnailBase64Async(png));
        Assert.True(PngCodec.IsPng(thumb));
        Assert.Equal((16, 8), PngCodec.ReadSize(thumb));
    }
}

public class ClipboardShareManifestTests
{
    [Fact]
    public void Manifest_DeclaresAllPlatforms_AndMatchesAssemblyVersion()
    {
        var path = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", "..", "plugins", "ClipboardShare", "manifest.json"));
        var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path))!;
        Assert.Equal("clipboard-share", manifest.Id);
        Assert.Equal("3.2.0", manifest.MinHostVersion);
        Assert.Equal(PluginPlatforms.Official.OrderBy(p => p, StringComparer.Ordinal), manifest.Platforms!.OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(typeof(global::ClipboardShare.Engine.ClipHistory).Assembly.GetName().Version?.ToString(3), manifest.Version);
        Assert.Equal(PluginRuntimes.HostDotnet, manifest.Runtime);
        Assert.Equal("ClipboardShare.dll", PluginPlatforms.ResolveEntryFileName(manifest.Entry, PluginPlatforms.WinX64));
        Assert.Equal("ClipboardShare.dll", PluginPlatforms.ResolveEntryFileName(manifest.Entry, PluginPlatforms.LinuxX64));
        Assert.Equal("ClipboardShare.dll", PluginPlatforms.ResolveEntryFileName(manifest.Entry, PluginPlatforms.OsxX64));
    }

    private static string SourceDirectory([System.Runtime.CompilerServices.CallerFilePath] string callerPath = "") =>
        Path.GetDirectoryName(callerPath)!;
}

// ---------------- 以假命令行驱动的 Linux 实现 ----------------

/// <summary>模拟 wl-clipboard / xclip / xsel 与一个剪贴板（类型 → 内容）。</summary>
internal sealed class FakeClipboardRunner : IClipboardCommandRunner
{
    private readonly object _gate = new();
    private Dictionary<string, byte[]> _offers = new(StringComparer.Ordinal);
    private byte[]? _timestamp;
    private int _stamp;
    private Action? _watchLine;

    public bool WatchSupported { get; set; } = true;

    public string WatchError { get; set; } = "Watch mode requires a compositor that supports wlroots data-control protocol";

    public ConcurrentQueue<string> Log { get; } = new();

    public ConcurrentQueue<(string Command, byte[] Input)> Writes { get; } = new();

    /// <summary>返回非 null 时代替默认行为（模拟超时等）。</summary>
    public Func<ClipboardCommand, CommandResult?>? Override { get; set; }

    public static (string Type, byte[] Data) Offer(string type, string text) => (type, Encoding.UTF8.GetBytes(text));

    /// <summary>其他程序复制了内容（成为新的所有者，带 TIMESTAMP）。</summary>
    public void UserCopy(params (string Type, byte[] Data)[] offers)
    {
        lock (_gate)
        {
            _offers = offers.ToDictionary(o => o.Type, o => o.Data, StringComparer.Ordinal);
            _timestamp = BitConverter.GetBytes(++_stamp);
        }
        _watchLine?.Invoke();
    }

    public void UserCopyText(string text) => UserCopy(
        Offer("UTF8_STRING", text), Offer("text/plain;charset=utf-8", text), Offer("TEXT", text), Offer("STRING", text));

    public int Count(string fragment) => Log.Count(l => l.Contains(fragment, StringComparison.Ordinal));

    public CommandResult Run(ClipboardCommand command, int timeoutMs, int maxOutputBytes)
    {
        Log.Enqueue(command.ToString());
        if (Override?.Invoke(command) is { } overridden) return overridden;
        var args = command.Arguments;
        string tool = Path.GetFileName(command.FileName);
        lock (_gate)
        {
            byte[]? data;
            switch (tool)
            {
                case "wl-paste" when args[0] == "--list-types":
                    return _offers.Count == 0 ? Fail("Nothing is copied") : Ok(Encoding.UTF8.GetBytes(string.Join("\n", _offers.Keys) + "\n"), maxOutputBytes);
                case "wl-paste":
                    return _offers.TryGetValue(args[^1], out data) ? Ok(data, maxOutputBytes) : Fail("No suitable type of content copied");
                case "xclip":
                    if (_offers.Count == 0) return Fail($"Error: target {args[^1]} not available");
                    if (args[^1] == "TARGETS")
                    {
                        var targets = "TARGETS\n" + (_timestamp is null ? "" : "TIMESTAMP\n") + string.Join("\n", _offers.Keys) + "\n";
                        return Ok(Encoding.UTF8.GetBytes(targets), maxOutputBytes);
                    }
                    if (args[^1] == "TIMESTAMP")
                    {
                        return _timestamp is null ? Fail("Error: target TIMESTAMP not available") : Ok(_timestamp, maxOutputBytes);
                    }
                    return _offers.TryGetValue(args[^1], out data) ? Ok(data, maxOutputBytes) : Fail($"Error: target {args[^1]} not available");
                case "xsel":
                    return _offers.TryGetValue("UTF8_STRING", out data) ? Ok(data, maxOutputBytes) : Ok([], maxOutputBytes);
            }
        }
        return Fail("unknown command");
    }

    public CommandResult RunWithInput(ClipboardCommand command, byte[] input, int timeoutMs)
    {
        Log.Enqueue(command.ToString());
        Writes.Enqueue((command.ToString(), input));
        var args = command.Arguments;
        string tool = Path.GetFileName(command.FileName);
        lock (_gate)
        {
            switch (tool)
            {
                case "wl-copy":
                {
                    string type = args[^1];
                    _offers = type.StartsWith("text/", StringComparison.Ordinal)
                        ? new[] { type, "text/plain", "UTF8_STRING", "STRING", "TEXT" }.Distinct().ToDictionary(t => t, _ => input, StringComparer.Ordinal)
                        : new Dictionary<string, byte[]>(StringComparer.Ordinal) { [type] = input };
                    break;
                }
                case "xclip":
                    _offers = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [args[^1]] = input };
                    break;
                case "xsel":
                    _offers = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["UTF8_STRING"] = input, ["STRING"] = input };
                    break;
                default:
                    return Fail("unknown command");
            }
            // wl-copy / xclip / xsel 的后台进程不提供 TIMESTAMP
            _timestamp = null;
        }
        _watchLine?.Invoke();
        return new CommandResult(0, [], string.Empty);
    }

    public IClipboardWatch StartWatch(ClipboardCommand command, Action onLine, Action onExited)
    {
        Log.Enqueue(command.ToString());
        if (!WatchSupported)
        {
            onExited();
            return new FakeWatch(true, WatchError, null);
        }
        _watchLine = onLine;
        onLine(); // wl-paste --watch 启动时针对当前内容运行一次
        return new FakeWatch(false, string.Empty, () => _watchLine = null);
    }

    private static CommandResult Ok(byte[] data, int max) =>
        data.Length > max ? new CommandResult(-1, [], string.Empty) { OutputTooLarge = true } : new CommandResult(0, data, string.Empty);

    private static CommandResult Fail(string error) => new(1, [], error);

    private sealed class FakeWatch(bool exited, string error, Action? onDispose) : IClipboardWatch
    {
        public bool HasExited { get; private set; } = exited;

        public string ErrorText => error;

        public void Dispose()
        {
            HasExited = true;
            onDispose?.Invoke();
        }
    }
}

public class ClipboardShareLinuxBackendTests
{
    private const int PollMs = 15;
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(5);

    private sealed class Events : IDisposable
    {
        private readonly BlockingCollection<object> _queue = new();

        public Events(IClipboardBackend backend)
        {
            backend.Copied += c => _queue.Add(c);
            backend.Skipped += r => _queue.Add(r);
        }

        public object Next()
        {
            Assert.True(_queue.TryTake(out var item, EventTimeout), "等待剪贴板事件超时");
            return item!;
        }

        public void AssertQuiet(int ms = 250) => Assert.False(_queue.TryTake(out var item, ms), $"不应有事件：{item}");

        public void Dispose() => _queue.Dispose();
    }

    private static LinuxClipboardBackend Create(FakeClipboardRunner runner, LinuxClipboardSession session, LinuxClipboardTools tools)
    {
        var plan = LinuxClipboardPlanner.Plan(session, tools);
        return new LinuxClipboardBackend(plan, session, tools, runner, PollMs);
    }

    private static readonly LinuxClipboardTools XclipTools = new(null, null, "/usr/bin/xclip", null);
    private static readonly LinuxClipboardTools WlTools = new("/usr/bin/wl-paste", "/usr/bin/wl-copy", null, null);

    [Fact]
    public async Task X11_Xclip_ReportsUserCopies_Once_AndIgnoresOwnWrites()
    {
        var runner = new FakeClipboardRunner();
        runner.UserCopyText("启动前已有的内容");
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.X11, ":0"), XclipTools);
        using var events = new Events(backend);
        backend.Start();
        Assert.True(backend.IsRunning);
        Assert.Equal(LinuxClipboardMode.Xclip, backend.Mode);
        Assert.False(backend.Capabilities.HasAttention);
        events.AssertQuiet(); // 启动前的内容不算新的复制

        runner.UserCopyText("hello 世界");
        Assert.Equal("hello 世界", Assert.IsType<ClipboardContent>(events.Next()).Text);
        events.AssertQuiet();

        // 写入收到的内容：xclip -i，读回时不再广播
        await backend.WriteTextAsync("来自其他设备");
        var write = runner.Writes.Last();
        Assert.Equal("/usr/bin/xclip -selection clipboard -i -t UTF8_STRING", write.Command);
        Assert.Equal(Encoding.UTF8.GetBytes("来自其他设备"), write.Input);
        events.AssertQuiet(400);
        var current = await backend.ReadAsync();
        Assert.Equal("来自其他设备", current?.Text);

        // 密码管理器复制的密码照常同步；文件只提示一次
        runner.UserCopy(FakeClipboardRunner.Offer("UTF8_STRING", "p@ss"), FakeClipboardRunner.Offer("x-kde-passwordManagerHint", "secret"));
        Assert.Equal("p@ss", Assert.IsType<ClipboardContent>(events.Next()).Text);
        events.AssertQuiet();
        runner.UserCopy(FakeClipboardRunner.Offer("x-special/gnome-copied-files", "copy\nfile:///tmp/a"), FakeClipboardRunner.Offer("UTF8_STRING", "/tmp/a"));
        Assert.Equal(ClipboardMessages.Files, events.Next());

        // 图片
        var png = PngCodec.Encode(new byte[3 * 2 * 4], 3, 2);
        runner.UserCopy(("image/png", png), FakeClipboardRunner.Offer("image/bmp", "BM"));
        Assert.Equal(png, Assert.IsType<ClipboardContent>(events.Next()).Png);
        var png2 = PngCodec.Encode(Enumerable.Repeat((byte)200, 5 * 5 * 4).ToArray(), 5, 5);
        await backend.WriteImageAsync(png2);
        Assert.Equal("/usr/bin/xclip -selection clipboard -i -t image/png", runner.Writes.Last().Command);
        events.AssertQuiet(400);

        // 再次复制同样的文字（与当前内容不同）照常发送
        runner.UserCopyText("hello 世界");
        Assert.Equal("hello 世界", Assert.IsType<ClipboardContent>(events.Next()).Text);
    }

    [Fact]
    public void X11_CopyBetweenTargetsAndContentRead_IsNotSyncedAsText()
    {
        var runner = new FakeClipboardRunner();
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.X11, ":0"), XclipTools);
        using var events = new Events(backend);
        backend.Start();
        runner.UserCopyText("hello");
        Assert.Equal("hello", Assert.IsType<ClipboardContent>(events.Next()).Text);

        // 插件读完 TARGETS（还是文字）、正要读内容时，用户在文件管理器里复制了文件（附带路径文字）
        int armed = 1;
        runner.Override = cmd =>
        {
            // 读文字内容的那次调用（不是 TARGETS）
            if (cmd.Arguments.Contains("-o") && cmd.Arguments[^1] != LinuxClipboardFormats.Targets && Interlocked.Exchange(ref armed, 0) == 1)
            {
                runner.UserCopy(FakeClipboardRunner.Offer("x-special/gnome-copied-files", "copy\nfile:///tmp/a"),
                    FakeClipboardRunner.Offer("UTF8_STRING", "/tmp/a"), FakeClipboardRunner.Offer("text/plain;charset=utf-8", "/tmp/a"));
            }
            return null;
        };
        // 路径文字不能当作复制的文字同步出去，只提示“暂不支持同步文件”
        Assert.Equal(ClipboardMessages.Files, events.Next());
        events.AssertQuiet();
    }

    [Fact]
    public async Task X11_UsesTimestamp_ToAvoidRereadingImages_ButRereadsText()
    {
        var runner = new FakeClipboardRunner();
        var png = PngCodec.Encode(new byte[8 * 8 * 4], 8, 8);
        runner.UserCopy(("image/png", png));
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.X11, ":0"), XclipTools);
        using var events = new Events(backend);
        backend.Start();
        await Task.Delay(300);
        // 图片只在启动时读取一次，之后每次轮询只查 TARGETS 与 TIMESTAMP
        Assert.Equal(1, runner.Count("-o -t image/png"));
        Assert.True(runner.Count("-o -t TIMESTAMP") > 3);

        // 文字每次轮询直接读取（不依赖所有者更新时间戳），首选 text/plain;charset=utf-8
        runner.UserCopyText("abc");
        Assert.Equal("abc", Assert.IsType<ClipboardContent>(events.Next()).Text);
        int timestamps = runner.Count("-o -t TIMESTAMP");
        await Task.Delay(300);
        Assert.True(runner.Count("-o -t 'text/plain;charset=utf-8'") > 3);
        Assert.Equal(0, runner.Count("-o -t UTF8_STRING"));
        Assert.Equal(timestamps, runner.Count("-o -t TIMESTAMP"));
        events.AssertQuiet(50);
    }

    [Fact]
    public async Task Wayland_WatchMode_IsEventDriven()
    {
        var runner = new FakeClipboardRunner();
        runner.UserCopyText("before");
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.Wayland, null), WlTools);
        using var events = new Events(backend);
        backend.Start();
        Assert.True(backend.IsRunning);
        Assert.Equal(LinuxClipboardMode.WlClipboard, backend.Mode);
        Assert.True(backend.Capabilities.EventDriven);
        Assert.Contains(runner.Log, l => l == "/usr/bin/wl-paste --watch sh -c '" + LinuxClipboardCommands.WatchScript.Replace("'", "'\\''") + "'");
        events.AssertQuiet(150);

        // 没有通知时不轮询
        int lists = runner.Count("--list-types");
        await Task.Delay(300);
        Assert.Equal(lists, runner.Count("--list-types"));

        runner.UserCopyText("wayland text");
        Assert.Equal("wayland text", Assert.IsType<ClipboardContent>(events.Next()).Text);

        await backend.WriteTextAsync("peer text");
        Assert.Equal("/usr/bin/wl-copy --type 'text/plain;charset=utf-8'", runner.Writes.Last().Command);
        events.AssertQuiet(400);

        var png = PngCodec.Encode(new byte[2 * 2 * 4], 2, 2);
        runner.UserCopy(("image/png", png));
        Assert.Equal(png, Assert.IsType<ClipboardContent>(events.Next()).Png);
    }

    [Fact]
    public async Task Wayland_WithoutDataControl_FallsBackToXclipThroughXWayland()
    {
        var runner = new FakeClipboardRunner { WatchSupported = false };
        var tools = new LinuxClipboardTools("/usr/bin/wl-paste", "/usr/bin/wl-copy", "/usr/bin/xclip", null);
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.Wayland, ":0"), tools);
        using var events = new Events(backend);
        backend.Start();
        Assert.True(backend.IsRunning);
        Assert.Equal(LinuxClipboardMode.Xclip, backend.Mode);
        Assert.Equal(LinuxClipboardPlanner.XclipXWaylandName, backend.Capabilities.BackendName);
        Assert.Contains("XWayland", backend.Capabilities.Notice);
        Assert.Null(backend.Capabilities.Problem);

        runner.UserCopyText("via xwayland");
        Assert.Equal("via xwayland", Assert.IsType<ClipboardContent>(events.Next()).Text);
        await backend.WriteTextAsync("x");
        Assert.StartsWith("/usr/bin/xclip ", runner.Writes.Last().Command);
    }

    [Fact]
    public async Task Wayland_WithoutDataControlOrFallback_CanOnlyWrite()
    {
        var runner = new FakeClipboardRunner { WatchSupported = false };
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.Wayland, null), WlTools);
        backend.Start();
        Assert.False(backend.IsRunning);
        Assert.False(backend.Capabilities.CanMonitor);
        Assert.True(backend.Capabilities.CanWrite);
        var alert = Assert.Single(backend.Capabilities.GetAlerts());
        Assert.Equal(("无法监听本机复制", ClipboardAlert.SeverityWarning), (alert.Title, alert.Severity));

        await backend.WriteTextAsync("仍可写入");
        Assert.StartsWith("/usr/bin/wl-copy ", runner.Writes.Last().Command);
        await Assert.ThrowsAsync<InvalidOperationException>(backend.ReadAsync);
    }

    [Fact]
    public async Task Xsel_SyncsTextOnly()
    {
        var runner = new FakeClipboardRunner();
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.X11, ":0"), new LinuxClipboardTools(null, null, null, "/usr/bin/xsel"));
        using var events = new Events(backend);
        backend.Start();
        Assert.True(backend.IsRunning);
        Assert.False(backend.Capabilities.SupportsImages);
        Assert.NotNull(backend.Capabilities.Notice);

        runner.UserCopyText("xsel text");
        Assert.Equal("xsel text", Assert.IsType<ClipboardContent>(events.Next()).Text);
        await backend.WriteTextAsync("written");
        Assert.Equal("/usr/bin/xsel --clipboard --input", runner.Writes.Last().Command);
        events.AssertQuiet(300);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => backend.WriteImageAsync(PngCodec.Encode(new byte[4], 1, 1)));
        Assert.Contains("xclip", ex.Message);
    }

    [Fact]
    public void OversizedAndUnresponsiveContent_IsHandled()
    {
        var runner = new FakeClipboardRunner();
        using var backend = Create(runner, new LinuxClipboardSession(LinuxDisplayServer.X11, ":0"), XclipTools);
        using var events = new Events(backend);
        backend.Start();

        runner.UserCopy(("UTF8_STRING", new byte[ClipProtocol.MaxClipBytes + 1]));
        Assert.Equal(ClipboardMessages.TextTooLarge, events.Next());
        events.AssertQuiet();

        // 所有者暂时无响应：不报告，稍后重试，恢复后照常读取（连续失败 10 次才放弃）
        int failures = 0;
        runner.Override = c =>
            c.Arguments.Contains("-o") && c.Arguments[^1] is not ("TARGETS" or "TIMESTAMP") && Interlocked.Increment(ref failures) <= 3
                ? new CommandResult(-1, [], string.Empty) { TimedOut = true }
                : null;
        runner.UserCopyText("later");
        Assert.Equal("later", Assert.IsType<ClipboardContent>(events.Next()).Text);
        Assert.True(Volatile.Read(ref failures) >= 4);
        events.AssertQuiet();
    }
}

// ---------------- 工作线程基类与命令运行器 ----------------

public class ClipboardShareBackendInfrastructureTests
{
    private sealed class ScriptedBackend(bool failInit) : PollingClipboardBackend(new ClipboardCapabilities { BackendName = "test", CanMonitor = true, CanWrite = true }, 10)
    {
        public int WorkerThreadId;
        public int Polls;
        public readonly ConcurrentBag<int> WriteThreads = new();

        protected override void Initialize()
        {
            WorkerThreadId = Environment.CurrentManagedThreadId;
            if (failInit) throw new IOException("模拟失败");
            Monitoring = true;
        }

        protected override void Poll()
        {
            if (Interlocked.Increment(ref Polls) == 3) RaiseCopied(new ClipboardContent("poll 3", null, null));
            if (Polls == 4) throw new IOException("单次失败不影响之后的轮询");
        }

        protected override ClipboardContent? ReadCurrent() => new("current", null, null);

        protected override void WriteTextCore(string text)
        {
            WriteThreads.Add(Environment.CurrentManagedThreadId);
            if (text == "boom") throw new IOException("写入失败");
        }

        protected override void WriteImageCore(byte[] png) => WriteThreads.Add(Environment.CurrentManagedThreadId);
    }

    [Fact]
    public async Task Worker_SerializesAccess_RaisesEventsOnThreadPool_AndSurvivesPollErrors()
    {
        using var backend = new ScriptedBackend(failInit: false);
        var copied = new TaskCompletionSource<(ClipboardContent, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Copied += c => copied.TrySetResult((c, Thread.CurrentThread.IsThreadPoolThread));
        backend.Start();
        Assert.True(backend.IsRunning);

        var (content, onPool) = await copied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("poll 3", content.Text);
        Assert.True(onPool);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => backend.WriteTextAsync($"t{i}")));
        await backend.WriteImageAsync([1, 2, 3]);
        Assert.All(backend.WriteThreads, id => Assert.Equal(backend.WorkerThreadId, id));
        Assert.Equal("current", (await backend.ReadAsync())?.Text);
        var ex = await Assert.ThrowsAsync<IOException>(() => backend.WriteTextAsync("boom"));
        Assert.Equal("写入失败", ex.Message);

        int polls = backend.Polls;
        await Task.Delay(100);
        Assert.True(backend.Polls > polls); // 第 4 次轮询抛出异常后继续

        backend.Dispose();
        Assert.False(backend.IsRunning);
        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.WriteTextAsync("after dispose"));
    }

    [Fact]
    public async Task InitializeFailure_IsReported_WithoutThrowing()
    {
        using var backend = new ScriptedBackend(failInit: true);
        backend.Start();
        Assert.False(backend.IsRunning);
        Assert.False(backend.Capabilities.CanWrite);
        Assert.Contains("模拟失败", backend.Capabilities.Problem);
        await Task.Delay(50);
        Assert.Equal(0, backend.Polls);
    }

    private static (string File, string[] Prefix) Shell => OperatingSystem.IsWindows() ? ("cmd.exe", ["/c"]) : ("/bin/sh", ["-c"]);

    private static ClipboardCommand ShellCommand(string script)
    {
        var (file, prefix) = Shell;
        return new ClipboardCommand(file, [.. prefix, script]);
    }

    [Fact]
    public void ProcessRunner_ReadsOutput_EnforcesLimitAndTimeout()
    {
        var runner = ProcessCommandRunner.Instance;
        var ok = runner.Run(ShellCommand("echo hello"), 10_000, 1024);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal("hello", Encoding.UTF8.GetString(ok.Output).Trim());

        var big = runner.Run(ShellCommand("echo 0123456789abcdef"), 10_000, 4);
        Assert.True(big.OutputTooLarge);
        Assert.False(big.Success);

        var failed = runner.Run(ShellCommand("exit 3"), 10_000, 1024);
        Assert.Equal(3, failed.ExitCode);
        Assert.Contains("3", failed.Describe("tool"));

        var watch = Stopwatch.StartNew();
        var slow = runner.Run(ShellCommand(OperatingSystem.IsWindows() ? "ping -n 6 127.0.0.1 > nul" : "sleep 5"), 300, 1024);
        Assert.True(slow.TimedOut);
        Assert.True(watch.ElapsedMilliseconds < 4_000);
        Assert.Equal("tool 未响应", slow.Describe("tool"));

        Assert.ThrowsAny<Exception>(() => runner.Run(new ClipboardCommand("et-clipboard-no-such-tool", []), 1_000, 16));
    }

    [Fact]
    public void ProcessRunner_WritesInput_AndReportsExitCode()
    {
        var runner = ProcessCommandRunner.Instance;
        var input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("剪贴板内容\n", 50_000)));
        var ok = runner.RunWithInput(ShellCommand(OperatingSystem.IsWindows() ? "more > nul" : "cat > /dev/null"), input, 10_000);
        Assert.True(ok.Success, ok.Error);

        var failed = runner.RunWithInput(ShellCommand(OperatingSystem.IsWindows() ? "echo bad 1>&2 & exit 2" : "echo bad >&2; exit 2"), input, 10_000);
        Assert.Equal(2, failed.ExitCode);
        Assert.Contains("bad", failed.Error);
    }

    [Fact]
    public void ProcessRunner_Watch_ReportsLinesAndExit()
    {
        var lines = 0;
        using var exited = new ManualResetEventSlim();
        using var watch = ProcessCommandRunner.Instance.StartWatch(
            ShellCommand(OperatingSystem.IsWindows() ? "echo one & echo two & echo oops 1>&2" : "echo one; echo two; echo oops >&2"),
            () => Interlocked.Increment(ref lines),
            exited.Set);
        Assert.True(exited.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(watch.HasExited);
        Assert.Contains("oops", watch.ErrorText);
        SpinWait.SpinUntil(() => Volatile.Read(ref lines) >= 2, TimeSpan.FromSeconds(2));
        Assert.Equal(2, Volatile.Read(ref lines));
    }
}
