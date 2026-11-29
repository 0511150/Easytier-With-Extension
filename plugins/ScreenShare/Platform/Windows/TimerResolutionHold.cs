using System.Runtime.InteropServices;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// 按需持有系统定时器精度（timeBeginPeriod / timeEndPeriod 成对调用）：共享端有观众时持有，没有观众时释放，
/// 避免无人观看的共享长时间把系统定时器保持在 1ms（影响笔记本空闲功耗）。
/// 只在采集循环线程上调用，非线程安全。申请失败后不再重试。
/// </summary>
public sealed class TimerResolutionHold : IDisposable
{
    private readonly uint _periodMs;
    private readonly Func<uint, bool> _begin;
    private readonly Action<uint> _end;
    private bool _held;
    private bool _unavailable;

    public TimerResolutionHold(uint periodMs)
        : this(periodMs, BeginPeriod, EndPeriod)
    {
    }

    /// <param name="begin">申请精度，成功返回 true（测试可替换）。</param>
    /// <param name="end">释放精度（测试可替换）。</param>
    public TimerResolutionHold(uint periodMs, Func<uint, bool> begin, Action<uint> end)
    {
        _periodMs = periodMs;
        _begin = begin;
        _end = end;
    }

    /// <summary>当前是否持有精度。</summary>
    public bool IsHeld => _held;

    /// <summary>需要高精度时传 true（已持有则不重复申请），不需要时传 false（释放）。</summary>
    public void Set(bool wanted)
    {
        if (wanted == _held) return;
        if (wanted)
        {
            if (_unavailable) return;
            bool ok;
            try
            {
                ok = _begin(_periodMs);
            }
            catch
            {
                ok = false;
            }
            _held = ok;
            _unavailable = !ok;
            return;
        }

        _held = false;
        try
        {
            _end(_periodMs);
        }
        catch
        {
        }
    }

    public void Dispose() => Set(false);

    private static bool BeginPeriod(uint periodMs) => timeBeginPeriod(periodMs) == 0; // TIMERR_NOERROR

    private static void EndPeriod(uint periodMs) => timeEndPeriod(periodMs);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
