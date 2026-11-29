// =====================================================================================
// macOS 隐私权限检测与申请。
//
//   - “辅助功能”（Accessibility）：AXIsProcessTrusted()。主动式 CGEventTap（可以吞掉事件，用于远程模式抑制本机输入）
//     与 CGEventPost（注入，未授权时系统静默丢弃）都需要它。申请时调用 AXIsProcessTrustedWithOptions(kAXTrustedCheckOptionPrompt)：
//     弹出系统提示并把程序加入“辅助功能”列表，用户只需打开开关。
//   - “输入监控”（Input Monitoring / ListenEvent）：CGPreflightListenEventAccess()（macOS 10.15+）。
//     监听全局键盘事件需要它；CGRequestListenEventAccess() 会弹出系统授权提示并把程序加入列表。
//   - 插件是主程序的子进程，TCC 把权限记在“负责进程”——主程序 “EasyTier with Extension.app” 上，
//     所以提示用户给主程序授权；授权后通常要重新启动插件（或主程序）才能生效。
//   - 在非 macOS 系统上（包括 Windows 上的单元测试）不得调用任何 P/Invoke，直接返回“未知”。
// =====================================================================================

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MouseShare.Platform.MacOS;

/// <summary>两项权限的授予状态；null 表示无法检测（非 macOS 或系统过旧）。</summary>
public readonly record struct MacPermissionState(bool? Accessibility, bool? InputMonitoring)
{
    public static MacPermissionState Unknown { get; } = new(null, null);
}

/// <summary>macOS 隐私权限检测与申请。</summary>
public static class MacPermissions
{
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    /// <summary>系统设置中“辅助功能”页面。</summary>
    public const string AccessibilitySettingsUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility";

    /// <summary>系统设置中“输入监控”页面。</summary>
    public const string InputMonitoringSettingsUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent";

    [DllImport(ApplicationServices)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool AXIsProcessTrusted();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CGPreflightListenEventAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CGRequestListenEventAccess();

    /// <summary>检测两项权限（很快，可每 2 秒调用）。</summary>
    public static MacPermissionState Query()
    {
        if (!OperatingSystem.IsMacOS()) return MacPermissionState.Unknown;
        return new MacPermissionState(TryCall(AXIsProcessTrusted), TryCall(CGPreflightListenEventAccess));
    }

    /// <summary>只检测“辅助功能”权限；非 macOS 或无法检测时返回 null。</summary>
    public static bool? QueryAccessibility() => OperatingSystem.IsMacOS() ? TryCall(AXIsProcessTrusted) : null;

    /// <summary>
    /// 申请缺少的权限：缺“辅助功能”时弹出系统提示（并把程序加入列表），缺“输入监控”时调用 CGRequestListenEventAccess，
    /// 再打开第一个缺少的权限对应的系统设置页面。返回是否执行了操作。
    /// </summary>
    public static bool RequestMissing(MacPermissionState state)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        bool acted = false;
        if (state.Accessibility == false)
        {
            acted |= PromptAccessibility() is not null;
        }
        if (state.InputMonitoring == false)
        {
            TryCall(CGRequestListenEventAccess);
            acted = true;
        }
        string? url = state.Accessibility == false ? AccessibilitySettingsUrl
            : state.InputMonitoring == false ? InputMonitoringSettingsUrl
            : null;
        if (url is not null) acted |= OpenSettings(url);
        return acted;
    }

    /// <summary>用 /usr/bin/open 打开系统设置的隐私页面。非 macOS 返回 false。</summary>
    public static bool OpenSettings(string url)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("/usr/bin/open", url) { UseShellExecute = false });
            return p is not null;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("macos")]
    private static bool? PromptAccessibility()
    {
        try
        {
            return MacNative.IsAvailable ? MacNative.PromptAccessibility() : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool? TryCall(Func<bool> call)
    {
        try
        {
            return call();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return null;
        }
    }
}
