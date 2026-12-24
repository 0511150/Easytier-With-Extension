using System.Globalization;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;

namespace LanOptimizer;

/// <summary>
/// 「网络总览」游戏网络 Dashboard 画布构建器（输出宿主 <c>canvas</c> 控件协议 JSON）：
/// - 顶部贴边：一行精简状态条（游戏网络 / 在线玩家 / 平均延迟 / 连接方式）；
/// - 中央主画布：仅本机在线或未连网时只显示本机节点；有真实玩家加入时展示本机到各玩家的 P2P 直连 / 中继转发连接图谱；
/// - 底部贴边：精简图例（不遮挡节点）。
/// </summary>
internal static class GameDashboardBuilder
{
    public const double CanvasWidth = 960;
    public const double CanvasHeight = 500;

    /// <summary>匹配当前选中的联机虚拟网卡对应的宿主 EasyTier 网络状态。</summary>
    public static HostNetworkStatus? ResolveSelectedNetwork(
        IReadOnlyList<HostNetworkStatus> networks,
        AdapterInfo? primaryAdapter)
    {
        if (networks.Count == 0) return null;

        if (primaryAdapter is not null)
        {
            foreach (var ip in primaryAdapter.Ipv4Addresses)
            {
                var byIp = networks.FirstOrDefault(n =>
                    string.Equals(HostNetworks.StripPrefix(n.Ipv4), ip, StringComparison.OrdinalIgnoreCase));
                if (byIp is not null) return byIp;
            }

            if (!string.IsNullOrWhiteSpace(primaryAdapter.MatchedNetworkName))
            {
                var byName = networks.FirstOrDefault(n =>
                    string.Equals(NetworkLabel.Of(n.DisplayName, n.NetworkName), primaryAdapter.MatchedNetworkName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.NetworkName, primaryAdapter.MatchedNetworkName, StringComparison.OrdinalIgnoreCase));
                if (byName is not null) return byName;
            }
        }

        var running = networks.Where(n => n.Running).ToList();
        return running.Count == 1 ? running[0] : null;
    }

