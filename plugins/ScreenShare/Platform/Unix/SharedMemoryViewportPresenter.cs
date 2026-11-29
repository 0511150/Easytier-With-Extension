using System.Diagnostics;
using EasyTierExt.Contracts.Ipc;

namespace ScreenShare.Platform.Unix;

public enum TranslatedInputKind
{
    /// <summary>远控 mouse 消息。</summary>
    Mouse,

    /// <summary>远控 key 消息。</summary>
    Key,

    /// <summary>Ctrl + Alt + Esc：释放远控（组合键本身不发给对方）。</summary>
    ReleaseControl,

    /// <summary>viewport 失去焦点：释放仍按下的键与按钮。</summary>
    FocusLost
}

/// <summary>由 event.viewportInput 转换得到的一条远控输入（字段即 TCP 39600 上 mouse / key 消息的字段）。</summary>
public readonly record struct TranslatedInput(
    TranslatedInputKind Kind,
    double X = 0,
    double Y = 0,
    uint Flags = 0,
    int MouseData = 0,
    ushort ScanCode = 0,
    bool Extended = false,
    bool KeyUp = false);

/// <summary>
/// event.viewportInput → 远控消息（纯函数）。宿主给的坐标已是相对画面图像区域的归一化值，正好对应视频帧（含黑边），
/// 与 Windows 子窗口版发送的坐标含义相同；键盘为 PC/AT Set-1 扫描码，原样沿用。
/// 按键 / 滚轮事件带上 <see cref="RemoteMouseFlags.Move"/>，保证在宿主合并了移动事件时也落在正确位置。
/// </summary>
public static class ViewportInputTranslator
{
    /// <summary>Esc 的 Set-1 扫描码。</summary>
    public const ushort EscapeScanCode = 0x01;

