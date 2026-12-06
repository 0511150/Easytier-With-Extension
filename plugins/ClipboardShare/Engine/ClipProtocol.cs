using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Engine;

/// <summary>
/// 剪贴板同步协议 v1（TCP，每帧 = 4 字节小端长度 + UTF-8 JSON）。每条连接单向发送剪贴板：
/// 1. 接收方先发 challenge（自身设备 ID、随机 nonce、时钟）；
/// 2. 发送方回 hello：已配对时带 HMAC 证明，首次配对时带新生成的共享密钥 pair_key（接收方需用户同意）；
/// 3. 接收方回 welcome（已有记录的 Id 与时间）或 error；
/// 4. 发送方先补发对方缺少的记录（merge=true）并以 sync_done 结束，之后复制一条发一条，每 10 秒 ping 一次。
/// </summary>
public static class ClipProtocol
{
    public const int DefaultPort = 39710;
    public const string Magic = "ETCLIP";
    public const int Version = 1;

    /// <summary>单条剪贴板内容（文字 UTF-8 或图片 PNG）上限。</summary>
    public const int MaxClipBytes = 20 * 1024 * 1024;
    public const int MaxFrameBytes = 48 * 1024 * 1024;

    /// <summary>握手阶段（鉴权之前的 challenge / hello）单帧上限：这些消息只有几百字节。</summary>
    public const int MaxHandshakeFrameBytes = 64 * 1024;

    /// <summary>帧长度不超过该值时一次分配；更大的帧按实际收到的数据逐步扩容，不按对方声明的长度预先分配。</summary>
    public const int InitialFrameAllocationBytes = 256 * 1024;

    /// <summary>同时处于握手阶段（尚未鉴权）的入站连接上限，超出的新连接直接关闭。</summary>
    public const int MaxPendingInbound = 16;

    /// <summary>同一来源 IP 同时处于握手阶段的入站连接上限。</summary>
    public const int MaxPendingInboundPerIp = 4;

    public const int KeyBytes = 32;

    public const int ConsentTimeoutMs = 60_000;
    public const int HandshakeTimeoutMs = 10_000;
    public const int ConnectTimeoutMs = 5_000;
    public const int PingIntervalMs = 10_000;
    /// <summary>超过该时长没有收到对方任何消息即视为掉线。</summary>
    public const int IdleTimeoutMs = 30_000;

    public const string TypeChallenge = "challenge";
    public const string TypeHello = "hello";
    public const string TypeWelcome = "welcome";
    public const string TypeError = "error";
    public const string TypeClip = "clip";
    public const string TypeSyncDone = "sync_done";
    public const string TypePing = "ping";
    public const string TypePong = "pong";
    public const string TypeOk = "ok";

    public const string ErrorRejected = "rejected";
    public const string ErrorTimeout = "timeout";
    public const string ErrorBusy = "busy";
    public const string ErrorConflict = "conflict";
    public const string ErrorUnpaired = "unpaired";
    public const string ErrorPaused = "paused";
    public const string ErrorMismatch = "mismatch";
    public const string ErrorVersion = "version";

    public const string KindText = "text";
    public const string KindImage = "image";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static long ToUnixMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public static DateTime FromUnixMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    public static async Task WriteAsync(Stream stream, ClipMessage message, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (json.Length > MaxFrameBytes) throw new InvalidDataException(Tr("消息过大", "Message too large"));
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, json.Length);
        json.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>读取一帧；连接正常关闭时返回 null。</summary>
    public static Task<ClipMessage?> ReadAsync(Stream stream, CancellationToken ct) => ReadAsync(stream, MaxFrameBytes, ct);

