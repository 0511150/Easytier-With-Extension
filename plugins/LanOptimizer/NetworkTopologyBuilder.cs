using LanOptimizer.Engine;

namespace LanOptimizer;

/// <summary>
/// 网络总览 Dashboard 的矢量拓扑地图构建器（输出宿主 <c>canvas</c> 控件协议 JSON 对象）。
/// 清晰呈现“本机 → 联机虚拟网卡 / 首选物理网卡 / 备用网卡 / 代理 TUN → 目标网络”的实时流量与优先级走向。
/// </summary>
internal static class NetworkTopologyBuilder
{
    public const double CanvasWidth = 960;
    public const double CanvasHeight = 440;

    public static Dictionary<string, object?> BuildCanvas(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings)
    {
        var shapes = new List<object>();

        // 1. 整理中列网卡槽位（最多展示 5 张核心网卡，按角色有序排列）
        var slots = BuildAdapterSlots(state, primaryAdapter, primaryPhysicalAdapter, settings);
        bool hasProxyTun = slots.Any(s => s.Role == SlotRole.ProxyTun);

        // 布局坐标
        const double leftX = 36, leftW = 186, leftH = 112;
        const double midX = 330, midW = 264;
        const double rightX = 716, rightW = 208;

        double leftCenterY = 206;
        double leftY = leftCenterY - leftH / 2;

        // 右列目标节点布局
        double rightLanY = 48, rightLanH = 98;
        double rightWanY = hasProxyTun ? 172 : 210, rightWanH = 98;
        double rightProxyY = 296, rightProxyH = 88;

        // 顶部列标题（引导视线）
        AddText(shapes, leftX + leftW / 2, 18, "本机端点", 12, "#8B949E", "center", false);
        AddText(shapes, midX + midW / 2, 18, "活跃网卡与跃点优先级", 12, "#8B949E", "center", false);
        AddText(shapes, rightX + rightW / 2, 18, "流量去向", 12, "#8B949E", "center", false);

        // 计算中列卡片垂直排布
        double slotAreaTop = 44;
        double slotAreaBottom = 392;
        int count = Math.Max(1, slots.Count);
        double gap = count >= 5 ? 10 : 14;
        double slotH = Math.Min(78, (slotAreaBottom - slotAreaTop - gap * (count - 1)) / count);
        double totalSlotsH = slotH * count + gap * (count - 1);
        double slotStartY = slotAreaTop + (slotAreaBottom - slotAreaTop - totalSlotsH) / 2;

        // 2. 先画连线（位于节点下方，视觉更干净）
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            double cy = slotStartY + i * (slotH + gap) + slotH / 2;

            // 左 -> 中 连线
            AddLine(
                shapes,
                [[leftX + leftW, leftCenterY], [leftX + leftW + 46, leftCenterY], [midX - 46, cy], [midX, cy]],
                slot.LineColor,
                slot.IsPrimaryPath ? 2.6 : 1.6,
                slot.IsPrimaryPath ? null : [5.0, 5.0],
                arrow: true);

            // 中 -> 右 连线
            double targetY = slot.Role switch
            {
                SlotRole.PrimaryLan or SlotRole.OtherEasyTier => rightLanY + rightLanH / 2,
                SlotRole.ProxyTun => rightProxyY + rightProxyH / 2,
                _ => rightWanY + rightWanH / 2
            };

            if (slot.Role != SlotRole.OtherConflict)
            {
                AddLine(
                    shapes,
                    [[midX + midW, cy], [midX + midW + 52, cy], [rightX - 44, targetY], [rightX, targetY]],
                    slot.LineColor,
                    slot.IsPrimaryPath ? 2.6 : 1.5,
                    slot.IsPrimaryPath ? null : [5.0, 5.0],
                    arrow: true);
            }
        }

