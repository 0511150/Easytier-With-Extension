using System.Text.Json;

namespace EasyTierExt.Contracts.Models;

// The host reads only the routes projection. Proxy credentials stay on the plugin side of IPC.
public class PeerProxyRoutes
{
    public const string PluginId = "xray-peer-proxy";
    public const string SettingsFile = "settings.json";
    public List<PeerProxyRoute> Routes { get; init; } = [];

    public static Uri? TcpEndpoint(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == "tcp" &&
        uri.Port is > 0 and <= 65535 && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
        !uri.IsLoopback && uri.UserInfo.Length == 0 && uri.AbsolutePath is "/" or "" &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    public static PeerProxyRoutes Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<PeerProxyRoutes>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Xray 对端代理配置为空。");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }
}

public sealed record PeerProxyRoute(string NetworkId, string PeerUri, int LocalPort);
