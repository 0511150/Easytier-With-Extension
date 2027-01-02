using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

/// <summary>
/// FileSync 协议 v1（ETSYNC）：
/// 帧格式 = 4 字节小端长度 + UTF-8 JSON；
/// <c>get_chunk</c> 应答与 <c>put_chunk</c> 请求在 JSON 帧之后紧跟 <c>chunk_len</c> 字节二进制块。
/// 支持 HMAC-SHA256 挑战-响应鉴权与连接复用。
/// </summary>
public static class SyncProtocol
{
    public const string Magic = "ETSYNC";
    public const string GatewayService = "file-sync";
    public const int Version = 1;

    public const int ConnectTimeoutMs = 5_000;
    public const int HandshakeTimeoutMs = 10_000;
    public const int ChunkIdleTimeoutMs = 15_000;
    public const int MaxFrameBytes = 16 * 1024 * 1024;
    public const int MaxChunkBytes = 4 * 1024 * 1024;
    public const int DefaultChunkBytes = 1024 * 1024;
    public const long ParallelThresholdBytes = 2 * 1024 * 1024;
    public const int MaxAutoRetries = 3;
    public const int MaxConnections = 64;
    public const int MaxConnectionsPerIp = 24;

    public const string TypeHello = "hello";
    public const string TypeAuthOk = "auth_ok";
    public const string TypePing = "ping";
    public const string TypePong = "pong";
    public const string TypeScan = "scan";
    public const string TypeFiles = "files";
    public const string TypeHashBatch = "hash_batch";
    public const string TypeHashes = "hashes";
    public const string TypeGetChunk = "get_chunk";
    public const string TypeChunk = "chunk";
    public const string TypePutInit = "put_init";
    public const string TypePutInitOk = "put_init_ok";
    public const string TypePutChunk = "put_chunk";
    public const string TypePutChunkOk = "put_chunk_ok";
    public const string TypePutCommit = "put_commit";
    public const string TypePutCommitOk = "put_commit_ok";
    public const string TypeDelete = "delete_file";
    public const string TypeDeleteOk = "delete_ok";
    public const string TypeFsRoots = "fs_roots";
    public const string TypeFsRootsOk = "fs_roots_ok";
    public const string TypeFsList = "fs_list";
    public const string TypeFsListOk = "fs_list_ok";
    public const string TypeFsMkdir = "fs_mkdir";
    public const string TypeFsMkdirOk = "fs_mkdir_ok";
    public const string TypeFsWalk = "fs_walk";
    public const string TypeFsWalkOk = "fs_walk_ok";
    public const string TypeFsRename = "fs_rename";
    public const string TypeFsRenameOk = "fs_rename_ok";
    public const string TypeFsDelete = "fs_delete";
    public const string TypeFsDeleteOk = "fs_delete_ok";
    public const string TypeError = "error";

    public const string ErrorVersion = "version";
    public const string ErrorUntrusted = "untrusted";
    public const string ErrorBadRequest = "bad_request";
    public const string ErrorNotFound = "not_found";
    public const string ErrorChanged = "changed";
    public const string ErrorHashMismatch = "hash_mismatch";
    public const string ErrorIo = "io";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static bool IsValidDeviceId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length is >= 8 and <= 64 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

    public static bool IsValidSha256(string? hex) =>
        hex is { Length: 64 } && hex.All(char.IsAsciiHexDigitLower);

    public static byte[] EncodeFrame(SyncMessage msg)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(msg, JsonOptions);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        return frame;
    }

    public static async Task WriteFrameAsync(Stream stream, SyncMessage msg, CancellationToken ct)
    {
        var frame = EncodeFrame(msg);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task WriteFrameWithPayloadAsync(Stream stream, SyncMessage msg, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        msg.ChunkLen = payload.Length;
        var frame = EncodeFrame(msg);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        if (payload.Length > 0)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<SyncMessage?> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactlyOrEofAsync(stream, lenBuf, ct).ConfigureAwait(false)) return null;
        int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len <= 0 || len > maxBytes)
            throw new InvalidDataException(Tr($"帧长度无效：{len}", $"Invalid frame length: {len}"));

        var body = new byte[len];
        await ReadExactlyAsync(stream, body, ct).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<SyncMessage>(body, JsonOptions)
                ?? throw new InvalidDataException(Tr("空协议帧", "Empty protocol frame"));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Tr("协议 JSON 无效", "Invalid protocol JSON"), ex);
        }
    }

    public static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException(Tr("连接在数据中途断开", "Connection closed mid-stream"));
            read += n;
        }
    }

    private static async Task<bool> ReadExactlyOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new EndOfStreamException(Tr("连接在帧中途断开", "Connection closed mid-frame"));
            }
            read += n;
        }
        return true;
    }

    public static string DescribeError(string? code, string? message) => code switch
    {
        ErrorUntrusted => Tr("对方网络未设为完全信任", "Network not marked as fully trusted"),
        ErrorVersion => Tr("双方同步协议版本不兼容", "Incompatible sync protocol version"),
        ErrorNotFound => Tr("对方文件不存在", "Remote file not found"),
        ErrorChanged => Tr("文件内容已变化，请重新预览或同步", "Remote file changed; please preview or sync again"),
        ErrorHashMismatch => Tr("数据块 SHA-256 校验失败", "Chunk SHA-256 checksum mismatch"),
        ErrorIo => string.IsNullOrWhiteSpace(message) ? Tr("对方文件读写失败", "Remote I/O error") : Tr($"对方读写失败：{message}", $"Remote I/O error: {message}"),
        _ => string.IsNullOrWhiteSpace(message) ? Tr("同步请求失败", "Sync request failed") : message
    };
}

