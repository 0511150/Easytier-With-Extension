namespace MouseShare.Platform.Windows;

/// <summary>
/// Windows 实现：低级钩子捕获、SendInput 注入、Per-Monitor V2 物理像素显示器枚举。行为、坐标与协议与 1.0 版完全一致。
/// 构造时把进程设为 Per-Monitor V2 DPI 感知（钩子坐标、SetCursorPos 与显示器枚举都依赖它），必须在插件启动的最开始创建。
/// </summary>
public sealed class WindowsPlatform : IMouseSharePlatform
{
    private readonly WindowsInputCapture _capture = new();

    public WindowsPlatform()
    {
        // 物理像素坐标：钩子、SetCursorPos 与显示器枚举都依赖 Per-Monitor V2
        Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }

    public string Name => "Windows";

    public IDisplayProvider Displays { get; } = new WindowsDisplayProvider();

    public IInputCapture Capture => _capture;

    public IInputInjector Injector { get; } = new WindowsInputInjector();

    public IIdentifyOverlay Overlay => _capture;

    /// <summary>Windows 不需要额外权限（无法跨入锁屏、UAC 等安全桌面属于系统限制，见 README）。</summary>
    public PlatformCapability ProbeCapability() => PlatformCapability.Full;

    public bool TryFixCapability() => false;

    public void Dispose() => _capture.Dispose();
}
