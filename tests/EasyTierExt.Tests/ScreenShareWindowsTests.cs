#if WINDOWS
using System.Runtime.InteropServices;
using ScreenShare.Platform;
using ScreenShare.Platform.Windows;
using ScreenShare.Streaming;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>Windows 光标位图换算：纯函数（AND / XOR 掩码、alpha）与真实系统光标（LoadCursor + GetIconInfo / GetDIBits，对照 GDI 的绘制结果）。</summary>
public class WindowsCursorBitmapTests(ITestOutputHelper output)
{
    private static readonly byte[] Set = [255, 255, 255, 0];
    private static readonly byte[] Clear = [0, 0, 0, 0];

    [Fact]
    public void Convert_AlphaCursor_KeepsStraightAlpha_AndClearsFullyTransparentColor()
    {
        byte[] color = [10, 20, 30, 128, 50, 60, 70, 0, 1, 2, 3, 255];
        byte[] mask = [.. Set, .. Set, .. Clear];

        var image = WindowsCursorBitmaps.Convert(3, 1, 1, 0, color, mask);

        Assert.NotNull(image);
        Assert.Equal((3, 1, 1, 0), (image!.Width, image.Height, image.HotspotX, image.HotspotY));
        Assert.Equal([10, 20, 30, 128, 0, 0, 0, 0, 1, 2, 3, 255], image.Bgra);
    }

    [Fact]
    public void Convert_ColorCursorWithoutAlpha_UsesAndMask_AndOutlinesInvertedPixels()
    {
        // 3×3：左上角不透明颜色，中心为反色像素（AND = 1 且颜色非 0），其余透明
        var color = new byte[9 * 4];
        var mask = new byte[9 * 4];
        for (int i = 0; i < 9; i++) Set.CopyTo(mask, i * 4);
        Clear.CopyTo(mask, 0);
        color[0] = 1; color[1] = 2; color[2] = 3;
        color[4 * 4] = 255; color[4 * 4 + 1] = 255; color[4 * 4 + 2] = 255;

        var image = WindowsCursorBitmaps.Convert(3, 3, 0, 0, color, mask)!;

        Assert.Equal([1, 2, 3, 255], Pixel(image, 0, 0));
        Assert.Equal([0, 0, 0, 255], Pixel(image, 1, 1)); // 反色 → 黑
        // 中心周围原本透明的 7 个像素加白边；左上角本来不透明，保持原色
        foreach (var (x, y) in new[] { (1, 0), (2, 0), (0, 1), (2, 1), (0, 2), (1, 2), (2, 2) })
        {
            Assert.Equal([255, 255, 255, 255], Pixel(image, x, y));
        }
    }

    [Fact]
    public void Convert_MonochromeCursor_FollowsAndXorTruthTable()
    {
        // 单色：上半 AND、下半 XOR。(0,0) 黑、(0,1) 白、(1,0) 透明、(1,1) 反色（黑 + 白边）
        int[] and = [0, 0, 1, 1, 1, 1];
        int[] xor = [0, 1, 0, 0, 0, 1];
        var mask = new byte[12 * 4];
        for (int i = 0; i < 6; i++)
        {
            (and[i] == 1 ? Set : Clear).CopyTo(mask, i * 4);
            (xor[i] == 1 ? Set : Clear).CopyTo(mask, (6 + i) * 4);
        }

        var image = WindowsCursorBitmaps.Convert(6, 1, 5, 0, [], mask)!;

        Assert.Equal([0, 0, 0, 255], Pixel(image, 0, 0));
        Assert.Equal([255, 255, 255, 255], Pixel(image, 1, 0));
        Assert.Equal([0, 0, 0, 0], Pixel(image, 2, 0));
        Assert.Equal([0, 0, 0, 0], Pixel(image, 3, 0));
        Assert.Equal([255, 255, 255, 255], Pixel(image, 4, 0)); // 反色像素旁的白边
        Assert.Equal([0, 0, 0, 255], Pixel(image, 5, 0));
        Assert.Equal(5, image.HotspotX);
    }

    [Fact]
    public void Convert_RejectsInvalidInput_AndClampsHotspot()
    {
        Assert.Null(WindowsCursorBitmaps.Convert(0, 1, 0, 0, new byte[4], new byte[4]));
        Assert.Null(WindowsCursorBitmaps.Convert(2, 2, 0, 0, new byte[8], new byte[16]));   // 颜色不足
        Assert.Null(WindowsCursorBitmaps.Convert(2, 2, 0, 0, new byte[16], new byte[8]));   // 掩码不足
        Assert.Null(WindowsCursorBitmaps.Convert(2, 2, 0, 0, [], new byte[16]));             // 单色需要 2 倍高的掩码
        var image = WindowsCursorBitmaps.Convert(2, 2, 5, -3, new byte[16], new byte[16])!;
        Assert.Equal((1, 0), (image.HotspotX, image.HotspotY));
    }

    [Fact]
    public void BuildAndMask_IsWordAligned_MostSignificantBitFirst()
    {
        Assert.Equal(2, WindowsCursorBitmaps.MaskStride(1));
        Assert.Equal(2, WindowsCursorBitmaps.MaskStride(16));
        Assert.Equal(4, WindowsCursorBitmaps.MaskStride(17));

        var bgra = new byte[17 * 2 * 4];
        for (int i = 0; i < 34; i++) bgra[i * 4 + 3] = 255;
        bgra[0 * 4 + 3] = 0;          // (0,0) 透明
        bgra[16 * 4 + 3] = 100;       // (16,0) 半透明（< 128 按透明）
        bgra[(17 + 9) * 4 + 3] = 127; // (9,1)

        var mask = WindowsCursorBitmaps.BuildAndMask(bgra, 17, 2);

        Assert.Equal(8, mask.Length);
        Assert.Equal([0x80, 0x00, 0x80, 0x00, 0x00, 0x40, 0x00, 0x00], mask);
        Assert.Throws<ArgumentException>(() => WindowsCursorBitmaps.BuildAndMask(new byte[4], 2, 2));
    }

