namespace DistPackager;

/// <summary>枚举待打包目录的条目：相对路径统一为正斜杠，按序号排序，保证输出可重复。</summary>
public static class FileEnumerator
{
    public readonly record struct Item(string FullPath, string RelativePath, bool IsDirectory);

    public static List<Item> Enumerate(string inputDir)
    {
        string root = Path.GetFullPath(inputDir);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"输入目录不存在：{root}");
        }

        var items = new List<Item>();
        foreach (string path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            items.Add(new Item(path, rel, Directory.Exists(path)));
        }
        items.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return items;
    }

    public static string CombineRoot(string? rootPrefix, string relative)
    {
        string prefix = (rootPrefix ?? string.Empty).Replace('\\', '/').Trim('/');
        return prefix.Length == 0 ? relative : relative.Length == 0 ? prefix : prefix + "/" + relative;
    }
}
