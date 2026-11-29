using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;

namespace ScreenShare.Platform.Linux;

/// <summary>一个 X 服务器连接（只在所属 <see cref="X11Worker"/> 的线程上使用）：根窗口、屏幕号、扩展支持与 Atom 缓存。</summary>
[SupportedOSPlatform("linux")]
internal sealed class X11Connection : IDisposable
{
    private readonly Dictionary<string, nuint> _atoms = new(StringComparer.Ordinal);
    private readonly Dictionary<nuint, string> _atomNames = [];
    private bool? _hasXFixesCursorImage;
    private bool _disposed;

    private X11Connection(IntPtr display)
    {
        Display = display;
        Root = X11Native.DefaultRootWindow(display);
        Screen = X11Native.DefaultScreen(display);
        if (X11Native.QueryRandr(display, out int major, out int minor))
        {
            HasRandr = major > 1 || minor >= 2;
            HasRandrMonitors = HasRandr && (major > 1 || minor >= 5) && X11Native.HasRandrMonitorsApi;
        }
        HasXTest = X11Native.QueryXTest(display);
    }

    public IntPtr Display { get; }

    public nuint Root { get; }

    public int Screen { get; }

    /// <summary>服务器支持 RandR 1.2+（按输出 / CRTC 枚举显示器）。</summary>
    public bool HasRandr { get; }

    /// <summary>服务器支持 RandR 1.5（XRRGetMonitors）。</summary>
    public bool HasRandrMonitors { get; }

    /// <summary>服务器启用了 XTEST 扩展且 libXtst 可用（可以模拟键鼠）。</summary>
    public bool HasXTest { get; }

    /// <summary>
    /// 服务器启用了 XFIXES 扩展（版本 ≥ 1，可以 XFixesGetCursorImage）且 libXfixes 可用。首次使用时查询并缓存（只在工作线程上调用）。
    /// </summary>
    public bool HasXFixesCursorImage => _hasXFixesCursorImage ??= XFixesNative.QueryCursorImageSupport(Display);

    public bool IsBroken => X11Native.IsBroken(Display);

    /// <summary>按 DISPLAY 环境变量连接；失败返回 null。</summary>
    public static X11Connection? Open()
    {
        var display = X11Native.OpenDisplay();
        if (display == IntPtr.Zero) return null;
        try
        {
            return new X11Connection(display);
        }
        catch
        {
            X11Native.CloseDisplay(display);
            return null;
        }
    }

    /// <summary>取 Atom（不存在时创建），按名称缓存。</summary>
    public nuint Atom(string name)
    {
        if (_atoms.TryGetValue(name, out var atom)) return atom;
        atom = X11Native.InternAtom(Display, name, onlyIfExists: false);
        if (atom != 0) _atoms[name] = atom;
        return atom;
    }

    /// <summary>Atom 的名称（如 “_NET_WM_STATE_HIDDEN”），按值缓存；无效 Atom 返回 null。</summary>
    public string? AtomName(nuint atom)
    {
        if (atom == 0) return null;
        if (_atomNames.TryGetValue(atom, out var cached)) return cached;
        var name = X11Native.GetAtomName(Display, atom);
        if (name is null) return null;
        if (_atomNames.Count > 4096) _atomNames.Clear();
        _atomNames[atom] = name;
        return name;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            X11Native.CloseDisplay(Display);
        }
        catch
        {
        }
    }
}

