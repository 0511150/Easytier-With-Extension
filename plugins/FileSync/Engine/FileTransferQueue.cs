using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

public enum DirectTransferDirection
{
    Upload,
    Download
}

public enum DirectTransferStatus
{
    Queued,
    Running,
    Paused,
    Done,
    Failed,
    Cancelled
}

public sealed record DirectTransferSnapshot(
    string Id,
    DirectTransferDirection Direction,
    string PeerId,
    string PeerName,
    string Name,
    bool IsDir,
    string SourcePath,
    string DestDir,
    string DestPath,
    DirectTransferStatus Status,
    long TotalBytes,
    long TransferredBytes,
    int TotalFiles,
    int CompletedFiles,
    double SpeedBytesPerSec,
    string? Error);

/// <summary>
/// 双栏文件传输队列：
/// 支持单文件与整文件夹上传/下载、暂停/继续（保留分段位图与已完成文件）、取消与清除完结项。
/// </summary>
public sealed class FileTransferQueue
{
    private sealed class Job
    {
        public required string Id { get; init; }
        public required DirectTransferDirection Direction { get; init; }
        public required string PeerId { get; init; }
        public required string PeerName { get; init; }
        public required IReadOnlyList<SyncPeerAddress> Addresses { get; init; }
        public required string MyDeviceId { get; init; }
        public required string MyDeviceName { get; init; }
        public required string Name { get; init; }
        public required bool IsDir { get; init; }
        public required string SourcePath { get; init; }
        public required string DestDir { get; init; }
        public required string DestPath { get; init; }

        public DirectTransferStatus Status = DirectTransferStatus.Queued;
        public long TotalBytes;
        public long TransferredBytes;
        public long CompletedFilesBytes;
        public int TotalFiles;
        public int CompletedFiles;
        public double SpeedBytesPerSec;
        public string? Error;

        public readonly HashSet<string> CompletedRelPaths = new(StringComparer.Ordinal);
        public CancellationTokenSource? Cts;
        public bool PauseRequested;
    }

    private readonly HashCache _hashCache;
    private readonly SyncTransferManager _transfers;
    private readonly SyncLogStore _logs;
    private readonly object _lock = new();
    private readonly List<Job> _jobs = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _workerTask;

    public event Action? Changed;
    public event Action<DirectTransferDirection, string, string>? JobCompleted;

    public FileTransferQueue(HashCache hashCache, SyncTransferManager transfers, SyncLogStore logs)
    {
        _hashCache = hashCache;
        _transfers = transfers;
        _logs = logs;
        _workerTask = Task.Run(WorkerLoopAsync);
    }

    public bool HasActive
    {
        get
        {
            lock (_lock)
                return _jobs.Any(j => j.Status is DirectTransferStatus.Running or DirectTransferStatus.Queued);
        }
    }

    public string Enqueue(
        DirectTransferDirection direction,
        string peerId,
        string peerName,
        IReadOnlyList<SyncPeerAddress> addresses,
        string myDeviceId,
        string myDeviceName,
        FsItemEntry item,
        string destDir)
    {
        string destPath = direction == DirectTransferDirection.Upload
            ? LocalFileBrowser.JoinRemotePath(destDir, item.Name)
            : Path.Combine(destDir, item.Name);

        var job = new Job
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Direction = direction,
            PeerId = peerId,
            PeerName = peerName,
            Addresses = [.. addresses],
            MyDeviceId = myDeviceId,
            MyDeviceName = myDeviceName,
            Name = item.Name,
            IsDir = item.IsDir,
            SourcePath = item.FullPath,
            DestDir = destDir,
            DestPath = destPath,
            TotalBytes = item.IsDir ? 0 : Math.Max(0, item.Size),
            TotalFiles = item.IsDir ? 0 : 1
        };

