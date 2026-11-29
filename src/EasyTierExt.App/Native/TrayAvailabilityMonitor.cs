namespace EasyTierExt.App.Native;

/// <summary>
/// 托盘可用性的缓存与后台重新检测（Linux：托盘宿主可能在运行中出现或消失）。
/// 检测（查询会话 D-Bus，可能阻塞数秒）在线程池上执行，结果无论可用与否都写回缓存；同时发起的多次检测合并为一次。
/// 界面线程直接读取 <see cref="Current"/>，不会被阻塞。
/// </summary>
internal sealed class TrayAvailabilityMonitor
{
    private readonly Func<bool> _probe;
    private readonly object _lock = new();
    private Task<bool>? _pending;
    private volatile bool _current;

    /// <param name="probe">检测函数（在线程池上调用，抛出异常按不可用处理）。</param>
    /// <param name="initial">初始结果（通常是启动时同步检测一次的结果）。</param>
    public TrayAvailabilityMonitor(Func<bool> probe, bool initial)
    {
        ArgumentNullException.ThrowIfNull(probe);
        _probe = probe;
        _current = initial;
    }

    /// <summary>最近一次检测的结果。</summary>
    public bool Current => _current;

    /// <summary>在后台重新检测；已有检测在进行时返回同一个任务。任务不会以异常结束。</summary>
    public Task<bool> RefreshAsync()
    {
        lock (_lock)
        {
            if (_pending is { IsCompleted: false } pending)
            {
                return pending;
            }
            var task = Task.Run(RunProbe);
            _pending = task;
            return task;
        }
    }

    private bool RunProbe()
    {
        bool available;
        try
        {
            available = _probe();
        }
        catch
        {
            available = false;
        }
        _current = available;
        return available;
    }
}
