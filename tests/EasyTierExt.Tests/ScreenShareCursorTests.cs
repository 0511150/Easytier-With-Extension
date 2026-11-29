using System.Text;
using EasyTierExt.Contracts.Ipc;
using ScreenShare.Platform;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 光标（使用主控端鼠标）的纯函数与 shared_memory 呈现面：letterbox 逆映射、形状编解码、位图换算、形状登记、显示规则、
/// ui.viewportCursor 的发送（模式、节流、形状只附带一次、重新登记后重发）与双击切换独立窗口。
/// </summary>
public class ScreenShareCursorTests
{
    // ---------------- 坐标换算 ----------------

    [Theory]
    [InlineData(1920, 1080, 1920, 1200)] // 上下黑边
    [InlineData(2560, 1600, 1920, 1080)] // 左右黑边
    [InlineData(1920, 1080, 1920, 1080)] // 无黑边
    [InlineData(1001, 701, 1000, 700)]
    public void MapSourceToViewer_IsInverseOfMapViewerToSource(int srcW, int srcH, int dstW, int dstH)
    {
        foreach (var (sx, sy) in new[] { (0.0, 0.0), (0.5, 0.5), (1.0, 1.0), (0.1, 0.9), (0.73, 0.21) })
        {
            var (vx, vy) = CursorGeometry.MapSourceToViewer(sx, sy, srcW, srcH, dstW, dstH);
            Assert.InRange(vx, 0, 1);
            Assert.InRange(vy, 0, 1);
            var (bx, by) = ScreenShareServer.MapViewerToSource(vx, vy, srcW, srcH, dstW, dstH);
            Assert.Equal(sx, bx, 6);
            Assert.Equal(sy, by, 6);
        }
    }

    [Fact]
    public void MapSourceToViewer_AccountsForLetterboxBars()
    {
        // 1920x1080 放进 1920x1200：上下各 60 像素黑边，源顶部中点落在 (0.5, 60/1200)
        var (x, y) = CursorGeometry.MapSourceToViewer(0.5, 0, 1920, 1080, 1920, 1200);
        Assert.Equal(0.5, x, 6);
        Assert.Equal(60.0 / 1200, y, 6);
        // 2560x1600 放进 1920x1080：左右各 96 像素黑边
        var (lx, _) = CursorGeometry.MapSourceToViewer(0, 0.5, 2560, 1600, 1920, 1080);
        Assert.Equal(96.0 / 1920, lx, 6);
        // 源区域外的点换算到内容区之外
        var (ox, _) = CursorGeometry.MapSourceToViewer(-0.5, 0.5, 2560, 1600, 1920, 1080);
        Assert.True(ox < 96.0 / 1920);
        Assert.True(CursorGeometry.IsInsideSource(0, 1));
        Assert.False(CursorGeometry.IsInsideSource(-0.01, 0.5));
        Assert.False(CursorGeometry.IsInsideSource(0.5, 1.01));
        Assert.False(CursorGeometry.IsInsideSource(double.NaN, 0.5));
    }

    [Fact]
    public void CursorStateBuilder_HiddenOrOutside_IsInvisible_AndKeepsPreviousPosition()
    {
        var visible = CursorStateBuilder.Build(new CursorSample(true, 0.5, 0, 7), 3, null, 1920, 1080, 1920, 1200);
        Assert.Equal(new CursorWireState(true, 0.5, 0.05, 3), visible);

        // 鼠标移出共享区域：不可见，坐标与形状沿用上次（区域外移动不会产生新消息）
        var outside = CursorStateBuilder.Build(new CursorSample(true, 1.3, 0.2, 9), 5, visible, 1920, 1080, 1920, 1200);
        Assert.Equal(new CursorWireState(false, 0.5, 0.05, 3), outside);
        Assert.Equal(outside, CursorStateBuilder.Build(new CursorSample(true, 1.6, 0.4, 9), 5, outside, 1920, 1080, 1920, 1200));

        // 系统隐藏光标
        var hidden = CursorStateBuilder.Build(new CursorSample(false, 0.2, 0.2, 7), 3, visible, 1920, 1080, 1920, 1200);
        Assert.False(hidden.Visible);

        // 没有上次状态时不可见点放在中央
        Assert.Equal(new CursorWireState(false, 0.5, 0.5, 4), CursorStateBuilder.Build(new CursorSample(false, 0, 0, 1), 4, null, 100, 100, 100, 100));

        // 坐标保留 5 位小数（浮点噪声不触发重复发送）
        var a = CursorStateBuilder.Build(new CursorSample(true, 0.123456789, 0.5, 1), 1, null, 1000, 1000, 1000, 1000);
        var b = CursorStateBuilder.Build(new CursorSample(true, 0.123456791, 0.5, 1), 1, null, 1000, 1000, 1000, 1000);
        Assert.Equal(a, b);
        Assert.Equal(0.12346, a.X);
    }

