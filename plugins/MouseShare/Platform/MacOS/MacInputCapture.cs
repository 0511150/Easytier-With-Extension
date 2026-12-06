// =====================================================================================
// macOS 全局键鼠捕获（CGEventTap）+ 识别浮层。线程约定与协议约定见 Platform/PlatformAbstractions.cs 文件头；
// 行为与 Platform/Windows/WindowsInputCapture.cs 一致。
//
// 输入线程：Start(sink) 创建专用线程运行 CFRunLoop（返回前就绪，最多等 5 秒）。Post 把操作放入队列，
//   用自定义 CFRunLoopSource（version 0，perform 为 [UnmanagedCallersOnly] 函数指针）+ CFRunLoopSourceSignal + CFRunLoopWakeUp
//   唤醒运行循环，在该线程上执行；事件监听回调也在这个线程上，二者串行。Dispose 后 Post 静默丢弃。
//   系统框架加载失败或运行循环无法创建时，退回只执行投递操作的 ActionThread（监听总是失败，引擎照常工作）。
// StartListening：CGEventTapCreate(kCGSessionEventTap, kCGHeadInsertEventTap, kCGEventTapOptionDefault（主动式，可吞事件）,
//   MacEvents.ListenMask, 回调)，加入本线程运行循环并启用；缺少“辅助功能” / “输入监控”权限时创建失败，返回 false，
//   授权后由 InputEngine.RefreshListening 再次调用。监听期间每秒检查一次：被系统停用时重新启用，远程模式中重新启用失败
//   或“辅助功能”权限被撤销时 sink.OnCaptureLost()（否则本机光标会一直隐藏、无法移动）。
// 回调：
//   - 本插件注入的事件带 kCGEventSourceUserData = 0x4D534852（"MSHR"），原样放行、不上报；
//   - kCGEventTapDisabledByTimeout / ByUserInput：立即重新启用，失败且处于远程模式时 sink.OnCaptureLost()；
//   - 本地模式（不吞事件）：移动 / 拖动 → OnPointerMoved(位置向下取整, kCGMouseEventDeltaX/Y)；鼠标键 → OnButton；
//     键盘 → OnKey（kVK 经 KeyCodes.FromMacKeyCode 换成 Windows 虚拟键码 + Set-1 扫描码，自动重复的按下照常上报，与 Windows 一致）；
//     修饰键 flagsChanged 由 MacModifierTracker 还原为按下 / 松开；
//   - 远程模式（返回 NULL 吞掉全部键鼠事件与触控板手势）：移动 → OnRelativeMove（kCGMouseEventDeltaX/Y 小数累积，已含本机指针加速）；
//     滚轮 → OnWheel（MacScroll.ToProtocol）；鼠标键、键盘同上。引擎在回调中切换到远程模式时，触发切换的那次移动也被吞掉。
// EnterRemote：CGWarpMouseCursorPosition 到停放点，CGAssociateMouseAndMouseCursorPosition(false) 冻结光标（相对位移照常上报），
//   CGDisplayHideCursor 隐藏光标（先经 CGSSetConnectionProperty 设置 "SetsCursorInBackground"，否则后台进程无法隐藏光标；
//   做不到时光标可见但停在原处）。关联断开按文档只对前台程序生效，插件是后台进程：远程模式中每次移动都检查事件位置，
//   偏离停放点时放回（KeepParked），关联真正断开时什么也不做。
//   ExitRemote：显示光标，移到 (x, y)，恢复关联（同时取消移动光标后约 0.25 秒的本机事件抑制）。
//   进程意外退出时窗口服务器会自动恢复光标与关联。
// ShowIdentify：经 osascript 运行 JXA 脚本显示编号（MacIdentifyOverlay）。
// Dispose：在输入线程上退出远程模式、停止监听、停止运行循环并结束线程（最多等 1 秒）。
// 约束：回调必须很快返回（超时会被系统停用）；所有方法不得抛异常；非 macOS（只在单元测试中构造）不调用任何系统框架。
// =====================================================================================

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform.MacOS;

