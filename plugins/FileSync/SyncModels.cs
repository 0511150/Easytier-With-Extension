using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Ipc;
using FileSyncPlugin.Engine;

namespace FileSyncPlugin;

public enum SyncDirection
{
    Bidirectional,
    Push,
    Pull
}

public enum ConflictPolicy
{
    Report,
    KeepBoth,
    NewerWithBackup
}

public enum SyncTargetKind
{
    EasyTierPeer = 0,
    LocalFolder = 2
}

public enum SyncActionKind
{
    Upload,
    Download,
    DeleteLocal,
    DeleteRemote,
    Conflict,
    Skip
}

public enum ConflictResolution
{
    KeepLocal,
    KeepRemote,
    KeepBoth
}

public enum SyncItemStatus
{
    Pending,
    Running,
    Done,
    Failed,
    Conflict,
    Skipped
}

public enum SyncPhase
{
    Idle,
    Scanning,
    Hashing,
    Syncing,
    Done,
    Cancelled,
    Error
}

public sealed class SyncTarget
{
    [JsonPropertyName("kind")] public SyncTargetKind Kind { get; set; } = SyncTargetKind.EasyTierPeer;
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("host")] public string? Host { get; set; }
    [JsonPropertyName("port")] public int Port { get; set; } = PortGatewayProtocol.Port;
    [JsonPropertyName("use_gateway")] public bool UseGateway { get; set; } = true;
    [JsonPropertyName("local_path")] public string? LocalPath { get; set; }
    [JsonPropertyName("peer_device_id")] public string? PeerDeviceId { get; set; }
    [JsonPropertyName("network_id")] public string? NetworkId { get; set; }

    public SyncTarget Clone() => new()
    {
        Kind = Kind,
        Id = Id,
        Label = Label,
        Host = Host,
        Port = PortGatewayProtocol.Port,
        UseGateway = true,
        LocalPath = LocalPath,
        PeerDeviceId = PeerDeviceId,
        NetworkId = NetworkId
    };

    public string StableKey() => Kind switch
    {
        SyncTargetKind.LocalFolder => $"local:{PathKey(LocalPath)}",
        SyncTargetKind.EasyTierPeer => $"et:{PeerDeviceId ?? Host ?? Id}",
        _ => Id
    };

    private static string PathKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
        }
        catch
        {
            return path.Trim();
        }
    }
}

public sealed class SyncProfile
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("local_folder")] public string LocalFolder { get; set; } = string.Empty;
    [JsonPropertyName("target")] public SyncTarget? Target { get; set; }
    [JsonPropertyName("direction")] public SyncDirection Direction { get; set; } = SyncDirection.Bidirectional;
    [JsonPropertyName("delete_extra")] public bool DeleteExtra { get; set; }
    [JsonPropertyName("conflict_policy")] public ConflictPolicy ConflictPolicy { get; set; } = ConflictPolicy.Report;
    [JsonPropertyName("ignore_rules")] public string IgnoreRules { get; set; } = "debug/, *.tmp";
    [JsonPropertyName("include_rules")] public string IncludeRules { get; set; } = string.Empty;
    [JsonPropertyName("auto_sync")] public bool AutoSync { get; set; }
    [JsonPropertyName("auto_interval_sec")] public int AutoIntervalSec { get; set; } = 30;
    [JsonPropertyName("last_sync_utc")] public string? LastSyncUtc { get; set; }
    [JsonPropertyName("last_summary")] public string? LastSummary { get; set; }
}

public sealed class SyncSettings
{
    public const int MaxProfiles = 30;

    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("current_local_folder")] public string CurrentLocalFolder { get; set; } = string.Empty;
    [JsonPropertyName("profiles")] public List<SyncProfile> Profiles { get; set; } = [];

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(DeviceId) || DeviceId.Length < 8)
            DeviceId = Guid.NewGuid().ToString("N");
        Profiles ??= [];
        if (Profiles.Count > MaxProfiles)
            Profiles = Profiles.Take(MaxProfiles).ToList();
        if (string.IsNullOrWhiteSpace(CurrentLocalFolder))
        {
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            CurrentLocalFolder = string.IsNullOrWhiteSpace(docs)
                ? Path.Combine(AppContext.BaseDirectory, "sync_folder")
                : Path.Combine(docs, "EasyTierFileSync");
        }
    }
}

public sealed record FileEntry(
    [property: JsonPropertyName("rel_path")] string RelPath,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("mtime_ms")] long MtimeMs,
    [property: JsonPropertyName("sha256")] string? Sha256 = null);

