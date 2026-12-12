namespace MouseShare.Engine;

/// <summary>按相接边等比缩放。Side 是跟随屏位于参照屏的哪一侧。</summary>
public sealed record EdgeFollow(string Device, string Monitor, Edge Side)
{
    public static bool Set(LayoutDoc doc, List<string> known, string follower, string leader, string axis, bool enabled)
    {
        var all = Geometry.PlaceAll(doc, known);
        var a = all.FirstOrDefault(m => $"{m.DeviceId}|{m.MonitorId}" == follower);
        var b = all.FirstOrDefault(m => $"{m.DeviceId}|{m.MonitorId}" == leader);
        if (a is null || b is null || a.DeviceId == b.DeviceId) return false;
        var r = a.Layout;
        var t = b.Layout;
        Edge? side = null;
        if (axis == "height" && Math.Min(r.Bottom, t.Bottom) - Math.Max(r.Y, t.Y) > 0.5)
        {
            if (Math.Abs(r.Right - t.X) <= Geometry.EdgeTolerance) side = Edge.Left;
            else if (Math.Abs(r.X - t.Right) <= Geometry.EdgeTolerance) side = Edge.Right;
        }
        if (axis == "width" && Math.Min(r.Right, t.Right) - Math.Max(r.X, t.X) > 0.5)
        {
            if (Math.Abs(r.Bottom - t.Y) <= Geometry.EdgeTolerance) side = Edge.Up;
            else if (Math.Abs(r.Y - t.Bottom) <= Geometry.EdgeTolerance) side = Edge.Down;
        }
        if (side is null) return false;
        var link = new EdgeFollow(b.DeviceId, b.MonitorId, side.Value);
        var entry = doc.Devices[a.DeviceId];
        if (!enabled)
        {
            var current = entry.SettingFor(a.MonitorId);
            if (current.Follow != link) return false;
            current.Follow = null;
            entry.Rev = doc.NextRev();
            return true;
        }

        // 同一设备的显示器一起移动，只保留一个定位基准。反向选择时解除旧方向。
        var source = doc.Devices[b.DeviceId];
        var reverse = source.SettingFor(b.MonitorId);
        bool swap = reverse.Follow is { } old && old.Device == a.DeviceId && old.Monitor == a.MonitorId;
        if (!swap)
        {
            var seen = new HashSet<string> { a.DeviceId };
            string id = b.DeviceId;
            while (doc.Devices.TryGetValue(id, out var device))
            {
                if (!seen.Add(id)) return false;
                var next = device.Settings.Values.FirstOrDefault(s => s.Follow != null)?.Follow;
                if (next is null) break;
                if (string.IsNullOrEmpty(next.Device)) return false;
                id = next.Device;
            }
        }

        if (!link.Apply(doc, known, a.DeviceId, a.MonitorId)) return false;
        if (swap)
        {
            reverse.Follow = null;
            source.Rev = doc.NextRev();
        }
        Refresh(doc, known, a.DeviceId);
        return true;
    }

    private bool Apply(LayoutDoc doc, List<string> known, string id, string monitor)
    {
        if (!known.Contains(Device) || !doc.Devices.TryGetValue(Device, out var source)) return false;
        var reference = Geometry.PlaceDevice(Device, source).Find(m => m.MonitorId == Monitor);
        var entry = doc.Devices[id];
        var info = entry.Monitors.Find(m => m.Id == monitor);
        if (reference is null || info is null || info.W <= 0 || info.H <= 0) return false;
        var t = reference.Layout;
        double factor = Side is Edge.Left or Edge.Right ? t.H / info.H : t.W / info.W;
        if (!double.IsFinite(factor) || factor <= 0) return false;

        var candidate = entry.Clone();
        foreach (var s in candidate.Settings.Values) s.Follow = null;
        var setting = candidate.SettingFor(monitor);
        setting.Follow = this;
        setting.Mode = MonitorSetting.ModeScale;
        setting.ScalePercent = 100 / factor;
        if (setting.ScalePercent is < 50 or > 500)
        {
            setting.Mode = MonitorSetting.ModeSize;
            setting.Inches = Math.Sqrt((double)info.W * info.W + (double)info.H * info.H) * factor / 96;
            if (setting.Inches is < 3 or > 400) return false;
        }
        candidate.Settings[monitor] = setting;
        var mine = Geometry.PlaceDevice(id, candidate);
        var r = mine.First(m => m.MonitorId == monitor).Layout;
        double dx = (Side switch { Edge.Left => t.X - r.W, Edge.Right => t.Right, _ => t.X }) - r.X;
        double dy = (Side switch { Edge.Up => t.Y - r.H, Edge.Down => t.Bottom, _ => t.Y }) - r.Y;
        var others = Geometry.PlaceAll(doc, known.Where(k => k != id));
        if (Geometry.Overlaps(mine, others, dx, dy)) return false;
        entry.X += dx;
        entry.Y += dy;
        entry.Settings = candidate.Settings;
        entry.Rev = doc.NextRev();
        return true;
    }

    public static void Refresh(LayoutDoc doc, List<string> known, string changed)
    {
        var queue = new Queue<string>();
        var visited = new HashSet<string> { changed };
        queue.Enqueue(changed);
        while (queue.TryDequeue(out var leader))
        {
            foreach (var id in known)
            {
                if (visited.Contains(id) || !doc.Devices.TryGetValue(id, out var device)) continue;
                var pair = device.Settings.FirstOrDefault(p => p.Value.Follow?.Device == leader);
                if (pair.Value?.Follow is not { } follow) continue;
                visited.Add(id);
                if (follow.Apply(doc, known, id, pair.Key)) queue.Enqueue(id);
                else
                {
                    pair.Value.Follow = null;
                    device.Rev = doc.NextRev();
                }
            }
        }
    }

    public static void Detach(LayoutDoc doc, string moved)
    {
        foreach (var (id, device) in doc.Devices)
        foreach (var setting in device.Settings.Values)
        {
            if (setting.Follow is not { } link || (id != moved && link.Device != moved)) continue;
            setting.Follow = null;
            device.Rev = doc.NextRev();
        }
    }
}
