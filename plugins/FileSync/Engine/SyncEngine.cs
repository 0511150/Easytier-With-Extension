using System.Collections.Concurrent;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

/// <summary>
/// 同步引擎：统一编排扫描、按需哈希、三方冲突检测、并发与分段传输、
/// 实时速度/ETA 统计、基线快照更新与逐项/批量冲突解决。
/// </summary>
public sealed class SyncEngine(
    HashCache hashCache,
    SyncStateStore stateStore,
    SyncLogStore logs)
{
    private readonly object _stateLock = new();
    private CancellationTokenSource? _activeCts;
    private List<SyncPlanItem> _items = [];
    private SyncProgressSnapshot _progress = new();
    private Dictionary<string, BaselineEntry> _baseline = new(StringComparer.Ordinal);
    private string? _lastPairKey;
    private string? _lastLocalRoot;
    private ISyncTarget? _lastTarget;

    private long _lastSpeedTick;
    private long _lastSpeedBytes;
    private double _emaSpeed;

    public event Action? StateChanged;

    public bool IsRunning
    {
        get { lock (_stateLock) return _progress.Running; }
    }

    public SyncProgressSnapshot Progress
    {
        get { lock (_stateLock) return _progress; }
    }

    public IReadOnlyList<SyncPlanItem> Items
    {
        get { lock (_stateLock) return [.. _items]; }
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_stateLock) cts = _activeCts;
        if (cts is null) return;
        logs.Warning(Tr("正在取消同步（已完成的传输分段将保留用于断点续传）",
            "Cancelling sync (completed segments are kept for resume)"), "transfer");
        try { cts.Cancel(); } catch { }
    }

    public Task<SyncProgressSnapshot> PreviewAsync(
        string localRoot,
        ISyncTarget target,
        SyncDirection direction,
        bool deleteExtra,
        ConflictPolicy conflictPolicy,
        string ignoreRules,
        string includeRules,
        CancellationToken externalCt = default) =>
        RunInternalAsync(
            localRoot, target, direction, deleteExtra, conflictPolicy,
            ignoreRules, includeRules, concurrency: 4, chunkSizeMb: 1,
            dryRun: true, externalCt);

    public static int AutoConcurrency => Math.Clamp(Environment.ProcessorCount, 4, 8);

    public static int AutoChunkSizeBytes(long fileSize) => fileSize switch
    {
        <= 16L * 1024 * 1024 => 1024 * 1024,
        <= 128L * 1024 * 1024 => 2 * 1024 * 1024,
        _ => 4 * 1024 * 1024
    };

    public Task<SyncProgressSnapshot> SyncAsync(
        string localRoot,
        ISyncTarget target,
        SyncDirection direction,
        bool deleteExtra,
        ConflictPolicy conflictPolicy,
        string ignoreRules,
        string includeRules,
        CancellationToken externalCt = default) =>
        RunInternalAsync(
            localRoot, target, direction, deleteExtra, conflictPolicy,
            ignoreRules, includeRules, concurrency: 0, chunkSizeMb: 0,
            dryRun: false, externalCt);

    public Task<SyncProgressSnapshot> SyncAsync(
        string localRoot,
        ISyncTarget target,
        SyncDirection direction,
        bool deleteExtra,
        ConflictPolicy conflictPolicy,
        string ignoreRules,
        string includeRules,
        int concurrency,
        int chunkSizeMb,
        CancellationToken externalCt = default) =>
        RunInternalAsync(
            localRoot, target, direction, deleteExtra, conflictPolicy,
            ignoreRules, includeRules, concurrency, chunkSizeMb,
            dryRun: false, externalCt);

    private async Task<SyncProgressSnapshot> RunInternalAsync(
        string localRoot,
        ISyncTarget target,
        SyncDirection direction,
        bool deleteExtra,
        ConflictPolicy conflictPolicy,
        string ignoreRules,
        string includeRules,
        int concurrency,
        int chunkSizeMb,
        bool dryRun,
        CancellationToken externalCt)
    {
        CancellationTokenSource cts;
        lock (_stateLock)
        {
            if (_progress.Running)
                throw new InvalidOperationException(Tr("已有同步任务正在运行", "A sync job is already running"));
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _activeCts = cts;
            _lastSpeedTick = Environment.TickCount64;
            _lastSpeedBytes = 0;
            _emaSpeed = 0;
            _progress = new SyncProgressSnapshot
            {
                Running = true,
                DryRun = dryRun,
                Phase = SyncPhase.Scanning,
                ActiveFileSummary = Tr("正在扫描两侧目录…", "Scanning both folders…")
            };
        }
        StateChanged?.Invoke();

        var ct = cts.Token;
        try
        {
            if (target is LocalFolderSyncTarget localTarget)
            {
                SafeSyncPaths.ValidateFolderPair(localRoot, localTarget.StableKey["local:".Length..]);
            }

            Directory.CreateDirectory(localRoot);
            string pairKey = SyncStateStore.BuildPairKey(localRoot, target.StableKey);
            var baseline = stateStore.Load(pairKey);
            var filter = new SyncFilter(ignoreRules, includeRules);

            logs.Info(Tr(
                dryRun
                    ? $"开始预览：{localRoot} ↔ {target.DisplayLabel}"
                    : $"开始同步：{localRoot} ↔ {target.DisplayLabel}（并发 {concurrency}，分段 {chunkSizeMb} MB）",
                dryRun
                    ? $"Starting preview: {localRoot} ↔ {target.DisplayLabel}"
                    : $"Starting sync: {localRoot} ↔ {target.DisplayLabel} (concurrency {concurrency}, chunk {chunkSizeMb} MB)"), "system");

            var localScanTask = FileHasher.ScanDirectoryAsync(localRoot, filter, hashCache, eagerHash: false, ct);
            var remoteScanTask = target is RemotePeerSyncTarget remoteTarget
                ? remoteTarget.ScanWithRulesAsync(ignoreRules, includeRules, filter, ct)
                : target.ScanAsync(filter, ct);

            await Task.WhenAll(localScanTask, remoteScanTask).ConfigureAwait(false);
            var localFiles = await localScanTask.ConfigureAwait(false);
            var remoteFiles = await remoteScanTask.ConfigureAwait(false);

            UpdatePhase(SyncPhase.Hashing, Tr("正在进行三方 SHA-256 哈希比对与冲突检测…", "Comparing SHA-256 hashes (3-way conflict check)…"));

            var planResult = await SyncPlanner.BuildPlanAsync(
                localFiles,
                remoteFiles,
                baseline,
                direction,
                deleteExtra,
                conflictPolicy,
                hashLocalBatch: (paths, token) => HashLocalBatchAsync(localRoot, paths, token),
                hashRemoteBatch: (paths, token) => target.HashBatchAsync(paths, token),
                ct).ConfigureAwait(false);

            // 更新已验证一致文件的基线
            foreach (var kv in planResult.BaselineUpdates) baseline[kv.Key] = kv.Value;
            if (planResult.BaselineUpdates.Count > 0)
                stateStore.Save(pairKey, baseline);
            hashCache.SaveIfDirty();

            lock (_stateLock)
            {
                _items = planResult.Items;
                _baseline = baseline;
                _lastPairKey = pairKey;
                _lastLocalRoot = localRoot;
                _lastTarget = target;
            }

            if (dryRun)
            {
                var snap = BuildSnapshot(running: false, dryRun: true, SyncPhase.Done,
                    Tr("预览完成，尚未执行任何更改", "Preview complete — no changes applied"));
                lock (_stateLock) _progress = snap;
                logs.Info(Tr(
                    $"预览完成：共 {snap.TotalFiles} 项待处理，{snap.ConflictCount} 项冲突，{snap.SkippedCount} 项一致",
                    $"Preview complete: {snap.TotalFiles} pending, {snap.ConflictCount} conflicts, {snap.SkippedCount} unchanged"), "system");
                StateChanged?.Invoke();
                return snap;
            }

            // 执行阶段：自动调优并发数与按文件大小自适应分段大小
            string sessionTag = SafeSyncPaths.BuildSessionTag();
            int chunkBytesOverride = chunkSizeMb > 0 ? Math.Clamp(chunkSizeMb, 1, 4) * 1024 * 1024 : 0;
            int maxWorkers = concurrency > 0 ? Math.Clamp(concurrency, 1, 16) : AutoConcurrency;

            // 若策略为“保留双方”，先自动处理冲突项
            if (conflictPolicy == ConflictPolicy.KeepBoth)
            {
                var conflicts = _items.Where(i => i.Action == SyncActionKind.Conflict).ToList();
                foreach (var c in conflicts)
                {
                    ct.ThrowIfCancellationRequested();
                    int cb = chunkBytesOverride > 0 ? chunkBytesOverride : AutoChunkSizeBytes(c.TotalBytes);
                    await ResolveItemInternalAsync(c, ConflictResolution.KeepBoth, localRoot, target, baseline, pairKey, maxWorkers, cb, sessionTag, ct).ConfigureAwait(false);
                }
            }

            var actionable = _items.Where(i => i.Action is SyncActionKind.Upload or SyncActionKind.Download or SyncActionKind.DeleteLocal or SyncActionKind.DeleteRemote && i.Status == SyncItemStatus.Pending).ToList();
            long totalBytes = actionable.Sum(i => i.TotalBytes);

            lock (_stateLock)
            {
                _progress = new SyncProgressSnapshot
                {
                    Running = true,
                    DryRun = false,
                    Phase = SyncPhase.Syncing,
                    TotalFiles = actionable.Count,
                    TotalBytes = totalBytes,
                    ConflictCount = _items.Count(i => i.Status == SyncItemStatus.Conflict),
                    SkippedCount = _items.Count(i => i.Status == SyncItemStatus.Skipped),
                    ActiveFileSummary = actionable.Count == 0
                        ? Tr("所有文件已一致，无需传输", "All files are already in sync")
                        : Tr($"准备传输 {actionable.Count} 个文件…", $"Preparing {actionable.Count} files…")
                };
            }
            StateChanged?.Invoke();

            // 大文件独占或分摊并发流，小文件并行传输，避免总连接数爆炸
            using var fileGate = new SemaphoreSlim(Math.Min(maxWorkers, Math.Max(1, actionable.Count)));
            var tasks = actionable.Select(async item =>
            {
                await fileGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    int streamBudget = item.TotalBytes >= SyncProtocol.ParallelThresholdBytes
                        ? maxWorkers
                        : 1;
                    int itemChunkBytes = chunkBytesOverride > 0 ? chunkBytesOverride : AutoChunkSizeBytes(item.TotalBytes);
                    await ExecuteItemAsync(item, localRoot, target, baseline, pairKey, streamBudget, itemChunkBytes, sessionTag, ct).ConfigureAwait(false);
                }
                finally
                {
                    fileGate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);

            stateStore.Save(pairKey, baseline);
            hashCache.SaveIfDirty();

            var finalPhase = _items.Any(i => i.Status == SyncItemStatus.Failed) ? SyncPhase.Error : SyncPhase.Done;
            var doneSnap = BuildSnapshot(running: false, dryRun: false, finalPhase,
                finalPhase == SyncPhase.Done
                    ? Tr("同步完成", "Sync complete")
                    : Tr("同步结束（部分文件失败）", "Sync finished with errors"));
            lock (_stateLock) _progress = doneSnap;

            logs.Success(Tr(
                $"同步结束：完成 {doneSnap.CompletedFiles}/{doneSnap.TotalFiles}，失败 {doneSnap.ErrorCount}，冲突 {doneSnap.ConflictCount}",
                $"Sync finished: {doneSnap.CompletedFiles}/{doneSnap.TotalFiles} done, {doneSnap.ErrorCount} failed, {doneSnap.ConflictCount} conflicts"), "system");
            StateChanged?.Invoke();
            return doneSnap;
        }
        catch (OperationCanceledException)
        {
            if (_lastPairKey is not null) stateStore.Save(_lastPairKey, _baseline);
            hashCache.SaveIfDirty();
            var snap = BuildSnapshot(running: false, dryRun: dryRun, SyncPhase.Cancelled,
                Tr("已停止（已完成分段已保留，下次可断点续传）", "Stopped (completed chunks saved for resume)"));
            lock (_stateLock) _progress = snap;
            StateChanged?.Invoke();
            return snap;
        }
        catch (Exception ex)
        {
            logs.Error(Tr($"同步失败：{ex.Message}", $"Sync failed: {ex.Message}"), "system");
            var snap = BuildSnapshot(running: false, dryRun: dryRun, SyncPhase.Error, ex.Message);
            lock (_stateLock) _progress = snap;
            StateChanged?.Invoke();
            return snap;
        }
        finally
        {
            lock (_stateLock) _activeCts = null;
            cts.Dispose();
        }
    }

    public Task ResolveConflictAsync(string relPath, ConflictResolution resolution, CancellationToken ct = default) =>
        ResolveConflictAsync(relPath, resolution, 0, 0, ct);

    public async Task ResolveConflictAsync(string relPath, ConflictResolution resolution, int concurrency, int chunkSizeMb, CancellationToken ct = default)
    {
        SyncPlanItem? item;
        string? localRoot;
        ISyncTarget? target;
        string? pairKey;
        Dictionary<string, BaselineEntry> baseline;
        lock (_stateLock)
        {
            item = _items.FirstOrDefault(i => i.RelPath == relPath && i.Status == SyncItemStatus.Conflict);
            localRoot = _lastLocalRoot;
            target = _lastTarget;
            pairKey = _lastPairKey;
            baseline = _baseline;
        }
        if (item is null || localRoot is null || target is null || pairKey is null) return;

        int effConc = concurrency > 0 ? Math.Clamp(concurrency, 1, 16) : AutoConcurrency;
        int effChunk = chunkSizeMb > 0 ? Math.Clamp(chunkSizeMb, 1, 4) * 1024 * 1024 : AutoChunkSizeBytes(item.TotalBytes);
        await ResolveItemInternalAsync(item, resolution, localRoot, target, baseline, pairKey,
            effConc, effChunk, SafeSyncPaths.BuildSessionTag(), ct).ConfigureAwait(false);
        stateStore.Save(pairKey, baseline);
        hashCache.SaveIfDirty();
        lock (_stateLock) _progress = BuildSnapshot(false, false, SyncPhase.Done, Tr($"已解决冲突：{relPath}", $"Resolved conflict: {relPath}"));
        StateChanged?.Invoke();
    }

    public Task ResolveAllConflictsAsync(ConflictResolution resolution, CancellationToken ct = default) =>
        ResolveAllConflictsAsync(resolution, 0, 0, ct);

    public async Task ResolveAllConflictsAsync(ConflictResolution resolution, int concurrency, int chunkSizeMb, CancellationToken ct = default)
    {
        List<string> paths;
        lock (_stateLock) paths = _items.Where(i => i.Status == SyncItemStatus.Conflict).Select(i => i.RelPath).ToList();
        foreach (var p in paths)
        {
            ct.ThrowIfCancellationRequested();
            await ResolveConflictAsync(p, resolution, concurrency, chunkSizeMb, ct).ConfigureAwait(false);
        }
    }

    private async Task ResolveItemInternalAsync(
        SyncPlanItem item,
        ConflictResolution resolution,
        string localRoot,
        ISyncTarget target,
        Dictionary<string, BaselineEntry> baseline,
        string pairKey,
        int concurrency,
        int chunkBytes,
        string sessionTag,
        CancellationToken ct)
    {
        switch (resolution)
        {
            case ConflictResolution.KeepLocal:
                item.Action = SyncActionKind.Upload;
                item.TotalBytes = item.LocalFile?.Size ?? 0;
                item.Status = SyncItemStatus.Pending;
                item.Reason = string.Empty;
                await ExecuteItemAsync(item, localRoot, target, baseline, pairKey, concurrency, chunkBytes, sessionTag, ct).ConfigureAwait(false);
                break;

            case ConflictResolution.KeepRemote:
                item.Action = SyncActionKind.Download;
                item.TotalBytes = item.RemoteFile?.Size ?? 0;
                item.Status = SyncItemStatus.Pending;
                item.Reason = string.Empty;
                await ExecuteItemAsync(item, localRoot, target, baseline, pairKey, concurrency, chunkBytes, sessionTag, ct).ConfigureAwait(false);
                break;

            case ConflictResolution.KeepBoth:
            {
                string copyRel = SafeSyncPaths.BuildConflictCopyRelPath(item.RelPath, sessionTag);
                string localFull = SafeSyncPaths.ResolveSafePath(localRoot, item.RelPath);
                string copyFull = SafeSyncPaths.ResolveSafePath(localRoot, copyRel);
                if (File.Exists(localFull))
                {
                    string? parent = Path.GetDirectoryName(copyFull);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(localFull, copyFull, overwrite: true);
                }
                item.ConflictCopyPath = copyRel;

                // 1) 下载远端版本覆盖原路径（备份本机原文件）
                item.Action = SyncActionKind.Download;
                item.TotalBytes = item.RemoteFile?.Size ?? 0;
                item.Status = SyncItemStatus.Pending;
                await ExecuteItemAsync(item, localRoot, target, baseline, pairKey, concurrency, chunkBytes, sessionTag, ct).ConfigureAwait(false);

                // 2) 把本机冲突副本上传到远端
                if (File.Exists(copyFull))
                {
                    var fi = new FileInfo(copyFull);
                    long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    string sha = await hashCache.GetOrComputeAsync(copyFull, ct).ConfigureAwait(false);
                    var copyEntry = new FileEntry(copyRel, fi.Length, mtime, sha);
                    await target.UploadFileAsync(copyEntry, localRoot, concurrency, chunkBytes, false, sessionTag, null, ct).ConfigureAwait(false);
                    lock (_stateLock) baseline[copyRel] = new BaselineEntry(fi.Length, mtime, sha);
                }
                item.Reason = string.Empty;
                logs.Warning(Tr($"冲突保留双方：{item.RelPath} → {copyRel}", $"Kept both: {item.RelPath} → {copyRel}"), "conflict");
                break;
            }
        }
    }

    private async Task ExecuteItemAsync(
        SyncPlanItem item,
        string localRoot,
        ISyncTarget target,
        Dictionary<string, BaselineEntry> baseline,
        string pairKey,
        int streamBudget,
        int chunkBytes,
        string sessionTag,
        CancellationToken ct)
    {
        item.Status = SyncItemStatus.Running;
        item.Error = null;
        item.Progress = 0;
        StateChanged?.Invoke();

        try
        {
            switch (item.Action)
            {
                case SyncActionKind.Upload when item.LocalFile is { } lf:
                {
                    bool backupRemote = item.RemoteFile is not null;
                    var (sha, resumed) = await target.UploadFileAsync(lf, localRoot, streamBudget, chunkBytes, backupRemote, sessionTag, p => OnTransferProgress(item, p), ct).ConfigureAwait(false);
                    item.ResumedBytes = resumed;
                    item.TransferredBytes = lf.Size;
                    item.HashVerified = true;
                    item.Progress = 100;
                    item.Status = SyncItemStatus.Done;
                    lock (_stateLock) baseline[item.RelPath] = new BaselineEntry(lf.Size, lf.MtimeMs, sha);
                    logs.Success(Tr($"已上传：{item.RelPath}", $"Uploaded: {item.RelPath}"), "transfer",
                        resumed > 0 ? Tr($"续传 {FormatBytes(resumed)}", $"Resumed {FormatBytes(resumed)}") : null);
                    break;
                }

                case SyncActionKind.Download when item.RemoteFile is { } rf:
                {
                    bool backupLocal = item.LocalFile is not null;
                    var (sha, resumed) = await target.DownloadFileAsync(rf, localRoot, streamBudget, chunkBytes, backupLocal, sessionTag, p => OnTransferProgress(item, p), ct).ConfigureAwait(false);
                    item.ResumedBytes = resumed;
                    item.TransferredBytes = rf.Size;
                    item.HashVerified = true;
                    item.Progress = 100;
                    item.Status = SyncItemStatus.Done;
                    lock (_stateLock) baseline[item.RelPath] = new BaselineEntry(rf.Size, rf.MtimeMs, sha);
                    logs.Success(Tr($"已下载：{item.RelPath}", $"Downloaded: {item.RelPath}"), "transfer",
                        resumed > 0 ? Tr($"续传 {FormatBytes(resumed)}", $"Resumed {FormatBytes(resumed)}") : null);
                    break;
                }

                case SyncActionKind.DeleteLocal:
                {
                    item.BackupPath = await SafeSyncPaths.BackupFileAsync(localRoot, item.RelPath, sessionTag, move: true, ct).ConfigureAwait(false);
                    item.DeleteLocalSide = true;
                    item.Status = SyncItemStatus.Done;
                    item.Progress = 100;
                    lock (_stateLock) baseline.Remove(item.RelPath);
                    logs.Warning(Tr($"已删除本机多余文件（已备份）：{item.RelPath}", $"Deleted extra local file (backed up): {item.RelPath}"), "transfer");
                    break;
                }

                case SyncActionKind.DeleteRemote:
                {
                    item.BackupPath = await target.DeleteFileAsync(item.RelPath, sessionTag, ct).ConfigureAwait(false);
                    item.DeleteLocalSide = false;
                    item.Status = SyncItemStatus.Done;
                    item.Progress = 100;
                    lock (_stateLock) baseline.Remove(item.RelPath);
                    logs.Warning(Tr($"已删除对方多余文件（已备份）：{item.RelPath}", $"Deleted extra remote file (backed up): {item.RelPath}"), "transfer");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.Status = SyncItemStatus.Pending;
            item.Progress = item.TotalBytes > 0 ? Math.Round((double)item.TransferredBytes / item.TotalBytes * 100, 1) : null;
            throw;
        }
        catch (Exception ex)
        {
            item.Status = SyncItemStatus.Failed;
            item.Error = ex.Message;
            item.Progress = null;
            logs.Error(Tr($"失败：{item.RelPath}", $"Failed: {item.RelPath}"), "transfer", ex.Message);
        }
        finally
        {
            lock (_stateLock)
            {
                if (_progress.Running)
                {
                    _progress = BuildSnapshot(true, false, SyncPhase.Syncing, item.RelPath);
                }
            }
            StateChanged?.Invoke();
        }
    }

    private void OnTransferProgress(SyncPlanItem item, TransferProgress p)
    {
        item.TransferredBytes = p.TransferredBytes;
        item.ResumedBytes = p.ResumedBytes;
        item.ActiveChunks = p.ActiveChunks;
        item.TotalChunks = p.TotalChunks;
        item.Progress = p.TotalBytes > 0 ? Math.Clamp((double)p.TransferredBytes / p.TotalBytes * 100.0, 0, 100) : 100;

        lock (_stateLock)
        {
            if (!_progress.Running) return;
            long totalTransferred = _items.Sum(i => i.TransferredBytes);
            long now = Environment.TickCount64;
            long dtMs = now - _lastSpeedTick;
            if (dtMs >= 250)
            {
                double inst = Math.Max(0, totalTransferred - _lastSpeedBytes) / (dtMs / 1000.0);
                _emaSpeed = _emaSpeed <= 0 ? inst : _emaSpeed * 0.65 + inst * 0.35;
                _lastSpeedTick = now;
                _lastSpeedBytes = totalTransferred;
            }
            _progress = BuildSnapshot(true, false, SyncPhase.Syncing,
                p.ActiveChunks > 1
                    ? Tr($"{Path.GetFileName(p.RelPath)}（{p.ActiveChunks} 路分段）", $"{Path.GetFileName(p.RelPath)} ({p.ActiveChunks} streams)")
                    : Path.GetFileName(p.RelPath));
        }
    }

    private void UpdatePhase(SyncPhase phase, string summary)
    {
        lock (_stateLock)
        {
            _progress = new SyncProgressSnapshot
            {
                Running = true,
                DryRun = _progress.DryRun,
                Phase = phase,
                ActiveFileSummary = summary
            };
        }
        StateChanged?.Invoke();
    }

    private SyncProgressSnapshot BuildSnapshot(bool running, bool dryRun, SyncPhase phase, string summary)
    {
        int actionable = _items.Count(i => i.Action is SyncActionKind.Upload or SyncActionKind.Download or SyncActionKind.DeleteLocal or SyncActionKind.DeleteRemote);
        int done = _items.Count(i => i.Status == SyncItemStatus.Done);
        int errors = _items.Count(i => i.Status == SyncItemStatus.Failed);
        int conflicts = _items.Count(i => i.Status == SyncItemStatus.Conflict);
        int skipped = _items.Count(i => i.Status == SyncItemStatus.Skipped);
        long totalBytes = _items.Where(i => i.Action is SyncActionKind.Upload or SyncActionKind.Download).Sum(i => i.TotalBytes);
        long doneBytes = _items.Where(i => i.Action is SyncActionKind.Upload or SyncActionKind.Download).Sum(i => i.TransferredBytes);
        long resumed = _items.Sum(i => i.ResumedBytes);
        int streams = _items.Where(i => i.Status == SyncItemStatus.Running).Sum(i => Math.Max(1, i.ActiveChunks));
        double? eta = running && _emaSpeed > 1024 && totalBytes > doneBytes
            ? (totalBytes - doneBytes) / _emaSpeed
            : null;

        return new SyncProgressSnapshot
        {
            Running = running,
            DryRun = dryRun,
            Phase = phase,
            CompletedFiles = done,
            TotalFiles = actionable,
            TransferredBytes = doneBytes,
            TotalBytes = totalBytes,
            ResumedBytes = resumed,
            SpeedBytesPerSec = running ? _emaSpeed : 0,
            EtaSeconds = eta,
            ActiveFileSummary = summary,
            ErrorCount = errors,
            ConflictCount = conflicts,
            SkippedCount = skipped,
            ActiveStreams = streams
        };
    }

    private async Task<Dictionary<string, string>> HashLocalBatchAsync(string localRoot, IReadOnlyList<string> relPaths, CancellationToken ct)
    {
        var result = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        int workers = Math.Clamp(Environment.ProcessorCount, 2, 4);
        await Parallel.ForEachAsync(relPaths, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }, async (rel, token) =>
        {
            string full = SafeSyncPaths.ResolveSafePath(localRoot, rel);
            if (!File.Exists(full)) return;
            try
            {
                result[rel] = await hashCache.GetOrComputeAsync(full, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }).ConfigureAwait(false);
        return new Dictionary<string, string>(result, StringComparer.Ordinal);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return kb < 10 ? $"{kb:0.0} KB" : $"{kb:0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return mb < 10 ? $"{mb:0.0} MB" : $"{mb:0} MB";
        double gb = mb / 1024.0;
        return gb < 10 ? $"{gb:0.00} GB" : $"{gb:0.0} GB";
    }
}
