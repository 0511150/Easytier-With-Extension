using System.Diagnostics;
using EasyTierExt.Contracts.Ipc;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform;

/// <summary>宿主显示画面用的帧面：共享内存帧文件（shared_memory）或 D3D11 共享纹理（shared_texture）。</summary>
public interface IHostViewportSurface : IDisposable
{
    /// <summary>重新可见时能否用同一帧面重新登记（共享纹理不行：宿主可能还没取走最后一帧，keyed mutex 状态不确定）。</summary>
    bool CanReattach { get; }

    /// <summary>向宿主登记（ui.attachViewportSurface / ui.attachViewportTexture），宿主处理完成后返回。</summary>
    Task AttachAsync(IViewportChannel channel);
}
/// <summary>
/// 由宿主显示画面的观看端呈现面（shared_memory / shared_texture 模式）的公共部分：
/// 帧面（<see cref="IHostViewportSurface"/>：共享内存文件或 D3D11 共享纹理）在首帧时创建并向宿主登记，之后每帧通知宿主，宿主等比居中绘制；
/// 宿主转发的 event.viewportInput 在远控时转成 mouse / key 事件（见 <see cref="ViewportInputTranslator"/>），
/// 未远控时左键双击（click_count == 2）触发 <see cref="DoubleClicked"/>。
/// 关闭远控或失去焦点时为仍按下的键与按钮补发抬起，避免对方按键卡住。
/// <para>
/// 远端光标（宿主声明了 cursor 能力时）：按 <see cref="RemoteCursorPolicy"/> 发送 ui.viewportCursor——主控 system、只看 overlay、未连接 default；
/// 只在变化时发送、最多 <see cref="MaxCursorRate"/> 次/秒（多出的变化合并为最后一次，稍后补发）。
/// 宿主每个 viewport 按收到形状的先后最多缓存 64 个形状，每次 ui.attachViewportSurface 后清空：
/// 这里用同样的 FIFO 规则跟踪宿主还持有的 shape_id，不在其中时附带形状；登记完成后清空跟踪并重发当前光标。
/// 登记还没完成时不发送光标（避免宿主在清空缓存之前收到形状）。
/// </para>
/// </summary>
public abstract class HostViewportPresenter : IViewerPresenter, IViewportInputSink
{
    /// <summary>ui.viewportCursor 的最高频率（次/秒）。</summary>
    public const int MaxCursorRate = 60;

    /// <summary>本地缓存的远端形状上限（超过时丢弃最早收到的；共享端对每个形状只发一次，正常使用远低于此数）。</summary>
    public const int MaxLocalShapes = 512;

    private static readonly long CursorInterval = Stopwatch.Frequency / MaxCursorRate;

    private readonly IViewportChannel _channel;
    private readonly bool _hostSupportsCursor;
    private readonly object _frameLock = new();
    private readonly object _inputLock = new();
    private readonly HashSet<(ushort Scan, bool Extended)> _pressedKeys = [];
    // 按下的鼠标按钮：（抬起标志, mouseData），X1 / X2 共用 XUp 标志，靠 mouseData 区分
    private readonly HashSet<(uint UpFlag, int MouseData)> _pressedButtons = [];

    // 以下光标状态都在 _frameLock 下读写
    private readonly Dictionary<long, RemoteCursorShape> _shapes = [];
    private readonly Queue<long> _shapeOrder = new();
    private readonly CursorShapeTracker _hostShapes = new(UiViewportCursorParams.MaxCachedShapes);
    private bool _cursorConnected;
    private RemoteCursorState? _cursorState;
    // 解码输出帧 / 码流的尺寸比例（见 SetCursorShapeScale）与按该比例缩放好的形状
    private double _shapeScale = 1.0;
    private readonly Dictionary<long, ViewportCursorShape> _scaledShapes = [];
    private CursorKey? _lastSentCursor;
    private long _lastCursorSendTimestamp;
    private Timer? _cursorTimer;
    private bool _cursorTimerPending;

    private IHostViewportSurface? _surface;
    private Task? _attachTask;
    private int _attachGeneration;
    private bool _attached;
    private DateTime _retryAttachAfter = DateTime.MinValue;
    private volatile bool _visible;
    private volatile bool _controlEnabled;
    private double _lastX = 0.5;
    private double _lastY = 0.5;
    private bool _disposed;