    [Fact]
    public void FallbackArrow_IsClassicArrowWithTipHotspot()
    {
        var arrow = WindowsCursorBitmaps.FallbackArrow();
        Assert.Equal((12, 19, 0, 0), (arrow.Width, arrow.Height, arrow.HotspotX, arrow.HotspotY));
        Assert.Equal([0, 0, 0, 255], Pixel(arrow, 0, 0));
        Assert.Equal([255, 255, 255, 255], Pixel(arrow, 1, 2));
        Assert.Equal([0, 0, 0, 0], Pixel(arrow, 11, 0));
        Assert.True(CursorBitmaps.IsValid(arrow));
    }

    [Theory]
    [InlineData(Win32Cursors.IDC_ARROW, "IDC_ARROW")]
    [InlineData(Win32Cursors.IDC_IBEAM, "IDC_IBEAM")]
    [InlineData(Win32Cursors.IDC_SIZEWE, "IDC_SIZEWE")]
    [InlineData(Win32Cursors.IDC_SIZENS, "IDC_SIZENS")]
    [InlineData(Win32Cursors.IDC_SIZEALL, "IDC_SIZEALL")]
    [InlineData(Win32Cursors.IDC_HAND, "IDC_HAND")]
    [InlineData(Win32Cursors.IDC_CROSS, "IDC_CROSS")]
    [InlineData(Win32Cursors.IDC_WAIT, "IDC_WAIT")]
    [InlineData(Win32Cursors.IDC_NO, "IDC_NO")]
    public void SystemCursor_ConvertsToBgra_MatchingWhatGdiDraws(int id, string name)
    {
        IntPtr handle = Win32Cursors.LoadSystemCursor(id);
        Assert.NotEqual(IntPtr.Zero, handle);

        var shape = Win32Cursors.ReadShape(handle);

        Assert.NotNull(shape);
        Assert.InRange(shape!.Width, 1, 256);
        Assert.InRange(shape.Height, 1, 256);
        Assert.InRange(shape.HotspotX, 0, shape.Width - 1);
        Assert.InRange(shape.HotspotY, 0, shape.Height - 1);
        Assert.Equal(shape.Width * shape.Height * 4, shape.Bgra.Length);
        Assert.Contains(Enumerable.Range(0, shape.Width * shape.Height), i => shape.Bgra[i * 4 + 3] == 255);
        Assert.Contains(Enumerable.Range(0, shape.Width * shape.Height), i => shape.Bgra[i * 4 + 3] == 0);

        // 以 GDI 在黑 / 白背景上的绘制结果为准：反色像素必须是黑色，其余像素的 alpha 与（非预乘）颜色要一致
        var stats = GdiRendering.Compare(handle, shape);
        output.WriteLine($"{name}: {shape.Width}x{shape.Height} 热点 ({shape.HotspotX},{shape.HotspotY})，半透明 {stats.Partial}、反色 {stats.Inverted}、白边 {stats.Outline} 像素");
    }

    [Fact]
    public void CreateCursor_RoundTripsThroughGetIconInfo_AndDrawsWithStraightAlpha()
    {
        const int size = 24;
        var bgra = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                byte[] px = (x < 12, y < 12) switch
                {
                    (true, true) => [0, 0, 255, 255],     // 不透明红
                    (false, true) => [0, 255, 0, 128],    // 半透明绿
                    (true, false) => [255, 128, 0, 64],   // 四分之一透明的蓝
                    _ => [0, 0, 0, 0]
                };
                px.CopyTo(bgra, (y * size + x) * 4);
            }
        }

        IntPtr handle = Win32Cursors.CreateCursor(bgra, size, size, 3, 5);
        Assert.NotEqual(IntPtr.Zero, handle);
        try
        {
            var back = Win32Cursors.ReadShape(handle);
            Assert.NotNull(back);
            Assert.Equal((size, size, 3, 5), (back!.Width, back.Height, back.HotspotX, back.HotspotY));
            for (int i = 0; i < size * size; i++)
            {
                Assert.Equal(bgra[i * 4 + 3], back.Bgra[i * 4 + 3]);
                if (bgra[i * 4 + 3] == 0) continue;
                for (int c = 0; c < 3; c++) Assert.InRange((int)back.Bgra[i * 4 + c], bgra[i * 4 + c] - 1, bgra[i * 4 + c] + 1);
            }

            // CreateIconIndirect 按非预乘 alpha 解释我们给的数据：GDI 合成结果与非预乘的期望一致
            var stats = GdiRendering.Compare(handle, new CursorShapeImage(size, size, 3, 5, bgra));
            Assert.True(stats.Partial >= 288, "测试图案应包含半透明像素");
            Assert.Equal(0, stats.Inverted);
        }
        finally
        {
            Win32Cursors.Destroy(handle);
        }
        Assert.Equal(IntPtr.Zero, Win32Cursors.CreateCursor(bgra, 0, size, 0, 0));
        Assert.Equal(IntPtr.Zero, Win32Cursors.CreateCursor(new byte[4], size, size, 0, 0));
        Assert.Null(Win32Cursors.ReadShape(IntPtr.Zero));
    }

    private static byte[] Pixel(CursorShapeImage image, int x, int y) => image.Bgra.AsSpan((y * image.Width + x) * 4, 4).ToArray();
}

