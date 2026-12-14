using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace MouseShare.Platform.Windows;

/// <summary>
/// Windows 键鼠捕获：在独立的消息线程上安装低级键盘 / 鼠标钩子（WH_KEYBOARD_LL / WH_MOUSE_LL）。
/// <list type="bullet">
/// <item>本地模式：钩子只观察，把光标目标位置、鼠标键与键盘交给引擎；引擎在回调中决定切换时，触发切换的这次移动被吞掉。</item>
/// <item>远程模式：吞掉本机全部键鼠事件；鼠标移动量 = 钩子位置 − 停放点（已含本机指针加速），随后把光标放回停放点；
/// 停放点下方放一个 1×1 的近乎透明置顶窗口，借窗口类光标把本机光标隐藏。</item>
/// </list>
/// 钩子回调必须很快返回；本插件注入的事件（带 <see cref="WindowsInputInjector.Signature"/>）直接放行，不交给引擎。
/// 同时负责“识别”浮层（同一消息线程上的分层窗口）。
/// </summary>
public sealed class WindowsInputCapture : IInputCapture, IIdentifyOverlay
{
    private const uint WM_INVOKE = Win32.WM_APP + 1;
    private const int IdentifyTimerId = 1;
    private const int IdentifyMs = 2500;
    private const int RemoteWatchTimerId = 2;
    private const int RemoteWatchMs = 250;
    private const int RemoteEscapePixels = 4;
    private const int HiderSize = 5;
    private const string HiderClass = "EasyTierMouseShareHider";
    private const string OverlayClass = "EasyTierMouseShareIdentify";

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly Win32.WndProc _wndProc;
    private readonly Win32.HookProc _mouseProc;
    private readonly Win32.HookProc _keyProc;
    private readonly Dictionary<IntPtr, string> _overlays = [];

    private Thread? _thread;
    private int _threadId;
    private IInputCaptureSink? _sink;
    private IntPtr _hInstance;
    private IntPtr _hwnd;
    private IntPtr _blankCursor;
    private IntPtr _mouseHook;
    private IntPtr _keyHook;

    // 仅消息线程访问
    private bool _remote;
    private Win32.POINT _park;
    private long _lastHookTick;
    private bool _captureLostByEscape;

    public WindowsInputCapture()
    {
        _wndProc = WndProc;
        _mouseProc = MouseHookProc;
        _keyProc = KeyHookProc;
    }

    public bool IsListening => _mouseHook != IntPtr.Zero || _keyHook != IntPtr.Zero;

    public void Start(IInputCaptureSink sink)
    {
        if (_thread is not null) return;
        _sink = sink;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "MouseShare.Input", Priority = ThreadPriority.Highest };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public void Post(Action action)
    {
        _queue.Enqueue(action);
        if (_hwnd != IntPtr.Zero) Win32.PostMessage(_hwnd, WM_INVOKE, IntPtr.Zero, IntPtr.Zero);
    }

