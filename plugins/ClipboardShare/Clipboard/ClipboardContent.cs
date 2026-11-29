namespace ClipboardShare.Clipboard;

/// <summary>
/// 从系统剪贴板读到的原始内容：文字，或图片（优先 PNG 格式，否则为 CF_DIB）。
/// <see cref="IClipboardBackend"/> 对外只给出 <see cref="Text"/> 或 <see cref="Png"/>；<see cref="Dib"/> 只在 Windows 实现内部使用（转换为 PNG 后再交出）。
/// </summary>
public sealed record ClipboardContent(string? Text, byte[]? Png, byte[]? Dib)
{
    /// <summary>
    /// 按 Windows 版的规则整理读到的文字：截断到第一个 NUL（C 字符串结尾），空字符串视为没有文字（返回 null）。
    /// </summary>
    public static string? NormalizeText(string? text)
    {
        if (text is null) return null;
        int nul = text.IndexOf('\0');
        if (nul >= 0) text = text[..nul];
        return text.Length > 0 ? text : null;
    }
}

/// <summary>各平台共用的提示文字（与 Windows 版一致）。</summary>
public static class ClipboardMessages
{
    public const string Sensitive = "复制的内容被来源程序标记为敏感（如密码），未记录也未同步";
    public const string Files = "暂不支持同步文件，仅同步文字与图片";
    public const string NotRunning = "剪贴板监听未启动";
    public const string TextTooLarge = "复制的文字超过 20 MB，未记录";
    public const string ImageTooLarge = "复制的图片超过 20 MB，未记录";
}