    // ---------------- 形状编解码 ----------------

    [Fact]
    public void CursorShapeCodec_RoundTripsStraightAlphaBgra_AndHotspot()
    {
        var image = Checker(13, 21, hotspotX: 4, hotspotY: 17);
        var wire = CursorShapeCodec.Encode(5, image);
        Assert.NotNull(wire);
        Assert.Equal((5L, 13, 21, 4, 17), (wire!.ShapeId, wire.Width, wire.Height, wire.HotspotX, wire.HotspotY));

        var decoded = CursorShapeCodec.Decode(wire.ShapeId, wire.Width, wire.Height, wire.HotspotX, wire.HotspotY, wire.PngBase64);
        Assert.NotNull(decoded);
        Assert.Equal(image.Bgra, decoded!.Bgra);
        Assert.Equal(wire.PngBase64, decoded.PngBase64);

        // 宿主同样能解码（RGBA PNG，宽高与声明一致）
        var (w, h, rgba) = TestPngDecoder.Decode(Convert.FromBase64String(wire.PngBase64));
        Assert.Equal((13, 21), (w, h));
        Assert.Equal(image.Bgra[2], rgba[0]);
        Assert.Equal(image.Bgra[3], rgba[3]);
    }

    [Fact]
    public void CursorShapeCodec_ScalesLargeShapesToWireLimit_AndRejectsInvalidInput()
    {
        var big = Checker(512, 300, hotspotX: 510, hotspotY: 150);
        var wire = CursorShapeCodec.Encode(1, big)!;
        Assert.Equal((256, 150), (wire.Width, wire.Height));
        Assert.Equal((255, 75), (wire.HotspotX, wire.HotspotY));

        // 热点越界时限制在位图内
        Assert.Equal((9, 0), (CursorShapeCodec.Encode(1, Checker(10, 10, 40, -3))!.HotspotX, CursorShapeCodec.Encode(1, Checker(10, 10, 40, -3))!.HotspotY));

        Assert.Null(CursorShapeCodec.Encode(0, Checker(4, 4, 0, 0)));               // shape_id 必须 ≥ 1
        Assert.Null(CursorShapeCodec.Encode(1, null));
        Assert.Null(CursorShapeCodec.Encode(1, new CursorShapeImage(4, 4, 0, 0, new byte[10]))); // 像素不足
        Assert.Null(CursorShapeCodec.Encode(1, new CursorShapeImage(0, 4, 0, 0, [])));

        var ok = CursorShapeCodec.Encode(3, Checker(8, 8, 1, 1))!;
        Assert.NotNull(CursorShapeCodec.Decode(3, 8, 8, 1, 1, ok.PngBase64));
        Assert.Null(CursorShapeCodec.Decode(0, 8, 8, 1, 1, ok.PngBase64));        // id
        Assert.Null(CursorShapeCodec.Decode(3, 9, 8, 1, 1, ok.PngBase64));        // 声明尺寸与 PNG 不一致
        Assert.Null(CursorShapeCodec.Decode(3, 8, 8, 8, 1, ok.PngBase64));        // 热点越界
        Assert.Null(CursorShapeCodec.Decode(3, 300, 8, 1, 1, ok.PngBase64));      // 超过 256
        Assert.Null(CursorShapeCodec.Decode(3, 8, 8, 1, 1, "不是 base64"));
        Assert.Null(CursorShapeCodec.Decode(3, 8, 8, 1, 1, null));
        Assert.Null(CursorShapeCodec.Decode(3, 8, 8, 1, 1, new string('A', ScreenShareProtocol.MaxCursorPngBase64Length + 4)));

        // 损坏的 PNG（CRC 不对）
        var bytes = Convert.FromBase64String(ok.PngBase64);
        bytes[^9] ^= 0x55;
        Assert.Null(CursorShapeCodec.Decode(3, 8, 8, 1, 1, Convert.ToBase64String(bytes)));
        Assert.Null(CursorPngDecoder.Decode(Encoding.ASCII.GetBytes("plain text"), 256));
    }

