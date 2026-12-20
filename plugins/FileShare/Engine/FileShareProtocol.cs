using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSharePlugin.Engine;

/// <summary>
/// 文件分享协议 v1（TCP 39730，每条连接一个请求）。控制帧 = 4 字节小端长度 + UTF-8 JSON：
/// <list type="bullet">
/// <item><c>list</c>（接收方 → 分享方，带自身设备 ID）→ <c>files</c>：只列出分享对象包含该设备的文件（只有文件名，不含路径）；</item>
/// <item><c>get</c>（带 file_id、期望的 sha256 与续传偏移 offset）→ <c>file</c>（总大小、sha256、offset）后紧跟 offset 到文件末尾的原始字节；</item>
/// <item>任何错误回 <c>error</c>（code + 说明）后关闭连接。</item>
/// </list>
/// 分享方不接受任何路径参数，只按自己分享列表里的 file_id 查找文件，因此不存在路径穿越。
/// </summary>
public static class FileShareProtocol
{
    public const int DefaultPort = 39730;
    public const string Magic = "ETFILE";
    public const int Version = 1;

    /// <summary>请求帧（list / get）上限：只有几百字节。</summary>
    public const int MaxRequestFrameBytes = 64 * 1024;

    /// <summary>应答帧（文件列表）上限。</summary>
    public const int MaxResponseFrameBytes = 8 * 1024 * 1024;

    public const int ConnectTimeoutMs = 5_000;
    public const int HandshakeTimeoutMs = 10_000;
    /// <summary>传输中超过该时长没有任何进展即视为断开。</summary>
    public const int IdleTimeoutMs = 30_000;

    /// <summary>同时处理的入站连接上限（总数 / 每个来源 IP；3.0 起支持多路并发分段下载）。</summary>
    public const int MaxConnections = 64;
    public const int MaxConnectionsPerIp = 16;

    public const int ChunkBytes = 256 * 1024;

    /// <summary>启用多路并发分段下载的剩余大小阈值（2 MiB）。</summary>
    public const long ParallelThresholdBytes = 2 * 1024 * 1024;

    /// <summary>多路并发分段下载的默认并发连接数。</summary>
    public const int DefaultParallelStreams = 4;

    /// <summary>每个并发分段的长度（1 MiB）。</summary>
    public const int RangeChunkBytes = 1024 * 1024;

    /// <summary>单个并发分段的空闲超时（毫秒，早于 30s 发现卡死连接并自动重连）。</summary>
    public const int ChunkIdleTimeoutMs = 12_000;

    /// <summary>弱网瞬断时的自动重试次数。</summary>
    public const int MaxAutoRetries = 3;

    /// <summary>服务端能力标识：支持 <c>get</c> 带 <c>length</c> 范围请求。</summary>
    public const string CapabilityRange = "range";

    public const string TypeList = "list";
    public const string TypeFiles = "files";
    public const string TypeGet = "get";
    public const string TypeFile = "file";
    public const string TypeError = "error";

    public const string ErrorVersion = "version";
    public const string ErrorBadRequest = "bad_request";
    /// <summary>文件不存在或没有分享给该设备（两者不区分，避免泄露分享列表）。</summary>
    public const string ErrorNotFound = "not_found";
    public const string ErrorOffline = "offline";
    /// <summary>分享方正在计算校验值。</summary>
    public const string ErrorNotReady = "not_ready";
    /// <summary>文件内容已变化（与请求里的 sha256 不一致）。</summary>
    public const string ErrorChanged = "changed";
    public const string ErrorRange = "range";
    public const string ErrorIo = "io";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static bool IsValidDeviceId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length is >= 8 and <= 64 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static bool IsValidFileId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length is >= 8 and <= 64 && id.All(char.IsAsciiLetterOrDigit);

