using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Windows;
using ScreenShare.Streaming;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>
/// 本机真实链路探测（只在设置 <c>EASYTIER_REAL_SHARE_PROBE=1</c> 时运行）：真实采集 + 编码的共享端经 127.0.0.1 推流给观看端，
/// 统计观看端收到的帧，用来区分“软件本身出不了画面”和“网络问题”。
/// </summary>
public class ScreenShareRealProbeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealWindowsSharer_DeliversFramesOverLoopback()
    {
        if (Environment.GetEnvironmentVariable("EASYTIER_REAL_SHARE_PROBE") != "1" || !OperatingSystem.IsWindows()) return;

        var platform = new WindowsScreenSharePlatform();
        var caps = platform.GetCapabilities();
        output.WriteLine($"能力：共享屏幕 {caps.CanShareScreen}，编码 [{string.Join(",", caps.EncodeCodecs)}]，软件编码 [{string.Join(",", caps.SoftwareEncodeCodecs)}]");
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false, CaptureSource = "fullscreen" }, platform, controlPort: 0)
        {
            EncodeCodecs = caps.EncodeCodecs,
            SoftwareEncodeCodecs = caps.SoftwareEncodeCodecs
        };
        server.Start(["127.0.0.1"]);

        var viewer = new CountingViewer();
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { BufferSeconds = 0 };
        await client.ConnectAsync("127.0.0.1", server.BoundControlPort!.Value, "127.0.0.1", "probe");
        output.WriteLine($"握手完成：{client.StreamCodec}");

        await Task.Delay(TimeSpan.FromSeconds(6));
        output.WriteLine($"6 秒内：送进解码器 {viewer.Frames} 帧，其中关键帧 {viewer.KeyFrames}；状态：{client.RemoteLabel}");
        Assert.True(viewer.Frames > 0, $"观看端没有收到任何完整帧：{client.RemoteLabel}");
    }

    /// <summary>
    /// 观看组网里的真实节点（只在设置 <c>EASYTIER_REMOTE_PROBE=目标IP</c> 与 <c>EASYTIER_REMOTE_BIND=本机组网IP</c> 时运行），
    /// 日志写到 <c>EASYTIER_REMOTE_LOG</c> 目录（screen-share.log）。
    /// </summary>
    [Fact]
    public async Task RemotePeer_Probe()
    {
        if (Environment.GetEnvironmentVariable("EASYTIER_REMOTE_PROBE") is not { Length: > 0 } target) return;
        string bind = Environment.GetEnvironmentVariable("EASYTIER_REMOTE_BIND")!;
        if (Environment.GetEnvironmentVariable("EASYTIER_REMOTE_LOG") is { Length: > 0 } logDir) ShareLog.Init(logDir);

        var viewer = new CountingViewer { AllCodecs = true };
        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { HintsInViewport = true, BufferSeconds = 0 };
        await client.ConnectAsync(target, ScreenShareServer.ControlPort, bind, "probe");
        output.WriteLine($"握手完成：{client.StreamCodec}，{client.RemoteLabel}");
        for (int i = 1; i <= 12; i++)
        {
            await Task.Delay(1000);
            output.WriteLine($"{i,2}s 帧 {viewer.Frames}（关键帧 {viewer.KeyFrames}） 中间提示：{client.CenterMessage?.Replace('\n', ' ')}");
        }
    }

    /// <summary>同上，但用真实的 Windows 观看端（D3D11 渲染窗口 + Media Foundation 解码），挂在一个顶层窗口里。</summary>
    [Fact]
    public async Task RemotePeer_RealViewerProbe()
    {
        if (Environment.GetEnvironmentVariable("EASYTIER_REMOTE_PROBE") is not { Length: > 0 } target || !OperatingSystem.IsWindows()) return;
        string bind = Environment.GetEnvironmentVariable("EASYTIER_REMOTE_BIND")!;
        if (Environment.GetEnvironmentVariable("EASYTIER_REMOTE_LOG") is { Length: > 0 } logDir) ShareLog.Init(logDir);

        IntPtr top = CreateWindowExW(0, "STATIC", "probe", 0x10CF0000 /* WS_OVERLAPPEDWINDOW | WS_VISIBLE */, 50, 50, 1300, 760, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        output.WriteLine($"顶层窗口 0x{top:X}");
        var renderer = new EmbeddedD3D11Renderer(top, 1280, 720, initialVisible: true);
        using var viewer = new WindowsVideoViewer(renderer);
        output.WriteLine($"D3D11 设备 {renderer.HasDevice}；硬解 H.265 {viewer.SupportsHardwareDecoding(VideoCodec.Hevc)} / H.264 {viewer.SupportsHardwareDecoding(VideoCodec.H264)}；可解码 H.265 {viewer.SupportsDecoding(VideoCodec.Hevc)} / H.264 {viewer.SupportsDecoding(VideoCodec.H264)}");

        await using var client = new ScreenShareClient(viewer, new NullAudioPlayer()) { HintsInViewport = true, BufferSeconds = 0 };
        await client.ConnectAsync(target, ScreenShareServer.ControlPort, bind, "probe-real");
        output.WriteLine($"握手完成：{client.StreamCodec}");
        for (int i = 1; i <= 8; i++)
        {
            await Task.Delay(1000);
            output.WriteLine($"{i,2}s {client.RemoteLabel} · 中间提示：{client.CenterMessage?.Replace('\n', ' ')}");
        }
        // 截取窗口内容（PW_RENDERFULLCONTENT 包含 D3D 翻转模型画面），统计像素是否有内容
        var (distinct, bright) = SampleWindow(top);
        output.WriteLine($"窗口截图：不同颜色约 {distinct} 种，非黑像素 {bright}%");
        DestroyWindow(top);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    private static (int Distinct, int BrightPercent) SampleWindow(IntPtr hwnd)
    {
        GetClientRect(hwnd, out var rc);
        int w = Math.Max(1, rc.Right), h = Math.Max(1, rc.Bottom);
        IntPtr wdc = GetDC(hwnd), mdc = CreateCompatibleDC(wdc), bmp = CreateCompatibleBitmap(wdc, w, h);
        SelectObject(mdc, bmp);
        PrintWindow(hwnd, mdc, 3); // PW_CLIENTONLY | PW_RENDERFULLCONTENT
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var px = new byte[w * h * 4];
        GetDIBits(mdc, bmp, 0, (uint)h, px, ref bi, 0);
        DeleteObject(bmp); DeleteDC(mdc); ReleaseDC(hwnd, wdc);
        var colors = new HashSet<int>();
        int bright = 0, n = 0;
        for (int i = 0; i < px.Length; i += 4 * 97)
        {
            n++;
            colors.Add((px[i] >> 4) | ((px[i + 1] >> 4) << 4) | ((px[i + 2] >> 4) << 8));
            if (px[i] + px[i + 1] + px[i + 2] > 60) bright++;
        }
        return (colors.Count, n == 0 ? 0 : bright * 100 / n);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);

    private sealed class CountingViewer : IVideoViewer
    {
        private int _frames;
        private int _keyFrames;
        public int Frames => Volatile.Read(ref _frames);
        public int KeyFrames => Volatile.Read(ref _keyFrames);
        public bool ControlEnabled { get; set; }
        public event Action<double, double, uint, int>? MouseEvent { add { } remove { } }
        public event Action<ushort, bool, bool>? KeyEvent { add { } remove { } }
        public event Action? ControlEscapePressed { add { } remove { } }
        public event Action? DoubleClicked { add { } remove { } }
        public void Resize(int width, int height, bool visible) { }
        public void SetCursorShape(RemoteCursorShape shape) { }
        public void UpdateCursor(RemoteCursorState? state) { }
        public void ResetCursor() { }
        public bool SupportsHardwareDecoding() => false;
        public IVideoDecoder? CreateDecoder(int width, int height) => CreateDecoder(VideoCodec.H264, width, height);
        public bool SupportsHardwareDecoding(VideoCodec codec) => AllCodecs;
        public bool AllCodecs { get; init; }
        public bool SupportsDecoding(VideoCodec codec) => AllCodecs || codec == VideoCodec.H264;
        public IVideoDecoder? CreateDecoder(VideoCodec codec, int width, int height) => new Decoder(this, codec);
        public void Dispose() { }

        private sealed class Decoder(CountingViewer owner, VideoCodec codec) : IVideoDecoder
        {
            public bool IsSoftware => !owner.AllCodecs;
            public bool IsFaulted => false;

            public int Decode(byte[] annexB, long ptsHns)
            {
                Interlocked.Increment(ref owner._frames);
                if (VideoCodecs.ContainsKeyFrame(codec, annexB)) Interlocked.Increment(ref owner._keyFrames);
                return 1;
            }

            public void Dispose() { }
        }
    }
}
