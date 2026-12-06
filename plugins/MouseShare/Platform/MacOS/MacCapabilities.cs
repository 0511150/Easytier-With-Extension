// =====================================================================================
// macOS 能力判断与界面提示文案（纯函数）。MacPlatform.ProbeCapability 按以下顺序判断：
//   不是 macOS（只在单元测试中出现）→ 系统框架无法加载 → 权限（FromPermissions）→ 权限显示已授权但事件监听仍创建失败。
// =====================================================================================

using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform.MacOS;

/// <summary>macOS 上的能力判断与界面提示文案。</summary>
public static class MacCapabilities
{
    public static string OpenSettingsLabel => Tr("打开系统设置", "Open System Settings");

    /// <summary>
    /// 本程序只有 ad-hoc 签名，系统按程序文件的指纹记录隐私授权：更新客户端后旧授权失效，但系统设置里的开关仍显示为打开。
    /// </summary>
    public static string ReAddAfterUpdateHint => Tr(
        "如果列表里已经显示允许（例如刚更新过客户端），旧授权可能已失效：请选中“EasyTier with Extension”点“−”移除，再重新添加并允许。",
        " If it already shows as allowed (for example right after updating the app), the old permission may no longer be valid: select \"EasyTier with Extension\", click \"−\" to remove it, then add it again and allow it.");

    // 插件进程的语言在启动时确定，这些提示只创建一次（测试按引用比较）
    public static PlatformIssue AccessibilityIssue { get; } = new(
        Tr("需要“辅助功能”权限", "Accessibility permission required"),
        Tr("请在“系统设置 → 隐私与安全性 → 辅助功能”中允许“EasyTier with Extension”：控制其他电脑时用于拦截本机键鼠，被控制时用于模拟键鼠。" +
           "授权后在插件中心停用再启用本插件。",
           "Allow \"EasyTier with Extension\" in System Settings → Privacy & Security → Accessibility. It's used to capture this device's keyboard and mouse while you control other computers, and to simulate them while this device is being controlled. " +
           "After allowing it, disable and enable this plugin in the Plugin Center.") + ReAddAfterUpdateHint);

    public static PlatformIssue InputMonitoringIssue { get; } = new(
        Tr("需要“输入监控”权限", "Input Monitoring permission required"),
        Tr("请在“系统设置 → 隐私与安全性 → 输入监控”中允许“EasyTier with Extension”：用于检测光标移到屏幕边缘并读取键盘输入。" +
           "授权后在插件中心停用再启用本插件。",
           "Allow \"EasyTier with Extension\" in System Settings → Privacy & Security → Input Monitoring. It's used to detect when the cursor reaches a screen edge and to read keyboard input. " +
           "After allowing it, disable and enable this plugin in the Plugin Center.") + ReAddAfterUpdateHint);

    /// <summary>权限检测显示已授权，但键鼠监听仍无法创建（通常是授权后插件尚未重新启动，或更新客户端后旧授权失效）。</summary>
    public static PlatformIssue ListenFailedIssue { get; } = new(
        Tr("键鼠监听未能启动", "Couldn't start keyboard and mouse capture"),
        Tr("系统拒绝了键鼠监听，暂时无法控制其他电脑。授权后需要在插件中心停用再启用本插件（或重新启动 EasyTier with Extension）；" +
           "仍然无效时（更新客户端后常见：开关仍显示打开，旧授权却已失效），在“系统设置 → 隐私与安全性 → 辅助功能”和“输入监控”中" +
           "选中“EasyTier with Extension”点“−”移除后重新添加。",
           "macOS refused keyboard and mouse capture, so you can't control other computers for now. After allowing it, disable and enable this plugin in the Plugin Center (or restart EasyTier with Extension). " +
           "If it still doesn't work (common after updating the app: the switch still shows on, but the old permission is no longer valid), go to System Settings → Privacy & Security → Accessibility and Input Monitoring, " +
           "select \"EasyTier with Extension\", click \"−\" to remove it, then add it again."),
        PlatformIssue.SeverityWarning);

    /// <summary>只在单元测试中出现：在其他系统上构造了 macOS 实现。</summary>
    public static PlatformCapability NotMacOS { get; } = PlatformCapability.Unsupported(
        Tr("当前系统不支持共享鼠标", "Mouse Share isn't supported on this system"),
        Tr("这是 macOS 版的共享鼠标，只能在 macOS 上运行，请在插件中心重新安装与本机系统对应的版本。",
           "This is the macOS build of Mouse Share and only runs on macOS. Reinstall the build for this device's system from the Plugin Center."));

    /// <summary>系统框架（CoreGraphics / CoreFoundation）无法加载。</summary>
    public static PlatformCapability FrameworksUnavailable(string? detail) => PlatformCapability.Unsupported(
        Tr("无法加载系统框架", "Can't load system frameworks"),
        Tr("加载 macOS 系统框架（CoreGraphics / CoreFoundation）失败" + (string.IsNullOrWhiteSpace(detail) ? "" : $"（{detail.Trim()}）") +
           "，暂时无法控制其他电脑，也无法被控制。请更新 macOS 后重试。",
           "Failed to load macOS system frameworks (CoreGraphics / CoreFoundation)" + (string.IsNullOrWhiteSpace(detail) ? "" : $" ({detail.Trim()})") +
           ", so this device can't control or be controlled for now. Update macOS and try again."));

    /// <summary>
    /// 按权限状态给出能力：控制其他设备需要“辅助功能”与“输入监控”，被控制只需要“辅助功能”。
    /// 检测不到（null）时不提示、按可用处理（由实际创建事件监听的结果兜底）。
    /// </summary>
    public static PlatformCapability FromPermissions(MacPermissionState state)
    {
        bool accessibility = state.Accessibility != false;
        bool inputMonitoring = state.InputMonitoring != false;
        var issues = new List<PlatformIssue>();
        if (!accessibility) issues.Add(AccessibilityIssue);
        if (!inputMonitoring) issues.Add(InputMonitoringIssue);
        return new PlatformCapability(
            CanControlOthers: accessibility && inputMonitoring,
            CanBeControlled: accessibility,
            Issues: issues,
            ActionLabel: issues.Count > 0 ? OpenSettingsLabel : null);
    }

    /// <summary>
    /// 完整判断：在 <see cref="FromPermissions"/> 的基础上，若权限显示足以控制其他设备但最近一次创建键鼠监听失败，
    /// 改为不能控制其他设备，并追加 <see cref="ListenFailedIssue"/>（带“打开系统设置”按钮）。
    /// </summary>
    public static PlatformCapability Evaluate(MacPermissionState state, bool listenFailed)
    {
        var capability = FromPermissions(state);
        if (!listenFailed || !capability.CanControlOthers) return capability;
        return new PlatformCapability(false, capability.CanBeControlled, [.. capability.Issues, ListenFailedIssue], OpenSettingsLabel);
    }
}
