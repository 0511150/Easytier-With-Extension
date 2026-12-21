using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// viewport 的 shared_memory 模式（Linux / macOS）：扫描码映射、画面区域 / 归一化坐标换算、输入通知队列，
/// 以及 ViewportHostController 读取共享内存帧并转发键鼠输入（在 Windows 上强制使用 shared_memory 模式验证）。
/// </summary>
public class ViewportInputTests
{
    private const string PluginId = "com.example.viewport";
    private const string MenuId = "main";

    // ---------------- 扫描码映射 ----------------

    [Theory]
    [InlineData(PhysicalKey.Escape, 0x01, false)]
    [InlineData(PhysicalKey.Digit1, 0x02, false)]
    [InlineData(PhysicalKey.Digit0, 0x0B, false)]
    [InlineData(PhysicalKey.Backspace, 0x0E, false)]
    [InlineData(PhysicalKey.Tab, 0x0F, false)]
    [InlineData(PhysicalKey.Q, 0x10, false)]
    [InlineData(PhysicalKey.A, 0x1E, false)]
    [InlineData(PhysicalKey.Z, 0x2C, false)]
    [InlineData(PhysicalKey.M, 0x32, false)]
    [InlineData(PhysicalKey.Enter, 0x1C, false)]
    [InlineData(PhysicalKey.Space, 0x39, false)]
    [InlineData(PhysicalKey.Backquote, 0x29, false)]
    [InlineData(PhysicalKey.Minus, 0x0C, false)]
    [InlineData(PhysicalKey.Equal, 0x0D, false)]
    [InlineData(PhysicalKey.BracketLeft, 0x1A, false)]
    [InlineData(PhysicalKey.BracketRight, 0x1B, false)]
    [InlineData(PhysicalKey.Backslash, 0x2B, false)]
    [InlineData(PhysicalKey.Semicolon, 0x27, false)]
    [InlineData(PhysicalKey.Quote, 0x28, false)]
    [InlineData(PhysicalKey.Comma, 0x33, false)]
    [InlineData(PhysicalKey.Period, 0x34, false)]
    [InlineData(PhysicalKey.Slash, 0x35, false)]
    [InlineData(PhysicalKey.CapsLock, 0x3A, false)]
    [InlineData(PhysicalKey.F1, 0x3B, false)]
    [InlineData(PhysicalKey.F10, 0x44, false)]
    [InlineData(PhysicalKey.F11, 0x57, false)]
    [InlineData(PhysicalKey.F12, 0x58, false)]
    [InlineData(PhysicalKey.ShiftLeft, 0x2A, false)]
    [InlineData(PhysicalKey.ShiftRight, 0x36, false)]
    [InlineData(PhysicalKey.ControlLeft, 0x1D, false)]
    [InlineData(PhysicalKey.ControlRight, 0x1D, true)]
    [InlineData(PhysicalKey.AltLeft, 0x38, false)]
    [InlineData(PhysicalKey.AltRight, 0x38, true)]
    [InlineData(PhysicalKey.MetaLeft, 0x5B, true)]
    [InlineData(PhysicalKey.MetaRight, 0x5C, true)]
    [InlineData(PhysicalKey.ContextMenu, 0x5D, true)]
    [InlineData(PhysicalKey.ArrowUp, 0x48, true)]
    [InlineData(PhysicalKey.ArrowDown, 0x50, true)]
    [InlineData(PhysicalKey.ArrowLeft, 0x4B, true)]
    [InlineData(PhysicalKey.ArrowRight, 0x4D, true)]
    [InlineData(PhysicalKey.Insert, 0x52, true)]
    [InlineData(PhysicalKey.Delete, 0x53, true)]
    [InlineData(PhysicalKey.Home, 0x47, true)]
    [InlineData(PhysicalKey.End, 0x4F, true)]
    [InlineData(PhysicalKey.PageUp, 0x49, true)]
    [InlineData(PhysicalKey.PageDown, 0x51, true)]
    [InlineData(PhysicalKey.PrintScreen, 0x37, true)]
    [InlineData(PhysicalKey.ScrollLock, 0x46, false)]
    [InlineData(PhysicalKey.Pause, 0x45, false)]
    [InlineData(PhysicalKey.NumLock, 0x45, true)]
    [InlineData(PhysicalKey.NumPad0, 0x52, false)]
    [InlineData(PhysicalKey.NumPad5, 0x4C, false)]
    [InlineData(PhysicalKey.NumPad9, 0x49, false)]
    [InlineData(PhysicalKey.NumPadDecimal, 0x53, false)]
    [InlineData(PhysicalKey.NumPadAdd, 0x4E, false)]
    [InlineData(PhysicalKey.NumPadSubtract, 0x4A, false)]
    [InlineData(PhysicalKey.NumPadMultiply, 0x37, false)]
    [InlineData(PhysicalKey.NumPadDivide, 0x35, true)]
    [InlineData(PhysicalKey.NumPadEnter, 0x1C, true)]
    [InlineData(PhysicalKey.IntlBackslash, 0x56, false)]
    public void ScanCodeMap_MapsPhysicalKeysToSet1(PhysicalKey key, int expectedScanCode, bool expectedExtended)
    {
        Assert.True(ScanCodeMap.TryGetScanCode(key, out int scanCode, out bool extended));
        Assert.Equal(expectedScanCode, scanCode);
        Assert.Equal(expectedExtended, extended);
    }

