using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using McpShare.Model;
using McpShare.Net;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare;

/// <summary>
/// 离线设备展示、3 天垃圾桶、AI 应用工具清理以及跨网络同步删除。
/// 设备严格按 32 位 <c>DeviceId</c> 区分：即使 IP 和名称完全相同，设备 ID 变动也视为不同设备。
/// </summary>
internal sealed partial class McpShareApp
{
    private const string KeyTrashList = "trash_list";
    private const string TrashOverlay = "trash";
    private bool _toolbarHasTrash;

    /// <summary>启动时从已写入 AI 应用的 remote:&lt;deviceId&gt;/&lt;serviceId&gt; 绑定里回填已知设备，避免旧版升级后离线设备不可见；同时修复早期版本误用 MCP 条目名作设备名的记录。</summary>
    private void BackfillKnownDevicesFromBindingsLocked()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        DeletedDeviceSync.PruneExpired(_settings.DeletedDevices, nowUtc);
        foreach (var b in _settings.Bindings)
        {
            if (!b.Source.StartsWith("remote:", StringComparison.Ordinal)) continue;
            var parts = b.Source["remote:".Length..].Split('/', 2);
            if (parts.Length != 2 || !CatalogProtocol.IsValidDeviceId(parts[0])) continue;
            string deviceId = parts[0];
            string serviceId = parts[1];
            if (deviceId == _deviceId) continue;
            if (IsActivelyDeletedLocked(deviceId, nowUtc)) continue;

            string inferredName = InferDeviceNameFromBinding(b.EntryName, serviceId, deviceId);
            var existing = _settings.KnownDevices.FirstOrDefault(k => k.Id == deviceId);
            if (existing is not null)
            {
                // 兼容修复：1.8.25–1.8.28 曾直接把 b.EntryName（如 full-shell-access-for-cli-osakastar）当作设备名写入 KnownDevices
                if (string.IsNullOrEmpty(existing.Ip)
                    && string.Equals(existing.Name, b.EntryName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(inferredName, existing.Name, StringComparison.Ordinal))
                {
                    existing.Name = inferredName;
                }
                continue;
            }

            _settings.KnownDevices.Add(new KnownDevice
            {
                Id = deviceId,
                Name = inferredName,
                LastSeenUtc = nowUtc
            });
        }
    }

    /// <summary>
    /// 从远程 MCP 绑定条目的名称（如 <c>full-shell-access-for-cli-osakastar</c> 或 <c>tripo-gaming</c>）中提取设备名，
    /// 避免把服务/MCP 名称显示成离线设备名。
    /// </summary>
    internal static string InferDeviceNameFromBinding(string? entryName, string? serviceId, string deviceId)
    {
        string entry = (entryName ?? string.Empty).Trim();
        string svc = (serviceId ?? string.Empty).Trim();
        if (entry.Length > 0)
        {
            if (string.Equals(svc, Cli.ShellAccess.ServiceId, StringComparison.OrdinalIgnoreCase))
            {
                string shellPrefix = ServiceIds.FromName(Cli.ShellAccess.EntryBaseName) + "-";
                if (entry.StartsWith(shellPrefix, StringComparison.OrdinalIgnoreCase) && entry.Length > shellPrefix.Length)
                    return entry[shellPrefix.Length..];
            }
            if (svc.Length > 0)
            {
                string svcPrefix = svc + "-";
                if (entry.StartsWith(svcPrefix, StringComparison.OrdinalIgnoreCase) && entry.Length > svcPrefix.Length)
                    return entry[svcPrefix.Length..];
            }
        }
        return deviceId.Length >= 8 ? deviceId[..8] : entry;
    }

    private bool IsActivelyDeletedLocked(string deviceId, DateTimeOffset nowUtc) =>
        _settings.DeletedDevices.Any(r => r.Id == deviceId && r.IsActiveDeletion && !r.IsExpired(nowUtc));

