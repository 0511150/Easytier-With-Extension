using System.Buffers.Binary;
using System.IO.Compression;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// ui.viewportCursor（shared_memory 模式）：光标尺寸换算、形状缓存与淘汰、PNG 校验，
/// 以及 SharedMemoryViewportControl 的 default / system / overlay 三种模式（在 Windows 上强制使用 shared_memory 模式验证）。
/// </summary>
public class ViewportCursorTests
{
    private const string PluginId = "com.example.cursor";
    private const string MenuId = "main";

    // ---------------- 纯函数 ----------------

    [Theory]
    [InlineData(32, 32, 1.0, 32, 32)]
    [InlineData(8, 8, 1.0, 16, 16)]
    [InlineData(32, 32, 10.0, 128, 128)]
    [InlineData(256, 128, 1.0, 128, 64)]
    [InlineData(64, 32, 0.1, 16, 8)]
    [InlineData(32, 32, 0.5, 16, 16)]
    [InlineData(48, 24, 2.0, 96, 48)]
    [InlineData(1, 256, 1.0, 1, 128)]
    [InlineData(32, 32, double.NaN, 32, 32)]
    [InlineData(32, 32, -2.0, 32, 32)]
    public void ComputeCursorSize_ScalesAndClampsLongestSideTo16To128(int width, int height, double scale, int expectedWidth, int expectedHeight)
    {
        var (size, factor) = ViewportGeometry.ComputeCursorSize(width, height, scale);
        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), size);
        Assert.InRange(Math.Max(size.Width, size.Height), ViewportGeometry.MinCursorPixels, ViewportGeometry.MaxCursorPixels);
        Assert.Equal((double)Math.Max(expectedWidth, expectedHeight) / Math.Max(width, height), factor, 6);
    }

    [Fact]
    public void ComputeCursorSize_InvalidShape_ReturnsEmpty()
    {
        Assert.Equal((default(PixelSize), 0.0), ViewportGeometry.ComputeCursorSize(0, 32, 1));
        Assert.Equal((default(PixelSize), 0.0), ViewportGeometry.ComputeCursorSize(32, -1, 1));
    }

    [Fact]
    public void ScaleHotspot_ScalesAndClampsIntoBitmap()
    {
        Assert.Equal(new PixelPoint(10, 6), ViewportGeometry.ScaleHotspot(5, 3, 2, new PixelSize(16, 16)));
        Assert.Equal(new PixelPoint(127, 127), ViewportGeometry.ScaleHotspot(255, 255, 0.5, new PixelSize(128, 128)));
        Assert.Equal(new PixelPoint(0, 0), ViewportGeometry.ScaleHotspot(-3, -1, 4, new PixelSize(64, 64)));
        Assert.Equal(new PixelPoint(15, 15), ViewportGeometry.ScaleHotspot(31, 31, 4, new PixelSize(16, 16)));
    }

    [Fact]
    public void TryReadPngSize_ReadsIhdr_AndRejectsOtherData()
    {
        var png = CursorTestPng.Create(17, 9);
        Assert.True(ViewportCursorCache.TryReadPngSize(png, out int width, out int height));
        Assert.Equal((17, 9), (width, height));

        Assert.False(ViewportCursorCache.TryReadPngSize(png.AsSpan(0, 20), out _, out _));
        Assert.False(ViewportCursorCache.TryReadPngSize(new byte[64], out _, out _));
        var corrupt = (byte[])png.Clone();
        corrupt[12] = (byte)'X';
        Assert.False(ViewportCursorCache.TryReadPngSize(corrupt, out _, out _));
        var zeroWidth = (byte[])png.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(zeroWidth.AsSpan(16), 0);
        Assert.False(ViewportCursorCache.TryReadPngSize(zeroWidth, out _, out _));
    }

    [AvaloniaFact]
    public void TryDecode_ValidatesShapeAndPng()
    {
        using var entry = ViewportCursorCache.TryDecode(5, Shape(24, 32, 3, 4));
        Assert.NotNull(entry);
        Assert.Equal((5L, 24, 32, 3, 4), (entry!.Id, entry.Width, entry.Height, entry.HotspotX, entry.HotspotY));
        Assert.NotNull(entry.Image);

        Assert.Null(ViewportCursorCache.TryDecode(0, Shape(16, 16, 0, 0)));
        Assert.Null(ViewportCursorCache.TryDecode(1, null));
        // 声明的尺寸与 PNG 头不一致
        Assert.Null(ViewportCursorCache.TryDecode(1, new ViewportCursorShape { Width = 16, Height = 16, Png = CursorTestPng.Base64(8, 8) }));
        // 热点越界、尺寸越界
        Assert.Null(ViewportCursorCache.TryDecode(1, Shape(16, 16, 16, 0)));
        Assert.Null(ViewportCursorCache.TryDecode(1, new ViewportCursorShape { Width = 300, Height = 16, Png = CursorTestPng.Base64(300, 16) }));
        // 不是 base64、不是 PNG
        Assert.Null(ViewportCursorCache.TryDecode(1, new ViewportCursorShape { Width = 16, Height = 16, Png = "不是base64!!" }));
        Assert.Null(ViewportCursorCache.TryDecode(1, new ViewportCursorShape { Width = 16, Height = 16, Png = Convert.ToBase64String(new byte[100]) }));
    }

    [AvaloniaFact]
    public void Cache_KeepsAtMost64_EvictsEarliestReceived_AndUseDoesNotReorder()
    {
        var cache = new ViewportCursorCache();
        var evicted = new List<ViewportCursorShapeEntry>();
        try
        {
            for (long id = 1; id <= ViewportCursorCache.Capacity; id++)
            {
                Assert.Empty(cache.Add(Decode(id)));
            }
            Assert.Equal(64, cache.Count);
            Assert.Equal(64, UiViewportCursorParams.MaxCachedShapes);

            // 使用（Get）不改变淘汰顺序：第 65 个形状挤掉最早收到的 1
            Assert.NotNull(cache.Get(1));
            evicted.AddRange(cache.Add(Decode(65)));
            Assert.Equal([1L], evicted.Select(e => e.Id));
            Assert.False(cache.Contains(1));
            Assert.Null(cache.Get(1));
            Assert.Equal(2, cache.Ids[0]);
            Assert.Equal(65, cache.Ids[^1]);

            // 重新收到同 id 的形状：替换旧项并记为最新
            var replaced = cache.Add(Decode(2));
            Assert.Equal([2L], replaced.Select(e => e.Id));
            evicted.AddRange(replaced);
            Assert.Equal(64, cache.Count);
            Assert.Equal(3, cache.Ids[0]);
            Assert.Equal(2, cache.Ids[^1]);

            var next = cache.Add(Decode(66));
            Assert.Equal([3L], next.Select(e => e.Id));
            evicted.AddRange(next);

            var cleared = cache.Clear();
            Assert.Equal(64, cleared.Count);
            Assert.Equal(0, cache.Count);
            evicted.AddRange(cleared);
        }
        finally
        {
            foreach (var entry in evicted)
            {
                entry.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("default", 0.5, 0.5, 0, true)]
    [InlineData("system", 0, 1, 3, true)]
    [InlineData("overlay", -0.5, 1.5, 1, true)]
    [InlineData("hidden", 0.5, 0.5, 0, false)]
    [InlineData("", 0.5, 0.5, 0, false)]
    [InlineData("SYSTEM", 0.5, 0.5, 0, false)]
    [InlineData("system", double.NaN, 0.5, 0, false)]
    [InlineData("system", 0.5, double.PositiveInfinity, 0, false)]
    [InlineData("overlay", 0.5, 0.5, -1, false)]
    public void IsValidViewportCursor_ChecksModeCoordinatesAndShapeId(string mode, double x, double y, long shapeId, bool expected)
    {
        var cursor = new UiViewportCursorParams { MenuId = MenuId, Mode = mode, X = x, Y = y, ShapeId = shapeId };
        Assert.Equal(expected, PluginManager.IsValidViewportCursor(cursor));
    }

    [Theory]
    [InlineData(1, 1, 0, 0, true)]
    [InlineData(256, 256, 255, 255, true)]
    [InlineData(0, 16, 0, 0, false)]
    [InlineData(257, 16, 0, 0, false)]
    [InlineData(16, 257, 0, 0, false)]
    [InlineData(16, 16, 16, 0, false)]
    [InlineData(16, 16, 0, 16, false)]
    [InlineData(16, 16, -1, 0, false)]
    public void IsValidViewportCursor_ChecksShapeGeometry(int width, int height, int hotspotX, int hotspotY, bool expected)
    {
        var cursor = new UiViewportCursorParams
        {
            MenuId = MenuId,
            Mode = ViewportCursorModes.System,
            ShapeId = 1,
            Shape = new ViewportCursorShape { Width = width, Height = height, HotspotX = hotspotX, HotspotY = hotspotY, Png = "iVBORw0KGgo=" }
        };
        Assert.Equal(expected, PluginManager.IsValidViewportCursor(cursor));
    }

    [Fact]
    public void IsValidViewportCursor_LimitsPngTo512KiBAndRequiresMenu()
    {
        UiViewportCursorParams WithPng(string png) => new()
        {
            MenuId = MenuId,
            Mode = ViewportCursorModes.Overlay,
            ShapeId = 2,
            Shape = new ViewportCursorShape { Width = 16, Height = 16, Png = png }
        };
        Assert.True(PluginManager.IsValidViewportCursor(WithPng(new string('A', ViewportCursorShape.MaxPngBase64Length))));
        Assert.False(PluginManager.IsValidViewportCursor(WithPng(new string('A', ViewportCursorShape.MaxPngBase64Length + 1))));
        Assert.False(PluginManager.IsValidViewportCursor(WithPng(string.Empty)));
        Assert.False(PluginManager.IsValidViewportCursor(new UiViewportCursorParams { MenuId = " ", Mode = ViewportCursorModes.Default }));
    }

    [Fact]
    public void CursorContracts_UseSnakeCase_AndDefaults()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new UiViewportCursorParams
        {
            MenuId = MenuId,
            Mode = ViewportCursorModes.Overlay,
            Visible = false,
            X = 0.25,
            Y = 0.75,
            ShapeId = 3,
            Shape = new ViewportCursorShape { Width = 2, Height = 3, HotspotX = 1, HotspotY = 2, Png = "AA==" }
        }, IpcJsonContext.Options);
        Assert.Equal(
            """{"menu_id":"main","mode":"overlay","visible":false,"x":0.25,"y":0.75,"shape_id":3,"shape":{"width":2,"height":3,"hotspot_x":1,"hotspot_y":2,"png":"AA=="}}""",
            json);

        var parsed = System.Text.Json.JsonSerializer.Deserialize<UiViewportCursorParams>("""{"menu_id":"m"}""", IpcJsonContext.Options)!;
        Assert.Equal(ViewportCursorModes.Default, parsed.Mode);
        Assert.True(parsed.Visible);
        Assert.Equal(0, parsed.ShapeId);
        Assert.Null(parsed.Shape);
        Assert.True(ViewportCursorModes.IsValid(ViewportCursorModes.System));
        Assert.False(ViewportCursorModes.IsValid(null));
    }

    // ---------------- 控件 ----------------

    [AvaloniaFact]
    public async Task SystemMode_SetsShapeCursorInsideImage_ArrowOutside_AndNoneWhenHidden()
    {
        await using var env = await CursorEnv.CreateAsync(frameWidth: 100, frameHeight: 50);
        var surface = env.Surface;
        // 400×400 的控件里 100×50 的画面：图像区域 (0,100)-(400,300)，显示比例 4
        Assert.Equal(new Rect(0, 100, 400, 200), surface.ImageRect);

        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = true, X = 0.5, Y = 0.5, ShapeId = 1, Shape = Shape(16, 16, 2, 3) });
        Assert.Equal(ViewportCursorModes.System, surface.CursorMode);
        Assert.True(surface.HasCursorShape(1));

        // 指针还在黑边上：箭头
        env.Window.MouseMove(new Point(200, 50));
        env.Pump();
        Assert.Null(surface.AppliedCursor);
        Assert.Null(surface.Cursor);

        // 进入图像区域：换成形状光标，按显示比例缩放（16 × 4 = 64 物理像素）
        env.Window.MouseMove(new Point(200, 200));
        env.Pump();
        var shaped = surface.AppliedCursor;
        Assert.NotNull(shaped);
        Assert.Same(shaped, surface.Cursor);
        Assert.Equal(1, surface.AppliedCursorShapeId);
        Assert.False(surface.IsCursorHidden);
        Assert.Equal(new PixelSize(64, 64), surface.AppliedCursorPixelSize);

        // 同一形状只移动位置：复用缓存的 Cursor 对象
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = true, X = 0.1, Y = 0.9, ShapeId = 1 });
        Assert.Same(shaped, surface.AppliedCursor);

        // visible = false：隐藏光标
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = false, ShapeId = 1 });
        Assert.True(surface.IsCursorHidden);
        Assert.NotNull(surface.Cursor);

        // shape_id = 0 与未知的 shape_id：本机默认箭头
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = true, ShapeId = 0 });
        Assert.Null(surface.AppliedCursor);
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = true, ShapeId = 42 });
        Assert.Null(surface.AppliedCursor);

        // 回到已知形状，再移到黑边：箭头
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = true, ShapeId = 1 });
        Assert.Same(shaped, surface.AppliedCursor);
        env.Window.MouseMove(new Point(200, 380));
        env.Pump();
        Assert.Null(surface.AppliedCursor);
        env.Window.MouseMove(new Point(100, 150));
        env.Pump();
        Assert.Same(shaped, surface.AppliedCursor);

        // 画面变大（显示比例 0.5）：光标重建并限制在 16 物理像素以上
        env.WriteFrame(800, 400);
        Assert.Equal(new PixelSize(16, 16), surface.AppliedCursorPixelSize);
        Assert.NotSame(shaped, surface.AppliedCursor);
        Assert.NotNull(surface.AppliedCursor);

        // default：恢复箭头、不叠加
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.Default, ShapeId = 1 });
        Assert.Null(surface.AppliedCursor);
        Assert.Null(surface.GetOverlayCursorRect());
        env.RenderWithoutError();
    }

    [AvaloniaFact]
    public async Task SystemMode_LargeShapes_AreLimitedTo128PhysicalPixels()
    {
        await using var env = await CursorEnv.CreateAsync(frameWidth: 100, frameHeight: 100);
        env.Window.MouseMove(new Point(200, 200));
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, ShapeId = 9, Shape = Shape(64, 32, 63, 31) });
        env.Pump();
        // 64×32 × 4 = 256×128 → 限制为 128×64，保持宽高比
        Assert.Equal(new PixelSize(128, 64), env.Surface.AppliedCursorPixelSize);
        Assert.Equal(9, env.Surface.AppliedCursorShapeId);
    }

    [AvaloniaFact]
    public async Task OverlayMode_DrawsShapeAtPositionMinusScaledHotspot_AndKeepsArrow()
    {
        await using var env = await CursorEnv.CreateAsync(frameWidth: 100, frameHeight: 50);
        var surface = env.Surface;
        env.Window.MouseMove(new Point(200, 200));

        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.Overlay, Visible = true, X = 0.5, Y = 0.5, ShapeId = 1, Shape = Shape(16, 16, 2, 3) });
        env.Pump();
        Assert.Equal(ViewportCursorModes.Overlay, surface.CursorMode);
        // 系统光标保持默认箭头
        Assert.Null(surface.AppliedCursor);

        // 图像区域 (0,100,400,200) 内的 (0.5, 0.5) = (200, 200)，形状 16 × 4 = 64，热点 (2,3) × 4 = (8,12)
        var rect = surface.GetOverlayCursorRect();
        Assert.Equal(new Rect(192, 188, 64, 64), rect);
        env.RenderWithoutError();

        // 位置变化
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.Overlay, Visible = true, X = 0, Y = 1, ShapeId = 1 });
        Assert.Equal(new Rect(-8, 288, 64, 64), surface.GetOverlayCursorRect());
        env.RenderWithoutError();

        // shape_id = 0：叠加绘制本机默认箭头（32×32 单元，热点在左上角）
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.Overlay, Visible = true, X = 0.25, Y = 0.5, ShapeId = 0 });
        Assert.Equal(new Rect(100, 200, 128, 128), surface.GetOverlayCursorRect());
        env.RenderWithoutError();

        // visible = false：不绘制
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.Overlay, Visible = false, X = 0.5, Y = 0.5, ShapeId = 1 });
        Assert.Null(surface.GetOverlayCursorRect());
        env.RenderWithoutError();
        Assert.Null(surface.AppliedCursor);
    }

    [AvaloniaFact]
    public async Task ShapeCache_PerSlot_Keeps64_AndIsClearedOnReattachAndPluginStop()
    {
        await using var env = await CursorEnv.CreateAsync(frameWidth: 64, frameHeight: 64);
        var surface = env.Surface;

        // 一次处理中收到 65 个形状：只保留最新的 64 个
        for (long id = 1; id <= 65; id++)
        {
            env.Controller.OnCursor(PluginId, new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.Overlay, ShapeId = id, Shape = Shape(16, 16, 0, 0) });
        }
        surface.ProcessPendingCursor();
        Assert.Equal(64, surface.CachedCursorShapeCount);
        Assert.False(surface.HasCursorShape(1));
        Assert.True(surface.HasCursorShape(65));

        // 逐条处理：超出容量时丢弃最早收到的
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.Overlay, ShapeId = 100, Shape = Shape(16, 16, 0, 0) });
        Assert.Equal(64, surface.CachedCursorShapeCount);
        Assert.False(surface.HasCursorShape(2));
        Assert.Equal(3, surface.CachedCursorShapeIds[0]);
        Assert.Equal(100, surface.CachedCursorShapeIds[^1]);

        // 非法形状（PNG 与声明尺寸不符）被忽略
        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.Overlay, ShapeId = 200, Shape = new ViewportCursorShape { Width = 16, Height = 16, Png = CursorTestPng.Base64(4, 4) } });
        Assert.False(surface.HasCursorShape(200));

        // 其他菜单 / 插件的光标不影响本槽位
        env.Controller.OnCursor("other.plugin", new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.System, ShapeId = 300, Shape = Shape(16, 16, 0, 0) });
        env.Pump();
        Assert.False(surface.HasCursorShape(300));
        Assert.Equal(ViewportCursorModes.Overlay, surface.CursorMode);

        // 重新登记帧文件：插件会重新附带形状，旧缓存作废
        await env.ReattachAsync();
        Assert.Equal(0, surface.CachedCursorShapeCount);

        env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, ShapeId = 5, Shape = Shape(16, 16, 0, 0) });
        env.Window.MouseMove(new Point(200, 200));
        env.Pump();
        Assert.NotNull(surface.AppliedCursor);

        // 插件停止：恢复默认光标并清空缓存
        env.Controller.OnPluginStopped(PluginId);
        Assert.Equal(ViewportCursorModes.Default, surface.CursorMode);
        Assert.Null(surface.AppliedCursor);
        Assert.Equal(0, surface.CachedCursorShapeCount);
    }

    [AvaloniaFact]
    public async Task OnPluginStopped_ReleasesFrameMappingAndBitmaps_AndTheRestartedPluginCanAttachAgain()
    {
        await using var env = await CursorEnv.CreateAsync(frameWidth: 100, frameHeight: 50);
        var surface = env.Surface;
        Assert.True(surface.HasSurface);
        Assert.Equal(new PixelSize(100, 50), surface.FrameSize);

        // 插件停止 / 退出：释放帧文件映射与画面位图（不再占着共享内存，也不再显示上一次会话的最后一帧）
        env.Controller.OnPluginStopped(PluginId);
        env.Pump();
        Assert.False(surface.HasSurface);
        Assert.Null(surface.FrameSize);
        env.RenderWithoutError();

        // 旧帧文件迟到的帧通知被忽略
        env.WriteFrame(100, 50);
        Assert.Null(surface.FrameSize);

        // 插件重新启动：同一控件照常登记新的帧文件并显示画面
        await env.ReattachAsync();
        env.WriteFrame(80, 40);
        Assert.Same(surface, env.Surface);
        Assert.True(surface.HasSurface);
        Assert.Equal(new PixelSize(80, 40), surface.FrameSize);
    }

    [AvaloniaFact]
    public async Task CursorUpdatesFromBackgroundThreads_AreCoalescedOntoUiThread()
    {
        await using var env = await CursorEnv.CreateAsync(frameWidth: 100, frameHeight: 50);
        var surface = env.Surface;
        await Task.Run(() =>
        {
            env.Controller.OnCursor(PluginId, new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.Overlay, ShapeId = 1, Shape = Shape(16, 16, 0, 0), X = 0.1, Y = 0.1 });
            for (int i = 0; i < 50; i++)
            {
                env.Controller.OnCursor(PluginId, new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.Overlay, ShapeId = 1, X = i / 100.0, Y = 0.5 });
            }
        });
        env.Pump();
        Assert.True(surface.HasCursorShape(1));
        // 以最后一条为准
        Assert.Equal(new Rect(0.49 * 400, 200, 64, 64), surface.GetOverlayCursorRect());
    }

    [AvaloniaFact]
    public async Task Close_ResetsCursor()
    {
        var env = await CursorEnv.CreateAsync(frameWidth: 100, frameHeight: 50);
        var surface = env.Surface;
        try
        {
            env.Window.MouseMove(new Point(200, 200));
            env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = true, ShapeId = 4, Shape = Shape(16, 16, 0, 0) });
            Assert.NotNull(surface.AppliedCursor);
            env.Send(new UiViewportCursorParams { Mode = ViewportCursorModes.System, Visible = false, ShapeId = 4 });
            Assert.True(surface.IsCursorHidden);
        }
        finally
        {
            // 控制器释放时关闭画面控件
            await env.DisposeAsync();
        }
        Assert.Null(env.Controller.GetSurfaceControl(PluginId, MenuId));
        Assert.Null(surface.AppliedCursor);
        Assert.Null(surface.Cursor);
        Assert.Equal(0, surface.CachedCursorShapeCount);
        // 关闭后的通知被丢弃
        surface.EnqueueCursor(new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.System, Visible = false });
        Dispatcher.UIThread.RunJobs();
        Assert.Null(surface.AppliedCursor);
    }

    // ---------------- 辅助 ----------------

    private static ViewportCursorShape Shape(int width, int height, int hotspotX, int hotspotY) => new()
    {
        Width = width,
        Height = height,
        HotspotX = hotspotX,
        HotspotY = hotspotY,
        Png = CursorTestPng.Base64(width, height)
    };

    private static ViewportCursorShapeEntry Decode(long id) =>
        ViewportCursorCache.TryDecode(id, Shape(16, 16, 0, 0)) ?? throw new InvalidOperationException("形状解码失败");

    /// <summary>400×400 窗口里的 shared_memory 槽位，已登记帧文件并显示一帧。</summary>
    private sealed class CursorEnv : IAsyncDisposable
    {
        private readonly List<string> _paths = [];
        private readonly List<ViewportSharedBuffer> _writers = [];
        private ViewportSharedBuffer _writer = null!;

        private CursorEnv(Window window, ViewportHostController controller)
        {
            Window = window;
            Controller = controller;
        }

        public Window Window { get; }

        public ViewportHostController Controller { get; }

        public SharedMemoryViewportControl Surface => Controller.GetSurfaceControl(PluginId, MenuId)!;

        public static async Task<CursorEnv> CreateAsync(int frameWidth, int frameHeight)
        {
            var window = new Window { Width = 400, Height = 400 };
            var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask, ViewportHostMode.SharedMemory);
            var env = new CursorEnv(window, controller);
            window.Content = controller.CreateViewportElement(PluginId, MenuId);
            window.Show();
            await env.ReattachAsync();
            env.WriteFrame(frameWidth, frameHeight);
            return env;
        }

        public async Task ReattachAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), $"etvp-cursor-{Guid.NewGuid():N}.bin");
            _paths.Add(path);
            _writer = ViewportSharedBuffer.CreateWriter(path, 800, 400);
            _writers.Add(_writer);
            await Controller.AttachSurfaceAsync(PluginId, MenuId, path);
            Pump();
        }

        public void WriteFrame(int width, int height)
        {
            var pixels = new byte[width * height * 4];
            var (slot, seq) = _writer.WriteFrame(pixels, width, height, width * 4);
            Controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq, Width = width, Height = height });
            Pump();
        }

        public void Send(UiViewportCursorParams cursor)
        {
            cursor.MenuId = MenuId;
            Controller.OnCursor(PluginId, cursor);
            Pump();
        }

        public void Pump()
        {
            for (int i = 0; i < 3; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
            }
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>直接调用控件的 Render（含 overlay 叠加绘制），确认不抛异常。</summary>
        public void RenderWithoutError()
        {
            using var target = new RenderTargetBitmap(new PixelSize(400, 400));
            using (var context = target.CreateDrawingContext())
            {
                Surface.Render(context);
            }
            target.Render(Surface);
        }

        public ValueTask DisposeAsync()
        {
            Controller.Dispose();
            Window.Close();
            foreach (var writer in _writers)
            {
                writer.Dispose();
            }
            foreach (var path in _paths)
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                }
            }
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>测试用的 RGBA PNG 生成（有效的签名、IHDR、zlib 压缩的 IDAT 与 CRC）。</summary>
internal static class CursorTestPng
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static string Base64(int width, int height) => Convert.ToBase64String(Create(width, height));

    public static byte[] Create(int width, int height)
    {
        int stride = width * 4 + 1;
        var raw = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            raw[y * stride] = 0; // 过滤类型 None
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + 1 + x * 4;
                raw[i] = 0x20;
                raw[i + 1] = 0x40;
                raw[i + 2] = 0x60;
                raw[i + 3] = (byte)(x == y ? 0x00 : 0xFF);
            }
        }

        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8;  // 位深
        ihdr[9] = 6;  // RGBA
        WriteChunk(output, "IHDR", ihdr);

        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw);
            }
            WriteChunk(output, "IDAT", compressed.ToArray());
        }
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length);
        for (int i = 0; i < 4; i++)
        {
            header[4 + i] = (byte)type[i];
        }
        output.Write(header);
        output.Write(data);

        uint crc = 0xFFFFFFFF;
        foreach (byte b in header[4..])
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        Span<byte> trailer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(trailer, crc ^ 0xFFFFFFFF);
        output.Write(trailer);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }
}
