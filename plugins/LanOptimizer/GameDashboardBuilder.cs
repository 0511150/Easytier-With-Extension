using System.Globalization;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;

namespace LanOptimizer;

/// <summary>
/// 游戏网络 Dashboard（网络总览页签）的矢量拓扑构建器（输出宿主 <c>canvas</c> 控件协议 JSON）。
/// 以当前选中的 EasyTier 联机网络（如 MC）为中心，直观展示本机玩家与各在线队友的 P2P 直连 / 中继转发路径、延迟、协议与丢包状态。
/// </summary>
internal static class GameDashboardBuilder
{
    public const double CanvasWidth = 960;
    public const double CanvasHeight = 440;

    /// <summary>匹配当前选中的联机虚拟网卡对应的宿主 EasyTier 网络状态。</summary>
    public static HostNetworkStatus? ResolveSelectedNetwork(
        IReadOnlyList<HostNetworkStatus> networks,
        AdapterInfo? primaryAdapter)
    {
        if (networks.Count == 0) return null;

        if (primaryAdapter is not null)
        {
            // 1. 优先按虚拟 IPv4 精确匹配
            foreach (var ip in primaryAdapter.Ipv4Addresses)
            {
                var byIp = networks.FirstOrDefault(n =>
                    string.Equals(HostNetworks.StripPrefix(n.Ipv4), ip, StringComparison.OrdinalIgnoreCase));
                if (byIp is not null) return byIp;
            }

            // 2. 其次按备注名 / 网络名匹配
            if (!string.IsNullOrWhiteSpace(primaryAdapter.MatchedNetworkName))
            {
                var byName = networks.FirstOrDefault(n =>
                    string.Equals(NetworkLabel.Of(n.DisplayName, n.NetworkName), primaryAdapter.MatchedNetworkName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n.NetworkName, primaryAdapter.MatchedNetworkName, StringComparison.OrdinalIgnoreCase));
                if (byName is not null) return byName;
            }
        }

        // 只有一个运行中的网络时自动回退到它
        var running = networks.Where(n => n.Running).ToList();
        return running.Count == 1 ? running[0] : null;
    }

