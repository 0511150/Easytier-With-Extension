// =====================================================================================
// macOS 平台入口：CoreGraphics 显示器（MacDisplayProvider）、CGEventTap 捕获 + 识别浮层（MacInputCapture）、
// CGEventPost 注入（MacInputInjector）。由 MouseSharePlatform.Create() 在 OperatingSystem.IsMacOS() 时创建；
// Windows 上的单元测试也会构造本类，此时不调用任何系统框架（能力为“当前系统不支持”）。
//
// ProbeCapability（启动时与每 2 秒一次，很快）：系统框架能否加载 → 权限（辅助功能 / 输入监控）→
//   权限显示已授权但键鼠监听创建失败时追加提示（MacCapabilities.Evaluate）。能力变化时插件调用 InputEngine.RefreshListening()，
//   捕获端随即重新尝试创建事件监听；权限刚变化的那次检测不看之前的失败（它发生在授权之前），重试仍失败时下一次检测再提示。
// TryFixCapability：申请缺少的权限并打开对应的系统设置页面；权限齐全但监听失败时打开“输入监控”页面。
// 释放顺序：先释放捕获端（结束输入线程、恢复光标），再释放注入器与显示器提供者。
// 约束：只用 P/Invoke 调用系统框架，不依赖 NSApplication 主线程；所有方法不得抛异常。
// =====================================================================================

using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform.MacOS;

/// <summary>macOS 平台实现：CoreGraphics 显示器、CGEventTap 捕获、CGEventPost 注入。</summary>
public sealed class MacPlatform : IMouseSharePlatform
{
    private readonly MacDisplayProvider _displays = new();
    private readonly MacInputCapture _capture = new();
    private readonly MacInputInjector _injector = new();
    private readonly object _probeLock = new();
    private MacPermissionState? _lastPermissions;

    public string Name => "macOS";

    public IDisplayProvider Displays => _displays;

    public IInputCapture Capture => _capture;

    public IInputInjector Injector => _injector;

    public IIdentifyOverlay Overlay => _capture;

    public PlatformCapability ProbeCapability()
    {
        if (!OperatingSystem.IsMacOS()) return MacCapabilities.NotMacOS;
        try
        {
            if (!MacNative.IsAvailable) return MacCapabilities.FrameworksUnavailable(MacNative.LoadError);
            var permissions = MacPermissions.Query();
            bool listenFailed;
            lock (_probeLock)
            {
                // 权限刚变化时，之前的监听失败已经过时：先按权限给出能力，让插件随即重试监听（RefreshListening），下一次检测再看结果
                listenFailed = _capture.ListenFailed && _lastPermissions == permissions;
                _lastPermissions = permissions;
            }
            return MacCapabilities.Evaluate(permissions, listenFailed);
        }
        catch (Exception ex)
        {
            return PlatformCapability.Unsupported(Tr("无法检测系统支持情况", "Can't check system support"), ex.Message);
        }
    }

    public bool TryFixCapability()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            if (MacPermissions.RequestMissing(MacPermissions.Query())) return true;
            return _capture.ListenFailed && MacPermissions.OpenSettings(MacPermissions.InputMonitoringSettingsUrl);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _capture.Dispose();
        _injector.Dispose();
        _displays.Dispose();
    }
}