        lock (_lock)
        {
            _jobs.Insert(0, job);
        }
        _signal.Release();
        Changed?.Invoke();
        return job.Id;
    }

    public void Pause(string jobId)
    {
        lock (_lock)
        {
            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null) return;
            if (job.Status == DirectTransferStatus.Queued)
            {
                job.Status = DirectTransferStatus.Paused;
                job.SpeedBytesPerSec = 0;
            }
            else if (job.Status == DirectTransferStatus.Running)
            {
                job.PauseRequested = true;
                try { job.Cts?.Cancel(); } catch { }
            }
        }
        Changed?.Invoke();
    }

    public void Resume(string jobId)
    {
        bool wake = false;
        lock (_lock)
        {
            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null) return;
            if (job.Status is DirectTransferStatus.Paused or DirectTransferStatus.Failed or DirectTransferStatus.Cancelled)
            {
                job.Status = DirectTransferStatus.Queued;
                job.PauseRequested = false;
                job.Error = null;
                job.SpeedBytesPerSec = 0;
                wake = true;
            }
        }
        if (wake) _signal.Release();
        Changed?.Invoke();
    }

    public void Cancel(string jobId)
    {
        lock (_lock)
        {
            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null) return;
            if (job.Status is DirectTransferStatus.Queued or DirectTransferStatus.Paused)
            {
                job.Status = DirectTransferStatus.Cancelled;
                job.SpeedBytesPerSec = 0;
            }
            else if (job.Status == DirectTransferStatus.Running)
            {
                job.PauseRequested = false;
                try { job.Cts?.Cancel(); } catch { }
            }
        }
        Changed?.Invoke();
    }

    public void Remove(string jobId)
    {
        lock (_lock)
        {
            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null) return;
            if (job.Status == DirectTransferStatus.Running)
            {
                job.PauseRequested = false;
                try { job.Cts?.Cancel(); } catch { }
            }
            _jobs.Remove(job);
        }
        Changed?.Invoke();
    }

    public void PauseAll()
    {
        lock (_lock)
        {
            foreach (var job in _jobs)
            {
                if (job.Status == DirectTransferStatus.Queued)
                {
                    job.Status = DirectTransferStatus.Paused;
                    job.SpeedBytesPerSec = 0;
                }
                else if (job.Status == DirectTransferStatus.Running)
                {
                    job.PauseRequested = true;
                    try { job.Cts?.Cancel(); } catch { }
                }
            }
        }
        Changed?.Invoke();
    }

    public void ResumeAll()
    {
        int woken = 0;
        lock (_lock)
        {
            foreach (var job in _jobs)
            {
                if (job.Status == DirectTransferStatus.Paused)
                {
                    job.Status = DirectTransferStatus.Queued;
                    job.PauseRequested = false;
                    job.Error = null;
                    woken++;
                }
            }
        }
        if (woken > 0) _signal.Release();
        Changed?.Invoke();
    }

    public void CancelAll()
    {
        lock (_lock)
        {
            foreach (var job in _jobs)
            {
                if (job.Status is DirectTransferStatus.Queued or DirectTransferStatus.Paused)
                {
                    job.Status = DirectTransferStatus.Cancelled;
                    job.SpeedBytesPerSec = 0;
                }
                else if (job.Status == DirectTransferStatus.Running)
                {
                    job.PauseRequested = false;
                    try { job.Cts?.Cancel(); } catch { }
                }
            }
        }
        Changed?.Invoke();
    }

    public void ClearCompleted()
    {
        lock (_lock)
        {
            _jobs.RemoveAll(j => j.Status is DirectTransferStatus.Done or DirectTransferStatus.Failed or DirectTransferStatus.Cancelled);
        }
        Changed?.Invoke();
    }

    public void CancelAllAndWait()
    {
        _shutdownCts.Cancel();
        lock (_lock)
        {
            foreach (var job in _jobs)
            {
                try { job.Cts?.Cancel(); } catch { }
            }
        }
        try { _workerTask.Wait(1000); } catch { }
    }

    public List<DirectTransferSnapshot> Snapshot()
    {
        lock (_lock)
        {
            return _jobs.Select(j => new DirectTransferSnapshot(
                j.Id,
                j.Direction,
                j.PeerId,
                j.PeerName,
                j.Name,
                j.IsDir,
                j.SourcePath,
                j.DestDir,
                j.DestPath,
                j.Status,
                j.TotalBytes,
                j.TransferredBytes,
                j.TotalFiles,
                j.CompletedFiles,
                j.SpeedBytesPerSec,
                j.Error)).ToList();
        }
    }

    private async Task WorkerLoopAsync()
    {
        var shutdownCt = _shutdownCts.Token;
        while (!shutdownCt.IsCancellationRequested)
        {
            Job? next;
            lock (_lock)
            {
                next = _jobs.LastOrDefault(j => j.Status == DirectTransferStatus.Queued);
                if (next is not null)
                {
                    next.Status = DirectTransferStatus.Running;
                    next.PauseRequested = false;
                    next.Error = null;
                    next.Cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
                }
            }

            if (next is null)
            {
                try { await _signal.WaitAsync(shutdownCt).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            Changed?.Invoke();
            await ExecuteJobAsync(next).ConfigureAwait(false);
        }
    }

    private async Task ExecuteJobAsync(Job job)
    {
        var ct = job.Cts!.Token;
        string sessionTag = SafeSyncPaths.BuildSessionTag();
        long lastTick = Environment.TickCount64;
        long lastBytes = job.TransferredBytes;
        double emaSpeed = 0;

        void UpdateProgress(long currentFileTransferred)
        {
            lock (_lock)
            {
                long totalNow = Math.Min(job.TotalBytes, job.CompletedFilesBytes + currentFileTransferred);
                job.TransferredBytes = totalNow;
                long now = Environment.TickCount64;
                long dtMs = now - lastTick;
                if (dtMs >= 200)
                {
                    double inst = Math.Max(0, totalNow - lastBytes) / (dtMs / 1000.0);
                    emaSpeed = emaSpeed <= 0 ? inst : emaSpeed * 0.65 + inst * 0.35;
                    job.SpeedBytesPerSec = emaSpeed;
                    lastTick = now;
                    lastBytes = totalNow;
                }
            }
            Changed?.Invoke();
        }

        try
        {
            var target = new RemotePeerSyncTarget(
                job.PeerName,
                job.PeerId,
                job.Addresses,
                job.MyDeviceId,
                job.MyDeviceName,
                _hashCache,
                _transfers);

            if (job.Direction == DirectTransferDirection.Upload)
            {
                var walk = LocalFileBrowser.WalkForTransfer(job.SourcePath);
                long totalBytes = walk.Files.Sum(f => f.Size);
                lock (_lock)
                {
                    job.TotalFiles = walk.Files.Count;
                    job.TotalBytes = totalBytes;
                }

                string remoteBase = walk.IsDir
                    ? LocalFileBrowser.JoinRemotePath(job.DestDir, job.Name)
                    : job.DestDir;

                if (walk.IsDir)
                {
                    await target.FsMkdirAsync(job.DestDir, job.Name, ct).ConfigureAwait(false);
                    foreach (var emptyRel in walk.EmptyDirs)
                    {
                        ct.ThrowIfCancellationRequested();
                        await EnsureRemoteSubdirAsync(target, remoteBase, emptyRel, ct).ConfigureAwait(false);
                    }
                }

                foreach (var entry in walk.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    bool skip;
                    lock (_lock) skip = job.CompletedRelPaths.Contains(entry.RelPath);
                    if (skip) continue;

                    await target.UploadFileToBaseAsync(
                        entry,
                        walk.BaseDir,
                        remoteBase,
                        SyncEngine.AutoConcurrency,
                        SyncEngine.AutoChunkSizeBytes(entry.Size),
                        backupExisting: false,
                        sessionTag,
                        p => UpdateProgress(p.TransferredBytes),
                        ct).ConfigureAwait(false);

                    lock (_lock)
                    {
                        job.CompletedRelPaths.Add(entry.RelPath);
                        job.CompletedFiles = job.CompletedRelPaths.Count;
                        job.CompletedFilesBytes += entry.Size;
                        job.TransferredBytes = Math.Min(job.TotalBytes, job.CompletedFilesBytes);
                    }
                    Changed?.Invoke();
                }

                _logs.Success(Tr($"已发送：{job.Name}", $"Sent: {job.Name}"), "transfer");
            }
            else
            {
                var walk = await target.FsWalkAsync(job.SourcePath, ct).ConfigureAwait(false);
                long totalBytes = walk.Files.Sum(f => f.Size);
                lock (_lock)
                {
                    job.TotalFiles = walk.Files.Count;
                    job.TotalBytes = totalBytes;
                }

                string localBase = walk.IsDir
                    ? Path.Combine(job.DestDir, job.Name)
                    : job.DestDir;
                Directory.CreateDirectory(localBase);

                if (walk.IsDir)
                {
                    foreach (var emptyRel in walk.EmptyDirs)
                    {
                        ct.ThrowIfCancellationRequested();
                        string sub = Path.Combine(localBase, emptyRel.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(sub);
                    }
                }

                foreach (var entry in walk.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    bool skip;
                    lock (_lock) skip = job.CompletedRelPaths.Contains(entry.RelPath);
                    if (skip) continue;

                    await target.DownloadFileFromBaseAsync(
                        entry,
                        localBase,
                        walk.BaseDir,
                        SyncEngine.AutoConcurrency,
                        SyncEngine.AutoChunkSizeBytes(entry.Size),
                        backupExisting: false,
                        sessionTag,
                        p => UpdateProgress(p.TransferredBytes),
                        ct).ConfigureAwait(false);

                    lock (_lock)
                    {
                        job.CompletedRelPaths.Add(entry.RelPath);
                        job.CompletedFiles = job.CompletedRelPaths.Count;
                        job.CompletedFilesBytes += entry.Size;
                        job.TransferredBytes = Math.Min(job.TotalBytes, job.CompletedFilesBytes);
                    }
                    Changed?.Invoke();
                }

                _logs.Success(Tr($"已接收：{job.Name}", $"Received: {job.Name}"), "transfer");
            }

            lock (_lock)
            {
                job.Status = DirectTransferStatus.Done;
                job.TransferredBytes = job.TotalBytes;
                job.SpeedBytesPerSec = 0;
            }
            Changed?.Invoke();
            JobCompleted?.Invoke(job.Direction, job.PeerId, job.DestDir);
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                job.Status = job.PauseRequested ? DirectTransferStatus.Paused : DirectTransferStatus.Cancelled;
                job.SpeedBytesPerSec = 0;
            }
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                job.Status = DirectTransferStatus.Failed;
                job.Error = ex.Message;
                job.SpeedBytesPerSec = 0;
            }
            _logs.Error(Tr($"传输失败：{job.Name}", $"Transfer failed: {job.Name}"), "transfer", ex.Message);
            Changed?.Invoke();
        }
        finally
        {
            job.Cts?.Dispose();
            job.Cts = null;
        }
    }

    private static async Task EnsureRemoteSubdirAsync(RemotePeerSyncTarget target, string remoteBase, string relDir, CancellationToken ct)
    {
        string cur = remoteBase;
        foreach (var seg in relDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            cur = await target.FsMkdirAsync(cur, seg, ct).ConfigureAwait(false);
        }
    }
}