    [Fact]
    public void ScanCodeMap_UnknownKey_ReturnsFalse()
    {
        Assert.False(ScanCodeMap.TryGetScanCode(PhysicalKey.None, out int scanCode, out bool extended));
        Assert.Equal(0, scanCode);
        Assert.False(extended);
    }

    [Fact]
    public void ScanCodeMap_CoversAlphanumericAndFunctionRows()
    {
        var names = new List<string>();
        for (char c = 'A'; c <= 'Z'; c++)
        {
            names.Add(c.ToString());
        }
        for (int i = 0; i <= 9; i++)
        {
            names.Add($"Digit{i}");
            names.Add($"NumPad{i}");
        }
        for (int i = 1; i <= 12; i++)
        {
            names.Add($"F{i}");
        }
        var keys = names.Select(Enum.Parse<PhysicalKey>).Distinct().ToList();

        Assert.Equal(26 + 10 + 12 + 10, keys.Count);
        foreach (var key in keys)
        {
            Assert.True(ScanCodeMap.TryGetScanCode(key, out int scanCode, out bool extended), $"{key} 未映射");
            Assert.InRange(scanCode, 0x01, 0x7F);
            Assert.False(extended, $"{key} 不应是 E0 扩展键");
        }
        Assert.True(ScanCodeMap.Count >= 100);
    }

    [Fact]
    public void ScanCodeMap_EveryMappedKeyHasUniqueScanCode()
    {
        var seen = new Dictionary<(int, bool), PhysicalKey>();
        foreach (var key in Enum.GetValues<PhysicalKey>().Distinct())
        {
            if (!ScanCodeMap.TryGetScanCode(key, out int scanCode, out bool extended))
            {
                continue;
            }
            Assert.False(seen.TryGetValue((scanCode, extended), out var other),
                $"{key} 与 {other} 的扫描码重复：0x{scanCode:X2} extended={extended}");
            seen[(scanCode, extended)] = key;
        }
        Assert.Equal(ScanCodeMap.Count, seen.Count);
    }

    [Fact]
    public void ScanCodeMap_ConvertsModifiers()
    {
        Assert.Equal(ViewportModifiers.None, ScanCodeMap.ToViewportModifiers(KeyModifiers.None));
        Assert.Equal(
            ViewportModifiers.Shift | ViewportModifiers.Control | ViewportModifiers.Alt | ViewportModifiers.Meta,
            ScanCodeMap.ToViewportModifiers(KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta));
        Assert.Equal(ViewportModifiers.Control, ScanCodeMap.ToViewportModifiers(KeyModifiers.Control));
    }

    [Theory]
    [InlineData(PhysicalKey.ShiftLeft, KeyModifiers.None, true, ViewportModifiers.Shift)]
    [InlineData(PhysicalKey.ShiftLeft, KeyModifiers.Shift, true, ViewportModifiers.Shift)]
    [InlineData(PhysicalKey.ShiftRight, KeyModifiers.Shift, false, ViewportModifiers.None)]
    [InlineData(PhysicalKey.ShiftLeft, KeyModifiers.None, false, ViewportModifiers.None)]
    [InlineData(PhysicalKey.ControlRight, KeyModifiers.Shift, true, ViewportModifiers.Shift | ViewportModifiers.Control)]
    [InlineData(PhysicalKey.AltLeft, KeyModifiers.Alt | KeyModifiers.Control, false, ViewportModifiers.Control)]
    [InlineData(PhysicalKey.MetaLeft, KeyModifiers.None, true, ViewportModifiers.Meta)]
    [InlineData(PhysicalKey.A, KeyModifiers.Control, true, ViewportModifiers.Control)]
    [InlineData(PhysicalKey.A, KeyModifiers.Control, false, ViewportModifiers.Control)]
    public void ScanCodeMap_ResolvesKeyModifiersConsistently(
        PhysicalKey key, KeyModifiers current, bool keyDown, ViewportModifiers expected)
    {
        Assert.Equal(expected, ScanCodeMap.ResolveKeyModifiers(current, key, keyDown));
    }

