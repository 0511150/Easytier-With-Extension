using EasyTierExt.Contracts.Ipc;

namespace EasyTierExt.App.Native;

/// <summary>
/// viewport 输入通知的单消费者发送队列：按产生顺序逐条发送（上一条发送完成后才发下一条），发送失败静默丢弃。
/// 积压时相邻的 mouse_move 只保留最新一条，避免插件处理不过来时延迟越积越多。
/// </summary>
internal sealed class ViewportInputQueue : IDisposable
{
    /// <summary>积压上限：超过后丢弃新的移动 / 滚轮事件（按键与按钮事件仍保留，避免远端按键卡住）。</summary>
    internal const int MaxPending = 1024;

    private readonly Func<string, EventViewportInputParams, Task> _send;
    private readonly object _lock = new();
    private readonly LinkedList<(string PluginId, EventViewportInputParams Input)> _pending = new();
    private bool _pumping;
    private bool _disposed;

    public ViewportInputQueue(Func<string, EventViewportInputParams, Task> send)
    {
        _send = send;
    }

    /// <summary>当前积压条数（测试用）。</summary>
    internal int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }

    public void Enqueue(string pluginId, EventViewportInputParams input)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (input.Kind == ViewportInputKinds.MouseMove && _pending.Last is { } last &&
                last.Value.Input.Kind == ViewportInputKinds.MouseMove &&
                last.Value.PluginId == pluginId &&
                last.Value.Input.MenuId == input.MenuId)
            {
                last.Value = (pluginId, input);
                return;
            }

            if (_pending.Count >= MaxPending &&
                input.Kind is ViewportInputKinds.MouseMove or ViewportInputKinds.Wheel)
            {
                return;
            }

            _pending.AddLast((pluginId, input));
            if (_pumping)
            {
                return;
            }
            _pumping = true;
        }

        _ = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            (string PluginId, EventViewportInputParams Input) item;
            lock (_lock)
            {
                if (_disposed || _pending.First is not { } first)
                {
                    _pending.Clear();
                    _pumping = false;
                    return;
                }
                item = first.Value;
                _pending.RemoveFirst();
            }

            try
            {
                await _send(item.PluginId, item.Input).ConfigureAwait(false);
            }
            catch
            {
                // 插件未运行或管道已断开：输入通知丢弃即可
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _pending.Clear();
        }
    }
}
