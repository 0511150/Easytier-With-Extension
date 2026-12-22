using MouseShare.Platform;

namespace MouseShare.Engine;

public sealed record EngineState(bool Remote, string? TargetDevice, string? ControlledBy, string? ActiveDevice, string? ActiveMonitor);

/// <summary>光标的精确位置：所在设备与显示器，以及在该显示器内的相对位置（0~1，左上为 0）。用于在排列图上画指针。</summary>
public sealed record PointerPosition(string DeviceId, string MonitorId, double X, double Y)
{
    /// <summary>由显示器与其所属设备输入坐标系里的点换算（取像素中心，截到显示器范围内）。</summary>
    public static PointerPosition FromPixel(PlacedMonitor m, int x, int y)
    {
        var p = m.Pixel;
        double fx = p.W > 0 ? Math.Clamp((x - p.X + 0.5) / p.W, 0, 1) : 0.5;
        double fy = p.H > 0 ? Math.Clamp((y - p.Y + 0.5) / p.H, 0, 1) : 0.5;
        return new PointerPosition(m.DeviceId, m.MonitorId, fx, fy);
    }

    /// <summary>在排列（布局坐标）中的位置。</summary>
    public (double X, double Y) ToLayout(LayoutRect layout) => (layout.X + X * layout.W, layout.Y + Y * layout.H);
}

/// <summary>
/// 键鼠引擎（与平台无关的跨屏状态机），通过 <see cref="IInputCapture"/> / <see cref="IInputInjector"/> / <see cref="IIdentifyOverlay"/> 使用平台能力。
/// <list type="bullet">
/// <item>本机光标碰到与其他设备相接的边时切换为“控制对方”：本机光标停在离开时所在显示器的中心并隐藏，
/// 捕获端抑制本机键鼠，相对位移按两台显示器的布局比例换算成对方桌面的绝对坐标发送过去；碰到通往本机的边时恢复。</item>
/// <item>被其他设备控制时注入对方发来的键鼠；本机鼠标被明显移动或点击时收回控制权。</item>
/// </list>
/// 捕获端回调与 <see cref="IInputCapture.Post"/> 投递的操作都在输入线程上串行执行，“仅输入线程访问”的字段无需加锁；
/// 回调必须很快返回：只做坐标计算与入队发送。
/// </summary>
public sealed class InputEngine : IInputCaptureSink, IDisposable
{
    public const double TakeBackPixels = 40;
    private const long TakeBackWindowMs = 300;
    public const int DefaultEdgePushPixels = 18;
    private const long EdgePushWindowMs = 300;
    private const long ReturnCooldownMs = 150;
    private const long QuickRejectWindowMs = 500;
    private const long RejectCooldownMs = 1000;

    private readonly IInputCapture _capture;
    private readonly IInputInjector _injector;
    private readonly IIdentifyOverlay _overlay;
    private readonly Func<string, byte[], bool> _send;

    // 跨线程读写
    private volatile LayoutSnapshot? _snapshot;
    private volatile bool _enabled = true;
    private volatile bool _remoteFlag;
    private volatile string? _stateTarget;
    private volatile string? _controlledBy;
    private volatile string? _activeDevice;
    private volatile string? _activeMonitor;
    private volatile bool _resetTakeBack;
    private volatile bool _listenWanted;
    private volatile PointerPosition? _pointer;

    // 仅输入线程访问
    private bool _remote;
    private PlacedMonitor? _target;
    private double _vx, _vy;
    private int _lastSentX = int.MinValue, _lastSentY = int.MinValue;
    private PlacedMonitor? _parkMonitor;
    private (int X, int Y) _returnPoint;
    private int _remoteButtons;
    private int _localButtons;
    private readonly HashSet<KeyStroke> _localKeys = [];
    private double _takeBackDistance;
    private long _lastPhysicalMove;
    private readonly Dictionary<string, bool> _remoteCanReceive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _rejectCooldownUntil = new(StringComparer.Ordinal);
    private long _enteredAt;
    private long _returnedAt = long.MinValue / 2;
    private string? _edgeMonitorId;
    private Edge? _edgeSide;
    private int _edgePush;
    private long _lastEdgePushAt;

    /// <summary>贴边后需向外继续推动的像素阈值（0 表示触边即切，便于测试或关闭防误触）。</summary>
    public int EdgePushPixels { get; set; } = DefaultEdgePushPixels;

