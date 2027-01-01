using System.Net;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Http;

/// <summary>
/// HTTP 请求头安全守卫：
/// 1. 拒绝携带浏览器 <c>Origin</c> 头的跨站请求（正规 AI 客户端不发送 Origin）；
/// 2. 校验 <c>Host</c> 头必须是 IP 地址或 <c>localhost</c>（防 DNS Rebinding）。
/// </summary>
public static class HttpRequestGuard
{
    public static AccessDecision Validate(HttpHead head)
    {
        if (head.Get("Origin") is { Length: > 0 })
        {
            return AccessDecision.Deny(Tr(
                "拒绝携带浏览器 Origin 头的跨站请求",
                "Cross-origin browser requests with an Origin header are not allowed"));
        }

        if (head.Get("Host") is { Length: > 0 } hostHeader && !IsAllowedHost(hostHeader))
        {
            return AccessDecision.Deny(Tr(
                $"拒绝非法 Host 头（{hostHeader}），仅允许 IP 地址或 localhost 访问",
                $"Invalid Host header ({hostHeader}); only IP addresses or localhost are allowed"));
        }

        return AccessDecision.Allow;
    }

    /// <summary>仅允许 IP 字面量（IPv4 / IPv6）或 localhost（可带端口）。</summary>
    public static bool IsAllowedHost(string hostHeader)
    {
        var h = hostHeader.Trim();
        if (h.Length == 0) return false;
        string host;
        if (h.StartsWith('['))
        {
            int end = h.IndexOf(']');
            if (end < 0) return false;
            host = h[1..end];
        }
        else
        {
            int colon = h.LastIndexOf(':');
            host = colon > 0 && h.IndexOf(':') == colon ? h[..colon] : h;
        }
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
               || IPAddress.TryParse(host, out _);
    }
}
