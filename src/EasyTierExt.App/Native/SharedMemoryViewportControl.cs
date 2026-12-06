using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using EasyTierExt.Contracts.Ipc;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Native;

/// <summary>
/// shared_memory 模式的 viewport 控件（Linux / macOS）：
/// 读取插件写入共享内存的 BGRA 帧，等比缩放居中绘制在黑底上；并把控件上的键鼠操作转成 event.viewportInput。
/// 光标（ui.viewportCursor）：default 恢复箭头；system 在图像区域内把系统光标换成插件给的形状；overlay 在画面上叠加绘制形状。
/// </summary>
public sealed class SharedMemoryViewportControl : Control
{
    private static string WaitingText => Tr("等待画面...", "Waiting for video...");

    /// <summary>shape_id = 0（本机默认箭头）在叠加绘制时按 32×32 的标准光标计算尺寸，热点在左上角。</summary>
    private const int DefaultArrowCellSize = 32;

    private static readonly IBrush WaitingBrush = new SolidColorBrush(Color.FromRgb(156, 163, 175));

    // 标准箭头轮廓（32×32 光标单元内的像素坐标，热点为 (0,0)）
    private static readonly Point[] DefaultArrowOutline =
    [
        new(0, 0), new(0, 17), new(4, 13), new(7, 19.5), new(9.5, 18.5), new(6.6, 12.2), new(12, 12.2)
    ];

    private static Cursor? s_hiddenCursor;

    private readonly string _menuId;
    private readonly Action<EventViewportInputParams>? _sendInput;

    // 最新帧通知（任意线程写入，UI 线程读取）
    private readonly object _frameLock = new();
    private int _pendingSlot = -1;
    private long _pendingSeq;
    private int _frameScheduled;

    // 最新光标通知（任意线程写入，UI 线程读取）：状态只保留最新一条，形状定义按顺序全部保留
    private readonly object _cursorLock = new();
    private readonly List<(long Id, ViewportCursorShape Shape)> _pendingShapes = [];
    private CursorState? _pendingCursor;
    private int _cursorScheduled;

    // 以下字段只在 UI 线程访问
    private ViewportSharedBuffer? _reader;
    private long _lastSeq;
    private WriteableBitmap? _front;
    private WriteableBitmap? _back;
    private FormattedText? _waitingText;
    private readonly HashSet<string> _pressedButtons = new(StringComparer.Ordinal);
    private double _lastX = 0.5;
    private double _lastY = 0.5;
    private WindowBase? _hostWindow;
    private volatile bool _closed;
    private readonly bool _externalFrames;
    private PixelSize? _externalFrameSize;

    private readonly ViewportCursorCache _cursorShapes = new();
    private CursorState _cursor = CursorState.Default;
    private Cursor? _appliedCursor;
    private long _appliedCursorShapeId;
    private bool _pointerInImage;

    /// <param name="externalFrames">
    /// true = shared_texture 模式：画面由下层的 <see cref="SharedTextureViewportView"/> 显示，本控件透明，只负责光标叠加、输入与“等待画面...”；
    /// 帧尺寸由 <see cref="SetExternalFrame"/> 给出。
    /// </param>
    public SharedMemoryViewportControl(string pluginId, string menuId, Action<EventViewportInputParams>? sendInput, bool externalFrames = false)
    {
        PluginId = pluginId;
        _menuId = menuId;
        _sendInput = sendInput;
        _externalFrames = externalFrames;
        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
    }

    public string PluginId { get; }

    public string MenuId => _menuId;

    /// <summary>当前显示帧的像素尺寸；尚无画面时为 null。</summary>
    public PixelSize? FrameSize => _front?.PixelSize ?? _externalFrameSize;

    /// <summary>shared_texture 模式（画面在下层显示）。</summary>
    public bool ExternalFrames => _externalFrames;

    /// <summary>是否已登记共享内存帧文件。</summary>
    public bool HasSurface => _reader is not null;

    /// <summary>当前帧在控件内的显示区域（DIP）；尚无画面时为空矩形。</summary>
    public Rect ImageRect => FrameSize is { } size
        ? ViewportGeometry.FitImage(Bounds.Size, size.Width, size.Height)
        : default;

