using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

/// <summary>
/// 同步路径安全校验、防穿越、嵌套目录拦截与安全备份工具。
/// </summary>
public static class SafeSyncPaths
{
    public const string InternalBackupDir = ".filesync_backup";
    public const string InternalTempDir = ".filesync_tmp";

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] ExtraInvalidChars = ['<', '>', ':', '"', '|', '?', '*'];

    /// <summary>
    /// 规范化相对路径为正斜杠形式并严格校验安全性；非法路径抛出 <see cref="ArgumentException"/>。
    /// </summary>
    public static string NormalizeRelativePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException(Tr("相对路径不能为空", "Relative path cannot be empty"));

        string s = raw.Replace('\\', '/').Trim();
        if (s.StartsWith('/') || s.EndsWith('/'))
            throw new ArgumentException(Tr($"非法相对路径：{raw}", $"Invalid relative path: {raw}"));

        // 拒绝 Windows 盘符前缀（如 C:foo 或 C:/foo）
        if (s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':')
            throw new ArgumentException(Tr($"不允许包含盘符：{raw}", $"Drive prefix is not allowed: {raw}"));

        // 拒绝控制字符
        foreach (char ch in s)
        {
            if (char.IsControl(ch))
                throw new ArgumentException(Tr($"路径包含控制字符：{raw}", $"Path contains control characters: {raw}"));
        }

        var parts = s.Split('/', StringSplitOptions.None);
        for (int i = 0; i < parts.Length; i++)
        {
            string seg = parts[i];
            if (seg.Length == 0 || seg is "." or "..")
                throw new ArgumentException(Tr($"路径包含非法段：{raw}", $"Path contains illegal segment: {raw}"));

            if (seg.EndsWith(' ') || seg.EndsWith('.'))
                throw new ArgumentException(Tr($"路径段不能以空格或点结尾：{raw}", $"Path segment cannot end with space or dot: {raw}"));

            if (seg.IndexOfAny(ExtraInvalidChars) >= 0)
                throw new ArgumentException(Tr($"路径包含非法字符：{raw}", $"Path contains invalid characters: {raw}"));

            // 检查 Windows 保留设备名（无论当前平台，确保跨平台同步安全）
            int dotIdx = seg.IndexOf('.');
            string stem = dotIdx >= 0 ? seg[..dotIdx] : seg;
            if (ReservedWindowsNames.Contains(stem))
                throw new ArgumentException(Tr($"不允许使用保留文件名：{seg}", $"Reserved filename is not allowed: {seg}"));

            if (i == 0 && (seg.Equals(InternalBackupDir, StringComparison.OrdinalIgnoreCase) ||
                           seg.Equals(InternalTempDir, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException(Tr($"不允许访问内部保留目录：{seg}", $"Internal reserved directory is not allowed: {seg}"));
            }
        }

        return string.Join('/', parts);
    }

    public static bool TryNormalizeRelativePath(string? raw, out string normalized)
    {
        try
        {
            normalized = NormalizeRelativePath(raw);
            return true;
        }
        catch
        {
            normalized = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// 把经过验证的相对路径解析为根目录下的绝对路径，并保证结果严格位于根目录内部。
    /// </summary>
    public static string ResolveSafePath(string rootDir, string relPath)
    {
        string norm = NormalizeRelativePath(relPath);
        string fullRoot = NormalizeRoot(rootDir);
        string combined = Path.GetFullPath(Path.Combine(fullRoot, norm.Replace('/', Path.DirectorySeparatorChar)));

        if (!IsStrictlyInside(fullRoot, combined))
            throw new ArgumentException(Tr($"路径越界：{relPath}", $"Path escapes root directory: {relPath}"));

        return combined;
    }

    /// <summary>解析内部子目录路径（如 <c>.filesync_tmp</c> 或 <c>.filesync_backup</c>）。</summary>
    public static string ResolveInternalDir(string rootDir, string internalName)
    {
        string fullRoot = NormalizeRoot(rootDir);
        string combined = Path.GetFullPath(Path.Combine(fullRoot, internalName));
        if (!IsStrictlyInside(fullRoot, combined))
            throw new ArgumentException($"Invalid internal directory: {internalName}");
        return combined;
    }

    /// <summary>校验本地双文件夹同步的两个目录不能相同，也不能互为父子目录。</summary>
    public static void ValidateFolderPair(string? localDir, string? targetDir)
    {
        if (string.IsNullOrWhiteSpace(localDir))
            throw new ArgumentException(Tr("请先选择本机文件夹", "Please select a local folder first"));
        if (string.IsNullOrWhiteSpace(targetDir))
            throw new ArgumentException(Tr("请先选择目标本地文件夹", "Please select a target local folder first"));

        string a = NormalizeRoot(localDir);
        string b = NormalizeRoot(targetDir);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (string.Equals(a, b, cmp))
            throw new ArgumentException(Tr("本机文件夹与目标文件夹不能相同", "Local folder and target folder cannot be the same"));

        if (IsStrictlyInside(a, b) || IsStrictlyInside(b, a))
            throw new ArgumentException(Tr("两个同步文件夹不能互为包含（父子目录）", "The two sync folders cannot be nested inside each other"));
    }

    public static string NormalizeRoot(string rootDir)
    {
        string full = Path.GetFullPath(rootDir);
        string root = Path.GetPathRoot(full) ?? string.Empty;
        if (!string.Equals(full, root, StringComparison.Ordinal))
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    public static bool IsStrictlyInside(string rootDir, string candidateFullPath)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string root = NormalizeRoot(rootDir);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return candidateFullPath.StartsWith(prefix, cmp);
    }

    public static bool IsSymlinkOrReparse(FileSystemInfo fsi) =>
        fsi.LinkTarget is not null || (fsi.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>生成冲突副本相对路径：<c>dir/name.ext</c> -> <c>dir/name.conflict-tag.ext</c>。</summary>
    public static string BuildConflictCopyRelPath(string relPath, string tag)
    {
        string norm = NormalizeRelativePath(relPath);
        int slash = norm.LastIndexOf('/');
        string dir = slash >= 0 ? norm[..(slash + 1)] : string.Empty;
        string fileName = slash >= 0 ? norm[(slash + 1)..] : norm;
        string ext = Path.GetExtension(fileName);
        string stem = fileName[..^ext.Length];
        string safeTag = new(tag.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (string.IsNullOrEmpty(safeTag)) safeTag = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        return $"{dir}{stem}.conflict-{safeTag}{ext}";
    }

    /// <summary>
    /// 安全备份指定文件到 <c>&lt;rootDir&gt;/.filesync_backup/&lt;sessionTag&gt;/&lt;relPath&gt;</c>。
    /// 若源文件不存在则返回 null；返回备份文件绝对路径。
    /// </summary>
    public static Task<string?> BackupFileAsync(string rootDir, string relPath, string sessionTag, bool move = false, CancellationToken ct = default)
    {
        string src = ResolveSafePath(rootDir, relPath);
        if (!File.Exists(src)) return Task.FromResult<string?>(null);

        string safeTag = new(sessionTag.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (string.IsNullOrEmpty(safeTag)) safeTag = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");

        string backupRoot = ResolveInternalDir(rootDir, InternalBackupDir);
        string norm = NormalizeRelativePath(relPath);
        string dest = Path.GetFullPath(Path.Combine(backupRoot, safeTag, norm.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsStrictlyInside(backupRoot, dest))
            throw new ArgumentException($"Backup path escapes backup directory: {relPath}");

        string? parent = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        dest = MakeUniquePath(dest);
        ct.ThrowIfCancellationRequested();
        if (move)
            File.Move(src, dest, overwrite: false);
        else
            File.Copy(src, dest, overwrite: false);

        return Task.FromResult<string?>(dest);
    }

    public static string MakeUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string ext = Path.GetExtension(path);
        string stem = Path.GetFileNameWithoutExtension(path);
        for (int i = 1; i < 10_000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    public static string BuildSessionTag() => DateTime.Now.ToString("yyyyMMdd-HHmmss");
}
