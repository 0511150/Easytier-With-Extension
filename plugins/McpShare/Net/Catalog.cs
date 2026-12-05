using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using McpShare.Mcp;
using McpShare.Model;

namespace McpShare.Net;

/// <summary>
/// 设备目录协议（HTTP + JSON）。插件不在虚拟网上开任何端口：对端连宿主的 TCP 65000，先发网关前导一行再说 HTTP，
/// 目录用服务名 <see cref="GatewayService"/>，每个发布的服务用 <see cref="ServiceName"/>。
/// </summary>
public static class CatalogProtocol
{
    /// <summary>目录的网关服务名（等于插件 ID）。</summary>
    public const string GatewayService = "mcp-share";
    /// <summary>3：经宿主统一端口网关接入，目录里的服务给网关服务名而不是端口（1.5.0 起）；2：按设备配对、各服务占虚拟 IP 端口（1.1.0–1.4.x，不兼容）；1：按服务申请（1.0.x，不兼容）。</summary>
    public const int Version = 3;
    public const string DeviceIdHeader = "X-EtMcp-Device";
    public const string DeviceNameHeader = "X-EtMcp-Name";
    /// <summary>配对密钥：目录请求与经挂载转发的 MCP 请求都带上，服务端核对后放行（转发给本机服务前去掉）。</summary>
    public const string KeyHeader = "X-EtMcp-Key";

    /// <summary>本机 127.0.0.1 上挂载端口的起点（不用 65000，那是宿主网关的端口）。</summary>
    public const int FirstMountPort = 65001;

    /// <summary>发布服务的网关服务名：<c>mcp-share.&lt;服务 id&gt;</c>（id 只含小写字母、数字、- _，不超过 48 个字符，合乎网关的命名规则）。</summary>
    public static string ServiceName(string serviceId) => GatewayService + "." + serviceId;

    public static bool IsValidDeviceId(string? id) => id is { Length: 32 } && id.All(Uri.IsHexDigit);
}

/// <summary>工具摘要（目录里只给已授权的设备）。</summary>
public sealed class CatalogTool
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

/// <summary>本设备与请求方的共享状态（目录里的 <c>state</c>）。</summary>
public static class CatalogShareState
{
    /// <summary>已配对（或本设备完全信任请求方所在网络）：可以使用全部服务。</summary>
    public const string Shared = "shared";
    /// <summary>已配对，但本设备暂停了与请求方的共享。</summary>
    public const string Paused = "paused";
    /// <summary>没有配对（或密钥不符）。</summary>
    public const string None = "none";
}

public sealed class CatalogService
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>http / stdio / cli。</summary>
    public string Kind { get; set; } = "http";
    /// <summary>连宿主网关时先发的服务名（<see cref="CatalogProtocol.ServiceName"/>）。</summary>
    public string Service { get; set; } = string.Empty;
    /// <summary>实际使用的服务名：对方给的必须是本插件的服务名（<c>mcp-share.</c> 开头），否则按服务 id 推出。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string GatewayName => Service.StartsWith(CatalogProtocol.GatewayService + ".", StringComparison.Ordinal) ? Service : CatalogProtocol.ServiceName(Id);
    public string Path { get; set; } = "/mcp";
    /// <summary>发布是否正常（已在宿主网关登记）。</summary>
    public bool Running { get; set; }
    public string? Error { get; set; }
    public string? ServerName { get; set; }
    public int? ToolCount { get; set; }
    public List<CatalogTool>? Tools { get; set; }
    /// <summary>当前使用中的会话数。</summary>
    public int Sessions { get; set; }
}

public sealed class CatalogCli
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    /// <summary>1.2.0 起命令行工具都在 <see cref="CatalogDocument.Services"/> 里，始终为 true（兼容 1.1.x 显示“未发布”的判断）。</summary>
    public bool Published { get; set; } = true;
}