    [Fact]
    public void CursorPngDecoder_ReadsRgbPngsAndAllFilters()
    {
        // RGB（无 alpha）PNG：alpha 视为 255
        var bgra = new byte[5 * 3 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = (byte)i;
            bgra[i + 1] = (byte)(255 - i);
            bgra[i + 2] = 9;
            bgra[i + 3] = 255;
        }
        var rgbPng = PngEncoder.EncodeBgra(bgra, 5, 3, 20, includeAlpha: false);
        var decoded = CursorPngDecoder.Decode(rgbPng, 256);
        Assert.NotNull(decoded);
        Assert.Equal(bgra, decoded!.Value.Bgra);

        // 超过尺寸上限
        Assert.Null(CursorPngDecoder.Decode(rgbPng, 4));
    }

    // ---------------- 位图换算 ----------------

    [Fact]
    public void CursorBitmaps_PremultiplyRoundTrip_ResizeAndDisplaySize()
    {
        byte[] px = [200, 100, 50, 128, 10, 20, 30, 0, 255, 255, 255, 255];
        var copy = px.ToArray();
        CursorBitmaps.Premultiply(copy);
        Assert.Equal([100, 50, 25, 128], copy[..4]);
        CursorBitmaps.Unpremultiply(copy);
        Assert.InRange(copy[0], 198, 200);
        Assert.InRange(copy[1], 98, 100);
        Assert.Equal([0, 0, 0, 0], copy[4..8]);          // 全透明像素清零
        Assert.Equal([255, 255, 255, 255], copy[8..12]);

        // 缩小按 alpha 加权：透明像素的颜色不会把边缘拉暗
        byte[] twoByOne = [0, 0, 255, 255, 0, 0, 0, 0];
        var half = CursorBitmaps.Resize(twoByOne, 2, 1, 1, 1);
        Assert.Equal([0, 0, 255, 128], half);
        // 放大取最近邻
        Assert.Equal([0, 0, 255, 255, 0, 0, 255, 255], CursorBitmaps.Resize(twoByOne, 2, 1, 4, 1)[..8]);

        // 显示尺寸：按比例缩放，较长边限制在 16–128
        Assert.Equal((48, 64), CursorBitmaps.ComputeDisplaySize(24, 32, 2.0));
        Assert.Equal((12, 16), CursorBitmaps.ComputeDisplaySize(24, 32, 0.1));
        Assert.Equal((128, 64), CursorBitmaps.ComputeDisplaySize(256, 128, 4.0));
        Assert.Equal((32, 32), CursorBitmaps.ComputeDisplaySize(32, 32, double.NaN));
        Assert.False(CursorBitmaps.IsValid(new CursorShapeImage(2, 2, 0, 0, new byte[15])));
        Assert.True(CursorBitmaps.IsValid(new CursorShapeImage(2, 2, 0, 0, new byte[16])));
    }

    // ---------------- 形状登记（共享端） ----------------

