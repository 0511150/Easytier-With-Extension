using System.Text.Json;

namespace FileSyncPlugin.Engine;

/// <summary>
/// 持久化每对同步目录（本地目录 ↔ 目标）的上一次成功同步基线快照，
/// 用于三方 SHA-256 哈希冲突检测。
/// </summary>
public sealed class SyncStateStore
{
    private readonly object _lock = new();
    private readonly string _statesDir;

    public SyncStateStore(string dataDirectory)
    {
        _statesDir = Path.Combine(dataDirectory, "states");
    }

    public static string BuildPairKey(string localFolder, string targetStableKey)
    {
        string normLocal;
        try { normLocal = SafeSyncPaths.NormalizeRoot(localFolder); }
        catch { normLocal = localFolder.Trim(); }
        if (OperatingSystem.IsWindows()) normLocal = normLocal.ToLowerInvariant();
        return FileHasher.ComputeStringSha256($"{normLocal}\n{targetStableKey}")[..24];
    }

    public Dictionary<string, BaselineEntry> Load(string pairKey)
    {
        string path = FilePath(pairKey);
        lock (_lock)
        {
            if (!File.Exists(path)) return new Dictionary<string, BaselineEntry>(StringComparer.Ordinal);
            try
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, BaselineEntry>>(File.ReadAllText(path));
                return data is null
                    ? new Dictionary<string, BaselineEntry>(StringComparer.Ordinal)
                    : new Dictionary<string, BaselineEntry>(data, StringComparer.Ordinal);
            }
            catch
            {
                return new Dictionary<string, BaselineEntry>(StringComparer.Ordinal);
            }
        }
    }

    public void Save(string pairKey, IReadOnlyDictionary<string, BaselineEntry> baseline)
    {
        string path = FilePath(pairKey);
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(_statesDir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(baseline));
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    public void UpdateEntry(string pairKey, string relPath, BaselineEntry entry)
    {
        var map = Load(pairKey);
        map[relPath] = entry;
        Save(pairKey, map);
    }

    public void RemoveEntry(string pairKey, string relPath)
    {
        var map = Load(pairKey);
        if (map.Remove(relPath)) Save(pairKey, map);
    }

    private string FilePath(string pairKey) => Path.Combine(_statesDir, $"{pairKey}.json");
}
