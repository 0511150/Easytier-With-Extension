// =====================================================================================
// X11 捕获端的输入线程（只在 Linux 上创建）。
//
// 事件循环：一个专用线程、一个自己的 X 连接。循环依次执行 Post 投递的操作、读取 X 事件（XPending / XNextEvent）、
// 处理定时任务，然后用 poll 同时等待 X 连接与 eventfd（Post 写 eventfd 唤醒）。sink 回调与投递的操作都只在这个线程上执行。
//
// 本地模式（只观察，不拦截）：
//   - XInput 2.2 在根窗口选择主设备的 XI_RawMotion、XI_RawButtonPress/Release、XI_RawKeyPress/Release（不受其他程序抓取影响）；
//   - 来自 XTest 设备的原始事件（本插件被控时注入的键鼠，按 sourceid 过滤）一律忽略；
//   - 光标移动：合并一批原始事件后 XQueryPointer 取根窗口坐标 → OnPointerMoved(x, y, dx, dy)，dx/dy 为原始事件位移之和（四舍五入）；
//   - 鼠标键 1/2/3/8/9 → 协议键；键盘：X 键码 → KeyCodes；滚轮在本地模式不上报。
// 远程模式（EnterRemote 之后）：
//   - XGrabPointer + XGrabKeyboard 抓取根窗口（抓取期间本机程序收不到输入，即“抑制本机输入”），抓取光标为全透明光标，
//     并用 XFixesHideCursor 隐藏光标；光标先移到停放点；
//   - 相对位移：每批移动后 XQueryPointer，与上次位置之差即位移（已含本机指针加速）；偏离停放点较远时用相对 XWarpPointer 拉回
//     （服务器端原子完成，拉回期间的真实移动不会丢失，拉回本身也不会被当成移动）；
//   - 鼠标键、滚轮（按钮 4~7）、键盘改用抓取送来的核心事件（已应用按键映射；XkbSetDetectableAutoRepeat 后按住键只重复 KeyPress，
//     与 Windows 低级钩子的按键重复一致），原始事件中的键与鼠标键不再重复上报；
//   - 抓取失败时 300 毫秒内重试，仍失败（其他程序正抓着键鼠，如菜单、屏幕锁）则 OnCaptureLost；之后每 500 毫秒重新确认抓取，
//     被抢走时同样 OnCaptureLost。
// 识别浮层：每块显示器中央一个 override-redirect 窗口（点击穿透），深色背景、蓝色描边、白色点阵编号，2.5 秒后关闭。
// 连接断开：关闭连接（远程模式下先 OnCaptureLost），需要监听时每 2 秒重连并重新选择事件。
// =====================================================================================

using System.Collections.Concurrent;
using System.Runtime.Versioning;
using MouseShare.Engine;

namespace MouseShare.Platform.Linux;

[SupportedOSPlatform("linux")]
internal sealed unsafe class X11CaptureLoop : IDisposable
{
    private const int IdentifyMs = 2500;
    private const int GrabCheckMs = 500;
    private const int GrabRetryMs = 20;
    private const int GrabRetryWindowMs = 300;
    private const int ReconnectMs = 2000;
    private const int IdleWaitMs = 1000;
    private const int FallbackWaitMs = 8;
    private const uint OverlayOpacity = uint.MaxValue / 255u * 235u;

    private const nint GrabEventMask = X11Native.ButtonPressMask | X11Native.ButtonReleaseMask | X11Native.PointerMotionMask;

    private static readonly int[] RawEvents =
    [
        X11Native.XI_RawMotion, X11Native.XI_RawButtonPress, X11Native.XI_RawButtonRelease,
        X11Native.XI_RawKeyPress, X11Native.XI_RawKeyRelease
    ];

    private static readonly int[] DeviceEvents = [X11Native.XI_HierarchyChanged];

