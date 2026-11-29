namespace MouseShare.Platform;

/// <summary>
/// 注入器公共部分：记录由本机注入、尚未松开的键与鼠标键，控制方离开或断线时全部松开，避免卡键。
/// 子类只实现四个原语（可能在任意线程并发调用，平台调用不线程安全时子类自行加锁），原语不得抛异常。
/// </summary>
public abstract class InjectorBase : IInputInjector
{
    private readonly object _lock = new();
    private readonly HashSet<KeyStroke> _keys = [];
    private readonly HashSet<int> _buttons = [];

    public virtual bool IsAvailable => true;

    /// <summary>光标移到 (x, y)（输入坐标）。</summary>
    protected abstract void InjectMove(int x, int y);

    /// <summary>鼠标键，button 已保证为 1~5。</summary>
    protected abstract void InjectButton(int button, bool down);

    /// <summary>滚轮：120 为一格，向上 / 向右为正。</summary>
    protected abstract void InjectWheel(int delta, bool horizontal);

    /// <summary>键盘。</summary>
    protected abstract void InjectKey(KeyStroke key, bool down);

    public void MoveTo(int x, int y) => InjectMove(x, y);

    public void Button(int button, bool down)
    {
        if (button is < 1 or > 5) return;
        lock (_lock)
        {
            if (down) _buttons.Add(button);
            else _buttons.Remove(button);
        }
        InjectButton(button, down);
    }

    public void Wheel(int delta, bool horizontal) => InjectWheel(delta, horizontal);

    public void Key(KeyStroke key, bool down)
    {
        lock (_lock)
        {
            if (down) _keys.Add(key);
            else _keys.Remove(key);
        }
        InjectKey(key, down);
    }

    public void ReleaseAll()
    {
        List<KeyStroke> keys;
        List<int> buttons;
        lock (_lock)
        {
            keys = [.. _keys];
            buttons = [.. _buttons];
            _keys.Clear();
            _buttons.Clear();
        }
        foreach (var k in keys) InjectKey(k, down: false);
        foreach (var b in buttons) Button(b, down: false);
    }

    public void ReleaseKeys(IReadOnlyList<KeyStroke> keys)
    {
        foreach (var k in keys) InjectKey(k, down: false);
    }

    /// <summary>当前记录为按下的键（测试与诊断用）。</summary>
    public IReadOnlyCollection<KeyStroke> PressedKeys
    {
        get
        {
            lock (_lock) return [.. _keys];
        }
    }

    /// <summary>当前记录为按下的鼠标键。</summary>
    public IReadOnlyCollection<int> PressedButtons
    {
        get
        {
            lock (_lock) return [.. _buttons];
        }
    }
}