public sealed record BaselineEntry(
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("mtime_ms")] long MtimeMs,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed class SyncPlanItem
{
    public string RelPath { get; init; } = string.Empty;
    public SyncActionKind Action { get; set; }
    public SyncItemStatus Status { get; set; } = SyncItemStatus.Pending;
    public FileEntry? LocalFile { get; set; }
    public FileEntry? RemoteFile { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? Error { get; set; }
    public long TransferredBytes { get; set; }
    public long TotalBytes { get; set; }
    public long ResumedBytes { get; set; }
    public int ActiveChunks { get; set; }
    public int TotalChunks { get; set; }
    public double? Progress { get; set; }
    public string? ConflictCopyPath { get; set; }
    public bool HashVerified { get; set; }
    public string? BackupPath { get; set; }
    public bool? DeleteLocalSide { get; set; }
}

public sealed class SyncProgressSnapshot
{
    public bool Running { get; init; }
    public bool DryRun { get; init; }
    public SyncPhase Phase { get; init; } = SyncPhase.Idle;
    public int CompletedFiles { get; init; }
    public int TotalFiles { get; init; }
    public long TransferredBytes { get; init; }
    public long TotalBytes { get; init; }
    public long ResumedBytes { get; init; }
    public double SpeedBytesPerSec { get; init; }
    public double? EtaSeconds { get; init; }
    public string ActiveFileSummary { get; init; } = string.Empty;
    public int ErrorCount { get; init; }
    public int ConflictCount { get; init; }
    public int SkippedCount { get; init; }
    public int ActiveStreams { get; init; }
}

public sealed record SyncLogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Category,
    string Message,
    string? Detail = null);

public readonly record struct TransferProgress(
    string RelPath,
    long TransferredBytes,
    long TotalBytes,
    long ResumedBytes,
    int ActiveChunks,
    int TotalChunks);

/// <summary>每个同步任务的实时运行状态（内存态）。</summary>
public sealed class SyncTaskRuntimeState
{
    public string TaskId { get; init; } = string.Empty;
    public SyncProgressSnapshot Progress { get; set; } = new();
    public List<SyncPlanItem> Items { get; set; } = [];
    public string? LastError { get; set; }
    public bool LastDryRun { get; set; }
    public long LastAutoTick { get; set; }

    public int ConflictCount => Items.Count(i => i.Status == SyncItemStatus.Conflict);
    public int PendingCount => Items.Count(i =>
        i.Action is SyncActionKind.Upload or SyncActionKind.Download or SyncActionKind.DeleteLocal or SyncActionKind.DeleteRemote
        && i.Status != SyncItemStatus.Done);
}

/// <summary>新建 / 编辑同步任务浮层的草稿状态。</summary>
public sealed class TaskDraft
{
    public string? EditingTaskId { get; set; }
    /// <summary><c>"et"</c> / <c>"local"</c></summary>
    public string Mode { get; set; } = "et";
    public string Name { get; set; } = string.Empty;
    public string LocalFolder { get; set; } = string.Empty;
    public string TargetPeerId { get; set; } = string.Empty;
    public string TargetLocalFolder { get; set; } = string.Empty;
    public SyncDirection Direction { get; set; } = SyncDirection.Bidirectional;
    public bool DeleteExtra { get; set; }
    public bool AutoSync { get; set; }
    public int AutoIntervalSec { get; set; } = 30;
    public bool AdvancedExpanded { get; set; }
    public ConflictPolicy ConflictPolicy { get; set; } = ConflictPolicy.Report;
    public string IgnoreRules { get; set; } = "debug/, *.tmp";
    public string IncludeRules { get; set; } = string.Empty;
}

/// <summary>双栏文件浏览器单侧面板状态。</summary>
public sealed class FilePaneState
{
    public const int DefaultPageSize = 10;

    public string CurrentPath { get; set; } = string.Empty;
    public string? ParentPath { get; set; }
    public Stack<string> BackHistory { get; } = new();
    public List<FsRootEntry> Roots { get; set; } = [];
    public List<FsItemEntry> Entries { get; set; } = [];
    public HashSet<string> SelectedNames { get; } = new(StringComparer.Ordinal);
    public int Page { get; set; }
    public bool Loading { get; set; }
    public string? Error { get; set; }
    public string? RenamingName { get; set; }
}

/// <summary>新建文件夹浮层草稿。</summary>
public sealed class NewFolderDraft
{
    public bool IsRemote { get; set; }
    public string ParentPath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}