    public InputEngine(IInputCapture capture, IInputInjector injector, IIdentifyOverlay overlay, Func<string, byte[], bool> send)
    {
        _capture = capture;
        _injector = injector;
        _overlay = overlay;
        _send = send;
        _capture.Start(this);
    }

    /// <summary>控制状态、光标所在显示器变化时触发（线程池线程）。</summary>
    public event Action? StateChanged;

    public EngineState Current => new(_remoteFlag, _stateTarget, _controlledBy, _activeDevice, _activeMonitor);

    /// <summary>
    /// 光标的精确位置（本机光标、控制其他设备时的远端光标、被控时对方注入的位置）；未监听且未被控时为 null。
    /// 每次移动都会更新（不触发 <see cref="StateChanged"/>），界面按需轮询。
    /// </summary>
    public PointerPosition? Pointer => _pointer;

    /// <summary>全局监听是否已完整开启。</summary>
    public bool IsListening { get; private set; }

    public void UpdateSnapshot(LayoutSnapshot snapshot)
    {
        _snapshot = snapshot;
        Post(() =>
        {
            if (!_remote || _target is null || _parkMonitor is null) return;
            var t = snapshot.Find(_target.DeviceId, _target.MonitorId);
            var park = snapshot.Find(snapshot.LocalId, _parkMonitor.MonitorId);
            if (t is null || park is null || !CanControl(t.DeviceId))
            {
                ReturnLocal(_returnPoint.X, _returnPoint.Y);
                return;
            }
            _target = t;
            _parkMonitor = park;
        });
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (enabled) return;
        Post(() =>
        {
            if (_remote) ReturnLocal(_returnPoint.X, _returnPoint.Y);
        });
        if (_controlledBy is { } c) ReleaseController(c, notify: true);
    }

    /// <summary>有已连接设备时才开启全局监听，没有时关闭，避免无谓地经手全部键鼠输入。</summary>
    public void SetListening(bool on)
    {
        _listenWanted = on;
        Post(() =>
        {
            if (on && !_capture.IsListening)
            {
                IsListening = _capture.StartListening();
            }
            else if (!on && _capture.IsListening)
            {
                if (_remote) ReturnLocal(_returnPoint.X, _returnPoint.Y);
                _capture.StopListening();
                IsListening = false;
                _activeDevice = _activeMonitor = null;
                if (_controlledBy is null) _pointer = null;
                RaiseState();
            }
        });
    }

    /// <summary>需要监听但尚未开启时重试（例如 macOS 上刚授予了权限）。</summary>
    public void RefreshListening() => Post(() =>
    {
        if (_listenWanted && !_capture.IsListening) IsListening = _capture.StartListening();
    });

    /// <summary>与某台设备的连接断开。</summary>
    public void PeerLost(string deviceId)
    {
        Post(() =>
        {
            _remoteCanReceive.Remove(deviceId);
            _rejectCooldownUntil.Remove(deviceId);
            if (_remote && _target?.DeviceId == deviceId) ReturnLocal(_returnPoint.X, _returnPoint.Y);
        });
        if (_controlledBy == deviceId) ReleaseController(deviceId, notify: false);
    }

    /// <summary>在本机各显示器中央短暂显示编号（显示器 id -> 编号）。</summary>
    public void ShowIdentify(IReadOnlyDictionary<string, string> numbers) => Post(() =>
    {
        var snap = _snapshot;
        var labels = new List<IdentifyLabel>();
        if (snap is not null)
        {
            foreach (var m in snap.Local)
            {
                if (numbers.TryGetValue(m.MonitorId, out var text)) labels.Add(new IdentifyLabel(m.Pixel, text));
            }
        }
        _overlay.ShowIdentify(labels);
    });

    // ---------------- 被控方：处理对方发来的键鼠 ----------------

    public Func<string, bool> CanReceive { get; set; } = _ => true;

    /// <summary>本机是否拥有对指定目标设备的控制权（同域且本机是该域控制者）。</summary>
    public Func<string, bool> CanControl { get; set; } = _ => true;

    public void RecheckReceiver()
    {
        if (_controlledBy is { } id && !CanReceive(id)) ReleaseController(id, notify: true);
    }

    /// <summary>域控制权变化后若本机已失去当前远端目标的控制权，立刻退回本机光标。</summary>
    public void RecheckController() => Post(() =>
    {
        if (_remote && _target is not null && !CanControl(_target.DeviceId))
        {
            ReturnLocal(_returnPoint.X, _returnPoint.Y);
        }
    });