    /// <param name="hostSupportsCursor">宿主的 ui.getViewportHost 声明了 cursor 能力；false 时不发送 ui.viewportCursor。</param>
    protected HostViewportPresenter(IViewportChannel channel, bool initiallyVisible, bool hostSupportsCursor)
    {
        _channel = channel;
        _visible = initiallyVisible;
        _hostSupportsCursor = hostSupportsCursor;
    }

    /// <summary>到宿主的通道。</summary>
    protected IViewportChannel Channel => _channel;

    /// <summary>帧与光标状态的锁（子类写帧时持有，可重入）。</summary>
    protected object FrameLock => _frameLock;

    /// <summary>当前帧面（在 <see cref="FrameLock"/> 内访问）；还没有画面时为 null。</summary>
    protected IHostViewportSurface? CurrentSurface => _surface;

    /// <summary>宿主上画面是否可见（隐藏时不写帧）。</summary>
    protected bool IsVisible => _visible;

    /// <summary>已释放。</summary>
    protected bool IsDisposed => _disposed;

    public event Action<double, double, uint, int>? MouseEvent;

    public event Action<ushort, bool, bool>? KeyEvent;

    public event Action? ControlEscapePressed;

    public event Action? DoubleClicked;

    /// <summary>已写入并通知的帧数（诊断 / 测试用）。</summary>
    public long FramesPresented { get; private set; }

    /// <summary>当前应显示的光标（诊断 / 测试用）。</summary>
    public RemoteCursorDisplay CursorDisplay
    {
        get
        {
            lock (_frameLock)
            {
                return ResolveCursorLocked();
            }
        }
    }

    /// <summary>
    /// 是否正在远控。与 <see cref="HandleViewportInput"/> 在同一把锁下切换：关闭远控时先为仍按下的键与按钮补发抬起，
    /// 之后到达的输入不再发给对方，不会有按下事件插到抬起之后（对方按键卡住）。
    /// </summary>
    public bool ControlEnabled
    {
        get => _controlEnabled;
        set
        {
            bool wasEnabled;
            lock (_inputLock)
            {
                wasEnabled = _controlEnabled;
                if (wasEnabled && !value)
                {
                    ReleasePressedLocked();
                }
                _controlEnabled = value;
            }
            if (wasEnabled != value)
            {
                // 主控 / 只看切换：system ↔ overlay
                lock (_frameLock)
                {
                    PushCursorLocked();
                }
            }
        }
    }

    /// <summary>
    /// 宿主 viewport 尺寸 / 可见性变化。帧按码流尺寸写入、由宿主缩放，因此只关心可见性：隐藏时不再写帧；
    /// 重新可见时重新登记帧面（宿主可能已重建 viewport 控件）；不能重新登记的帧面（共享纹理）丢弃，下一帧换新的。
    /// </summary>
    public void Resize(int width, int height, bool visible)
    {
        lock (_frameLock)
        {
            bool becameVisible = visible && !_visible && !_disposed;
            if (becameVisible && _surface is { } surface)
            {
                if (surface.CanReattach) BeginAttachLocked();
                else DisposeSurfaceLocked();
            }
            _visible = visible;
            if (becameVisible) OnBecameVisibleLocked();
        }
    }

    /// <summary>画面重新可见（持有 <see cref="FrameLock"/>）：子类可在这里补发最近一帧。</summary>
    protected virtual void OnBecameVisibleLocked()
    {
    }