public class WindowsRemoteControlNoticeTests
{
    [Theory]
    [InlineData(0x0100, 0x0101)]
    [InlineData(0x0104, 0x0105)]
    public void EscapeHold_RequiresOneContinuousSecondAndIgnoresRepeat(int down, int up)
    {
        var hold = new WindowsRemoteControlNotice.EscapeHold();
        Assert.False(hold.HandleKey(0, (nuint)down, 0x1B, 0, 100));
        Assert.False(hold.HandleKey(0, (nuint)up, 0x1B, 0, 250));
        Assert.False(hold.HasElapsed(1200));

        Assert.False(hold.HandleKey(0, (nuint)down, 0x1B, 0, 2000));
        Assert.False(hold.HandleKey(0, (nuint)down, 0x1B, 0, 2400));
        Assert.False(hold.HasElapsed(2999));
        Assert.True(hold.HasElapsed(3000));
        Assert.True(hold.HandleKey(0, (nuint)up, 0x1B, 0, 3001));
        Assert.False(hold.HasElapsed(4000));
    }

    [Theory]
    [InlineData(0x10)]
    [InlineData(0x02)]
    public void EscapeHold_InjectedEventsNeitherStartNorInterruptPhysicalHold(int injectedFlag)
    {
        var hold = new WindowsRemoteControlNotice.EscapeHold();
        Assert.False(hold.HandleKey(0, 0x0100, 0x1B, (uint)injectedFlag, 100));
        Assert.False(hold.HandleKey(-1, 0x0100, 0x1B, 0, 200));
        Assert.False(hold.HandleKey(0, 0x0100, 0x41, 0, 220));
        Assert.False(hold.HasElapsed(1300));

        Assert.False(hold.HandleKey(0, 0x0100, 0x1B, 0, 2000));
        Assert.False(hold.HandleKey(0, 0x0101, 0x1B, (uint)injectedFlag, 2400));
        Assert.True(hold.HasElapsed(3000));
    }
}

/// <summary>光标几何：采集源坐标（与远控注入互逆）、观看端 letterbox 画面内的光标位置与尺寸、主控时系统光标的选择。</summary>
public class WindowsCursorGeometryTests(ITestOutputHelper output)
{
    [Fact]
    public void SourceCoordinates_AreInverseOfInjectorMapping()
    {
        // 第二块显示器 2560×1440 在主屏右侧；光标在其中心
        var bounds = new ScreenRect(1920, 0, 2560, 1440);
        var desktop = new ScreenRect(0, 0, 4480, 1440);
        Assert.Equal((0.5, 0.5), WindowsCaptureGeometry.ToSourceCoordinates(3200, 720, bounds));
        Assert.Equal((3200.0, 720.0), WindowsCaptureGeometry.ToScreenCoordinates(0.5, 0.5, bounds));

        var (absX, absY) = WindowsCaptureGeometry.ToVirtualDeskAbsolute(0.5, 0.5, bounds, desktop);
        Assert.InRange(absX / 65535.0 * desktop.Width, 3199, 3201);
        Assert.InRange(absY / 65535.0 * desktop.Height, 719, 721);

        // 虚拟桌面原点为负（副屏在左侧）
        var left = new ScreenRect(-1920, 0, 1920, 1080);
        var negDesktop = new ScreenRect(-1920, 0, 3840, 1080);
        Assert.Equal((0.5, 0.5), WindowsCaptureGeometry.ToSourceCoordinates(-960, 540, left));
        (absX, _) = WindowsCaptureGeometry.ToVirtualDeskAbsolute(0.5, 0.5, left, negDesktop);
        Assert.InRange(absX, 16380, 16387);

        // 区域外不截断（服务端据此判为不可见）；注入端截断到虚拟桌面内
        var (outX, outY) = WindowsCaptureGeometry.ToSourceCoordinates(100, -20, bounds);
        Assert.True(outX < 0 && outY < 0);
        Assert.Equal((0, 0), WindowsCaptureGeometry.ToVirtualDeskAbsolute(-5, -5, bounds, desktop));
        Assert.False(CursorGeometry.IsInsideSource(outX, outY));
    }

    [Theory]
    [InlineData(0, 0, -1500, 120)]
    [InlineData(0.5, 0.5, -1099, 421)]
    [InlineData(1, 1, -699, 721)]
    public void WindowInput_AddressesOnlyPixelsInsideCurrentFrame(double x, double y, int expectedX, int expectedY)
    {
        var desktop = new ScreenRect(-1920, 0, 4480, 1440);
        var window = new ScreenRect(-1500, 120, 802, 602);
        Assert.True(WindowsRemoteInputInjector.TryMapWindowPoint(x, y, window, desktop, out var point, out var absolute));
        Assert.Equal((expectedX, expectedY), point);
        Assert.Equal(point, (desktop.Left + absolute.X * desktop.Width / 65536, desktop.Top + absolute.Y * desktop.Height / 65536));
    }

    [Theory]
    [InlineData(double.NaN, 0.5)]
    [InlineData(1.01, 0.5)]
    [InlineData(0, 0.5)]
    public void WindowInput_RejectsInvalidOrOffDesktopDestination(double x, double y)
    {
        Assert.False(WindowsRemoteInputInjector.TryMapWindowPoint(x, y,
            new ScreenRect(-40, 90, 640, 480), new ScreenRect(0, 0, 1920, 1080), out _, out _));
    }

