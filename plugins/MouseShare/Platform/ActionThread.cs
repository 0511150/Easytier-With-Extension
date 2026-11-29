using System.Collections.Concurrent;

namespace MouseShare.Platform;

/// <summary>
/// 串行执行投递操作的专用后台线程。尚无原生事件循环的平台实现（以及不支持的平台）用它充当 <see cref="IInputCapture"/> 的“输入线程”；
/// 有事件循环的实现（X11 事件线程、CFRunLoop 线程）应把投递并入自己的循环，保证与 sink 回调在同一线程。
/// </summary>
public sealed class ActionThread : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private int _disposed;

    public ActionThread(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    /// <summary>当前是否就在这个线程上。</summary>
    public bool IsCurrent => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

    /// <summary>投递操作；释放后静默丢弃。操作抛出的异常被吞掉，不影响后续操作。</summary>
    public void Post(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _queue.Add(action);
        }
        catch (InvalidOperationException)
        {
            // 已停止接收
        }
    }

    private void Run()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try { action(); } catch { }
        }
    }

    /// <summary>停止接收新操作，执行完已投递的操作后结束线程（最多等待 1 秒）。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.CompleteAdding();
        if (!IsCurrent) _thread.Join(TimeSpan.FromSeconds(1));
    }
}