    /// <summary>
    /// 读取一帧（长度不超过 <paramref name="maxFrameBytes"/>）；连接正常关闭时返回 null。
    /// 大帧按实际收到的数据逐步扩容：对方只发一个很大的长度头时不会让本端立即分配同样大的内存。
    /// </summary>
    public static async Task<ClipMessage?> ReadAsync(Stream stream, int maxFrameBytes, CancellationToken ct)
    {
        var header = new byte[4];
        int read = 0;
        while (read < 4)
        {
            int n = await stream.ReadAsync(header.AsMemory(read), ct);
            if (n == 0)
            {
                if (read == 0) return null;
                throw new EndOfStreamException();
            }
            read += n;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > Math.Min(maxFrameBytes, MaxFrameBytes)) throw new InvalidDataException(Tr("消息长度无效", "Invalid message length"));
        var body = await ReadBodyAsync(stream, length, ct);
        try
        {
            return JsonSerializer.Deserialize<ClipMessage>(body, JsonOptions) ?? throw new InvalidDataException(Tr("消息为空", "Empty message"));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Tr("消息格式错误", "Malformed message"), ex);
        }
    }

    private static async Task<byte[]> ReadBodyAsync(Stream stream, int length, CancellationToken ct)
    {
        var body = new byte[Math.Min(length, InitialFrameAllocationBytes)];
        int filled = 0;
        while (filled < length)
        {
            if (filled == body.Length)
            {
                // 已收满当前缓冲区才扩容（翻倍，不超过声明的长度）
                Array.Resize(ref body, (int)Math.Min(length, (long)body.Length * 2));
            }
            int n = await stream.ReadAsync(body.AsMemory(filled), ct);
            if (n == 0) throw new EndOfStreamException();
            filled += n;
        }
        return body;
    }

    public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    /// <summary>发送方证明自己持有配对密钥：HMAC-SHA256(key, nonce | 发送方 ID | 接收方 ID)。</summary>
    public static string ComputeProof(byte[] key, string nonce, string senderId, string receiverId) =>
        Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{nonce}|{senderId}|{receiverId}")));

    public static bool VerifyProof(byte[] key, string nonce, string senderId, string receiverId, string? proof)
    {
        if (string.IsNullOrEmpty(proof)) return false;
        try
        {
            var expected = Convert.FromBase64String(ComputeProof(key, nonce, senderId, receiverId));
            var actual = Convert.FromBase64String(proof);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static ClipPayload ToPayload(ClipEntry entry) => new()
    {
        Id = entry.Id,
        Kind = entry.Kind == ClipKind.Image ? KindImage : KindText,
        Text = entry.Text,
        Png = entry.Png,
        Width = entry.Width > 0 ? entry.Width : null,
        Height = entry.Height > 0 ? entry.Height : null,
        Time = ToUnixMs(entry.TimeUtc)
    };

    /// <summary>把收到的内容还原为记录；Id 按内容重新计算，内容无效或超过大小上限时返回 null。</summary>
    public static ClipEntry? FromPayload(ClipPayload? payload, DateTime timeUtc, string originId, string originName)
    {
        if (payload is null) return null;
        switch (payload.Kind)
        {
            case KindText when !string.IsNullOrEmpty(payload.Text) && Encoding.UTF8.GetByteCount(payload.Text) <= MaxClipBytes:
                return ClipEntry.FromText(payload.Text, timeUtc, originId, originName);
            case KindImage when payload.Png is { Length: > 8 and <= MaxClipBytes } png:
                return ClipEntry.FromImage(png, Math.Max(0, payload.Width ?? 0), Math.Max(0, payload.Height ?? 0), timeUtc, originId, originName);
            default:
                return null;
        }
    }

    public static string SanitizeName(string? name, string fallback)
    {
        var s = (name ?? string.Empty).Trim();
        if (s.Length == 0) return fallback;
        s = new string(s.Where(c => !char.IsControl(c)).ToArray());
        return s.Length > 64 ? s[..64] : s;
    }

    public static bool IsValidDeviceId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length is >= 8 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}

public sealed class ClipMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("magic")] public string? Magic { get; set; }
    [JsonPropertyName("v")] public int? Version { get; set; }
    [JsonPropertyName("device_id")] public string? DeviceId { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("nonce")] public string? Nonce { get; set; }
    [JsonPropertyName("time")] public long? Time { get; set; }
    [JsonPropertyName("target")] public string? Target { get; set; }
    [JsonPropertyName("proof")] public string? Proof { get; set; }
    [JsonPropertyName("pair_key")] public string? PairKey { get; set; }
    [JsonPropertyName("unpair")] public bool? Unpair { get; set; }
    /// <summary>配对请求由“完全信任该网络”自动发起；接收方不信任来源网络时静默拒绝，不弹窗。旧版本忽略此字段。</summary>
    [JsonPropertyName("auto")] public bool? Auto { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("inventory")] public List<InventoryItem>? Inventory { get; set; }
    [JsonPropertyName("merge")] public bool? Merge { get; set; }
    [JsonPropertyName("clip")] public ClipPayload? Clip { get; set; }
}

public sealed class InventoryItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("t")] public long Time { get; set; }
}

public sealed class ClipPayload
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = ClipProtocol.KindText;
    [JsonPropertyName("text")] public string? Text { get; set; }
    /// <summary>PNG 字节（JSON 中为 base64）。</summary>
    [JsonPropertyName("png")] public byte[]? Png { get; set; }
    [JsonPropertyName("w")] public int? Width { get; set; }
    [JsonPropertyName("h")] public int? Height { get; set; }
    /// <summary>复制时间（发送方时钟，Unix 毫秒）。</summary>
    [JsonPropertyName("t")] public long Time { get; set; }
}

public sealed class ClipSyncException(string message, string? code = null) : Exception(message)
{
    /// <summary>对方返回的错误码（ClipProtocol.Error*）；连接类错误为 null。</summary>
    public string? Code { get; } = code;
}