    [Fact]
    public void SourceBounds_MonitorFallsBackToPrimary_AndClosedWindowHasNone()
    {
        var closedWindow = new VideoCaptureTarget("window", 0x7FFF0001, 0, "", "wgc");
        Assert.False(WindowsCaptureGeometry.TryGetSourceBounds(closedWindow, out _));

        var monitors = WindowEnumerator.GetCapturableMonitors();
        if (monitors.Count == 0)
        {
            output.WriteLine("跳过：当前会话没有显示器");
            return;
        }
        var primary = monitors[0];
        // 显示器句柄无效时与采集端一样退回主显示器
        Assert.True(WindowsCaptureGeometry.TryGetSourceBounds(new VideoCaptureTarget("fullscreen", 0, 0, "", "wgc"), out var fallback));
        Assert.Equal(new ScreenRect(primary.Left, primary.Top, primary.Width, primary.Height), fallback);
        Assert.True(WindowsCaptureGeometry.TryGetSourceBounds(new VideoCaptureTarget("fullscreen", 0, primary.Id, primary.DeviceName, "dxgi"), out var exact));
        Assert.Equal(fallback, exact);
        var desktop = WindowsCaptureGeometry.GetVirtualScreen();
        Assert.True(desktop.Width >= primary.Width && desktop.Height >= primary.Height);
    }

    [Fact]
    public void CursorSource_SamplesInCaptureCoordinates_AndReadsShapesByHandle()
    {
        var source = new WindowsCursorSource();
        Assert.Null(source.Sample(new VideoCaptureTarget("window", 0x7FFF0001, 0, "", "wgc")));
        Assert.Null(source.GetShape(0));

        // 系统光标句柄可以直接当 ShapeKey：读出的形状被缓存
        long ibeam = Win32Cursors.LoadSystemCursor(Win32Cursors.IDC_IBEAM).ToInt64();
        var first = source.GetShape(ibeam);
        Assert.NotNull(first);
        Assert.Same(first, source.GetShape(ibeam));

        var sample = source.Sample(new VideoCaptureTarget("fullscreen", 0, 0, "", "wgc"));
        if (sample is not { } s)
        {
            output.WriteLine("跳过：当前会话取不到光标（无交互桌面）");
            return;
        }
        Assert.True(double.IsFinite(s.SourceX) && double.IsFinite(s.SourceY));
        output.WriteLine($"光标：可见 {s.Visible}，({s.SourceX:F4}, {s.SourceY:F4})，句柄 0x{s.ShapeKey:X}");
        if (s.Visible)
        {
            Assert.NotEqual(0, s.ShapeKey);
            Assert.True(CursorBitmaps.IsValid(source.GetShape(s.ShapeKey)));
        }
        else
        {
            Assert.Equal(0, s.ShapeKey);
        }
    }

    [Fact]
    public void LetterboxRect_CentersPictureByAspectRatio()
    {
        Assert.Equal(new PictureRect(0, 75, 800, 450), ViewerCursorGeometry.ComputeLetterboxRect(800, 600, 1920, 1080));
        var pillar = ViewerCursorGeometry.ComputeLetterboxRect(1000, 400, 1920, 1080);
        Assert.Equal(0, pillar.Y);
        Assert.Equal(400, pillar.Height);
        Assert.InRange(pillar.Width, 711, 712);
        Assert.InRange(pillar.X, 144, 145);
        Assert.Equal(new PictureRect(0, 0, 640, 480), ViewerCursorGeometry.ComputeLetterboxRect(640, 480, 0, 0));

        var picture = new PictureRect(0, 75, 800, 450);
        Assert.Equal((0.5, 0.5), ViewerCursorGeometry.ToPicture(picture, 400, 300));
        Assert.Equal((0.0, 1.0), ViewerCursorGeometry.ToPicture(picture, -10, 1000)); // 黑边上点击截断到画面边缘
        Assert.Equal((400.0, 300.0), ViewerCursorGeometry.ToClient(picture, 0.5, 0.5));
        Assert.True(picture.Contains(0, 75));
        Assert.False(picture.Contains(800, 300));
        Assert.False(picture.Contains(400, 74.5));
    }

    [Fact]
    public void CursorSize_ScalesWithPicture_AndIsClampedTo16To128()
    {
        var half = new PictureRect(0, 0, 960, 540); // 1920 宽的画面缩到一半
        Assert.Equal(0.5, ViewerCursorGeometry.DisplayScale(half, 1920));
        Assert.Equal((24, 24), ViewerCursorGeometry.ComputeCursorSize(48, 48, half, 1920));
        Assert.Equal((16, 16), ViewerCursorGeometry.ComputeCursorSize(32, 32, half, 1920));          // 不小于 16
        Assert.Equal((11, 16), ViewerCursorGeometry.ComputeCursorSize(20, 30, new PictureRect(0, 0, 480, 270), 3840)); // 较长边（高）放大到 16，保持比例
        Assert.Equal((128, 128), ViewerCursorGeometry.ComputeCursorSize(256, 256, new PictureRect(0, 0, 1920, 1080), 1920)); // 不大于 128
        Assert.Equal((64, 64), ViewerCursorGeometry.ComputeCursorSize(32, 32, new PictureRect(0, 0, 3840, 2160), 1920));
        Assert.Equal(1.0, ViewerCursorGeometry.DisplayScale(half, 0)); // 还没有视频
    }