    [Fact]
    public void CursorShapeRegistry_AssignsIncreasingIds_CachesFailures_AndNeverReusesIds()
    {
        var registry = new CursorShapeRegistry();
        int calls = 0;
        CursorShapeImage? Get(long key)
        {
            calls++;
            return key == 666 ? null : Checker(8, 8, 0, 0);
        }

        Assert.Equal(0, registry.Resolve(0, Get));      // 未知 / 默认箭头
        Assert.Equal(0, calls);
        Assert.Equal(1, registry.Resolve(0x1001, Get));
        Assert.Equal(2, registry.Resolve(0x2002, Get));
        Assert.Equal(1, registry.Resolve(0x1001, Get));
        Assert.Equal(2, calls);
        Assert.NotNull(registry.Get(1));
        Assert.Null(registry.Get(99));

        // 取形状失败：退回默认箭头，结果缓存（不会每次采样都再取）
        Assert.Equal(0, registry.Resolve(666, Get));
        Assert.Equal(0, registry.Resolve(666, Get));
        Assert.Equal(3, calls);
        Assert.Equal(0, registry.Resolve(777, _ => throw new InvalidOperationException()));

        // 超过上限整体清空，之后分配新的 id（不复用旧 id，观众按新 id 重新收到形状）
        for (long key = 10_000; registry.Count < CursorShapeRegistry.MaxEntries; key++) registry.Resolve(key, Get);
        long overflow = registry.Resolve(99_999, Get);
        Assert.Equal(1, registry.Count);
        long next = registry.Resolve(0x1001, Get);
        Assert.True(next > overflow && overflow > 2);
        Assert.Equal(2, registry.Count);
        Assert.Null(registry.Get(1));
    }

    // ---------------- 显示规则（观看端） ----------------

    [Fact]
    public void RemoteCursorPolicy_SystemWhileControlling_OverlayWhileWatching_DefaultWhenDisconnected()
    {
        static bool Known(long id) => id == 3;
        Assert.Equal(RemoteCursorDisplay.Default, RemoteCursorPolicy.Resolve(false, true, new RemoteCursorState(true, 0.2, 0.3, 3), Known));

        // 还不知道远端光标：主控显示本机箭头，只看不叠加
        Assert.Equal(new RemoteCursorDisplay(RemoteCursorMode.System, true, 0.5, 0.5, 0), RemoteCursorPolicy.Resolve(true, true, null, Known));
        Assert.Equal(new RemoteCursorDisplay(RemoteCursorMode.Overlay, false, 0.5, 0.5, 0), RemoteCursorPolicy.Resolve(true, false, null, Known));

        var state = new RemoteCursorState(true, 0.2, 0.3, 3);
        Assert.Equal(new RemoteCursorDisplay(RemoteCursorMode.System, true, 0.2, 0.3, 3), RemoteCursorPolicy.Resolve(true, true, state, Known));
        Assert.Equal(new RemoteCursorDisplay(RemoteCursorMode.Overlay, true, 0.2, 0.3, 3), RemoteCursorPolicy.Resolve(true, false, state, Known));
        // 隐藏
        Assert.False(RemoteCursorPolicy.Resolve(true, true, state with { Visible = false }, Known).Visible);
        // 没收到过的形状退回默认箭头；非有限坐标放到中央
        Assert.Equal(0, RemoteCursorPolicy.Resolve(true, false, state with { ShapeId = 8 }, Known).ShapeId);
        var nan = RemoteCursorPolicy.Resolve(true, false, state with { X = double.NaN }, Known);
        Assert.Equal(0.5, nan.X);
    }

    [Fact]
    public void CursorShapeTracker_MirrorsHostFifoEviction()
    {
        var tracker = new CursorShapeTracker(3);
        tracker.Add(1);
        tracker.Add(2);
        tracker.Add(3);
        Assert.True(tracker.Contains(1));
        tracker.Add(4); // 超出：丢弃最早收到的 1（使用不改变顺序）
        Assert.False(tracker.Contains(1));
        Assert.Equal(3, tracker.Count);

        tracker.Add(2); // 再次附带同一 id：移到最新
        tracker.Add(5); // 丢弃 3
        Assert.False(tracker.Contains(3));
        Assert.True(tracker.Contains(2) && tracker.Contains(4) && tracker.Contains(5));

        tracker.Remove(4);
        Assert.False(tracker.Contains(4));
        tracker.Clear();
        Assert.Equal(0, tracker.Count);
        Assert.Equal(UiViewportCursorParams.MaxCachedShapes, new CursorShapeTracker(UiViewportCursorParams.MaxCachedShapes).Capacity);
    }

    // ---------------- shared_memory 呈现面：ui.viewportCursor ----------------