        // 3. 左列节点：本机电脑
        bool hostReady = primaryAdapter is not null &&
                         AdapterClassifier.IsMetricOptimized(state.Adapters, primaryAdapter, primaryPhysicalAdapter, settings) &&
                         state.Discovery.IsHealthy;
        string hostStroke = hostReady ? "#3FB950" : "#D29922";
        AddRect(shapes, "node_host", leftX, leftY, leftW, leftH, 12, "#1A2029", hostStroke, 2,
            tip: $"本机网络状态：{(hostReady ? "联机环境已就绪" : "部分项待优化")}");
        AddCircle(shapes, leftX + 20, leftY + 24, 5, hostStroke);
        AddText(shapes, leftX + 34, leftY + 15, "本机 Windows", 14, "#F0F6FC", "left", true);
        AddText(shapes, leftX + 18, leftY + 44,
            state.Discovery.IsHealthy ? "网络发现与 Ping：正常" : "网络发现 / Ping：待修复",
            11.5, state.Discovery.IsHealthy ? "#7EE787" : "#E3B341", "left", false);
        AddText(shapes, leftX + 18, leftY + 66,
            state.NetworkThrottlingDisabled ? "低延迟网络栈：已开启" : "低延迟网络栈：系统默认",
            11.5, state.NetworkThrottlingDisabled ? "#7EE787" : "#8B949E", "left", false);
        AddText(shapes, leftX + 18, leftY + 86,
            $"已识别 {state.Adapters.Count} 张活动网卡",
            11, "#8B949E", "left", false);

        // 4. 中列节点：各网卡卡片
        if (slots.Count == 0)
        {
            AddRect(shapes, "node_empty", midX, 170, midW, 74, 10, "#1A1E26", "#30363D", 1.5);
            AddText(shapes, midX + midW / 2, 198, "未检测到可用活动网卡", 13, "#8B949E", "center", false);
        }
        else
        {
            for (int i = 0; i < slots.Count; i++)
            {
                var s = slots[i];
                double y = slotStartY + i * (slotH + gap);
                AddRect(shapes, $"adapter_{i}", midX, y, midW, slotH, 10, s.FillColor, s.BorderColor, s.IsPrimaryPath ? 2 : 1.2,
                    tip: s.Tip);
                AddCircle(shapes, midX + 16, y + 20, 4.5, s.DotColor);
                AddText(shapes, midX + 28, y + 12, Truncate(s.Title, 18), 13, "#F0F6FC", "left", true);
                AddText(shapes, midX + midW - 12, y + 13, s.Badge, 11, s.BadgeColor, "right", true);
                AddText(shapes, midX + 16, y + (slotH >= 64 ? 38 : 34), Truncate(s.SubLine, 34), 11, "#9CA3AF", "left", false);
            }
        }

        // 5. 右列节点 1：EasyTier 虚拟局域网
        bool lanOk = primaryAdapter is not null &&
                     string.Equals(primaryAdapter.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase) &&
                     (!state.SmbBlockSupported || state.SmbBlockedOnEasyTier) &&
                     (!state.BroadcastRoutes.Supported || (state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary));
        string lanStroke = primaryAdapter is null ? "#484F58" : (lanOk ? "#3FB950" : "#D29922");
        AddRect(shapes, "target_lan", rightX, rightLanY, rightW, rightLanH, 12, "#14241B", lanStroke, 1.8,
            tip: "EasyTier 虚拟局域网：承载游戏联机通信、全局广播与组播房间发现");
        AddCircle(shapes, rightX + 18, rightLanY + 22, 5, lanStroke);
        AddText(shapes, rightX + 30, rightLanY + 13, "EasyTier 虚拟局域网", 13.5, "#F0F6FC", "left", true);
        AddText(shapes, rightX + 16, rightLanY + 42,
            primaryAdapter is null ? "尚未选定联机网络" : $"主通道：{Truncate(primaryAdapter.DisplayName, 14)}",
            11.5, primaryAdapter is null ? "#E3B341" : "#7EE787", "left", false);
        AddText(shapes, rightX + 16, rightLanY + 62,
            state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary
                ? "广播/组播：已定向主通道"
                : "广播/组播：待修复",
            11, state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary ? "#A7F3D0" : "#E3B341", "left", false);
        AddText(shapes, rightX + 16, rightLanY + 79,
            state.SmbBlockedOnEasyTier ? "SMB/打印机共享：已隔离" : "SMB/打印机共享：未隔离",
            10.5, state.SmbBlockedOnEasyTier ? "#8B949E" : "#E3B341", "left", false);

