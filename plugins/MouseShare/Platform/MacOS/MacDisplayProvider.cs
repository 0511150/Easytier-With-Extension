// =====================================================================================
// macOS 显示器枚举（CoreGraphics）。
//   - CGGetActiveDisplayList 取在线显示器；镜像组只保留主镜像（CGDisplayMirrorsDisplay 返回 kCGNullDirectDisplay 的那块）。
//   - Id = 显示器 UUID（CGDisplayCreateUUIDFromDisplayID，跨次启动稳定；按 CGDirectDisplayID 缓存），拿不到时用 ID 的十进制；
//     Bounds = CGDisplayBounds（全局点坐标，与光标定位 / 事件位置 / 注入同一坐标系）；
//     PixelWidth / PixelHeight = 当前模式的物理像素（CGDisplayModeGetPixelWidth/Height，取不到时 CGDisplayPixelsWide/High）；
//     Scale = 1（点已是逻辑单位，界面显示的系统缩放由像素 / 点自动得出，如 Retina 为 200%）；Primary = CGDisplayIsMain。
//   - 换算规则见 MacDisplayMath.ToDisplayInfo（纯函数）。任何错误返回空列表，不抛异常；插件每 2 秒轮询一次，
//     不实现 DisplaysChanged（重新配置回调依赖主线程运行循环，轮询已足够）。
//   - 非 macOS（只在单元测试中构造）不调用任何系统框架，返回空列表。
// =====================================================================================

using System.Collections.Concurrent;
using System.Runtime.Versioning;

namespace MouseShare.Platform.MacOS;

/// <summary>macOS 显示器枚举（CoreGraphics，点坐标）。</summary>
public sealed class MacDisplayProvider : IDisplayProvider, IDisposable
{
    private const int MaxDisplays = 32;

    private readonly ConcurrentDictionary<uint, string> _uuids = new();

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        if (!OperatingSystem.IsMacOS()) return [];
        try
        {
            return MacNative.IsAvailable ? Enumerate() : [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>插件轮询即可，从不触发。</summary>
    public event Action? DisplaysChanged
    {
        add { }
        remove { }
    }

    [SupportedOSPlatform("macos")]
    private unsafe List<DisplayInfo> Enumerate()
    {
        uint* ids = stackalloc uint[MaxDisplays];
        uint count = 0;
        if (MacNative.CGGetActiveDisplayList(MaxDisplays, ids, &count) != 0) return [];

        var list = new List<DisplayInfo>((int)Math.Min(count, MaxDisplays));
        for (int i = 0; i < count && i < MaxDisplays; i++)
        {
            uint id = ids[i];
            if (MacNative.CGDisplayMirrorsDisplay(id) != 0) continue; // 镜像组中的从属显示器
            var bounds = MacNative.CGDisplayBounds(id);
            var (pw, ph) = PixelSize(id);
            list.Add(MacDisplayMath.ToDisplayInfo(id, Uuid(id), bounds.X, bounds.Y, bounds.Width, bounds.Height, pw, ph,
                MacNative.CGDisplayIsMain(id) != 0, MacNative.CGDisplayIsBuiltin(id) != 0));
        }
        return list;
    }

    [SupportedOSPlatform("macos")]
    private string? Uuid(uint id)
    {
        if (_uuids.TryGetValue(id, out var cached)) return cached;
        var uuid = MacNative.DisplayUuid(id);
        if (!string.IsNullOrEmpty(uuid)) _uuids[id] = uuid;
        return uuid;
    }

    [SupportedOSPlatform("macos")]
    private static (long Width, long Height) PixelSize(uint id)
    {
        var mode = MacNative.CGDisplayCopyDisplayMode(id);
        if (mode != IntPtr.Zero)
        {
            try
            {
                long w = (long)MacNative.CGDisplayModeGetPixelWidth(mode), h = (long)MacNative.CGDisplayModeGetPixelHeight(mode);
                if (w > 0 && h > 0) return (w, h);
            }
            finally
            {
                MacNative.CGDisplayModeRelease(mode);
            }
        }
        return ((long)MacNative.CGDisplayPixelsWide(id), (long)MacNative.CGDisplayPixelsHigh(id));
    }

    public void Dispose()
    {
        _uuids.Clear();
    }
}
