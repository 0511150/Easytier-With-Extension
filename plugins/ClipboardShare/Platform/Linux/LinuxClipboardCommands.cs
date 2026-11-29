// =====================================================================================
// Linux 剪贴板命令行（纯函数，可在任意系统上测试）：
// - 各工具的参数（wl-paste / wl-copy、xclip、xsel），参数逐个传给进程，不经 shell 解析；
// - 类型列表（wl-paste --list-types、xclip -t TARGETS 的输出）的解析与内容类别选择。
// =====================================================================================

using System.Text;
using ClipboardShare.Clipboard;

namespace ClipboardShare.Platform.Linux;

/// <summary>一条命令：程序（名称或完整路径）与参数。</summary>
public sealed record ClipboardCommand(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>便于诊断的命令行文本（含空格或特殊字符的参数加引号）。</summary>
    public override string ToString()
    {
        var sb = new StringBuilder(FileName);
        foreach (var arg in Arguments)
        {
            sb.Append(' ');
            bool quote = arg.Length == 0 || arg.Any(c => char.IsWhiteSpace(c) || c is ';' or '\'' or '"' or '$' or '|' or '&' or '>' or '<');
            sb.Append(quote ? "'" + arg.Replace("'", "'\\''") + "'" : arg);
        }
        return sb.ToString();
    }
}

/// <summary>各工具的命令参数。</summary>
public static class LinuxClipboardCommands
{
    /// <summary>
    /// wl-paste --watch 每次剪贴板变化时运行的命令：读完内容（避免来源程序写入时遇到断开的管道），再输出一行通知插件；
    /// 插件已退出（管道断开）时结束 wl-paste，不留下孤儿进程。
    /// </summary>
    public const string WatchScript = "trap '' PIPE; cat > /dev/null; echo || kill $PPID";

    /// <summary>wl-paste --list-types：每行一个 MIME 类型。剪贴板为空时退出码非 0。</summary>
    public static ClipboardCommand WlListTypes(string wlPaste = LinuxClipboardTools.WlPasteName) =>
        new(wlPaste, ["--list-types"]);

    /// <summary>wl-paste 读取指定类型（不追加换行）。</summary>
    public static ClipboardCommand WlRead(string type, string wlPaste = LinuxClipboardTools.WlPasteName) =>
        new(wlPaste, ["--no-newline", "--type", type]);

    /// <summary>wl-paste --watch：剪贴板每次变化输出一行（需要合成器支持 data-control 协议，否则立即退出）。</summary>
    public static ClipboardCommand WlWatch(string wlPaste = LinuxClipboardTools.WlPasteName) =>
        new(wlPaste, ["--watch", "sh", "-c", WatchScript]);

    /// <summary>wl-copy 从标准输入写入指定类型（写入后在后台继续提供内容，直到被其他程序替换）。</summary>
    public static ClipboardCommand WlWrite(string type, string wlCopy = LinuxClipboardTools.WlCopyName) =>
        new(wlCopy, ["--type", type]);

    /// <summary>xclip 列出 CLIPBOARD 选区的目标（TARGETS），每行一个。没有所有者时退出码非 0。</summary>
    public static ClipboardCommand XclipTargets(string xclip = LinuxClipboardTools.XclipName) =>
        XclipRead(LinuxClipboardFormats.Targets, xclip);

    /// <summary>xclip 读取 CLIPBOARD 选区的指定目标。</summary>
    public static ClipboardCommand XclipRead(string target, string xclip = LinuxClipboardTools.XclipName) =>
        new(xclip, ["-selection", "clipboard", "-o", "-t", target]);

    /// <summary>xclip 从标准输入写入 CLIPBOARD 选区（写入后转入后台继续提供内容，直到被其他程序替换）。</summary>
    public static ClipboardCommand XclipWrite(string target, string xclip = LinuxClipboardTools.XclipName) =>
        new(xclip, ["-selection", "clipboard", "-i", "-t", target]);

    /// <summary>xsel 读取 CLIPBOARD 选区的文字。</summary>
    public static ClipboardCommand XselRead(string xsel = LinuxClipboardTools.XselName) =>
        new(xsel, ["--clipboard", "--output"]);

    /// <summary>xsel 从标准输入写入 CLIPBOARD 选区的文字（写入后转入后台继续提供内容）。</summary>
    public static ClipboardCommand XselWrite(string xsel = LinuxClipboardTools.XselName) =>
        new(xsel, ["--clipboard", "--input"]);
}