    public void HandleRemote(string from, MsgType type, byte[] payload)
    {
        // TakeBack 和 Leave 属于连接管理，即使关闭接收也必须允许对方归还控制。
        if (type is MsgType.Enter or MsgType.MouseMove or MsgType.MouseButton or MsgType.MouseWheel or MsgType.Key
            && !CanReceive(from))
        {
            if (_controlledBy == from) ReleaseController(from, notify: true);
            else if (type == MsgType.Enter) _send(from, Protocol.Frame(MsgType.TakeBack));
            return;
        }
        switch (type)
        {
            case MsgType.Enter:
            {
                // 本机正在控制别的设备、已停用或无法注入时拒绝，让对方收回光标
                if (!_enabled || _remoteFlag || !_injector.IsAvailable)
                {
                    _send(from, Protocol.Frame(MsgType.TakeBack));
                    return;
                }
                var prev = _controlledBy;
                if (prev is not null && prev != from) _injector.ReleaseAll();
                _controlledBy = from;
                _resetTakeBack = true;
                var (x, y) = Protocol.ReadPoint(payload);
                _injector.MoveTo(x, y);
                SetInjectedPointer(x, y);
                RaiseState();
                break;
            }
            case MsgType.Leave:
                if (_controlledBy == from) ReleaseController(from, notify: false);
                break;
            case MsgType.MouseMove when _controlledBy == from:
            {
                var (x, y) = Protocol.ReadPoint(payload);
                _injector.MoveTo(x, y);
                SetInjectedPointer(x, y);
                break;
            }
            case MsgType.MouseButton when _controlledBy == from:
            {
                var (button, down) = Protocol.ReadButton(payload);
                _injector.Button(button, down);
                break;
            }
            case MsgType.MouseWheel when _controlledBy == from:
            {
                var (delta, horizontal) = Protocol.ReadWheel(payload);
                _injector.Wheel(delta, horizontal);
                break;
            }
            case MsgType.Key when _controlledBy == from:
            {
                var (vk, scan, ext, down) = Protocol.ReadKey(payload);
                _injector.Key(new KeyStroke(vk, scan, ext), down);
                break;
            }
            case MsgType.TakeBack:
                Post(() =>
                {
                    if (_remote && _target?.DeviceId == from)
                    {
                        long now = Environment.TickCount64;
                        if (now - _enteredAt <= QuickRejectWindowMs)
                        {
                            _rejectCooldownUntil[from] = now + RejectCooldownMs;
                        }
                        ReturnLocal(_returnPoint.X, _returnPoint.Y);
                    }
                });
                break;
            case MsgType.ReceiveState:
            {
                bool canReceive = Protocol.ReadReceiveState(payload);
                Post(() =>
                {
                    _remoteCanReceive[from] = canReceive;
                    if (!canReceive && _remote && _target?.DeviceId == from) ReturnLocal(_returnPoint.X, _returnPoint.Y);
                });
                break;
            }
        }
    }

    private void ReleaseController(string controller, bool notify)
    {
        if (_controlledBy != controller) return;
        _controlledBy = null;
        // 没有监听时拿不到本机光标位置，不再显示对方最后注入的位置
        if (!IsListening) _pointer = null;
        // 可能在捕获回调中调用：注入放到线程池，不在输入线程上注入
        ThreadPool.QueueUserWorkItem(_ => _injector.ReleaseAll());
        if (notify) _send(controller, Protocol.Frame(MsgType.TakeBack));
        RaiseState();
    }

    // ---------------- 捕获端回调（输入线程） ----------------

    void IInputCaptureSink.OnPointerMoved(int x, int y, int dx, int dy)
    {
        if (_remote) return;

        // 正被其他设备控制：本机鼠标被明显移动时收回控制权
        if (_controlledBy is { } controller)
        {
            ConsumeTakeBackReset();
            long now = Environment.TickCount64;
            if (now - _lastPhysicalMove > TakeBackWindowMs) _takeBackDistance = 0;
            _lastPhysicalMove = now;
            _takeBackDistance += Math.Abs(dx) + Math.Abs(dy);
            if (_takeBackDistance > TakeBackPixels) ReleaseController(controller, notify: true);
        }

        var snap = _snapshot;
        var m = snap?.LocalAtOrNearest(x, y);
        if (snap is null || m is null)
        {
            ResetEdgePush();
            return;
        }
        SetActive(m);
        _pointer = PointerPosition.FromPixel(m, x, y);
        if (!_enabled || _localButtons != 0 || _controlledBy is not null || !snap.HasRemote)
        {
            ResetEdgePush();
            return;
        }
        TryLeaveLocal(snap, m, x, y, dx, dy);
    }

