namespace FileSyncPlugin.Engine;

/// <summary>
/// 三方 SHA-256 哈希冲突检测与同步计划生成器。
/// 仅对双方均存在的文件按需请求 SHA-256 哈希，兼顾准确性与大目录性能。
/// </summary>
public static class SyncPlanner
{
    public sealed record PlanResult(
        List<SyncPlanItem> Items,
        Dictionary<string, BaselineEntry> BaselineUpdates);

    public static async Task<PlanResult> BuildPlanAsync(
        IReadOnlyList<FileEntry> localFiles,
        IReadOnlyList<FileEntry> remoteFiles,
        IReadOnlyDictionary<string, BaselineEntry> baseline,
        SyncDirection direction,
        bool deleteExtra,
        ConflictPolicy conflictPolicy,
        Func<IReadOnlyList<string>, CancellationToken, Task<Dictionary<string, string>>> hashLocalBatch,
        Func<IReadOnlyList<string>, CancellationToken, Task<Dictionary<string, string>>> hashRemoteBatch,
        CancellationToken ct = default)
    {
        var localMap = localFiles.ToDictionary(f => f.RelPath, f => f, StringComparer.Ordinal);
        var remoteMap = remoteFiles.ToDictionary(f => f.RelPath, f => f, StringComparer.Ordinal);
        var allPaths = new SortedSet<string>(localMap.Keys, StringComparer.Ordinal);
        foreach (var k in remoteMap.Keys) allPaths.Add(k);

        var needLocalHash = new List<string>();
        var needRemoteHash = new List<string>();
        foreach (var path in allPaths)
        {
            if (!localMap.TryGetValue(path, out var l) || !remoteMap.TryGetValue(path, out var r))
                continue;
            if (l.Sha256 is not null && r.Sha256 is not null) continue;
            if (l.Sha256 is null) needLocalHash.Add(path);
            if (r.Sha256 is null) needRemoteHash.Add(path);
        }

        if (needLocalHash.Count > 0)
        {
            var hashes = await hashLocalBatch(needLocalHash, ct).ConfigureAwait(false);
            foreach (var (p, h) in hashes)
                if (localMap.TryGetValue(p, out var l)) localMap[p] = l with { Sha256 = h };
        }

        if (needRemoteHash.Count > 0)
        {
            var hashes = await hashRemoteBatch(needRemoteHash, ct).ConfigureAwait(false);
            foreach (var (p, h) in hashes)
                if (remoteMap.TryGetValue(p, out var r)) remoteMap[p] = r with { Sha256 = h };
        }

        var items = new List<SyncPlanItem>();
        var baselineUpdates = new Dictionary<string, BaselineEntry>(StringComparer.Ordinal);

        foreach (var path in allPaths)
        {
            ct.ThrowIfCancellationRequested();
            bool hasLocal = localMap.TryGetValue(path, out var local);
            bool hasRemote = remoteMap.TryGetValue(path, out var remote);

            if (hasLocal && !hasRemote)
            {
                items.Add(PlanLocalOnly(direction, deleteExtra, local!));
                continue;
            }
            if (!hasLocal && hasRemote)
            {
                items.Add(PlanRemoteOnly(direction, deleteExtra, remote!));
                continue;
            }

            var l = local!;
            var r = remote!;
            bool hashesKnown = !string.IsNullOrEmpty(l.Sha256) && !string.IsNullOrEmpty(r.Sha256);
            if (hashesKnown && string.Equals(l.Sha256, r.Sha256, StringComparison.Ordinal))
            {
                baselineUpdates[path] = new BaselineEntry(l.Size, Math.Max(l.MtimeMs, r.MtimeMs), l.Sha256!);
                items.Add(new SyncPlanItem
                {
                    RelPath = path,
                    Action = SyncActionKind.Skip,
                    Status = SyncItemStatus.Skipped,
                    LocalFile = l,
                    RemoteFile = r,
                    TotalBytes = l.Size,
                    HashVerified = true
                });
                continue;
            }

            if (direction == SyncDirection.Push)
            {
                items.Add(new SyncPlanItem
                {
                    RelPath = path,
                    Action = SyncActionKind.Upload,
                    Status = SyncItemStatus.Pending,
                    LocalFile = l,
                    RemoteFile = r,
                    TotalBytes = l.Size
                });
                continue;
            }

            if (direction == SyncDirection.Pull)
            {
                items.Add(new SyncPlanItem
                {
                    RelPath = path,
                    Action = SyncActionKind.Download,
                    Status = SyncItemStatus.Pending,
                    LocalFile = l,
                    RemoteFile = r,
                    TotalBytes = r.Size
                });
                continue;
            }

            // 双向：三方哈希冲突检测
            baseline.TryGetValue(path, out var baseEntry);
            if (baseEntry is not null && hashesKnown)
            {
                bool localSameAsBase = string.Equals(l.Sha256, baseEntry.Sha256, StringComparison.Ordinal);
                bool remoteSameAsBase = string.Equals(r.Sha256, baseEntry.Sha256, StringComparison.Ordinal);

                if (localSameAsBase && !remoteSameAsBase)
                {
                    items.Add(new SyncPlanItem
                    {
                        RelPath = path,
                        Action = SyncActionKind.Download,
                        Status = SyncItemStatus.Pending,
                        LocalFile = l,
                        RemoteFile = r,
                        TotalBytes = r.Size
                    });
                    continue;
                }
                if (remoteSameAsBase && !localSameAsBase)
                {
                    items.Add(new SyncPlanItem
                    {
                        RelPath = path,
                        Action = SyncActionKind.Upload,
                        Status = SyncItemStatus.Pending,
                        LocalFile = l,
                        RemoteFile = r,
                        TotalBytes = l.Size
                    });
                    continue;
                }
            }

            items.Add(PlanConflict(l, r, conflictPolicy));
        }

        return new PlanResult(items, baselineUpdates);
    }

