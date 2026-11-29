namespace ScreenShare.Platform.Windows;

/// <summary>Windows 选源：EnumWindows / EnumDisplayMonitors 枚举，PrintWindow / StretchBlt 生成 JPEG 缩略图。</summary>
public sealed class WindowsScreenSourceProvider : IScreenSourceProvider
{
    public IReadOnlyList<CapturableWindowInfo> GetWindows()
    {
        try
        {
            return WindowEnumerator.GetCapturableWindows();
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<CapturableMonitorInfo> GetMonitors()
    {
        try
        {
            return WindowEnumerator.GetCapturableMonitors();
        }
        catch
        {
            return [];
        }
    }

    public bool IsValidWindow(long windowId) => WindowEnumerator.IsValidWindow(new IntPtr(windowId));

    public Task<string?> CaptureWindowThumbnailAsync(long windowId, int width, int height) =>
        ThumbnailCapturer.CaptureWindowJpegBase64Async(new IntPtr(windowId), width, height);

    public Task<string?> CaptureMonitorThumbnailAsync(CapturableMonitorInfo monitor, int width, int height) =>
        ThumbnailCapturer.CaptureMonitorJpegBase64Async(monitor, width, height);
}