    /// <summary>筛选当前选中网络中的在线远端玩家（排除本机及无虚拟 IP 的 EasyTier 公网中继/公共服务器，P2P 优先、延迟从低到高排序）。</summary>
    public static List<HostPeerInfo> GetRemotePeers(
        IReadOnlyList<HostPeerInfo> peers,
        HostNetworkStatus? network)
    {
        if (network is null || peers.Count == 0) return [];
        return peers
            .Where(p => !p.IsSelf &&
                        string.Equals(p.NetworkId, network.NetworkId, StringComparison.OrdinalIgnoreCase) &&
                        IsPlayerPeer(p))
            .OrderByDescending(IsP2p)
            .ThenBy(p => HostNetworks.ParseLatencyMs(p.LatencyMs))
            .ThenBy(p => p.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>判断节点是否为真实联机玩家：必须分配了有效虚拟 IPv4，且不是 EasyTier 公网共享服务器（PublicServer_*）。</summary>
    public static bool IsPlayerPeer(HostPeerInfo p)
    {
        if (HostNetworks.ParseAddress(p.Ipv4) is null) return false;
        string host = (p.Hostname ?? string.Empty).Trim();
        if (host.StartsWith("PublicServer", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public static bool IsP2p(HostPeerInfo p) =>
        string.Equals(p.RouteType, "p2p", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(p.RouteType, "direct", StringComparison.OrdinalIgnoreCase);

    /// <summary>构建「网络总览」全画布游戏联机 Dashboard（顶栏状态条 + 中央玩家拓扑 + 底栏图例）。</summary>
    public static Dictionary<string, object?> BuildCanvas(
        HostNetworkStatus? network,
        IReadOnlyList<HostPeerInfo> remotePeers,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysical)
    {
        var shapes = new List<object>();

        string netName = network is not null
            ? NetworkLabel.Of(network.DisplayName, network.NetworkName)
            : (primaryAdapter?.DisplayName ?? "未选择");
        string localName = !string.IsNullOrWhiteSpace(network?.Hostname)
            ? network!.Hostname.Trim()
            : Environment.MachineName;
        string localIp = HostNetworks.StripPrefix(network?.Ipv4) ?? primaryAdapter?.PrimaryIpv4 ?? "-";

        int p2pCount = remotePeers.Count(IsP2p);
        int relayCount = remotePeers.Count - p2pCount;

        // 1. 顶部贴边状态条（与底部图例呼应，靠上对齐）
        AddTopStatusBar(shapes, network, netName, remotePeers, p2pCount, relayCount);

        // 2. 中央画布区（y: 56 .. 462）
        const double areaTop = 56;
        const double areaBottom = 462;
        double areaCenterY = (areaTop + areaBottom) / 2;

        // 情况 A：未连网或房间内只有本机自己 -> 只显示本机自己一张居中卡片，不画多余假房间节点
        if (network is null || !network.Running || remotePeers.Count == 0)
        {
            const double hw = 280, hh = 128;
            double hx = (CanvasWidth - hw) / 2;
            double hy = areaCenterY - hh / 2;

            bool online = network is { Running: true };
            string stroke = online ? "#3FB950" : "#484F58";
            string fill = online ? "#14241B" : "#161B22";

            AddRect(shapes, "node_self", hx, hy, hw, hh, 14, fill, stroke, 2.0,
                tip: online
                    ? $"本机玩家：{localName}\n游戏网络：{netName}\n虚拟 IP：{localIp}"
                    : $"本机：{localName}\n尚未连接到运行中的游戏网络");
            AddCircle(shapes, hx + 20, hy + 24, 5, stroke);
            AddText(shapes, hx + 34, hy + 15, Truncate(localName, 14), 14.5, "#F0F6FC", "left", true);
            AddText(shapes, hx + hw - 16, hy + 17, "本机", 11.5, online ? "#7EE787" : "#8B949E", "right", true);

            if (online)
            {
                AddText(shapes, hx + 18, hy + 50, $"虚拟 IP：{localIp}", 12.5, "#7EE787", "left", false);
                AddText(shapes, hx + 18, hy + 76,
                    primaryPhysical is not null ? $"出口：{Truncate(primaryPhysical.Name, 18)}" : "出口：系统默认",
                    11.5, "#9CA3AF", "left", false);
                AddText(shapes, hx + 18, hy + 100, $"网络：{Truncate(netName, 18)} · 当前仅本机在线", 11, "#6E7681", "left", false);
            }
            else
            {
                AddText(shapes, hx + 18, hy + 52, "未连接到运行中的游戏网络", 12, "#8B949E", "left", false);
                AddText(shapes, hx + 18, hy + 78,
                    primaryPhysical is not null ? $"当前出口：{Truncate(primaryPhysical.Name, 16)}" : "请在顶栏选择游戏网络",
                    11.5, "#6E7681", "left", false);
            }

            AddBottomLegend(shapes);
            return WrapCanvas(shapes);
        }

        // 情况 B：有在线队友！绘制本机 -> 玩家 P2P 直连 / 中继转发拓扑
        bool hasRelay = relayCount > 0;
        const int maxDirectCards = 6;
        bool overflow = remotePeers.Count > maxDirectCards;
        var visiblePeers = overflow ? remotePeers.Take(maxDirectCards - 1).ToList() : remotePeers.ToList();
        int cardCount = visiblePeers.Count + (overflow ? 1 : 0);

        const double hostX = 32, hostW = 224, hostH = 120;
        const double relayX = 354, relayW = 166, relayH = 74;
        const double peerX = 604, peerW = 324;

        double gap = cardCount >= 5 ? 8 : 12;
        double cardH = Math.Min(64, (areaBottom - areaTop - 24 - gap * (cardCount - 1)) / cardCount);
        double peersTotalH = cardH * cardCount + gap * (cardCount - 1);
        double startY = areaCenterY - peersTotalH / 2;

        double hostCenterY = areaCenterY;
        double hostY = hostCenterY - hostH / 2;

        double relayCenterY = hostCenterY;
        if (hasRelay)
        {
            var relayYs = new List<double>();
            for (int i = 0; i < visiblePeers.Count; i++)
            {
                if (!IsP2p(visiblePeers[i]))
                    relayYs.Add(startY + i * (cardH + gap) + cardH / 2);
            }
            if (relayYs.Count > 0)
            {
                relayCenterY = Math.Clamp(relayYs.Average(), areaTop + relayH / 2 + 8, areaBottom - relayH / 2 - 8);
            }
        }
        double actualRelayY = relayCenterY - relayH / 2;

        // 1. 连线（底层）
        if (hasRelay)
        {
            AddLine(
                shapes,
                [[hostX + hostW, hostCenterY], [hostX + hostW + 46, hostCenterY], [relayX - 36, relayCenterY], [relayX, relayCenterY]],
                "#D29922", 2.0, [6.0, 5.0], arrow: true);
        }

        for (int i = 0; i < visiblePeers.Count; i++)
        {
            var peer = visiblePeers[i];
            double cy = startY + i * (cardH + gap) + cardH / 2;
            bool p2p = IsP2p(peer);
            double ms = HostNetworks.ParseLatencyMs(peer.LatencyMs);

            if (p2p)
            {
                string lineColor = LatencyColor(ms);
                AddLine(
                    shapes,
                    [[hostX + hostW, hostCenterY], [hostX + hostW + 58, hostCenterY], [peerX - 58, cy], [peerX, cy]],
                    lineColor, 2.6, null, arrow: true);

                string proto = FormatProto(peer.TunnelProto);
                string pingText = FormatPing(peer.LatencyMs);
                string pathTag = proto != "-" ? $"P2P · {pingText} · {proto}" : $"P2P · {pingText}";
                AddText(shapes, peerX - 10, cy - 15, pathTag, 10.5, lineColor, "right", true);
            }
            else
            {
                AddLine(
                    shapes,
                    [[relayX + relayW, relayCenterY], [relayX + relayW + 34, relayCenterY], [peerX - 34, cy], [peerX, cy]],
                    "#D29922", 1.8, [5.0, 5.0], arrow: true);
            }
        }

        if (overflow)
        {
            double cy = startY + visiblePeers.Count * (cardH + gap) + cardH / 2;
            AddLine(
                shapes,
                [[hostX + hostW, hostCenterY], [hostX + hostW + 58, hostCenterY], [peerX - 58, cy], [peerX, cy]],
                "#6E7681", 1.5, [4.0, 4.0], arrow: true);
        }

        // 2. 本机玩家节点（左列）
        string hostStroke = relayCount == 0 ? "#3FB950" : "#58A6FF";
        AddRect(shapes, "node_self", hostX, hostY, hostW, hostH, 14, "#15231C", hostStroke, 2.0,
            tip: $"本机玩家：{localName}\n游戏网络：{netName}\n虚拟 IP：{localIp}\n收发：{FormatBytes(network.RxBytes)} / {FormatBytes(network.TxBytes)}");
        AddCircle(shapes, hostX + 18, hostY + 22, 5, hostStroke);
        AddText(shapes, hostX + 30, hostY + 13, Truncate(localName, 12), 14, "#F0F6FC", "left", true);
        AddText(shapes, hostX + hostW - 14, hostY + 15, "本机", 11, "#7EE787", "right", true);
        AddText(shapes, hostX + 16, hostY + 46, $"IP：{localIp}", 12, "#7EE787", "left", false);
        AddText(shapes, hostX + 16, hostY + 70,
            primaryPhysical is not null ? $"出口：{Truncate(primaryPhysical.Name, 15)}" : "出口：系统默认",
            11.5, "#9CA3AF", "left", false);
        AddText(shapes, hostX + 16, hostY + 94, $"网络：{Truncate(netName, 15)}", 11, "#8B949E", "left", false);

        // 3. 中继转发枢纽（仅存在中继玩家时显示）
        if (hasRelay)
        {
            AddRect(shapes, "node_relay", relayX, actualRelayY, relayW, relayH, 12, "#241D14", "#D29922", 1.6,
                tip: $"EasyTier 中继转发节点：{relayCount} 位玩家当前未打通 P2P，正通过公网节点中转流量");
            AddCircle(shapes, relayX + 16, actualRelayY + 22, 4.5, "#D29922");
            AddText(shapes, relayX + 28, actualRelayY + 13, "中继转发节点", 12.5, "#F0F6FC", "left", true);
            AddText(shapes, relayX + 16, actualRelayY + 40, $"转发 {relayCount} 位玩家", 11, "#E3B341", "left", false);
            AddText(shapes, relayX + 16, actualRelayY + 56, "打洞成功后自动转直连", 10, "#8B949E", "left", false);
        }

        // 4. 右列：在线真实玩家卡片
        for (int i = 0; i < visiblePeers.Count; i++)
        {
            var peer = visiblePeers[i];
            double y = startY + i * (cardH + gap);
            bool p2p = IsP2p(peer);
            double ms = HostNetworks.ParseLatencyMs(peer.LatencyMs);

            string border = p2p ? LatencyColor(ms) : "#D29922";
            string fill = p2p ? "#15221B" : "#221C14";
            string pingText = FormatPing(peer.LatencyMs);
            string badge = p2p ? $"P2P · {pingText}" : $"中继 · {pingText}";
            string proto = FormatProto(peer.TunnelProto);
            string loss = string.IsNullOrWhiteSpace(peer.LossRate) || peer.LossRate == "-" ? "0%" : peer.LossRate;
            string nat = string.IsNullOrWhiteSpace(peer.NatType) || peer.NatType == "-" ? "" : $" · NAT:{peer.NatType}";

            string tip =
                $"玩家：{peer.Hostname}\n" +
                $"虚拟 IP：{peer.Ipv4}\n" +
                $"连接方式：{(p2p ? "P2P 直连" : "中继转发")}\n" +
                $"延迟：{pingText} · 丢包：{loss}\n" +
                $"协议：{proto} · NAT：{(string.IsNullOrWhiteSpace(peer.NatType) ? "-" : peer.NatType)}\n" +
                $"收发：↓{peer.RxBytes} / ↑{peer.TxBytes}";

            AddRect(shapes, $"peer_{i}", peerX, y, peerW, cardH, 10, fill, border, p2p ? 1.8 : 1.4, tip: tip);
            AddCircle(shapes, peerX + 16, y + (cardH >= 52 ? 19 : 16), 4.5, border);
            AddText(shapes, peerX + 28, y + (cardH >= 52 ? 11 : 8), Truncate(peer.Hostname, 15), 13, "#F0F6FC", "left", true);
            AddText(shapes, peerX + peerW - 12, y + (cardH >= 52 ? 12 : 9), badge, 11, border, "right", true);

            string sub = $"{peer.Ipv4} · {proto} · 丢包 {loss}{nat}";
            AddText(shapes, peerX + 16, y + (cardH >= 52 ? 36 : 30), Truncate(sub, 38), 10.8, "#9CA3AF", "left", false);
        }

        if (overflow)
        {
            var hidden = remotePeers.Skip(visiblePeers.Count).ToList();
            double y = startY + visiblePeers.Count * (cardH + gap);
            string names = string.Join("、", hidden.Take(8).Select(p => $"{p.Hostname}({FormatPing(p.LatencyMs)})"));
            if (hidden.Count > 8) names += $" 等 {hidden.Count} 人";
            AddRect(shapes, "peer_more", peerX, y, peerW, cardH, 10, "#181C24", "#484F58", 1.2,
                tip: $"其余在线玩家：{names}");
            AddText(shapes, peerX + 16, y + (cardH >= 52 ? 14 : 10), $"+ 还有 {hidden.Count} 位在线玩家", 12.5, "#C9D1D9", "left", true);
            AddText(shapes, peerX + 16, y + (cardH >= 52 ? 36 : 30), Truncate(names, 38), 10.5, "#8B949E", "left", false);
        }

        AddBottomLegend(shapes);
        return WrapCanvas(shapes);
    }

    private static void AddTopStatusBar(
        List<object> shapes,
        HostNetworkStatus? network,
        string netName,
        IReadOnlyList<HostPeerInfo> remotePeers,
        int p2pCount,
        int relayCount)
    {
        bool running = network is { Running: true };

        string connText;
        string connColor;
        if (!running)
        {
            connText = "未连接";
            connColor = "#D29922";
        }
        else if (remotePeers.Count == 0)
        {
            connText = "仅本机在线";
            connColor = "#58A6FF";
        }
        else if (relayCount == 0)
        {
            connText = "P2P 直连";
            connColor = "#3FB950";
        }
        else if (p2pCount > 0)
        {
            connText = "P2P + 中继";
            connColor = "#D29922";
        }
        else
        {
            connText = "中继转发";
            connColor = "#D29922";
        }

        // 顶部贴边精简状态栏（与底部图例同一风格，只保留有用项：游戏网络 / 在线玩家 / 连接方式）
        const double y = 14;
        AddText(shapes, 24, y, "游戏网络", 11.5, "#8B949E", "left", false);
        AddText(shapes, 84, y, Truncate(netName, 16), 12, running ? "#3FB950" : "#D29922", "left", true);

        AddText(shapes, 260, y, "在线玩家", 11.5, "#8B949E", "left", false);
        AddText(shapes, 320, y, running ? $"{remotePeers.Count + 1} 人" : "0 人", 12, remotePeers.Count > 0 ? "#3FB950" : "#58A6FF", "left", true);

        AddText(shapes, 456, y, "连接方式", 11.5, "#8B949E", "left", false);
        AddText(shapes, 516, y, connText, 12, connColor, "left", true);

        AddLine(shapes, [[24, 38], [CanvasWidth - 24, 38]], "#21262D", 1, null, false);
    }

    private static void AddBottomLegend(List<object> shapes)
    {
        double y = CanvasHeight - 16;
        AddLine(shapes, [[24, y], [52, y]], "#3FB950", 2.5, null, false);
        AddText(shapes, 60, y - 7, "P2P 直连 (<50ms)", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[180, y], [208, y]], "#D29922", 2.5, null, false);
        AddText(shapes, 216, y - 7, "延迟偏高 (50~120ms)", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[354, y], [382, y]], "#D29922", 1.8, [5.0, 5.0], false);
        AddText(shapes, 390, y - 7, "中继转发", 11, "#9CA3AF", "left", false);

        AddText(shapes, CanvasWidth - 24, y - 7, "悬停玩家节点可查看 NAT 与流量详情", 10.5, "#6E7681", "right", false);
    }

    private static Dictionary<string, object?> WrapCanvas(List<object> shapes) => new()
    {
        ["width"] = CanvasWidth,
        ["height"] = CanvasHeight,
        ["max_height"] = 540,
        ["background"] = "#11141B",
        ["shapes"] = shapes
    };

    private static string LatencyColor(double ms)
    {
        if (ms >= double.MaxValue || ms < 0) return "#58A6FF";
        if (ms < 50) return "#3FB950";
        if (ms < 120) return "#D29922";
        return "#F85149";
    }

    private static string FormatPing(string? raw)
    {
        double ms = HostNetworks.ParseLatencyMs(raw);
        if (ms >= double.MaxValue || ms < 0) return "-";
        return $"{Math.Round(ms).ToString(CultureInfo.InvariantCulture)}ms";
    }

    private static string FormatProto(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "-") return "-";
        return raw.Trim().ToUpperInvariant();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int idx = 0;
        while (v >= 1024 && idx < units.Length - 1)
        {
            v /= 1024;
            idx++;
        }
        return idx == 0 ? $"{v:0} {units[idx]}" : $"{v:0.0} {units[idx]}";
    }

    private static void AddRect(List<object> shapes, string id, double x, double y, double w, double h, double radius,
        string fill, string stroke, double strokeWidth, string? tip = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["type"] = "rect",
            ["id"] = id,
            ["x"] = x,
            ["y"] = y,
            ["w"] = w,
            ["h"] = h,
            ["radius"] = radius,
            ["fill"] = fill,
            ["stroke"] = stroke,
            ["stroke_width"] = strokeWidth
        };
        if (!string.IsNullOrEmpty(tip)) d["tip"] = tip;
        shapes.Add(d);
    }

    private static void AddCircle(List<object> shapes, double x, double y, double r, string fill) =>
        shapes.Add(new Dictionary<string, object?>
        {
            ["type"] = "circle",
            ["x"] = x,
            ["y"] = y,
            ["r"] = r,
            ["fill"] = fill
        });

    private static void AddLine(List<object> shapes, double[][] points, string stroke, double strokeWidth, double[]? dash, bool arrow)
    {
        var d = new Dictionary<string, object?>
        {
            ["type"] = "line",
            ["points"] = points,
            ["stroke"] = stroke,
            ["stroke_width"] = strokeWidth,
            ["arrow"] = arrow
        };
        if (dash is { Length: > 0 }) d["dash"] = dash;
        shapes.Add(d);
    }

    private static void AddText(List<object> shapes, double x, double y, string text, double size, string color, string align, bool bold) =>
        shapes.Add(new Dictionary<string, object?>
        {
            ["type"] = "text",
            ["x"] = x,
            ["y"] = y,
            ["text"] = text,
            ["size"] = size,
            ["color"] = color,
            ["align"] = align,
            ["bold"] = bold
        });

    private static string Truncate(string s, int maxLen) =>
        string.IsNullOrEmpty(s) || s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";
}
