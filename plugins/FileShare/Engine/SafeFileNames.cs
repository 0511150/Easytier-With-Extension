using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSharePlugin.Engine;

/// <summary>
/// 接收端的文件名与路径安全处理：对方发来的文件名不可信，只取最后一段、去掉各平台的非法字符，
/// 最终路径必须位于下载目录内；重名时加序号，不覆盖已有文件。
/// </summary>
public static class SafeFileNames
{
    public const int MaxNameLength = 180;

    /// <summary>三个平台的非法字符并集（Windows 最严格），加上路径分隔符与控制字符。</summary>
    private static readonly char[] InvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> WindowsReserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>把对方给的文件名变成一个安全的单段文件名（任何平台都合法，不含目录）。</summary>
    public static string Sanitize(string? remoteName)
    {
        string name = remoteName ?? string.Empty;
        // 只取最后一段（两种分隔符都算）
        int cut = name.LastIndexOfAny(['/', '\\']);
        if (cut >= 0) name = name[(cut + 1)..];

        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsControl(c) || Array.IndexOf(InvalidChars, c) >= 0 || IsBidiControl(c)) sb.Append('_');
            else sb.Append(c);
        }
        name = sb.ToString().Trim().TrimEnd('.', ' ');
        // 去掉开头的点（"." / ".." / 隐藏文件）
        name = name.TrimStart('.');
        if (name.Length == 0) name = "file";

        var (stem, ext) = Split(name);
        if (WindowsReserved.Contains(stem)) stem = "_" + stem;
        name = stem + ext;

        if (name.Length > MaxNameLength)
        {
            if (ext.Length > 20) ext = string.Empty;
            stem = TrimSurrogate(stem, MaxNameLength - ext.Length);
            name = stem + ext;
        }
        return name;
    }

    /// <summary>
    /// 下载目录内不与已有文件重名的路径：<c>a.txt</c> → <c>a (1).txt</c> → <c>a (2).txt</c> …
    /// <paramref name="exists"/> 用于测试注入，缺省为检查文件或目录是否存在。
    /// </summary>
    public static string UniquePath(string directory, string safeName, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        string candidate = Combine(directory, safeName);
        if (!exists(candidate)) return candidate;
        var (stem, ext) = Split(safeName);
        for (int i = 1; i < 10_000; i++)
        {
            candidate = Combine(directory, $"{stem} ({i}){ext}");
            if (!exists(candidate)) return candidate;
        }
        return Combine(directory, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    /// <summary>未完成下载的临时文件名：同一分享者的同一文件同一版本固定为同一个名字，便于断点续传。</summary>
    public static string PartFileName(string safeName, string sharerDeviceId, string fileId, string sha256)
    {
        string tag = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes($"{sharerDeviceId}|{fileId}|{sha256}")))[..12];
        string stem = TrimSurrogate(safeName, MaxNameLength - 20);
        return $"{stem}.{tag}.part";
    }

    /// <summary>已有断点继续写原目录，删除断点后新任务改用当前目录。</summary>
    public static string DownloadDirectoryFor(string current, IReadOnlyDictionary<string, string> partials, string partName)
    {
        if (!partials.TryGetValue(partName, out var original) || string.IsNullOrWhiteSpace(original) ||
            !Path.IsPathFullyQualified(original)) return current;
        return File.Exists(Combine(original, partName)) ? original : current;
    }

    /// <summary>拼出下载目录内的路径；结果不在目录内（理论上不会发生，名字已清洗）时抛出异常。</summary>
    public static string Combine(string directory, string safeName)
    {
        string root = Path.GetFullPath(directory);
        string full = Path.GetFullPath(Path.Combine(root, safeName));
        if (!IsInside(root, full)) throw new InvalidOperationException(Tr("文件名无效", "Invalid file name"));
        return full;
    }

    /// <summary><paramref name="path"/> 是否是 <paramref name="root"/> 目录内的直接子项。</summary>
    public static bool IsInside(string root, string path)
    {
        string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string p = Path.GetFullPath(path);
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string? parent = Path.GetDirectoryName(p);
        return parent is not null && string.Equals(Path.TrimEndingDirectorySeparator(parent), r, cmp);
    }

    private static (string Stem, string Ext) Split(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot > 0 ? (name[..dot], name[dot..]) : (name, string.Empty);
    }

    private static string TrimSurrogate(string s, int max)
    {
        if (s.Length <= max) return s;
        if (max > 0 && char.IsHighSurrogate(s[max - 1])) max--;
        return s[..Math.Max(0, max)];
    }

    private static bool IsBidiControl(char c) =>
        c is '‎' or '‏' or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩');

    // ---------------- 默认下载目录 ----------------

    /// <summary>默认下载目录：系统“下载”文件夹下的 <see cref="DefaultFolderName"/>（不直接放进“下载”）。</summary>
    public static string DefaultDownloadDirectory() => Path.Combine(SystemDownloadsDirectory(), DefaultFolderName);

    /// <summary>默认下载目录在“下载”文件夹里的名字。</summary>
    public const string DefaultFolderName = "Easytier_FileShare";

    /// <summary>旧版本把文件直接下载到“下载”文件夹：设置里还是它时改为 <see cref="DefaultDownloadDirectory"/>。</summary>
    public static bool IsBareSystemDownloads(string path)
    {
        try
        {
            var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(SystemDownloadsDirectory())), cmp);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>当前系统的“下载”文件夹（Windows 读注册表的已知文件夹，Linux 读 XDG user-dirs，macOS 为 ~/Downloads）。</summary>
    public static string SystemDownloadsDirectory()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string raw && !string.IsNullOrWhiteSpace(raw))
                {
                    string expanded = Environment.ExpandEnvironmentVariables(raw);
                    if (Path.IsPathFullyQualified(expanded)) return expanded;
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".config");
                string file = Path.Combine(config, "user-dirs.dirs");
                if (File.Exists(file) && ParseXdgDownloadDir(File.ReadAllLines(file), home) is { } dir) return dir;
            }
        }
        catch
        {
            // 读取失败时用 ~/Downloads
        }
        return Path.Combine(home, "Downloads");
    }

    /// <summary>解析 <c>user-dirs.dirs</c> 中的 <c>XDG_DOWNLOAD_DIR="$HOME/下载"</c>；没有或无效时返回 null。</summary>
    public static string? ParseXdgDownloadDir(IEnumerable<string> lines, string home)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (!line.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal)) continue;
            var value = line["XDG_DOWNLOAD_DIR=".Length..].Trim().Trim('"');
            if (value.StartsWith("$HOME", StringComparison.Ordinal)) value = home + value[5..];
            if (value.Length == 0 || !value.StartsWith('/')) return null;
            // $HOME/ 本身表示禁用该目录
            if (Path.TrimEndingDirectorySeparator(value) == Path.TrimEndingDirectorySeparator(home)) return null;
            return value;
        }
        return null;
    }
}
