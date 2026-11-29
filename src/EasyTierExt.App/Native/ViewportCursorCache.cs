using System.Buffers.Binary;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using EasyTierExt.Contracts.Ipc;

namespace EasyTierExt.App.Native;

/// <summary>viewport 光标形状缓存里的一项：插件给的原始位图与按需生成的系统光标。</summary>
internal sealed class ViewportCursorShapeEntry : IDisposable
{
    public ViewportCursorShapeEntry(long id, int width, int height, int hotspotX, int hotspotY, Bitmap image)
    {
        Id = id;
        Width = width;
        Height = height;
        HotspotX = hotspotX;
        HotspotY = hotspotY;
        Image = image;
    }

    public long Id { get; }

    /// <summary>形状像素尺寸（插件声明，且与 PNG 头一致）。</summary>
    public int Width { get; }

    public int Height { get; }

    public int HotspotX { get; }

    public int HotspotY { get; }

    /// <summary>解码后的形状位图（overlay 模式直接绘制，system 模式缩放后生成光标）。</summary>
    public Bitmap Image { get; }

    /// <summary>system 模式按当前缩放生成的光标；缩放变化时重建。</summary>
    public Cursor? SystemCursor { get; private set; }

    /// <summary><see cref="SystemCursor"/> 位图的物理像素尺寸。</summary>
    public PixelSize SystemCursorSize { get; private set; }

    private Bitmap? _systemCursorBitmap;

    /// <summary>换上新生成的系统光标，返回被替换的旧光标与位图（调用方确认不再使用后释放）。</summary>
    public (Cursor? OldCursor, Bitmap? OldBitmap) ReplaceSystemCursor(Cursor cursor, Bitmap bitmap, PixelSize size)
    {
        var old = (SystemCursor, _systemCursorBitmap);
        SystemCursor = cursor;
        _systemCursorBitmap = bitmap;
        SystemCursorSize = size;
        return old;
    }

    public void Dispose()
    {
        try
        {
            SystemCursor?.Dispose();
        }
        catch
        {
        }
        _systemCursorBitmap?.Dispose();
        Image.Dispose();
        SystemCursor = null;
        _systemCursorBitmap = null;
    }
}

/// <summary>
/// 每个 viewport 槽位的光标形状缓存：按 shape_id 保存，最多 <see cref="Capacity"/> 个；
/// 按<b>收到形状的先后</b>淘汰（超出时丢弃最早收到的，使用不改变顺序；重新收到同 id 的形状记为最新），
/// 插件按同样的规则跟踪即可准确知道宿主还有哪些形状（见插件开发规范 viewport 章节）。
/// 只在界面线程访问；被移出的项交给调用方释放（调用方要先确认控件不再使用其中的光标）。
/// </summary>
internal sealed class ViewportCursorCache
{
    public const int Capacity = UiViewportCursorParams.MaxCachedShapes;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly Dictionary<long, LinkedListNode<ViewportCursorShapeEntry>> _map = new();

    // 按收到的先后排列：头部最早，尾部最新
    private readonly LinkedList<ViewportCursorShapeEntry> _order = new();

    public int Count => _map.Count;

    public bool Contains(long id) => _map.ContainsKey(id);

    /// <summary>按收到的先后列出缓存的 shape_id（最早的在前；测试用）。</summary>
    public long[] Ids => [.. _order.Select(e => e.Id)];

    /// <summary>取形状（不改变淘汰顺序）；没有时返回 null。</summary>
    public ViewportCursorShapeEntry? Get(long id) =>
        _map.TryGetValue(id, out var node) ? node.Value : null;

    /// <summary>加入（或替换同 id 的）形状并记为最新，返回被移出的项（替换掉的旧项与超出容量被淘汰的最早项）。</summary>
    public List<ViewportCursorShapeEntry> Add(ViewportCursorShapeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var removed = new List<ViewportCursorShapeEntry>();
        if (_map.Remove(entry.Id, out var existing))
        {
            _order.Remove(existing);
            removed.Add(existing.Value);
        }
        _map[entry.Id] = _order.AddLast(entry);
        while (_map.Count > Capacity && _order.First is { } oldest)
        {
            _order.RemoveFirst();
            _map.Remove(oldest.Value.Id);
            removed.Add(oldest.Value);
        }
        return removed;
    }

    /// <summary>清空缓存，返回全部移出的项。</summary>
    public List<ViewportCursorShapeEntry> Clear()
    {
        var removed = new List<ViewportCursorShapeEntry>(_order);
        _order.Clear();
        _map.Clear();
        return removed;
    }

    /// <summary>
    /// 校验插件给的形状并解码：base64 合法、内容是 PNG 且头部宽高与声明一致，才创建位图；否则返回 null。
    /// （宽高、热点与 base64 长度的范围已由 PluginManager 校验，这里再检查一次以防直接调用。）
    /// </summary>
    public static ViewportCursorShapeEntry? TryDecode(long id, ViewportCursorShape? shape)
    {
        if (id <= 0 || shape is null ||
            shape.Width is < 1 or > ViewportCursorShape.MaxSize ||
            shape.Height is < 1 or > ViewportCursorShape.MaxSize ||
            shape.HotspotX < 0 || shape.HotspotX >= shape.Width ||
            shape.HotspotY < 0 || shape.HotspotY >= shape.Height ||
            string.IsNullOrEmpty(shape.Png) || shape.Png.Length > ViewportCursorShape.MaxPngBase64Length)
        {
            return null;
        }

        var bytes = new byte[shape.Png.Length * 3 / 4 + 3];
        if (!Convert.TryFromBase64String(shape.Png, bytes, out int length) ||
            !TryReadPngSize(bytes.AsSpan(0, length), out int width, out int height) ||
            width != shape.Width || height != shape.Height)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(bytes, 0, length, writable: false);
            var image = new Bitmap(stream);
            return new ViewportCursorShapeEntry(id, shape.Width, shape.Height, shape.HotspotX, shape.HotspotY, image);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取 PNG 文件头（签名 + IHDR）里的宽高；不是 PNG 时返回 false。</summary>
    public static bool TryReadPngSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        // 8 字节签名 + IHDR：4 字节长度（13）+ "IHDR" + 4 字节宽 + 4 字节高
        if (data.Length < 24 || !data[..8].SequenceEqual(PngSignature) ||
            BinaryPrimitives.ReadUInt32BigEndian(data[8..]) != 13 ||
            data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
        {
            return false;
        }
        uint w = BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
        uint h = BinaryPrimitives.ReadUInt32BigEndian(data[20..]);
        if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue)
        {
            return false;
        }
        width = (int)w;
        height = (int)h;
        return true;
    }
}