        // 6. 右列节点 2：本地路由器 / 互联网
        string wanStroke = primaryPhysicalAdapter is not null ? "#58A6FF" : "#484F58";
        AddRect(shapes, "target_wan", rightX, rightWanY, rightW, rightWanH, 12, "#131F30", wanStroke, 1.8,
            tip: "默认物理出口：承载外网上网与 EasyTier 底层 P2P/中转隧道");
        AddCircle(shapes, rightX + 18, rightWanY + 22, 5, wanStroke);
        AddText(shapes, rightX + 30, rightWanY + 13, "路由器 / 互联网", 13.5, "#F0F6FC", "left", true);
        AddText(shapes, rightX + 16, rightWanY + 42,
            primaryPhysicalAdapter is not null
                ? $"首选：{Truncate(primaryPhysicalAdapter.Name, 14)} ({(primaryPhysicalAdapter.IsWireless ? "无线" : "有线")})"
                : "未选定首选物理网卡",
            11.5, primaryPhysicalAdapter is not null ? "#79C0FF" : "#E3B341", "left", false);
        AddText(shapes, rightX + 16, rightWanY + 62,
            primaryPhysicalAdapter?.Ipv4Metric is int pm ? $"出口跃点：{pm}（压过备用网卡）" : "用于外网与底层隧道",
            11, "#9CA3AF", "left", false);
        int backupPhysCount = state.Adapters.Count(a => a.Kind == AdapterKind.Physical && a.IsUp &&
            (primaryPhysicalAdapter is null || !string.Equals(a.Id, primaryPhysicalAdapter.Id, StringComparison.OrdinalIgnoreCase)));
        AddText(shapes, rightX + 16, rightWanY + 79,
            backupPhysCount > 0 ? $"另有 {backupPhysCount} 张备用物理网卡待命" : "无其他备用物理网卡",
            10.5, "#8B949E", "left", false);

        // 7. 右列节点 3（可选）：代理 TUN
        if (hasProxyTun)
        {
            AddRect(shapes, "target_proxy", rightX, rightProxyY, rightW, rightProxyH, 12, "#221933", "#A371F7", 1.5,
                tip: "代理 TUN 网卡保持原有跃点，与 EasyTier 局域网联机和平共存");
            AddCircle(shapes, rightX + 18, rightProxyY + 22, 5, "#A371F7");
            AddText(shapes, rightX + 30, rightProxyY + 13, "代理网络 (TUN)", 13.5, "#F0F6FC", "left", true);
            AddText(shapes, rightX + 16, rightProxyY + 42, "保留原跃点 · 正常代理", 11.5, "#D2A8FF", "left", false);
            AddText(shapes, rightX + 16, rightProxyY + 62, "与 EasyTier 互不抢路由", 10.5, "#9CA3AF", "left", false);
        }

