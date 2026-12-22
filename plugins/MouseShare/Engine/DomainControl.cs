namespace MouseShare.Engine;

/// <summary>当前在线且已加入画布的设备按相接关系划分出的连通域与各域控制权归属。</summary>
public sealed class DomainState
{
    public DomainState(
        IReadOnlyList<HashSet<string>> domains,
        IReadOnlyDictionary<string, HashSet<string>> domainByDevice,
        IReadOnlyDictionary<string, string?> controllerByDevice)
    {
        Domains = domains;
        DomainByDevice = domainByDevice;
        ControllerByDevice = controllerByDevice;
    }

    public IReadOnlyList<HashSet<string>> Domains { get; }
    public IReadOnlyDictionary<string, HashSet<string>> DomainByDevice { get; }
    public IReadOnlyDictionary<string, string?> ControllerByDevice { get; }

    /// <summary>该设备是否处于至少包含两台在线设备的连通域中（单独设备如 5 返回 false，无法获取控制权）。</summary>
    public bool CanAcquireControl(string deviceId) =>
        DomainByDevice.TryGetValue(deviceId, out var domain) && domain.Count >= 2;

    /// <summary>该设备所在连通域的当前控制者 ID；单独或该域无控制者时返回 null。</summary>
    public string? ControllerOf(string deviceId) =>
        ControllerByDevice.TryGetValue(deviceId, out var controller) ? controller : null;

    /// <summary>该设备是否是其所在域（≥2 台在线设备）的当前控制者。</summary>
    public bool IsController(string deviceId) =>
        ControllerOf(deviceId) == deviceId;

    /// <summary><paramref name="controllerId"/> 当前是否有权控制 <paramref name="targetId"/>（同域且为该域唯一控制者）。</summary>
    public bool CanControl(string controllerId, string targetId) =>
        controllerId != targetId &&
        IsController(controllerId) &&
        DomainByDevice.TryGetValue(controllerId, out var domain) &&
        domain.Contains(targetId);

    public bool InSameDomain(string a, string b) =>
        DomainByDevice.TryGetValue(a, out var domain) && domain.Contains(b);

    public int DomainSize(string deviceId) =>
        DomainByDevice.TryGetValue(deviceId, out var domain) ? domain.Count : 0;

    public IReadOnlyCollection<string> DomainMembers(string deviceId) =>
        DomainByDevice.TryGetValue(deviceId, out var domain) ? domain : [];
}

/// <summary>
/// 多组屏幕连通域（Domain）与控制权归属规则：
/// <list type="bullet">
/// <item>仅“已加入画布且当前在线”的设备参与组成连通域；域内至少 2 台设备才允许获取控制权。</item>
/// <item>同域内至多 1 台设备持有控制权，支持抢占与主动释放。</item>
/// <item>拖动单个设备改变排列后：
///   <list type="number">
///     <item>若目标域已有控制权，原控制者保留控制权，新加入设备无控制权（即使新加入设备原持有其他域控制权）。</item>
///     <item>若目标域无控制权，且新加入设备在此次拖动前原持有控制权，则新加入设备获得合并后域的控制权。</item>
///     <item>若一次拖动同时桥接多个已有控制权的域，保留较早获得控制权的一方（since 较小者）。</item>
///     <item>拖动后变成单独设备（或移出排列）的设备立即失去控制权。</item>
///   </list>
/// </item>
/// </list>
/// </summary>
public static class DomainControl
{
    public static DomainState Compute(LayoutDoc doc, IReadOnlySet<string> onlineIds)
    {
        var activeIds = new List<string>();
        var monitorsByDevice = new Dictionary<string, List<PlacedMonitor>>(StringComparer.Ordinal);
        foreach (var id in onlineIds)
        {
            if (!doc.Devices.TryGetValue(id, out var entry) || !entry.IsJoined || entry.Monitors.Count == 0) continue;
            var placed = Geometry.PlaceDevice(id, entry);
            if (placed.Count == 0) continue;
            activeIds.Add(id);
            monitorsByDevice[id] = placed;
        }

        var domains = BuildComponents(activeIds, monitorsByDevice);
        var domainByDevice = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var controllerByDevice = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var comp in domains)
        {
            string? controller = ResolveController(comp, doc.Controls);
            foreach (var id in comp)
            {
                domainByDevice[id] = comp;
                controllerByDevice[id] = controller;
            }
        }

