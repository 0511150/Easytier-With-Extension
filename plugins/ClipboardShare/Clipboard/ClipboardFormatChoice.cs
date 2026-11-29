namespace ClipboardShare.Clipboard;

/// <summary>按剪贴板提供的类型列表判断出的内容类别。</summary>
public enum ClipboardFormatKind
{
    /// <summary>没有可同步的格式（空，或只有不支持的格式）。</summary>
    None,

    /// <summary>本插件写入的内容（带标记类型，仅 macOS）。</summary>
    Own,

    /// <summary>来源程序标记为敏感（密码管理器等），不记录也不同步。</summary>
    Sensitive,

    /// <summary>复制的是文件，暂不支持。</summary>
    Files,

    Text,

    Image
}

/// <summary>类别及要读取的具体类型（MIME / X11 目标 / UTI）。</summary>
/// <param name="Latin1">文字为 ISO-8859-1 编码（X11 的 STRING 目标），否则为 UTF-8。</param>
public sealed record ClipboardFormatChoice(ClipboardFormatKind Kind, string? Type = null, bool Latin1 = false)
{
    public static readonly ClipboardFormatChoice None = new(ClipboardFormatKind.None);
}
