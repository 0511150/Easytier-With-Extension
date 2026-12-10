// ============================================================================================
// macOS 隐私权限查询：
//   - 屏幕录制（macOS 15 起在系统设置里名为“屏幕与系统录音”，提示文字见 MacHints.ScreenRecordingPermission）：
//     CGPreflightScreenCaptureAccess()（CoreGraphics，macOS 10.15+）。未授权时 avfoundation 与 screencapture
//     只能拿到桌面背景，所以不允许共享。CGRequestScreenCaptureAccess() 首次调用时弹出系统授权框并把程序加入“屏幕录制”列表，
//     之后再调用不会弹框（需要用户在系统设置里手动打开），授权后要重新打开程序才生效。
//   - 辅助功能：AXIsProcessTrusted()（ApplicationServices）。未授权时 CGEventPost 注入的事件会被系统丢弃。
//   - 插件是主程序的子进程，系统把权限记在“负责进程”——主程序 EasyTier with Extension.app 上，提示文字见 UnixDependencyHints。
//   - 非 macOS（包括 Windows 上的单元测试）不调用任何系统框架，返回 null（无法判断）。
// ============================================================================================

namespace ScreenShare.Platform.MacOS;

/// <summary>macOS 屏幕录制与辅助功能权限。返回 null 表示无法判断（非 macOS、系统过旧或框架不可用）。不抛异常。</summary>
public static class MacPermissions
{
    private static int _screenRecordingRequested;

    /// <summary>是否已授予“屏幕录制”权限（CGPreflightScreenCaptureAccess）。</summary>
    public static bool? HasScreenRecordingAccess()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            return MacNative.PreflightScreenCaptureAccess();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>申请“屏幕录制”权限（CGRequestScreenCaptureAccess）：首次调用弹出系统授权框。返回当前是否已授权。</summary>
    public static bool? RequestScreenRecordingAccess()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            Interlocked.Exchange(ref _screenRecordingRequested, 1);
            return MacNative.RequestScreenCaptureAccess();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 本进程内最多申请一次“屏幕录制”权限（系统只在第一次弹框，重复调用没有意义）。
    /// 已授权、无法判断或已经申请过时不做任何事，返回 false；发起了申请返回 true。
    /// </summary>
    public static bool RequestScreenRecordingAccessOnce()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (HasScreenRecordingAccess() != false) return false;
        if (Interlocked.Exchange(ref _screenRecordingRequested, 1) != 0) return false;
        try
        {
            MacNative.RequestScreenCaptureAccess();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>是否已授予“辅助功能”权限（AXIsProcessTrusted）。</summary>
    public static bool? HasAccessibilityAccess()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            return MacNative.IsProcessTrusted();
        }
        catch
        {
            return null;
        }
    }

    public const string ScreenRecordingSettingsUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture";
    public const string AccessibilitySettingsUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility";

    /// <summary>用 /usr/bin/open 打开系统设置的对应隐私页面；非 macOS 返回 false。</summary>
    public static bool OpenSettings(string url)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/open", url) { UseShellExecute = false });
            return p is not null;
        }
        catch
        {
            return false;
        }
    }
}