        return new DomainState(domains, domainByDevice, controllerByDevice);
    }

    /// <summary>本机点击“获取控制权”按钮：已持有则释放，未持有则获取/抢占当前域控制权。</summary>
    public static (bool Changed, bool Acquired, string? Preempted) ToggleControl(LayoutDoc doc, IReadOnlySet<string> onlineIds, string localId)
    {
        var state = Compute(doc, onlineIds);
        if (!state.CanAcquireControl(localId)) return (false, false, null);

        var controls = doc.EnsureControls();
        long rev = doc.NextRev();
        if (state.IsController(localId))
        {
            controls[localId] = new ControlClaim { Active = false, Rev = rev, Since = 0 };
            return (true, false, null);
        }

        string? previousController = state.ControllerOf(localId);
        controls[localId] = new ControlClaim { Active = true, Rev = rev, Since = rev };

        // 撤销当前在线域及全画布同连通分量内（含暂离线）其他设备的旧控制声明，避免其重连后冲突
        var fullComp = FindFullLayoutComponent(doc, localId);
        var toRevoke = new HashSet<string>(state.DomainMembers(localId), StringComparer.Ordinal);
        foreach (var id in fullComp) toRevoke.Add(id);
        foreach (var other in toRevoke)
        {
            if (other == localId) continue;
            if (controls.TryGetValue(other, out var claim) && claim.Active)
            {
                controls[other] = new ControlClaim { Active = false, Rev = rev, Since = 0 };
            }
        }

        return (true, true, previousController);
    }

    /// <summary>
    /// 拖动/移出/缩放等排列变更后，按合并与拆分规则收敛各域控制权。
    /// 调用前先用变更前的文档算出 <paramref name="before"/>，再修改 <paramref name="doc"/> 后调用本方法。
    /// </summary>
    public static bool ReconcileAfterLayoutEdit(LayoutDoc doc, IReadOnlySet<string> onlineIds, DomainState before, string editedDeviceId)
    {
        var after = Compute(doc, onlineIds);
        var controls = doc.Controls;
        if (controls is null || controls.Count == 0) return false;

        bool editedHadControl = before.IsController(editedDeviceId);
        var preControllers = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var id in before.DomainByDevice.Keys)
        {
            if (!before.IsController(id)) continue;
            long since = controls.TryGetValue(id, out var claim) && claim.Since > 0
                ? claim.Since
                : claim?.Rev ?? 0;
            preControllers[id] = since;
        }

        var intended = new HashSet<string>(StringComparer.Ordinal);
        foreach (var comp in after.Domains)
        {
            if (comp.Count < 2) continue;

            var existing = comp.Where(id => id != editedDeviceId && preControllers.ContainsKey(id)).ToList();
            if (!comp.Contains(editedDeviceId))
            {
                if (existing.Count == 1)
                {
                    intended.Add(existing[0]);
                }
                else if (existing.Count >= 2)
                {
                    intended.Add(PickEarliest(existing, preControllers));
                }
                continue;
            }

            if (existing.Count == 1)
            {
                // 目标域已有控制权：保留原域控制者，新加入设备（即使原持有控制权）无控制权
                intended.Add(existing[0]);
            }
            else if (existing.Count >= 2)
            {
                // 单屏同时桥接多个已有控制权的域：保留较早获得控制权的一方
                intended.Add(PickEarliest(existing, preControllers));
            }
            else if (editedHadControl)
            {
                // 目标域无控制权，且新加入设备此次拖动前原持有控制权：获得合并后域的控制权
                intended.Add(editedDeviceId);
            }
        }

        bool changed = false;
        long rev = doc.NextRev();
        foreach (var id in controls.Keys.ToList())
        {
            if (!onlineIds.Contains(id) && id != editedDeviceId) continue;
            if (controls[id].Active && !intended.Contains(id))
            {
                controls[id] = new ControlClaim { Active = false, Rev = rev, Since = 0 };
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// 连接断开或同步合并后检查本机控制声明：
    /// 若本机已不再是任何 ≥2 台在线设备域的合法控制者（例如对端离线导致本机变单独，或并发抢占落败），
    /// 主动将本机控制权标为失效并广播，防止断线重连后误恢复控制。
    /// </summary>
    public static bool PruneInvalidLocalControl(LayoutDoc doc, IReadOnlySet<string> onlineIds, string localId)
    {
        if (doc.Controls is null || !doc.Controls.TryGetValue(localId, out var mine) || !mine.Active) return false;
        var state = Compute(doc, onlineIds);
        if (state.IsController(localId)) return false;

        doc.Controls[localId] = new ControlClaim { Active = false, Rev = doc.NextRev(), Since = 0 };
        return true;
    }

    private static string PickEarliest(List<string> candidates, Dictionary<string, long> sinceByDevice) =>
        candidates.OrderBy(id => sinceByDevice[id]).ThenBy(id => id, StringComparer.Ordinal).First();

    private static string? ResolveController(HashSet<string> comp, Dictionary<string, ControlClaim>? controls)
    {
        if (comp.Count < 2 || controls is null) return null;
        string? winner = null;
        long bestRev = long.MinValue;
        foreach (var id in comp)
        {
            if (!controls.TryGetValue(id, out var claim) || !claim.Active) continue;
            if (winner is null || claim.Rev > bestRev || (claim.Rev == bestRev && string.CompareOrdinal(id, winner) < 0))
            {
                winner = id;
                bestRev = claim.Rev;
            }
        }
        return winner;
    }

    private static List<HashSet<string>> BuildComponents(List<string> activeIds, Dictionary<string, List<PlacedMonitor>> monitorsByDevice)
    {
        var adj = activeIds.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        for (int i = 0; i < activeIds.Count; i++)
        for (int j = i + 1; j < activeIds.Count; j++)
        {
            string a = activeIds[i], b = activeIds[j];
            if (Geometry.Touching(monitorsByDevice[a], monitorsByDevice[b], 0, 0))
            {
                adj[a].Add(b);
                adj[b].Add(a);
            }
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var components = new List<HashSet<string>>();
        var queue = new Queue<string>();
        foreach (var start in activeIds)
        {
            if (!visited.Add(start)) continue;
            var comp = new HashSet<string>(StringComparer.Ordinal) { start };
            queue.Enqueue(start);
            while (queue.TryDequeue(out var cur))
            {
                foreach (var next in adj[cur])
                {
                    if (visited.Add(next))
                    {
                        comp.Add(next);
                        queue.Enqueue(next);
                    }
                }
            }
            components.Add(comp);
        }
        return components;
    }

    private static HashSet<string> FindFullLayoutComponent(LayoutDoc doc, string startId)
    {
        var ids = doc.Devices.Where(kv => kv.Value.IsJoined && kv.Value.Monitors.Count > 0).Select(kv => kv.Key).ToList();
        if (!ids.Contains(startId, StringComparer.Ordinal)) return [startId];
        var mons = ids.ToDictionary(id => id, id => Geometry.PlaceDevice(id, doc.Devices[id]), StringComparer.Ordinal);
        var comps = BuildComponents(ids, mons);
        return comps.FirstOrDefault(c => c.Contains(startId)) ?? [startId];
    }
}