    /// <summary>记录在线设备到 KnownDevices（严格按 DeviceId 区分，不按 IP/名称合并）。须持有 _lock。</summary>
    private bool RecordOnlineDeviceLocked(RemoteDevice d, DateTimeOffset nowUtc)
    {
        if (!CatalogProtocol.IsValidDeviceId(d.Id) || d.Id == _deviceId) return false;
        if (IsActivelyDeletedLocked(d.Id, nowUtc)) return false;

        var existing = _settings.KnownDevices.FirstOrDefault(k => k.Id == d.Id);
        if (existing is null)
        {
            _settings.KnownDevices.Add(new KnownDevice
            {
                Id = d.Id,
                Name = d.Name.Length > 0 ? d.Name : d.Ip,
                Ip = d.Ip,
                NetworkId = d.NetworkId,
                NetworkName = d.NetworkName,
                LastSeenUtc = nowUtc
            });
            return true;
        }

        bool changed = false;
        string name = d.Name.Length > 0 ? d.Name : d.Ip;
        if (existing.Name != name) { existing.Name = name; changed = true; }
        if (existing.Ip != d.Ip) { existing.Ip = d.Ip; changed = true; }
        if (existing.NetworkId != d.NetworkId) { existing.NetworkId = d.NetworkId; changed = true; }
        if (existing.NetworkName != d.NetworkName) { existing.NetworkName = d.NetworkName; changed = true; }
        // 每 5 分钟才因 LastSeenUtc 触发落盘，避免每次刷新都写磁盘
        if (nowUtc - existing.LastSeenUtc >= TimeSpan.FromMinutes(5))
        {
            existing.LastSeenUtc = nowUtc;
            changed = true;
        }
        return changed;
    }

