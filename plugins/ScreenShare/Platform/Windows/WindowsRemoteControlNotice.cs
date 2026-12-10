using System.ComponentModel;
using System.Runtime.InteropServices;
using ScreenShare.Streaming;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Windows;

/// <summary>Owns the local consent indicator, physical Escape hook and temporary window elevation.</summary>
public sealed class WindowsRemoteControlNotice : IRemoteControlNotice
{
    // A new grant must not snapshot the topmost state while the previous grant restores it.
    private static readonly object WindowStateGate = new();
    private static readonly Dictionary<WindowIdentity, bool> PendingRestorations = new();
    private static readonly nint Topmost = new(-1);
    private static readonly nint NotTopmost = new(-2);

    private const uint WM_PAINT = 0x000F;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint VK_ESCAPE = 0x1B;
    private const int WH_KEYBOARD_LL = 13;
    private const int GWL_EXSTYLE = -20;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const uint TargetPositionFlags = SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE |
        SWP_NOSENDCHANGING | SWP_ASYNCWINDOWPOS;

    private readonly VideoCaptureTarget _target;
    private readonly Action _cancel;
    private readonly string _label = Tr("正在被远程控制 · 长按 Esc 退出", "Remote control active · Hold Esc to exit");
    private readonly string _windowClass = $"EasyTierRemoteControlNotice_{Guid.NewGuid():N}";
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WindowProcedure _windowProcedure;
    private readonly KeyboardProcedure _keyboardProcedure;
    private int _stopped;
    private uint _threadId;

    // Native handles and state below are used exclusively by the message thread.
    private readonly EscapeHold _escape = new();
    private nint _window;
    private nint _font;
    private nint _targetWindow;
    private WindowIdentity _targetIdentity;
    private bool _restoreTopmost;
    private bool _originalTopmost;
    private uint _dpi;
    private Rect _bannerBounds;
    private nint _monitor;
    private long _restoreDeadline;
    private long _elevationDeadline;

    public WindowsRemoteControlNotice(VideoCaptureTarget target, Action cancel)
    {
        _target = target;
        _cancel = cancel;
        _windowProcedure = ProcessWindowMessage;
        _keyboardProcedure = ProcessKeyboardMessage;
        new Thread(Run) { IsBackground = true, Name = "ScreenShare remote control notice" }.Start();
    }

    public Task<bool> Ready => _ready.Task;
    public Task Closed => _closed.Task;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

