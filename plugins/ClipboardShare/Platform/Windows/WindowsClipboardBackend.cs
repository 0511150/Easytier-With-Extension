using ClipboardShare.Clipboard;
using EasyTierExt.PluginKit.Imaging;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.Windows;

/// <summary>
/// Windows 实现：包装 <see cref="ClipboardMonitor"/>（防抖剪贴板格式监听 + 序列号兜底）与 <see cref="ImageCodec"/>（WIC），
/// 并接入 <see cref="ClipboardChangeTracker"/> 去重，防止系统剪贴板历史或截图工具二次重写时回环覆盖。
/// </summary>
public sealed class WindowsClipboardBackend : IClipboardBackend
{
    private readonly ClipboardMonitor _monitor = new();
    private readonly ClipboardChangeTracker _tracker = new();
    private readonly object _trackerLock = new();
    private int _disposed;

    public WindowsClipboardBackend()
    {
        _monitor.Copied += OnMonitorCopied;
        _monitor.Skipped += OnMonitorSkipped;
    }

    public event Action<ClipboardContent>? Copied;

    public event Action<string>? Skipped;

    /// <summary>Windows 上不在界面显示“系统支持”（与 1.0 一致：监听失败只在“最近动态”中提示）。</summary>
    public ClipboardCapabilities Capabilities => new()
    {
        BackendName = Tr("Windows 剪贴板", "Windows clipboard"),
        CanMonitor = _monitor.IsRunning,
        CanWrite = _monitor.IsRunning,
        SupportsImages = true,
        EventDriven = true
    };

    public bool IsRunning => _monitor.IsRunning;

    public void Start() => _monitor.Start();

    public async Task<ClipboardContent?> ReadAsync()
    {
        var content = await _monitor.ReadAsync();
        if (content is null) return null;
        if (content.Text is not null || content.Png is not null) return content with { Dib = null };
        if (content.Dib is not { } dib) return null;
        var (png, _, _) = await ImageCodec.DibToPngAsync(dib);
        return new ClipboardContent(null, png, null);
    }

    public async Task WriteTextAsync(string text)
    {
        var normalized = ClipboardContent.NormalizeText(text);
        if (normalized is not null)
        {
            lock (_trackerLock) _tracker.MarkOwnWrite(ClipboardChangeTracker.TextKey(normalized), null, Environment.TickCount64);
        }
        await _monitor.WriteTextAsync(text);
        if (normalized is not null)
        {
            lock (_trackerLock) _tracker.MarkOwnWrite(ClipboardChangeTracker.TextKey(normalized), null, Environment.TickCount64);
        }
    }

    /// <summary>写入图片：同时放入 PNG（保留透明度）与 CF_DIB（兼容所有程序）。</summary>
    public async Task WriteImageAsync(byte[] png)
    {
        var dib = await ImageCodec.PngToDibAsync(png);
        var size = PngCodec.ReadSize(png);
        var key = ClipboardChangeTracker.ImageKey(png);
        lock (_trackerLock) _tracker.MarkOwnWrite(key, size, Environment.TickCount64);
        await _monitor.WriteImageAsync(png, dib);
        lock (_trackerLock) _tracker.MarkOwnWrite(key, size, Environment.TickCount64);
    }

    private void OnMonitorCopied(ClipboardContent content)
    {
        // 监听线程已把事件放到线程池上
        if (content.Text is { } text)
        {
            var normalized = ClipboardContent.NormalizeText(text);
            if (normalized is null) return;
            if (!IsNewObservation(ClipboardChangeTracker.TextKey(normalized), null)) return;
            Copied?.Invoke(new ClipboardContent(normalized, null, null));
        }
        else if (content.Png is { } png)
        {
            var size = PngCodec.ReadSize(png);
            if (!IsNewObservation(ClipboardChangeTracker.ImageKey(png), size)) return;
            Copied?.Invoke(new ClipboardContent(null, png, null));
        }
        else if (content.Dib is { } dib)
        {
            _ = ConvertAndRaiseAsync(dib);
        }
    }

    private async Task ConvertAndRaiseAsync(byte[] dib)
    {
        try
        {
            var (png, width, height) = await ImageCodec.DibToPngAsync(dib);
            if (Volatile.Read(ref _disposed) != 0) return;
            if (!IsNewObservation(ClipboardChangeTracker.ImageKey(png), (width, height))) return;
            Copied?.Invoke(new ClipboardContent(null, png, null));
        }
        catch
        {
            // 无法解码的位图与 1.0 一样直接忽略
        }
    }

    private bool IsNewObservation(string key, (int Width, int Height)? imageSize)
    {
        lock (_trackerLock)
        {
            return _tracker.Observe(key, imageSize, Environment.TickCount64) == ClipboardObservation.New;
        }
    }

    private void OnMonitorSkipped(string reason) => Skipped?.Invoke(reason);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _monitor.Copied -= OnMonitorCopied;
        _monitor.Skipped -= OnMonitorSkipped;
        _monitor.Dispose();
    }
}
