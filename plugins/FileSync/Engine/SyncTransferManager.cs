using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

/// <summary>
/// 分段断点续传管理器（上传与下载双向支持）：
/// 每个未完成文件保存在 <c>&lt;root&gt;/.filesync_tmp/&lt;transferKey&gt;.part</c> 与 <c>.meta.json</c>，
/// 记录已完成的分段位图。使用 <see cref="RandomAccess.WriteAsync"/> 支持多路并发写入同一文件的不同偏移段。
/// 取消或断线时保留 .part 与 .meta.json，下次同步直接从已完成的块继续！
/// </summary>
public sealed class SyncTransferManager
{
    public sealed class TransferMeta
    {
        [JsonPropertyName("transfer_key")] public string TransferKey { get; set; } = string.Empty;
        [JsonPropertyName("rel_path")] public string RelPath { get; set; } = string.Empty;
        [JsonPropertyName("total_size")] public long TotalSize { get; set; }
        [JsonPropertyName("mtime_ms")] public long MtimeMs { get; set; }
        [JsonPropertyName("expected_sha256")] public string ExpectedSha256 { get; set; } = string.Empty;
        [JsonPropertyName("chunk_size")] public int ChunkSize { get; set; }
        [JsonPropertyName("total_chunks")] public int TotalChunks { get; set; }
        [JsonPropertyName("completed")] public List<int> Completed { get; set; } = [];
    }

    private sealed class SessionState
    {
        public required object Gate { get; init; }
        public required string PartPath { get; init; }
        public required string MetaPath { get; init; }
        public required TransferMeta Meta { get; init; }
        public required HashSet<int> CompletedSet { get; init; }
        public int DirtyCount;
        public SafeFileHandle? WriteHandle;
    }

    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly object _initLock = new();

    public static string BuildTransferKey(string relPath, string expectedSha256, long totalSize)
    {
        string norm = SafeSyncPaths.NormalizeRelativePath(relPath);
        return FileHasher.ComputeStringSha256($"{norm}\n{expectedSha256}\n{totalSize}")[..20];
    }

    public static int ComputeTotalChunks(long totalSize, int chunkSize) =>
        totalSize <= 0 ? 0 : (int)((totalSize + chunkSize - 1) / chunkSize);

    public static (long Offset, int Length) ComputeChunkRange(long totalSize, int chunkSize, int chunkIndex)
    {
        long offset = (long)chunkIndex * chunkSize;
        long remaining = totalSize - offset;
        int len = (int)Math.Min(chunkSize, Math.Max(0, remaining));
        return (offset, len);
    }

    public static long ComputeCompletedBytes(long totalSize, int chunkSize, IEnumerable<int> completedIndices)
    {
        long bytes = 0;
        foreach (int idx in completedIndices)
        {
            var (_, len) = ComputeChunkRange(totalSize, chunkSize, idx);
            bytes += len;
        }
        return Math.Min(bytes, totalSize);
    }

    public TransferMeta InitOrResumeReceive(
        string rootDir,
        string relPath,
        long totalSize,
        long mtimeMs,
        string expectedSha256,
        int chunkSize)
    {
        string norm = SafeSyncPaths.NormalizeRelativePath(relPath);
        if (totalSize < 0)
            throw new SyncException(SyncProtocol.ErrorBadRequest, "Negative file size");
        if (!SyncProtocol.IsValidSha256(expectedSha256))
            throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid SHA-256");
        chunkSize = Math.Clamp(chunkSize, 64 * 1024, SyncProtocol.MaxChunkBytes);

        string transferKey = BuildTransferKey(norm, expectedSha256, totalSize);
        string sessionId = $"{SafeSyncPaths.NormalizeRoot(rootDir)}\n{transferKey}";
        string tmpDir = SafeSyncPaths.ResolveInternalDir(rootDir, SafeSyncPaths.InternalTempDir);
        Directory.CreateDirectory(tmpDir);

        string partPath = Path.Combine(tmpDir, $"{transferKey}.part");
        string metaPath = Path.Combine(tmpDir, $"{transferKey}.meta.json");

        EnsureFreeDiskSpace(tmpDir, totalSize);

        lock (_initLock)
        {
            if (_sessions.TryGetValue(sessionId, out var existing))
            {
                lock (existing.Gate)
                {
                    if (File.Exists(existing.PartPath))
                    {
                        existing.Meta.Completed = [.. existing.CompletedSet.Order()];
                        return CloneMeta(existing.Meta);
                    }
                    CloseHandle(existing);
                }
                _sessions.TryRemove(sessionId, out _);
            }

            TransferMeta? meta = null;
            var completedSet = new HashSet<int>();
            int totalChunks = ComputeTotalChunks(totalSize, chunkSize);

            if (File.Exists(metaPath) && File.Exists(partPath))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<TransferMeta>(File.ReadAllText(metaPath));
                    var partInfo = new FileInfo(partPath);
                    if (loaded is not null &&
                        loaded.RelPath == norm &&
                        loaded.TotalSize == totalSize &&
                        loaded.ExpectedSha256 == expectedSha256 &&
                        loaded.ChunkSize == chunkSize &&
                        loaded.TotalChunks == totalChunks &&
                        partInfo.Length == totalSize)
                    {
                        meta = loaded;
                        foreach (int idx in loaded.Completed)
                        {
                            if (idx >= 0 && idx < totalChunks)
                                completedSet.Add(idx);
                        }
                    }
                }
                catch
                {
                    meta = null;
                }
            }