/// <summary>macOS 全局键鼠捕获（CGEventTap）与识别浮层。</summary>
public sealed unsafe class MacInputCapture : IInputCapture, IIdentifyOverlay
{
    private const int StartTimeoutSeconds = 5;
    private const int JoinTimeoutMs = 1000;
    private const int WatchdogMs = 1000;

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly object _postLock = new();
    private readonly ManualResetEventSlim _ready = new();
    private readonly MacIdentifyOverlay _identify = new();
    private readonly MacModifierTracker _modifiers = new();
    private readonly FractionAccumulator _moveX = new();
    private readonly FractionAccumulator _moveY = new();
    private readonly FractionAccumulator _wheelV = new();
    private readonly FractionAccumulator _wheelH = new();

    private IInputCaptureSink? _sink;
    private ActionThread? _fallback;
    private Thread? _thread;
    private GCHandle _self;
    private int _started;
    private volatile bool _disposed;
    private volatile bool _stopping;
    private volatile bool _loopInitFailed;
    private volatile bool _listenFailed;

    // 运行循环与投递源：由输入线程创建与释放，其他线程只在 _postLock 内用来唤醒
    private IntPtr _runLoop;
    private IntPtr _postSource;

    // 仅输入线程访问
    private IntPtr _tap;
    private IntPtr _tapSource;
    private Timer? _watchdog;
    private bool _remote;
    private int _parkX, _parkY;
    private bool _cursorHidden;
    private bool _associationOff;

    public bool IsListening => _tap != IntPtr.Zero;

    /// <summary>最近一次 <see cref="StartListening"/> 是否失败（权限检测显示已授权但仍失败时，界面提示停用再启用插件）。</summary>
    internal bool ListenFailed => _listenFailed;

    public void Start(IInputCaptureSink sink)
    {
        if (sink is null || Interlocked.Exchange(ref _started, 1) != 0) return;
        _sink = sink;
        if (OperatingSystem.IsMacOS() && MacNative.IsAvailable && TryStartLoopThread()) return;

        // 退回只执行投递操作的线程：引擎照常工作，监听总是失败
        lock (_postLock)
        {
            var fallback = new ActionThread("MouseShare.Input");
            _fallback = fallback;
            while (_queue.TryDequeue(out var action)) fallback.Post(action);
        }
    }

    public void Post(Action action)
    {
        if (action is null || _disposed) return;
        lock (_postLock)
        {
            if (_disposed) return;
            if (_fallback is { } fallback)
            {
                fallback.Post(action);
                return;
            }
            _queue.Enqueue(action);
            if (OperatingSystem.IsMacOS()) WakeLocked();
        }
    }

    public bool StartListening()
    {
        if (!OperatingSystem.IsMacOS() || _thread is null || _disposed) return false;
        bool ok;
        try
        {
            ok = StartListeningCore();
        }
        catch
        {
            ok = false;
        }
        _listenFailed = !ok;
        return ok;
    }