        // 8. 底部图例
        AddLine(shapes, [[36, 420], [64, 420]], "#3FB950", 2.5, null, false);
        AddText(shapes, 72, 413, "联机主通道", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[156, 420], [184, 420]], "#58A6FF", 2.5, null, false);
        AddText(shapes, 192, 413, "首选物理出口", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[288, 420], [316, 420]], "#A371F7", 1.6, [5.0, 5.0], false);
        AddText(shapes, 324, 413, "代理 TUN 共存", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[428, 420], [456, 420]], "#6E7681", 1.5, [5.0, 5.0], false);
        AddText(shapes, 464, 413, "备用 / 避让通道", 11, "#9CA3AF", "left", false);

        return new Dictionary<string, object?>
        {
            ["width"] = CanvasWidth,
            ["height"] = CanvasHeight,
            ["max_height"] = 430,
            ["background"] = "#11141B",
            ["shapes"] = shapes
        };
    }

    private enum SlotRole
    {
        PrimaryLan,
        PrimaryPhysical,
        BackupPhysical,
        OtherEasyTier,
        ProxyTun,
        OtherConflict
    }

    private sealed record AdapterSlot(
        SlotRole Role,
        string Title,
        string SubLine,
        string Badge,
        string FillColor,
        string BorderColor,
        string DotColor,
        string BadgeColor,
        string LineColor,
        bool IsPrimaryPath,
        string Tip);

    private static List<AdapterSlot> BuildAdapterSlots(
        SystemNetworkState state,
        AdapterInfo? primary,
        AdapterInfo? primaryPhys,
        OptimizerSettings settings)
    {
        var list = new List<AdapterSlot>();
        bool Same(AdapterInfo a, AdapterInfo? b) =>
            b is not null && a.InterfaceIndex == b.InterfaceIndex && string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);

        // 1. EasyTier 虚拟网卡组：主联机网络 + 其余 EasyTier 放在一块（对应右上角 EasyTier 虚拟局域网，线条不交叉）
        if (primary is not null)
        {
            string m = primary.Ipv4Metric.HasValue ? $"跃点 {primary.Ipv4Metric}" : "跃点未知";
            string cat = primary.NetworkCategory == "Private" ? "专用" : (primary.NetworkCategory ?? "未知");
            list.Add(new AdapterSlot(
                SlotRole.PrimaryLan,
                $"★ {primary.DisplayName}",
                $"{primary.PrimaryIpv4} · {cat}",
                m,
                "#15261D", "#3FB950", "#3FB950", "#7EE787", "#3FB950",
                IsPrimaryPath: true,
                Tip: $"联机主虚拟网卡：{primary.DisplayName}（{primary.Name}），IP {primary.PrimaryIpv4}，{m}"));
        }

        foreach (var a in state.Adapters.Where(a => a.Kind == AdapterKind.EasyTier && !Same(a, primary) && !Same(a, primaryPhys)))
        {
            if (list.Count >= 5) break;
            string m = a.Ipv4Metric.HasValue ? $"跃点 {a.Ipv4Metric}" : "-";
            bool low = a.Ipv4Metric is int mv && mv < settings.OtherMetric;
            list.Add(new AdapterSlot(
                SlotRole.OtherEasyTier,
                a.DisplayName,
                $"未选中 EasyTier · {a.PrimaryIpv4}",
                low ? $"{m} !" : m,
                "#191E26", low ? "#D29922" : "#484F58", low ? "#D29922" : "#8B949E", low ? "#E3B341" : "#9CA3AF", low ? "#D29922" : "#6E7681",
                IsPrimaryPath: false,
                Tip: $"其他 EasyTier 网络：{a.DisplayName}，跃点应高于主网络避免抢广播"));
        }

        // 2. 物理网卡组：首选物理网卡 + 备用有线/无线放在一块（对应右中路由器/互联网，线条不交叉）
        if (primaryPhys is not null && !Same(primaryPhys, primary) && list.Count < 5)
        {
            string m = primaryPhys.Ipv4Metric.HasValue ? $"跃点 {primaryPhys.Ipv4Metric}" : "跃点未知";
            string media = primaryPhys.IsWireless ? "无线" : "有线";
            list.Add(new AdapterSlot(
                SlotRole.PrimaryPhysical,
                $"◆ {primaryPhys.Name}",
                $"{media} · {primaryPhys.PrimaryIpv4}",
                m,
                "#142133", "#58A6FF", "#58A6FF", "#79C0FF", "#58A6FF",
                IsPrimaryPath: true,
                Tip: $"首选物理网卡：{primaryPhys.Name}（{media}），IP {primaryPhys.PrimaryIpv4}，{m}"));
        }

        foreach (var a in state.Adapters.Where(a => a.Kind == AdapterKind.Physical && !Same(a, primary) && !Same(a, primaryPhys)))
        {
            if (list.Count >= 5) break;
            string m = a.Ipv4Metric.HasValue ? $"跃点 {a.Ipv4Metric}" : "-";
            string media = a.IsWireless ? "无线" : "有线";
            list.Add(new AdapterSlot(
                SlotRole.BackupPhysical,
                a.Name,
                $"备用{media} · {a.PrimaryIpv4}",
                m,
                "#191E26", "#484F58", "#8B949E", "#9CA3AF", "#6E7681",
                IsPrimaryPath: false,
                Tip: $"备用物理网卡：{a.Name}（{media}），主物理断线时自动顶上"));
        }

        // 3. 代理 TUN 与其他冲突虚拟网卡放最底部（对应右下角代理网络）
        foreach (var a in state.Adapters)
        {
            if (list.Count >= 5) break;
            if (Same(a, primary) || Same(a, primaryPhys) || a.Kind is AdapterKind.EasyTier or AdapterKind.Physical) continue;

            string m = a.Ipv4Metric.HasValue ? $"跃点 {a.Ipv4Metric}" : "-";
            if (AdapterClassifier.IsPrimaryBlacklisted(a))
            {
                list.Add(new AdapterSlot(
                    SlotRole.ProxyTun,
                    a.Name,
                    $"代理 TUN · {a.PrimaryIpv4}",
                    $"{m} · 共存",
                    "#211930", "#8957E5", "#A371F7", "#D2A8FF", "#A371F7",
                    IsPrimaryPath: false,
                    Tip: $"代理 TUN 网卡：{a.Name}，保留其原跃点以防代理失效"));
            }
            else if (a.Kind == AdapterKind.ConflictVirtual)
            {
                list.Add(new AdapterSlot(
                    SlotRole.OtherConflict,
                    a.Name,
                    $"{a.ConflictReason ?? "虚拟网卡"} · {a.PrimaryIpv4}",
                    m,
                    "#261E16", "#D29922", "#D29922", "#E3B341", "#D29922",
                    IsPrimaryPath: false,
                    Tip: $"冲突虚拟网卡：{a.Name}（{a.ConflictReason}）"));
            }
        }

        return list;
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