        _ready.TrySetResult(false);
        uint thread = Volatile.Read(ref _threadId);
        if (thread != 0) PostThreadMessageW(thread, WM_QUIT, 0, 0);
    }

    private bool Stopped => Volatile.Read(ref _stopped) != 0;

    private void Run()
    {
        try { RunNativeLoop(); }
        finally { _closed.TrySetResult(); }
    }

    private void RunNativeLoop()
    {
        lock (WindowStateGate)
        {
            if (Stopped) return;

            // Create the queue before exposing the thread ID to Dispose.
            PeekMessageW(out _, 0, 0, 0, 0);
            Volatile.Write(ref _threadId, GetCurrentThreadId());
            nint instance = GetModuleHandleW(null);
            nint hook = 0;
            ushort atom = 0;
            try
            {
                if (Stopped) return;

                SetThreadDpiAwarenessContext(WindowsDpiAwareness.PerMonitorAwareV2);
                if (_target.IsWindow)
                {
                    _targetWindow = new nint(_target.WindowId);
                    _targetIdentity = IdentifyWindow(_targetWindow);
                    if (_targetIdentity.ThreadId == 0) throw new InvalidOperationException("Shared window closed");
                    foreach (var (window, topmost) in PendingRestorations.ToArray())
                    {
                        if (IdentifyWindow(window.Handle) != window || IsTopmost(window.Handle) == topmost)
                            PendingRestorations.Remove(window);
                    }
                    _originalTopmost = PendingRestorations.TryGetValue(_targetIdentity, out bool previousTopmost)
                        ? previousTopmost : IsTopmost(_targetWindow);
                }

                var windowClass = new WndClass
                {
                    Instance = instance,
                    ClassName = _windowClass,
                    Procedure = Marshal.GetFunctionPointerForDelegate(_windowProcedure)
                };
                atom = RegisterClassW(ref windowClass);
                if (atom == 0) throw new Win32Exception();

                const uint style = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT;
                _window = CreateWindowExW(style, _windowClass, _label, WS_POPUP, 0, 0, 0, 0, 0, 0, instance, 0);
                if (_window == 0 || !SetLayeredWindowAttributes(_window, 0, 255, LWA_ALPHA)) throw new Win32Exception();
                // Keep the local notice out of captures that support window exclusion.
                SetWindowDisplayAffinity(_window, WDA_EXCLUDEFROMCAPTURE);

                hook = SetWindowsHookExW(WH_KEYBOARD_LL, _keyboardProcedure, instance, 0);
                if (hook == 0 || SetTimer(_window, 1, 150, 0) == 0) throw new Win32Exception();
                UpdateNotice();

                while (!Stopped)
                {
                    int result = GetMessageW(out var message, 0, 0, 0);
                    if (result < 0) throw new Win32Exception();
                    if (result == 0) break;
                    DispatchMessageW(ref message);
                }
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
            finally
            {
                if (!Stopped) StopFromLocalDesktop();
                Volatile.Write(ref _threadId, 0);
                if (hook != 0) UnhookWindowsHookEx(hook);
                if (_window != 0) DestroyWindow(_window);
                if (_font != 0) DeleteObject(_font);
                if (atom != 0) UnregisterClassW(_windowClass, instance);
                RestoreTarget();
                _ready.TrySetResult(false);
            }
        }
    }

    private void UpdateNotice()
    {
        if (Stopped) return;

        nint monitor;
        if (_target.IsWindow)
        {
            if (!EnsureTargetTopmost()) return;
            monitor = MonitorFromWindow(_targetWindow, MONITOR_DEFAULTTONEAREST);
        }
        else
        {
            monitor = new nint(_target.MonitorId);
            if (!WindowEnumerator.IsValidMonitor(monitor))
                monitor = MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
        }

        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info)) throw new Win32Exception();
        uint dpi = GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0 ? dpiX : 96;
        if (_monitor != monitor || _dpi != dpi) CreateBannerFont(dpi);

        int width = Math.Min(Scale(360, dpi), info.Work.Right - info.Work.Left);
        int height = Scale(42, dpi);
        int left = info.Work.Left + (info.Work.Right - info.Work.Left - width) / 2;
        int top = info.Work.Top + Scale(8, dpi);
        var bounds = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };
        if (_monitor != monitor || _dpi != dpi || !_bannerBounds.Equals(bounds))
        {
            nint region = CreateRoundRectRgn(0, 0, width + 1, height + 1, height, height);
            if (region == 0) throw new Win32Exception();
            if (SetWindowRgn(_window, region, true) == 0)
            {
                DeleteObject(region);
                throw new Win32Exception();
            }
            _dpi = dpi;
            _monitor = monitor;
            _bannerBounds = bounds;
            if (!SetWindowPos(_window, Topmost, left, top, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW))
                throw new Win32Exception();
            UpdateWindow(_window);
        }
        else if (!SetWindowPos(_window, Topmost, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE))
        {
            throw new Win32Exception();
        }
        if (!Stopped) _ready.TrySetResult(true);
    }

    private bool EnsureTargetTopmost()
    {
        if (!IsSameTarget()) throw new InvalidOperationException("Shared window closed");
        bool topmost = IsTopmost(_targetWindow);
        long now = Environment.TickCount64;
        if (PendingRestorations.TryGetValue(_targetIdentity, out bool originalTopmost))
        {
            if (topmost != originalTopmost)
            {
                if (_restoreDeadline == 0) _restoreDeadline = now + 2000;
                if (now >= _restoreDeadline)
                    throw new InvalidOperationException("Previous topmost state could not be restored");
                return false;
            }
            PendingRestorations.Remove(_targetIdentity);
        }

        if (topmost)
        {
            _elevationDeadline = 0;
            return true;
        }
        if (_elevationDeadline == 0)
        {
            if (!SetWindowPos(_targetWindow, Topmost, 0, 0, 0, 0, TargetPositionFlags)) throw new Win32Exception();
            _restoreTopmost = true;
            _elevationDeadline = now + 2000;
        }
        if (now >= _elevationDeadline) throw new InvalidOperationException("Unable to keep the shared window on top");

        // Cross-thread changes are asynchronous. Confirm elevation before accepting the grant.
        return false;
    }

    private void RestoreTarget()
    {
        if (!_restoreTopmost || !IsSameTarget()) return;

        // Leave the application's previous topmost setting intact.
        if (!SetWindowPos(_targetWindow, _originalTopmost ? Topmost : NotTopmost, 0, 0, 0, 0, TargetPositionFlags))
        {
            ShareLog.Write($"Unable to restore the shared window's topmost state: {Marshal.GetLastWin32Error()}");
            return;
        }

        // Normally the target handles the queued change immediately. Bound the wait in case it hangs.
        long deadline = Environment.TickCount64 + 500;
        while (IsSameTarget() && IsTopmost(_targetWindow) != _originalTopmost && Environment.TickCount64 < deadline)
            Thread.Sleep(10);
        if (IsSameTarget() && IsTopmost(_targetWindow) != _originalTopmost)
            PendingRestorations[_targetIdentity] = _originalTopmost;
    }

    private bool IsSameTarget() => IdentifyWindow(_targetWindow) == _targetIdentity;

    private static WindowIdentity IdentifyWindow(nint window)
    {
        uint thread = GetWindowThreadProcessId(window, out uint process);
        return new WindowIdentity(window, thread, process);
    }

    private static bool IsTopmost(nint window) => (GetWindowLongW(window, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    private void CreateBannerFont(uint dpi)
    {
        nint font = CreateFontW(-Scale(16, dpi), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        if (font == 0) throw new Win32Exception();

        if (_font != 0) DeleteObject(_font);
        _font = font;
    }

    private static int Scale(int units, uint dpi) => (int)((units * dpi + 48) / 96);

    internal sealed class EscapeHold
    {
        private const int HoldMilliseconds = 1000;
        private long? _pressedAt;

        public bool HandleKey(int code, nuint message, uint key, uint flags, long now)
        {
            if (code < 0 || key != VK_ESCAPE || (flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0)
                return false;

            if (message is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                // Physical auto-repeat must not restart the hold.
                _pressedAt ??= now;
                return HasElapsed(now);
            }
            if (message is WM_KEYUP or WM_SYSKEYUP)
            {
                bool elapsed = HasElapsed(now);
                _pressedAt = null;
                return elapsed;
            }
            return false;
        }

        public bool HasElapsed(long now) =>
            _pressedAt is long pressedAt && now - pressedAt >= HoldMilliseconds;
    }

    private nint ProcessKeyboardMessage(int code, nuint message, nint data)
    {
        if (!Stopped && code >= 0 && _ready.Task.IsCompletedSuccessfully && _ready.Task.Result &&
            message is WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP)
        {
            var key = Marshal.PtrToStructure<KeyboardData>(data);
            if (_escape.HandleKey(code, message, key.VirtualKey, key.Flags, Environment.TickCount64))
                StopFromLocalDesktop();
        }
        return CallNextHookEx(0, code, message, data);
    }

    private void StopFromLocalDesktop()
    {
        if (Stopped) return;

        try
        {
            if (_ready.Task.IsCompletedSuccessfully && _ready.Task.Result) _cancel();
        }
        catch (Exception ex)
        {
            ShareLog.Write($"Unable to revoke remote control: {ex.Message}");
        }
        finally
        {
            Dispose();
        }
    }

    private void Fail(Exception ex)
    {
        ShareLog.Write($"Remote control notice: {ex.Message}");
        StopFromLocalDesktop();
    }

    private nint ProcessWindowMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        switch (message)
        {
            case WM_NCHITTEST:
                return -1; // HTTRANSPARENT
            case WM_CLOSE:
                StopFromLocalDesktop();
                return 0;
            case WM_TIMER:
                try
                {
                    if (_escape.HasElapsed(Environment.TickCount64)) StopFromLocalDesktop();
                    else UpdateNotice();
                }
                catch (Exception ex) { Fail(ex); }
                return 0;
            case WM_PAINT:
                Paint(window);
                return 0;
            default:
                return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    private void Paint(nint window)
    {
        nint dc = BeginPaint(window, out var paint);
        nint brush = CreateSolidBrush(0x00D0521D); // COLORREF for #1D52D0
        try
        {
            GetClientRect(window, out var client);
            if (brush != 0) FillRect(dc, ref client, brush);
            nint previousFont = _font == 0 ? 0 : SelectObject(dc, _font);
            SetTextColor(dc, 0x00FFFFFF);
            SetBkMode(dc, 1);
            DrawTextW(dc, _label, -1, ref client, 0x0001 | 0x0004 | 0x0020 | 0x0800);
            if (previousFont != 0) SelectObject(dc, previousFont);
        }
        finally
        {
            if (brush != 0) DeleteObject(brush);
            EndPaint(window, ref paint);
        }
    }

    private delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);
    private delegate nint KeyboardProcedure(int code, nuint message, nint data);
    private readonly record struct WindowIdentity(nint Handle, uint ThreadId, uint ProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        public uint VirtualKey, ScanCode, Flags, Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName, ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PaintData
    {
        public nint Dc;
        public int Erase;
        public Rect Rect;
        public int Restore, IncrementalUpdate;
        public fixed byte Reserved[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowLongW(nint window, int index);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WndClass windowClass);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string className, nint instance);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool UpdateWindow(nint window);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int type, KeyboardProcedure proc, nint instance, uint thread);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CallNextHookEx(nint hook, int code, nuint wParam, nint lParam);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nuint SetTimer(nint window, nuint id, uint interval, nint proc);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out Message message, nint window, uint min, uint max, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostThreadMessageW(uint thread, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetMessageW(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint BeginPaint(nint window, out PaintData paint);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EndPaint(nint window, ref PaintData paint);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int FillRect(nint dc, ref Rect rect, nint brush);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(nint dc, string text, int length, ref Rect rect, uint format);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet, uint outputPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string faceName);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int SetBkMode(nint dc, int mode);
}
