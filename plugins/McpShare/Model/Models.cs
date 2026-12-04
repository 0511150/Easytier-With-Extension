using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpShare.Model;

/// <summary>MCP 服务器的传输方式。</summary>
public enum McpTransport
{
    /// <summary>本机命令，经标准输入输出通信。</summary>
    Stdio,
    /// <summary>Streamable HTTP（含旧的 SSE 端点，按 URL 访问）。</summary>
    Http,
    /// <summary>旧的 HTTP + SSE 传输（只读取与原样写回，发布时按 HTTP 转发）。</summary>
    Sse
}

/// <summary>
/// 与应用无关的 MCP 服务器定义：各 AI 应用的配置项读成它，写入时再转换回各自的格式。
/// </summary>
public sealed class McpDefinition
{
    public McpTransport Transport { get; set; } = McpTransport.Stdio;

    // ---- stdio ----
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);
    public string? Cwd { get; set; }

    // ---- http / sse ----
    public string? Url { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsRemote => Transport is McpTransport.Http or McpTransport.Sse;

    public McpDefinition Clone() => new()
    {
        Transport = Transport,
        Command = Command,
        Args = [.. Args],
        Env = new Dictionary<string, string>(Env, StringComparer.Ordinal),
        Cwd = Cwd,
        Url = Url,
        Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase)
    };

    public static McpDefinition ForUrl(string url, McpTransport transport = McpTransport.Http) => new() { Transport = transport, Url = url };

    public static McpDefinition ForCommand(string command, IEnumerable<string>? args = null) =>
        new() { Transport = McpTransport.Stdio, Command = command, Args = args?.ToList() ?? [] };

    /// <summary>用于比较两个定义是否相同（键排序后的 JSON 的 SHA-256 前 16 位）。</summary>
    public string Fingerprint()
    {
        var sb = new StringBuilder();
        sb.Append(Transport).Append('\n');
        if (IsRemote)
        {
            sb.Append(Url).Append('\n');
            foreach (var kv in Headers.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)) sb.Append(kv.Key.ToLowerInvariant()).Append('=').Append(kv.Value).Append('\n');
        }
        else
        {
            sb.Append(Command).Append('\n');
            foreach (var a in Args) sb.Append(a).Append('\u0001');
            sb.Append('\n').Append(Cwd).Append('\n');
            foreach (var kv in Env.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    /// <summary>一行摘要：URL 或命令行。</summary>
    public string Summary() => IsRemote
        ? Url ?? string.Empty
        : string.Join(' ', new[] { Command ?? string.Empty }.Concat(Args).Select(QuoteForDisplay));

    private static string QuoteForDisplay(string s) => s.Length == 0 || s.Any(char.IsWhiteSpace) ? "\"" + s + "\"" : s;
}

/// <summary>某个 AI 应用配置里的一项 MCP。</summary>
public sealed record AppMcpEntry(string AppId, string Name, McpDefinition Definition);

/// <summary>本机在组网里提供的服务种类。</summary>
public enum ServiceKind
{
    /// <summary>本机已有的 HTTP MCP（如 127.0.0.1:65001/mcp），按 HTTP 转发并改写 Host。</summary>
    Http,
    /// <summary>stdio 命令，插件转换为 Streamable HTTP。</summary>
    Stdio,
    /// <summary>命令行工具，插件包装成 MCP（run / help 两个工具）。</summary>
    Cli
}

/// <summary>
/// 本机在组网里提供的服务：各应用里的 MCP、检测到的命令行工具都自动对应一个服务，与本机共享的设备即可使用（没有单独的“发布”）。
/// </summary>
public sealed class LocalService
{
    /// <summary>稳定标识（小写字母、数字、- _），用于目录、授权与应用配置里的名称。</summary>
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ServiceKind Kind { get; set; }

    /// <summary>Http：本机 URL；Stdio：命令定义。</summary>
    public McpDefinition Definition { get; set; } = new();

    /// <summary>Cli：可执行文件完整路径。</summary>
    public string? CliPath { get; set; }
    /// <summary>Cli：说明（显示给远端模型）。</summary>
    public string? CliDescription { get; set; }
    /// <summary>Cli：默认工作目录（缺省为用户主目录）。</summary>
    public string? CliCwd { get; set; }

    /// <summary>
    /// 自动创建：跟随应用里的 MCP 或检测到的命令行工具，对应项不在后自动删除；
    /// 为 false 时是在本插件里“添加”的 MCP（不写入任何应用也保留）。
    /// </summary>
    public bool Auto { get; set; }
    /// <summary>在虚拟 IP 上监听的端口；Http 默认与本机端口相同。</summary>
    public int Port { get; set; }

    /// <summary>对外路径：Http 为原 URL 的路径，其余为 /mcp。</summary>
    [JsonIgnore]
    public string PublicPath => Kind == ServiceKind.Http && Uri.TryCreate(Definition.Url, UriKind.Absolute, out var u)
        ? (string.IsNullOrEmpty(u.PathAndQuery) ? "/" : u.PathAndQuery)
        : "/mcp";
}

/// <summary>已配对（共享）的设备：双方都保存同一个密钥，之后互相使用对方发布的全部服务，长期有效。</summary>
public sealed class PairedDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>配对密钥（64 位十六进制），请求对方时放在 <c>X-EtMcp-Key</c> 头里。</summary>
    public string Key { get; set; } = string.Empty;
    public DateTime PairedAt { get; set; }
    /// <summary>本机暂停了与该设备的共享：对方暂时不能使用本机的服务（本机仍可使用对方的）。</summary>
    public bool Paused { get; set; }

    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static bool IsValidKey(string? key) => key is { Length: 64 } && key.All(Uri.IsHexDigit);
}

