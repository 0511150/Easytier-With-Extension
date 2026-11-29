using System.Formats.Tar;
using System.IO.Compression;

namespace DistPackager;

/// <summary>生成 .tar.gz，文件权限按 <see cref="UnixPermissions"/> 规则设置。</summary>
public static class TarPackager
{
    public static void Create(string inputDir, string outputFile, string? rootPrefix = null)
    {
        string? outDir = Path.GetDirectoryName(Path.GetFullPath(outputFile));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        using var fileStream = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None);
        using var gzip = new GZipStream(fileStream, CompressionLevel.Optimal);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false);

        if (!string.IsNullOrEmpty(rootPrefix))
        {
            WriteDirectory(tar, FileEnumerator.CombineRoot(rootPrefix, string.Empty));
        }

        foreach (var item in FileEnumerator.Enumerate(inputDir))
        {
            string name = FileEnumerator.CombineRoot(rootPrefix, item.RelativePath);
            if (item.IsDirectory)
            {
                WriteDirectory(tar, name);
                continue;
            }

            var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                Mode = (UnixFileMode)UnixPermissions.GetFileMode(item.FullPath),
                ModificationTime = File.GetLastWriteTimeUtc(item.FullPath),
                Uid = 0,
                Gid = 0,
            };
            using var data = UnixTextFiles.OpenForPackaging(item.FullPath);
            entry.DataStream = data;
            tar.WriteEntry(entry);
        }
    }

    private static void WriteDirectory(TarWriter tar, string name)
    {
        var dir = new PaxTarEntry(TarEntryType.Directory, name.TrimEnd('/') + "/")
        {
            Mode = (UnixFileMode)UnixPermissions.Directory,
            ModificationTime = DateTimeOffset.UtcNow,
        };
        tar.WriteEntry(dir);
    }
}