    public static IReadOnlyList<TranslatedInput> Translate(EventViewportInputParams input)
    {
        ArgumentNullException.ThrowIfNull(input);
        switch (input.Kind)
        {
            case ViewportInputKinds.MouseMove:
            {
                if (!TryPoint(input, out double x, out double y)) return [];
                return [new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move)];
            }
            case ViewportInputKinds.MouseDown:
            case ViewportInputKinds.MouseUp:
            {
                if (!TryPoint(input, out double x, out double y)) return [];
                bool down = input.Kind == ViewportInputKinds.MouseDown;
                if (!TryButtonFlags(input.Button, down, out uint flags, out int data)) return [];
                return [new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move | flags, data)];
            }
            case ViewportInputKinds.Wheel:
            {
                if (!TryPoint(input, out double x, out double y)) return [];
                var result = new List<TranslatedInput>(2);
                int vertical = ToWheelDelta(input.DeltaY);
                if (vertical != 0)
                {
                    result.Add(new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move | RemoteMouseFlags.Wheel, vertical));
                }
                int horizontal = ToWheelDelta(input.DeltaX);
                if (horizontal != 0)
                {
                    result.Add(new TranslatedInput(TranslatedInputKind.Mouse, x, y, RemoteMouseFlags.Move | RemoteMouseFlags.HWheel, horizontal));
                }
                return result;
            }
            case ViewportInputKinds.KeyDown:
            case ViewportInputKinds.KeyUp:
            {
                if (input.ScanCode <= 0 || input.ScanCode > ushort.MaxValue) return [];
                ushort scan = (ushort)input.ScanCode;
                bool up = input.Kind == ViewportInputKinds.KeyUp;
                if (!up && scan == EscapeScanCode && !input.Extended &&
                    (input.Modifiers & ViewportModifiers.Control) != 0 &&
                    (input.Modifiers & ViewportModifiers.Alt) != 0)
                {
                    return [new TranslatedInput(TranslatedInputKind.ReleaseControl)];
                }
                return [new TranslatedInput(TranslatedInputKind.Key, ScanCode: scan, Extended: input.Extended, KeyUp: up)];
            }
            case ViewportInputKinds.FocusLost:
                return [new TranslatedInput(TranslatedInputKind.FocusLost)];
            default:
                return [];
        }
    }

    /// <summary>按键名（left / right / middle / x1 / x2）→ MOUSEEVENTF 位与 mouseData。</summary>
    public static bool TryButtonFlags(string? button, bool down, out uint flags, out int mouseData)
    {
        mouseData = 0;
        switch (button)
        {
            case "left":
                flags = down ? RemoteMouseFlags.LeftDown : RemoteMouseFlags.LeftUp;
                return true;
            case "right":
                flags = down ? RemoteMouseFlags.RightDown : RemoteMouseFlags.RightUp;
                return true;
            case "middle":
                flags = down ? RemoteMouseFlags.MiddleDown : RemoteMouseFlags.MiddleUp;
                return true;
            case "x1":
                flags = down ? RemoteMouseFlags.XDown : RemoteMouseFlags.XUp;
                mouseData = RemoteMouseFlags.XButton1;
                return true;
            case "x2":
                flags = down ? RemoteMouseFlags.XDown : RemoteMouseFlags.XUp;
                mouseData = RemoteMouseFlags.XButton2;
                return true;
            default:
                flags = 0;
                return false;
        }
    }

    /// <summary>协议滚轮增量（1.0 = 一格）→ WHEEL_DELTA 单位（120 = 一格），四舍五入。</summary>
    public static int ToWheelDelta(double ticks)
    {
        if (double.IsNaN(ticks) || double.IsInfinity(ticks)) return 0;
        double value = Math.Clamp(ticks * RemoteMouseFlags.WheelDelta, -32760, 32760);
        return (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static bool TryPoint(EventViewportInputParams input, out double x, out double y)
    {
        x = input.X;
        y = input.Y;
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return false;
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        return true;
    }
}

/// <summary>
/// shared_memory 模式的观看端呈现面（Linux / macOS）：
/// 帧写入 <see cref="ViewportSharedBuffer"/>（文件放在 <see cref="ViewportSharedBuffer.GetDefaultDirectory"/>），
/// 首帧时经 ui.attachViewportSurface 登记，之后每帧发 ui.viewportFrame 通知，宿主等比居中绘制；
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
public sealed class SharedMemoryViewportPresenter : IViewerPresenter, IViewportInputSink, IBgraFrameSink
{
    /// <summary>ui.viewportCursor 的最高频率（次/秒）。</summary>
    public const int MaxCursorRate = 60;

    /// <summary>本地缓存的远端形状上限（超过时丢弃最早收到的；共享端对每个形状只发一次，正常使用远低于此数）。</summary>
    public const int MaxLocalShapes = 512;

    private static int s_surfaceCounter;
    private static readonly long CursorInterval = Stopwatch.Frequency / MaxCursorRate;

    /// <summary>帧文件名：<c>easytier-screenshare-&lt;PID&gt;-&lt;序号&gt;-&lt;16 位随机十六进制&gt;.etvp</c>（每次创建都是新名字）。</summary>
    public static string BuildSurfaceFileName(int processId, int sequence) =>
        $"easytier-screenshare-{processId}-{sequence}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8))}.etvp";

    private readonly IViewportChannel _channel;
    private readonly string _directory;
    private readonly bool _hostSupportsCursor;
    private readonly object _frameLock = new();
    private readonly object _inputLock = new();
    private readonly HashSet<(ushort Scan, bool Extended)> _pressedKeys = [];
    // 按下的鼠标按钮：（抬起标志, mouseData），X1 / X2 共用 XUp 标志，靠 mouseData 区分
    private readonly HashSet<(uint UpFlag, int MouseData)> _pressedButtons = [];
    private readonly List<string> _ownedFiles = [];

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

    private ViewportSharedBuffer? _buffer;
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
    public SharedMemoryViewportPresenter(IViewportChannel channel, string? directory = null, bool initiallyVisible = true, bool hostSupportsCursor = false)
    {
        _channel = channel;
        _directory = directory ?? ViewportSharedBuffer.GetDefaultDirectory();
        _visible = initiallyVisible;
        _hostSupportsCursor = hostSupportsCursor;
    }

    public event Action<double, double, uint, int>? MouseEvent;

    public event Action<ushort, bool, bool>? KeyEvent;

    public event Action? ControlEscapePressed;

    public event Action? DoubleClicked;

    /// <summary>当前帧文件路径；还没有画面时为 null。</summary>
    public string? SurfacePath
    {
        get
        {
            lock (_frameLock)
            {
                return _buffer?.Path;
            }
        }
    }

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
    /// 重新可见时重新登记帧文件（宿主可能已重建 viewport 控件）。
    /// </summary>
    public void Resize(int width, int height, bool visible)
    {
        lock (_frameLock)
        {
            if (visible && !_visible && _buffer is not null && !_disposed)
            {
                BeginAttachLocked(_buffer.Path);
            }
            _visible = visible;
        }
    }

    public void PresentBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < width * 4) return;
        lock (_frameLock)
        {
            if (_disposed || !_visible) return;

            if (_buffer is null || (long)stride * height > _buffer.SlotCapacity)
            {
                if (DateTime.UtcNow < _retryAttachAfter) return;
                if (!CreateSurfaceLocked(width, height, stride)) return;
            }

            if (!CheckAttachedLocked()) return;

            try
            {
                var (slot, seq) = _buffer!.WriteFrame(bgra, width, height, stride);
                FramesPresented++;
                _channel.NotifyFrame(slot, seq, width, height);
            }
            catch
            {
            }
        }
    }

    /// <summary>登记是否已完成；刚完成时清空宿主形状跟踪并重发光标，失败时丢弃帧文件、两秒后换新文件重试。</summary>
    private bool CheckAttachedLocked()
    {
        if (_attached) return true;
        if (_attachTask is not { IsCompleted: true } task) return false;
        if (!task.IsCompletedSuccessfully)
        {
            // 宿主拒绝或请求失败：两秒后换新文件重试
            DisposeBufferLocked();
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

    private bool CreateSurfaceLocked(int width, int height, int stride)
    {
        DisposeBufferLocked();
        // 旧帧文件已不再写入：宿主换用新文件前仍持有映射，删除只是解除目录项
        DeleteOwnedFilesLocked();
        try
        {
            Directory.CreateDirectory(_directory);
            int n = Interlocked.Increment(ref s_surfaceCounter);
            // 默认目录（/dev/shm、/tmp）所有人可写：文件名带随机部分，其他用户无法预先占用或猜到路径
            string path = Path.Combine(_directory, BuildSurfaceFileName(Environment.ProcessId, n));
            _buffer = ViewportSharedBuffer.CreateWriter(path, Math.Max(width, (stride + 3) / 4), height);
            _ownedFiles.Add(path);
            BeginAttachLocked(path);
            return true;
        }
        catch
        {
            DisposeBufferLocked();
            _retryAttachAfter = DateTime.UtcNow.AddSeconds(2);
            return false;
        }
    }

    private void BeginAttachLocked(string path)
    {
        _attached = false;
        int generation = ++_attachGeneration;
        _attachTask = AttachAsync(path, generation);
    }

    private async Task AttachAsync(string path, int generation)
    {
        await Task.Yield();
        await _channel.AttachSurfaceAsync(path).ConfigureAwait(false);
        // 登记完成（不必等下一帧）：立即按新登记重发光标
        lock (_frameLock)
        {
            if (_disposed || generation != _attachGeneration || _attached) return;
            _attached = true;
            OnAttachedLocked();
        }
    }

    private void DisposeBufferLocked()
    {
        _buffer?.Dispose();
        _buffer = null;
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
            DisposeBufferLocked();
            DeleteOwnedFilesLocked();
            timer = _cursorTimer;
            _cursorTimer = null;
        }
        timer?.Dispose();
    }

    private void DeleteOwnedFilesLocked()
    {
        foreach (var file in _ownedFiles)
        {
            try { File.Delete(file); } catch { }
        }
        _ownedFiles.Clear();
    }
}

