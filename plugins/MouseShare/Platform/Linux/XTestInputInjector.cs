// =====================================================================================
// XTest 键鼠注入（被控方）。
//   - 自己的 X 连接（懒加载；连接失败后 2 秒内不再重试），所有 X 调用在锁内进行（会被多个线程并发调用），每次注入后 XFlush；
//   - IsAvailable：连接成功且服务器有 XTEST 扩展；
//   - 移动：XTestFakeMotionEvent（根窗口像素坐标，即 X11DisplayProvider 上报的坐标系）；
//   - 鼠标键：协议 1 左 / 2 右 / 3 中 / 4 侧键1 / 5 侧键2 → X 按钮 1 / 3 / 2 / 8 / 9；
//   - 滚轮：120 一格换算为按钮 4 上 / 5 下 / 6 左 / 7 右的按下 + 松开，不足一格的余量按方向累加，方向改变时清零；
//   - 键盘：协议键 → X 键码（evdev + 8），按键码注入，由被控方当前的键盘布局翻译（与 Windows 按扫描码注入一致）。
// 注入的事件来自 XTest 设备（“Virtual core XTEST pointer / keyboard”），X11InputCapture 按设备过滤，不会被当成本机用户输入。
// =====================================================================================

using System.Runtime.Versioning;

namespace MouseShare.Platform.Linux;

/// <summary>XTest 键鼠注入。</summary>
public sealed class XTestInputInjector : InjectorBase, IDisposable
{
    private const long RetryIntervalMs = 2000;

    private readonly string? _displayName;
    private readonly object _lock = new();
    private readonly WheelAccumulator _verticalWheel = new();
    private readonly WheelAccumulator _horizontalWheel = new();
    private IntPtr _dpy;
    private bool _hasXTest;
    private long _nextAttempt;
    private bool _disposed;

    public XTestInputInjector(string? displayName)
    {
        _displayName = displayName;
    }

    /// <summary>传给 XOpenDisplay 的显示名。</summary>
    public string? DisplayName => _displayName;

    /// <summary>X 连接成功且服务器支持 XTEST。</summary>
    public override bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return false;
            lock (_lock)
            {
                try
                {
                    return EnsureConnected();
                }
                catch
                {
                    Disconnect();
                    return false;
                }
            }
        }
    }

    protected override void InjectMove(int x, int y)
    {
        if (!OperatingSystem.IsLinux()) return;
        lock (_lock)
        {
            try
            {
                if (!EnsureConnected()) return;
                X11Native.XTestFakeMotion(_dpy, x, y);
                Commit();
            }
            catch
            {
                Disconnect();
            }
        }
    }

    protected override void InjectButton(int button, bool down)
    {
        if (!OperatingSystem.IsLinux()) return;
        int xButton = X11Input.ToXButton(button);
        if (xButton == 0) return;
        lock (_lock)
        {
            try
            {
                if (!EnsureConnected()) return;
                X11Native.XTestFakeButton(_dpy, xButton, down);
                Commit();
            }
            catch
            {
                Disconnect();
            }
        }
    }

    protected override void InjectWheel(int delta, bool horizontal)
    {
        if (!OperatingSystem.IsLinux()) return;
        lock (_lock)
        {
            try
            {
                if (!EnsureConnected()) return;
                int notches = (horizontal ? _horizontalWheel : _verticalWheel).Add(delta);
                if (notches == 0) return;
                int xButton = X11Input.WheelButton(notches > 0, horizontal);
                for (int i = Math.Abs(notches); i > 0; i--)
                {
                    X11Native.XTestFakeButton(_dpy, xButton, press: true);
                    X11Native.XTestFakeButton(_dpy, xButton, press: false);
                }
                Commit();
            }
            catch
            {
                Disconnect();
            }
        }
    }

    protected override void InjectKey(KeyStroke key, bool down)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (X11Input.KeycodeFromKey(key) is not int keycode) return;
        lock (_lock)
        {
            try
            {
                if (!EnsureConnected()) return;
                X11Native.XTestFakeKey(_dpy, keycode, down);
                Commit();
            }
            catch
            {
                Disconnect();
            }
        }
    }

    /// <summary>立即发出请求；连接已断开时关闭，下次调用重连。调用方持有锁。</summary>
    [SupportedOSPlatform("linux")]
    private void Commit()
    {
        X11Native.Flush(_dpy);
        if (X11Native.IsBroken(_dpy)) Disconnect();
    }

    /// <summary>确保连接可用（调用方持有锁）。</summary>
    [SupportedOSPlatform("linux")]
    private bool EnsureConnected()
    {
        if (_disposed) return false;
        if (_dpy != IntPtr.Zero)
        {
            if (!X11Native.IsBroken(_dpy)) return _hasXTest;
            Disconnect();
        }
        long now = Environment.TickCount64;
        if (now < _nextAttempt) return false;
        _nextAttempt = now + RetryIntervalMs;

        _dpy = X11Native.OpenDisplay(_displayName);
        if (_dpy == IntPtr.Zero) return false;
        _hasXTest = X11Native.XTestQuery(_dpy);
        if (_hasXTest) X11Native.XTestGrabControl(_dpy);
        _verticalWheel.Reset();
        _horizontalWheel.Reset();
        return _hasXTest;
    }

    private void Disconnect()
    {
        var dpy = _dpy;
        _dpy = IntPtr.Zero;
        _hasXTest = false;
        if (dpy != IntPtr.Zero && OperatingSystem.IsLinux())
        {
            try
            {
                X11Native.CloseDisplay(dpy);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Disconnect();
        }
    }
}