    [Fact]
    public void OverlayRect_IsPositionMinusScaledHotspot()
    {
        var picture = new PictureRect(0, 75, 800, 450);
        // 32×32、热点 (4,8) 缩到 16×16：热点 (2,4)
        Assert.Equal((2, 4), ViewerCursorGeometry.ScaleHotspot(4, 8, 32, 32, 16, 16));
        Assert.Equal((398, 296, 16, 16), ViewerCursorGeometry.ComputeOverlayRect(picture, 0.5, 0.5, 32, 32, 4, 8, 16, 16));
        // 画面左上角、热点在尖端
        Assert.Equal((0, 75, 40, 40), ViewerCursorGeometry.ComputeOverlayRect(picture, 0, 0, 32, 32, 0, 0, 40, 40));
        // 热点限制在缩放后的位图内
        Assert.Equal((15, 15), ViewerCursorGeometry.ScaleHotspot(31, 31, 32, 32, 16, 16));
    }

    [Fact]
    public void SystemCursorChoice_FollowsRemoteOnlyWhileControllingInsidePicture()
    {
        var system = new RemoteCursorDisplay(RemoteCursorMode.System, true, 0.5, 0.5, 9);
        Assert.Equal(SystemCursorChoice.Remote, ViewerCursorGeometry.ResolveSystemCursor(system, insidePicture: true));
        Assert.Equal(SystemCursorChoice.Arrow, ViewerCursorGeometry.ResolveSystemCursor(system, insidePicture: false));
        Assert.Equal(SystemCursorChoice.Hidden, ViewerCursorGeometry.ResolveSystemCursor(system with { Visible = false }, true));
        Assert.Equal(SystemCursorChoice.Arrow, ViewerCursorGeometry.ResolveSystemCursor(system with { ShapeId = 0 }, true));
        Assert.Equal(SystemCursorChoice.Arrow, ViewerCursorGeometry.ResolveSystemCursor(system with { Mode = RemoteCursorMode.Overlay }, true));
        Assert.Equal(SystemCursorChoice.Arrow, ViewerCursorGeometry.ResolveSystemCursor(RemoteCursorDisplay.Default, true));
    }
}

/// <summary>能力判断、DPI 感知与“没有硬件编码器”的提示。硬件相关部分在本机没有显卡编解码器时按“不支持”断言（不会失败）。</summary>
public class WindowsCapabilityTests(ITestOutputHelper output)
{
    [Fact]
    public void Build_SeparatesShareAndViewCapabilities_WithChineseReasons()
    {
        var full = WindowsMediaCapabilities.Build(MediaProbeResult.Ok, MediaProbeResult.Ok);
        Assert.True(full.CanShareScreen && full.CanShareWindow && full.CanView && full.CanShareAudio && full.CanBeControlled);
        Assert.Null(full.ScreenShareHint);
        Assert.Null(full.ViewHint);
        Assert.Empty(ScreenShareUi.CapabilityEntries(full));

        var noEncoder = WindowsMediaCapabilities.Build(MediaProbeResult.Fail(WindowsMediaCapabilities.NoEncoderReason), MediaProbeResult.Ok);
        Assert.False(noEncoder.CanShare);
        Assert.True(noEncoder.CanView && noEncoder.CanShareAudio && noEncoder.CanBeControlled);
        Assert.StartsWith(VideoEncoderPolicy.NoAnyEncoderMessage, noEncoder.ScreenShareHint);
        Assert.Contains(WindowsMediaCapabilities.NoEncoderReason, noEncoder.WindowShareHint);

        var noDecoder = WindowsMediaCapabilities.Build(MediaProbeResult.Ok, MediaProbeResult.Fail(WindowsMediaCapabilities.NoHevcDecoderReason));
        Assert.True(noDecoder.CanShare);
        Assert.False(noDecoder.CanView);
        Assert.StartsWith(WindowsMediaCapabilities.NoAnyDecoderMessage, noDecoder.ViewHint);
        Assert.Contains("HEVC 视频扩展", noDecoder.ViewHint);
        var entries = ScreenShareUi.CapabilityEntries(noDecoder);
        Assert.Equal("无法观看：本机不支持 H.265 / H.264 解码（硬件与软件均不可用）", Assert.Single(entries)["value"]);

        // 2.0.3 起：“无法共享 / 无法观看”只在硬件与 H.264 软件编解码都不可用时出现，并说明软件也不可用
        Assert.Contains("H.264 软件编码", noEncoder.ScreenShareHint);
        Assert.Contains("硬件与软件均不可用", noDecoder.ViewHint);
        foreach (var text in new[] { noEncoder.ScreenShareHint!, noDecoder.ViewHint! })
        {
            Assert.DoesNotContain("软解", text);
            Assert.DoesNotContain('\n', text);
        }
    }

    [Fact]
    public void Probes_MatchTheMachine_AndNeverThrow()
    {
        var encoders = MfVideoEncoder.EnumerateHardwareEncoders();
        var encoder = WindowsMediaCapabilities.ProbeHevcEncoder();
        var decoder = WindowsMediaCapabilities.ProbeHevcDecoder();
        output.WriteLine($"H.265 硬件编码：{(encoder.Supported ? "可用" : encoder.Reason)}；H.265 硬件解码：{(decoder.Supported ? "可用" : decoder.Reason)}");

        if (encoders.Count == 0)
        {
            Assert.False(encoder.Supported);
            Assert.Equal(WindowsMediaCapabilities.NoEncoderReason, encoder.Reason);
        }
        if (!decoder.Supported)
        {
            Assert.Contains(decoder.Reason ?? string.Empty, new[]
            {
                WindowsMediaCapabilities.NoVideoDeviceReason,
                WindowsMediaCapabilities.NoHevcProfileReason,
                WindowsMediaCapabilities.NoHevcDecoderReason
            });
        }

        var caps = new WindowsScreenSharePlatform().GetCapabilities();
        var h264Encoder = WindowsMediaCapabilities.ProbeH264Encoder();
        var h264Decoder = WindowsMediaCapabilities.ProbeH264Decoder();
        Assert.Equal(encoder.Supported || h264Encoder.Supported, caps.CanShare);
        Assert.Equal(decoder.Supported || h264Decoder.Supported, caps.CanView);
        Assert.True(caps.CanShareAudio && caps.CanBeControlled);
    }