/// <summary>
/// 专用线程 + 专用 X 连接：所有 Xlib 调用都在这条线程上执行（连接从不跨线程共用）。
/// 首次使用时加载 libX11（调用 XInitThreads）、启动线程并按 DISPLAY 连接；连接断开后自动重连（失败时至少间隔 2 秒再试）。
/// 选源、采集、远控各用一个实例，互不阻塞（如截取大屏缩略图时不会拖慢远控注入）。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class X11Worker
{
    private const int QueueCapacity = 1024;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);

    private static readonly Lazy<X11Worker> LazySources = new(() => new X11Worker("X11 选源"));
    private static readonly Lazy<X11Worker> LazyCapture = new(() => new X11Worker("X11 采集"));
    private static readonly Lazy<X11Worker> LazyInput = new(() => new X11Worker("X11 远控"));

    private readonly string _name;
    private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>(), QueueCapacity);
    private readonly object _startLock = new();
    private Thread? _thread;
    private X11Connection? _connection;
    private long _nextOpenTicks;

    private X11Worker(string name)
    {
        _name = name;
    }

    /// <summary>窗口 / 显示器枚举与缩略图。</summary>
    public static X11Worker Sources => LazySources.Value;

    /// <summary>采集参数与目标几何（FfmpegVideoStreamer 的采集循环里调用），以及共享时的光标采样（LinuxCursorSource，XFixesGetCursorImage）。</summary>
    public static X11Worker Capture => LazyCapture.Value;

    /// <summary>远控键鼠注入（XTest）。</summary>
    public static X11Worker Input => LazyInput.Value;

    /// <summary>
    /// 在工作线程上执行 <paramref name="func"/> 并等待结果。libX11 不可用、连不上 X 服务器、队列已满、超时或 <paramref name="func"/> 抛异常时返回 false。
    /// </summary>
    public bool TryInvoke<T>(Func<X11Connection, T> func, TimeSpan timeout, [MaybeNullWhen(false)] out T result)
    {
        result = default;
        var task = InvokeAsync(func);
        try
        {
            if (!task.Wait(timeout)) return false;
        }
        catch
        {
            return false;
        }
        var (ok, value) = task.Result;
        if (!ok) return false;
        result = value!;
        return true;
    }

    /// <summary>异步版本：任务结果为（是否成功，值）；不会以异常结束。</summary>
    public Task<(bool Ok, T? Value)> InvokeAsync<T>(Func<X11Connection, T> func)
    {
        var tcs = new TaskCompletionSource<(bool, T?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!EnsureStarted())
        {
            tcs.TrySetResult((false, default));
            return tcs.Task;
        }

        void Run()
        {
            try
            {
                var connection = GetConnection();
                tcs.TrySetResult(connection is null ? (false, default) : (true, func(connection)));
            }
            catch
            {
                tcs.TrySetResult((false, default));
            }
        }

        if (Thread.CurrentThread == _thread)
        {
            Run();
        }
        else if (!TryEnqueue(Run))
        {
            tcs.TrySetResult((false, default));
        }
        return tcs.Task;
    }

    /// <summary>排队执行（不等待，保持先后顺序）。队列已满或 X11 不可用时丢弃并返回 false。</summary>
    public bool Post(Action<X11Connection> action)
    {
        if (!EnsureStarted()) return false;
        return TryEnqueue(() =>
        {
            var connection = GetConnection();
            if (connection is not null) action(connection);
        });
    }

    private bool TryEnqueue(Action item)
    {
        try
        {
            return _queue.TryAdd(item);
        }
        catch
        {
            return false;
        }
    }

    private bool EnsureStarted()
    {
        if (_thread is not null) return true;
        if (!X11Native.EnsureLoaded()) return false;
        lock (_startLock)
        {
            if (_thread is null)
            {
                var thread = new Thread(Loop) { IsBackground = true, Name = _name };
                thread.Start();
                _thread = thread;
            }
        }
        return true;
    }

    private void Loop()
    {
        foreach (var item in _queue.GetConsumingEnumerable())
        {
            try
            {
                item();
            }
            catch
            {
            }

            // 队列空闲时把缓冲的请求（如 XTest 注入）送出
            if (_queue.Count == 0 && _connection is { IsBroken: false } connection)
            {
                try
                {
                    X11Native.Flush(connection.Display);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>当前连接（只在工作线程上调用）；断开时关闭并按间隔重连。</summary>
    private X11Connection? GetConnection()
    {
        if (_connection is { } existing)
        {
            if (!existing.IsBroken) return existing;
            existing.Dispose();
            _connection = null;
        }

        long now = Environment.TickCount64;
        if (now < _nextOpenTicks) return null;
        _connection = X11Connection.Open();
        if (_connection is null)
        {
            _nextOpenTicks = now + (long)ReconnectDelay.TotalMilliseconds;
        }
        return _connection;
    }
}
