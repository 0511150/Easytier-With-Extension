using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace FileSyncPlugin.Engine;

/// <summary>
/// 本地双文件夹同步目标实现：与远端模式共享相同的分段断点续传、SHA-256 校验、
/// 父子目录拦截与安全备份逻辑。
/// </summary>
public sealed class LocalFolderSyncTarget(
    string targetRoot,
    HashCache hashCache,
    SyncTransferManager transfers) : ISyncTarget
{
    private readonly string _targetRoot = SafeSyncPaths.NormalizeRoot(targetRoot);

    public string DisplayLabel => Path.GetFileName(_targetRoot) is { Length: > 0 } name ? name : _targetRoot;
    public string StableKey => $"local:{(OperatingSystem.IsWindows() ? _targetRoot.ToLowerInvariant() : _targetRoot)}";

    public Task<(string RemoteName, string FolderLabel, int FileCount)> PingAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_targetRoot))
            throw new SyncException(SyncProtocol.ErrorNotFound, $"Local target folder not found: {_targetRoot}");
        int count = Directory.EnumerateFiles(_targetRoot).Count();
        return Task.FromResult((Environment.MachineName, _targetRoot, count));
    }

    public Task<List<FileEntry>> ScanAsync(SyncFilter filter, CancellationToken ct) =>
        FileHasher.ScanDirectoryAsync(_targetRoot, filter, hashCache, eagerHash: false, ct);

    public async Task<Dictionary<string, string>> HashBatchAsync(IReadOnlyList<string> relPaths, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rel in relPaths)
        {
            ct.ThrowIfCancellationRequested();
            string full = SafeSyncPaths.ResolveSafePath(_targetRoot, rel);
            if (!File.Exists(full)) continue;
            try
            {
                result[rel] = await hashCache.GetOrComputeAsync(full, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return result;
    }

    public async Task<(string Sha256, long ResumedBytes)> DownloadFileAsync(
        FileEntry remoteFile,
        string localRoot,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct)
    {
        SafeSyncPaths.ValidateFolderPair(localRoot, _targetRoot);
        return await CopySegmentedAsync(
            sourceRoot: _targetRoot,
            destRoot: localRoot,
            file: remoteFile,
            concurrency: concurrency,
            chunkSizeBytes: chunkSizeBytes,
            backupExisting: backupExisting,
            sessionTag: sessionTag,
            progress: progress,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<(string Sha256, long ResumedBytes)> UploadFileAsync(
        FileEntry localFile,
        string localRoot,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct)
    {
        SafeSyncPaths.ValidateFolderPair(localRoot, _targetRoot);
        return await CopySegmentedAsync(
            sourceRoot: localRoot,
            destRoot: _targetRoot,
            file: localFile,
            concurrency: concurrency,
            chunkSizeBytes: chunkSizeBytes,
            backupExisting: backupExisting,
            sessionTag: sessionTag,
            progress: progress,
            ct: ct).ConfigureAwait(false);
    }

    public Task<string?> DeleteFileAsync(string relPath, string sessionTag, CancellationToken ct) =>
        SafeSyncPaths.BackupFileAsync(_targetRoot, relPath, sessionTag, move: true, ct);

    private async Task<(string Sha256, long ResumedBytes)> CopySegmentedAsync(
        string sourceRoot,
        string destRoot,
        FileEntry file,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct)
    {
        string srcPath = SafeSyncPaths.ResolveSafePath(sourceRoot, file.RelPath);
        if (!File.Exists(srcPath))
            throw new SyncException(SyncProtocol.ErrorNotFound, $"Source file missing: {file.RelPath}");

        var fi = new FileInfo(srcPath);
        long size = fi.Length;
        long mtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        string expectedSha = !string.IsNullOrEmpty(file.Sha256)
            ? file.Sha256
            : await hashCache.GetOrComputeAsync(srcPath, ct).ConfigureAwait(false);

        int effectiveChunk = Math.Clamp(chunkSizeBytes, 64 * 1024, SyncProtocol.MaxChunkBytes);
        var meta = transfers.InitOrResumeReceive(destRoot, file.RelPath, size, mtimeMs, expectedSha, effectiveChunk);
        var completed = new HashSet<int>(meta.Completed);
        long resumedBytes = SyncTransferManager.ComputeCompletedBytes(size, effectiveChunk, completed);
        long transferred = resumedBytes;

        var missing = new ConcurrentQueue<int>();
        for (int i = 0; i < meta.TotalChunks; i++)
        {
            if (!completed.Contains(i)) missing.Enqueue(i);
        }

        progress?.Invoke(new TransferProgress(file.RelPath, transferred, size, resumedBytes, 0, meta.TotalChunks));

        if (!missing.IsEmpty)
        {
            int workers = size >= SyncProtocol.ParallelThresholdBytes
                ? Math.Clamp(concurrency, 1, Math.Min(8, missing.Count))
                : 1;
            int activeWorkers = 0;

            using SafeFileHandle srcHandle = File.OpenHandle(
                srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                FileOptions.Asynchronous | FileOptions.RandomAccess);

            try
            {
                var tasks = Enumerable.Range(0, workers).Select(async _ =>
                {
                    var buffer = new byte[effectiveChunk];
                    while (missing.TryDequeue(out int chunkIdx))
                    {
                        ct.ThrowIfCancellationRequested();
                        int active = Interlocked.Increment(ref activeWorkers);
                        try
                        {
                            var (offset, len) = SyncTransferManager.ComputeChunkRange(size, effectiveChunk, chunkIdx);
                            var mem = buffer.AsMemory(0, len);
                            int got = 0;
                            while (got < len)
                            {
                                int n = await RandomAccess.ReadAsync(srcHandle, mem[got..], offset + got, ct).ConfigureAwait(false);
                                if (n == 0) throw new EndOfStreamException($"Unexpected EOF reading {file.RelPath}");
                                got += n;
                            }
                            string chunkSha = FileHasher.ComputeBytesSha256(mem.Span);
                            await transfers.WriteChunkAsync(destRoot, meta.TransferKey, chunkIdx, offset, mem, chunkSha, ct).ConfigureAwait(false);
                            long cur = Interlocked.Add(ref transferred, len);
                            progress?.Invoke(new TransferProgress(file.RelPath, Math.Min(cur, size), size, resumedBytes, active, meta.TotalChunks));
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activeWorkers);
                        }
                    }
                });
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                transfers.FlushSessionMeta(destRoot, meta.TransferKey);
                throw;
            }
        }

        await transfers.CommitReceiveAsync(destRoot, meta.TransferKey, backupExisting, sessionTag, ct).ConfigureAwait(false);
        string destPath = SafeSyncPaths.ResolveSafePath(destRoot, file.RelPath);
        hashCache.Set(destPath, size, mtimeMs, expectedSha);
        progress?.Invoke(new TransferProgress(file.RelPath, size, size, resumedBytes, 0, meta.TotalChunks));
        return (expectedSha, resumedBytes);
    }
}