            if (meta is null)
            {
                TryDelete(partPath);
                TryDelete(metaPath);
                meta = new TransferMeta
                {
                    TransferKey = transferKey,
                    RelPath = norm,
                    TotalSize = totalSize,
                    MtimeMs = mtimeMs,
                    ExpectedSha256 = expectedSha256,
                    ChunkSize = chunkSize,
                    TotalChunks = totalChunks,
                    Completed = []
                };

                using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096))
                {
                    if (totalSize > 0) fs.SetLength(totalSize);
                }
                PersistMeta(metaPath, meta);
            }
            else
            {
                meta.MtimeMs = mtimeMs;
                meta.Completed = [.. completedSet.Order()];
            }

            var state = new SessionState
            {
                Gate = new object(),
                PartPath = partPath,
                MetaPath = metaPath,
                Meta = meta,
                CompletedSet = completedSet
            };
            _sessions[sessionId] = state;
            return CloneMeta(meta);
        }
    }

    public async Task WriteChunkAsync(
        string rootDir,
        string transferKey,
        int chunkIndex,
        long offset,
        ReadOnlyMemory<byte> data,
        string? expectedChunkSha256,
        CancellationToken ct = default)
    {
        var state = GetSession(rootDir, transferKey);
        var (expectedOffset, expectedLen) = ComputeChunkRange(state.Meta.TotalSize, state.Meta.ChunkSize, chunkIndex);
        if (chunkIndex < 0 || chunkIndex >= state.Meta.TotalChunks || offset != expectedOffset || data.Length != expectedLen)
            throw new SyncException(SyncProtocol.ErrorBadRequest, $"Invalid chunk bounds for index {chunkIndex}");

        if (!string.IsNullOrEmpty(expectedChunkSha256))
        {
            string actualChunkSha = FileHasher.ComputeBytesSha256(data.Span);
            if (!string.Equals(actualChunkSha, expectedChunkSha256, StringComparison.Ordinal))
                throw new SyncException(SyncProtocol.ErrorHashMismatch, SyncProtocol.DescribeError(SyncProtocol.ErrorHashMismatch, null));
        }

        SafeFileHandle handle;
        lock (state.Gate)
        {
            state.WriteHandle ??= File.OpenHandle(
                state.PartPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
            handle = state.WriteHandle;
        }

        await RandomAccess.WriteAsync(handle, data, offset, ct).ConfigureAwait(false);

        bool shouldFlush;
        lock (state.Gate)
        {
            state.CompletedSet.Add(chunkIndex);
            state.DirtyCount++;
            shouldFlush = state.DirtyCount >= 4 || state.CompletedSet.Count == state.Meta.TotalChunks;
            if (shouldFlush)
            {
                state.DirtyCount = 0;
                state.Meta.Completed = [.. state.CompletedSet.Order()];
                PersistMeta(state.MetaPath, state.Meta);
            }
        }
    }

    /// <summary>取消或异常退出前强制把当前已完成分块位图落盘，保留 .part 与 .meta.json 供续传。</summary>
    public void FlushSessionMeta(string rootDir, string transferKey)
    {
        string sessionId = $"{SafeSyncPaths.NormalizeRoot(rootDir)}\n{transferKey}";
        if (!_sessions.TryGetValue(sessionId, out var state)) return;
        lock (state.Gate)
        {
            state.DirtyCount = 0;
            state.Meta.Completed = [.. state.CompletedSet.Order()];
            PersistMeta(state.MetaPath, state.Meta);
            CloseHandle(state);
        }
    }

    public async Task<string?> CommitReceiveAsync(
        string rootDir,
        string transferKey,
        bool backupExisting,
        string sessionTag,
        CancellationToken ct = default)
    {
        string sessionId = $"{SafeSyncPaths.NormalizeRoot(rootDir)}\n{transferKey}";
        var state = GetSession(rootDir, transferKey);

        TransferMeta metaSnapshot;
        string partPath;
        string metaPath;
        lock (state.Gate)
        {
            if (state.CompletedSet.Count != state.Meta.TotalChunks)
                throw new SyncException(SyncProtocol.ErrorBadRequest,
                    $"Incomplete chunks: {state.CompletedSet.Count}/{state.Meta.TotalChunks}");

            state.Meta.Completed = [.. state.CompletedSet.Order()];
            PersistMeta(state.MetaPath, state.Meta);
            CloseHandle(state);
            metaSnapshot = CloneMeta(state.Meta);
            partPath = state.PartPath;
            metaPath = state.MetaPath;
        }

        string actualSha = await FileHasher.ComputeSha256Async(partPath, ct).ConfigureAwait(false);
        if (!string.Equals(actualSha, metaSnapshot.ExpectedSha256, StringComparison.Ordinal))
        {
            _sessions.TryRemove(sessionId, out _);
            TryDelete(partPath);
            TryDelete(metaPath);
            throw new SyncException(SyncProtocol.ErrorHashMismatch,
                Tr("完整文件 SHA-256 校验失败，已清理损坏临时文件", "Full-file SHA-256 verification failed; corrupt temp file removed"));
        }

        string destPath = SafeSyncPaths.ResolveSafePath(rootDir, metaSnapshot.RelPath);
        string? backupPath = null;
        if (backupExisting && File.Exists(destPath))
        {
            backupPath = await SafeSyncPaths.BackupFileAsync(rootDir, metaSnapshot.RelPath, sessionTag, move: false, ct).ConfigureAwait(false);
        }

        string? parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        File.Move(partPath, destPath, overwrite: true);
        if (metaSnapshot.MtimeMs > 0)
        {
            try { File.SetLastWriteTimeUtc(destPath, DateTimeOffset.FromUnixTimeMilliseconds(metaSnapshot.MtimeMs).UtcDateTime); }
            catch { }
        }

        TryDelete(metaPath);
        try
        {
            string? tmpDir = Path.GetDirectoryName(partPath);
            if (!string.IsNullOrEmpty(tmpDir) && Directory.Exists(tmpDir) && !Directory.EnumerateFileSystemEntries(tmpDir).Any())
                Directory.Delete(tmpDir);
        }
        catch { }
        _sessions.TryRemove(sessionId, out _);
        return backupPath;
    }

    public void DisposeAllHandles()
    {
        foreach (var kv in _sessions)
        {
            lock (kv.Value.Gate)
            {
                try
                {
                    if (kv.Value.DirtyCount > 0 && File.Exists(kv.Value.PartPath))
                    {
                        kv.Value.Meta.Completed = [.. kv.Value.CompletedSet.Order()];
                        PersistMeta(kv.Value.MetaPath, kv.Value.Meta);
                    }
                }
                catch { }
                CloseHandle(kv.Value);
            }
        }
        _sessions.Clear();
    }

    private SessionState GetSession(string rootDir, string transferKey)
    {
        string sessionId = $"{SafeSyncPaths.NormalizeRoot(rootDir)}\n{transferKey}";
        if (_sessions.TryGetValue(sessionId, out var state)) return state;
        throw new SyncException(SyncProtocol.ErrorBadRequest, $"Unknown transfer session: {transferKey}");
    }

    private static void CloseHandle(SessionState state)
    {
        if (state.WriteHandle is { } h)
        {
            state.WriteHandle = null;
            try { h.Dispose(); } catch { }
        }
    }

    private static TransferMeta CloneMeta(TransferMeta m) => new()
    {
        TransferKey = m.TransferKey,
        RelPath = m.RelPath,
        TotalSize = m.TotalSize,
        MtimeMs = m.MtimeMs,
        ExpectedSha256 = m.ExpectedSha256,
        ChunkSize = m.ChunkSize,
        TotalChunks = m.TotalChunks,
        Completed = [.. m.Completed]
    };

    private static void PersistMeta(string metaPath, TransferMeta meta)
    {
        string tmp = metaPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(meta));
        File.Move(tmp, metaPath, overwrite: true);
    }

    private static void EnsureFreeDiskSpace(string dir, long neededBytes)
    {
        if (neededBytes <= 0) return;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < neededBytes + 16L * 1024 * 1024)
            {
                throw new SyncException(SyncProtocol.ErrorIo,
                    Tr("目标磁盘剩余空间不足", "Insufficient disk space on target drive"));
            }
        }
        catch (SyncException) { throw; }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