    // ---------------- 画面区域与归一化坐标 ----------------

    [Fact]
    public void FitImage_LetterboxesWideFrame()
    {
        var rect = ViewportGeometry.FitImage(new Size(800, 600), 1600, 900);
        Assert.Equal(0, rect.X, 6);
        Assert.Equal(75, rect.Y, 6);
        Assert.Equal(800, rect.Width, 6);
        Assert.Equal(450, rect.Height, 6);
    }

    [Fact]
    public void FitImage_PillarboxesTallFrame()
    {
        var rect = ViewportGeometry.FitImage(new Size(400, 400), 100, 200);
        Assert.Equal(100, rect.X, 6);
        Assert.Equal(0, rect.Y, 6);
        Assert.Equal(200, rect.Width, 6);
        Assert.Equal(400, rect.Height, 6);
    }

    [Fact]
    public void FitImage_UpscalesSmallFrame()
    {
        var rect = ViewportGeometry.FitImage(new Size(640, 480), 320, 240);
        Assert.Equal(new Rect(0, 0, 640, 480), rect);
    }

    [Theory]
    [InlineData(0, 100, 10, 10)]
    [InlineData(100, 0, 10, 10)]
    [InlineData(100, 100, 0, 10)]
    [InlineData(100, 100, 10, -1)]
    public void FitImage_InvalidInput_ReturnsEmpty(double areaWidth, double areaHeight, int imageWidth, int imageHeight)
    {
        Assert.Equal(default, ViewportGeometry.FitImage(new Size(areaWidth, areaHeight), imageWidth, imageHeight));
    }

    [Fact]
    public void FitImage_InfiniteArea_ReturnsEmpty()
    {
        Assert.Equal(default, ViewportGeometry.FitImage(new Size(double.PositiveInfinity, 100), 10, 10));
    }

    [Fact]
    public void TryNormalize_MapsPointsInsideImage()
    {
        var image = new Rect(0, 75, 800, 450);

        Assert.True(ViewportGeometry.TryNormalize(new Point(400, 300), image, clamp: false, out double x, out double y));
        Assert.Equal(0.5, x, 6);
        Assert.Equal(0.5, y, 6);

        Assert.True(ViewportGeometry.TryNormalize(new Point(0, 75), image, clamp: false, out x, out y));
        Assert.Equal(0, x, 6);
        Assert.Equal(0, y, 6);

        Assert.True(ViewportGeometry.TryNormalize(new Point(800, 525), image, clamp: false, out x, out y));
        Assert.Equal(1, x, 6);
        Assert.Equal(1, y, 6);

        Assert.True(ViewportGeometry.TryNormalize(new Point(200, 187.5), image, clamp: false, out x, out y));
        Assert.Equal(0.25, x, 6);
        Assert.Equal(0.25, y, 6);
    }

    [Fact]
    public void TryNormalize_IgnoresPointsInBlackBars()
    {
        var image = new Rect(0, 75, 800, 450);
        Assert.False(ViewportGeometry.TryNormalize(new Point(400, 30), image, clamp: false, out _, out _));
        Assert.False(ViewportGeometry.TryNormalize(new Point(400, 560), image, clamp: false, out _, out _));
        Assert.False(ViewportGeometry.TryNormalize(new Point(-1, 300), image, clamp: false, out _, out _));
    }

    [Fact]
    public void TryNormalize_ClampsWhenDragging()
    {
        var image = new Rect(100, 0, 200, 400);
        Assert.True(ViewportGeometry.TryNormalize(new Point(50, -20), image, clamp: true, out double x, out double y));
        Assert.Equal(0, x, 6);
        Assert.Equal(0, y, 6);
        Assert.True(ViewportGeometry.TryNormalize(new Point(350, 500), image, clamp: true, out x, out y));
        Assert.Equal(1, x, 6);
        Assert.Equal(1, y, 6);
    }

    [Fact]
    public void TryNormalize_EmptyImage_ReturnsFalse()
    {
        Assert.False(ViewportGeometry.TryNormalize(new Point(1, 1), default, clamp: true, out _, out _));
    }

    [Fact]
    public void ToPhysicalSize_RoundsAndKeepsAtLeastOnePixel()
    {
        Assert.Equal(new PixelSize(151, 76), ViewportGeometry.ToPhysicalSize(new Size(100.4, 50.6), 1.5));
        Assert.Equal(new PixelSize(1, 1), ViewportGeometry.ToPhysicalSize(new Size(0, 0), 2));
        Assert.Equal(new PixelSize(1, 1), ViewportGeometry.ToPhysicalSize(new Size(double.NaN, double.PositiveInfinity), 1));
        Assert.Equal(new PixelSize(300, 200), ViewportGeometry.ToPhysicalSize(new Size(300, 200), double.NaN));
        Assert.Equal(new PixelSize(600, 400), ViewportGeometry.ToPhysicalSize(new Size(300, 200), 2));
    }