/// <summary>Linux 剪贴板类型（Wayland MIME 类型与 X11 目标名）的解析与选择。</summary>
public static class LinuxClipboardFormats
{
    public const string Targets = "TARGETS";
    public const string Timestamp = "TIMESTAMP";
    public const string Utf8String = "UTF8_STRING";
    public const string XString = "STRING";
    public const string TextPlainUtf8 = "text/plain;charset=utf-8";
    public const string TextPlain = "text/plain";
    public const string ImagePng = "image/png";
    public const string UriList = "text/uri-list";

    /// <summary>KeePassXC 等密码管理器复制密码时附带的类型（KDE 约定，值为 secret）。</summary>
    public const string PasswordManagerHint = "x-kde-passwordManagerHint";

    /// <summary>文件管理器复制文件时附带的类型（Nautilus / Caja / Dolphin 等）。出现时按文件处理，即使同时提供了路径文字。</summary>
    public static readonly IReadOnlyList<string> FileManagerTypes =
    [
        "x-special/gnome-copied-files",
        "x-special/mate-copied-files",
        "application/x-kde4-urilist",
        "application/x-kde-cutselection"
    ];

    /// <summary>可读取的文字类型，按优先顺序；STRING 为 ISO-8859-1，其余为 UTF-8。</summary>
    public static readonly IReadOnlyList<string> TextTypes = [TextPlainUtf8, Utf8String, TextPlain, XString];

    /// <summary>
    /// 解析每行一个类型的输出：去掉首尾空白与回车，忽略空行与重复项（保持原顺序）。
    /// </summary>
    public static IReadOnlyList<string> ParseTypeList(string? output)
    {
        if (string.IsNullOrEmpty(output)) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var line in output.Split('\n'))
        {
            var type = line.Trim();
            if (type.Length > 0 && seen.Add(type)) list.Add(type);
        }
        return list;
    }

    /// <summary>
    /// 按类型列表选择要同步的内容，与 Windows 版的判断顺序一致：
    /// 敏感标记 → 文件管理器复制的文件 → 文字 → PNG 图片 → 只有 URI 列表（文件）→ 无可同步内容。
    /// </summary>
    public static ClipboardFormatChoice Choose(IReadOnlyList<string> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        if (types.Count == 0) return ClipboardFormatChoice.None;

        if (Contains(types, PasswordManagerHint)) return new ClipboardFormatChoice(ClipboardFormatKind.Sensitive);
        if (FileManagerTypes.Any(t => Contains(types, t))) return new ClipboardFormatChoice(ClipboardFormatKind.Files);

        foreach (var textType in TextTypes)
        {
            var actual = Find(types, textType);
            if (actual is not null)
            {
                return new ClipboardFormatChoice(ClipboardFormatKind.Text, actual, Latin1: textType == XString);
            }
        }

        var png = Find(types, ImagePng);
        if (png is not null) return new ClipboardFormatChoice(ClipboardFormatKind.Image, png);
        if (Contains(types, UriList)) return new ClipboardFormatChoice(ClipboardFormatKind.Files);
        return ClipboardFormatChoice.None;
    }

    /// <summary>把读到的文字字节解码（UTF-8 或 ISO-8859-1），按 Windows 版规则截断到 NUL；空文字返回 null。</summary>
    public static string? DecodeText(ReadOnlySpan<byte> data, bool latin1)
    {
        if (data.IsEmpty) return null;
        string text = latin1 ? Encoding.Latin1.GetString(data) : Encoding.UTF8.GetString(data);
        return ClipboardContent.NormalizeText(text);
    }

    /// <summary>类型列表的比较键（用于判断是否需要重新读取内容）。</summary>
    public static string TypesKey(IReadOnlyList<string> types) => string.Join('\n', types);

    private static bool Contains(IReadOnlyList<string> types, string type) => Find(types, type) is not null;

    /// <summary>按 MIME 规则不区分大小写、忽略参数中的空格比较（text/plain;charset=UTF-8 与 text/plain; charset=utf-8 相同）。</summary>
    private static string? Find(IReadOnlyList<string> types, string wanted)
    {
        string key = Canonical(wanted);
        foreach (var t in types)
        {
            if (Canonical(t) == key) return t;
        }
        return null;
    }

    private static string Canonical(string type) => type.Replace(" ", string.Empty).ToLowerInvariant();
}
