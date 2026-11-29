namespace MouseShare.Engine;

/// <summary>
/// 显示器设置面板何时显示：平时不显示；在排列图里右键某台显示器（本机或远端）时显示该显示器的设置，点“完成”收起。
/// 不回传右键的旧主程序（<c>ui_features</c> 不含 <c>screen_layout_context</c>）上退回到左键选中即显示。
/// 面板打开时左键选中其他显示器，面板跟着切换到新选中的显示器。
/// </summary>
public sealed class MonitorPanelState
{
    private volatile bool _open;

    public bool Open => _open;

    /// <summary>左键选中显示器。返回面板是否从隐藏变为显示。</summary>
    public bool OnSelect(bool hostSupportsContext) => !hostSupportsContext && Show();

    /// <summary>右键显示器。返回面板是否从隐藏变为显示。</summary>
    public bool OnContext() => Show();

    /// <summary>收起面板。返回是否有变化。</summary>
    public bool Close()
    {
        if (!_open) return false;
        _open = false;
        return true;
    }

    private bool Show()
    {
        if (_open) return false;
        _open = true;
        return true;
    }
}