    [Fact]
    public void ToPhysicalPoint_ScalesCoordinates()
    {
        Assert.Equal(new PixelPoint(150, 75), ViewportGeometry.ToPhysicalPoint(new Point(100, 50), 1.5));
        Assert.Equal(new PixelPoint(10, 20), ViewportGeometry.ToPhysicalPoint(new Point(10, 20), 0));
    }

    [Theory]
    [InlineData(PointerUpdateKind.LeftButtonPressed, "left")]
    [InlineData(PointerUpdateKind.LeftButtonReleased, "left")]
    [InlineData(PointerUpdateKind.RightButtonPressed, "right")]
    [InlineData(PointerUpdateKind.MiddleButtonReleased, "middle")]
    [InlineData(PointerUpdateKind.XButton1Pressed, "x1")]
    [InlineData(PointerUpdateKind.XButton2Released, "x2")]
    [InlineData(PointerUpdateKind.Other, null)]
    public void GetButtonName_MapsPointerButtons(PointerUpdateKind kind, string? expected)
    {
        Assert.Equal(expected, ViewportGeometry.GetButtonName(kind));
    }

    [Fact]
    public void ToWheelDelta_UpAndRightArePositive()
    {
        Assert.Equal((0d, 1d), ViewportGeometry.ToWheelDelta(new Vector(0, 1)));
        Assert.Equal((0d, -2d), ViewportGeometry.ToWheelDelta(new Vector(0, -2)));
        // Avalonia 的 Delta.X 向左为正
        Assert.Equal((-1d, 0d), ViewportGeometry.ToWheelDelta(new Vector(1, 0)));
        Assert.Equal((0.5d, 0d), ViewportGeometry.ToWheelDelta(new Vector(-0.5, 0)));
    }

    // ---------------- 输入通知队列 ----------------

    [Fact]
    public async Task InputQueue_SendsInOrderAndCoalescesPendingMoves()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new ConcurrentQueue<EventViewportInputParams>();
        var allSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool first = true;