    [Fact]
    public async Task Streamer_WithoutHardwareEncoder_FailsWithChineseHint()
    {
        if (MfVideoEncoder.EnumerateHardwareEncoders().Count > 0)
        {
            output.WriteLine("跳过：本机有 H.265 硬件编码器");
            return;
        }
        using var streamer = new WindowsVideoStreamer(new VideoStreamOptions(new VideoCaptureTarget("fullscreen", 0, 0, "", "dxgi"), "original", 30));
        var result = await streamer.RunAsync(new SilentHost(), CancellationToken.None);

        Assert.Equal(VideoStreamEndReason.Unavailable, result.Reason);
        Assert.StartsWith(VideoEncoderPolicy.NoHardwareEncoderMessage, result.Message);
        Assert.Contains("显卡", result.Message);
        Assert.Null(streamer.CurrentEncoder);
        streamer.RequestKeyFrame(); // 任意时刻调用都不抛异常
    }

    [Fact]
    public void DpiAwareness_IsOnlyChangedInsideThePluginProcess()
    {
        Assert.Equal(new IntPtr(-4), WindowsDpiAwareness.PerMonitorAwareV2);
        // 测试宿主不是插件进程：构造平台不修改它的 DPI 设置
        Assert.False(WindowsDpiAwareness.IsPluginProcess());
        bool before = WindowsDpiAwareness.IsPerMonitorV2();
        var platform = new WindowsScreenSharePlatform();
        Assert.Equal(before, WindowsDpiAwareness.IsPerMonitorV2());
        Assert.Equal(before, platform.IsPerMonitorDpiAware);
    }

    private sealed class SilentHost : IVideoStreamHost
    {
        public bool HasViewers => true;

        public int BitrateMbps => VideoBitrates.Default;

        public bool ConsumeBitrateChanged() => false;

        public void OnEncodedFrame(byte[] annexB, long ptsUs)
        {
        }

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

/// <summary>
/// 渲染窗口（隐藏的宿主容器里创建，不显示在屏幕上）：CS_DBLCLKS 双击、远控时双击当作按下、远端光标在主控 / 只看 / 未连接之间切换、HCURSOR 的生成与释放。
/// 有带视频支持的 D3D11 设备时再验证叠加光标的绘制位置。
/// </summary>
public class WindowsRendererTests(ITestOutputHelper output)
{
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONDBLCLK = 0x0206;
    private const uint WM_MBUTTONDBLCLK = 0x0209;
    private const uint WM_XBUTTONDBLCLK = 0x020D;
    private const int GCL_STYLE = -26;
    private const long CS_DBLCLKS = 0x0008;

    [Fact]
    public void Viewer_H264_DelegatesAndCreatesOnlyWhenSupported()
    {
        using var host = new HiddenHostWindow();
        using var viewer = new WindowsVideoViewer(new EmbeddedD3D11Renderer(host.Hwnd, 800, 600, initialVisible: false));
        bool hevc = viewer.SupportsHardwareDecoding();
        Assert.Equal(hevc, viewer.SupportsHardwareDecoding(ScreenShare.Media.VideoCodec.Hevc));
        bool h264 = viewer.SupportsHardwareDecoding(ScreenShare.Media.VideoCodec.H264);
        output.WriteLine($"观看端硬解：H.265={hevc}，H.264={h264}");
        if (!h264)
        {
            // 2.0.3 起：没有 H.264 硬解时回退到软件解码（系统有 Microsoft H.264 解码器时）
            bool software = WindowsMediaCapabilities.ProbeH264SoftwareDecoder().Supported;
            Assert.Equal(software, viewer.SupportsDecoding(ScreenShare.Media.VideoCodec.H264));
            using var fallback = viewer.CreateDecoder(ScreenShare.Media.VideoCodec.H264, 1280, 720);
            Assert.Equal(software, fallback is { IsSoftware: true });
            output.WriteLine($"H.264 软件解码回退：{software}");
            if (!hevc) Assert.Null(viewer.CreateDecoder(ScreenShare.Media.VideoCodec.Hevc, 1280, 720)); // H.265 没有软件回退
            return;
        }
        using var decoder = viewer.CreateDecoder(ScreenShare.Media.VideoCodec.H264, 1280, 720);
        Assert.NotNull(decoder);
    }