/// <summary>
/// 跟踪宿主还缓存着的光标形状 id：与宿主相同的 FIFO 规则——最多 <see cref="Capacity"/> 个，按附带形状的先后淘汰，
/// 仅使用不改变顺序，再次附带同一 id 时移到最新。不是线程安全的。
/// </summary>
public sealed class CursorShapeTracker(int capacity)
{
    private readonly LinkedList<long> _order = new();
    private readonly Dictionary<long, LinkedListNode<long>> _nodes = [];

    public int Capacity { get; } = Math.Max(1, capacity);

    public int Count => _nodes.Count;

    public bool Contains(long id) => _nodes.ContainsKey(id);

    /// <summary>记下宿主刚收到 <paramref name="id"/> 的形状；超出容量时丢弃最早的。</summary>
    public void Add(long id)
    {
        if (_nodes.Remove(id, out var existing))
        {
            _order.Remove(existing);
        }
        _nodes[id] = _order.AddLast(id);
        while (_nodes.Count > Capacity && _order.First is { } oldest)
        {
            _order.RemoveFirst();
            _nodes.Remove(oldest.Value);
        }
    }

    public void Remove(long id)
    {
        if (_nodes.Remove(id, out var node))
        {
            _order.Remove(node);
        }
    }

    public void Clear()
    {
        _order.Clear();
        _nodes.Clear();
    }
}