    public void StopListening()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            StopListeningCore();
        }
        catch
        {
        }
        _listenFailed = false;
    }

    public void EnterRemote(int parkX, int parkY)
    {
        if (!OperatingSystem.IsMacOS() || _thread is null) return;
        try
        {
            EnterRemoteCore(parkX, parkY);
        }
        catch
        {
        }
    }

    public void ExitRemote(int x, int y)
    {
        if (!OperatingSystem.IsMacOS() || _thread is null) return;
        try
        {
            ExitRemoteCore(x, y);
        }
        catch
        {
        }
    }

    /// <summary>在本机各显示器中央短暂显示编号。</summary>
    public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels)
    {
        if (labels is null || _disposed || !OperatingSystem.IsMacOS() || !MacNative.IsAvailable) return;
        try
        {
            _identify.Show(labels);
        }
        catch
        {
        }
    }

    /// <summary>在输入线程上退出远程模式、停止监听，停止运行循环并结束线程（最多等待 1 秒）。</summary>
    public void Dispose()
    {
        ActionThread? fallback;
        Thread? thread;
        lock (_postLock)
        {
            if (_disposed) return;
            _disposed = true;
            fallback = _fallback;
            thread = _thread;
            if (fallback is null && thread is not null && OperatingSystem.IsMacOS())
            {
                _queue.Enqueue(StopLoop);
                WakeLocked();
            }
        }
        _identify.Dispose();
        if (fallback is not null)
        {
            fallback.Dispose();
            return;
        }
        if (thread is null || thread == Thread.CurrentThread) return;
        // 线程结束后才释放句柄（回调里还会用到它）
        if (thread.Join(JoinTimeoutMs) && _self.IsAllocated) _self.Free();
    }

    // ---------------- 输入线程（CFRunLoop） ----------------

    [SupportedOSPlatform("macos")]
    private bool TryStartLoopThread()
    {
        try
        {
            _self = GCHandle.Alloc(this);
            var thread = new Thread(LoopMain) { IsBackground = true, Name = "MouseShare.Input", Priority = ThreadPriority.Highest };
            _thread = thread;
            thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(StartTimeoutSeconds));
            if (!_loopInitFailed) return true;
            thread.Join(JoinTimeoutMs);
        }
        catch
        {
        }
        _thread = null;
        if (_self.IsAllocated) _self.Free();
        return false;
    }

    [SupportedOSPlatform("macos")]
    private void LoopMain()
    {
        IntPtr source = IntPtr.Zero;
        try
        {
            var runLoop = MacNative.CFRunLoopGetCurrent();
            var context = new CFRunLoopSourceContext
            {
                Info = GCHandle.ToIntPtr(_self),
                Perform = (IntPtr)(delegate* unmanaged<IntPtr, void>)&PerformCallback
            };
            source = MacNative.CFRunLoopSourceCreate(IntPtr.Zero, 0, &context);
            if (runLoop == IntPtr.Zero || source == IntPtr.Zero) throw new InvalidOperationException(Tr("无法创建运行循环源", "Can't create the run loop source"));
            MacNative.CFRetain(runLoop);
            MacNative.CFRunLoopAddSource(runLoop, source, MacNative.RunLoopCommonModes);
            lock (_postLock)
            {
                _runLoop = runLoop;
                _postSource = source;
            }
        }
        catch
        {
            if (source != IntPtr.Zero) MacNative.CFRelease(source);
            _loopInitFailed = true;
            _ready.Set();
            return;
        }
        _ready.Set();

        try
        {
            Drain(); // 就绪之前投递的操作
            while (!_stopping)
            {
                MacNative.CFRunLoopRun();
                if (!_stopping) Thread.Sleep(10); // 不应发生（投递源一直在），防止空转
            }
        }
        catch
        {
        }
        finally
        {
            Shutdown();
        }
    }

    [UnmanagedCallersOnly]
    private static void PerformCallback(IntPtr info)
    {
        try
        {
            if (GCHandle.FromIntPtr(info).Target is MacInputCapture self) self.Drain();
        }
        catch
        {
            // 回调里绝不能抛出异常
        }
    }

    private void Drain()
    {
        while (_queue.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch
            {
            }
        }
    }

    [SupportedOSPlatform("macos")]
    private void WakeLocked()
    {
        if (_postSource == IntPtr.Zero || _runLoop == IntPtr.Zero) return;
        MacNative.CFRunLoopSourceSignal(_postSource);
        MacNative.CFRunLoopWakeUp(_runLoop);
    }

    [SupportedOSPlatform("macos")]
    private void StopLoop()
    {
        _stopping = true;
        MacNative.CFRunLoopStop(MacNative.CFRunLoopGetCurrent());
    }

    /// <summary>运行循环结束后（输入线程）：恢复光标、停止监听、释放投递源。</summary>
    [SupportedOSPlatform("macos")]
    private void Shutdown()
    {
        try
        {
            StopListeningCore();
        }
        catch
        {
        }
        try
        {
            if (_cursorHidden) ShowCursor();
            if (_associationOff) MacNative.CGAssociateMouseAndMouseCursorPosition(1);
            _associationOff = false;
        }
        catch
        {
        }
        lock (_postLock)
        {
            try
            {
                if (_postSource != IntPtr.Zero)
                {
                    if (_runLoop != IntPtr.Zero) MacNative.CFRunLoopRemoveSource(_runLoop, _postSource, MacNative.RunLoopCommonModes);
                    MacNative.CFRunLoopSourceInvalidate(_postSource);
                    MacNative.CFRelease(_postSource);
                }
                if (_runLoop != IntPtr.Zero) MacNative.CFRelease(_runLoop);
            }
            catch
            {
            }
            _postSource = IntPtr.Zero;
            _runLoop = IntPtr.Zero;
        }
        _queue.Clear();
    }

    // ---------------- 事件监听 ----------------

    [SupportedOSPlatform("macos")]
    private bool StartListeningCore()
    {
        if (_tap != IntPtr.Zero) return true;
        var runLoop = _runLoop;
        if (runLoop == IntPtr.Zero || !_self.IsAllocated) return false;

        var tap = MacNative.CGEventTapCreate(MacNative.SessionEventTap, MacNative.HeadInsertEventTap, MacNative.TapOptionDefault,
            MacEvents.ListenMask, (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&TapCallback, GCHandle.ToIntPtr(_self));
        if (tap == IntPtr.Zero) return false; // 缺少权限
        var source = MacNative.CFMachPortCreateRunLoopSource(IntPtr.Zero, tap, 0);
        if (source == IntPtr.Zero)
        {
            MacNative.CFMachPortInvalidate(tap);
            MacNative.CFRelease(tap);
            return false;
        }

        _tap = tap;
        _tapSource = source;
        _modifiers.Reset();
        MacNative.CFRunLoopAddSource(runLoop, source, MacNative.RunLoopCommonModes);
        MacNative.CGEventTapEnable(tap, 1);
        _watchdog = new Timer(_ => Post(Watchdog), null, WatchdogMs, WatchdogMs);
        return true;
    }

    [SupportedOSPlatform("macos")]
    private void StopListeningCore()
    {
        _watchdog?.Dispose();
        _watchdog = null;
        // 停止监听后无法再抑制本机输入：仍处于远程模式时先恢复光标
        if (_remote) ExitRemoteCore(_parkX, _parkY);
        if (_tapSource != IntPtr.Zero)
        {
            if (_runLoop != IntPtr.Zero) MacNative.CFRunLoopRemoveSource(_runLoop, _tapSource, MacNative.RunLoopCommonModes);
            MacNative.CFRelease(_tapSource);
            _tapSource = IntPtr.Zero;
        }
        if (_tap != IntPtr.Zero)
        {
            MacNative.CGEventTapEnable(_tap, 0);
            MacNative.CFMachPortInvalidate(_tap);
            MacNative.CFRelease(_tap);
            _tap = IntPtr.Zero;
        }
        _modifiers.Reset();
    }

    /// <summary>每秒一次（输入线程）：监听被停用时重新启用；远程模式中无法继续抑制本机输入时回到本机。</summary>
    [SupportedOSPlatform("macos")]
    private void Watchdog()
    {
        var tap = _tap;
        if (tap == IntPtr.Zero) return;
        if (MacNative.CGEventTapIsEnabled(tap) == 0)
        {
            MacNative.CGEventTapEnable(tap, 1);
            if (MacNative.CGEventTapIsEnabled(tap) == 0)
            {
                if (_remote) _sink?.OnCaptureLost();
                return;
            }
        }
        // “辅助功能”权限在远程模式中被撤销：事件监听不再生效，本机光标会一直隐藏、无法移动
        if (_remote && MacPermissions.QueryAccessibility() == false) _sink?.OnCaptureLost();
    }

    [SupportedOSPlatform("macos")]
    private void ReenableTap()
    {
        var tap = _tap;
        if (tap == IntPtr.Zero) return;
        MacNative.CGEventTapEnable(tap, 1);
        if (MacNative.CGEventTapIsEnabled(tap) == 0 && _remote) _sink?.OnCaptureLost();
    }

    [UnmanagedCallersOnly]
    [SupportedOSPlatform("macos")]
    private static IntPtr TapCallback(IntPtr proxy, uint type, IntPtr ev, IntPtr info)
    {
        try
        {
            if (GCHandle.FromIntPtr(info).Target is MacInputCapture self) return self.OnTapEvent(type, ev);
        }
        catch
        {
            // 回调里绝不能抛出异常
        }
        return ev;
    }

    [SupportedOSPlatform("macos")]
    private IntPtr OnTapEvent(uint type, IntPtr ev)
    {
        if (type is MacEvents.TapDisabledByTimeout or MacEvents.TapDisabledByUserInput)
        {
            ReenableTap();
            return ev;
        }
        var sink = _sink;
        if (sink is null || ev == IntPtr.Zero || _tap == IntPtr.Zero) return ev;
        // 本插件注入的事件原样放行（被控时不能把注入的移动当成本机用户在动鼠标）
        if (MacNative.CGEventGetIntegerValueField(ev, MacEvents.FieldSourceUserData) == MacEvents.InjectedSignature) return ev;

        bool wasRemote = _remote;
        try
        {
            if (wasRemote) OnRemoteEvent(sink, type, ev);
            else OnLocalEvent(sink, type, ev);
        }
        catch
        {
        }
        // 远程模式吞掉全部键鼠事件；本地模式只吞掉触发切换的那次移动
        return wasRemote || _remote ? IntPtr.Zero : ev;
    }

    [SupportedOSPlatform("macos")]
    private void OnLocalEvent(IInputCaptureSink sink, uint type, IntPtr ev)
    {
        if (MacEvents.IsPointerMove(type))
        {
            var p = MacNative.CGEventGetLocation(ev);
            sink.OnPointerMoved(MacMouse.ToInputCoordinate(p.X), MacMouse.ToInputCoordinate(p.Y),
                GetInt32(ev, MacEvents.FieldDeltaX), GetInt32(ev, MacEvents.FieldDeltaY));
            return;
        }
        if (MacEvents.IsKeyboard(type))
        {
            OnKeyboard(sink, type, ev);
            return;
        }
        int button = MacMouse.ButtonFromEvent(type, MacNative.CGEventGetIntegerValueField(ev, MacEvents.FieldButtonNumber), out bool down);
        if (button > 0) sink.OnButton(button, down);
    }

    [SupportedOSPlatform("macos")]
    private void OnRemoteEvent(IInputCaptureSink sink, uint type, IntPtr ev)
    {
        if (MacEvents.IsPointerMove(type))
        {
            int dx = _moveX.Add(MacNative.CGEventGetDoubleValueField(ev, MacEvents.FieldDeltaX));
            int dy = _moveY.Add(MacNative.CGEventGetDoubleValueField(ev, MacEvents.FieldDeltaY));
            // 不论关联是否“断开成功”都检查：关联真正断开时位置恒为停放点，不会移动光标
            KeepParked(ev);
            if (dx != 0 || dy != 0) sink.OnRelativeMove(dx, dy);
            return;
        }
        if (type == MacEvents.ScrollWheel)
        {
            bool continuous = MacNative.CGEventGetIntegerValueField(ev, MacEvents.FieldScrollIsContinuous) != 0;
            int v = _wheelV.Add(MacScroll.ToProtocol(continuous, MacNative.CGEventGetIntegerValueField(ev, MacEvents.FieldScrollDeltaAxis1),
                MacNative.CGEventGetDoubleValueField(ev, MacEvents.FieldScrollPointDeltaAxis1), horizontal: false));
            int h = _wheelH.Add(MacScroll.ToProtocol(continuous, MacNative.CGEventGetIntegerValueField(ev, MacEvents.FieldScrollDeltaAxis2),
                MacNative.CGEventGetDoubleValueField(ev, MacEvents.FieldScrollPointDeltaAxis2), horizontal: true));
            if (v != 0) sink.OnWheel(v, false);
            if (h != 0) sink.OnWheel(h, true);
            return;
        }
        if (MacEvents.IsKeyboard(type))
        {
            OnKeyboard(sink, type, ev);
            return;
        }
        int button = MacMouse.ButtonFromEvent(type, MacNative.CGEventGetIntegerValueField(ev, MacEvents.FieldButtonNumber), out bool down);
        if (button > 0) sink.OnButton(button, down);
        // 其余（触控板手势）只吞掉，不上报
    }

    [SupportedOSPlatform("macos")]
    private void OnKeyboard(IInputCaptureSink sink, uint type, IntPtr ev)
    {
        int code = GetInt32(ev, MacEvents.FieldKeycode);
        ulong flags = MacNative.CGEventGetFlags(ev);
        var changes = type == MacEvents.FlagsChanged ? _modifiers.OnFlagsChanged(code, flags) : _modifiers.Reconcile(flags);
        foreach (var (key, down) in changes) sink.OnKey(key, down);
        if (type != MacEvents.FlagsChanged && KeyCodes.FromMacKeyCode(code) is { } stroke) sink.OnKey(stroke, type == MacEvents.KeyDown);
    }

    /// <summary>
    /// 远程模式中每次移动后确认光标仍在停放点，偏离时放回。CGAssociateMouseAndMouseCursorPosition 按文档只在程序处于前台时生效，
    /// 插件是没有 NSApplication 的后台进程，调用返回成功也不一定真的冻结了光标；不放回的话被隐藏的本机光标会随鼠标移动，
    /// 碰到屏幕角 / 边时触发“触发角”、弹出自动隐藏的 Dock 等。关联真正断开时事件位置恒为停放点，这里什么也不做。
    /// 放回后先恢复关联（取消移动光标后约 0.25 秒的本机事件抑制，否则远程移动会一顿一顿），再重新尝试断开。
    /// </summary>
    [SupportedOSPlatform("macos")]
    private void KeepParked(IntPtr ev)
    {
        var p = MacNative.CGEventGetLocation(ev);
        if (!MacMouse.IsAwayFromPark(p.X, p.Y, _parkX, _parkY)) return;
        MacNative.CGWarpMouseCursorPosition(new CGPoint(_parkX, _parkY));
        MacNative.CGAssociateMouseAndMouseCursorPosition(1);
        _associationOff = MacNative.CGAssociateMouseAndMouseCursorPosition(0) == 0;
    }

    [SupportedOSPlatform("macos")]
    private static int GetInt32(IntPtr ev, uint field) =>
        (int)Math.Clamp(MacNative.CGEventGetIntegerValueField(ev, field), int.MinValue, int.MaxValue);

    // ---------------- 远程模式：光标 ----------------

    [SupportedOSPlatform("macos")]
    private void EnterRemoteCore(int parkX, int parkY)
    {
        _remote = true;
        _parkX = parkX;
        _parkY = parkY;
        _moveX.Reset();
        _moveY.Reset();
        _wheelV.Reset();
        _wheelH.Reset();
        MacNative.CGWarpMouseCursorPosition(new CGPoint(parkX, parkY));
        // 冻结光标：鼠标移动仍产生带相对位移的事件，但光标不动
        _associationOff = MacNative.CGAssociateMouseAndMouseCursorPosition(0) == 0;
        HideCursor();
    }

    [SupportedOSPlatform("macos")]
    private void ExitRemoteCore(int x, int y)
    {
        _remote = false;
        ShowCursor();
        MacNative.CGWarpMouseCursorPosition(new CGPoint(x, y));
        // 先移动再恢复关联：同时取消移动光标后约 0.25 秒的本机事件抑制
        MacNative.CGAssociateMouseAndMouseCursorPosition(1);
        _associationOff = false;
    }

    [SupportedOSPlatform("macos")]
    private void HideCursor()
    {
        if (_cursorHidden) return;
        MacNative.EnableBackgroundCursor();
        if (MacNative.CGDisplayHideCursor(MacNative.CGMainDisplayID()) == 0) _cursorHidden = true;
    }

    [SupportedOSPlatform("macos")]
    private void ShowCursor()
    {
        if (!_cursorHidden) return;
        _cursorHidden = false;
        MacNative.CGDisplayShowCursor(MacNative.CGMainDisplayID());
    }
}