    /// <summary>当前离线的已知设备列表（不在在线 _remotes 中、且未被删除）。须持有 _lock。</summary>
    private List<KnownDevice> OfflineDevicesLocked(DateTimeOffset nowUtc)
    {
        DeletedDeviceSync.PruneExpired(_settings.DeletedDevices, nowUtc);
        var deletedIds = _settings.DeletedDevices
            .Where(r => r.IsActiveDeletion && !r.IsExpired(nowUtc))
            .Select(r => r.Id)
            .ToHashSet(StringComparer.Ordinal);
        return _settings.KnownDevices
            .Where(k => k.Id != _deviceId
                        && !deletedIds.Contains(k.Id)
                        && !(_remotes.TryGetValue(k.Id, out var r) && r.Online))
            .OrderByDescending(k => k.LastSeenUtc)
            .ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(k => k.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>垃圾桶中可见的已删除设备（3 天内有效且未手动彻底删除）。须持有 _lock。</summary>
    private List<DeletedDeviceRecord> VisibleTrashLocked(DateTimeOffset nowUtc)
    {
        DeletedDeviceSync.PruneExpired(_settings.DeletedDevices, nowUtc);
        return _settings.DeletedDevices
            .Where(r => r.IsActiveDeletion && !r.Purged && !r.IsExpired(nowUtc))
            .OrderByDescending(r => r.DeletedAtUtc)
            .ToList();
    }

    /// <summary>从所有本地 AI 应用与热加载网关中移除指定设备留下的全部 MCP 工具绑定。</summary>
    private int RemoveDeviceToolsFromAllApps(string deviceId)
    {
        string prefix = $"remote:{deviceId}/";
        List<AppBinding> bindings;
        lock (_lock)
        {
            bindings = _settings.Bindings
                .Where(b => b.Source.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();
        }
        int removed = 0;
        foreach (var b in bindings)
        {
            if (RemoveFromApp(b.AppId, b.EntryName))
            {
                removed++;
            }
        }
        lock (_lock)
        {
            _settings.Bindings.RemoveAll(b => b.Source.StartsWith(prefix, StringComparison.Ordinal));
        }
        ForgetRemoteProbes(deviceId);
        return removed;
    }

    /// <summary>计算本机 AI 应用里由某台设备留下的工具绑定数量。须持有 _lock。</summary>
    private int BoundToolCountLocked(string deviceId)
    {
        string prefix = $"remote:{deviceId}/";
        return _settings.Bindings.Count(b => b.Source.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>删除离线设备：移入 3 天垃圾桶、清理所有 AI 应用中残留工具，并同步到整个网络。</summary>
    private async Task DeleteOfflineDeviceAsync(string deviceId)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        string displayName;
        bool wasTrashVisible;
        bool nowTrashVisible;
        lock (_lock)
        {
            wasTrashVisible = VisibleTrashLocked(nowUtc).Count > 0;
            var known = _settings.KnownDevices.FirstOrDefault(k => k.Id == deviceId);
            _remotes.TryGetValue(deviceId, out var remote);
            if (remote is { Online: true })
            {
                // 仅允许删除离线设备
                displayName = remote.Name;
                return;
            }
            displayName = known?.Name ?? remote?.Name ?? deviceId[..Math.Min(8, deviceId.Length)];
            string ip = known?.Ip ?? remote?.Ip ?? string.Empty;
            string netId = known?.NetworkId ?? remote?.NetworkId ?? string.Empty;
            string netName = known?.NetworkName ?? remote?.NetworkName ?? string.Empty;

            _settings.KnownDevices.RemoveAll(k => k.Id == deviceId);
            _remotes.Remove(deviceId);

            var rec = _settings.DeletedDevices.FirstOrDefault(r => r.Id == deviceId);
            if (rec is null)
            {
                _settings.DeletedDevices.Add(new DeletedDeviceRecord
                {
                    Id = deviceId,
                    Name = displayName,
                    Ip = ip,
                    NetworkId = netId,
                    NetworkName = netName,
                    DeletedAtUtc = nowUtc,
                    DeletedBy = _deviceId,
                    RestoredAtUtc = null,
                    Purged = false
                });
            }
            else
            {
                rec.Name = displayName;
                rec.Ip = ip;
                rec.NetworkId = netId;
                rec.NetworkName = netName;
                rec.DeletedAtUtc = nowUtc;
                rec.DeletedBy = _deviceId;
                rec.RestoredAtUtc = null;
                rec.Purged = false;
            }
            nowTrashVisible = VisibleTrashLocked(nowUtc).Count > 0;
        }

        int removedTools = RemoveDeviceToolsFromAllApps(deviceId);
        SaveSettings();
        if (wasTrashVisible != nowTrashVisible) await RebuildSchemaAsync();
        else await RefreshValuesAsync(force: true);

        await NotifyAsync(
            removedTools > 0
                ? Tr($"已删除离线设备 {displayName}（已清理 {removedTools} 项 AI 应用工具，垃圾桶保留 3 天）",
                     $"Deleted offline device {displayName} (removed {removedTools} AI app tool(s); kept in Trash for 3 days)")
                : Tr($"已删除离线设备 {displayName}（垃圾桶保留 3 天，已同步到全网）",
                     $"Deleted offline device {displayName} (kept in Trash for 3 days, synced across network)"),
            UiNotifySeverities.Success);
    }

    /// <summary>从 3 天垃圾桶恢复设备（同步到全网）。</summary>
    private async Task RestoreDeletedDeviceAsync(string deviceId)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        string displayName;
        bool nowTrashEmpty;
        lock (_lock)
        {
            var rec = _settings.DeletedDevices.FirstOrDefault(r => r.Id == deviceId);
            if (rec is null) return;
            displayName = rec.Name.Length > 0 ? rec.Name : deviceId[..Math.Min(8, deviceId.Length)];
            rec.RestoredAtUtc = nowUtc;
            rec.Purged = false;
            if (!_settings.KnownDevices.Any(k => k.Id == deviceId))
            {
                _settings.KnownDevices.Add(new KnownDevice
                {
                    Id = deviceId,
                    Name = displayName,
                    Ip = rec.Ip,
                    NetworkId = rec.NetworkId,
                    NetworkName = rec.NetworkName,
                    LastSeenUtc = rec.DeletedAtUtc
                });
            }
            nowTrashEmpty = VisibleTrashLocked(nowUtc).Count == 0;
        }

        SaveSettings();
        if (nowTrashEmpty && _overlay == TrashOverlay) _overlay = null;
        await RebuildSchemaAsync();
        await NotifyAsync(Tr($"已恢复设备 {displayName}", $"Restored device {displayName}"), UiNotifySeverities.Success);
    }

    /// <summary>在垃圾桶中手动彻底删除（隐藏出垃圾桶，同时保留墓碑直到 3 天到期防止其他节点回流）。</summary>
    private async Task PurgeDeletedDeviceAsync(string deviceId)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        string displayName;
        bool nowTrashEmpty;
        lock (_lock)
        {
            var rec = _settings.DeletedDevices.FirstOrDefault(r => r.Id == deviceId);
            if (rec is null) return;
            displayName = rec.Name.Length > 0 ? rec.Name : deviceId[..Math.Min(8, deviceId.Length)];
            rec.Purged = true;
            _settings.KnownDevices.RemoveAll(k => k.Id == deviceId);
            _remotes.Remove(deviceId);
            nowTrashEmpty = VisibleTrashLocked(nowUtc).Count == 0;
        }

        RemoveDeviceToolsFromAllApps(deviceId);
        SaveSettings();
        if (nowTrashEmpty && _overlay == TrashOverlay) _overlay = null;
        await RebuildSchemaAsync();
        await NotifyAsync(Tr($"已彻底删除设备 {displayName}", $"Permanently deleted device {displayName}"), UiNotifySeverities.Success);
    }

    /// <summary>合并对端目录发来的删除/恢复记录，并在本机同步清理被删设备留下的 AI 应用工具。</summary>
    private void MergeRemoteDeletedDevices(IEnumerable<DeletedDeviceRecord>? incoming)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        DeletedDeviceSync.MergeResult result;
        bool trashVisibilityChanged;
        lock (_lock)
        {
            bool beforeTrash = VisibleTrashLocked(nowUtc).Count > 0;
            result = DeletedDeviceSync.Merge(_settings.DeletedDevices, incoming, _deviceId, nowUtc);
            foreach (var deletedId in result.NewlyDeletedIds)
            {
                _settings.KnownDevices.RemoveAll(k => k.Id == deletedId);
                _remotes.Remove(deletedId);
            }
            foreach (var restoredId in result.NewlyRestoredIds)
            {
                var rec = _settings.DeletedDevices.FirstOrDefault(r => r.Id == restoredId);
                if (rec is not null && !_settings.KnownDevices.Any(k => k.Id == restoredId))
                {
                    _settings.KnownDevices.Add(new KnownDevice
                    {
                        Id = restoredId,
                        Name = rec.Name,
                        Ip = rec.Ip,
                        NetworkId = rec.NetworkId,
                        NetworkName = rec.NetworkName,
                        LastSeenUtc = rec.DeletedAtUtc
                    });
                }
            }
            bool afterTrash = VisibleTrashLocked(nowUtc).Count > 0;
            trashVisibilityChanged = beforeTrash != afterTrash;
        }

        foreach (var deletedId in result.NewlyDeletedIds)
        {
            RemoveDeviceToolsFromAllApps(deletedId);
        }

        if (result.Changed)
        {
            SaveSettings();
            if (trashVisibilityChanged)
            {
                Quietly.Fire(async () =>
                {
                    await _uiGate.WaitAsync();
                    try { await RebuildSchemaAsync(); }
                    finally { _uiGate.Release(); }
                });
            }
        }
    }

    /// <summary>构造离线设备行（仅在有离线设备时追加到列表尾部；没有离线设备时不返回任何行）。</summary>
    private List<object> OfflineDeviceRows()
    {
        var list = new List<object>();
        var nowUtc = DateTimeOffset.UtcNow;
        List<(KnownDevice Device, int BoundTools)> offline;
        lock (_lock)
        {
            offline = OfflineDevicesLocked(nowUtc)
                .Select(d => (d, BoundToolCountLocked(d.Id)))
                .ToList();
        }
        if (offline.Count == 0) return list;

        foreach (var (d, boundTools) in offline)
        {
            string shortId = d.Id.Length >= 8 ? d.Id[..8] : d.Id;
            if (!Matches(d.Name, d.Ip, shortId, "离线", "offline")) continue;
            string toolsHint = boundTools > 0
                ? Tr($" · {boundTools} 项已写入 AI 应用", $" · {boundTools} tool(s) in AI apps")
                : string.Empty;
            string subtitle = $"ID {shortId}" + (d.NetworkName.Length > 0 ? $" · {d.NetworkName}" : string.Empty) + toolsHint;
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = "offline:" + d.Id,
                ["title"] = d.Name.Length > 0 ? d.Name : shortId,
                ["subtitle"] = subtitle,
                ["tip"] = Tr($"设备 ID：{d.Id}\n上次在线：{d.LastSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm}\n删除后将清理本机与全网 AI 应用中残留的工具，并在垃圾桶保留 3 天。",
                             $"Device ID: {d.Id}\nLast seen: {d.LastSeenUtc.ToLocalTime():yyyy-MM-dd HH:mm}\nDeleting removes leftover tools from AI apps across the network and keeps a record in Trash for 3 days."),
                ["dot"] = "muted",
                ["group_id"] = "offline:" + d.Id,
                ["group_label"] = Tr($"{(d.Name.Length > 0 ? d.Name : shortId)}（离线）", $"{(d.Name.Length > 0 ? d.Name : shortId)} (Offline)"),
                ["group_color"] = "#6B7280",
                ["addr"] = d.Ip,
                ["status"] = new { text = Tr("离线", "Offline"), tone = UiTones.Muted },
                ["ra"] = "none",
                ["menus"] = new Dictionary<string, object>
                {
                    ["more"] = new object[]
                    {
                        new { id = "delete_offline", label = Tr("删除设备", "Delete device"), danger = true }
                    }
                }
            });
        }
        return list;
    }

    private UiSection TrashSection() => new()
    {
        Id = TrashOverlay,
        Title = Tr("垃圾桶（保留 3 天）", "Trash (kept for 3 days)"),
        Icon = UiIconNames.Trash,
        Overlay = "btn_trash",
        Items =
        [
            new UiItem
            {
                Key = KeyTrashList,
                Type = "item_list",
                Placeholder = Tr("垃圾桶为空", "Trash is empty"),
                RowActions =
                [
                    new UiRowAction { Id = "more", Label = Tr("更多", "More"), Icon = UiIconNames.More, Style = UiItemStyles.Icon, Menu = J(Array.Empty<object>()) }
                ]
            },
            new UiItem { Key = "trash_close", Type = "button", Label = Tr("关闭", "Close"), Icon = UiIconNames.Close, Primary = true }
        ]
    };

    private List<object> TrashRows()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        List<DeletedDeviceRecord> items;
        lock (_lock) items = VisibleTrashLocked(nowUtc);

        return items.Select(r =>
        {
            string shortId = r.Id.Length >= 8 ? r.Id[..8] : r.Id;
            var remaining = r.DeletedAtUtc.AddDays(DeletedDeviceRecord.RetentionDays) - nowUtc;
            string remainText = remaining.TotalDays >= 1
                ? Tr($"剩余 {(int)Math.Ceiling(remaining.TotalDays)} 天", $"{(int)Math.Ceiling(remaining.TotalDays)}d left")
                : Tr($"剩余 {Math.Max(1, (int)Math.Ceiling(remaining.TotalHours))} 小时", $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalHours))}h left");
            return (object)new Dictionary<string, object?>
            {
                ["id"] = "trash:" + r.Id,
                ["title"] = r.Name.Length > 0 ? r.Name : shortId,
                ["subtitle"] = $"ID {shortId}" + (r.Ip.Length > 0 ? $" · {r.Ip}" : string.Empty) + $" · {remainText}",
                ["dot"] = "muted",
                ["menus"] = new Dictionary<string, object>
                {
                    ["more"] = new object[]
                    {
                        new { id = "restore_device", label = Tr("恢复设备", "Restore device") },
                        new { id = "purge_device", label = Tr("彻底删除", "Delete permanently"), danger = true }
                    }
                }
            };
        }).ToList();
    }
}
