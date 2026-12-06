using static EasyTierExt.Contracts.Localization.Lang;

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

/// <summary>各平台共用的提示文字（一行、精简，主程序支持时作为顶栏通知显示）。</summary>
public static class ClipboardMessages
{
    public static string Files => Tr("暂不支持同步文件", "Syncing files isn't supported yet");
    public static string NotRunning => Tr("剪贴板监听未启动", "Clipboard watching isn't running");
    public static string TextTooLarge => Tr("文字超过 20 MB，未记录", "Text is over 20 MB and wasn't recorded");
    public static string ImageTooLarge => Tr("图片超过 20 MB，未记录", "Image is over 20 MB and wasn't recorded");
}