    [Fact]
    public void Presenter_SendsCursorModes_AttachesShapeOnce_AndResendsAfterReattach()
    {
        var dir = TempDir();
        var channel = new CursorChannel();
        var presenter = new SharedMemoryViewportPresenter(channel, dir, hostSupportsCursor: true);
        try
        {
            // 登记完成前不发光标
            presenter.UpdateCursor(null);
            Assert.Empty(channel.Cursors);

            AttachByPresentingFrames(presenter, channel);
            // 登记完成：按当前状态（已连接、只看、远端光标未知）发 overlay 不可见
            var first = channel.WaitLast(c => c.Mode == ViewportCursorModes.Overlay);
            Assert.False(first.Visible);
            Assert.Equal(0, first.ShapeId);

            var shape = Shape(7);
            presenter.SetCursorShape(shape);
            presenter.UpdateCursor(new RemoteCursorState(true, 0.25, 0.5, 7));
            var withShape = channel.WaitLast(c => c.ShapeId == 7);
            Assert.Equal((ViewportCursorModes.Overlay, true, 0.25, 0.5), (withShape.Mode, withShape.Visible, withShape.X, withShape.Y));
            Assert.NotNull(withShape.Shape);
            Assert.Equal((shape.Width, shape.Height, shape.HotspotX, shape.HotspotY, shape.PngBase64),
                (withShape.Shape!.Width, withShape.Shape.Height, withShape.Shape.HotspotX, withShape.Shape.HotspotY, withShape.Shape.Png));

            // 同一形状再次使用：不再附带
            presenter.UpdateCursor(new RemoteCursorState(true, 0.3, 0.5, 7));
            var moved = channel.WaitLast(c => c.X == 0.3);
            Assert.Null(moved.Shape);

            // 状态不变不发送
            int count = channel.Count;
            presenter.UpdateCursor(new RemoteCursorState(true, 0.3, 0.5, 7));
            Thread.Sleep(80);
            Assert.Equal(count, channel.Count);

            // 开始远控：system 模式（系统光标换成远端形状）
            presenter.ControlEnabled = true;
            var system = channel.WaitLast(c => c.Mode == ViewportCursorModes.System);
            Assert.Equal((true, 0.3, 7L), (system.Visible, system.X, system.ShapeId));
            Assert.Null(system.Shape);

            // 未收到形状的 id：按默认箭头（shape_id 0）
            presenter.UpdateCursor(new RemoteCursorState(false, 0.3, 0.5, 99));
            var unknown = channel.WaitLast(c => !c.Visible);
            Assert.Equal(0, unknown.ShapeId);

            // 画面重新可见 → 重新登记（宿主清空了形状缓存）→ 重发当前光标并重新附带形状
            presenter.UpdateCursor(new RemoteCursorState(true, 0.4, 0.5, 7));
            channel.WaitLast(c => c.X == 0.4);
            presenter.Resize(1, 1, visible: false);
            int attachesBefore = channel.AttachCount;
            presenter.Resize(800, 600, visible: true);
            Assert.True(SpinWait.SpinUntil(() => channel.AttachCount > attachesBefore, TimeSpan.FromSeconds(5)));
            var resent = channel.WaitLast(c => c.Shape is not null && c.X == 0.4, afterIndex: count);
            Assert.Equal(ViewportCursorModes.System, resent.Mode);

            // 断开：恢复默认光标
            presenter.ResetCursor();
            var reset = channel.WaitLast(c => c.Mode == ViewportCursorModes.Default);
            Assert.Equal(0, reset.ShapeId);
            Assert.Equal(RemoteCursorDisplay.Default, presenter.CursorDisplay);
        }
        finally
        {
            presenter.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Presenter_ThrottlesCursorTo60PerSecond_AndFlushesTheLatestState()
    {
        var dir = TempDir();
        var channel = new CursorChannel();
        var presenter = new SharedMemoryViewportPresenter(channel, dir, hostSupportsCursor: true);
        try
        {
            AttachByPresentingFrames(presenter, channel);
            presenter.UpdateCursor(null);
            channel.WaitLast(c => c.Mode == ViewportCursorModes.Overlay);
            int before = channel.Count;

            // 0.5 秒内持续变化（每次都不同）：最多约 30 + 1 条，且最后一条是最终状态
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int updates = 0;
            while (sw.ElapsedMilliseconds < 500)
            {
                updates++;
                presenter.UpdateCursor(new RemoteCursorState(true, updates / 100_000.0, 0.5, 0));
                Thread.SpinWait(2_000);
            }
            double seconds = sw.Elapsed.TotalSeconds;
            Assert.True(updates > 100, $"只更新了 {updates} 次");
            var last = channel.WaitLast(c => c.X == channel.LastRequestedX(presenter));
            int sent = channel.Count - before;
            Assert.True(sent <= Math.Ceiling(seconds * SharedMemoryViewportPresenter.MaxCursorRate) + 2, $"{seconds:F2} 秒内发送了 {sent} 条");
            Assert.True(sent >= 2);
            Assert.True(last.Visible);
        }
        finally
        {
            presenter.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Presenter_ReattachesShapesEvictedFromHostCache()
    {
        var dir = TempDir();
        var channel = new CursorChannel();
        var presenter = new SharedMemoryViewportPresenter(channel, dir, hostSupportsCursor: true);
        try
        {
            AttachByPresentingFrames(presenter, channel);
            presenter.UpdateCursor(null);
            int total = UiViewportCursorParams.MaxCachedShapes + 6;
            for (long id = 1; id <= total; id++)
            {
                presenter.SetCursorShape(Shape(id));
                presenter.UpdateCursor(new RemoteCursorState(true, 0.5, 0.5, id));
                long captured = id;
                channel.WaitLast(c => c.ShapeId == captured);
            }
            Assert.All(channel.Snapshot().Where(c => c.ShapeId > 0), c => Assert.NotNull(c.Shape));

            // 宿主只保留最近 64 个：最早的 id 1 已被宿主淘汰，再次使用时必须重新附带形状；最近的不附带
            presenter.UpdateCursor(new RemoteCursorState(true, 0.5, 0.5, total));
            presenter.UpdateCursor(new RemoteCursorState(true, 0.6, 0.5, 1));
            Assert.NotNull(channel.WaitLast(c => c.ShapeId == 1 && c.X == 0.6).Shape);
            presenter.UpdateCursor(new RemoteCursorState(true, 0.7, 0.5, total));
            Assert.Null(channel.WaitLast(c => c.ShapeId == total && c.X == 0.7).Shape);
        }
        finally
        {
            presenter.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Presenter_WithoutHostCursorFeature_NeverSendsCursor()
    {
        var dir = TempDir();
        var channel = new CursorChannel();
        var presenter = new SharedMemoryViewportPresenter(channel, dir, hostSupportsCursor: false);
        try
        {
            AttachByPresentingFrames(presenter, channel);
            presenter.SetCursorShape(Shape(1));
            presenter.UpdateCursor(new RemoteCursorState(true, 0.5, 0.5, 1));
            presenter.ControlEnabled = true;
            presenter.ResetCursor();
            Thread.Sleep(100);
            Assert.Equal(0, channel.Count);
        }
        finally
        {
            presenter.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Presenter_DoubleClickTogglesPopout_OnlyWhileNotControlling()
    {
        var channel = new CursorChannel();
        using var presenter = new SharedMemoryViewportPresenter(channel, TempDir());
        int doubleClicks = 0;
        var mice = new List<uint>();
        presenter.DoubleClicked += () => doubleClicks++;
        presenter.MouseEvent += (_, _, flags, _) => mice.Add(flags);

        var down = new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.5, Y = 0.5, Button = "left", ClickCount = 1 };
        presenter.HandleViewportInput(down);
        Assert.Equal(0, doubleClicks);
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.5, Y = 0.5, Button = "left", ClickCount = 2 });
        Assert.Equal(1, doubleClicks);
        // 右键双击、三击都不切换
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.5, Y = 0.5, Button = "right", ClickCount = 2 });
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.5, Y = 0.5, Button = "left", ClickCount = 3 });
        Assert.Equal(1, doubleClicks);
        Assert.Empty(mice);

        // 远控时双击照常发给对方，不切换
        presenter.ControlEnabled = true;
        presenter.HandleViewportInput(new EventViewportInputParams { Kind = ViewportInputKinds.MouseDown, X = 0.5, Y = 0.5, Button = "left", ClickCount = 2 });
        Assert.Equal(1, doubleClicks);
        Assert.Equal([RemoteMouseFlags.Move | RemoteMouseFlags.LeftDown], mice);
    }

    // ---------------- 辅助 ----------------

    private static void AttachByPresentingFrames(SharedMemoryViewportPresenter presenter, CursorChannel channel)
    {
        var frame = new byte[32 * 16 * 4];
        presenter.PresentBgra(frame, 32, 16, 32 * 4);
        Assert.True(SpinWait.SpinUntil(() => channel.AttachCount > 0, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => { presenter.PresentBgra(frame, 32, 16, 32 * 4); return channel.FrameCount > 0; }, TimeSpan.FromSeconds(5)));
    }

    private static RemoteCursorShape Shape(long id)
    {
        var wire = CursorShapeCodec.Encode(id, Checker(16 + (int)(id % 5), 16, 1, 2))!;
        return CursorShapeCodec.Decode(id, wire.Width, wire.Height, wire.HotspotX, wire.HotspotY, wire.PngBase64)!;
    }

    /// <summary>半透明棋盘格（非预乘 BGRA）。</summary>
    private static CursorShapeImage Checker(int w, int h, int hotspotX, int hotspotY)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool dark = ((x / 2) + (y / 2)) % 2 == 0;
                px[o] = (byte)(dark ? 10 : 240);
                px[o + 1] = (byte)(x * 7);
                px[o + 2] = (byte)(y * 5);
                px[o + 3] = (byte)(dark ? 255 : (x * 31 + y) % 256);
            }
        }
        return new CursorShapeImage(w, h, hotspotX, hotspotY, px);
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_ss_cursor_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>记录 ui.viewportCursor（参数对象复制一份，避免之后被修改）。</summary>
    private sealed class CursorChannel : IViewportChannel
    {
        private readonly List<UiViewportCursorParams> _cursors = [];
        private int _attaches;
        private int _frames;

        public int AttachCount => Volatile.Read(ref _attaches);

        public int FrameCount => Volatile.Read(ref _frames);

        public int Count
        {
            get
            {
                lock (_cursors) return _cursors.Count;
            }
        }

        public List<UiViewportCursorParams> Cursors => Snapshot();

        public List<UiViewportCursorParams> Snapshot()
        {
            lock (_cursors) return [.. _cursors];
        }

        public Task AttachSurfaceAsync(string path)
        {
            using (ViewportSharedBuffer.OpenReader(path))
            {
            }
            Interlocked.Increment(ref _attaches);
            return Task.CompletedTask;
        }

        public void NotifyFrame(int slot, long seq, int width, int height) => Interlocked.Increment(ref _frames);

        public void SendCursor(UiViewportCursorParams cursor)
        {
            var copy = new UiViewportCursorParams
            {
                MenuId = cursor.MenuId,
                Mode = cursor.Mode,
                Visible = cursor.Visible,
                X = cursor.X,
                Y = cursor.Y,
                ShapeId = cursor.ShapeId,
                Shape = cursor.Shape
            };
            Assert.True(ViewportCursorModes.IsValid(copy.Mode));
            Assert.True(double.IsFinite(copy.X) && double.IsFinite(copy.Y));
            lock (_cursors) _cursors.Add(copy);
        }

        /// <summary>等到最后一条满足条件的消息（5 秒超时）。</summary>
        public UiViewportCursorParams WaitLast(Func<UiViewportCursorParams, bool> predicate, int afterIndex = 0)
        {
            UiViewportCursorParams? found = null;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                var list = Snapshot();
                found = list.Skip(afterIndex).LastOrDefault(predicate);
                return found is not null;
            }, TimeSpan.FromSeconds(5)), "没有等到预期的 ui.viewportCursor");
            return found!;
        }

        /// <summary>呈现面当前应显示的 x（节流结束后最后一条消息应与之相同）。</summary>
        public double LastRequestedX(SharedMemoryViewportPresenter presenter) => presenter.CursorDisplay.X;
    }
}
