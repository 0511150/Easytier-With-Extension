namespace ClipboardShare.Clipboard;

/// <summary>
/// 无法访问剪贴板时使用的实现（缺少命令行工具、没有图形会话、系统不受支持等）：
/// 不监听也不写入，只通过 <see cref="Capabilities"/> 向界面说明原因。同步与历史功能照常工作。
/// </summary>
public sealed class UnavailableClipboardBackend : IClipboardBackend
{
    public UnavailableClipboardBackend(ClipboardCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        Capabilities = capabilities with { CanMonitor = false, CanWrite = false };
    }

    /// <summary>只给出原因的便捷构造。</summary>
    public UnavailableClipboardBackend(string backendName, string problem, string? installHint = null)
        : this(new ClipboardCapabilities { BackendName = backendName, Problem = problem, InstallHint = installHint })
    {
    }

    public ClipboardCapabilities Capabilities { get; }

    public bool IsRunning => false;

    // 从不触发
    public event Action<ClipboardContent>? Copied
    {
        add { }
        remove { }
    }

    public event Action<string>? Skipped
    {
        add { }
        remove { }
    }

    public void Start()
    {
    }

    public Task<ClipboardContent?> ReadAsync() => Task.FromResult<ClipboardContent?>(null);

    public Task WriteTextAsync(string text) => Task.FromException(NotAvailable());

    public Task WriteImageAsync(byte[] png) => Task.FromException(NotAvailable());

    private InvalidOperationException NotAvailable() => new(Capabilities.Problem ?? ClipboardMessages.NotRunning);

    public void Dispose()
    {
    }
}