    private static SyncPlanItem PlanLocalOnly(SyncDirection direction, bool deleteExtra, FileEntry local) => direction switch
    {
        SyncDirection.Pull when deleteExtra => new SyncPlanItem
        {
            RelPath = local.RelPath,
            Action = SyncActionKind.DeleteLocal,
            Status = SyncItemStatus.Pending,
            LocalFile = local
        },
        SyncDirection.Pull => new SyncPlanItem
        {
            RelPath = local.RelPath,
            Action = SyncActionKind.Skip,
            Status = SyncItemStatus.Skipped,
            LocalFile = local,
            TotalBytes = local.Size
        },
        _ => new SyncPlanItem
        {
            RelPath = local.RelPath,
            Action = SyncActionKind.Upload,
            Status = SyncItemStatus.Pending,
            LocalFile = local,
            TotalBytes = local.Size
        }
    };

    private static SyncPlanItem PlanRemoteOnly(SyncDirection direction, bool deleteExtra, FileEntry remote) => direction switch
    {
        SyncDirection.Push when deleteExtra => new SyncPlanItem
        {
            RelPath = remote.RelPath,
            Action = SyncActionKind.DeleteRemote,
            Status = SyncItemStatus.Pending,
            RemoteFile = remote
        },
        SyncDirection.Push => new SyncPlanItem
        {
            RelPath = remote.RelPath,
            Action = SyncActionKind.Skip,
            Status = SyncItemStatus.Skipped,
            RemoteFile = remote,
            TotalBytes = remote.Size
        },
        _ => new SyncPlanItem
        {
            RelPath = remote.RelPath,
            Action = SyncActionKind.Download,
            Status = SyncItemStatus.Pending,
            RemoteFile = remote,
            TotalBytes = remote.Size
        }
    };

    private static SyncPlanItem PlanConflict(FileEntry local, FileEntry remote, ConflictPolicy policy)
    {
        if (policy == ConflictPolicy.NewerWithBackup)
        {
            if (local.MtimeMs > remote.MtimeMs)
            {
                return new SyncPlanItem
                {
                    RelPath = local.RelPath,
                    Action = SyncActionKind.Upload,
                    Status = SyncItemStatus.Pending,
                    LocalFile = local,
                    RemoteFile = remote,
                    TotalBytes = local.Size
                };
            }
            if (remote.MtimeMs > local.MtimeMs)
            {
                return new SyncPlanItem
                {
                    RelPath = local.RelPath,
                    Action = SyncActionKind.Download,
                    Status = SyncItemStatus.Pending,
                    LocalFile = local,
                    RemoteFile = remote,
                    TotalBytes = remote.Size
                };
            }
        }

        return new SyncPlanItem
        {
            RelPath = local.RelPath,
            Action = SyncActionKind.Conflict,
            Status = SyncItemStatus.Conflict,
            LocalFile = local,
            RemoteFile = remote,
            TotalBytes = Math.Max(local.Size, remote.Size)
        };
    }
}
