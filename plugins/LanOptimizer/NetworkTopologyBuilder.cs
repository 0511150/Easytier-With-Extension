using LanOptimizer.Engine;

namespace LanOptimizer;

/// <summary>
/// 「网卡状态」页签的本机网卡与跃点拓扑构建器（输出宿主 <c>canvas</c> 控件协议 JSON）。
/// 布局：
/// - 左列：本机 Windows（上方）+ 代理 TUN 共存单卡（下方，仅存在代理 TUN 时显示）；
/// - 中列：EasyTier 组（主网络 + 其余）与物理网卡组（首选 + 备用）分组排列，线条不交叉；
/// - 右列：融合为单张「联机与网络出口」状态卡片。
/// </summary>
internal static class NetworkTopologyBuilder
{
    public const double CanvasWidth = 960;

    public static Dictionary<string, object?> BuildCanvas(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings)
    {
        var shapes = new List<object>();

        // 1. 整理中列网卡槽位（仅 EasyTier 组 + 物理网卡组 + 非代理冲突网卡；代理 TUN 单独放左列下方）
        var slots = BuildAdapterSlots(state, primaryAdapter, primaryPhysicalAdapter, settings);
        var proxyTuns = state.Adapters.Where(a => a.IsUp && AdapterClassifier.IsPrimaryBlacklisted(a)).ToList();
        bool hasProxyTun = proxyTuns.Count > 0;

        const double leftX = 32, leftW = 204;
        const double midX = 336, midW = 276;
        const double rightX = 708, rightW = 220;

        // 顶部列标题
        AddText(shapes, leftX + leftW / 2, 14, "本机端点", 12, "#8B949E", "center", false);
        AddText(shapes, midX + midW / 2, 14, "活跃网卡与跃点优先级", 12, "#8B949E", "center", false);
        AddText(shapes, rightX + rightW / 2, 14, "联机与出口状态", 12, "#8B949E", "center", false);

        // 动态紧凑高度
        const double areaTop = 40;
        int count = Math.Max(1, slots.Count);
        double gap = count >= 4 ? 10 : 12;
        double slotH = count >= 5 ? 60 : 66;
        double totalSlotsH = slotH * count + gap * (count - 1);

        const double hostH = 104;
        const double tunGap = 14;
        const double tunH = 74;
        double leftGroupH = hasProxyTun ? hostH + tunGap + tunH : hostH;
        const double rightCardH = 142;

        double contentH = Math.Max(totalSlotsH, Math.Max(leftGroupH, rightCardH));
        double canvasH = areaTop + contentH + 42;

        double slotStartY = areaTop + (contentH - totalSlotsH) / 2;
        double leftTopY = areaTop + (contentH - leftGroupH) / 2;
        double hostCenterY = leftTopY + hostH / 2;
        double rightY = areaTop + (contentH - rightCardH) / 2;
        double rightCenterY = rightY + rightCardH / 2;

        // 2. 先画连线（底层）
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            double cy = slotStartY + i * (slotH + gap) + slotH / 2;

            // 左（本机 Windows）-> 中列网卡
            AddLine(
                shapes,
                [[leftX + leftW, hostCenterY], [leftX + leftW + 46, hostCenterY], [midX - 46, cy], [midX, cy]],
                slot.LineColor,
                slot.IsPrimaryPath ? 2.6 : 1.5,
                slot.IsPrimaryPath ? null : [5.0, 5.0],
                arrow: true);

            // 中列网卡 -> 右列融合出口卡片
            if (slot.Role != SlotRole.OtherConflict)
            {
                double targetY = slot.Role is SlotRole.PrimaryLan or SlotRole.OtherEasyTier
                    ? rightY + rightCardH * 0.32
                    : rightY + rightCardH * 0.68;

                AddLine(
                    shapes,
                    [[midX + midW, cy], [midX + midW + 44, cy], [rightX - 42, targetY], [rightX, targetY]],
                    slot.LineColor,
                    slot.IsPrimaryPath ? 2.6 : 1.5,
                    slot.IsPrimaryPath ? null : [5.0, 5.0],
                    arrow: true);
            }
        }