    void IInputCaptureSink.OnRelativeMove(int dx, int dy)
    {
        if (!_remote || _target is null) return;
        if (dx != 0 || dy != 0) MoveVirtual(dx, dy);
    }

    void IInputCaptureSink.OnButton(int button, bool down)
    {
        if (button is < 1 or > 5) return;
        if (_remote)
        {
            var target = _target;
            if (target is null) return;
            if (down) _remoteButtons |= 1 << button;
            else _remoteButtons &= ~(1 << button);
            Send(target, Protocol.ButtonFrame(button, down));
            return;
        }

        if (down) _localButtons |= 1 << button;
        else _localButtons &= ~(1 << button);

        // 正被其他设备控制：本机鼠标被点击时收回控制权
        if (_controlledBy is { } controller)
        {
            ConsumeTakeBackReset();
            if (down) ReleaseController(controller, notify: true);
        }
    }

    void IInputCaptureSink.OnWheel(int delta, bool horizontal)
    {
        if (!_remote || _target is not { } target) return;
        Send(target, Protocol.WheelFrame(delta, horizontal));
    }

    void IInputCaptureSink.OnKey(KeyStroke key, bool down)
    {
        if (_remote && _target is { } t)
        {
            if (!_send(t.DeviceId, Protocol.KeyFrame(key.Vk, key.Scan, key.Extended, down)))
            {
                Post(() => ReturnLocal(_returnPoint.X, _returnPoint.Y));
            }
            return;
        }
        if (down) _localKeys.Add(key);
        else _localKeys.Remove(key);
    }

    void IInputCaptureSink.OnCaptureLost()
    {
        if (_remote) ReturnLocal(_returnPoint.X, _returnPoint.Y);
    }

    private void ConsumeTakeBackReset()
    {
        if (!_resetTakeBack) return;
        _resetTakeBack = false;
        _takeBackDistance = 0;
    }

    // ---------------- 控制方：跨屏状态机（输入线程） ----------------

    /// <summary>光标碰到本机桌面的外边缘且向外推动达到阈值、该处紧挨着其他设备时，切换为控制该设备。</summary>
    private bool TryLeaveLocal(LayoutSnapshot snap, PlacedMonitor m, int x, int y, int dx, int dy)
    {
        var p = m.Pixel;
        int cx = Math.Clamp(x, p.X, p.Right - 1), cy = Math.Clamp(y, p.Y, p.Bottom - 1);

        Edge edge;
        int alongPx;
        (int X, int Y) returnPoint;
        int overshoot;
        int outward;

        if (x <= p.X && !snap.LocalContains(p.X - 1, cy))
        {
            edge = Edge.Left;
            alongPx = cy;
            returnPoint = (p.X + 1, cy);
            overshoot = p.X - x;
            outward = -dx;
        }
        else if (x >= p.Right - 1 && !snap.LocalContains(p.Right, cy))
        {
            edge = Edge.Right;
            alongPx = cy;
            returnPoint = (p.Right - 2, cy);
            overshoot = x - (p.Right - 1);
            outward = dx;
        }
        else if (y <= p.Y && !snap.LocalContains(cx, p.Y - 1))
        {
            edge = Edge.Up;
            alongPx = cx;
            returnPoint = (cx, p.Y + 1);
            overshoot = p.Y - y;
            outward = -dy;
        }
        else if (y >= p.Bottom - 1 && !snap.LocalContains(cx, p.Bottom))
        {
            edge = Edge.Down;
            alongPx = cx;
            returnPoint = (cx, p.Bottom - 2);
            overshoot = y - (p.Bottom - 1);
            outward = dy;
        }
        else
        {
            ResetEdgePush();
            return false;
        }

        int threshold = EdgePushPixels;
        if (threshold > 0)
        {
            long now = Environment.TickCount64;
            if (now - _returnedAt < ReturnCooldownMs)
            {
                ResetEdgePush();
                return false;
            }
            bool sameEdge = _edgeMonitorId == m.MonitorId && _edgeSide == edge && now - _lastEdgePushAt <= EdgePushWindowMs;
            if (!sameEdge)
            {
                _edgeMonitorId = m.MonitorId;
                _edgeSide = edge;
                _edgePush = Math.Max(0, overshoot);
                _lastEdgePushAt = now;
            }
            else
            {
                int push = Math.Max(Math.Max(0, overshoot), Math.Max(0, outward));
                if (push > 0)
                {
                    _edgePush += push;
                    _lastEdgePushAt = now;
                }
            }
            if (_edgePush < threshold) return false;
        }

        bool entered = TryEnter(snap, m, edge, alongPx, returnPoint);
        if (entered) ResetEdgePush();
        return entered;
    }