    [Fact]
    public void DoubleClick_TogglesPopoutOnlyWhenNotControlling_AndIsAButtonPressWhileControlling()
    {
        using var host = new HiddenHostWindow();
        using var renderer = new EmbeddedD3D11Renderer(host.Hwnd, 800, 600, initialVisible: true);
        IntPtr hwnd = renderer.WindowHandle;
        if (hwnd == IntPtr.Zero)
        {
            output.WriteLine("跳过：无法创建渲染窗口");
            return;
        }
        Assert.NotEqual(0, GetClassLongPtrW(hwnd, GCL_STYLE).ToInt64() & CS_DBLCLKS);

        int doubleClicks = 0;
        var mouse = new List<(double X, double Y, uint Flags, int Data)>();
        renderer.DoubleClicked += () => Interlocked.Increment(ref doubleClicks);
        renderer.MouseEvent += (x, y, flags, data) => { lock (mouse) mouse.Add((x, y, flags, data)); };

        // 未远控：双击只切换独立窗口，不发鼠标消息
        SendMessageW(hwnd, WM_LBUTTONDBLCLK, new IntPtr(1), MakeLParam(400, 300));
        Assert.Equal(1, doubleClicks);
        lock (mouse) Assert.Empty(mouse);

        // 远控：双击照常发给对方（第二次按下以 DBLCLK 送达，当作普通按下）
        renderer.ControlEnabled = true;
        SendMessageW(hwnd, WM_LBUTTONDBLCLK, new IntPtr(1), MakeLParam(400, 300));
        SendMessageW(hwnd, WM_LBUTTONUP, IntPtr.Zero, MakeLParam(200, 150));
        SendMessageW(hwnd, WM_RBUTTONDBLCLK, new IntPtr(2), MakeLParam(0, 0));
        SendMessageW(hwnd, WM_MBUTTONDBLCLK, new IntPtr(0x10), MakeLParam(800, 600));
        Assert.Equal(new IntPtr(1), SendMessageW(hwnd, WM_XBUTTONDBLCLK, new IntPtr(2 << 16), MakeLParam(400, 300)));
        Assert.Equal(1, doubleClicks);
        lock (mouse)
        {
            Assert.Equal(
                [
                    (0.5, 0.5, RemoteMouseFlags.LeftDown, 0),
                    (0.25, 0.25, RemoteMouseFlags.LeftUp, 0),
                    (0.0, 0.0, RemoteMouseFlags.RightDown, 0),
                    (1.0, 1.0, RemoteMouseFlags.MiddleDown, 0),
                    (0.5, 0.5, RemoteMouseFlags.XDown, RemoteMouseFlags.XButton2)
                ],
                mouse);
        }

        // 不再远控：鼠标消息不转发
        renderer.ControlEnabled = false;
        SendMessageW(hwnd, WM_MOUSEMOVE, IntPtr.Zero, MakeLParam(10, 10));
        lock (mouse) Assert.Equal(5, mouse.Count);
    }

    [Fact]
    public void RemoteCursor_SwitchesBetweenOverlaySystemAndDefault_AndReleasesCursorHandles()
    {
        using var host = new HiddenHostWindow();
        using var renderer = new EmbeddedD3D11Renderer(host.Hwnd, 800, 600, initialVisible: true);
        IntPtr hwnd = renderer.WindowHandle;
        if (hwnd == IntPtr.Zero)
        {
            output.WriteLine("跳过：无法创建渲染窗口");
            return;
        }

        renderer.SetCursorShape(Shape(7, 32, 32, 4, 4, blue: 0));
        renderer.UpdateCursor(new RemoteCursorState(true, 0.25, 0.75, 7));
        // 只看：叠加绘制，不生成 HCURSOR
        WaitFor(() => renderer.CursorDisplay == new RemoteCursorDisplay(RemoteCursorMode.Overlay, true, 0.25, 0.75, 7));
        Assert.Equal(0, renderer.CursorHandleCount);

        // 主控：系统光标换成远端形状（CreateIconIndirect，按 shape_id 缓存）
        renderer.ControlEnabled = true;
        WaitFor(() => renderer.CursorDisplay.Mode == RemoteCursorMode.System && renderer.CursorHandleCount == 1);
        Assert.Equal(new IntPtr(1), SendMessageW(hwnd, WM_SETCURSOR, hwnd, MakeLParam(1, (int)WM_MOUSEMOVE)));

        // 同一 id 换了形状：替换（仍只缓存一个）；未知 id 退回默认箭头
        renderer.SetCursorShape(Shape(7, 48, 48, 0, 0, blue: 255));
        renderer.UpdateCursor(new RemoteCursorState(true, 0.5, 0.5, 99));
        WaitFor(() => renderer.CursorDisplay == new RemoteCursorDisplay(RemoteCursorMode.System, true, 0.5, 0.5, 0));
        renderer.UpdateCursor(new RemoteCursorState(false, 0.5, 0.5, 7));
        WaitFor(() => renderer.CursorDisplay == new RemoteCursorDisplay(RemoteCursorMode.System, false, 0.5, 0.5, 7));
        WaitFor(() => renderer.CursorHandleCount == 1);

        // 断开：恢复默认、销毁全部 HCURSOR
        renderer.ResetCursor();
        WaitFor(() => renderer.CursorDisplay == RemoteCursorDisplay.Default && renderer.CursorHandleCount == 0);
    }

    [Fact]
    public void Overlay_IsDrawnAtLetterboxPosition_EvenWithoutNewVideoFrames()
    {
        using var host = new HiddenHostWindow();
        using var renderer = new EmbeddedD3D11Renderer(host.Hwnd, 800, 600, initialVisible: true);
        if (renderer.WindowHandle == IntPtr.Zero || renderer.DecoderDevice == IntPtr.Zero)
        {
            output.WriteLine("跳过：本机没有带视频支持、可采样 NV12 的 D3D11 设备");
            return;
        }

        // 用渲染器自己的设备建一张 640×360 的 NV12 纹理当作“解码输出”
        Marshal.AddRef(renderer.DecoderDevice);
        using (var device = new ID3D11Device(renderer.DecoderDevice))
        using (var frame = device.CreateTexture2D(new Texture2DDescription
        {
            Width = 640,
            Height = 360,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource
        }))
        {
            renderer.PresentNv12Texture(frame.NativePointer, 0, 640, 360);
        }

        // 只看：(0.5, 0.5)，32×32 热点 (0,0)。画面 800×450（上下黑边 75），缩放 1.25 → 40×40
        renderer.SetCursorShape(Shape(3, 32, 32, 0, 0, blue: 0));
        renderer.UpdateCursor(new RemoteCursorState(true, 0.5, 0.5, 3));
        WaitFor(() => renderer.LastOverlayRect == (400, 300, 40, 40));

        // 远端光标隐藏：不再叠加（没有新视频帧也重绘）
        renderer.UpdateCursor(new RemoteCursorState(false, 0.5, 0.5, 3));
        WaitFor(() => renderer.LastOverlayRect is null);

        // 主控：不叠加（画面内用系统光标）
        renderer.UpdateCursor(new RemoteCursorState(true, 0.1, 0.1, 0));
        WaitFor(() => renderer.LastOverlayRect is not null);
        renderer.ControlEnabled = true;
        WaitFor(() => renderer.LastOverlayRect is null);
    }

