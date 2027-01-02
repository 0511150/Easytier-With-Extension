using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSyncPlugin.Engine;

/// <summary>
/// 流式 SHA-256 计算、持久化哈希缓存与安全目录扫描。
/// 缓存按“规范化路径 -> (大小, 修改时间ms, sha256)”索引，未变化的文件绝不重复哈希。
/// </summary>
public static class FileHasher
{
    public const int BufferBytes = 256 * 1024;

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        using var sha = SHA256.Create();
        await using var fs = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            BufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeBytesSha256(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        return Convert.ToHexStringLower(digest);
    }

    public static string ComputeStringSha256(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        return ComputeBytesSha256(bytes);
    }

    public static Task<List<FileEntry>> ScanDirectoryAsync(
        string rootDir,
        SyncFilter filter,
        HashCache? cache = null,
        bool eagerHash = false,
        CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            var results = new List<FileEntry>();
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
                return results;

            string fullRoot = SafeSyncPaths.NormalizeRoot(rootDir);
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(fullRoot));

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                FileSystemInfo[] entries;
                try
                {
                    entries = dir.GetFileSystemInfos();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    continue;
                }

                foreach (var fsi in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (SafeSyncPaths.IsSymlinkOrReparse(fsi)) continue;

                    string rel = Path.GetRelativePath(fullRoot, fsi.FullName).Replace('\\', '/');
                    if (fsi is DirectoryInfo subDir)
                    {
                        if (subDir.Name.Equals(SafeSyncPaths.InternalBackupDir, StringComparison.OrdinalIgnoreCase) ||
                            subDir.Name.Equals(SafeSyncPaths.InternalTempDir, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (filter.ShouldSkipDirectory(rel)) continue;
                        stack.Push(subDir);
                    }
                    else if (fsi is FileInfo fi)
                    {
                        if (!SafeSyncPaths.TryNormalizeRelativePath(rel, out string normRel)) continue;
                        if (!filter.ShouldInclude(normRel)) continue;

                        long size;
                        long mtimeMs;
                        try
                        {
                            size = fi.Length;
                            mtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            continue;
                        }

                        string? hash = cache?.TryGet(fi.FullName, size, mtimeMs);
                        if (hash is null && eagerHash)
                        {
                            try
                            {
                                hash = await ComputeSha256Async(fi.FullName, ct).ConfigureAwait(false);
                                cache?.Set(fi.FullName, size, mtimeMs, hash);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                continue;
                            }
                        }

                        results.Add(new FileEntry(normRel, size, mtimeMs, hash));
                    }
                }
            }

            results.Sort((a, b) => string.CompareOrdinal(a.RelPath, b.RelPath));
            return results;
        }, ct);
}

public sealed class HashCache
{
    private readonly object _lock = new();
    private readonly string? _cachePath;
    private readonly Dictionary<string, CachedHash> _map = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool _dirty;

    public HashCache(string? cachePath = null)
    {
        _cachePath = cachePath;
        if (!string.IsNullOrWhiteSpace(_cachePath)) Load();
    }

    public string? TryGet(string fullPath, long size, long mtimeMs)
    {
        string key = NormalizeKey(fullPath);
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var entry) && entry.Size == size && entry.MtimeMs == mtimeMs && entry.Sha256.Length == 64)
                return entry.Sha256;
            return null;
        }
    }

    public void Set(string fullPath, long size, long mtimeMs, string sha256)
    {
        if (string.IsNullOrEmpty(sha256)) return;
        string key = NormalizeKey(fullPath);
        lock (_lock)
        {
            _map[key] = new CachedHash(size, mtimeMs, sha256);
            _dirty = true;
        }
    }

    public async Task<string> GetOrComputeAsync(string fullPath, CancellationToken ct = default)
    {
        var fi = new FileInfo(fullPath);
        long size = fi.Length;
        long mtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        var cached = TryGet(fullPath, size, mtimeMs);
        if (cached is not null) return cached;

        string sha = await FileHasher.ComputeSha256Async(fullPath, ct).ConfigureAwait(false);
        Set(fullPath, size, mtimeMs, sha);
        return sha;
    }

    public void SaveIfDirty()
    {
        if (string.IsNullOrWhiteSpace(_cachePath)) return;
        string json;
        lock (_lock)
        {
            if (!_dirty) return;
            _dirty = false;
            // 控制缓存规模：超过 100k 条时裁剪较旧一半
            if (_map.Count > 100_000)
            {
                foreach (var k in _map.Keys.Take(_map.Count - 50_000).ToList())
                    _map.Remove(k);
            }
            json = JsonSerializer.Serialize(_map);
        }

        try
        {
            string? dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch
        {
            lock (_lock) _dirty = true;
        }
    }

    private void Load()
    {
        if (string.IsNullOrWhiteSpace(_cachePath) || !File.Exists(_cachePath)) return;
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, CachedHash>>(File.ReadAllText(_cachePath));
            if (data is null) return;
            lock (_lock)
            {
                foreach (var kv in data)
                {
                    if (kv.Value is not null && kv.Value.Sha256.Length == 64)
                        _map[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
        }
    }

    private static string NormalizeKey(string fullPath)
    {
        try { return Path.GetFullPath(fullPath); }
        catch { return fullPath; }
    }

    private sealed record CachedHash(
        [property: JsonPropertyName("s")] long Size,
        [property: JsonPropertyName("m")] long MtimeMs,
        [property: JsonPropertyName("h")] string Sha256);
}
