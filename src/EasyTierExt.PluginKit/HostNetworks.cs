using System.Globalization;
using System.Net;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>宿主网络列表（<c>host.getNetworks</c> / <c>event.networksChanged</c>）的常用换算。</summary>
public static class HostNetworks
{
    /// <summary>去掉 <c>10.0.0.1/24</c> 中的前缀长度。</summary>
    public static string? StripPrefix(string? ip) => ip?.Split('/')[0].Trim();

    /// <summary>解析虚拟 IP（可带前缀长度）；无效时返回 null。</summary>
    public static IPAddress? ParseAddress(string? ip) => IPAddress.TryParse(StripPrefix(ip), out var addr) ? addr : null;

    /// <summary>正在运行的网络的本机虚拟 IP（服务端只监听这些地址）。</summary>
    public static List<IPAddress> RunningAddresses(IEnumerable<HostNetworkStatus> networks) =>
        networks.Where(n => n.Running).Select(n => ParseAddress(n.Ipv4)).OfType<IPAddress>().ToList();

    /// <summary>本机在 <paramref name="networkId"/> 网络中的虚拟 IP（连接对端时作为源地址）。</summary>
    public static IPAddress? LocalAddressFor(IEnumerable<HostNetworkStatus> networks, string networkId) =>
        ParseAddress(networks.FirstOrDefault(n => n.NetworkId == networkId)?.Ipv4);

    /// <summary>本机名称：第一个运行中网络里设置的主机名，没有时为计算机名。</summary>
    public static string LocalName(IEnumerable<HostNetworkStatus> networks)
    {
        var host = networks.FirstOrDefault(n => n.Running && !string.IsNullOrWhiteSpace(n.Hostname))?.Hostname;
        return string.IsNullOrWhiteSpace(host) ? Environment.MachineName : host.Trim();
    }

    /// <summary>解析延迟（毫秒）；无法解析（如 <c>-</c>）时为 <see cref="double.MaxValue"/>，排在最后。</summary>
    public static double ParseLatencyMs(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? ms : double.MaxValue;
}
