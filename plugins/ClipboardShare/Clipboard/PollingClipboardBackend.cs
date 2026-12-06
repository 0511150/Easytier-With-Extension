using System.Collections.Concurrent;

using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Clipboard;

/// <summary>
/// 在独立工作线程上访问剪贴板的实现基类（Linux 命令行、macOS NSPasteboard）：
/// 初始化、定时轮询、外部请求的检查以及读写都串行在同一线程上执行，互不重叠；事件在线程池上触发。
/// </summary>
public abstract class PollingClipboardBackend : IClipboardBackend
{
    /// <summary>收到变化通知后稍等再读，部分程序会分多次写入不同格式（与 Windows 版一致）。</summary>
    public const int NotifyReadDelayMs = 60;

    private readonly ConcurrentQueue<WorkItem> _work = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _ready = new();
    private Thread? _thread;
    private long _requestedPollAt = long.MaxValue;
    private long _nextPeriodicPollAt = long.MaxValue;
    private int _pollIntervalMs;
    private int _disposed;
    private volatile bool _threadAlive;
    private volatile bool _stopping;
    private volatile ClipboardCapabilities _capabilities;

    protected PollingClipboardBackend(ClipboardCapabilities initialCapabilities, int pollIntervalMs)
    {
        _capabilities = initialCapabilities;
        _pollIntervalMs = Math.Max(0, pollIntervalMs);
    }

    public event Action<ClipboardContent>? Copied;

    public event Action<string>? Skipped;

    public ClipboardCapabilities Capabilities
    {
        get => _capabilities;
        protected set => _capabilities = value;
    }

    /// <summary>工作线程在运行且能监听本机复制。</summary>
    public bool IsRunning => _threadAlive && !_stopping && Monitoring;

    /// <summary>是否在监听本机复制（初始化成功后由子类设置）。</summary>
    protected bool Monitoring { get; set; }

    /// <summary>线程名，便于诊断。</summary>
    protected virtual string ThreadName => "ClipboardBackend";

    /// <summary>定时轮询间隔（毫秒）；0 表示只在 <see cref="RequestPoll"/> 时检查。可在工作线程上随时调整。</summary>
    protected int PollIntervalMs
    {
        get => Volatile.Read(ref _pollIntervalMs);
        set
        {
            int interval = Math.Max(0, value);
            Volatile.Write(ref _pollIntervalMs, interval);
            Volatile.Write(ref _nextPeriodicPollAt, interval > 0 ? Environment.TickCount64 + interval : long.MaxValue);
            _wake.Set();
        }
    }

    /// <summary>正在停止（Dispose 之后）。</summary>
    protected bool IsStopping => _stopping;

    public void Start()
    {
        if (_thread is not null || Volatile.Read(ref _disposed) != 0) return;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = ThreadName };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public Task<ClipboardContent?> ReadAsync() => RunOnThreadAsync(ReadCurrent);

    public Task WriteTextAsync(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return RunOnThreadAsync(() =>
        {
            WriteTextCore(text);
            return true;
        });
    }

    public Task WriteImageAsync(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        return RunOnThreadAsync(() =>
        {
            WriteImageCore(png);
            return true;
        });
    }

    // ---------------- 子类实现（都在工作线程上调用） ----------------

    /// <summary>
    /// 初始化并记下当前内容作为基准（启动前已在剪贴板中的内容不算新的复制），成功时设置 <see cref="Monitoring"/>。
    /// 抛出异常表示无法使用（能力描述改为 <see cref="OnInitializeFailed"/> 的结果）。
    /// </summary>
    protected abstract void Initialize();

    /// <summary>检查剪贴板是否变化；发现新复制时调用 <see cref="RaiseCopied"/> 或 <see cref="RaiseSkipped"/>。</summary>
    protected abstract void Poll();

    /// <summary>读取当前内容（含本插件写入的内容）。</summary>
    protected abstract ClipboardContent? ReadCurrent();

    protected abstract void WriteTextCore(string text);

    protected abstract void WriteImageCore(byte[] png);

    /// <summary>工作线程退出前释放资源。</summary>
    protected virtual void Cleanup()
    {
    }

    /// <summary>初始化失败时的能力描述。</summary>
    protected virtual ClipboardCapabilities OnInitializeFailed(Exception ex) => Capabilities with
    {
        CanMonitor = false,
        CanWrite = false,
        Problem = Tr($"无法访问系统剪贴板：{ex.Message}", $"Can't access the system clipboard: {ex.Message}")
    };

