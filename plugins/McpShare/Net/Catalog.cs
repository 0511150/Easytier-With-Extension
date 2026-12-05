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
    /// <summary>2：目录里的服务不再给端口，改给网关服务名（<see cref="CatalogService.Service"/>）。</summary>
    public const int Version = 2;
    public const string DeviceIdHeader = "X-EtMcp-Device";
    public const string DeviceNameHeader = "X-EtMcp-Name";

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

/// <summary>对请求方的访问状态。</summary>
public static class CatalogAccess
{
    public const string Granted = "granted";
    public const string Ask = "ask";
    public const string Denied = "denied";
}

public sealed class CatalogService
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>http / stdio / cli。</summary>
    public string Kind { get; set; } = "http";
    /// <summary>连宿主网关时先发的服务名（<see cref="CatalogProtocol.ServiceName"/>）。</summary>
    public string Service { get; set; } = string.Empty;
    public string Path { get; set; } = "/mcp";
    /// <summary>发布是否正常（已在网关登记）。</summary>
    public bool Running { get; set; }
    public string? Error { get; set; }
    public string Access { get; set; } = CatalogAccess.Ask;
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
    public bool Published { get; set; }
}

public sealed class CatalogDocument
{
    public int V { get; set; } = CatalogProtocol.Version;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public List<CatalogService> Services { get; set; } = [];
    public List<CatalogCli> Clis { get; set; } = [];
    /// <summary>请求方能否管理本设备（启停发布）。</summary>
    public bool CanManage { get; set; }
}

public sealed class CatalogRequestBody
{
    public string Service { get; set; } = string.Empty;
}

public sealed class CatalogManageBody
{
    /// <summary>publish / unpublish。</summary>
    public string Op { get; set; } = string.Empty;
    /// <summary>服务 id（已有的服务）或 <c>cli:&lt;名称&gt;</c>（发布检测到的 CLI）。</summary>
    public string Target { get; set; } = string.Empty;
}

public sealed class CatalogReply
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
}

/// <summary>访问其他设备的目录（连对方宿主的网关端口，先发服务名 <see cref="CatalogProtocol.GatewayService"/>）。</summary>
public static class CatalogClient
{
    private static HttpRequestMessage NewRequest(HttpMethod method, string ip, int gatewayPort, string path, string selfId, string selfName, IPAddress? localBind, object? body = null)
    {
        var req = new HttpRequestMessage(method, $"http://{ip}:{gatewayPort}{path}");
        req.Options.Set(McpClient.GatewayService, CatalogProtocol.GatewayService);
        if (localBind is not null) req.Options.Set(McpClient.LocalBind, localBind);
        req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceIdHeader, selfId);
        req.Headers.TryAddWithoutValidation(CatalogProtocol.DeviceNameHeader, Uri.EscapeDataString(selfName));
        if (body is not null) req.Content = JsonContent.Create(body, options: McpJson.Options);
        return req;
    }

    public static async Task<CatalogDocument> GetAsync(string ip, int gatewayPort, string selfId, string selfName, IPAddress? localBind, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        using var req = NewRequest(HttpMethod.Get, ip, gatewayPort, "/v1/catalog", selfId, selfName, localBind);
        using var resp = await McpClient.Http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<CatalogDocument>(McpJson.Options, cts.Token).ConfigureAwait(false)
               ?? throw new InvalidDataException("目录为空");
    }

    /// <summary>申请使用对方的服务（对方用户同意或拒绝后返回，最多约 70 秒）。</summary>
    public static Task<CatalogReply> RequestAccessAsync(string ip, int gatewayPort, string selfId, string selfName, IPAddress? localBind, string serviceId, CancellationToken ct) =>
        PostAsync(ip, gatewayPort, "/v1/request", selfId, selfName, localBind, new CatalogRequestBody { Service = serviceId }, TimeSpan.FromSeconds(75), ct);

    public static Task<CatalogReply> ManageAsync(string ip, int gatewayPort, string selfId, string selfName, IPAddress? localBind, string op, string target, CancellationToken ct) =>
        PostAsync(ip, gatewayPort, "/v1/manage", selfId, selfName, localBind, new CatalogManageBody { Op = op, Target = target }, TimeSpan.FromSeconds(20), ct);

    private static async Task<CatalogReply> PostAsync(string ip, int gatewayPort, string path, string selfId, string selfName, IPAddress? localBind, object body, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var req = NewRequest(HttpMethod.Post, ip, gatewayPort, path, selfId, selfName, localBind, body);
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
