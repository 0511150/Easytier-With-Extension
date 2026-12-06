using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform;

/// <summary>没有显示器信息的提供者。</summary>
public sealed class EmptyDisplayProvider : IDisplayProvider
{
    public IReadOnlyList<DisplayInfo> GetDisplays() => [];

    public event Action? DisplaysChanged
    {
        add { }
        remove { }
    }
}

/// <summary>
/// 不捕获任何输入的捕获端：只提供输入线程（保证引擎投递的操作照常执行），监听总是失败、不会进入远程模式。
/// </summary>
public sealed class InertInputCapture : IInputCapture, IIdentifyOverlay
{
    private readonly string _threadName;
    private ActionThread? _thread;

    public InertInputCapture(string threadName = "MouseShare.Input")
    {
        _threadName = threadName;
    }

    public bool IsListening => false;

    public void Start(IInputCaptureSink sink) => _thread ??= new ActionThread(_threadName);

    public void Post(Action action) => _thread?.Post(action);

    public bool StartListening() => false;

    public void StopListening()
    {
    }

    public void EnterRemote(int parkX, int parkY)
    {
    }

    public void ExitRemote(int x, int y)
    {
    }

    public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels)
    {
    }

    public void Dispose() => _thread?.Dispose();
}

/// <summary>不能注入的注入器（<see cref="IInputInjector.IsAvailable"/> 为 false，对方切换过来时会被退回）。</summary>
public sealed class InertInputInjector : InjectorBase
{
    public override bool IsAvailable => false;

    protected override void InjectMove(int x, int y)
    {
    }

    protected override void InjectButton(int button, bool down)
    {
    }

    protected override void InjectWheel(int delta, bool horizontal)
    {
    }

    protected override void InjectKey(KeyStroke key, bool down)
    {
    }
}

/// <summary>不支持的系统（或构建目标与系统不匹配，例如在 Windows 上运行 net10.0 版本）：界面照常显示，只给出提示。</summary>
public sealed class UnsupportedPlatform : IMouseSharePlatform
{
    private readonly InertInputCapture _capture = new();
    private readonly PlatformCapability _capability;

    public UnsupportedPlatform(string name, string message)
    {
        Name = name;
        _capability = PlatformCapability.Unsupported(Tr("当前系统不支持共享鼠标", "Mouse Share isn't supported on this system"), message);
    }

    public string Name { get; }

    public IDisplayProvider Displays { get; } = new EmptyDisplayProvider();

    public IInputCapture Capture => _capture;

    public IInputInjector Injector { get; } = new InertInputInjector();

    public IIdentifyOverlay Overlay => _capture;

    public PlatformCapability ProbeCapability() => _capability;

    public bool TryFixCapability() => false;

    public void Dispose() => _capture.Dispose();
}