    /// <summary>
    /// 写一帧（持有 <see cref="FrameLock"/>）：当前帧面不是 <typeparamref name="TSurface"/> 或 <paramref name="fits"/> 为 false 时
    /// 丢弃它，用 <paramref name="create"/> 新建并登记（登记完成前、或新建失败后两秒内丢帧）；<paramref name="write"/> 写入并通知宿主，
    /// 返回 false 表示这次没有写成（如宿主还没取走上一帧）。
    /// </summary>
    protected bool PresentFrame<TSurface>(Func<TSurface, bool> fits, Func<TSurface?> create, Func<TSurface, bool> write)
        where TSurface : class, IHostViewportSurface
    {
        lock (_frameLock)
        {
            if (_disposed || !_visible) return false;

            var surface = _surface as TSurface;
            if (surface is null || !fits(surface))
            {
                if (DateTime.UtcNow < _retryAttachAfter) return false;
                DisposeSurfaceLocked();
                try
                {
                    surface = create();
                }
                catch
                {
                    surface = null;
                }
                if (surface is null)
                {
                    _retryAttachAfter = DateTime.UtcNow.AddSeconds(2);
                    return false;
                }
                _surface = surface;
                BeginAttachLocked();
            }

            if (!CheckAttachedLocked()) return false;

            try
            {
                if (!write(surface)) return false;
                FramesPresented++;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>丢弃当前帧面（持有 <see cref="FrameLock"/>），下一帧新建并重新登记。</summary>
    protected void ResetSurfaceLocked() => DisposeSurfaceLocked();

    /// <summary>登记是否已完成；刚完成时清空宿主形状跟踪并重发光标，失败时丢弃帧文件、两秒后换新文件重试。</summary>
    private bool CheckAttachedLocked()
    {
        if (_attached) return true;
        if (_attachTask is not { IsCompleted: true } task) return false;
        if (!task.IsCompletedSuccessfully)
        {
            // 宿主拒绝或请求失败：两秒后换新帧面重试
            DisposeSurfaceLocked();
            _retryAttachAfter = DateTime.UtcNow.AddSeconds(2);
            return false;
        }
        _attached = true;
        OnAttachedLocked();
        return true;
    }

    /// <summary>宿主在 ui.attachViewportSurface 后清空了形状缓存：清空跟踪，按当前状态重发光标（带形状）。</summary>
    private void OnAttachedLocked()
    {
        _hostShapes.Clear();
        _lastSentCursor = null;
        PushCursorLocked();
    }

    private void BeginAttachLocked()
    {
        _attached = false;
        int generation = ++_attachGeneration;
        _attachTask = AttachAsync(_surface!, generation);
    }

    private async Task AttachAsync(IHostViewportSurface surface, int generation)
    {
        await Task.Yield();
        await surface.AttachAsync(_channel).ConfigureAwait(false);
        // 登记完成（不必等下一帧）：立即按新登记重发光标
        lock (_frameLock)
        {
            if (_disposed || generation != _attachGeneration || _attached) return;
            _attached = true;
            OnAttachedLocked();
        }
    }

    private void DisposeSurfaceLocked()
    {
        var surface = _surface;
        _surface = null;
        if (surface is not null)
        {
            try
            {
                surface.Dispose();
            }
            catch
            {
            }
        }
        _attached = false;
        _attachTask = null;
        _attachGeneration++;
    }

    // ---------------- 光标 ----------------

    public void SetCursorShape(RemoteCursorShape shape)
    {
        if (shape is null || shape.ShapeId < 1) return;
        lock (_frameLock)
        {
            if (_disposed) return;
            if (!_shapes.ContainsKey(shape.ShapeId))
            {
                _shapeOrder.Enqueue(shape.ShapeId);
                while (_shapeOrder.Count > MaxLocalShapes && _shapeOrder.TryDequeue(out long oldest))
                {
                    _shapes.Remove(oldest);
                    _scaledShapes.Remove(oldest);
                }
            }
            _shapes[shape.ShapeId] = shape;
            _scaledShapes.Remove(shape.ShapeId);
            // 同一 id 换了形状：下次使用时重新附带给宿主
            _hostShapes.Remove(shape.ShapeId);
            PushCursorLocked();
        }
    }

    /// <summary>
    /// 解码输出帧与码流的尺寸比例（输出宽 / 码流宽；码流超过最大输出尺寸被缩小时小于 1）。共享端的形状按码流像素给出，
    /// 而宿主按“图像显示宽度 / 帧宽度”缩放光标：附带给宿主前先按这个比例缩放，光标相对画面的大小才与 Windows 观看端一致。
    /// 比例变化时重新附带形状（宿主按 shape_id 替换）。
    /// </summary>
    public void SetCursorShapeScale(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
        scale = Math.Round(scale, 3);
        lock (_frameLock)
        {
            if (_disposed || scale == _shapeScale) return;
            _shapeScale = scale;
            _scaledShapes.Clear();
            _hostShapes.Clear();
            _lastSentCursor = null;
            PushCursorLocked();
        }
    }

    /// <summary>附带给宿主的形状：按 <see cref="_shapeScale"/> 缩放（约为 1 时原样），缩放结果按 shape_id 缓存。</summary>
    private ViewportCursorShape HostShapeLocked(RemoteCursorShape shape)
    {
        if (_scaledShapes.TryGetValue(shape.ShapeId, out var cached)) return cached;
        var result = new ViewportCursorShape
        {
            Width = shape.Width,
            Height = shape.Height,
            HotspotX = shape.HotspotX,
            HotspotY = shape.HotspotY,
            Png = shape.PngBase64
        };
        var image = new CursorShapeImage(shape.Width, shape.Height, shape.HotspotX, shape.HotspotY, shape.Bgra);
        if (CursorBitmaps.Scale(image, _shapeScale) is { } scaled && !ReferenceEquals(scaled, image))
        {
            try
            {
                result = new ViewportCursorShape
                {
                    Width = scaled.Width,
                    Height = scaled.Height,
                    HotspotX = scaled.HotspotX,
                    HotspotY = scaled.HotspotY,
                    Png = Convert.ToBase64String(PngEncoder.EncodeBgra(scaled.Bgra, scaled.Width, scaled.Height, scaled.Width * 4, includeAlpha: true))
                };
            }
            catch
            {
                // 编码失败：按原尺寸附带
            }
        }
        _scaledShapes[shape.ShapeId] = result;
        return result;
    }

    public void UpdateCursor(RemoteCursorState? state)
    {
        lock (_frameLock)
        {
            if (_disposed) return;
            _cursorConnected = true;
            _cursorState = state;
            PushCursorLocked();
        }
    }

    public void ResetCursor()
    {
        lock (_frameLock)
        {
            if (_disposed) return;
            _cursorConnected = false;
            _cursorState = null;
            _shapes.Clear();
            _shapeOrder.Clear();
            _scaledShapes.Clear();
            PushCursorLocked();
        }
    }

    private RemoteCursorDisplay ResolveCursorLocked() =>
        RemoteCursorPolicy.Resolve(_cursorConnected, _controlEnabled, _cursorState, _shapes.ContainsKey);

    /// <summary>按当前状态发送 ui.viewportCursor（只在变化时、节流到 60 次/秒；登记完成前不发送）。</summary>
    private void PushCursorLocked()
    {
        if (!_hostSupportsCursor || _disposed) return;
        if (!_attached && !CheckAttachedLocked()) return;

        var display = ResolveCursorLocked();
        var key = CursorKey.From(display);
        if (_lastSentCursor == key) return;

        long now = Stopwatch.GetTimestamp();
        long elapsed = now - _lastCursorSendTimestamp;
        if (_lastCursorSendTimestamp != 0 && elapsed < CursorInterval)
        {
            ScheduleCursorFlushLocked(CursorInterval - elapsed);
            return;
        }

        var cursor = new UiViewportCursorParams
        {
            Mode = key.Mode,
            Visible = key.Visible,
            X = key.X,
            Y = key.Y,
            ShapeId = key.ShapeId
        };
        if (key.ShapeId > 0 && !_hostShapes.Contains(key.ShapeId) && _shapes.TryGetValue(key.ShapeId, out var shape))
        {
            cursor.Shape = HostShapeLocked(shape);
            _hostShapes.Add(key.ShapeId);
        }

        try
        {
            _channel.SendCursor(cursor);
        }
        catch
        {
        }
        _lastSentCursor = key;
        _lastCursorSendTimestamp = now;
    }

    private void ScheduleCursorFlushLocked(long delayTicks)
    {
        if (_cursorTimerPending) return;
        _cursorTimerPending = true;
        int dueMs = Math.Max(1, (int)Math.Ceiling(delayTicks * 1000.0 / Stopwatch.Frequency));
        _cursorTimer ??= new Timer(_ => FlushCursor(), null, Timeout.Infinite, Timeout.Infinite);
        _cursorTimer.Change(dueMs, Timeout.Infinite);
    }

    private void FlushCursor()
    {
        lock (_frameLock)
        {
            _cursorTimerPending = false;
            if (_disposed) return;
            PushCursorLocked();
        }
    }

    /// <summary>发给宿主的光标（default 模式不带坐标与形状，便于比较是否变化）。</summary>
    private readonly record struct CursorKey(string Mode, bool Visible, double X, double Y, long ShapeId)
    {
        public static CursorKey From(RemoteCursorDisplay display) => display.Mode switch
        {
            RemoteCursorMode.System => new(ViewportCursorModes.System, display.Visible, display.X, display.Y, display.ShapeId),
            RemoteCursorMode.Overlay => new(ViewportCursorModes.Overlay, display.Visible, display.X, display.Y, display.ShapeId),
            _ => new(ViewportCursorModes.Default, true, 0, 0, 0)
        };
    }

    // ---------------- 输入 ----------------

    /// <summary>
    /// 处理一条宿主转发的输入（调用方按到达顺序逐条调用）。远控状态的判断、按键跟踪与 <see cref="MouseEvent"/> / <see cref="KeyEvent"/>
    /// 都在输入锁内完成，与 <see cref="ControlEnabled"/> 的切换互斥；双击与 Ctrl+Alt+Esc 的回调在锁外触发。
    /// </summary>
    public void HandleViewportInput(EventViewportInputParams input)
    {
        if (input is null || _disposed) return;

        bool doubleClicked = false;
        bool escapePressed = false;
        lock (_inputLock)
        {
            // 未远控时左键双击切换独立窗口；远控时双击照常发给对方
            if (!_controlEnabled &&
                input.Kind == ViewportInputKinds.MouseDown &&
                input.Button == "left" &&
                input.ClickCount == 2)
            {
                doubleClicked = true;
            }
            else
            {
                foreach (var item in ViewportInputTranslator.Translate(input))
                {
                    switch (item.Kind)
                    {
                        case TranslatedInputKind.ReleaseControl:
                            if (_controlEnabled) escapePressed = true;
                            break;
                        case TranslatedInputKind.FocusLost:
                            if (_controlEnabled) ReleasePressedLocked();
                            break;
                        case TranslatedInputKind.Mouse:
                            if (!_controlEnabled) break;
                            TrackMouseLocked(item);
                            MouseEvent?.Invoke(item.X, item.Y, item.Flags, item.MouseData);
                            break;
                        case TranslatedInputKind.Key:
                            if (!_controlEnabled) break;
                            TrackKeyLocked(item);
                            KeyEvent?.Invoke(item.ScanCode, item.Extended, item.KeyUp);
                            break;
                    }
                }
            }
        }

        if (doubleClicked) DoubleClicked?.Invoke();
        if (escapePressed) ControlEscapePressed?.Invoke();
    }

    private void TrackMouseLocked(TranslatedInput item)
    {
        _lastX = item.X;
        _lastY = item.Y;
        foreach (var (downFlag, upFlag) in ButtonPairs)
        {
            var key = (upFlag, upFlag == RemoteMouseFlags.XUp ? item.MouseData : 0);
            if ((item.Flags & downFlag) != 0) _pressedButtons.Add(key);
            if ((item.Flags & upFlag) != 0) _pressedButtons.Remove(key);
        }
    }

    private void TrackKeyLocked(TranslatedInput item)
    {
        if (item.KeyUp) _pressedKeys.Remove((item.ScanCode, item.Extended));
        else _pressedKeys.Add((item.ScanCode, item.Extended));
    }

    private static readonly (uint Down, uint Up)[] ButtonPairs =
    [
        (RemoteMouseFlags.LeftDown, RemoteMouseFlags.LeftUp),
        (RemoteMouseFlags.RightDown, RemoteMouseFlags.RightUp),
        (RemoteMouseFlags.MiddleDown, RemoteMouseFlags.MiddleUp),
        (RemoteMouseFlags.XDown, RemoteMouseFlags.XUp)
    ];

    /// <summary>为仍按下的键与鼠标按钮补发抬起（持有输入锁、在关闭远控前调用，事件仍会送出）。</summary>
    private void ReleasePressedLocked()
    {
        (ushort Scan, bool Extended)[] keys = [.. _pressedKeys];
        (uint UpFlag, int MouseData)[] buttons = [.. _pressedButtons];
        _pressedKeys.Clear();
        _pressedButtons.Clear();
        foreach (var (scan, extended) in keys)
        {
            KeyEvent?.Invoke(scan, extended, true);
        }
        foreach (var (upFlag, data) in buttons)
        {
            MouseEvent?.Invoke(_lastX, _lastY, upFlag, data);
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_frameLock)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeSurfaceLocked();
            OnDisposedLocked();
            timer = _cursorTimer;
            _cursorTimer = null;
        }
        timer?.Dispose();
    }

    /// <summary>释放时（持有 <see cref="FrameLock"/>，帧面已释放）：子类释放自己的资源。</summary>
    protected virtual void OnDisposedLocked()
    {
    }
}

