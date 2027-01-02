using System.Text.Json.Serialization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

public sealed record FsRootEntry(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("path")] string Path);

public sealed record FsItemEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("full_path")] string FullPath,
    [property: JsonPropertyName("is_dir")] bool IsDir,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("mtime_ms")] long MtimeMs);

public sealed record FsListResult(
    string CurrentPath,
    string? ParentPath,
    List<FsItemEntry> Entries);

public sealed record FsWalkResult(
    string BaseDir,
    bool IsDir,
    List<FileEntry> Files,
    List<string> EmptyDirs);

/// <summary>
/// 本地与远端共用的文件系统浏览辅助类：
/// 提供常用目录、列目录、新建文件夹与递归扫描（用于双栏文件传输）。
/// </summary>
public static class LocalFileBrowser
{
    public static List<FsRootEntry> GetRoots()
    {
        var roots = new List<FsRootEntry>();
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(cmp);

        void TryAdd(string label, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string full = Path.GetFullPath(path);
                if (!Directory.Exists(full)) return;
                if (seen.Add(NormalizeCompareKey(full)))
                    roots.Add(new FsRootEntry(label, full));
            }
            catch
            {
            }
        }

        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TryAdd(Tr("桌面", "Desktop"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        TryAdd(Tr("文档", "Documents"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            TryAdd(Tr("下载", "Downloads"), Path.Combine(userHome, "Downloads"));
            TryAdd(Tr("主目录", "Home"), userHome);
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                string name = drive.Name;
                TryAdd(name.TrimEnd('\\'), name);
            }
        }
        catch
        {
        }

        return roots;
    }

    public static string GetDefaultPath()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
            return Path.GetFullPath(desktop);

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
            return Path.GetFullPath(home);

        try
        {
            var firstDrive = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady);
            if (firstDrive is not null) return firstDrive.Name;
        }
        catch
        {
        }

