using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform;

/// <summary>
/// 可共享的程序窗口。<see cref="Id"/> 是平台窗口标识（Windows HWND、X11 Window XID、macOS CGWindowID），必须大于 0：
/// 界面卡片 id 为 <c>win:{Id}</c>，解析时只接受正数。
/// </summary>
public sealed record CapturableWindowInfo(long Id, string Title, string ProcessName, string DisplayLabel, bool IsSelfProcess = false);

/// <summary>
/// 可共享的显示器。<see cref="Id"/> 是平台显示器标识（Windows HMONITOR、macOS CGDirectDisplayID；
/// 没有天然句柄的平台用“序号 + 1”），必须大于 0：界面卡片 id 为 <c>mon:{Id}</c>。
/// <see cref="DeviceName"/> 用于跨次启动记住所选屏幕（Windows <c>\\.\DISPLAY1</c>、X11 输出名如 <c>HDMI-1</c>）。
/// 坐标与尺寸都是物理像素，相对整个虚拟桌面。
/// </summary>
public sealed record CapturableMonitorInfo(
    long Id,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary,
    string DisplayLabel);

/// <summary>屏幕上的矩形（物理像素，相对虚拟桌面左上角）。</summary>
public readonly record struct ScreenRect(int Left, int Top, int Width, int Height);

/// <summary>
/// 选源：枚举可共享的窗口 / 显示器并生成缩略图。
/// 缩略图返回 PNG 或 JPEG 文件内容的 base64（source_picker 的 <c>thumbnail_base64</c> 约定），
/// 按源比例等比缩放、居中、四周填黑，尺寸恰好为请求的 width × height（界面为 288 × 162）；拿不到画面时返回 null（卡片显示占位）。
/// 所有方法都不得抛异常；枚举可能在界面线程以外调用。
/// </summary>
public interface IScreenSourceProvider
{
    /// <summary>可共享的程序窗口，本插件 / 主程序（EasyTierClient）自身的窗口排在最后（<see cref="CapturableWindowInfo.IsSelfProcess"/>）。</summary>
    IReadOnlyList<CapturableWindowInfo> GetWindows();

    /// <summary>显示器列表，主屏在前，其余按从左到右、从上到下排序；标签格式“屏幕 N · 主屏 (W×H)” / “屏幕 N (W×H)”。</summary>
    IReadOnlyList<CapturableMonitorInfo> GetMonitors();

    /// <summary>窗口是否仍然存在（开始共享前检查；共享中关闭窗口会自动停止共享）。</summary>
    bool IsValidWindow(long windowId);

    Task<string?> CaptureWindowThumbnailAsync(long windowId, int width, int height);

    Task<string?> CaptureMonitorThumbnailAsync(CapturableMonitorInfo monitor, int width, int height);
}

/// <summary>不支持选源的平台：列表为空，缩略图为 null。</summary>
public sealed class EmptyScreenSourceProvider : IScreenSourceProvider
{
    public static EmptyScreenSourceProvider Instance { get; } = new();

    public IReadOnlyList<CapturableWindowInfo> GetWindows() => [];

    public IReadOnlyList<CapturableMonitorInfo> GetMonitors() => [];

    public bool IsValidWindow(long windowId) => false;

    public Task<string?> CaptureWindowThumbnailAsync(long windowId, int width, int height) => Task.FromResult<string?>(null);

    public Task<string?> CaptureMonitorThumbnailAsync(CapturableMonitorInfo monitor, int width, int height) => Task.FromResult<string?>(null);
}

/// <summary>显示器列表的公共规则（各平台实现共用，纯函数）。</summary>
public static class MonitorListing
{
    /// <summary>主屏在前，其余按左、上排序，并生成“屏幕 N · 主屏 (W×H)”标签（与 Windows 1.x 一致）。</summary>
    public static List<CapturableMonitorInfo> SortAndLabel(IEnumerable<CapturableMonitorInfo> monitors)
    {
        var sorted = monitors
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Left)
            .ThenBy(m => m.Top)
            .ToList();
        var result = new List<CapturableMonitorInfo>(sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            var m = sorted[i];
            result.Add(m with { DisplayLabel = Label(i, m.Width, m.Height, m.IsPrimary) });
        }
        return result;
    }

    public static string Label(int index, int width, int height, bool isPrimary) => isPrimary
        ? Tr($"屏幕 {index + 1} · 主屏 ({width}×{height})", $"Screen {index + 1} · Primary ({width}×{height})")
        : Tr($"屏幕 {index + 1} ({width}×{height})", $"Screen {index + 1} ({width}×{height})");

    /// <summary>窗口卡片标签“[进程名] 标题”，标题超过 44 个字符截断（与 Windows 1.x 一致）。</summary>
    public static string WindowLabel(string processName, string title)
    {
        string shortTitle = title.Length > 44 ? $"{title[..44]}..." : title;
        return $"[{processName}] {shortTitle}";
    }
}
