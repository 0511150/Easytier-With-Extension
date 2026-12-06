using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.PluginKit;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSharePlugin.Engine;

/// <summary>文件当前的大小与修改时间；两者任一变化即视为新版本。</summary>
public readonly record struct FileStat(long Size, long ModifiedTicks)
{
    /// <summary>读取普通文件的状态；不存在、是目录或无法访问时返回 null（即“离线”）。</summary>
    public static FileStat? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return new FileStat(info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>某台设备下载过某个文件的记录（分享端完整发送到文件末尾时记录）。</summary>
public sealed class DownloadRecord
{
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long TimeMs { get; set; }
}

/// <summary>一个分享：只记录路径，不复制文件。</summary>
public sealed class SharedFile
{
    public string Id { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public long SharedMs { get; set; }

    /// <summary>“所有人”：现在和以后加入的所有设备、所有网络。</summary>
    public bool AllDevices { get; set; }
    public List<string> DeviceIds { get; set; } = [];

    /// <summary>最近一次看到的版本（大小、修改时间）与它的校验值（还在计算时为 null）。</summary>
    public long Size { get; set; }
    public long ModifiedTicks { get; set; }
    public string? Sha256 { get; set; }

    public List<DownloadRecord> Downloads { get; set; } = [];

    /// <summary>文件当前是否在原路径（运行时状态，不保存）。</summary>
    [JsonIgnore] public bool Online { get; set; }

    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);

    [JsonIgnore] public FileStat Stat => new(Size, ModifiedTicks);

    /// <summary>分享对象是否包含 <paramref name="deviceId"/>。</summary>
    public bool Allows(string? deviceId) =>
        FileShareProtocol.IsValidDeviceId(deviceId) && (AllDevices || DeviceIds.Contains(deviceId!, StringComparer.Ordinal));

    public SharedFile Clone() => new()
    {
        Id = Id, Path = Path, SharedMs = SharedMs, AllDevices = AllDevices, DeviceIds = [.. DeviceIds],
        Size = Size, ModifiedTicks = ModifiedTicks, Sha256 = Sha256, Online = Online,
        Downloads = Downloads.Select(d => new DownloadRecord { DeviceId = d.DeviceId, Name = d.Name, TimeMs = d.TimeMs }).ToList()
    };
}

/// <summary>分享端准备发送给某台设备的一个文件版本。</summary>
public sealed record ShareOpenResult(string? Error, SharedFile? Share)
{
    public static ShareOpenResult Fail(string code) => new(code, null);
}

/// <summary>
/// 分享列表（持久化到插件数据目录的 <c>shares.json</c>）。线程安全；所有查询返回副本。
/// 在线判定：文件仍在原路径即在线；被移动 / 删除 / 重命名即离线，回到原路径后自动恢复。
/// 大小或修改时间变化视为新版本，校验值清空后由 <see cref="ShareHasher"/> 重新计算。
/// </summary>
public sealed class ShareStore
{
    public const int MaxShares = 1000;
    public const int MaxDownloadRecords = 50;

    private readonly object _gate = new();
    private readonly string? _filePath;
    private readonly Func<string, FileStat?> _stat;
    private readonly List<SharedFile> _shares;
    private readonly Dictionary<string, string> _knownDevices;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <param name="filePath">保存位置；null 时只在内存中（测试）。</param>
    /// <param name="stat">读取文件状态（测试注入），缺省为 <see cref="FileStat.Of"/>。</param>
    public ShareStore(string? filePath, Func<string, FileStat?>? stat = null)
    {
        _filePath = filePath;
        _stat = stat ?? FileStat.Of;
        var data = Load(filePath);
        _shares = data.Shares
            .Where(s => FileShareProtocol.IsValidFileId(s.Id) && System.IO.Path.IsPathFullyQualified(s.Path))
            .GroupBy(s => s.Id).Select(g => g.First())
            .Take(MaxShares)
            .ToList();
        foreach (var s in _shares)
        {
            s.DeviceIds = s.DeviceIds.Where(FileShareProtocol.IsValidDeviceId).Distinct().ToList();
            if (s.Sha256 is not null && !FileShareProtocol.IsValidSha256(s.Sha256)) s.Sha256 = null;
        }
        _knownDevices = data.KnownDevices
            .Where(kv => FileShareProtocol.IsValidDeviceId(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value ?? string.Empty, StringComparer.Ordinal);
        Refresh();
    }

    /// <summary>分享列表或状态变化（在锁外触发）。</summary>
    public event Action? Changed;

    public List<SharedFile> Snapshot()
    {
        lock (_gate) return _shares.Select(s => s.Clone()).ToList();
    }

    public SharedFile? Get(string id)
    {
        lock (_gate) return _shares.FirstOrDefault(s => s.Id == id)?.Clone();
    }

    /// <summary>
    /// 添加分享（只记录路径）。已分享过的路径不重复添加，只更新分享对象。
    /// 返回实际处理的分享与被跳过的路径及原因。
    /// </summary>
    public (List<SharedFile> Added, List<(string Path, string Reason)> Skipped) Add(IEnumerable<string> paths, bool allDevices, IEnumerable<string> deviceIds, long? nowMs = null)
    {
        var ids = deviceIds.Where(FileShareProtocol.IsValidDeviceId).Distinct(StringComparer.Ordinal).ToList();
        var added = new List<SharedFile>();
        var skipped = new List<(string, string)>();
        long now = nowMs ?? FileShareProtocol.NowMs();
        lock (_gate)
        {
            foreach (var raw in paths)
            {
                string path;
                try
                {
                    path = System.IO.Path.GetFullPath(raw.Trim().Trim('"'));
                }
                catch
                {
                    skipped.Add((raw, Tr("路径无效", "Invalid path")));
                    continue;
                }
                if (_stat(path) is not { } stat)
                {
                    skipped.Add((raw, Tr("文件不存在（只能分享文件，不能分享文件夹）", "File not found (only files can be shared, not folders)")));
                    continue;
                }
                var existing = _shares.FirstOrDefault(s => PathEquals(s.Path, path));
                if (existing is not null)
                {
                    existing.AllDevices = allDevices;
                    existing.DeviceIds = [.. ids];
                    added.Add(existing.Clone());
                    continue;
                }
                if (_shares.Count >= MaxShares)
                {
                    skipped.Add((raw, Tr($"最多分享 {MaxShares} 个文件", $"You can share up to {MaxShares} files")));
                    continue;
                }
                var share = new SharedFile
                {
                    Id = NewId(),
                    Path = path,
                    SharedMs = now,
                    AllDevices = allDevices,
                    DeviceIds = [.. ids],
                    Size = stat.Size,
                    ModifiedTicks = stat.ModifiedTicks,
                    Online = true
                };
                _shares.Add(share);
                added.Add(share.Clone());
            }
        }
        if (added.Count > 0) SaveAndNotify();
        return (added, skipped);
    }

    public bool Remove(string id)
    {
        bool removed;
        lock (_gate) removed = _shares.RemoveAll(s => s.Id == id) > 0;
        if (removed) SaveAndNotify();
        return removed;
    }

    public bool SetAudience(string id, bool allDevices, IEnumerable<string> deviceIds)
    {
        lock (_gate)
        {
            var s = _shares.FirstOrDefault(x => x.Id == id);
            if (s is null) return false;
            s.AllDevices = allDevices;
            s.DeviceIds = deviceIds.Where(FileShareProtocol.IsValidDeviceId).Distinct(StringComparer.Ordinal).ToList();
        }
        SaveAndNotify();
        return true;
    }

    /// <summary>重新检查每个文件是否还在原路径、是否变成了新版本；有变化时返回 true 并保存。</summary>
    public bool Refresh()
    {
        bool changed = false, persist = false;
        List<SharedFile> items;
        lock (_gate) items = [.. _shares];
        // 读文件状态不持锁（网络盘可能较慢）
        var stats = items.Select(s => (Share: s, Stat: _stat(s.Path))).ToList();
        lock (_gate)
        {
            foreach (var (s, stat) in stats)
            {
                bool online = stat is not null;
                if (s.Online != online) { s.Online = online; changed = true; }
                if (stat is { } st && st != s.Stat)
                {
                    s.Size = st.Size;
                    s.ModifiedTicks = st.ModifiedTicks;
                    s.Sha256 = null;
                    changed = persist = true;
                }
            }
        }
        if (persist) Save();
        if (changed) Changed?.Invoke();
        return changed;
    }

    /// <summary>需要计算校验值的分享（在线、还没有校验值）；没有时返回 null。</summary>
    public SharedFile? NextHashJob()
    {
        lock (_gate) return _shares.FirstOrDefault(s => s.Online && s.Sha256 is null)?.Clone();
    }

    /// <summary>登记校验值：只有文件版本仍是计算时的版本才生效。</summary>
    public bool CompleteHash(string id, FileStat stat, string sha256)
    {
        lock (_gate)
        {
            var s = _shares.FirstOrDefault(x => x.Id == id);
            if (s is null || s.Stat != stat || !FileShareProtocol.IsValidSha256(sha256)) return false;
            s.Sha256 = sha256;
        }
        SaveAndNotify();
        return true;
    }

    /// <summary>某台设备能看到的文件（分享对象包含它）。</summary>
    public List<RemoteFileInfo> ListFor(string? deviceId)
    {
        lock (_gate)
        {
            return _shares.Where(s => s.Allows(deviceId)).Select(s => new RemoteFileInfo
            {
                Id = s.Id,
                Name = s.Name,
                Size = s.Size,
                ModifiedMs = TicksToMs(s.ModifiedTicks),
                SharedMs = s.SharedMs,
                Online = s.Online,
                Sha256 = s.Online ? s.Sha256 : null
            }).ToList();
        }
    }

    /// <summary>
    /// 检查 <paramref name="deviceId"/> 能否从 <paramref name="offset"/> 开始下载 <paramref name="fileId"/> 的 <paramref name="expectedSha256"/> 版本。
    /// 文件不存在与未分享给该设备返回同一错误码。
    /// </summary>
    public ShareOpenResult CheckDownload(string? deviceId, string? fileId, string? expectedSha256, long offset)
    {
        SharedFile? s;
        lock (_gate) s = _shares.FirstOrDefault(x => x.Id == fileId && x.Allows(deviceId))?.Clone();
        if (s is null) return ShareOpenResult.Fail(FileShareProtocol.ErrorNotFound);
        // 请求时再看一次文件，及时发现刚刚被移动或修改
        var stat = _stat(s.Path);
        if (stat is null)
        {
            Refresh();
            return ShareOpenResult.Fail(FileShareProtocol.ErrorOffline);
        }
        if (stat.Value != s.Stat)
        {
            Refresh();
            return ShareOpenResult.Fail(FileShareProtocol.ErrorChanged);
        }
        if (s.Sha256 is null) return ShareOpenResult.Fail(FileShareProtocol.ErrorNotReady);
        if (expectedSha256 is not null && expectedSha256 != s.Sha256) return ShareOpenResult.Fail(FileShareProtocol.ErrorChanged);
        if (offset < 0 || offset > s.Size) return ShareOpenResult.Fail(FileShareProtocol.ErrorRange);
        return new ShareOpenResult(null, s);
    }

    /// <summary>记录一次完整下载（同一设备只保留最近一次）。</summary>
    public void RecordDownload(string id, string deviceId, string name, long? nowMs = null)
    {
        lock (_gate)
        {
            var s = _shares.FirstOrDefault(x => x.Id == id);
            if (s is null) return;
            s.Downloads.RemoveAll(d => d.DeviceId == deviceId);
            s.Downloads.Insert(0, new DownloadRecord { DeviceId = deviceId, Name = Clip(name, 64), TimeMs = nowMs ?? FileShareProtocol.NowMs() });
            if (s.Downloads.Count > MaxDownloadRecords) s.Downloads.RemoveRange(MaxDownloadRecords, s.Downloads.Count - MaxDownloadRecords);
        }
        SaveAndNotify();
    }

    // ---------------- 设备名 ----------------

    /// <summary>记住设备名（发现服务里出现过的设备，供选择分享对象时显示离线设备）。有变化时返回 true。</summary>
    public bool RememberDevices(IEnumerable<(string Id, string Name)> devices)
    {
        bool changed = false;
        lock (_gate)
        {
            foreach (var (id, name) in devices)
            {
                if (!FileShareProtocol.IsValidDeviceId(id) || string.IsNullOrWhiteSpace(name)) continue;
                var clipped = Clip(name.Trim(), 64);
                if (_knownDevices.TryGetValue(id, out var old) && old == clipped) continue;
                _knownDevices[id] = clipped;
                changed = true;
            }
        }
        if (changed) Save();
        return changed;
    }

    public Dictionary<string, string> KnownDevices()
    {
        lock (_gate) return new Dictionary<string, string>(_knownDevices, StringComparer.Ordinal);
    }

    // ---------------- 持久化 ----------------

    private void SaveAndNotify()
    {
        Save();
        Changed?.Invoke();
    }

    private void Save()
    {
        if (_filePath is null) return;
        try
        {
            string json;
            lock (_gate) json = JsonSerializer.Serialize(new ShareData { Shares = _shares, KnownDevices = _knownDevices }, JsonOptions);
            JsonFileStore.WriteAtomically(_filePath, json);
        }
        catch
        {
            // 写入失败不影响运行
        }
    }

    private static ShareData Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                return JsonSerializer.Deserialize<ShareData>(File.ReadAllText(path), JsonOptions) ?? new ShareData();
            }
        }
        catch
        {
        }
        return new ShareData();
    }

    private sealed class ShareData
    {
        public List<SharedFile> Shares { get; set; } = [];
        public Dictionary<string, string> KnownDevices { get; set; } = [];
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private static bool PathEquals(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static long TicksToMs(long ticks) =>
        ticks <= DateTime.MinValue.Ticks ? 0 : new DateTimeOffset(ticks, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>后台逐个计算分享文件的 SHA-256（流式读取，不整文件读入内存）。</summary>
public sealed class ShareHasher : IAsyncDisposable
{
    private readonly ShareStore _store;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Task _loop;

    public ShareHasher(ShareStore store)
    {
        _store = store;
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>正在计算的分享 id（界面显示“正在计算校验值”）。</summary>
    public string? CurrentId { get; private set; }

    /// <summary>有新文件或文件变化时调用，唤醒后台计算。</summary>
    public void Kick()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            var job = _store.NextHashJob();
            if (job is null)
            {
                try { await _signal.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            CurrentId = job.Id;
            try
            {
                var (stat, sha) = await ComputeAsync(job.Path, ct).ConfigureAwait(false);
                if (stat is { } st && sha is not null && !_store.CompleteHash(job.Id, st, sha))
                {
                    // 计算期间文件变了：刷新状态后下一轮重新计算
                    _store.Refresh();
                }
                else if (stat is null)
                {
                    _store.Refresh();
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // 读取失败（被占用等）：稍后重试
                try { await Task.Delay(3000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
            finally
            {
                CurrentId = null;
            }
        }
    }

    /// <summary>计算文件 SHA-256，并确认计算前后版本没变；变了返回 (null, null)。</summary>
    public static async Task<(FileStat? Stat, string? Sha256)> ComputeAsync(string path, CancellationToken ct)
    {
        var before = FileStat.Of(path);
        if (before is null) return (null, null);
        string sha = await Sha256OfFileAsync(path, ct).ConfigureAwait(false);
        var after = FileStat.Of(path);
        return after == before ? (before, sha) : (null, null);
    }

    public static async Task<string> Sha256OfFileAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete, FileShareProtocol.ChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _loop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