    /// <summary>筛选当前选中网络中的在线远端玩家（排除本机，P2P 优先、延迟从低到高排序）。</summary>
    public static List<HostPeerInfo> GetRemotePeers(
        IReadOnlyList<HostPeerInfo> peers,
        HostNetworkStatus? network)
    {
        if (network is null || peers.Count == 0) return [];
        return peers
            .Where(p => !p.IsSelf && string.Equals(p.NetworkId, network.NetworkId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(IsP2p)
            .ThenBy(p => HostNetworks.ParseLatencyMs(p.LatencyMs))
            .ThenBy(p => p.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsP2p(HostPeerInfo p) =>
        string.Equals(p.RouteType, "p2p", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(p.RouteType, "direct", StringComparison.OrdinalIgnoreCase);

    /// <summary>构建「网络总览」顶部的 4 张游戏网络汇总卡片（stats）。</summary>
    public static List<object> BuildGameStats(
        HostNetworkStatus? network,
        IReadOnlyList<HostPeerInfo> remotePeers,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysical)
    {
        string netLabel = network is not null
            ? NetworkLabel.Of(network.DisplayName, network.NetworkName)
            : (primaryAdapter?.DisplayName ?? "未选择");

        int p2pCount = remotePeers.Count(IsP2p);
        int relayCount = remotePeers.Count - p2pCount;

        var validLatencies = remotePeers
            .Select(p => HostNetworks.ParseLatencyMs(p.LatencyMs))
            .Where(ms => ms < double.MaxValue && ms >= 0)
            .ToList();

        string latencyValue;
        string latencySub;
        string latencySeverity;
        if (remotePeers.Count == 0)
        {
            latencyValue = "-";
            latencySub = network is { Running: true } ? "等待其他玩家加入" : "网络未运行";
            latencySeverity = "info";
        }
        else if (validLatencies.Count == 0)
        {
            latencyValue = "测速中";
            latencySub = $"在线 {remotePeers.Count} 位玩家";
            latencySeverity = "info";
        }
        else
        {
            double avg = validLatencies.Average();
            double min = validLatencies.Min();
            double max = validLatencies.Max();
            latencyValue = validLatencies.Count == 1
                ? $"{Math.Round(avg)} ms"
                : $"{Math.Round(min)}~{Math.Round(max)} ms";
            latencySub = $"平均 {Math.Round(avg)} ms · 最佳 {Math.Round(min)} ms";
            latencySeverity = avg < 50 ? "success" : avg < 120 ? "warning" : "error";
        }

        string connValue;
        string connSub;
        string connSeverity;
        if (network is null || !network.Running)
        {
            connValue = "未连接";
            connSub = "请在主界面启动或在顶栏选择网络";
            connSeverity = "warning";
        }
        else if (remotePeers.Count == 0)
        {
            connValue = "房间已就绪";
            connSub = network.UdpFec ? "UDP FEC 已开启 · 等待队友" : "局域网通道已就绪";
            connSeverity = "success";
        }
        else if (relayCount == 0)
        {
            connValue = "全员 P2P 直连";
            connSub = network.UdpFec ? "点对点低延迟 · UDP FEC" : "点对点低延迟传输";
            connSeverity = "success";
        }
        else if (p2pCount > 0)
        {
            connValue = "P2P + 中继";
            connSub = $"{p2pCount} 直连 · {relayCount} 中继转发";
            connSeverity = "warning";
        }
        else
        {
            connValue = "中继转发";
            connSub = $"{relayCount} 位玩家经公网节点中转";
            connSeverity = "warning";
        }

        string localIp = HostNetworks.StripPrefix(network?.Ipv4) ?? primaryAdapter?.PrimaryIpv4 ?? "-";
        string netSub = network is { Running: true }
            ? $"{localIp} · 在线 {FormatUptime(network.UptimeSec)}"
            : (primaryPhysical is not null ? $"出口：{primaryPhysical.Name}" : "请选择联机网络");

        return
        [
            new
            {
                label = "游戏网络",
                value = netLabel,
                sub = netSub,
                severity = network is { Running: true } ? "success" : "warning"
            },
            new
            {
                label = "在线玩家",
                value = network is { Running: true } ? $"{remotePeers.Count + 1} 人" : "0 人",
                sub = remotePeers.Count > 0 ? $"P2P 直连 {p2pCount} · 中继 {relayCount}" : "当前仅本机在线",
                severity = remotePeers.Count > 0 ? "success" : "info"
            },
            new
            {
                label = "联机延迟",
                value = latencyValue,
                sub = latencySub,
                severity = latencySeverity
            },
            new
            {
                label = "连接质量",
                value = connValue,
                sub = connSub,
                severity = connSeverity
            }
        ];
    }

    /// <summary>构建「网络总览」的游戏玩家连接拓扑地图（canvas）。</summary>
    public static Dictionary<string, object?> BuildCanvas(
        HostNetworkStatus? network,
        IReadOnlyList<HostPeerInfo> remotePeers,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysical)
    {
        var shapes = new List<object>();

        string netName = network is not null
            ? NetworkLabel.Of(network.DisplayName, network.NetworkName)
            : (primaryAdapter?.DisplayName ?? "未选择游戏网络");
        string localName = !string.IsNullOrWhiteSpace(network?.Hostname)
            ? network!.Hostname.Trim()
            : Environment.MachineName;
        string localIp = HostNetworks.StripPrefix(network?.Ipv4) ?? primaryAdapter?.PrimaryIpv4 ?? "-";

        // 顶部标题栏
        AddText(shapes, 28, 18, $"{Truncate(netName, 18)} · 游戏联机连接图谱", 13.5, "#F0F6FC", "left", true);

        int p2pCount = remotePeers.Count(IsP2p);
        int relayCount = remotePeers.Count - p2pCount;
        string headerRight = network is { Running: true }
            ? $"本机 {localIp}  ·  P2P 直连 {p2pCount}  ·  中继 {relayCount}" + (network.UdpFec ? "  ·  UDP FEC" : "")
            : "等待选择或启动游戏网络";
        AddText(shapes, CanvasWidth - 28, 20, headerRight, 11.5, "#8B949E", "right", false);

        // 顶部细分隔线
        AddLine(shapes, [[28, 44], [CanvasWidth - 28, 44]], "#21262D", 1, null, false);

        // 情况 1：未选择或未运行网络
        if (network is null || !network.Running)
        {
            AddRect(shapes, "empty_box", 240, 150, 480, 136, 14, "#161B22", "#30363D", 1.5);
            AddText(shapes, 480, 188, "尚未连接到正在运行的游戏网络", 15, "#F0F6FC", "center", true);
            AddText(shapes, 480, 218, "请在顶栏右侧选择已启动的 EasyTier 游戏网络（如 MC）", 12, "#8B949E", "center", false);
            AddText(shapes, 480, 242, "连接后此处将实时显示各玩家 P2P 直连 / 中继路径与延迟", 11.5, "#6E7681", "center", false);
            return WrapCanvas(shapes);
        }

        // 情况 2：网络已运行，但房间内暂时只有本机（等待队友加入）
        if (remotePeers.Count == 0)
        {
            const double hx = 78, hy = 152, hw = 250, hh = 136;
            const double rx = 610, ry = 152, rw = 272, rh = 136;

            AddLine(shapes, [[hx + hw, hy + hh / 2], [rx, ry + rh / 2]], "#3FB950", 2.2, [6.0, 6.0], true);
            AddText(shapes, (hx + hw + rx) / 2, hy + hh / 2 - 20, "虚拟局域网已就绪", 11.5, "#7EE787", "center", true);

            // 本机玩家卡片
            AddRect(shapes, "local_player", hx, hy, hw, hh, 14, "#14241B", "#3FB950", 2,
                tip: $"本机玩家：{localName}\n虚拟 IP：{localIp}\n网络：{netName}");
            AddCircle(shapes, hx + 20, hy + 24, 5, "#3FB950");
            AddText(shapes, hx + 34, hy + 15, $"{Truncate(localName, 14)} (本机)", 14, "#F0F6FC", "left", true);
            AddText(shapes, hx + 18, hy + 48, $"虚拟 IP：{localIp}", 12, "#7EE787", "left", false);
            AddText(shapes, hx + 18, hy + 72,
                primaryPhysical is not null ? $"出口网卡：{Truncate(primaryPhysical.Name, 16)}" : "出口网卡：系统默认",
                11.5, "#9CA3AF", "left", false);
            AddText(shapes, hx + 18, hy + 96,
                $"在线时长：{FormatUptime(network.UptimeSec)}",
                11, "#8B949E", "left", false);

            // 房间状态卡片
            AddRect(shapes, "room_ready", rx, ry, rw, rh, 14, "#161B22", "#388BFD", 1.8,
                tip: $"游戏网络 {netName} 已在线，等待其他玩家加入同一网络");
            AddCircle(shapes, rx + 20, ry + 24, 5, "#58A6FF");
            AddText(shapes, rx + 34, ry + 15, $"{Truncate(netName, 15)} 联机房间", 14, "#F0F6FC", "left", true);
            AddText(shapes, rx + 18, ry + 48, "当前仅本机在线 · 等待好友加入", 12, "#79C0FF", "left", false);
            AddText(shapes, rx + 18, ry + 74, "好友加入同一网络后，将自动显示", 11.5, "#9CA3AF", "left", false);
            AddText(shapes, rx + 18, ry + 96, "P2P 直连 / 中继节点与实时延迟", 11.5, "#8B949E", "left", false);

            AddLegend(shapes);
            return WrapCanvas(shapes);
        }

        // 情况 3：有在线队友！绘制完整的玩家连接图谱
        bool hasRelay = relayCount > 0;
        const double hostX = 32, hostW = 212, hostH = 132;
        const double hostCenterY = 224;
        const double hostY = hostCenterY - hostH / 2;

        // 如果存在中继玩家，在中间放置“中继节点”枢纽；否则空间留给 P2P 连线与延迟标签
        const double relayX = 356, relayW = 166, relayH = 74;
        const double relayY = 294;

        // 右侧玩家卡片列（最多展示 6 张卡片；若超过 6 位玩家，第 6 张为“+N 位更多玩家”汇总卡）
        const int maxDirectCards = 6;
        bool overflow = remotePeers.Count > maxDirectCards;
        var visiblePeers = overflow ? remotePeers.Take(maxDirectCards - 1).ToList() : remotePeers.ToList();
        int cardCount = visiblePeers.Count + (overflow ? 1 : 0);

        const double peerX = 612, peerW = 316;
        const double areaTop = 58, areaBottom = 396;
        double gap = cardCount >= 5 ? 8 : 12;
        double cardH = Math.Min(64, (areaBottom - areaTop - gap * (cardCount - 1)) / cardCount);
        double totalH = cardH * cardCount + gap * (cardCount - 1);
        double startY = areaTop + (areaBottom - areaTop - totalH) / 2;

        // 如果有中继玩家，把中继枢纽的 Y 坐标对齐到中继玩家的平均中心位置
        double relayCenterY = relayY + relayH / 2;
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

        // 1. 先画连线（底层）
        if (hasRelay)
        {
            // 本机 -> 中继服务器主虚线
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
                double midLabelX = hasRelay ? 430 : 428;
                AddLine(
                    shapes,
                    [[hostX + hostW, hostCenterY], [hostX + hostW + 58, hostCenterY], [peerX - 58, cy], [peerX, cy]],
                    lineColor, 2.6, null, arrow: true);

                // 在连线靠近玩家侧标注 P2P 延迟与协议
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
        AddText(shapes, hostX + 16, hostY + 44, $"IP：{localIp}", 12, "#7EE787", "left", false);
        AddText(shapes, hostX + 16, hostY + 66,
            primaryPhysical is not null ? $"出口：{Truncate(primaryPhysical.Name, 14)}" : "出口：系统默认",
            11.5, "#9CA3AF", "left", false);
        AddText(shapes, hostX + 16, hostY + 88,
            $"↑ {FormatBytes(network.TxBytes)}  ↓ {FormatBytes(network.RxBytes)}",
            10.5, "#8B949E", "left", false);
        AddText(shapes, hostX + 16, hostY + 108,
            $"在线 {FormatUptime(network.UptimeSec)}",
            10.5, "#6E7681", "left", false);

        // 3. 中继节点枢纽（仅当存在中继玩家时显示）
        if (hasRelay)
        {
            AddRect(shapes, "node_relay", relayX, actualRelayY, relayW, relayH, 12, "#241D14", "#D29922", 1.6,
                tip: $"EasyTier 中继转发节点：{relayCount} 位玩家当前未打通 P2P，正通过公网节点中转流量");
            AddCircle(shapes, relayX + 16, actualRelayY + 22, 4.5, "#D29922");
            AddText(shapes, relayX + 28, actualRelayY + 13, "中继转发节点", 12.5, "#F0F6FC", "left", true);
            AddText(shapes, relayX + 16, actualRelayY + 40, $"转发 {relayCount} 位玩家", 11, "#E3B341", "left", false);
            AddText(shapes, relayX + 16, actualRelayY + 56, "打洞成功后自动转直连", 10, "#8B949E", "left", false);
        }

        // 4. 右列：各在线玩家卡片
        for (int i = 0; i < visiblePeers.Count; i++)
        {
            var peer = visiblePeers[i];
            double y = startY + i * (cardH + gap);
            bool p2p = IsP2p(peer);
            double ms = HostNetworks.ParseLatencyMs(peer.LatencyMs);

            string border = p2p ? LatencyColor(ms) : "#D29922";
            string fill = p2p ? "#15221B" : "#221C14";
            string dot = border;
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
            AddCircle(shapes, peerX + 16, y + (cardH >= 52 ? 19 : 16), 4.5, dot);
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

        AddLegend(shapes);
        return WrapCanvas(shapes);
    }

    private static void AddLegend(List<object> shapes)
    {
        AddLine(shapes, [[28, 420], [56, 420]], "#3FB950", 2.5, null, false);
        AddText(shapes, 64, 413, "P2P 直连 (<50ms)", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[184, 420], [212, 420]], "#D29922", 2.5, null, false);
        AddText(shapes, 220, 413, "延迟偏高 (50~120ms)", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[358, 420], [386, 420]], "#D29922", 1.8, [5.0, 5.0], false);
        AddText(shapes, 394, 413, "中继转发", 11, "#9CA3AF", "left", false);

        AddText(shapes, CanvasWidth - 28, 413, "悬停玩家节点可查看 NAT 与流量详情", 10.5, "#6E7681", "right", false);
    }

    private static Dictionary<string, object?> WrapCanvas(List<object> shapes) => new()
    {
        ["width"] = CanvasWidth,
        ["height"] = CanvasHeight,
        ["max_height"] = 430,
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

    private static string FormatUptime(long seconds)
    {
        if (seconds <= 0) return "刚刚";
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalDays >= 1) return $"{(int)ts.TotalDays}天{ts.Hours}小时";
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}小时{ts.Minutes}分";
        if (ts.TotalMinutes >= 1) return $"{(int)ts.TotalMinutes}分钟";
        return $"{ts.Seconds}秒";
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
