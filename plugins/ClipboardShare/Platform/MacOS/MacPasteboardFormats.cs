// =====================================================================================
// macOS 剪贴板类型（UTI）的选择（纯函数，可在任意系统上测试）。
// =====================================================================================

using ClipboardShare.Clipboard;

namespace ClipboardShare.Platform.MacOS;

public static class MacPasteboardFormats
{
    /// <summary>NSPasteboardTypeString。</summary>
    public const string Utf8PlainText = "public.utf8-plain-text";

    /// <summary>NSPasteboardTypePNG。</summary>
    public const string Png = "public.png";

    /// <summary>NSPasteboardTypeTIFF（截图与多数 Cocoa 程序复制图片时提供）。</summary>
    public const string Tiff = "public.tiff";

    /// <summary>NSPasteboardTypeFileURL（Finder 复制文件）。</summary>
    public const string FileUrl = "public.file-url";

    /// <summary>旧版 Finder 的文件列表类型。</summary>
    public const string LegacyFilenames = "NSFilenamesPboardType";

    /// <summary>本插件写入内容时附带的标记类型（对应 Windows 版注册的 EasyTierExt.ClipboardShare 格式）。</summary>
    public const string OwnMarker = "org.easytier-ext.clipboardshare";

    /// <summary>
    /// 按类型列表选择要同步的内容（与 Windows 版的判断顺序一致）：
    /// 本插件写入 → Finder 复制的文件 → 文字 → PNG → TIFF（读取后转换为 PNG）→ 无可同步内容。
    /// </summary>
    public static ClipboardFormatChoice Choose(IReadOnlyList<string> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        if (types.Count == 0) return ClipboardFormatChoice.None;
        if (Has(types, OwnMarker)) return new ClipboardFormatChoice(ClipboardFormatKind.Own);
        if (Has(types, FileUrl) || Has(types, LegacyFilenames)) return new ClipboardFormatChoice(ClipboardFormatKind.Files);
        if (Has(types, Utf8PlainText)) return new ClipboardFormatChoice(ClipboardFormatKind.Text, Utf8PlainText);
        if (Has(types, Png)) return new ClipboardFormatChoice(ClipboardFormatKind.Image, Png);
        if (Has(types, Tiff)) return new ClipboardFormatChoice(ClipboardFormatKind.Image, Tiff);
        return ClipboardFormatChoice.None;
    }

    private static bool Has(IReadOnlyList<string> types, string type) => types.Contains(type, StringComparer.Ordinal);
}