        using var queue = new ViewportInputQueue(async (_, input) =>
        {
            if (first)
            {
                first = false;
                await gate.Task;
            }
            sent.Enqueue(input);
            if (input.Kind == ViewportInputKinds.KeyUp)
            {
                allSent.TrySetResult();
            }
        });

        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.KeyDown, ScanCode = 0x1E });
        await WaitUntilAsync(() => queue.PendingCount == 0);
        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.MouseMove, X = 0.1 });
        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.MouseMove, X = 0.2 });
        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.MouseMove, X = 0.3 });
        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.MouseDown, X = 0.3, Button = "left" });
        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.KeyUp, ScanCode = 0x1E });
        Assert.Equal(3, queue.PendingCount);

        gate.SetResult();
        await allSent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var kinds = sent.Select(i => i.Kind).ToArray();
        Assert.Equal(
            [ViewportInputKinds.KeyDown, ViewportInputKinds.MouseMove, ViewportInputKinds.MouseDown, ViewportInputKinds.KeyUp],
            kinds);
        Assert.Equal(0.3, sent.ElementAt(1).X, 6);
    }

    [Fact]
    public async Task InputQueue_SendFailureIsSilent()
    {
        var sent = new ConcurrentQueue<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = new ViewportInputQueue((_, input) =>
        {
            if (input.Kind == ViewportInputKinds.KeyDown)
            {
                throw new IOException("管道已断开");
            }
            sent.Enqueue(input.Kind);
            done.TrySetResult();
            return Task.CompletedTask;
        });

        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.KeyDown });
        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.KeyUp });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([ViewportInputKinds.KeyUp], sent.ToArray());
    }

    [Fact]
    public void InputQueue_DropsEverythingAfterDispose()
    {
        int calls = 0;
        var queue = new ViewportInputQueue((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        queue.Dispose();
        queue.Enqueue(PluginId, new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.KeyDown });
        Assert.Equal(0, queue.PendingCount);
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    // ---------------- 宿主控制器（shared_memory） ----------------

    [AvaloniaFact]
    public void Controller_SharedMemory_ReturnsSharedMemoryHost()
    {
        var window = new Window { Width = 400, Height = 300 };
        using var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask, null, ViewportHostMode.SharedMemory);

        var host = controller.GetOrCreateHost(PluginId, MenuId);
        Assert.Equal(ViewportModes.SharedMemory, host.Mode);
        Assert.Equal(0, host.Hwnd);
        Assert.True(host.Width >= 1);
        Assert.True(host.Height >= 1);
        Assert.Equal([ViewportFeatures.Popout, ViewportFeatures.Cursor], host.Features!);
        Assert.True(host.HasFeature(ViewportFeatures.Popout));
        Assert.True(host.HasFeature(ViewportFeatures.Cursor));

        // 页面拿到的是槽位的包装控件（同一槽位始终同一个实例），未弹出时承载共享内存画面控件
        var element = controller.CreateViewportElement(PluginId, MenuId);
        var slotHost = Assert.IsType<ViewportSlotHost>(element);
        Assert.False(slotHost.IsPoppedOut);
        var surface = Assert.IsType<SharedMemoryViewportControl>(slotHost.Child);
        Assert.Same(surface, controller.GetSurfaceControl(PluginId, MenuId));
        Assert.Same(surface, controller.GetElement(PluginId, MenuId));
        Assert.True(surface.Focusable);
        Assert.Same(element, controller.CreateViewportElement(PluginId, MenuId));
        Assert.Null(surface.FrameSize);
        window.Close();
    }

    [Fact]
    public void ViewportHostResult_FeaturesAreOptional_AndSnakeCase()
    {
        // 旧宿主不返回 features：视为都不支持
        var legacy = System.Text.Json.JsonSerializer.Deserialize<UiGetViewportHostResult>(
            """{"hwnd":0,"width":10,"height":10,"mode":"shared_memory"}""", IpcJsonContext.Options)!;
        Assert.Null(legacy.Features);
        Assert.False(legacy.HasFeature(ViewportFeatures.Popout));

        var json = System.Text.Json.JsonSerializer.Serialize(
            new UiGetViewportHostResult { Mode = ViewportModes.Hwnd, Features = [ViewportFeatures.Popout, ViewportFeatures.Cursor] },
            IpcJsonContext.Options);
        Assert.Contains("\"features\":[\"popout\",\"cursor\"]", json);

        var input = System.Text.Json.JsonSerializer.Serialize(
            new EventViewportInputParams { MenuId = MenuId, Kind = ViewportInputKinds.MouseDown, Button = "left", ClickCount = 2 },
            IpcJsonContext.Options);
        Assert.Contains("\"click_count\":2", input);
        // 旧插件 / 旧宿主缺省 click_count 时为 0
        var parsed = System.Text.Json.JsonSerializer.Deserialize<EventViewportInputParams>("""{"menu_id":"m","kind":"mouse_down"}""", IpcJsonContext.Options)!;
        Assert.Equal(0, parsed.ClickCount);
    }

    [AvaloniaFact]
    public void Controller_Hwnd_ReportsHwndModeAndRejectsSharedMemory()
    {
        var window = new Window { Width = 400, Height = 300 };
        using var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask, null, ViewportHostMode.Hwnd);

        var host = controller.GetOrCreateHost(PluginId, MenuId);
        Assert.Equal(ViewportModes.Hwnd, host.Mode);
        Assert.True(host.Width >= 1);
        // hwnd 模式同样声明两项能力（cursor 由插件自绘，宿主忽略 ui.viewportCursor）
        Assert.Equal([ViewportFeatures.Popout, ViewportFeatures.Cursor], host.Features!);
        var slotHost = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
        Assert.IsType<HwndViewportPlaceholder>(slotHost.Child);
        Assert.Null(controller.GetSurfaceControl(PluginId, MenuId));

        var attach = controller.AttachSurfaceAsync(PluginId, MenuId, Path.Combine(Path.GetTempPath(), "none.etvp"));
        Assert.True(attach.IsFaulted);
        Assert.IsType<NotSupportedException>(attach.Exception!.InnerException);

        // 光标通知在 hwnd 模式被忽略（不抛异常、不创建画面控件）
        controller.OnCursor(PluginId, new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.System, ShapeId = 1 });
        Assert.Null(controller.GetSurfaceControl(PluginId, MenuId));
        window.Close();
    }

    [AvaloniaFact]
    public void Controller_DefaultMode_MatchesPlatform()
    {
        var window = new Window();
        using var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var expected = OperatingSystem.IsWindows() ? ViewportModes.Hwnd : ViewportModes.SharedMemory;
        Assert.Equal(expected, controller.GetOrCreateHost(PluginId, MenuId).Mode);
        window.Close();
    }

    [AvaloniaFact]
    public void Controller_AttachSurface_InvalidFile_Throws()
    {
        var path = NewFramePath();
        File.WriteAllBytes(path, new byte[64]);
        var window = new Window();
        try
        {
            using var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask, null, ViewportHostMode.SharedMemory);
            var attach = controller.AttachSurfaceAsync(PluginId, MenuId, path);
            Assert.True(attach.IsFaulted);
            Assert.IsType<InvalidDataException>(attach.Exception!.InnerException);
            Assert.False(controller.GetSurfaceControl(PluginId, MenuId)?.HasSurface ?? false);
        }
        finally
        {
            window.Close();
            TryDelete(path);
        }
    }

    [AvaloniaFact]
    public async Task Controller_CopiesSharedMemoryFramesIntoBitmap()
    {
        var path = NewFramePath();
        var replacementPath = NewFramePath();
        var window = new Window { Width = 400, Height = 300 };
        var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask, null, ViewportHostMode.SharedMemory);
        try
        {
            using var writer = ViewportSharedBuffer.CreateWriter(path, 64, 64);
            await controller.AttachSurfaceAsync(PluginId, MenuId, path);
            var surface = controller.GetSurfaceControl(PluginId, MenuId);
            Assert.NotNull(surface);
            Assert.True(surface!.HasSurface);

            var (slot, seq) = WriteSolidFrame(writer, 32, 24);
            controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq, Width = 32, Height = 24 });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PixelSize(32, 24), surface.FrameSize);

            // 尺寸变化时重建位图
            (slot, seq) = WriteSolidFrame(writer, 48, 36);
            controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq, Width = 48, Height = 36 });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PixelSize(48, 36), surface.FrameSize);

            // 已被覆盖的序号（seq 不一致）不会替换当前画面
            controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq + 5, Width = 16, Height = 16 });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PixelSize(48, 36), surface.FrameSize);

            // 换用新的帧文件：序号从头计算
            using var replacement = ViewportSharedBuffer.CreateWriter(replacementPath, 64, 64);
            await controller.AttachSurfaceAsync(PluginId, MenuId, replacementPath);
            Assert.Same(surface, controller.GetSurfaceControl(PluginId, MenuId));
            (slot, seq) = WriteSolidFrame(replacement, 20, 10);
            Assert.Equal(1, seq);
            controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq, Width = 20, Height = 10 });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PixelSize(20, 10), surface.FrameSize);

            controller.Dispose();
            Assert.False(surface.HasSurface);
            Assert.Null(surface.FrameSize);
        }
        finally
        {
            controller.Dispose();
            window.Close();
            TryDelete(path);
            TryDelete(replacementPath);
        }
    }

    [AvaloniaFact]
    public void Controller_NotifiesVisibilityAndPhysicalSize()
    {
        var changes = new List<(string PluginId, EventViewportChangedParams Args)>();
        var window = new Window { Width = 500, Height = 400 };
        using var controller = new ViewportHostController(window, (pid, args) =>
        {
            changes.Add((pid, args));
            return Task.CompletedTask;
        }, null, ViewportHostMode.SharedMemory);

        controller.GetOrCreateHost(PluginId, MenuId);
        var element = controller.CreateViewportElement(PluginId, MenuId);
        var page = new Border { Padding = new Thickness(10), Child = element };
        window.Content = page;
        window.Show();
        try
        {
            Pump(window);

            var shown = Assert.Single(changes);
            Assert.Equal(PluginId, shown.PluginId);
            Assert.Equal(MenuId, shown.Args.MenuId);
            Assert.True(shown.Args.Visible);
            var expected = ViewportGeometry.ToPhysicalSize(element.Bounds.Size, window.RenderScaling);
            Assert.Equal(expected.Width, shown.Args.Width);
            Assert.Equal(expected.Height, shown.Args.Height);
            Assert.Equal(expected.Width, controller.GetOrCreateHost(PluginId, MenuId).Width);

            // 尺寸变化
            window.Width = 300;
            Pump(window);
            Assert.Equal(2, changes.Count);
            Assert.True(changes[1].Args.Visible);
            Assert.True(changes[1].Args.Width < shown.Args.Width);

            // 同一控件重新放进新页面（渲染器重绘时的做法）：不产生多余的隐藏 / 显示通知
            window.Content = null;
            page.Child = null;
            window.Content = new Border { Padding = new Thickness(10), Child = element };
            Pump(window);
            Assert.Equal(2, changes.Count);

            controller.HideAll();
            Assert.Equal(3, changes.Count);
            Assert.False(changes[2].Args.Visible);

            controller.HideAll();
            Assert.Equal(3, changes.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Controller_NewSlotHidesPreviousSlot()
    {
        var changes = new List<(string PluginId, EventViewportChangedParams Args)>();
        var window = new Window { Width = 500, Height = 400 };
        using var controller = new ViewportHostController(window, (pid, args) =>
        {
            changes.Add((pid, args));
            return Task.CompletedTask;
        }, null, ViewportHostMode.SharedMemory);

        window.Content = controller.CreateViewportElement(PluginId, "first");
        window.Show();
        try
        {
            Pump(window);
            Assert.Single(changes);

            var second = controller.CreateViewportElement(PluginId, "second");
            Assert.Equal(2, changes.Count);
            Assert.Equal("first", changes[1].Args.MenuId);
            Assert.False(changes[1].Args.Visible);

            window.Content = second;
            Pump(window);
            Assert.Equal(3, changes.Count);
            Assert.Equal("second", changes[2].Args.MenuId);
            Assert.True(changes[2].Args.Visible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Controller_ForwardsPointerAndKeyboardInput()
    {
        var path = NewFramePath();
        var inputs = new ConcurrentQueue<(string PluginId, EventViewportInputParams Input)>();
        var window = new Window { Width = 400, Height = 400 };
        var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask, (pid, input) =>
        {
            inputs.Enqueue((pid, input));
            return Task.CompletedTask;
        }, ViewportHostMode.SharedMemory);
        try
        {
            var element = controller.CreateViewportElement(PluginId, MenuId);
            window.Content = element;
            window.Show();
            Pump(window);

            using var writer = ViewportSharedBuffer.CreateWriter(path, 128, 128);
            await controller.AttachSurfaceAsync(PluginId, MenuId, path);
            var (slot, seq) = WriteSolidFrame(writer, 100, 50);
            controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq, Width = 100, Height = 50 });
            Pump(window);

            var surface = controller.GetSurfaceControl(PluginId, MenuId)!;
            Assert.Same(surface, Assert.IsType<ViewportSlotHost>(element).Child);
            // 400×400 的控件里 100×50 的画面：图像区域为 (0,100)-(400,300)
            Assert.Equal(new Rect(0, 100, 400, 200), surface.ImageRect);

            // 黑边上的点击被忽略
            window.MouseDown(new Point(200, 50), MouseButton.Left);
            window.MouseUp(new Point(200, 50), MouseButton.Left);

            window.MouseMove(new Point(100, 150));
            window.MouseDown(new Point(200, 200), MouseButton.Left);
            window.MouseUp(new Point(200, 200), MouseButton.Left);
            window.MouseWheel(new Point(300, 250), new Vector(0, 1));
            Pump(window);
            Assert.True(surface.IsFocused);

            window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
            window.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            window.KeyRelease(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);

            await WaitUntilAsync(() => inputs.Count(i => i.Input.Kind == ViewportInputKinds.KeyUp) >= 2, window);

            var received = inputs.ToArray();
            Assert.All(received, i => Assert.Equal(PluginId, i.PluginId));
            Assert.All(received, i => Assert.Equal(MenuId, i.Input.MenuId));

            var sequence = received.Select(i => i.Input).Where(i => i.Kind != ViewportInputKinds.MouseMove).ToArray();
            Assert.Equal(
                [ViewportInputKinds.MouseDown, ViewportInputKinds.MouseUp, ViewportInputKinds.Wheel,
                 ViewportInputKinds.KeyDown, ViewportInputKinds.KeyUp, ViewportInputKinds.KeyDown, ViewportInputKinds.KeyUp],
                sequence.Select(i => i.Kind).ToArray());

            var down = sequence[0];
            Assert.Equal("left", down.Button);
            Assert.Equal(0.5, down.X, 6);
            Assert.Equal(0.5, down.Y, 6);
            Assert.Equal(1, down.ClickCount);
            Assert.Equal(0, sequence[1].ClickCount);
            Assert.All(sequence.Skip(2), i => Assert.Equal(0, i.ClickCount));

            var wheel = sequence[2];
            Assert.Equal(0.75, wheel.X, 6);
            Assert.Equal(0.75, wheel.Y, 6);
            Assert.Equal(1, wheel.DeltaY, 6);

            Assert.Equal(0x1E, sequence[3].ScanCode);
            Assert.False(sequence[3].Extended);
            Assert.Equal(0x48, sequence[5].ScanCode);
            Assert.True(sequence[5].Extended);

            var move = received.Select(i => i.Input).First(i => i.Kind == ViewportInputKinds.MouseMove);
            Assert.Equal(0.25, move.X, 6);
            Assert.Equal(0.25, move.Y, 6);
        }
        finally
        {
            controller.Dispose();
            window.Close();
            TryDelete(path);
        }
    }

    [AvaloniaFact]
    public async Task Controller_MouseDown_ReportsClickCount()
    {
        var path = NewFramePath();
        var inputs = new ConcurrentQueue<EventViewportInputParams>();
        var window = new Window { Width = 400, Height = 400 };
        var controller = new ViewportHostController(window, (_, _) => Task.CompletedTask, (_, input) =>
        {
            inputs.Enqueue(input);
            return Task.CompletedTask;
        }, ViewportHostMode.SharedMemory);
        try
        {
            window.Content = controller.CreateViewportElement(PluginId, MenuId);
            window.Show();
            using var writer = ViewportSharedBuffer.CreateWriter(path, 64, 64);
            await controller.AttachSurfaceAsync(PluginId, MenuId, path);
            var (slot, seq) = WriteSolidFrame(writer, 40, 40);
            controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, Slot = slot, Seq = seq, Width = 40, Height = 40 });
            Pump(window);

            // 同一位置快速点击两次：第二次按下为双击（插件据此在未远控时切换独立窗口）
            window.MouseDown(new Point(200, 200), MouseButton.Left);
            window.MouseUp(new Point(200, 200), MouseButton.Left);
            window.MouseDown(new Point(200, 200), MouseButton.Left);
            window.MouseUp(new Point(200, 200), MouseButton.Left);
            await WaitUntilAsync(() => inputs.Count(i => i.Kind == ViewportInputKinds.MouseUp) >= 2, window);

            var downs = inputs.Where(i => i.Kind == ViewportInputKinds.MouseDown).ToArray();
            Assert.Equal(2, downs.Length);
            Assert.Equal(1, downs[0].ClickCount);
            Assert.Equal(2, downs[1].ClickCount);
            Assert.All(inputs.Where(i => i.Kind != ViewportInputKinds.MouseDown), i => Assert.Equal(0, i.ClickCount));
        }
        finally
        {
            controller.Dispose();
            window.Close();
            TryDelete(path);
        }
    }

    // ---------------- 托盘 ----------------

    [Theory]
    [InlineData("method return time=1.0 sender=org.freedesktop.DBus -> destination=:1.9 serial=3 reply_serial=2\n   boolean true\n", true)]
    [InlineData("method return time=1.0 sender=org.freedesktop.DBus -> destination=:1.9 serial=3 reply_serial=2\n   boolean false\n", false)]
    [InlineData("(true,)\n", true)]
    [InlineData("(false,)\n", false)]
    [InlineData("b true\n", true)]
    [InlineData("b false\n", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LinuxStatusNotifier_ParsesNameHasOwnerOutput(string? output, bool expected)
    {
        Assert.Equal(expected, LinuxStatusNotifier.ParseNameHasOwnerOutput(output));
    }

    [AvaloniaFact]
    public void TrayIconService_TracksAutoStartStateAndDisposes()
    {
        bool autoStart = false;
        int shows = 0;
        var tray = new TrayIconService(() => shows++, () => autoStart, () => autoStart = !autoStart, () => { });
        try
        {
            tray.UpdateAutoStartState();
            autoStart = true;
            tray.UpdateAutoStartState();
            if (!OperatingSystem.IsLinux())
            {
                Assert.True(tray.IsAvailable);
            }
        }
        finally
        {
            tray.Dispose();
        }
        Assert.False(tray.IsAvailable);
        tray.Dispose();
        Assert.Equal(0, shows);
    }

    [AvaloniaFact]
    public void TrayIconService_IncludesRestartMenuItemWhenCallbackProvided()
    {
        int restarts = 0;
        var tray = new TrayIconService(() => { }, () => false, () => { }, () => { }, onRestart: () => restarts++);
        try
        {
            if (tray.Menu is { } menu)
            {
                var headers = menu.Items.OfType<NativeMenuItem>().Select(i => i.Header).ToList();
                Assert.Contains(headers, h => h is "重启软件" or "Restart");
            }
        }
        finally
        {
            tray.Dispose();
        }
        Assert.Equal(0, restarts);
    }

    [AvaloniaFact]
    public void TrayIconService_RendersIconBitmapAtRequestedSize()
    {
        using var bitmap = TrayIconService.RenderIconBitmap(32);
        Assert.Equal(new PixelSize(32, 32), bitmap.PixelSize);
        Assert.NotNull(TrayIconService.CreateAppIcon());
        Assert.Throws<ArgumentOutOfRangeException>(() => TrayIconService.RenderIconBitmap(0));
    }

    // ---------------- 辅助 ----------------

    private static (int Slot, long Seq) WriteSolidFrame(ViewportSharedBuffer writer, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x40;
            pixels[i + 1] = 0x80;
            pixels[i + 2] = 0xC0;
            pixels[i + 3] = 0xFF;
        }
        return writer.WriteFrame(pixels, width, height, width * 4);
    }

    private static string NewFramePath() =>
        Path.Combine(Path.GetTempPath(), $"etvp-test-{Guid.NewGuid():N}.bin");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private static void Pump(Window window)
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Window? window = null)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("等待条件超时。");
            }
            if (window is not null)
            {
                Dispatcher.UIThread.RunJobs();
            }
            await Task.Delay(10);
        }
    }
}
