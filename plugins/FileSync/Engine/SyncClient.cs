using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using EasyTierExt.PluginKit;
using Microsoft.Win32.SafeHandles;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

/// <summary>远端连接地址（EasyTier 网关地址或局域网/广域网直连 IP:端口）。</summary>
public sealed record SyncPeerAddress(IPAddress Address, int Port, IPAddress? LocalAddress, string? GatewayService = null);

/// <summary>
/// 远端同步目标客户端：
/// 支持 EasyTier 统一端口 65000 网关与直连 TCP（局域网/广域网），
/// 支持 HMAC-SHA256 鉴权、多地址故障转移、上传与下载双向多路分段并行传输与断点续传。
/// </summary>
public sealed class RemotePeerSyncTarget(
    string displayLabel,
    string stableKey,
    IReadOnlyList<SyncPeerAddress> addresses,
    string myDeviceId,
    string myDeviceName,
    HashCache hashCache,
    SyncTransferManager transfers) : ISyncTarget
{
    public string DisplayLabel => displayLabel;
    public string StableKey => stableKey;

    public async Task<(string RemoteName, string FolderLabel, int FileCount)> PingAsync(CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage { Type = SyncProtocol.TypePing }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypePong)
            throw new SyncException(null, Tr("对方响应异常", "Unexpected remote response"));
        return (
            reply.DeviceName ?? displayLabel,
            reply.FolderName ?? string.Empty,
            reply.FileCount ?? 0);
    }

    public async Task<List<FileEntry>> ScanAsync(SyncFilter filter, CancellationToken ct) =>
        await ScanWithRulesAsync(string.Empty, string.Empty, filter, ct).ConfigureAwait(false);

    public async Task<List<FileEntry>> ScanWithRulesAsync(string ignoreRules, string includeRules, SyncFilter localFilter, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeScan,
            IgnoreRules = ignoreRules,
            IncludeRules = includeRules
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFiles)
            throw new SyncException(null, Tr("对方文件列表响应无效", "Invalid remote scan response"));

        return (reply.Files ?? [])
            .Where(f => SafeSyncPaths.TryNormalizeRelativePath(f.RelPath, out _) && f.Size >= 0 && localFilter.ShouldInclude(f.RelPath))
            .Select(f => f with { RelPath = SafeSyncPaths.NormalizeRelativePath(f.RelPath) })
            .GroupBy(f => f.RelPath, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
    }

    public Task<Dictionary<string, string>> HashBatchAsync(IReadOnlyList<string> relPaths, CancellationToken ct) =>
        HashBatchAsync(relPaths, remoteBaseDir: null, ct);

    public async Task<Dictionary<string, string>> HashBatchAsync(IReadOnlyList<string> relPaths, string? remoteBaseDir, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (relPaths.Count == 0) return result;

        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        // 分批请求，避免单帧过大
        for (int i = 0; i < relPaths.Count; i += 200)
        {
            ct.ThrowIfCancellationRequested();
            var batch = relPaths.Skip(i).Take(200).ToList();
            await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
            {
                Type = SyncProtocol.TypeHashBatch,
                BaseDir = remoteBaseDir,
                Paths = batch
            }, ct).ConfigureAwait(false);
            var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
            if (reply.Type != SyncProtocol.TypeHashes)
                throw new SyncException(null, Tr("对方哈希响应无效", "Invalid remote hash response"));
            if (reply.Hashes is not null)
            {
                foreach (var kv in reply.Hashes)
                {
                    if (SyncProtocol.IsValidSha256(kv.Value))
                        result[kv.Key] = kv.Value;
                }
            }
        }
        return result;
    }

    public async Task<(string DefaultPath, List<FsRootEntry> Roots)> FsRootsAsync(CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage { Type = SyncProtocol.TypeFsRoots }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFsRootsOk)
            throw new SyncException(null, Tr("获取对方常用目录失败", "Failed to fetch remote roots"));
        return (reply.DefaultPath ?? string.Empty, reply.FsRoots ?? []);
    }

    public async Task<FsListResult> FsListAsync(string? path, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeFsList,
            FsPath = path
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFsListOk)
            throw new SyncException(null, Tr("读取对方目录失败", "Failed to list remote directory"));
        return new FsListResult(reply.FsPath ?? string.Empty, reply.ParentPath, reply.FsEntries ?? []);
    }

    public async Task<string> FsMkdirAsync(string parentPath, string folderName, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeFsMkdir,
            FsPath = parentPath,
            FolderName = folderName
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFsMkdirOk)
            throw new SyncException(null, Tr("创建对方文件夹失败", "Failed to create remote folder"));
        return reply.FsPath ?? LocalFileBrowser.JoinRemotePath(parentPath, folderName);
    }

    public async Task<(string Name, string FullPath)> FsCreateUniqueFolderAsync(string parentPath, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeFsMkdir,
            FsPath = parentPath,
            FolderName = "*"
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFsMkdirOk)
            throw new SyncException(null, Tr("创建对方文件夹失败", "Failed to create remote folder"));
        string name = reply.FolderName ?? Path.GetFileName(reply.FsPath ?? string.Empty);
        return (name, reply.FsPath ?? LocalFileBrowser.JoinRemotePath(parentPath, name));
    }

    public async Task FsRenameAsync(string parentPath, string oldName, string newName, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeFsRename,
            FsPath = parentPath,
            FolderName = oldName,
            NewName = newName
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFsRenameOk)
            throw new SyncException(null, Tr("重命名失败", "Failed to rename item"));
    }

    public async Task FsDeleteAsync(string parentPath, string name, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeFsDelete,
            FsPath = parentPath,
            FolderName = name
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFsDeleteOk)
            throw new SyncException(null, Tr("删除失败", "Failed to delete item"));
    }

    public async Task<FsWalkResult> FsWalkAsync(string itemPath, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeFsWalk,
            FsPath = itemPath
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeFsWalkOk)
            throw new SyncException(null, Tr("扫描对方文件失败", "Failed to scan remote files"));
        return new FsWalkResult(reply.FsPath ?? itemPath, reply.IsDir == true, reply.Files ?? [], reply.Paths ?? []);
    }

    public Task<(string Sha256, long ResumedBytes)> DownloadFileAsync(
        FileEntry remoteFile,
        string localRoot,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct) =>
        DownloadFileCoreAsync(remoteFile, localRoot, remoteBaseDir: null, concurrency, chunkSizeBytes, backupExisting, sessionTag, progress, ct);

    public Task<(string Sha256, long ResumedBytes)> DownloadFileFromBaseAsync(
        FileEntry remoteFile,
        string localRoot,
        string remoteBaseDir,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct) =>
        DownloadFileCoreAsync(remoteFile, localRoot, remoteBaseDir, concurrency, chunkSizeBytes, backupExisting, sessionTag, progress, ct);

    private async Task<(string Sha256, long ResumedBytes)> DownloadFileCoreAsync(
        FileEntry remoteFile,
        string localRoot,
        string? remoteBaseDir,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct)
    {
        string expectedSha = remoteFile.Sha256 ?? string.Empty;
        if (!SyncProtocol.IsValidSha256(expectedSha))
        {
            var hashes = await HashBatchAsync([remoteFile.RelPath], remoteBaseDir, ct).ConfigureAwait(false);
            if (!hashes.TryGetValue(remoteFile.RelPath, out expectedSha!) || !SyncProtocol.IsValidSha256(expectedSha))
                throw new SyncException(SyncProtocol.ErrorNotFound, SyncProtocol.DescribeError(SyncProtocol.ErrorNotFound, null));
        }

        int effectiveChunk = Math.Clamp(chunkSizeBytes, 64 * 1024, SyncProtocol.MaxChunkBytes);
        long totalSize = remoteFile.Size;
        var meta = transfers.InitOrResumeReceive(localRoot, remoteFile.RelPath, totalSize, remoteFile.MtimeMs, expectedSha, effectiveChunk);
        var completed = new HashSet<int>(meta.Completed);
        long resumedBytes = SyncTransferManager.ComputeCompletedBytes(totalSize, effectiveChunk, completed);
        long transferred = resumedBytes;

        var missing = new ConcurrentQueue<int>();
        for (int i = 0; i < meta.TotalChunks; i++)
        {
            if (!completed.Contains(i)) missing.Enqueue(i);
        }

        progress?.Invoke(new TransferProgress(remoteFile.RelPath, transferred, totalSize, resumedBytes, 0, meta.TotalChunks));

        if (!missing.IsEmpty)
        {
            int workers = totalSize >= SyncProtocol.ParallelThresholdBytes
                ? Math.Clamp(concurrency, 1, Math.Min(16, missing.Count))
                : 1;
            int activeWorkers = 0;

            try
            {
                var tasks = Enumerable.Range(0, workers).Select(async _ =>
                {
                    AuthConnection? conn = null;
                    var chunkBuf = new byte[effectiveChunk];
                    try
                    {
                        while (missing.TryDequeue(out int chunkIdx))
                        {
                            ct.ThrowIfCancellationRequested();
                            int active = Interlocked.Increment(ref activeWorkers);
                            try
                            {
                                var (offset, expectedLen) = SyncTransferManager.ComputeChunkRange(totalSize, effectiveChunk, chunkIdx);
                                int retries = 0;
                                while (true)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    try
                                    {
                                        conn ??= await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
                                        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                        chunkCts.CancelAfter(SyncProtocol.ChunkIdleTimeoutMs);

                                        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
                                        {
                                            Type = SyncProtocol.TypeGetChunk,
                                            BaseDir = remoteBaseDir,
                                            RelPath = remoteFile.RelPath,
                                            Sha256 = expectedSha,
                                            Offset = offset,
                                            ChunkLen = expectedLen
                                        }, chunkCts.Token).ConfigureAwait(false);

                                        var reply = await ReadCheckedAsync(conn.Stream, chunkCts.Token).ConfigureAwait(false);
                                        if (reply.Type != SyncProtocol.TypeChunk || reply.ChunkLen != expectedLen)
                                            throw new SyncException(SyncProtocol.ErrorChanged, SyncProtocol.DescribeError(SyncProtocol.ErrorChanged, null));

                                        var mem = chunkBuf.AsMemory(0, expectedLen);
                                        await SyncProtocol.ReadExactlyAsync(conn.Stream, mem, chunkCts.Token).ConfigureAwait(false);
                                        await transfers.WriteChunkAsync(localRoot, meta.TransferKey, chunkIdx, offset, mem, reply.ChunkSha256, ct).ConfigureAwait(false);

                                        long cur = Interlocked.Add(ref transferred, expectedLen);
                                        progress?.Invoke(new TransferProgress(remoteFile.RelPath, Math.Min(cur, totalSize), totalSize, resumedBytes, active, meta.TotalChunks));
                                        break;
                                    }
                                    catch (SyncException ex) when (ex.Code is not null && ex.Code != SyncProtocol.ErrorHashMismatch)
                                    {
                                        throw;
                                    }
                                    catch (Exception) when (!ct.IsCancellationRequested && retries < SyncProtocol.MaxAutoRetries)
                                    {
                                        if (conn is not null) { await conn.DisposeAsync().ConfigureAwait(false); conn = null; }
                                        retries++;
                                        await Task.Delay(250 * (1 << Math.Clamp(retries - 1, 0, 2)), ct).ConfigureAwait(false);
                                    }
                                }
                            }
                            finally
                            {
                                Interlocked.Decrement(ref activeWorkers);
                            }
                        }
                    }
                    finally
                    {
                        if (conn is not null) await conn.DisposeAsync().ConfigureAwait(false);
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                transfers.FlushSessionMeta(localRoot, meta.TransferKey);
                throw;
            }
        }

        await transfers.CommitReceiveAsync(localRoot, meta.TransferKey, backupExisting, sessionTag, ct).ConfigureAwait(false);
        string destPath = SafeSyncPaths.ResolveSafePath(localRoot, remoteFile.RelPath);
        hashCache.Set(destPath, totalSize, remoteFile.MtimeMs, expectedSha);
        progress?.Invoke(new TransferProgress(remoteFile.RelPath, totalSize, totalSize, resumedBytes, 0, meta.TotalChunks));
        return (expectedSha, resumedBytes);
    }

    public Task<(string Sha256, long ResumedBytes)> UploadFileAsync(
        FileEntry localFile,
        string localRoot,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct) =>
        UploadFileCoreAsync(localFile, localRoot, remoteBaseDir: null, concurrency, chunkSizeBytes, backupExisting, sessionTag, progress, ct);

    public Task<(string Sha256, long ResumedBytes)> UploadFileToBaseAsync(
        FileEntry localFile,
        string localRoot,
        string remoteBaseDir,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct) =>
        UploadFileCoreAsync(localFile, localRoot, remoteBaseDir, concurrency, chunkSizeBytes, backupExisting, sessionTag, progress, ct);

    private async Task<(string Sha256, long ResumedBytes)> UploadFileCoreAsync(
        FileEntry localFile,
        string localRoot,
        string? remoteBaseDir,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct)
    {
        string srcPath = SafeSyncPaths.ResolveSafePath(localRoot, localFile.RelPath);
        if (!File.Exists(srcPath))
            throw new SyncException(SyncProtocol.ErrorNotFound, $"Local file missing: {localFile.RelPath}");

        var fi = new FileInfo(srcPath);
        long totalSize = fi.Length;
        long mtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        string expectedSha = !string.IsNullOrEmpty(localFile.Sha256)
            ? localFile.Sha256
            : await hashCache.GetOrComputeAsync(srcPath, ct).ConfigureAwait(false);

        int effectiveChunk = Math.Clamp(chunkSizeBytes, 64 * 1024, SyncProtocol.MaxChunkBytes);
        string transferKey;
        int totalChunks;
        HashSet<int> completed;

        await using (var initConn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false))
        {
            await SyncProtocol.WriteFrameAsync(initConn.Stream, new SyncMessage
            {
                Type = SyncProtocol.TypePutInit,
                BaseDir = remoteBaseDir,
                RelPath = localFile.RelPath,
                Size = totalSize,
                MtimeMs = mtimeMs,
                Sha256 = expectedSha,
                ChunkSize = effectiveChunk
            }, ct).ConfigureAwait(false);

            var initReply = await ReadCheckedAsync(initConn.Stream, ct).ConfigureAwait(false);
            if (initReply.Type != SyncProtocol.TypePutInitOk || string.IsNullOrEmpty(initReply.TransferKey))
                throw new SyncException(null, Tr("初始化断点续传上传会话失败", "Failed to initialize resumable upload session"));

            transferKey = initReply.TransferKey!;
            totalChunks = initReply.TotalChunks ?? SyncTransferManager.ComputeTotalChunks(totalSize, effectiveChunk);
            completed = new HashSet<int>(initReply.CompletedChunks ?? []);
        }

        long resumedBytes = SyncTransferManager.ComputeCompletedBytes(totalSize, effectiveChunk, completed);
        long transferred = resumedBytes;

        var missing = new ConcurrentQueue<int>();
        for (int i = 0; i < totalChunks; i++)
        {
            if (!completed.Contains(i)) missing.Enqueue(i);
        }

        progress?.Invoke(new TransferProgress(localFile.RelPath, transferred, totalSize, resumedBytes, 0, totalChunks));

        if (!missing.IsEmpty)
        {
            int workers = totalSize >= SyncProtocol.ParallelThresholdBytes
                ? Math.Clamp(concurrency, 1, Math.Min(16, missing.Count))
                : 1;
            int activeWorkers = 0;

            using SafeFileHandle srcHandle = File.OpenHandle(
                srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                FileOptions.Asynchronous | FileOptions.RandomAccess);

            var tasks = Enumerable.Range(0, workers).Select(async _ =>
            {
                AuthConnection? conn = null;
                var chunkBuf = new byte[effectiveChunk];
                try
                {
                    while (missing.TryDequeue(out int chunkIdx))
                    {
                        ct.ThrowIfCancellationRequested();
                        int active = Interlocked.Increment(ref activeWorkers);
                        try
                        {
                            var (offset, len) = SyncTransferManager.ComputeChunkRange(totalSize, effectiveChunk, chunkIdx);
                            var mem = chunkBuf.AsMemory(0, len);
                            int got = 0;
                            while (got < len)
                            {
                                int n = await RandomAccess.ReadAsync(srcHandle, mem[got..], offset + got, ct).ConfigureAwait(false);
                                if (n == 0) throw new EndOfStreamException($"Unexpected EOF reading {localFile.RelPath}");
                                got += n;
                            }
                            string chunkSha = FileHasher.ComputeBytesSha256(mem.Span);

                            int retries = 0;
                            while (true)
                            {
                                ct.ThrowIfCancellationRequested();
                                try
                                {
                                    conn ??= await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
                                    using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    chunkCts.CancelAfter(SyncProtocol.ChunkIdleTimeoutMs);

                                    await SyncProtocol.WriteFrameWithPayloadAsync(conn.Stream, new SyncMessage
                                    {
                                        Type = SyncProtocol.TypePutChunk,
                                        BaseDir = remoteBaseDir,
                                        RelPath = localFile.RelPath,
                                        TransferKey = transferKey,
                                        ChunkIndex = chunkIdx,
                                        Offset = offset,
                                        ChunkSha256 = chunkSha
                                    }, mem, chunkCts.Token).ConfigureAwait(false);

                                    var reply = await ReadCheckedAsync(conn.Stream, chunkCts.Token).ConfigureAwait(false);
                                    if (reply.Type != SyncProtocol.TypePutChunkOk)
                                        throw new SyncException(null, Tr("对方未确认数据块写入", "Remote did not acknowledge chunk"));

                                    long cur = Interlocked.Add(ref transferred, len);
                                    progress?.Invoke(new TransferProgress(localFile.RelPath, Math.Min(cur, totalSize), totalSize, resumedBytes, active, totalChunks));
                                    break;
                                }
                                catch (SyncException ex) when (ex.Code is not null && ex.Code != SyncProtocol.ErrorHashMismatch)
                                {
                                    throw;
                                }
                                catch (Exception) when (!ct.IsCancellationRequested && retries < SyncProtocol.MaxAutoRetries)
                                {
                                    if (conn is not null) { await conn.DisposeAsync().ConfigureAwait(false); conn = null; }
                                    retries++;
                                    await Task.Delay(250 * (1 << Math.Clamp(retries - 1, 0, 2)), ct).ConfigureAwait(false);
                                }
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activeWorkers);
                        }
                    }
                }
                finally
                {
                    if (conn is not null) await conn.DisposeAsync().ConfigureAwait(false);
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        await using (var commitConn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false))
        {
            await SyncProtocol.WriteFrameAsync(commitConn.Stream, new SyncMessage
            {
                Type = SyncProtocol.TypePutCommit,
                BaseDir = remoteBaseDir,
                RelPath = localFile.RelPath,
                TransferKey = transferKey,
                BackupExisting = backupExisting,
                SessionTag = sessionTag
            }, ct).ConfigureAwait(false);

            var reply = await ReadCheckedAsync(commitConn.Stream, ct).ConfigureAwait(false);
            if (reply.Type != SyncProtocol.TypePutCommitOk)
                throw new SyncException(null, Tr("对方提交文件校验失败", "Remote failed to commit uploaded file"));
        }

        progress?.Invoke(new TransferProgress(localFile.RelPath, totalSize, totalSize, resumedBytes, 0, totalChunks));
        return (expectedSha, resumedBytes);
    }

    public async Task<string?> DeleteFileAsync(string relPath, string sessionTag, CancellationToken ct)
    {
        await using var conn = await OpenAuthenticatedAsync(ct).ConfigureAwait(false);
        await SyncProtocol.WriteFrameAsync(conn.Stream, new SyncMessage
        {
            Type = SyncProtocol.TypeDelete,
            RelPath = relPath,
            SessionTag = sessionTag
        }, ct).ConfigureAwait(false);
        var reply = await ReadCheckedAsync(conn.Stream, ct).ConfigureAwait(false);
        if (reply.Type != SyncProtocol.TypeDeleteOk)
            throw new SyncException(null, Tr("对方删除文件失败", "Remote failed to delete file"));
        return reply.BackupPath;
    }

    private async Task<AuthConnection> OpenAuthenticatedAsync(CancellationToken ct)
    {
        if (addresses.Count == 0)
            throw new SyncException(null, Tr("目标没有可用的连接地址", "No reachable address for target"));

        Exception? lastError = null;
        foreach (var addr in addresses)
        {
            Socket? socket = null;
            try
            {
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hs.CancelAfter(SyncProtocol.ConnectTimeoutMs + SyncProtocol.HandshakeTimeoutMs);

                socket = await PortGatewayClient.ConnectAsync(
                    new IPEndPoint(addr.Address, addr.Port),
                    addr.GatewayService,
                    addr.LocalAddress,
                    hs.Token).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                socket = null;

                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeHello,
                    Magic = SyncProtocol.Magic,
                    V = SyncProtocol.Version,
                    DeviceId = myDeviceId,
                    DeviceName = myDeviceName,
                    Caps = ["chunk_parallel", "resume_bitmap", "fs_browse"]
                }, hs.Token).ConfigureAwait(false);

                var authOk = await ReadCheckedAsync(stream, hs.Token).ConfigureAwait(false);
                if (authOk.Type != SyncProtocol.TypeAuthOk)
                    throw new SyncException(SyncProtocol.ErrorUntrusted, SyncProtocol.DescribeError(SyncProtocol.ErrorUntrusted, null));

                return new AuthConnection(stream);
            }
            catch (SyncException ex) when (ex.Code is SyncProtocol.ErrorUntrusted or SyncProtocol.ErrorVersion)
            {
                socket?.Dispose();
                throw;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                socket?.Dispose();
                lastError = ex;
            }
        }

        throw lastError is SyncException se
            ? se
            : new SyncException(null, Tr($"无法连接对方：{lastError?.Message}", $"Can't connect to remote: {lastError?.Message}"));
    }

    private static async Task<SyncMessage> ReadCheckedAsync(Stream stream, CancellationToken ct)
    {
        var msg = await SyncProtocol.ReadFrameAsync(stream, SyncProtocol.MaxFrameBytes, ct).ConfigureAwait(false)
            ?? throw new SyncException(null, Tr("对方关闭了连接", "Remote closed the connection"));
        if (msg.Type == SyncProtocol.TypeError)
            throw new SyncException(msg.Code, SyncProtocol.DescribeError(msg.Code, msg.Message));
        return msg;
    }

    private sealed class AuthConnection(NetworkStream stream) : IAsyncDisposable
    {
        public NetworkStream Stream { get; } = stream;

        public ValueTask DisposeAsync()
        {
            try { Stream.Dispose(); } catch { }
            return ValueTask.CompletedTask;
        }
    }
}