    public static bool IsValidSha256(string? hex) =>
        hex is { Length: 64 } && hex.All(char.IsAsciiHexDigitLower);

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static byte[] Encode(FileMessage message)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        return frame;
    }

    public static async Task WriteAsync(Stream stream, FileMessage message, CancellationToken ct)
    {
        var frame = Encode(message);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读一帧；对方关闭连接返回 null；长度非法或 JSON 无效时抛出 <see cref="InvalidDataException"/>。</summary>
    public static async Task<FileMessage?> ReadAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactlyOrEofAsync(stream, header, ct).ConfigureAwait(false)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxBytes) throw new InvalidDataException(Tr($"帧长度无效：{length}", $"Invalid frame length: {length}"));
        var body = new byte[length];
        if (!await ReadExactlyOrEofAsync(stream, body, ct).ConfigureAwait(false)) throw new EndOfStreamException(ClosedMidFrameText);
        return Decode(body);
    }

    public static FileMessage Decode(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize<FileMessage>(json, JsonOptions) ?? throw new InvalidDataException(Tr("空消息", "Empty message"));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Tr("消息格式无效", "Invalid message format"), ex);
        }
    }

    private static string ClosedMidFrameText => Tr("连接在帧中途关闭", "Connection closed in the middle of a frame");

    private static async Task<bool> ReadExactlyOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new EndOfStreamException(ClosedMidFrameText);
            }
            read += n;
        }
        return true;
    }

    /// <summary>错误码对应的中文说明（接收方界面使用）。</summary>
    public static string DescribeError(string? code, string? message) => code switch
    {
        ErrorNotFound => Tr("对方已取消分享或不再分享给你", "The sharer stopped sharing this file or no longer shares it with you"),
        ErrorOffline => Tr("文件已离线（分享端已移动或删除该文件）", "File is offline (the sharer moved or deleted it)"),
        ErrorNotReady => Tr("分享端正在计算校验值，请稍后再试", "The sharer is still computing the checksum, try again later"),
        ErrorChanged => Tr("文件内容已更新，请刷新后重新下载", "The file has changed, refresh and download again"),
        ErrorVersion => Tr("双方插件版本不兼容", "The plugin versions on the two devices aren't compatible"),
        ErrorRange => Tr("续传位置无效", "Invalid resume position"),
        ErrorIo => string.IsNullOrWhiteSpace(message) ? Tr("分享端读取文件失败", "The sharer couldn't read the file")
            : Tr($"分享端读取文件失败：{message}", $"The sharer couldn't read the file: {message}"),
        _ => string.IsNullOrWhiteSpace(message) ? Tr("请求失败", "Request failed") : message
    };
}

public sealed class FileMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("magic")] public string? Magic { get; set; }
    [JsonPropertyName("v")] public int? V { get; set; }
    [JsonPropertyName("device_id")] public string? DeviceId { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("file_id")] public string? FileId { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("offset")] public long? Offset { get; set; }
    /// <summary>3.0 起：范围请求长度（字节；缺省表示从 offset 到文件末尾）。服务端支持时在 file 回复中原样回显。</summary>
    [JsonPropertyName("length")] public long? Length { get; set; }
    [JsonPropertyName("size")] public long? Size { get; set; }
    [JsonPropertyName("files")] public List<RemoteFileInfo>? Files { get; set; }
    [JsonPropertyName("capabilities")] public List<string>? Capabilities { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }

    public static FileMessage Error(string code, string? message = null) => new() { Type = FileShareProtocol.TypeError, Code = code, Message = message };
}

/// <summary>分享方列给某台设备的一个文件（只有文件名，不含路径）。</summary>
public sealed class RemoteFileInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("modified_ms")] public long ModifiedMs { get; set; }
    [JsonPropertyName("shared_ms")] public long SharedMs { get; set; }
    [JsonPropertyName("online")] public bool Online { get; set; }
    /// <summary>小写十六进制 SHA-256；分享方还在计算时为 null。</summary>
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
}
