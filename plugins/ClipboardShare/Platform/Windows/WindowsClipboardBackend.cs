using ClipboardShare.Clipboard;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.Windows;

/// <summary>
/// Windows 实现：包装 1.0 的 <see cref="ClipboardMonitor"/>（剪贴板格式监听 + 序列号兜底）与 <see cref="ImageCodec"/>（WIC），行为不变：
/// 只有 CF_DIB 的图片在这里转换为 PNG 后再交出（1.0 在 Program 中转换），写入图片时同时放入 PNG 与 CF_DIB。
/// </summary>
public sealed class WindowsClipboardBackend : IClipboardBackend
{
    private readonly ClipboardMonitor _monitor = new();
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

    public Task WriteTextAsync(string text) => _monitor.WriteTextAsync(text);

    /// <summary>写入图片：同时放入 PNG（保留透明度）与 CF_DIB（兼容所有程序）。</summary>
    public async Task WriteImageAsync(byte[] png)
    {
        var dib = await ImageCodec.PngToDibAsync(png);
        await _monitor.WriteImageAsync(png, dib);
    }

    private void OnMonitorCopied(ClipboardContent content)
    {
        // 监听线程已把事件放到线程池上
        if (content.Text is not null || content.Png is not null)
        {
            Copied?.Invoke(content with { Dib = null });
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
            var (png, _, _) = await ImageCodec.DibToPngAsync(dib);
            if (Volatile.Read(ref _disposed) == 0) Copied?.Invoke(new ClipboardContent(null, png, null));
        }
        catch
        {
            // 无法解码的位图与 1.0 一样直接忽略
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
