using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using EasyTierExt.Contracts.Ipc;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 插件上传的图片资源（<c>ui.putAssets</c>，<see cref="HostFeatures.Assets"/>）：按插件与资源 id 保存原始字节，按需解码并缓存位图。
/// 界面里写 <c>asset:&lt;id&gt;</c> 引用；资源被替换时，绑定到它的控件（<see cref="Bind"/>）在界面线程上重新加载。
/// 每个插件最多 <see cref="UiPutAssetsParams.MaxAssetsPerPlugin"/> 个资源，超出时丢弃最早上传的。可在任意线程调用。
/// </summary>
public sealed class PluginAssetStore
{
    public static PluginAssetStore Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<(string Plugin, string Id), (byte[] Data, long Version)> _assets = new();
    private readonly Dictionary<string, LinkedList<string>> _order = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Plugin, string Id, int Width), (long Version, Bitmap Bitmap)> _decoded = new();
    private readonly List<(string Plugin, string Id, WeakReference<Control> Target)> _bindings = [];
    private readonly ConditionalWeakTable<Control, List<Action>> _callbacks = new();
    private long _version;

    /// <summary>上传或替换资源，并刷新引用它们的控件。</summary>
    public void Put(string pluginId, IReadOnlyList<(string Id, byte[] Data)> assets)
    {
        var changed = new List<string>();
        lock (_lock)
        {
            var order = _order.TryGetValue(pluginId, out var o) ? o : _order[pluginId] = new LinkedList<string>();
            foreach (var (id, data) in assets)
            {
                _assets[(pluginId, id)] = (data, ++_version);
                order.Remove(id);
                order.AddLast(id);
                changed.Add(id);
            }
            while (order.Count > UiPutAssetsParams.MaxAssetsPerPlugin)
            {
                string oldest = order.First!.Value;
                order.RemoveFirst();
                _assets.Remove((pluginId, oldest));
                changed.Add(oldest);
            }
            DropDecodedLocked(pluginId, changed);
        }
        NotifyChanged(pluginId, changed);
    }

    /// <summary>删除资源；<paramref name="ids"/> 为 null 时删除该插件的全部资源（插件退出时）。</summary>
    public void Remove(string pluginId, IReadOnlyList<string>? ids)
    {
        List<string> removed;
        List<Bitmap>? evictedBitmaps;
        lock (_lock)
        {
            removed = ids?.ToList() ?? _assets.Keys.Where(k => k.Plugin == pluginId).Select(k => k.Id).ToList();
            foreach (var id in removed)
            {
                _assets.Remove((pluginId, id));
                if (_order.TryGetValue(pluginId, out var order)) order.Remove(id);
            }
            if (ids is null) _order.Remove(pluginId);
            evictedBitmaps = DropDecodedLocked(pluginId, removed);
        }
        NotifyChanged(pluginId, removed);
        if (ids is null && evictedBitmaps is { Count: > 0 })
        {
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var bmp in evictedBitmaps)
                {
                    try { bmp.Dispose(); } catch { }
                }
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>资源是否存在（测试用）。</summary>
    public bool Contains(string pluginId, string id)
    {
        lock (_lock) return _assets.ContainsKey((pluginId, id));
    }

    /// <summary>该插件现有的资源数（测试用）。</summary>
    public int Count(string pluginId)
    {
        lock (_lock) return _assets.Keys.Count(k => k.Plugin == pluginId);
    }

    /// <summary>取资源的位图（按 <paramref name="decodeWidth"/> 缩小解码，0 为原尺寸）；资源不存在或无法解码时为 null。解码在后台线程完成并缓存。</summary>
    public async Task<Bitmap?> LoadAsync(string pluginId, string id, int decodeWidth = 0)
    {
        byte[] data;
        long version;
        lock (_lock)
        {
            if (!_assets.TryGetValue((pluginId, id), out var entry)) return null;
            if (_decoded.TryGetValue((pluginId, id, decodeWidth), out var cached) && cached.Version == entry.Version) return cached.Bitmap;
            (data, version) = entry;
        }
        Bitmap? bitmap = await Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(data);
                return decodeWidth > 0 ? Bitmap.DecodeToWidth(ms, decodeWidth) : new Bitmap(ms);
            }
            catch
            {
                return null;
            }
        }).ConfigureAwait(false);
        if (bitmap is null) return null;
        lock (_lock)
        {
            if (_assets.TryGetValue((pluginId, id), out var now) && now.Version == version)
            {
                _decoded[(pluginId, id, decodeWidth)] = (version, bitmap);
            }
        }
        return bitmap;
    }

    /// <summary>资源变化时在界面线程调用 <paramref name="reload"/>；随 <paramref name="target"/> 被回收而失效（不会让控件常驻内存）。</summary>
    public void Bind(string pluginId, string id, Control target, Action reload)
    {
        lock (_lock)
        {
            _bindings.RemoveAll(b => !b.Target.TryGetTarget(out var t) || (ReferenceEquals(t, target) && (b.Plugin != pluginId || b.Id != id)));
            if (!_bindings.Any(b => b.Plugin == pluginId && b.Id == id && b.Target.TryGetTarget(out var t) && ReferenceEquals(t, target)))
            {
                _bindings.Add((pluginId, id, new WeakReference<Control>(target)));
            }
            var list = _callbacks.GetOrCreateValue(target);
            list.Clear();
            list.Add(reload);
        }
    }

    private List<Bitmap>? DropDecodedLocked(string pluginId, List<string> ids)
    {
        if (ids.Count == 0) return null;
        var idSet = ids.Count > 4 ? new HashSet<string>(ids, StringComparer.Ordinal) : null;
        List<Bitmap>? evicted = null;
        foreach (var key in _decoded.Keys.Where(k => k.Plugin == pluginId && (idSet is not null ? idSet.Contains(k.Id) : ids.Contains(k.Id))).ToList())
        {
            if (_decoded.Remove(key, out var entry))
            {
                (evicted ??= []).Add(entry.Bitmap);
            }
        }
        return evicted;
    }

    private void NotifyChanged(string pluginId, List<string> ids)
    {
        if (ids.Count == 0) return;
        var targets = new List<Control>();
        lock (_lock)
        {
            foreach (var (plugin, id, weak) in _bindings)
            {
                if (plugin == pluginId && ids.Contains(id) && weak.TryGetTarget(out var t)) targets.Add(t);
            }
        }
        if (targets.Count == 0) return;
        void Run()
        {
            foreach (var t in targets)
            {
                List<Action>? actions;
                lock (_lock) actions = _callbacks.TryGetValue(t, out var a) ? [.. a] : null;
                if (actions is null) continue;
                foreach (var a in actions) a();
            }
        }
        if (Dispatcher.UIThread.CheckAccess()) Run();
        else Dispatcher.UIThread.Post(Run);
    }
}
