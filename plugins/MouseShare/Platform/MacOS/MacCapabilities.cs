// =====================================================================================
// macOS 能力判断与界面提示文案（纯函数）。MacPlatform.ProbeCapability 按以下顺序判断：
//   不是 macOS（只在单元测试中出现）→ 系统框架无法加载 → 权限（FromPermissions）→ 权限显示已授权但事件监听仍创建失败。
// =====================================================================================

namespace MouseShare.Platform.MacOS;

/// <summary>macOS 上的能力判断与界面提示文案。</summary>
public static class MacCapabilities
{
    public const string OpenSettingsLabel = "打开系统设置";

    /// <summary>
    /// 本程序只有 ad-hoc 签名，系统按程序文件的指纹记录隐私授权：更新客户端后旧授权失效，但系统设置里的开关仍显示为打开。
    /// </summary>
    public const string ReAddAfterUpdateHint =
        "如果列表里已经显示允许（例如刚更新过客户端），旧授权可能已失效：请选中“EasyTier with Extension”点“−”移除，再重新添加并允许。";

    public static PlatformIssue AccessibilityIssue { get; } = new(
        "需要“辅助功能”权限",
        "请在“系统设置 → 隐私与安全性 → 辅助功能”中允许“EasyTier with Extension”：控制其他电脑时用于拦截本机键鼠，被控制时用于模拟键鼠。" +
        "授权后在插件中心停用再启用本插件。" + ReAddAfterUpdateHint);

    public static PlatformIssue InputMonitoringIssue { get; } = new(
        "需要“输入监控”权限",
        "请在“系统设置 → 隐私与安全性 → 输入监控”中允许“EasyTier with Extension”：用于检测光标移到屏幕边缘并读取键盘输入。" +
        "授权后在插件中心停用再启用本插件。" + ReAddAfterUpdateHint);

    /// <summary>权限检测显示已授权，但键鼠监听仍无法创建（通常是授权后插件尚未重新启动，或更新客户端后旧授权失效）。</summary>
    public static PlatformIssue ListenFailedIssue { get; } = new(
        "键鼠监听未能启动",
        "系统拒绝了键鼠监听，暂时无法控制其他电脑。授权后需要在插件中心停用再启用本插件（或重新启动 EasyTier with Extension）；" +
        "仍然无效时（更新客户端后常见：开关仍显示打开，旧授权却已失效），在“系统设置 → 隐私与安全性 → 辅助功能”和“输入监控”中" +
        "选中“EasyTier with Extension”点“−”移除后重新添加。",
        PlatformIssue.SeverityWarning);

    /// <summary>只在单元测试中出现：在其他系统上构造了 macOS 实现。</summary>
    public static PlatformCapability NotMacOS { get; } = PlatformCapability.Unsupported(
        "当前系统不支持共享鼠标",
        "这是 macOS 版的共享鼠标，只能在 macOS 上运行，请在插件中心重新安装与本机系统对应的版本。");

    /// <summary>系统框架（CoreGraphics / CoreFoundation）无法加载。</summary>
    public static PlatformCapability FrameworksUnavailable(string? detail) => PlatformCapability.Unsupported(
        "无法加载系统框架",
        "加载 macOS 系统框架（CoreGraphics / CoreFoundation）失败" + (string.IsNullOrWhiteSpace(detail) ? "" : $"（{detail.Trim()}）") +
        "，暂时无法控制其他电脑，也无法被控制。请更新 macOS 后重试。");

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