        return OperatingSystem.IsWindows() ? string.Empty : "/";
    }

    public static FsListResult ListDirectory(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            if (OperatingSystem.IsWindows())
            {
                var drives = new List<FsItemEntry>();
                try
                {
                    foreach (var d in DriveInfo.GetDrives())
                    {
                        if (!d.IsReady) continue;
                        drives.Add(new FsItemEntry(d.Name, d.Name, IsDir: true, Size: 0, MtimeMs: 0));
                    }
                }
                catch
                {
                }
                return new FsListResult(string.Empty, null, drives);
            }
            rawPath = "/";
        }

        if (rawPath.Contains('\0'))
            throw new ArgumentException(Tr("路径无效", "Invalid path"));

        string full = Path.GetFullPath(rawPath);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException(Tr($"目录不存在：{full}", $"Directory not found: {full}"));

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };

        var entries = new List<FsItemEntry>();
        var di = new DirectoryInfo(full);
        foreach (var fsi in di.EnumerateFileSystemInfos("*", opts))
        {
            try
            {
                if (IsInternalName(fsi.Name)) continue;
                bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                long size = 0;
                if (!isDir && fsi is FileInfo fi)
                    size = fi.Length;
                long mtimeMs = new DateTimeOffset(fsi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                entries.Add(new FsItemEntry(fsi.Name, fsi.FullName, isDir, size, mtimeMs));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        entries.Sort((a, b) =>
        {
            int dirCmp = b.IsDir.CompareTo(a.IsDir);
            return dirCmp != 0 ? dirCmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        string? parent = Directory.GetParent(full)?.FullName;
        if (parent is null && OperatingSystem.IsWindows())
            parent = string.Empty; // 返回盘符列表

        return new FsListResult(full, parent, entries);
    }

    public static string CreateDirectory(string parentPath, string folderName)
    {
        if (string.IsNullOrWhiteSpace(parentPath) || parentPath.Contains('\0'))
            throw new ArgumentException(Tr("父目录无效", "Invalid parent directory"));

        string trimmed = (folderName ?? string.Empty).Trim();
        if (!SafeSyncPaths.TryNormalizeRelativePath(trimmed, out var norm) || norm.Contains('/'))
            throw new ArgumentException(Tr("文件夹名称无效", "Invalid folder name"));

        string parentFull = Path.GetFullPath(parentPath);
        if (!Directory.Exists(parentFull))
            throw new DirectoryNotFoundException(Tr($"父目录不存在：{parentFull}", $"Parent directory not found: {parentFull}"));

        string target = Path.Combine(parentFull, norm);
        Directory.CreateDirectory(target);
        return target;
    }

    public static FsWalkResult WalkForTransfer(string itemPath)
    {
        if (string.IsNullOrWhiteSpace(itemPath) || itemPath.Contains('\0'))
            throw new ArgumentException(Tr("路径无效", "Invalid path"));

        string full = Path.GetFullPath(itemPath);
        if (File.Exists(full))
        {
            var fi = new FileInfo(full);
            long mtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            string baseDir = Path.GetDirectoryName(full) ?? Path.GetPathRoot(full) ?? full;
            return new FsWalkResult(baseDir, IsDir: false, [new FileEntry(fi.Name, fi.Length, mtimeMs)], []);
        }

        if (!Directory.Exists(full))
            throw new FileNotFoundException(Tr($"路径不存在：{full}", $"Path not found: {full}"));

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };

        var files = new List<FileEntry>();
        var emptyDirs = new List<string>();
        var stack = new Stack<(string FullDir, string RelDir)>();
        stack.Push((full, string.Empty));

        while (stack.Count > 0)
        {
            var (curDir, relDir) = stack.Pop();
            bool hasChild = false;
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(curDir).EnumerateFileSystemInfos("*", opts);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var fsi in children)
            {
                try
                {
                    if (IsInternalName(fsi.Name)) continue;
                    if (SafeSyncPaths.IsSymlinkOrReparse(fsi)) continue;

                    string rawRel = string.IsNullOrEmpty(relDir) ? fsi.Name : $"{relDir}/{fsi.Name}";
                    if (!SafeSyncPaths.TryNormalizeRelativePath(rawRel, out var normRel)) continue;

                    hasChild = true;
                    bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                    if (isDir)
                    {
                        stack.Push((fsi.FullName, normRel));
                    }
                    else if (fsi is FileInfo fi)
                    {
                        long mtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        files.Add(new FileEntry(normRel, fi.Length, mtimeMs));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            if (!hasChild && !string.IsNullOrEmpty(relDir))
                emptyDirs.Add(relDir);
        }

        files.Sort((a, b) => string.Compare(a.RelPath, b.RelPath, StringComparison.Ordinal));
        emptyDirs.Sort(StringComparer.Ordinal);
        return new FsWalkResult(full, IsDir: true, files, emptyDirs);
    }

    public static string JoinRemotePath(string baseDir, string childName)
    {
        bool win = baseDir.Contains('\\') || (baseDir.Length >= 2 && baseDir[1] == ':');
        char sep = win ? '\\' : '/';
        string cleanChild = childName.Trim('/', '\\');
        if (string.IsNullOrEmpty(baseDir)) return cleanChild;

        string trimmed = baseDir.TrimEnd('/', '\\');
        if (trimmed.Length == 0) return $"{sep}{cleanChild}";
        if (win && trimmed.Length == 2 && trimmed[1] == ':')
            return $"{trimmed}{sep}{cleanChild}";
        return $"{trimmed}{sep}{cleanChild}";
    }

    private static bool IsInternalName(string name) =>
        name.Equals(SafeSyncPaths.InternalTempDir, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(SafeSyncPaths.InternalBackupDir, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeCompareKey(string fullPath)
    {
        string root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (!string.Equals(fullPath, root, StringComparison.Ordinal))
            return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullPath;
    }
}