    private void ResetEdgePush()
    {
        _edgeMonitorId = null;
        _edgeSide = null;
        _edgePush = 0;
        _lastEdgePushAt = 0;
    }

    private bool TryEnter(LayoutSnapshot snap, PlacedMonitor from, Edge edge, int pixelAlong, (int X, int Y) returnPoint)
    {
        double along = Geometry.AlongFromPixel(from, edge, pixelAlong);
        var to = Geometry.FindNeighbor(snap.All, from, edge, along);
        if (to is null || to.DeviceId == snap.LocalId) return false;
        if (!CanControl(to.DeviceId)) return false;
        if (_remoteCanReceive.TryGetValue(to.DeviceId, out bool canReceive) && !canReceive) return false;
        if (_rejectCooldownUntil.TryGetValue(to.DeviceId, out long until) && Environment.TickCount64 < until) return false;

        var (ex, ey) = Geometry.EntryPixel(to, edge, along);
        if (!_send(to.DeviceId, Protocol.PointFrame(MsgType.Enter, ex, ey))) return false;

        _remote = true;
        _remoteFlag = true;
        _enteredAt = Environment.TickCount64;
        _target = to;
        _stateTarget = to.DeviceId;
        _vx = ex + 0.5;
        _vy = ey + 0.5;
        _lastSentX = ex;
        _lastSentY = ey;
        _remoteButtons = 0;
        _parkMonitor = from;
        _returnPoint = returnPoint;

        var (parkX, parkY) = DisplayMath.ParkPoint(from.Pixel);
        _capture.EnterRemote(parkX, parkY);
        // 本机仍按着的键在离开前松开，否则本机程序会一直认为它们处于按下状态
        ReleaseLocalKeys();
        SetActive(to);
        _pointer = PointerPosition.FromPixel(to, ex, ey);
        RaiseState();
        return true;
    }

    /// <summary>按两台显示器的布局比例换算移动量，越过对方桌面边缘时切换到相邻设备或回到本机。</summary>
    private void MoveVirtual(int dx, int dy)
    {
        var snap = _snapshot;
        var t = _target;
        var park = _parkMonitor;
        if (snap is null || t is null || park is null)
        {
            ReturnLocal(_returnPoint.X, _returnPoint.Y);
            return;
        }

        double k = park.Factor / t.Factor;
        _vx += dx * k;
        _vy += dy * k;
        int ix = (int)Math.Floor(_vx), iy = (int)Math.Floor(_vy);

        if (!t.Pixel.Contains(ix, iy))
        {
            PlacedMonitor? inside = null;
            foreach (var m in snap.Of(t.DeviceId))
            {
                if (m.Pixel.Contains(ix, iy))
                {
                    inside = m;
                    break;
                }
            }

            if (inside is not null)
            {
                _target = t = inside;
                SetActive(inside);
            }
            else
            {
                var p = t.Pixel;
                double overL = p.X - _vx, overR = _vx - p.Right, overU = p.Y - _vy, overD = _vy - p.Bottom;
                Edge edge = Math.Max(overL, overR) >= Math.Max(overU, overD)
                    ? (overL > overR ? Edge.Left : Edge.Right)
                    : (overU > overD ? Edge.Up : Edge.Down);
                int alongPx = edge is Edge.Left or Edge.Right ? Math.Clamp(iy, p.Y, p.Bottom - 1) : Math.Clamp(ix, p.X, p.Right - 1);

                // 按住鼠标键时不跨屏（拖动无法跨设备）
                if (_remoteButtons == 0)
                {
                    double along = Geometry.AlongFromPixel(t, edge, alongPx);
                    var to = Geometry.FindNeighbor(snap.All, t, edge, along);
                    if (to is not null)
                    {
                        var (ex, ey) = Geometry.EntryPixel(to, edge, along);
                        if (to.DeviceId == snap.LocalId)
                        {
                            ReturnLocal(ex, ey);
                            return;
                        }
                        if (CanControl(to.DeviceId) && (!_remoteCanReceive.TryGetValue(to.DeviceId, out bool ok) || ok))
                        {
                            SwitchTarget(to, ex, ey);
                            return;
                        }
                    }
                }

                _vx = Math.Clamp(_vx, p.X, p.Right - 0.001);
                _vy = Math.Clamp(_vy, p.Y, p.Bottom - 0.001);
                ix = (int)Math.Floor(_vx);
                iy = (int)Math.Floor(_vy);
            }
        }

        if (ix == _lastSentX && iy == _lastSentY) return;
        _lastSentX = ix;
        _lastSentY = iy;
        _pointer = PointerPosition.FromPixel(t, ix, iy);
        Send(t, Protocol.PointFrame(MsgType.MouseMove, ix, iy));
    }