    private readonly string? _displayName;
    private readonly IInputCaptureSink _sink;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly ManualResetEventSlim _wake = new();
    private readonly object _wakeLock = new();

    private Thread? _thread;
    private int _eventFd = -1;
    private bool _wakeClosed;
    private volatile bool _stopping;
    private volatile bool _listening;

    // ---- 以下字段只在输入线程上访问 ----
    private readonly HashSet<int> _xtestDevices = [];
    private readonly MotionAccumulator _localMotion = new();
    private readonly Dictionary<nuint, (string Text, int W, int H)> _overlays = [];

    private IntPtr _dpy;
    private nuint _root;
    private int _xiOpcode = -1;
    private bool _rawInput;
    private int _xfixesMajor;
    private nuint _blankCursor;
    private bool _colorsReady;
    private nuint _bgPixel, _accentPixel, _fgPixel;
    private long _nextReconnect;
    private bool _listenWanted;

    private bool _remote;
    private int _parkX, _parkY, _lastX, _lastY;
    private bool _grabbed;
    private bool _cursorHidden;
    private long _grabRetryUntil;
    private long _nextGrabRetry;
    private long _nextGrabCheck;
    private bool _motionPending;
    private long _overlayCloseAt;

    public X11CaptureLoop(string? displayName, IInputCaptureSink sink)
    {
        _displayName = displayName;
        _sink = sink;
    }

    public bool IsListening => _listening;

    private bool OnLoopThread => _thread is { } t && t.ManagedThreadId == Environment.CurrentManagedThreadId;