    // ---------------- 供子类使用 ----------------

    /// <summary>请求在 <paramref name="delayMs"/> 毫秒后检查一次（多次请求合并）。可在任意线程调用。</summary>
    protected void RequestPoll(int delayMs = NotifyReadDelayMs)
    {
        long due = Environment.TickCount64 + Math.Max(0, delayMs);
        long current = Volatile.Read(ref _requestedPollAt);
        while (due < current)
        {
            long seen = Interlocked.CompareExchange(ref _requestedPollAt, due, current);
            if (seen == current) break;
            current = seen;
        }
        _wake.Set();
    }

    /// <summary>取消尚未执行的检查请求（例如初始化读取基准之后）。</summary>
    protected void ClearPollRequest() => Interlocked.Exchange(ref _requestedPollAt, long.MaxValue);

    /// <summary>把操作排到工作线程执行（停止后丢弃）。可在任意线程调用。</summary>
    protected void Post(Action action)
    {
        if (_stopping) return;
        _work.Enqueue(new WorkItem(action, null));
        _wake.Set();
    }

    protected void RaiseCopied(ClipboardContent content)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (Volatile.Read(ref _disposed) == 0) Copied?.Invoke(content);
        });
    }

    protected void RaiseSkipped(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (Volatile.Read(ref _disposed) == 0) Skipped?.Invoke(reason);
        });
    }

    // ---------------- 工作线程 ----------------

    private Task<T> RunOnThreadAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_threadAlive || _stopping)
        {
            tcs.SetException(new InvalidOperationException(Capabilities.Problem ?? ClipboardMessages.NotRunning));
            return tcs.Task;
        }
        _work.Enqueue(new WorkItem(
            () =>
            {
                try
                {
                    tcs.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            },
            ex => tcs.TrySetException(ex)));
        _wake.Set();
        // 工作线程恰好在入队后退出：不让调用方一直等待
        if (!_threadAlive) tcs.TrySetException(new InvalidOperationException(ClipboardMessages.NotRunning));
        return tcs.Task;
    }

    private void ThreadMain()
    {
        _threadAlive = true;
        try
        {
            try
            {
                Initialize();
            }
            catch (Exception ex)
            {
                Monitoring = false;
                Capabilities = OnInitializeFailed(ex);
            }
            finally
            {
                _ready.Set();
            }

            int initialInterval = PollIntervalMs;
            if (initialInterval > 0) Volatile.Write(ref _nextPeriodicPollAt, Environment.TickCount64 + initialInterval);
            while (!_stopping)
            {
                if (_work.IsEmpty)
                {
                    long now = Environment.TickCount64;
                    long due = Math.Min(Volatile.Read(ref _nextPeriodicPollAt), Volatile.Read(ref _requestedPollAt));
                    int waitMs = due == long.MaxValue ? Timeout.Infinite : (int)Math.Clamp(due - now, 0, int.MaxValue);
                    if (waitMs != 0) _wake.WaitOne(waitMs);
                }

                while (!_stopping && _work.TryDequeue(out var item)) item.Run();
                if (_stopping) break;

                long t = Environment.TickCount64;
                bool requested = Volatile.Read(ref _requestedPollAt) <= t;
                bool periodic = Volatile.Read(ref _nextPeriodicPollAt) <= t;
                if (!requested && !periodic) continue;

                Interlocked.Exchange(ref _requestedPollAt, long.MaxValue);
                int interval = PollIntervalMs;
                Volatile.Write(ref _nextPeriodicPollAt, interval > 0 ? t + interval : long.MaxValue);
                if (!Monitoring) continue;
                try
                {
                    Poll();
                }
                catch
                {
                    // 单次检查失败（工具被卸载、剪贴板所有者无响应等）不影响下一次
                }
            }
        }
        finally
        {
            _threadAlive = false;
            var stopped = new InvalidOperationException(ClipboardMessages.NotRunning);
            while (_work.TryDequeue(out var item)) item.Fail?.Invoke(stopped);
            try { Cleanup(); } catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping = true;
        _wake.Set();
        if (_thread is { } t && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(1));
        GC.SuppressFinalize(this);
    }

    private sealed record WorkItem(Action Run, Action<Exception>? Fail);
}