        // 3. 左列节点 1：本机 Windows
        bool hostReady = primaryAdapter is not null &&
                         AdapterClassifier.IsMetricOptimized(state.Adapters, primaryAdapter, primaryPhysicalAdapter, settings) &&
                         state.Discovery.IsHealthy;
        string hostStroke = hostReady ? "#3FB950" : "#D29922";
        AddRect(shapes, "node_host", leftX, leftTopY, leftW, hostH, 12, "#1A2029", hostStroke, 2,
            tip: $"本机网络状态：{(hostReady ? "联机环境已就绪" : "部分项待优化")}");
        AddCircle(shapes, leftX + 18, leftTopY + 22, 5, hostStroke);
        AddText(shapes, leftX + 32, leftTopY + 13, "本机 Windows", 13.5, "#F0F6FC", "left", true);
        AddText(shapes, leftX + 16, leftTopY + 42,
            state.Discovery.IsHealthy ? "网络发现与 Ping：正常" : "网络发现 / Ping：待修复",
            11.5, state.Discovery.IsHealthy ? "#7EE787" : "#E3B341", "left", false);
        AddText(shapes, leftX + 16, leftTopY + 64,
            state.NetworkThrottlingDisabled ? "低延迟网络栈：已开启" : "低延迟网络栈：系统默认",
            11.5, state.NetworkThrottlingDisabled ? "#7EE787" : "#8B949E", "left", false);
        AddText(shapes, leftX + 16, leftTopY + 84,
            $"已识别 {state.Adapters.Count} 张活动网卡",
            10.5, "#8B949E", "left", false);

        // 4. 左列节点 2（仅当存在代理 TUN 时显示单张卡片，位于本机 Windows 下方）
        if (hasProxyTun)
        {
            double tunY = leftTopY + hostH + tunGap;
            var mainTun = proxyTuns[0];
            string tunNames = string.Join(" / ", proxyTuns.Take(2).Select(t => t.Name));
            string tunMetric = mainTun.Ipv4Metric.HasValue ? $"跃点 {mainTun.Ipv4Metric}" : "共存";

            // 本机与代理 TUN 之间的竖向虚线标识共存
            AddLine(shapes, [[leftX + leftW / 2, leftTopY + hostH], [leftX + leftW / 2, tunY]], "#8957E5", 1.5, [4.0, 4.0], false);

            AddRect(shapes, "node_proxy_tun", leftX, tunY, leftW, tunH, 12, "#211930", "#8957E5", 1.6,
                tip: $"代理 TUN 网卡（{tunNames}）：保留原有跃点，与 EasyTier 和平共存");
            AddCircle(shapes, leftX + 18, tunY + 20, 4.5, "#A371F7");
            AddText(shapes, leftX + 30, tunY + 12, Truncate(tunNames, 12), 13, "#F0F6FC", "left", true);
            AddText(shapes, leftX + leftW - 12, tunY + 13, $"{tunMetric} · 共存", 10.5, "#D2A8FF", "right", true);
            AddText(shapes, leftX + 16, tunY + 38, $"代理 TUN · {mainTun.PrimaryIpv4}", 11, "#C9D1D9", "left", false);
            AddText(shapes, leftX + 16, tunY + 55, "保留原跃点 · 互不抢路由", 10.5, "#9CA3AF", "left", false);
        }

