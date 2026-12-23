using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace EasyTierExt.HostCore.Configuration;

/// <summary>
/// 普通设置服务器模式下的简化监听端口：选协议即默认开放该协议的默认端口，也可填写固定端口（或 <c>主机:端口</c>）。
/// </summary>
public static class ListenerAddresses
{
    public const string DefaultBindHost = "0.0.0.0";

    /// <summary>服务器模式下可选的监听协议（显示顺序）。</summary>
    public static readonly IReadOnlyList<(string Scheme, string Label)> Choices =
    [
        (PeerAddresses.Tcp, "TCP"),
        (PeerAddresses.Udp, "UDP"),
        (PeerAddresses.Quic, "QUIC"),
        (PeerAddresses.Ws, "WS"),
        (PeerAddresses.Wss, "WSS"),
        (PeerAddresses.Wg, "WG"),
        (PeerAddresses.FakeTcp, "FakeTCP")
    ];

    /// <summary>界面中单行监听条目的表示；<see cref="PortText"/> 为空表示使用该协议默认端口。</summary>
    public sealed record Row(string Scheme, string PortText, string BindHost = DefaultBindHost, string? RawUrl = null);

    public static int? DefaultPort(string scheme) => PeerAddresses.DefaultPort(scheme);

    public static bool IsKnownScheme(string? scheme) =>
        !string.IsNullOrWhiteSpace(scheme) &&
        Choices.Any(c => string.Equals(c.Scheme, scheme.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string NormalizeScheme(string? scheme)
    {
        var s = (scheme ?? string.Empty).Trim().ToLowerInvariant();
        return IsKnownScheme(s) ? s : PeerAddresses.Tcp;
    }

    /// <summary>点击“+”新增监听行时建议的下一个协议（优先选尚未添加的协议）。</summary>
    public static string NextSuggestedScheme(IEnumerable<string> existingSchemes)
    {
        var used = existingSchemes
            .Select(NormalizeScheme)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (scheme, _) in Choices)
        {
            if (!used.Contains(scheme)) return scheme;
        }
        return PeerAddresses.Tcp;
    }

    /// <summary>
    /// 把配置里的 <c>listeners</c> URL 还原为界面行：
    /// <list type="bullet">
    /// <item><c>tcp://0.0.0.0:11010</c>（默认地址 + 协议默认端口）→ <c>PortText = ""</c>（界面显示“默认 11010”占位提示）；</item>
    /// <item><c>tcp://0.0.0.0:23456</c>（默认地址 + 固定端口）→ <c>PortText = "23456"</c>；</item>
    /// <item>自定义绑定地址（如 <c>tcp://[::]:11010</c>）→ <c>PortText = "[::]:11010"</c>；</item>
    /// <item>其他未知协议（如 <c>ring://...</c>）→ 保留原文在 <see cref="Row.RawUrl"/>。</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<Row> ParseRows(IEnumerable<string> urls)
    {
        var rows = new List<Row>();
        foreach (var raw in urls)
        {
            var text = (raw ?? string.Empty).Trim();
            if (text.Length == 0) continue;

            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Port <= 0 || !IsKnownScheme(uri.Scheme))
            {
                rows.Add(new Row(PeerAddresses.Tcp, text, DefaultBindHost, RawUrl: text));
                continue;
            }

            var scheme = uri.Scheme.ToLowerInvariant();
            var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host.Trim('[', ']')}]" : uri.Host;
            bool isDefaultHost = string.Equals(host, DefaultBindHost, StringComparison.OrdinalIgnoreCase);
            bool isDefaultPort = uri.Port == DefaultPort(scheme);

            if (isDefaultHost)
            {
                rows.Add(new Row(scheme, isDefaultPort ? string.Empty : uri.Port.ToString(CultureInfo.InvariantCulture), DefaultBindHost));
            }
            else
            {
                rows.Add(new Row(scheme, $"{host}:{uri.Port}", host));
            }
        }
        return rows;
    }

    /// <summary>
    /// 将界面行格式化为 EasyTier 监听 URL；格式无效返回 null。
    /// 留空时自动使用 <paramref name="scheme"/> 对应的默认端口（绑定到 <paramref name="defaultHost"/>）。
    /// </summary>
    public static string? FormatRow(string scheme, string? portInput, string defaultHost = DefaultBindHost)
    {
        var s = NormalizeScheme(scheme);
        var host = string.IsNullOrWhiteSpace(defaultHost) ? DefaultBindHost : defaultHost.Trim();
        var input = (portInput ?? string.Empty).Trim();

        if (input.Length == 0)
        {
            return DefaultPort(s) is { } dp ? $"{s}://{host}:{dp}" : null;
        }

        if (input.Contains("://", StringComparison.Ordinal))
        {
            return Uri.TryCreate(input, UriKind.Absolute, out var u)
                   && u.Scheme is "tcp" or "udp" or "ws" or "wss" or "wg" or "quic" or "faketcp" or "ring"
                   && u.Port > 0
                ? input
                : null;
        }

        if (int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
        {
            return port is >= 1 and <= 65535 ? $"{s}://{host}:{port}" : null;
        }

        if (IPEndPoint.TryParse(input, out var ep) && ep.Port is >= 1 and <= 65535)
        {
            string formattedHost = ep.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ep.Address}]" : ep.Address.ToString();
            return $"{s}://{formattedHost}:{ep.Port}";
        }

        return null;
    }
}