    /// <summary>
    /// shared_texture 模式：插件登记了新的纹理（UI 线程）。与 <see cref="AttachSurface"/> 一样清空光标形状缓存（插件重新附带）；
    /// <paramref name="size"/> 为 null 表示纹理已释放（回到“等待画面...”）。
    /// </summary>
    public void SetExternalFrame(PixelSize? size)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!_externalFrames) throw new InvalidOperationException(Tr("该画面控件不是 shared_texture 模式。", "This view is not in shared_texture mode."));
        if (_closed) throw new ObjectDisposedException(nameof(SharedMemoryViewportControl));
        _externalFrameSize = size is { Width: > 0, Height: > 0 } s ? s : null;
        ReleaseCursorShapes(_cursorShapes.Clear());
        UpdateSystemCursor();
        InvalidateVisual();
    }

    /// <summary>换用新的帧文件（UI 线程）。旧文件的映射随即释放，新文件的帧序号从头计算。</summary>
    public void AttachSurface(ViewportSharedBuffer reader)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(reader);
        if (_closed)
        {
            reader.Dispose();
            throw new ObjectDisposedException(nameof(SharedMemoryViewportControl));
        }

        var old = _reader;
        _reader = reader;
        _lastSeq = 0;
        lock (_frameLock)
        {
            _pendingSlot = -1;
            _pendingSeq = 0;
        }
        if (old is not null && !ReferenceEquals(old, reader))
        {
            old.Dispose();
        }

        // 插件按“自本次 attachViewportSurface 以来已发送的 shape_id”附带形状：重新登记后旧形状作废
        ReleaseCursorShapes(_cursorShapes.Clear());
        UpdateSystemCursor();
        InvalidateVisual();
    }

    /// <summary>插件写好了一帧（可在任意线程调用）：只记录最新的槽位与序号，合并后在 UI 线程拷贝。</summary>
    public void NotifyFrame(int slot, long seq)
    {
        if (slot < 0 || slot >= ViewportSharedBuffer.SlotCount || seq <= 0)
        {
            return;
        }

        lock (_frameLock)
        {
            _pendingSlot = slot;
            _pendingSeq = seq;
        }

        if (Interlocked.Exchange(ref _frameScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(ProcessPendingFrame, DispatcherPriority.Render);
        }
    }

    /// <summary>
    /// 插件已停止或退出（UI 线程）：释放帧文件映射与位图、恢复默认光标，画面回到“等待画面...”。
    /// 与 <see cref="Close"/> 不同，控件仍可使用：插件重新启动后可以再次 <see cref="AttachSurface"/>。
    /// （插件删除帧文件后，宿主的映射仍会让它占着内存，直到这里释放。）
    /// </summary>
    public void DetachSurface()
    {
        Dispatcher.UIThread.VerifyAccess();
        var reader = _reader;
        _reader = null;
        _lastSeq = 0;
        _externalFrameSize = null;
        lock (_frameLock)
        {
            _pendingSlot = -1;
            _pendingSeq = 0;
        }
        reader?.Dispose();
        _front?.Dispose();
        _back?.Dispose();
        _front = null;
        _back = null;
        _pressedButtons.Clear();
        ResetCursor();
    }

    /// <summary>释放帧文件映射、位图与光标（控制器 Dispose 时调用，UI 线程）。</summary>
    public void Close()
    {
        _closed = true;
        var reader = _reader;
        _reader = null;
        reader?.Dispose();
        _front?.Dispose();
        _back?.Dispose();
        _front = null;
        _back = null;
        _pressedButtons.Clear();
        lock (_cursorLock)
        {
            _pendingShapes.Clear();
            _pendingCursor = null;
        }
        _cursor = CursorState.Default;
        ApplyCursor(null, 0);
        ReleaseCursorShapes(_cursorShapes.Clear());
        InvalidateVisual();
    }

    /// <summary>立即处理挂起的帧（测试用；正常情况下由 UI 线程调度执行）。</summary>
    internal void ProcessPendingFrame()
    {
        Interlocked.Exchange(ref _frameScheduled, 0);

        int slot;
        long seq;
        lock (_frameLock)
        {
            slot = _pendingSlot;
            seq = _pendingSeq;
        }

        var reader = _reader;
        if (reader is null || slot < 0 || seq <= 0 || seq == _lastSeq)
        {
            return;
        }
        if (!reader.TryPeekFrameSize(slot, seq, out int width, out int height))
        {
            return;
        }

        WriteableBitmap target;
        try
        {
            target = EnsureBackBuffer(width, height);
        }
        catch
        {
            return;
        }

        bool copied;
        int readWidth;
        int readHeight;
        using (var framebuffer = target.Lock())
        {
            copied = CopyFrame(reader, slot, seq, framebuffer, out readWidth, out readHeight);
        }
        if (!copied || readWidth != width || readHeight != height)
        {
            return;
        }

        // 双缓冲：新帧写入后台位图再交换，渲染线程正在使用的位图不会被改写，且每帧引用变化保证重绘
        var previousSize = _front?.PixelSize;
        _back = _front;
        _front = target;
        _lastSeq = seq;
        if (previousSize != target.PixelSize)
        {
            // 帧尺寸变化：图像区域与光标缩放比例随之变化
            UpdateSystemCursor();
        }
        InvalidateVisual();
    }

    private WriteableBitmap EnsureBackBuffer(int width, int height)
    {
        if (_back is { } back && back.PixelSize.Width == width && back.PixelSize.Height == height)
        {
            return back;
        }
        _back?.Dispose();
        _back = null;
        // 采集画面的 alpha 通道常为 0，按不透明处理
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        _back = bitmap;
        return bitmap;
    }

    private static unsafe bool CopyFrame(
        ViewportSharedBuffer reader, int slot, long seq, ILockedFramebuffer framebuffer, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (framebuffer.Address == IntPtr.Zero || framebuffer.RowBytes <= 0)
        {
            return false;
        }
        long length = (long)framebuffer.RowBytes * framebuffer.Size.Height;
        if (length <= 0 || length > int.MaxValue)
        {
            return false;
        }
        var destination = new Span<byte>((void*)framebuffer.Address, (int)length);
        return reader.TryReadFrame(slot, seq, destination, framebuffer.RowBytes, out width, out height);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        // shared_texture：透明（下层显示画面），透明填充仍参与命中测试
        context.FillRectangle(_externalFrames ? Brushes.Transparent : Brushes.Black, bounds);

        if (_externalFrames && _externalFrameSize is { } external)
        {
            var dest = ViewportGeometry.FitImage(bounds.Size, external.Width, external.Height);
            if (dest.Width > 0 && dest.Height > 0)
            {
                RenderCursorOverlay(context, dest, external);
            }
            return;
        }

        if (_front is { } bitmap)
        {
            var size = bitmap.PixelSize;
            var dest = ViewportGeometry.FitImage(bounds.Size, size.Width, size.Height);
            if (dest.Width > 0 && dest.Height > 0)
            {
                context.DrawImage(bitmap, new Rect(0, 0, size.Width, size.Height), dest);
                RenderCursorOverlay(context, dest, size);
            }
            return;
        }

        _waitingText ??= new FormattedText(
            WaitingText,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            14,
            WaitingBrush);
        var origin = new Point(
            Math.Max(0, (bounds.Width - _waitingText.Width) / 2),
            Math.Max(0, (bounds.Height - _waitingText.Height) / 2));
        context.DrawText(_waitingText, origin);
    }

    #region 输入

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 控件可能在主窗口与独立窗口之间移动：每次挂接都订阅所在窗口
        if (TopLevel.GetTopLevel(this) is WindowBase window)
        {
            _hostWindow = window;
            window.Deactivated += OnHostWindowDeactivated;
            window.ScalingChanged += OnHostWindowScalingChanged;
        }
        UpdateSystemCursor();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow.ScalingChanged -= OnHostWindowScalingChanged;
            _hostWindow = null;
        }
        ReleasePressedButtons();
        _pointerInImage = false;
        UpdateSystemCursor();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHostWindowScalingChanged(object? sender, EventArgs e)
    {
        // DPI 变化：系统光标位图按新的物理像素尺寸重建
        UpdateSystemCursor();
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateSystemCursor();
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        TrackPointer(e.GetPosition(this));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_pointerInImage)
        {
            _pointerInImage = false;
            UpdateSystemCursor();
        }
    }

    /// <summary>记录指针是否在图像区域内（system 模式只在图像区域内换光标，黑边上为箭头）。</summary>
    private void TrackPointer(Point position)
    {
        var image = ImageRect;
        bool inside = image.Width > 0 && image.Height > 0 && image.Contains(position);
        if (inside != _pointerInImage)
        {
            _pointerInImage = inside;
            UpdateSystemCursor();
        }
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        // 窗口失活后收不到按键抬起：让插件释放所有仍按下的键与按钮
        ReleasePressedButtons();
        if (IsKeyboardFocusWithin)
        {
            Send(new EventViewportInputParams { Kind = ViewportInputKinds.FocusLost });
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus(NavigationMethod.Pointer);

        var point = e.GetCurrentPoint(this);
        TrackPointer(point.Position);
        var button = ViewportGeometry.GetButtonName(point.Properties.PointerUpdateKind);
        if (button is null || !ViewportGeometry.TryNormalize(point.Position, ImageRect, clamp: false, out double x, out double y))
        {
            return;
        }

        _pressedButtons.Add(button);
        e.Pointer.Capture(this);
        Send(new EventViewportInputParams
        {
            Kind = ViewportInputKinds.MouseDown,
            X = x,
            Y = y,
            Button = button,
            Modifiers = ScanCodeMap.ToViewportModifiers(e.KeyModifiers),
            ClickCount = Math.Max(1, e.ClickCount)
        });
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        var point = e.GetCurrentPoint(this);
        var button = ViewportGeometry.GetButtonName(point.Properties.PointerUpdateKind);
        if (button is null || !_pressedButtons.Remove(button))
        {
            return;
        }

        // 在画面内按下的按钮，即使拖到画面外抬起也要通知（坐标夹到边缘），否则远端按钮会卡住
        ViewportGeometry.TryNormalize(point.Position, ImageRect, clamp: true, out double x, out double y);
        Send(new EventViewportInputParams
        {
            Kind = ViewportInputKinds.MouseUp,
            X = x,
            Y = y,
            Button = button,
            Modifiers = ScanCodeMap.ToViewportModifiers(e.KeyModifiers)
        });
        if (_pressedButtons.Count == 0 && ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var position = e.GetPosition(this);
        TrackPointer(position);
        bool dragging = _pressedButtons.Count > 0;
        if (!ViewportGeometry.TryNormalize(position, ImageRect, clamp: dragging, out double x, out double y))
        {
            return;
        }
        Send(new EventViewportInputParams
        {
            Kind = ViewportInputKinds.MouseMove,
            X = x,
            Y = y,
            Modifiers = ScanCodeMap.ToViewportModifiers(e.KeyModifiers)
        });
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        if (!ViewportGeometry.TryNormalize(e.GetPosition(this), ImageRect, clamp: false, out double x, out double y))
        {
            return;
        }
        var (deltaX, deltaY) = ViewportGeometry.ToWheelDelta(e.Delta);
        if (deltaX == 0 && deltaY == 0)
        {
            return;
        }
        Send(new EventViewportInputParams
        {
            Kind = ViewportInputKinds.Wheel,
            X = x,
            Y = y,
            DeltaX = deltaX,
            DeltaY = deltaY,
            Modifiers = ScanCodeMap.ToViewportModifiers(e.KeyModifiers)
        });
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        ReleasePressedButtons();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (SendKey(e, keyDown: true))
        {
            // 包括 Tab / 方向键：交给插件，不在宿主里移动焦点
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (SendKey(e, keyDown: false))
        {
            e.Handled = true;
        }
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        Send(new EventViewportInputParams { Kind = ViewportInputKinds.FocusLost });
    }

    private bool SendKey(KeyEventArgs e, bool keyDown)
    {
        if (!ScanCodeMap.TryGetScanCode(e.PhysicalKey, out int scanCode, out bool extended))
        {
            return false;
        }
        Send(new EventViewportInputParams
        {
            Kind = keyDown ? ViewportInputKinds.KeyDown : ViewportInputKinds.KeyUp,
            ScanCode = scanCode,
            Extended = extended,
            Modifiers = ScanCodeMap.ResolveKeyModifiers(e.KeyModifiers, e.PhysicalKey, keyDown)
        });
        return true;
    }

    /// <summary>为仍按下的按钮补发抬起（指针捕获丢失、窗口失活或控件移出界面时），位置沿用最后一次发送的坐标。</summary>
    private void ReleasePressedButtons()
    {
        if (_pressedButtons.Count == 0)
        {
            return;
        }
        var buttons = _pressedButtons.ToArray();
        _pressedButtons.Clear();
        foreach (var button in buttons)
        {
            Send(new EventViewportInputParams
            {
                Kind = ViewportInputKinds.MouseUp,
                X = _lastX,
                Y = _lastY,
                Button = button
            });
        }
    }

    private void Send(EventViewportInputParams input)
    {
        if (_closed || _sendInput is null)
        {
            return;
        }
        if (input.Kind is ViewportInputKinds.MouseMove or ViewportInputKinds.MouseDown
            or ViewportInputKinds.MouseUp or ViewportInputKinds.Wheel)
        {
            _lastX = input.X;
            _lastY = input.Y;
        }
        input.MenuId = _menuId;
        try
        {
            _sendInput(input);
        }
        catch
        {
            // 发送失败静默
        }
    }

    #endregion

    #region 光标（ui.viewportCursor）

    /// <summary>当前光标模式（default / system / overlay）。</summary>
    internal string CursorMode => _cursor.Mode;

    /// <summary>控件当前设置的光标（null = 继承，即默认箭头）。</summary>
    internal Cursor? AppliedCursor => _appliedCursor;

    /// <summary>当前设置的是否为隐藏光标（system 模式 visible = false）。</summary>
    internal bool IsCursorHidden => _appliedCursor is not null && ReferenceEquals(_appliedCursor, s_hiddenCursor);

    /// <summary>当前设置的自定义光标对应的 shape_id（没有自定义光标时为 0）。</summary>
    internal long AppliedCursorShapeId => _appliedCursorShapeId;

    /// <summary>当前自定义光标位图的物理像素尺寸（没有时为 null）。</summary>
    internal PixelSize? AppliedCursorPixelSize =>
        _appliedCursorShapeId > 0 && _cursorShapes.Get(_appliedCursorShapeId) is { } entry
            ? entry.SystemCursorSize
            : null;

    /// <summary>已缓存的形状数量。</summary>
    internal int CachedCursorShapeCount => _cursorShapes.Count;

    internal bool HasCursorShape(long shapeId) => _cursorShapes.Contains(shapeId);

    /// <summary>已缓存的 shape_id，按收到的先后排列（最早的在前）。</summary>
    internal long[] CachedCursorShapeIds => _cursorShapes.Ids;

    /// <summary>插件更新光标（ui.viewportCursor，可在任意线程调用）：状态合并为最新一条，形状定义按顺序保留，再在 UI 线程处理。</summary>
    public void EnqueueCursor(UiViewportCursorParams cursor)
    {
        if (cursor is null || _closed)
        {
            return;
        }

        lock (_cursorLock)
        {
            if (cursor.ShapeId > 0 && cursor.Shape is { } shape)
            {
                _pendingShapes.RemoveAll(p => p.Id == cursor.ShapeId);
                _pendingShapes.Add((cursor.ShapeId, shape));
                if (_pendingShapes.Count > ViewportCursorCache.Capacity)
                {
                    _pendingShapes.RemoveAt(0);
                }
            }
            _pendingCursor = new CursorState(
                ViewportCursorModes.IsValid(cursor.Mode) ? cursor.Mode : ViewportCursorModes.Default,
                cursor.Visible,
                double.IsFinite(cursor.X) ? cursor.X : 0,
                double.IsFinite(cursor.Y) ? cursor.Y : 0,
                Math.Max(0, cursor.ShapeId));
        }

        if (Interlocked.Exchange(ref _cursorScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(ProcessPendingCursor, DispatcherPriority.Render);
        }
    }

    /// <summary>立即处理挂起的光标通知（测试用；正常情况下由 UI 线程调度执行）。</summary>
    internal void ProcessPendingCursor()
    {
        Interlocked.Exchange(ref _cursorScheduled, 0);

        (long Id, ViewportCursorShape Shape)[] shapes;
        CursorState? state;
        lock (_cursorLock)
        {
            shapes = [.. _pendingShapes];
            _pendingShapes.Clear();
            state = _pendingCursor;
            _pendingCursor = null;
        }
        if (_closed)
        {
            return;
        }

        foreach (var (id, shape) in shapes)
        {
            if (ViewportCursorCache.TryDecode(id, shape) is { } entry)
            {
                // 替换同 id 的旧形状时，旧光标若正在使用要先卸下
                ReleaseCursorShapes(_cursorShapes.Add(entry));
            }
        }

        if (state is not { } next)
        {
            if (shapes.Length > 0)
            {
                UpdateSystemCursor();
                InvalidateVisual();
            }
            return;
        }

        var previous = _cursor;
        _cursor = next;
        UpdateSystemCursor();

        bool overlayInvolved = previous.Mode == ViewportCursorModes.Overlay || next.Mode == ViewportCursorModes.Overlay;
        if (overlayInvolved && (previous != next || shapes.Length > 0))
        {
            InvalidateVisual();
        }
    }

    /// <summary>恢复默认光标并清空形状缓存（插件停止时调用，UI 线程）。</summary>
    public void ResetCursor()
    {
        lock (_cursorLock)
        {
            _pendingShapes.Clear();
            _pendingCursor = null;
        }
        _cursor = CursorState.Default;
        ApplyCursor(null, 0);
        ReleaseCursorShapes(_cursorShapes.Clear());
        InvalidateVisual();
    }

    /// <summary>
    /// overlay 模式下光标形状在控件内的绘制区域（DIP）：位置 = 图像矩形内的 (x, y) 减去按比例缩放后的热点；
    /// 不绘制时为 null。shape_id = 0 或形状未知时按 32×32 的默认箭头计算。
    /// </summary>
    internal Rect? GetOverlayCursorRect() =>
        FrameSize is { } frameSize && TryGetOverlayGeometry(
            ViewportGeometry.FitImage(Bounds.Size, frameSize.Width, frameSize.Height),
            frameSize, out var rect, out _, out _)
            ? rect
            : null;

    private bool TryGetOverlayGeometry(
        Rect imageRect, PixelSize frameSize, out Rect rect, out ViewportCursorShapeEntry? entry, out double factor)
    {
        rect = default;
        entry = null;
        factor = 0;
        if (_cursor.Mode != ViewportCursorModes.Overlay || !_cursor.Visible ||
            frameSize.Width <= 0 || !(imageRect.Width > 0) || !(imageRect.Height > 0))
        {
            return false;
        }

        double renderScaling = GetRenderScaling();
        double scale = imageRect.Width / frameSize.Width * renderScaling;
        entry = _cursor.ShapeId > 0 ? _cursorShapes.Get(_cursor.ShapeId) : null;

        int width = entry?.Width ?? DefaultArrowCellSize;
        int height = entry?.Height ?? DefaultArrowCellSize;
        var (size, f) = ViewportGeometry.ComputeCursorSize(width, height, scale);
        if (size.Width <= 0 || size.Height <= 0)
        {
            return false;
        }
        factor = f;

        double hotspotX = (entry?.HotspotX ?? 0) * f / renderScaling;
        double hotspotY = (entry?.HotspotY ?? 0) * f / renderScaling;
        double x = imageRect.X + _cursor.X * imageRect.Width - hotspotX;
        double y = imageRect.Y + _cursor.Y * imageRect.Height - hotspotY;
        rect = new Rect(x, y, size.Width / renderScaling, size.Height / renderScaling);
        return true;
    }

    /// <summary>overlay 模式：画面之后叠加绘制远端光标（裁剪在图像区域内）。</summary>
    private void RenderCursorOverlay(DrawingContext context, Rect imageRect, PixelSize frameSize)
    {
        if (!TryGetOverlayGeometry(imageRect, frameSize, out var rect, out var entry, out double factor))
        {
            return;
        }

        using (context.PushClip(imageRect))
        {
            if (entry is not null)
            {
                var source = entry.Image.PixelSize;
                context.DrawImage(entry.Image, new Rect(0, 0, source.Width, source.Height), rect);
                return;
            }

            // 本机默认箭头：白色填充、黑色描边
            double unit = factor / GetRenderScaling();
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(rect.X + DefaultArrowOutline[0].X * unit, rect.Y + DefaultArrowOutline[0].Y * unit), true);
                for (int i = 1; i < DefaultArrowOutline.Length; i++)
                {
                    ctx.LineTo(new Point(rect.X + DefaultArrowOutline[i].X * unit, rect.Y + DefaultArrowOutline[i].Y * unit));
                }
                ctx.EndFigure(true);
            }
            context.DrawGeometry(Brushes.White, new Pen(Brushes.Black, Math.Max(0.5, unit)), geometry);
        }
    }

    /// <summary>
    /// system 模式：指针在图像区域内时把控件光标换成当前形状（visible = false 为隐藏光标，shape_id = 0 或未知形状为默认箭头）；
    /// 图像区域外、其他模式时恢复默认箭头。
    /// </summary>
    private void UpdateSystemCursor()
    {
        if (_closed)
        {
            return;
        }
        if (_cursor.Mode != ViewportCursorModes.System || !_pointerInImage)
        {
            ApplyCursor(null, 0);
            return;
        }
        if (!_cursor.Visible)
        {
            ApplyCursor(s_hiddenCursor ??= new Cursor(StandardCursorType.None), 0);
            return;
        }
        if (_cursor.ShapeId <= 0 || _cursorShapes.Get(_cursor.ShapeId) is not { } entry ||
            FrameSize is not { } frame)
        {
            ApplyCursor(null, 0);
            return;
        }

        var image = ImageRect;
        double scale = image.Width > 0 ? image.Width / frame.Width * GetRenderScaling() : 1;
        var cursor = EnsureSystemCursor(entry, scale);
        ApplyCursor(cursor, cursor is null ? 0 : entry.Id);
    }

    /// <summary>按缩放比例为形状生成（或复用）系统光标；尺寸变化时重建并释放旧光标。</summary>
    private Cursor? EnsureSystemCursor(ViewportCursorShapeEntry entry, double scale)
    {
        var (size, factor) = ViewportGeometry.ComputeCursorSize(entry.Width, entry.Height, scale);
        if (size.Width <= 0 || size.Height <= 0)
        {
            return null;
        }
        if (entry.SystemCursor is { } existing && entry.SystemCursorSize == size)
        {
            return existing;
        }

        Bitmap? scaled = null;
        try
        {
            scaled = entry.Image.CreateScaledBitmap(size, BitmapInterpolationMode.HighQuality);
            var hotspot = ViewportGeometry.ScaleHotspot(entry.HotspotX, entry.HotspotY, factor, size);
            var cursor = new Cursor(scaled, hotspot);
            var (oldCursor, oldBitmap) = entry.ReplaceSystemCursor(cursor, scaled, size);
            if (oldCursor is not null && ReferenceEquals(oldCursor, _appliedCursor))
            {
                ApplyCursor(cursor, entry.Id);
            }
            DisposeQuietly(oldCursor);
            oldBitmap?.Dispose();
            return cursor;
        }
        catch
        {
            // 平台无法创建自定义光标：退回默认箭头
            scaled?.Dispose();
            return entry.SystemCursor;
        }
    }

    private void ApplyCursor(Cursor? cursor, long shapeId)
    {
        _appliedCursorShapeId = cursor is null ? 0 : shapeId;
        if (ReferenceEquals(_appliedCursor, cursor))
        {
            return;
        }
        _appliedCursor = cursor;
        if (cursor is null)
        {
            ClearValue(CursorProperty);
        }
        else
        {
            Cursor = cursor;
        }
    }

    /// <summary>释放移出缓存的形状；其中的光标正在使用时先恢复默认箭头。</summary>
    private void ReleaseCursorShapes(List<ViewportCursorShapeEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.SystemCursor is { } cursor && ReferenceEquals(cursor, _appliedCursor))
            {
                ApplyCursor(null, 0);
            }
            entry.Dispose();
        }
    }

    private double GetRenderScaling()
    {
        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        return scaling > 0 && double.IsFinite(scaling) ? scaling : 1;
    }

    private static void DisposeQuietly(IDisposable? disposable)
    {
        try
        {
            disposable?.Dispose();
        }
        catch
        {
        }
    }

    /// <summary>插件给的光标状态（形状定义另行缓存）。</summary>
    private readonly record struct CursorState(string Mode, bool Visible, double X, double Y, long ShapeId)
    {
        public static CursorState Default { get; } = new(ViewportCursorModes.Default, true, 0, 0, 0);
    }

    #endregion
}