        // 5. 中列节点：EasyTier 组 + 物理网卡组
        if (slots.Count == 0)
        {
            AddRect(shapes, "node_empty", midX, areaTop + contentH / 2 - 36, midW, 72, 10, "#1A1E26", "#30363D", 1.5);
            AddText(shapes, midX + midW / 2, areaTop + contentH / 2 - 8, "未检测到可用活动网卡", 13, "#8B949E", "center", false);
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
                AddText(shapes, midX + 16, y + 38, Truncate(s.SubLine, 34), 11, "#9CA3AF", "left", false);
            }
        }

        // 6. 右列融合单卡：EasyTier 联机通道 + 物理网络出口
        bool lanOk = primaryAdapter is not null &&
                     string.Equals(primaryAdapter.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase) &&
                     (!state.SmbBlockSupported || state.SmbBlockedOnEasyTier) &&
                     (!state.BroadcastRoutes.Supported || (state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary));
        string rightStroke = primaryAdapter is not null && lanOk && primaryPhysicalAdapter is not null
            ? "#3FB950"
            : (primaryAdapter is not null ? "#58A6FF" : "#484F58");

        AddRect(shapes, "target_unified", rightX, rightY, rightW, rightCardH, 12, "#141D26", rightStroke, 1.8,
            tip: "融合展示 EasyTier 联机主通道与默认物理出口状态");
        AddCircle(shapes, rightX + 18, rightY + 22, 5, rightStroke);
        AddText(shapes, rightX + 30, rightY + 13, "联机与网络出口", 13.5, "#F0F6FC", "left", true);

        AddText(shapes, rightX + 16, rightY + 44,
            primaryAdapter is null ? "联机主通道：未选择" : $"联机主通道：{Truncate(primaryAdapter.DisplayName, 12)}",
            11.5, primaryAdapter is null ? "#E3B341" : "#7EE787", "left", false);
        AddText(shapes, rightX + 16, rightY + 66,
            state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary
                ? "广播/组播：已定向主通道"
                : "广播/组播：待修复",
            11, state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary ? "#A7F3D0" : "#E3B341", "left", false);
        AddText(shapes, rightX + 16, rightY + 86,
            state.SmbBlockedOnEasyTier ? "虚拟网共享：已隔离" : "虚拟网共享：未隔离",
            11, state.SmbBlockedOnEasyTier ? "#8B949E" : "#E3B341", "left", false);
        AddText(shapes, rightX + 16, rightY + 110,
            primaryPhysicalAdapter is not null
                ? $"物理出口：{Truncate(primaryPhysicalAdapter.Name, 11)} ({(primaryPhysicalAdapter.IsWireless ? "无线" : "有线")})"
                : "物理出口：未选择",
            11.5, primaryPhysicalAdapter is not null ? "#79C0FF" : "#E3B341", "left", false);

        // 7. 底部紧凑图例
        double legendY = canvasH - 18;
        AddLine(shapes, [[32, legendY], [60, legendY]], "#3FB950", 2.5, null, false);
        AddText(shapes, 68, legendY - 7, "联机主通道", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[152, legendY], [180, legendY]], "#58A6FF", 2.5, null, false);
        AddText(shapes, 188, legendY - 7, "首选物理出口", 11, "#9CA3AF", "left", false);

        AddLine(shapes, [[284, legendY], [312, legendY]], "#6E7681", 1.5, [5.0, 5.0], false);
        AddText(shapes, 320, legendY - 7, "备用 / 避让通道", 11, "#9CA3AF", "left", false);

        if (hasProxyTun)
        {
            AddLine(shapes, [[436, legendY], [464, legendY]], "#A371F7", 1.6, [5.0, 5.0], false);
            AddText(shapes, 472, legendY - 7, "代理 TUN 共存", 11, "#9CA3AF", "left", false);
        }

        return new Dictionary<string, object?>
        {
            ["width"] = CanvasWidth,
            ["height"] = canvasH,
            ["max_height"] = Math.Min(430, canvasH),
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

        // 1. EasyTier 组：主联机网络 + 其余 EasyTier 放在一块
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

        // 2. 物理网卡组：首选物理网卡 + 备用有线/无线放在一块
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

        // 3. 非代理冲突虚拟网卡（代理 TUN 已单独放左列下方，不再重复）
        foreach (var a in state.Adapters)
        {
            if (list.Count >= 5) break;
            if (Same(a, primary) || Same(a, primaryPhys) || a.Kind is AdapterKind.EasyTier or AdapterKind.Physical) continue;
            if (AdapterClassifier.IsPrimaryBlacklisted(a)) continue;

            if (a.Kind == AdapterKind.ConflictVirtual)
            {
                string m = a.Ipv4Metric.HasValue ? $"跃点 {a.Ipv4Metric}" : "-";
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