public sealed class CatalogDocument
{
    public int V { get; set; } = CatalogProtocol.Version;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public List<CatalogService> Services { get; set; } = [];
    public List<CatalogCli> Clis { get; set; } = [];
    /// <summary>与请求方的共享状态（<see cref="CatalogShareState"/>）；不是 shared 时没有服务与命令行工具。</summary>
    public string State { get; set; } = CatalogShareState.None;
    /// <summary>本设备完全信任请求方所在的网络（无需配对）。</summary>
    public bool Trusted { get; set; }
}

public sealed class CatalogPairBody
{
    /// <summary>请求方生成的配对密钥（对方同意后双方保存）。</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>自动发起（请求方完全信任该网络）：接收方不信任时静默拒绝，不弹确认。</summary>
    public bool Auto { get; set; }
}

public sealed class CatalogReply
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
}

/// <summary>访问其他设备的目录（连对方宿主的网关端口，先发服务名 <see cref="CatalogProtocol.GatewayService"/>）。</summary>
public static class CatalogClient
{
    private static HttpRequestMessage NewRequest(HttpMethod method, string ip, int gatewayPort, string path, string selfId, string selfName, IPAddress? localBind, string? key, object? body = null)
    {
        var req = new HttpRequestMessage(method, $"http://{ip}:{gatewayPort}{path}");
        req.Options.Set(McpClient.GatewayService, CatalogProtocol.GatewayService);
        if (localBind is not null) req.Options.Set(McpClient.LocalBind, localBind);
        req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceIdHeader, selfId);
        req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceNameHeader, Uri.EscapeDataString(selfName));
        if (!string.IsNullOrEmpty(key)) req.Headers.TryAddWithoutValidation(CatalogProtocol.KeyHeader, key);
        if (body is not null) req.Content = JsonContent.Create(body, options: McpJson.Options);
        return req;
    }

    public static async Task<CatalogDocument> GetAsync(string ip, int gatewayPort, string selfId, string selfName, IPAddress? localBind, string? key, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        using var req = NewRequest(HttpMethod.Get, ip, gatewayPort, "/v1/catalog", selfId, selfName, localBind, key);
        using var resp = await McpClient.Http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<CatalogDocument>(McpJson.Options, cts.Token).ConfigureAwait(false)
               ?? throw new InvalidDataException("目录为空");
    }

    /// <summary>请求与对方配对（对方用户同意或拒绝后返回，最多约 70 秒；对方完全信任本网络时立即同意）。</summary>
    public static Task<CatalogReply> PairAsync(string ip, int gatewayPort, string selfId, string selfName, IPAddress? localBind, string key, bool auto, CancellationToken ct) =>
        PostAsync(ip, gatewayPort, "/v1/pair", selfId, selfName, localBind, key, new CatalogPairBody { Key = key, Auto = auto }, TimeSpan.FromSeconds(75), ct);

    /// <summary>通知对方取消配对。</summary>
    public static Task<CatalogReply> UnpairAsync(string ip, int gatewayPort, string selfId, string selfName, IPAddress? localBind, string key, CancellationToken ct) =>
        PostAsync(ip, gatewayPort, "/v1/unpair", selfId, selfName, localBind, key, new { }, TimeSpan.FromSeconds(8), ct);

    private static async Task<CatalogReply> PostAsync(string ip, int gatewayPort, string path, string selfId, string selfName, IPAddress? localBind, string? key, object body, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var req = NewRequest(HttpMethod.Post, ip, gatewayPort, path, selfId, selfName, localBind, key, body);
            using var resp = await McpClient.Http.SendAsync(req, cts.Token).ConfigureAwait(false);
            var reply = await resp.Content.ReadFromJsonAsync<CatalogReply>(McpJson.Options, cts.Token).ConfigureAwait(false);
            return reply ?? new CatalogReply { Ok = false, Message = $"HTTP {(int)resp.StatusCode}" };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CatalogReply { Ok = false, Message = "对方没有回应" };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return new CatalogReply { Ok = false, Message = McpClient.Describe(ex) };
        }
    }

    public static string DecodeName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        try
        {
            var s = Uri.UnescapeDataString(raw).Trim();
            return s.Length > 64 ? s[..64] : s;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool IsLoopback(IPAddress ip) => IPAddress.IsLoopback(ip) || (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4()));
}