    /// <summary>启动输入线程，返回前线程已打开 X 连接（最多等待 5 秒）。</summary>
    public void Start()
    {
        X11Native.EnsureLoaded();
        _eventFd = X11Native.CreateEventFd();
        _thread = new Thread(Run) { IsBackground = true, Name = "MouseShare.Input" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public void Post(Action action)
    {
        if (_stopping) return;
        _queue.Enqueue(action);
        Wake();
    }

    private void Wake()
    {
        lock (_wakeLock)
        {
            if (_wakeClosed) return;
            if (_eventFd >= 0) X11Native.SignalEventFd(_eventFd);
            else _wake.Set();
        }
    }

    // ---------------- 事件循环 ----------------

    private void Run()
    {
        try
        {
            Connect();
        }
        catch
        {
            CloseConnection();
        }
        _ready.Set();

        while (!_stopping)
        {
            try
            {
                RunQueued();
                if (_stopping) break;
                PumpEvents();
                RunTimers();
                if (_stopping || !_queue.IsEmpty) continue;
                if (_dpy != IntPtr.Zero && X11Native.Pending(_dpy) > 0) continue; // XPending 同时发出缓冲的请求
                Wait(NextTimeout());
            }
            catch
            {
                // 单次循环出错不结束线程
            }
        }
        Shutdown();
    }

    private void RunQueued()
    {
        while (!_stopping && _queue.TryDequeue(out var action))
        {
            try { action(); } catch { }
        }
    }

    private void PumpEvents()
    {
        if (_dpy == IntPtr.Zero) return;
        X11Native.XEvent ev;
        while (!_stopping && _dpy != IntPtr.Zero && X11Native.Pending(_dpy) > 0)
        {
            X11Native.NextEvent(_dpy, &ev);
            try
            {
                HandleEvent(&ev);
            }
            catch
            {
            }
        }
        try
        {
            FlushMotion();
        }
        catch
        {
        }
        if (_dpy == IntPtr.Zero) return;
        X11Native.Flush(_dpy);
        if (X11Native.IsBroken(_dpy)) OnConnectionLost();
    }

    private void Wait(int timeoutMs)
    {
        if (_eventFd >= 0)
        {
            int xfd = _dpy != IntPtr.Zero ? X11Native.ConnectionNumber(_dpy) : -1;
            int ready = X11Native.Poll(_eventFd, xfd, timeoutMs);
            if ((ready & 1) != 0) X11Native.DrainEventFd(_eventFd);
            return;
        }
        // 没有 eventfd（取不到 libc 函数）时的退路：短间隔轮询 X 连接
        _wake.Wait(_dpy != IntPtr.Zero ? Math.Min(timeoutMs, FallbackWaitMs) : timeoutMs);
        _wake.Reset();
    }

    private int NextTimeout()
    {
        long now = Environment.TickCount64;
        long next = now + IdleWaitMs;
        if (_overlayCloseAt > 0) next = Math.Min(next, _overlayCloseAt);
        if (_remote && _grabRetryUntil > 0) next = Math.Min(next, _nextGrabRetry);
        else if (_remote && _grabbed) next = Math.Min(next, _nextGrabCheck);
        if (_dpy == IntPtr.Zero && _listenWanted) next = Math.Min(next, _nextReconnect);
        return (int)Math.Clamp(next - now, 0, IdleWaitMs);
    }

    private void RunTimers()
    {
        long now = Environment.TickCount64;
        if (_overlayCloseAt > 0 && now >= _overlayCloseAt)
        {
            CloseOverlays();
            if (_dpy != IntPtr.Zero) X11Native.Flush(_dpy);
        }

        if (_remote && _dpy != IntPtr.Zero)
        {
            if (_grabRetryUntil > 0)
            {
                if (now >= _nextGrabRetry)
                {
                    _nextGrabRetry = now + GrabRetryMs;
                    if (TryGrab())
                    {
                        _grabRetryUntil = 0;
                        _nextGrabCheck = now + GrabCheckMs;
                        X11Native.Flush(_dpy);
                    }
                    else if (now >= _grabRetryUntil)
                    {
                        _grabRetryUntil = 0;
                        ReportCaptureLost();
                    }
                }
            }
            else if (_grabbed && now >= _nextGrabCheck)
            {
                // 重新抓取即确认抓取仍在（同一客户端重复抓取总是成功）；被其他程序抢走时返回 AlreadyGrabbed
                _nextGrabCheck = now + GrabCheckMs;
                if (!TryGrab()) ReportCaptureLost();
            }
        }

        if (_dpy == IntPtr.Zero && _listenWanted && now >= _nextReconnect)
        {
            Connect();
            if (_dpy != IntPtr.Zero) StartListeningCore();
        }
    }

    // ---------------- 连接 ----------------

    private void Connect()
    {
        if (_dpy != IntPtr.Zero || !X11Native.EnsureLoaded()) return;
        _nextReconnect = Environment.TickCount64 + ReconnectMs;
        var dpy = X11Native.OpenDisplay(_displayName);
        if (dpy == IntPtr.Zero) return;

        _dpy = dpy;
        _root = X11Native.DefaultRootWindow(dpy);
        _xiOpcode = -1;
        _rawInput = false;
        if (X11Native.HasXi && X11Native.QueryExtension(dpy, "XInputExtension", out int opcode))
        {
            // 必须声明 2.2：libXi 只在协商版本 ≥ 2.2 时填写原始事件的 sourceid（用来过滤 XTest 注入的事件）
            int major = 2, minor = 2;
            if (X11Native.XIQueryVersion(dpy, ref major, ref minor))
            {
                _xiOpcode = opcode;
                _rawInput = major > 2 || (major == 2 && minor >= 2);
            }
        }
        _xfixesMajor = X11Native.XFixesMajorVersion(dpy);
        X11Native.SetDetectableAutoRepeat(dpy);
        _blankCursor = X11Native.CreateBlankCursor(dpy, _root);
        _colorsReady = false;
        X11Native.Flush(dpy);
    }

    /// <summary>StartListening / ShowIdentify 发现没有连接时立即重连（失败后 2 秒内不再尝试）。</summary>
    private void ReconnectIfDue()
    {
        if (_dpy == IntPtr.Zero && Environment.TickCount64 >= _nextReconnect) Connect();
    }

    private void OnConnectionLost()
    {
        bool wasRemote = _remote;
        _overlays.Clear();
        _overlayCloseAt = 0;
        _remote = false;
        _grabbed = false;
        _cursorHidden = false;
        _grabRetryUntil = 0;
        _listening = false;
        _motionPending = false;
        _localMotion.Reset();
        _blankCursor = X11Native.None;
        CloseConnection();
        _nextReconnect = Environment.TickCount64 + ReconnectMs;
        if (wasRemote)
        {
            try { _sink.OnCaptureLost(); } catch { }
        }
    }

    private void CloseConnection()
    {
        var dpy = _dpy;
        _dpy = IntPtr.Zero;
        _root = X11Native.None;
        _xiOpcode = -1;
        _rawInput = false;
        _xtestDevices.Clear();
        if (dpy == IntPtr.Zero) return;
        try
        {
            X11Native.CloseDisplay(dpy);
        }
        catch
        {
        }
    }

    private void Shutdown()
    {
        try
        {
            if (_remote) ExitRemote(_parkX, _parkY);
        }
        catch
        {
        }
        try
        {
            StopListening();
            CloseOverlays();
            if (_dpy != IntPtr.Zero && !X11Native.IsBroken(_dpy))
            {
                X11Native.FreeCursor(_dpy, _blankCursor);
                X11Native.Flush(_dpy);
            }
        }
        catch
        {
        }
        _blankCursor = X11Native.None;
        CloseConnection();
        lock (_wakeLock)
        {
            _wakeClosed = true;
            X11Native.CloseFd(_eventFd);
            _eventFd = -1;
        }
    }

    // ---------------- 监听 ----------------

    public bool StartListening()
    {
        _listenWanted = true;
        ReconnectIfDue();
        return StartListeningCore();
    }

    private bool StartListeningCore()
    {
        if (_dpy == IntPtr.Zero || !_rawInput) return false;
        if (_listening) return true;
        RefreshXTestDevices();
        if (!X11Native.XISelect(_dpy, _root, RawEvents, DeviceEvents)) return false;
        X11Native.Flush(_dpy);
        _listening = true;
        return true;
    }

    public void StopListening()
    {
        _listenWanted = false;
        if (_remote) ExitRemote(_parkX, _parkY);
        if (_listening && _dpy != IntPtr.Zero)
        {
            X11Native.XISelect(_dpy, _root, [], []);
            X11Native.Flush(_dpy);
        }
        _listening = false;
        _motionPending = false;
        _localMotion.Reset();
    }

    private void RefreshXTestDevices()
    {
        _xtestDevices.Clear();
        if (_dpy == IntPtr.Zero) return;
        foreach (var (id, name, use) in X11Native.XIQueryDevices(_dpy))
        {
            if (use is X11Native.XISlavePointer or X11Native.XISlaveKeyboard or X11Native.XIFloatingSlave && X11Input.IsXTestDeviceName(name))
            {
                _xtestDevices.Add(id);
            }
        }
    }

    // ---------------- 远程模式 ----------------

    public void EnterRemote(int parkX, int parkY)
    {
        _remote = true;
        _parkX = _lastX = parkX;
        _parkY = _lastY = parkY;
        _motionPending = false;
        _localMotion.Reset();
        if (_dpy == IntPtr.Zero)
        {
            // 可能在 sink 回调内部：不同步回调，投递到下一轮循环
            _queue.Enqueue(ReportCaptureLost);
            return;
        }

        X11Native.WarpPointerTo(_dpy, _root, parkX, parkY);
        HideCursor();
        long now = Environment.TickCount64;
        if (TryGrab())
        {
            _grabRetryUntil = 0;
            _nextGrabCheck = now + GrabCheckMs;
        }
        else
        {
            // 其他程序暂时抓着键鼠（如刚弹出的菜单）：短时间内重试，仍失败再回到本机
            _grabRetryUntil = now + GrabRetryWindowMs;
            _nextGrabRetry = now + GrabRetryMs;
        }
        X11Native.Flush(_dpy);
    }

    public void ExitRemote(int x, int y)
    {
        _remote = false;
        _grabRetryUntil = 0;
        _motionPending = false;
        _localMotion.Reset();
        if (_dpy == IntPtr.Zero)
        {
            _grabbed = false;
            _cursorHidden = false;
            return;
        }
        X11Native.UngrabKeyboard(_dpy);
        X11Native.UngrabPointer(_dpy);
        _grabbed = false;
        ShowCursor();
        X11Native.WarpPointerTo(_dpy, _root, x, y);
        X11Native.Flush(_dpy);
    }

    private bool TryGrab()
    {
        if (_dpy == IntPtr.Zero) return false;
        if (X11Native.GrabPointer(_dpy, _root, GrabEventMask, _blankCursor) != X11Native.GrabSuccess)
        {
            _grabbed = false;
            return false;
        }
        if (X11Native.GrabKeyboard(_dpy, _root) != X11Native.GrabSuccess)
        {
            X11Native.UngrabPointer(_dpy);
            _grabbed = false;
            return false;
        }
        _grabbed = true;
        return true;
    }

    private void HideCursor()
    {
        // XFixesHideCursor 需要 XFIXES 4.0；不可用时抓取期间的全透明光标同样能隐藏光标
        if (_cursorHidden || _xfixesMajor < 4 || _dpy == IntPtr.Zero) return;
        X11Native.XFixesHideCursor(_dpy, _root);
        _cursorHidden = true;
    }

    private void ShowCursor()
    {
        if (!_cursorHidden || _dpy == IntPtr.Zero) return;
        X11Native.XFixesShowCursor(_dpy, _root);
        _cursorHidden = false;
    }

    /// <summary>无法继续抑制本机输入：通知引擎回到本机；引擎未退出远程模式时自行恢复。</summary>
    private void ReportCaptureLost()
    {
        if (!_remote) return;
        try { _sink.OnCaptureLost(); } catch { }
        if (_remote) ExitRemote(_parkX, _parkY);
    }

    // ---------------- 事件 ----------------

    private void HandleEvent(X11Native.XEvent* ev)
    {
        switch (ev->type)
        {
            case X11Native.GenericEvent:
            {
                var cookie = (X11Native.XGenericEventCookie*)ev;
                if (cookie->extension != _xiOpcode || !X11Native.GetEventData(_dpy, cookie)) return;
                try
                {
                    HandleXInput(cookie->evtype, cookie->data);
                }
                finally
                {
                    X11Native.FreeEventData(_dpy, cookie);
                }
                break;
            }
            case X11Native.KeyPress:
            case X11Native.KeyRelease:
            {
                // 键盘抓取送来的核心事件（只在远程模式出现）
                if (!_remote) return;
                var key = (X11Native.XKeyEvent*)ev;
                FlushMotion();
                if (X11Input.KeyFromKeycode((int)key->keycode) is { } stroke) _sink.OnKey(stroke, ev->type == X11Native.KeyPress);
                break;
            }
            case X11Native.ButtonPress:
            case X11Native.ButtonRelease:
            {
                if (!_remote) return;
                var button = (X11Native.XButtonEvent*)ev;
                bool press = ev->type == X11Native.ButtonPress;
                FlushMotion();
                if (X11Input.TryGetWheel((int)button->button, out int delta, out bool horizontal))
                {
                    if (press && _remote) _sink.OnWheel(delta, horizontal);
                }
                else if (X11Input.ToProtocolButton((int)button->button) is var b and > 0 && _remote)
                {
                    _sink.OnButton(b, press);
                }
                break;
            }
            case X11Native.MotionNotify:
                if (_remote) _motionPending = true;
                break;
            case X11Native.Expose:
            {
                var expose = (X11Native.XExposeEvent*)ev;
                if (expose->count == 0 && _overlays.TryGetValue(expose->window, out var overlay))
                {
                    PaintOverlay(expose->window, overlay.Text, overlay.W, overlay.H);
                }
                break;
            }
        }
    }

    private void HandleXInput(int evtype, void* data)
    {
        if (evtype == X11Native.XI_HierarchyChanged)
        {
            // 设备增减（如 XTest 设备随新的主设备出现）：重新识别要忽略的设备
            RefreshXTestDevices();
            return;
        }
        if (!_listening || data == null) return;

        var raw = (X11Native.XIRawEvent*)data;
        if (_xtestDevices.Contains(raw->sourceid)) return; // 本插件（或其他程序）经 XTest 注入的事件

        switch (evtype)
        {
            case X11Native.XI_RawMotion:
                if (!_remote)
                {
                    ReadMotion(raw, out double dx, out double dy);
                    _localMotion.Add(dx, dy);
                }
                _motionPending = true;
                break;
            case X11Native.XI_RawButtonPress:
            case X11Native.XI_RawButtonRelease:
            {
                // 远程模式改用抓取送来的核心事件；滚轮在本地模式不上报
                if (_remote) return;
                int button = X11Input.ToProtocolButton(raw->detail);
                if (button == 0) return;
                FlushMotion();
                if (!_remote) _sink.OnButton(button, evtype == X11Native.XI_RawButtonPress);
                break;
            }
            case X11Native.XI_RawKeyPress:
            case X11Native.XI_RawKeyRelease:
            {
                if (_remote || X11Input.KeyFromKeycode(raw->detail) is not { } key) return;
                FlushMotion();
                if (!_remote) _sink.OnKey(key, evtype == X11Native.XI_RawKeyPress);
                break;
            }
        }
    }

    /// <summary>原始移动事件的前两个轴（x、y）的位移（指针加速后的值）。</summary>
    private static void ReadMotion(X11Native.XIRawEvent* raw, out double dx, out double dy)
    {
        dx = dy = 0;
        var v = raw->valuators;
        if (v.mask == null || v.values == null || v.mask_len <= 0) return;
        int index = 0;
        int bits = v.mask_len * 8;
        for (int axis = 0; axis < bits && axis < 2; axis++)
        {
            if ((v.mask[axis >> 3] & (1 << (axis & 7))) == 0) continue;
            if (axis == 0) dx = v.values[index];
            else dy = v.values[index];
            index++;
        }
    }

    /// <summary>处理积攒的移动：本地模式上报光标位置与物理位移；远程模式上报相对位移并在需要时把光标拉回停放点。</summary>
    private void FlushMotion()
    {
        if (!_motionPending || _dpy == IntPtr.Zero) return;
        _motionPending = false;
        if (!X11Native.QueryPointer(_dpy, _root, out int x, out int y))
        {
            _localMotion.Reset();
            return;
        }

        if (_remote)
        {
            int dx = x - _lastX, dy = y - _lastY;
            _lastX = x;
            _lastY = y;
            if (X11Input.NeedsRecenter(x, y, _parkX, _parkY))
            {
                // 先拉回再上报：上报可能让引擎回到本机并把光标移到别处，拉回不能覆盖它
                X11Native.WarpPointerBy(_dpy, _parkX - x, _parkY - y);
                _lastX = _parkX;
                _lastY = _parkY;
            }
            if (dx != 0 || dy != 0) _sink.OnRelativeMove(dx, dy);
        }
        else
        {
            var (dx, dy) = _localMotion.Take();
            _sink.OnPointerMoved(x, y, dx, dy);
        }
    }

    // ---------------- 识别浮层 ----------------

    public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels)
    {
        if (!OnLoopThread)
        {
            Post(() => ShowIdentify(labels));
            return;
        }

        CloseOverlays();
        ReconnectIfDue();
        if (_dpy == IntPtr.Zero) return;
        if (labels.Count > 0)
        {
            EnsureColors();
            nuint opacity = X11Native.InternAtom(_dpy, "_NET_WM_WINDOW_OPACITY");
            nuint windowType = X11Native.InternAtom(_dpy, "_NET_WM_WINDOW_TYPE");
            nuint notification = X11Native.InternAtom(_dpy, "_NET_WM_WINDOW_TYPE_NOTIFICATION");
            foreach (var label in labels)
            {
                var box = DisplayMath.IdentifyBox(label.Bounds);
                nuint window = X11Native.CreateOverrideRedirectWindow(_dpy, _root, box.X, box.Y, box.W, box.H, _bgPixel);
                if (window == X11Native.None) continue;
                X11Native.SelectInput(_dpy, window, X11Native.ExposureMask);
                if (_xfixesMajor >= 2) X11Native.SetEmptyInputShape(_dpy, window); // 点击穿透
                if (opacity != X11Native.None) X11Native.SetCardinalProperty(_dpy, window, opacity, OverlayOpacity);
                if (windowType != X11Native.None && notification != X11Native.None)
                    X11Native.SetAtomProperty(_dpy, window, windowType, notification);
                X11Native.MapRaised(_dpy, window);
                _overlays[window] = (label.Text ?? string.Empty, box.W, box.H);
            }
            if (_overlays.Count > 0) _overlayCloseAt = Environment.TickCount64 + IdentifyMs;
        }
        X11Native.Flush(_dpy);
    }

    private void EnsureColors()
    {
        if (_colorsReady || _dpy == IntPtr.Zero) return;
        var (br, bg, bb) = IdentifyGlyphs.Background;
        var (ar, ag, ab) = IdentifyGlyphs.Accent;
        var (fr, fg, fb) = IdentifyGlyphs.Foreground;
        _bgPixel = X11Native.AllocColor(_dpy, br, bg, bb);
        _accentPixel = X11Native.AllocColor(_dpy, ar, ag, ab);
        _fgPixel = X11Native.AllocColor(_dpy, fr, fg, fb);
        _colorsReady = true;
    }

    private void PaintOverlay(nuint window, string text, int width, int height)
    {
        if (_dpy == IntPtr.Zero) return;
        IntPtr gc = X11Native.CreateGC(_dpy, window);
        if (gc == IntPtr.Zero) return;
        try
        {
            X11Native.SetForeground(_dpy, gc, _bgPixel);
            X11Native.FillRectangle(_dpy, window, gc, 0, 0, width, height);
            X11Native.SetForeground(_dpy, gc, _accentPixel);
            foreach (var r in IdentifyGlyphs.BorderRects(width, height)) X11Native.FillRectangle(_dpy, window, gc, r.X, r.Y, r.W, r.H);
            X11Native.SetForeground(_dpy, gc, _fgPixel);
            foreach (var r in IdentifyGlyphs.TextRects(text, width, height)) X11Native.FillRectangle(_dpy, window, gc, r.X, r.Y, r.W, r.H);
        }
        finally
        {
            X11Native.FreeGC(_dpy, gc);
        }
        X11Native.Flush(_dpy);
    }

    private void CloseOverlays()
    {
        _overlayCloseAt = 0;
        if (_overlays.Count == 0) return;
        if (_dpy != IntPtr.Zero && !X11Native.IsBroken(_dpy))
        {
            foreach (var window in _overlays.Keys) X11Native.DestroyWindow(_dpy, window);
        }
        _overlays.Clear();
    }

    // ---------------- 释放 ----------------

    /// <summary>结束输入线程：线程退出前退出远程模式、停止监听、关闭浮层与 X 连接（最多等待 1 秒）。</summary>
    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        Wake();
        var thread = _thread;
        if (thread is not null && !OnLoopThread) thread.Join(TimeSpan.FromSeconds(1));
    }
}