    private void SwitchTarget(PlacedMonitor to, int ex, int ey)
    {
        var old = _target;
        if (old is not null) _send(old.DeviceId, Protocol.Frame(MsgType.Leave));
        if (!_send(to.DeviceId, Protocol.PointFrame(MsgType.Enter, ex, ey)))
        {
            ReturnLocal(_returnPoint.X, _returnPoint.Y);
            return;
        }
        _target = to;
        _stateTarget = to.DeviceId;
        _vx = ex + 0.5;
        _vy = ey + 0.5;
        _lastSentX = ex;
        _lastSentY = ey;
        _remoteButtons = 0;
        SetActive(to);
        _pointer = PointerPosition.FromPixel(to, ex, ey);
        RaiseState();
    }

    private void ReturnLocal(int x, int y)
    {
        if (!_remote) return;
        var old = _target;
        _remote = false;
        _remoteFlag = false;
        _target = null;
        _stateTarget = null;
        _remoteButtons = 0;
        _returnedAt = Environment.TickCount64;
        ResetEdgePush();
        _capture.ExitRemote(x, y);
        if (old is not null) _send(old.DeviceId, Protocol.Frame(MsgType.Leave));
        if (_snapshot?.LocalAtOrNearest(x, y) is { } m)
        {
            SetActive(m);
            _pointer = PointerPosition.FromPixel(m, x, y);
        }
        RaiseState();
    }

    private void Send(PlacedMonitor target, byte[] frame)
    {
        if (!_send(target.DeviceId, frame))
        {
            // 连接已断开：投递到输入线程恢复本机，不在捕获回调里改动光标与窗口
            Post(() => ReturnLocal(_returnPoint.X, _returnPoint.Y));
        }
    }

    private void ReleaseLocalKeys()
    {
        if (_localKeys.Count == 0) return;
        var keys = _localKeys.ToArray();
        _localKeys.Clear();
        // 注入不在输入线程上进行（Windows 钩子线程要及时处理注入事件本身经过的钩子回调）
        ThreadPool.QueueUserWorkItem(_ => _injector.ReleaseKeys(keys));
    }

    /// <summary>被控时对方注入的光标位置（本机输入坐标）。</summary>
    private void SetInjectedPointer(int x, int y)
    {
        if (_snapshot?.LocalAtOrNearest(x, y) is { } m) _pointer = PointerPosition.FromPixel(m, x, y);
    }

    private void SetActive(PlacedMonitor m)
    {
        if (m.DeviceId == _activeDevice && m.MonitorId == _activeMonitor) return;
        _activeDevice = m.DeviceId;
        _activeMonitor = m.MonitorId;
        RaiseState();
    }

    private void RaiseState()
    {
        var handler = StateChanged;
        if (handler is not null) ThreadPool.QueueUserWorkItem(_ => handler());
    }

    private void Post(Action action) => _capture.Post(action);

    /// <summary>回到本机、停止监听并松开所有注入的键（最多等待 1 秒）。捕获端由平台对象负责释放。</summary>
    public void Dispose()
    {
        var done = new ManualResetEventSlim();
        Post(() =>
        {
            try
            {
                if (_remote) ReturnLocal(_returnPoint.X, _returnPoint.Y);
                if (_capture.IsListening) _capture.StopListening();
                IsListening = false;
            }
            finally
            {
                done.Set();
            }
        });
        done.Wait(TimeSpan.FromSeconds(1));
        _injector.ReleaseAll();
    }
}