    private static RemoteCursorShape Shape(long id, int width, int height, int hotspotX, int hotspotY, byte blue)
    {
        var bgra = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            bgra[i * 4] = blue;
            bgra[i * 4 + 1] = 200;
            bgra[i * 4 + 2] = 100;
            bgra[i * 4 + 3] = (byte)(i % width < width / 2 ? 255 : 128);
        }
        return new RemoteCursorShape(id, width, height, hotspotX, hotspotY, bgra, string.Empty);
    }

    private static void WaitFor(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)), "等待渲染窗口线程处理超时");

    private static IntPtr MakeLParam(int low, int high) => new((high << 16) | (low & 0xFFFF));

    /// <summary>隐藏的 STATIC 顶层窗口当作宿主容器，在自己的线程上处理消息（与跨进程宿主一样不阻塞渲染线程）。</summary>
    private sealed class HiddenHostWindow : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new();
        private uint _threadId;

        public IntPtr Hwnd { get; private set; }

        public HiddenHostWindow()
        {
            _thread = new Thread(() =>
            {
                _threadId = GetCurrentThreadId();
                Hwnd = CreateWindowExW(0, "STATIC", "", 0x02000000 | 0x04000000, 0, 0, 800, 600, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
                _ready.Set();
                while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
                if (Hwnd != IntPtr.Zero) DestroyWindow(Hwnd);
            }) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(5));
        }

        public void Dispose()
        {
            PostThreadMessageW(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(2000);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(int dwEx, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetClassLongPtrW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG lpMsg);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? mod);

    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }
}

/// <summary>用 GDI（DrawIconEx）把光标画到黑、白两种背景上，反推每个像素的 alpha 与非预乘颜色，与换算结果逐像素比较。</summary>
internal static class GdiRendering
{
    private const uint DI_NORMAL = 0x0003;

    public readonly record struct Stats(int Partial, int Inverted, int Outline);

    public static Stats Compare(IntPtr hCursor, CursorShapeImage shape)
    {
        int w = shape.Width, h = shape.Height;
        var onBlack = Render(hCursor, w, h, 0);
        var onWhite = Render(hCursor, w, h, 255);
        var inverted = new bool[w * h];
        for (int i = 0; i < w * h; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                if (onWhite[i * 4 + c] + 8 < onBlack[i * 4 + c]) inverted[i] = true;
            }
        }

        int partial = 0, invertedCount = 0, outline = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                byte mb = shape.Bgra[i * 4], mg = shape.Bgra[i * 4 + 1], mr = shape.Bgra[i * 4 + 2], ma = shape.Bgra[i * 4 + 3];
                if (inverted[i])
                {
                    // 反色像素近似为不透明黑色
                    Assert.Equal((0, 0, 0, 255), ((int)mb, (int)mg, (int)mr, (int)ma));
                    invertedCount++;
                    continue;
                }

                double alpha = 0;
                for (int c = 0; c < 3; c++) alpha += 255 - (onWhite[i * 4 + c] - onBlack[i * 4 + c]);
                alpha = Math.Clamp(alpha / 3, 0, 255);

                if (ma == 255 && mb == 255 && mg == 255 && mr == 255 && alpha < 16)
                {
                    // 换算加的白边：只出现在反色像素旁
                    Assert.True(HasInvertedNeighbor(inverted, w, h, x, y), $"({x},{y}) 的白边旁没有反色像素");
                    outline++;
                    continue;
                }

                Assert.InRange((double)ma, alpha - 4, alpha + 4);
                if (alpha > 0 && alpha < 255) partial++;
                if (alpha >= 64)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        double expected = onBlack[i * 4 + c] * 255.0 / alpha;
                        Assert.InRange((double)shape.Bgra[i * 4 + c], expected - 8, expected + 8);
                    }
                }
            }
        }
        return new Stats(partial, invertedCount, outline);
    }

    private static bool HasInvertedNeighbor(bool[] inverted, int w, int h, int x, int y)
    {
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if ((dx != 0 || dy != 0) && nx >= 0 && ny >= 0 && nx < w && ny < h && inverted[ny * w + nx]) return true;
            }
        }
        return false;
    }

    private static byte[] Render(IntPtr hCursor, int w, int h, byte background)
    {
        var header = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = CreateCompatibleDC(screen);
        ReleaseDC(IntPtr.Zero, screen);
        IntPtr dib = CreateDIBSection(mem, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        Assert.NotEqual(IntPtr.Zero, dib);
        IntPtr old = SelectObject(mem, dib);
        try
        {
            var pixels = new byte[w * h * 4];
            Array.Fill(pixels, background);
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            Assert.True(DrawIconEx(mem, 0, 0, hCursor, w, h, 0, IntPtr.Zero, DI_NORMAL));
            GdiFlush();
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(dib);
            DeleteDC(mem);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon, int cx, int cy, uint step, IntPtr brush, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
#endif
