namespace ScreenShare.Streaming;

/// <summary>
/// 观看端画面的“独立窗口”状态（Program 使用，便于测试），对应宿主的 ui.setViewportPopout 与 event.viewportPopoutChanged：
/// <list type="bullet">
///   <item>状态以宿主通知为准（插件请求、用户关闭独立窗口、点“收回到页面”都会发）；请求期间没有收到通知时用响应校正
///   （请求没有改变宿主状态时宿主不发通知）。响应与通知的先后不定。</item>
///   <item>收回对宿主幂等（本来没弹出时返回 false、不发通知），所以开始 / 退出观看时总是发一次收回、不看本地状态：
///   弹出请求可能还在途中（通知未到），上次观看也可能留下了独立窗口（如收回请求失败）。</item>
///   <item>已退出观看后才收到“已弹出”的通知（弹出请求在途中时退出了观看）：要求调用方立即收回，不留下没有画面的独立窗口。</item>
/// </list>
/// 宿主不支持 popout 时不发请求，状态保持未弹出。线程安全。
/// </summary>
public sealed class ViewerPopoutState
{
    private readonly Func<bool> _isSupported;
    private readonly Func<bool, string?, Task<bool?>> _setPopout;
    private volatile bool _poppedOut;
    private int _events;

    /// <param name="isSupported">宿主当前是否支持 popout（ui.getViewportHost 的 features 含 popout）。</param>
    /// <param name="setPopout">发送 ui.setViewportPopout(popped_out, title)，返回宿主处理后的状态（没有结果时为 null）；失败时抛异常。</param>
    public ViewerPopoutState(Func<bool> isSupported, Func<bool, string?, Task<bool?>> setPopout)
    {
        ArgumentNullException.ThrowIfNull(isSupported);
        ArgumentNullException.ThrowIfNull(setPopout);
        _isSupported = isSupported;
        _setPopout = setPopout;
    }

    /// <summary>画面当前是否在独立窗口里（以宿主为准）。</summary>
    public bool PoppedOut => _poppedOut;

    /// <summary>宿主当前是否支持 popout。</summary>
    public bool IsSupported => _isSupported();

    /// <summary>
    /// 收到 event.viewportPopoutChanged（调用方按到达顺序逐条调用，这里不等待请求）。
    /// 返回 true 表示调用方应立即调用 <see cref="RetractAsync"/>：<paramref name="inViewerMode"/> 为 false（已退出观看）时才弹出。
    /// </summary>
    public bool OnHostChanged(bool poppedOut, bool inViewerMode)
    {
        Interlocked.Increment(ref _events);
        _poppedOut = poppedOut;
        return poppedOut && !inViewerMode;
    }

    /// <summary>切换独立窗口（弹出时以 <paramref name="title"/> 作窗口标题）。宿主不支持时什么也不做；请求失败时保持原状态。</summary>
    public Task ToggleAsync(string? title)
    {
        if (!_isSupported()) return Task.CompletedTask;
        bool want = !_poppedOut;
        return RequestAsync(want, want ? title : null, fallback: null);
    }

    /// <summary>请宿主收回到页面（总是发送，见类说明）。请求失败时按已收回处理；宿主不支持 popout 时只清本地状态。</summary>
    public Task RetractAsync()
    {
        if (!_isSupported())
        {
            _poppedOut = false;
            return Task.CompletedTask;
        }
        return RequestAsync(false, null, fallback: false);
    }

    /// <summary>
    /// 退出观看：先收回，再调用 <paramref name="markExited"/>（此后到达的“已弹出”通知由 <see cref="OnHostChanged"/> 要求收回）；
    /// 收回期间宿主才处理完在途的弹出请求（状态变为已弹出）时再收回一次。
    /// </summary>
    public async Task ExitAsync(Action markExited)
    {
        ArgumentNullException.ThrowIfNull(markExited);
        await RetractAsync().ConfigureAwait(false);
        markExited();
        if (_poppedOut)
        {
            await RetractAsync().ConfigureAwait(false);
        }
    }

    private async Task RequestAsync(bool want, string? title, bool? fallback)
    {
        int eventsBefore = Volatile.Read(ref _events);
        bool? result;
        try
        {
            result = await _setPopout(want, title).ConfigureAwait(false);
        }
        catch
        {
            result = null;
        }
        result ??= fallback;
        // 期间收到过通知就以通知为准
        if (result is { } state && Volatile.Read(ref _events) == eventsBefore)
        {
            _poppedOut = state;
        }
    }
}