/// <summary>挂载：把其他设备发布的服务映射到本机 127.0.0.1。</summary>
public sealed class Mount
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string ServiceId { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    /// <summary>对方服务的端口与路径（对方 IP 由目录随时给出）。</summary>
    public int RemotePort { get; set; }
    public string RemotePath { get; set; } = "/mcp";
    /// <summary>本机 127.0.0.1 上的端口（默认与对方端口相同，被占用时顺延）。</summary>
    public int LocalPort { get; set; }

    [JsonIgnore]
    public string Key => RemoteKey(DeviceId, ServiceId);

    public string LocalUrl => $"http://127.0.0.1:{LocalPort}{RemotePath}";

    public static string RemoteKey(string deviceId, string serviceId) => deviceId + "/" + serviceId;
}

/// <summary>本插件写进某个 AI 应用配置的条目（只管理这些，外部条目只在用户操作时改动）。</summary>
public sealed class AppBinding
{
    public string AppId { get; set; } = string.Empty;
    /// <summary>应用配置里的名称。</summary>
    public string EntryName { get; set; } = string.Empty;
    /// <summary>写入的内容指纹（<see cref="McpDefinition.Fingerprint"/>），用于识别外部修改。</summary>
    public string Fingerprint { get; set; } = string.Empty;
    /// <summary>来源：<c>remote:&lt;设备&gt;/&lt;服务&gt;</c>（组网服务）或 <c>copy</c>（从其他应用复制的本机定义）。</summary>
    public string Source { get; set; } = "copy";
}

/// <summary>插件设置（数据目录 settings.json）。</summary>
public sealed class Settings
{
    public List<LocalService> Services { get; set; } = [];
    public List<PairedDevice> Paired { get; set; } = [];
    public List<Mount> Mounts { get; set; } = [];
    public List<AppBinding> Bindings { get; set; } = [];
    /// <summary>用户手动添加的命令行工具（完整路径）。</summary>
    public List<string> CustomClis { get; set; } = [];
    /// <summary>不想看到的 CLI 名称（检测到也不列出）。</summary>
    public List<string> HiddenClis { get; set; } = [];
    /// <summary>列表里显示勾选列的应用 id（设置中选择）；为 null 时显示已安装或已有 MCP 的应用。</summary>
    public List<string>? VisibleApps { get; set; }
    /// <summary>发布端口段（含两端）：所有发布的服务都在这一段里分配端口；HTTP 服务的原端口在段内时沿用原端口。</summary>
    public int PortStart { get; set; } = Net.CatalogProtocol.DefaultFirstServicePort;
    public int PortEnd { get; set; } = Net.CatalogProtocol.DefaultLastServicePort;

    /// <summary>端口是否在发布端口段内（目录端口 65000 除外）。</summary>
    public bool InPortRange(int port) => port >= PortStart && port <= PortEnd && port != Net.CatalogProtocol.Port;

    public void Normalize()
    {
        Services ??= [];
        Paired ??= [];
        Mounts ??= [];
        Bindings ??= [];
        CustomClis ??= [];
        HiddenClis ??= [];
        if (PortStart is < 1024 or > 65535 || PortEnd is < 1024 or > 65535 || PortStart > PortEnd)
        {
            PortStart = Net.CatalogProtocol.DefaultFirstServicePort;
            PortEnd = Net.CatalogProtocol.DefaultLastServicePort;
        }
        foreach (var s in Services)
        {
            s.Definition ??= new McpDefinition();
            s.Definition.Args ??= [];
            s.Definition.Env ??= new(StringComparer.Ordinal);
            s.Definition.Headers ??= new(StringComparer.OrdinalIgnoreCase);
        }
        Paired = Paired.Where(p => p.DeviceId.Length > 0 && PairedDevice.IsValidKey(p.Key)).GroupBy(p => p.DeviceId).Select(g => g.Last()).ToList();
        Services = Services.Where(s => ServiceIds.IsValid(s.Id)).GroupBy(s => s.Id).Select(g => g.First()).ToList();
    }
}

/// <summary>服务 id 的规则。</summary>
public static class ServiceIds
{
    public static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 48 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');

    /// <summary>由名称生成 id：小写，非字母数字换成 -，去掉首尾 -；为空时用 mcp。</summary>
    public static string FromName(string? name)
    {
        var sb = new StringBuilder();
        foreach (var c in (name ?? string.Empty).Trim().ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var id = sb.ToString().Trim('-');
        if (id.Length > 40) id = id[..40].TrimEnd('-');
        return id.Length == 0 ? "mcp" : id;
    }

    /// <summary>在已有 id 中取一个不重复的（追加 -2、-3 …）。</summary>
    public static string Unique(string baseId, Func<string, bool> exists)
    {
        if (!exists(baseId)) return baseId;
        for (int i = 2; ; i++)
        {
            var id = $"{baseId}-{i}";
            if (!exists(id)) return id;
        }
    }
}

/// <summary>设备键：有插件的设备用设备 ID，否则用虚拟 IP（<c>ip:10.0.0.2</c>）。</summary>
public static class DeviceKeys
{
    public static string ForId(string deviceId) => "id:" + deviceId;
    public static string ForIp(string ip) => "ip:" + ip;
}

/// <summary>JSON 选项。</summary>
public static class McpJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}
