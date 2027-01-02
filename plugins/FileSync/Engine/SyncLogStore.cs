namespace FileSyncPlugin.Engine;

/// <summary>
/// 同步日志存储：
/// 内存保留最近 500 条供 UI 实时查看与筛选；同时自动按天持久化写入 <c>&lt;data-dir&gt;/logs/filesync-yyyy-MM-dd.log</c>，
/// 自动清理 14 天前的旧日志。
/// </summary>
public sealed class SyncLogStore
{
    private const int MaxMemoryEntries = 500;
    private readonly object _lock = new();
    private readonly List<SyncLogEntry> _entries = [];
    private readonly string _logDir;

    public SyncLogStore(string dataDirectory)
    {
        _logDir = Path.Combine(dataDirectory, "logs");
        try
        {
            Directory.CreateDirectory(_logDir);
            CleanupOldLogs();
        }
        catch
        {
        }
    }

    public string LogDirectory => _logDir;

    public event Action? Changed;

    public void Add(string level, string category, string message, string? detail = null)
    {
        var entry = new SyncLogEntry(DateTimeOffset.Now, level, category, message, detail);
        lock (_lock)
        {
            _entries.Insert(0, entry);
            if (_entries.Count > MaxMemoryEntries)
                _entries.RemoveRange(MaxMemoryEntries, _entries.Count - MaxMemoryEntries);
        }
        PersistLine(entry);
        Changed?.Invoke();
    }

    public void Info(string message, string category = "system", string? detail = null) => Add("info", category, message, detail);
    public void Success(string message, string category = "transfer", string? detail = null) => Add("success", category, message, detail);
    public void Warning(string message, string category = "conflict", string? detail = null) => Add("warning", category, message, detail);
    public void Error(string message, string category = "transfer", string? detail = null) => Add("error", category, message, detail);

    public IReadOnlyList<SyncLogEntry> Snapshot(string filter = "all")
    {
        lock (_lock)
        {
            return filter switch
            {
                "transfer" => _entries.Where(e => e.Category == "transfer").ToList(),
                "error" => _entries.Where(e => e.Level is "warning" or "error" || e.Category == "conflict").ToList(),
                _ => [.. _entries]
            };
        }
    }

    public int ErrorCount
    {
        get
        {
            lock (_lock) return _entries.Count(e => e.Level == "error");
        }
    }

    /// <summary>仅清空界面显示，不删除磁盘上的持久化日志文件。</summary>
    public void ClearDisplay()
    {
        lock (_lock) _entries.Clear();
        Changed?.Invoke();
    }

    private void PersistLine(SyncLogEntry e)
    {
        try
        {
            Directory.CreateDirectory(_logDir);
            string file = Path.Combine(_logDir, $"filesync-{e.Timestamp:yyyy-MM-dd}.log");
            string detailPart = string.IsNullOrWhiteSpace(e.Detail) ? string.Empty : $" | {e.Detail}";
            string line = $"[{e.Timestamp:HH:mm:ss}] [{e.Level.ToUpperInvariant()}] [{e.Category}] {e.Message}{detailPart}{Environment.NewLine}";
            lock (_lock)
            {
                File.AppendAllText(file, line);
            }
        }
        catch
        {
        }
    }

    private void CleanupOldLogs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-14);
            foreach (var f in Directory.EnumerateFiles(_logDir, "filesync-*.log"))
            {
                if (File.GetLastWriteTimeUtc(f) < cutoff)
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
        catch
        {
        }
    }
}