public sealed class SyncException(string? code, string message) : Exception(message)
{
    public string? Code { get; } = code;
}

public sealed class SyncMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("magic")] public string? Magic { get; set; }
    [JsonPropertyName("v")] public int? V { get; set; }
    [JsonPropertyName("device_id")] public string? DeviceId { get; set; }
    [JsonPropertyName("device_name")] public string? DeviceName { get; set; }
    [JsonPropertyName("folder_name")] public string? FolderName { get; set; }
    [JsonPropertyName("file_count")] public int? FileCount { get; set; }
    [JsonPropertyName("client_nonce")] public string? ClientNonce { get; set; }
    [JsonPropertyName("server_nonce")] public string? ServerNonce { get; set; }
    [JsonPropertyName("auth_required")] public bool? AuthRequired { get; set; }
    [JsonPropertyName("trusted_peer")] public bool? TrustedPeer { get; set; }
    [JsonPropertyName("proof")] public string? Proof { get; set; }
    [JsonPropertyName("caps")] public List<string>? Caps { get; set; }

    [JsonPropertyName("ignore_rules")] public string? IgnoreRules { get; set; }
    [JsonPropertyName("include_rules")] public string? IncludeRules { get; set; }
    [JsonPropertyName("files")] public List<FileEntry>? Files { get; set; }
    [JsonPropertyName("paths")] public List<string>? Paths { get; set; }
    [JsonPropertyName("hashes")] public Dictionary<string, string>? Hashes { get; set; }

    [JsonPropertyName("rel_path")] public string? RelPath { get; set; }
    [JsonPropertyName("transfer_key")] public string? TransferKey { get; set; }
    [JsonPropertyName("size")] public long? Size { get; set; }
    [JsonPropertyName("mtime_ms")] public long? MtimeMs { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("chunk_size")] public int? ChunkSize { get; set; }
    [JsonPropertyName("chunk_index")] public int? ChunkIndex { get; set; }
    [JsonPropertyName("total_chunks")] public int? TotalChunks { get; set; }
    [JsonPropertyName("completed_chunks")] public List<int>? CompletedChunks { get; set; }
    [JsonPropertyName("offset")] public long? Offset { get; set; }
    [JsonPropertyName("chunk_len")] public int? ChunkLen { get; set; }
    [JsonPropertyName("chunk_sha256")] public string? ChunkSha256 { get; set; }

    [JsonPropertyName("backup_existing")] public bool? BackupExisting { get; set; }
    [JsonPropertyName("session_tag")] public string? SessionTag { get; set; }
    [JsonPropertyName("backup_path")] public string? BackupPath { get; set; }
    [JsonPropertyName("base_dir")] public string? BaseDir { get; set; }
    [JsonPropertyName("fs_path")] public string? FsPath { get; set; }
    [JsonPropertyName("parent_path")] public string? ParentPath { get; set; }
    [JsonPropertyName("is_dir")] public bool? IsDir { get; set; }
    [JsonPropertyName("fs_roots")] public List<FsRootEntry>? FsRoots { get; set; }
    [JsonPropertyName("fs_entries")] public List<FsItemEntry>? FsEntries { get; set; }
    [JsonPropertyName("default_path")] public string? DefaultPath { get; set; }
    [JsonPropertyName("new_name")] public string? NewName { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }

    public static SyncMessage Error(string code, string? message = null) =>
        new() { Type = SyncProtocol.TypeError, Code = code, Message = message };
}