    public bool StartListening()
    {
        if (_mouseHook == IntPtr.Zero) _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, _hInstance, 0);
        if (_keyHook == IntPtr.Zero) _keyHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyProc, _hInstance, 0);
        return _mouseHook != IntPtr.Zero && _keyHook != IntPtr.Zero;
    }

    public void StopListening()
    {
        if (_mouseHook != IntPtr.Zero) Win32.UnhookWindowsHookEx(_mouseHook);
        if (_keyHook != IntPtr.Zero) Win32.UnhookWindowsHookEx(_keyHook);
        _mouseHook = _keyHook = IntPtr.Zero;
    }

    public void EnterRemote(int parkX, int parkY)
    {
        _remote = true;
        _captureLostByEscape = false;
        _park = new Win32.POINT { X = parkX, Y = parkY };
        _lastHookTick = Environment.TickCount64;
        if (!Win32.SetCursorPos(_park.X, _park.Y))
        {
            // UAC / 安全桌面等场景下无法移动光标：立即放弃进入远程模式，避免半截状态把光标丢在中心或边框
            _remote = false;
            _captureLostByEscape = true;
            Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
            Post(() => _sink?.OnCaptureLost());
            return;
        }
        int half = HiderSize / 2;
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, _park.X - half, _park.Y - half, HiderSize, HiderSize, Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        Win32.SetCursor(_blankCursor);
        Win32.SetTimer(_hwnd, (UIntPtr)RemoteWatchTimerId, RemoteWatchMs, IntPtr.Zero);
    }

    public void ExitRemote(int x, int y)
    {
        _remote = false;
        bool escaped = _captureLostByEscape;
        _captureLostByEscape = false;
        Win32.KillTimer(_hwnd, (UIntPtr)RemoteWatchTimerId);
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        // 若是因为钩子丢失/光标已逃逸才退出，不再强行把用户正在移动的光标瞬移回边框
        if (!escaped) Win32.SetCursorPos(x, y);
    }

    /// <summary>在本机各显示器中央短暂显示编号。</summary>
    public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels)
    {
        if (_thread is null) return;
        if (Environment.CurrentManagedThreadId != _threadId)
        {
            Post(() => ShowIdentify(labels));
            return;
        }

        CloseOverlays();
        foreach (var label in labels)
        {
            var box = DisplayMath.IdentifyBox(label.Bounds);
            var h = Win32.CreateWindowEx(
                Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TOPMOST | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT,
                OverlayClass, string.Empty, Win32.WS_POPUP, box.X, box.Y, box.W, box.H, IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);
            if (h == IntPtr.Zero) continue;
            Win32.SetLayeredWindowAttributes(h, 0, 235, Win32.LWA_ALPHA);
            int round = 2;
            Win32.DwmSetWindowAttribute(h, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            _overlays[h] = label.Text;
            Win32.ShowWindow(h, Win32.SW_SHOWNOACTIVATE);
        }
        Win32.SetTimer(_hwnd, (UIntPtr)IdentifyTimerId, IdentifyMs, IntPtr.Zero);
    }

    // ---------------- 钩子 ----------------

    private unsafe IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _sink is { } sink)
        {
            _lastHookTick = Environment.TickCount64;
            var info = *(Win32.MSLLHOOKSTRUCT*)lParam;
            if (info.dwExtraInfo != WindowsInputInjector.Signature)
            {
                bool wasRemote = _remote;
                try
                {
                    if (wasRemote) OnRemoteMouse(sink, (int)wParam, info);
                    else OnLocalMouse(sink, (int)wParam, info);
                }
                catch
                {
                    // 钩子里绝不能抛出异常
                }
                // 远程模式吞掉全部鼠标事件；本地模式只吞掉触发切换的那次移动
                if (wasRemote || _remote) return 1;
            }
        }
        return Win32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private unsafe IntPtr KeyHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _sink is { } sink)
        {
            var info = *(Win32.KBDLLHOOKSTRUCT*)lParam;
            if (info.dwExtraInfo != WindowsInputInjector.Signature)
            {
                int msg = (int)wParam;
                bool down = msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
                var key = new KeyStroke((ushort)info.vkCode, (ushort)info.scanCode, (info.flags & Win32.LLKHF_EXTENDED) != 0);
                bool wasRemote = _remote;
                try
                {
                    sink.OnKey(key, down);
                }
                catch
                {
                }
                if (wasRemote || _remote) return 1;
            }
        }
        return Win32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static int ButtonOf(int msg, uint mouseData, out bool down)
    {
        down = msg is Win32.WM_LBUTTONDOWN or Win32.WM_RBUTTONDOWN or Win32.WM_MBUTTONDOWN or Win32.WM_XBUTTONDOWN;
        return msg switch
        {
            Win32.WM_LBUTTONDOWN or Win32.WM_LBUTTONUP => 1,
            Win32.WM_RBUTTONDOWN or Win32.WM_RBUTTONUP => 2,
            Win32.WM_MBUTTONDOWN or Win32.WM_MBUTTONUP => 3,
            Win32.WM_XBUTTONDOWN or Win32.WM_XBUTTONUP => (mouseData >> 16) == 2 ? 5 : 4,
            _ => 0
        };
    }

    private static void OnLocalMouse(IInputCaptureSink sink, int msg, in Win32.MSLLHOOKSTRUCT info)
    {
        int button = ButtonOf(msg, info.mouseData, out bool down);
        if (button > 0)
        {
            sink.OnButton(button, down);
        }
        else if (msg == Win32.WM_MOUSEMOVE)
        {
            // 回调时系统尚未移动光标：与当前位置之差即本次物理移动量（被控时光标还会被注入移动，不能用上一次钩子位置）
            int dx = 0, dy = 0;
            if (Win32.GetCursorPos(out var cur))
            {
                dx = info.pt.X - cur.X;
                dy = info.pt.Y - cur.Y;
            }
            sink.OnPointerMoved(info.pt.X, info.pt.Y, dx, dy);
        }
    }

    private void OnRemoteMouse(IInputCaptureSink sink, int msg, in Win32.MSLLHOOKSTRUCT info)
    {
        switch (msg)
        {
            case Win32.WM_MOUSEMOVE:
            {
                // 回调时系统尚未移动光标，当前位置即停放点；两者之差就是本次移动量（已含本机指针加速）
                if (!Win32.GetCursorPos(out var cur)) cur = _park;
                int dx = info.pt.X - cur.X, dy = info.pt.Y - cur.Y;
                if (cur.X != _park.X || cur.Y != _park.Y)
                {
                    if (!Win32.SetCursorPos(_park.X, _park.Y))
                    {
                        _captureLostByEscape = true;
                        sink.OnCaptureLost();
                        break;
                    }
                }
                if (dx != 0 || dy != 0) sink.OnRelativeMove(dx, dy);
                break;
            }
            case Win32.WM_MOUSEWHEEL:
            case Win32.WM_MOUSEHWHEEL:
                sink.OnWheel((short)(info.mouseData >> 16), msg == Win32.WM_MOUSEHWHEEL);
                break;
            default:
            {
                int button = ButtonOf(msg, info.mouseData, out bool down);
                if (button > 0) sink.OnButton(button, down);
                break;
            }
        }
    }

    // ---------------- 消息线程 ----------------

    private void ThreadMain()
    {
        _threadId = Environment.CurrentManagedThreadId;
        _hInstance = Win32.GetModuleHandle(null);
        // 全透明光标：AND 掩码全 1、XOR 掩码全 0
        var and = Enumerable.Repeat((byte)0xFF, 32 * 32 / 8).ToArray();
        var xor = new byte[32 * 32 / 8];
        _blankCursor = Win32.CreateCursor(_hInstance, 0, 0, 32, 32, and, xor);

        RegisterClass(HiderClass, _blankCursor);
        RegisterClass(OverlayClass, IntPtr.Zero);

        // 1×1 的近乎透明置顶窗口：控制对方时放在停放点下方，借窗口类光标把本机光标隐藏
        _hwnd = Win32.CreateWindowEx(
            Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TOPMOST | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_LAYERED,
            HiderClass, string.Empty, Win32.WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);
        Win32.SetLayeredWindowAttributes(_hwnd, 0, 1, Win32.LWA_ALPHA);
        _ready.Set();

        while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }

        StopListening();
        CloseOverlays();
        if (_hwnd != IntPtr.Zero) Win32.DestroyWindow(_hwnd);
    }

    private void RegisterClass(string name, IntPtr cursor)
    {
        var wc = new Win32.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = _hInstance,
            hCursor = cursor,
            lpszClassName = name
        };
        Win32.RegisterClassEx(ref wc);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_INVOKE:
                while (_queue.TryDequeue(out var action))
                {
                    try { action(); } catch { }
                }
                return IntPtr.Zero;
            case Win32.WM_SETCURSOR when hwnd == _hwnd:
                Win32.SetCursor(_blankCursor);
                return 1;
            case Win32.WM_MOUSEACTIVATE:
                return Win32.MA_NOACTIVATE;
            case Win32.WM_TIMER when hwnd == _hwnd && wParam == IdentifyTimerId:
                Win32.KillTimer(_hwnd, (UIntPtr)IdentifyTimerId);
                CloseOverlays();
                return IntPtr.Zero;
            case Win32.WM_TIMER when hwnd == _hwnd && wParam == RemoteWatchTimerId:
                CheckRemoteCaptureHealth();
                return IntPtr.Zero;
            case Win32.WM_PAINT when _overlays.TryGetValue(hwnd, out var text):
                PaintOverlay(hwnd, text);
                return IntPtr.Zero;
        }
        return Win32.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static void PaintOverlay(IntPtr hwnd, string text)
    {
        var hdc = Win32.BeginPaint(hwnd, out var ps);
        Win32.GetClientRect(hwnd, out var rc);

        var bg = Win32.CreateSolidBrush(Win32.Rgb(30, 30, 34));
        Win32.FillRect(hdc, ref rc, bg);
        Win32.DeleteObject(bg);

        // 蓝色描边
        var accent = Win32.CreateSolidBrush(Win32.Rgb(59, 130, 246));
        int t = Math.Max(3, rc.Right / 40);
        foreach (var edge in new[]
                 {
                     new Win32.RECT { Left = 0, Top = 0, Right = rc.Right, Bottom = t },
                     new Win32.RECT { Left = 0, Top = rc.Bottom - t, Right = rc.Right, Bottom = rc.Bottom },
                     new Win32.RECT { Left = 0, Top = 0, Right = t, Bottom = rc.Bottom },
                     new Win32.RECT { Left = rc.Right - t, Top = 0, Right = rc.Right, Bottom = rc.Bottom }
                 })
        {
            var r = edge;
            Win32.FillRect(hdc, ref r, accent);
        }
        Win32.DeleteObject(accent);

        var font = Win32.CreateFont(-(int)(rc.Bottom * 0.6), 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        var old = Win32.SelectObject(hdc, font);
        Win32.SetBkMode(hdc, Win32.TRANSPARENT);
        Win32.SetTextColor(hdc, Win32.Rgb(255, 255, 255));
        Win32.DrawText(hdc, text, -1, ref rc, Win32.DT_CENTER | Win32.DT_VCENTER | Win32.DT_SINGLELINE);
        Win32.SelectObject(hdc, old);
        Win32.DeleteObject(font);
        Win32.EndPaint(hwnd, ref ps);
    }

    private void CheckRemoteCaptureHealth()
    {
        if (!_remote)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)RemoteWatchTimerId);
            return;
        }
        // 光标明显离开停放点且最近没有收到鼠标钩子事件：说明低级钩子被系统超时摘掉或被安全桌面绕过
        if (Win32.GetCursorPos(out var cur)
            && (Math.Abs(cur.X - _park.X) > RemoteEscapePixels || Math.Abs(cur.Y - _park.Y) > RemoteEscapePixels)
            && Environment.TickCount64 - _lastHookTick > RemoteWatchMs)
        {
            _captureLostByEscape = true;
            _sink?.OnCaptureLost();
            // 尝试重新挂回低级钩子，避免之后整段会话失去监听
            StopListening();
            StartListening();
        }
    }

    private void CloseOverlays()
    {
        foreach (var h in _overlays.Keys) Win32.DestroyWindow(h);
        _overlays.Clear();
    }

    /// <summary>卸载钩子、关闭浮层并结束消息线程（最多等待 1 秒）。</summary>
    public void Dispose()
    {
        var thread = _thread;
        if (thread is null) return;
        Post(() =>
        {
            StopListening();
            Win32.PostQuitMessage(0);
        });
        thread.Join(TimeSpan.FromSeconds(1));
    }
}
