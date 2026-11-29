// =====================================================================================
// X11 全局键鼠捕获 + 识别浮层（对外的 IInputCapture / IIdentifyOverlay）。
// Linux 上由 X11CaptureLoop 实现（专用输入线程 + 自己的 X 连接，XInput2 原始事件 + XGrabPointer / XGrabKeyboard）；
// 其他系统（只在单元测试中构造）不加载任何 X 库，只提供执行投递操作的输入线程：监听总是失败、不会进入远程模式。
// 线程约定与协议约定见 Platform/PlatformAbstractions.cs 文件头；行为参照 Platform/Windows/WindowsInputCapture.cs。
// =====================================================================================

namespace MouseShare.Platform.Linux;

/// <summary>X11 全局键鼠捕获（XInput2 原始事件 + XGrabPointer / XGrabKeyboard）与识别浮层。</summary>
public sealed class X11InputCapture : IInputCapture, IIdentifyOverlay
{
    private readonly string? _displayName;
    private X11CaptureLoop? _loop;
    private ActionThread? _fallback;
    private int _started;

    public X11InputCapture(string? displayName)
    {
        _displayName = displayName;
    }

    /// <summary>传给 XOpenDisplay 的显示名。</summary>
    public string? DisplayName => _displayName;

    public bool IsListening => OperatingSystem.IsLinux() && _loop is { } loop && loop.IsListening;

    public void Start(IInputCaptureSink sink)
    {
        if (sink is null || Interlocked.Exchange(ref _started, 1) != 0) return;
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var loop = new X11CaptureLoop(_displayName, sink);
                loop.Start();
                _loop = loop;
                return;
            }
            catch
            {
                // 无法创建输入线程时退回只执行投递操作的线程，引擎照常工作（监听失败）
            }
        }
        _fallback = new ActionThread("MouseShare.Input");
    }

    public void Post(Action action)
    {
        if (action is null) return;
        if (OperatingSystem.IsLinux() && _loop is { } loop) loop.Post(action);
        else _fallback?.Post(action);
    }

    public bool StartListening() => OperatingSystem.IsLinux() && _loop is { } loop && loop.StartListening();

    public void StopListening()
    {
        if (OperatingSystem.IsLinux() && _loop is { } loop) loop.StopListening();
    }

    public void EnterRemote(int parkX, int parkY)
    {
        if (OperatingSystem.IsLinux() && _loop is { } loop) loop.EnterRemote(parkX, parkY);
    }

    public void ExitRemote(int x, int y)
    {
        if (OperatingSystem.IsLinux() && _loop is { } loop) loop.ExitRemote(x, y);
    }

    public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels)
    {
        if (labels is null) return;
        if (OperatingSystem.IsLinux() && _loop is { } loop) loop.ShowIdentify(labels);
    }

    /// <summary>在输入线程上退出远程模式、停止监听、关闭浮层与 X 连接，结束线程（最多等待 1 秒）。</summary>
    public void Dispose()
    {
        if (OperatingSystem.IsLinux() && _loop is { } loop) loop.Dispose();
        _fallback?.Dispose();
    }
}
