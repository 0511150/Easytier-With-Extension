namespace FileSyncPlugin.Engine;

/// <summary>同步目标抽象（支持 EasyTier 节点、局域网/广域网直连节点、本地文件夹）。</summary>
public interface ISyncTarget
{
    string DisplayLabel { get; }
    string StableKey { get; }

    Task<(string RemoteName, string FolderLabel, int FileCount)> PingAsync(CancellationToken ct);

    Task<List<FileEntry>> ScanAsync(SyncFilter filter, CancellationToken ct);

    Task<Dictionary<string, string>> HashBatchAsync(IReadOnlyList<string> relPaths, CancellationToken ct);

    Task<(string Sha256, long ResumedBytes)> DownloadFileAsync(
        FileEntry remoteFile,
        string localRoot,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct);

    Task<(string Sha256, long ResumedBytes)> UploadFileAsync(
        FileEntry localFile,
        string localRoot,
        int concurrency,
        int chunkSizeBytes,
        bool backupExisting,
        string sessionTag,
        Action<TransferProgress>? progress,
        CancellationToken ct);

    Task<string?> DeleteFileAsync(string relPath, string sessionTag, CancellationToken ct);
}
