using System.Buffers.Binary;
using System.IO.Compression;

namespace DistPackager;

/// <summary>
/// 生成 .zip：把 Unix 权限写入 ExternalAttributes 高 16 位（含 S_IFREG / S_IFDIR 类型位），
/// 并把中央目录里的 “version made by” 主机标识改为 Unix(3)，这样 unzip / Finder 才会采用这些权限位。
/// </summary>
public static class ZipPackager
{
    public const int S_IFREG = 0x8000;
    public const int S_IFDIR = 0x4000;

    public static int ToExternalAttributes(int unixMode, bool isDirectory)
    {
        int type = isDirectory ? S_IFDIR : S_IFREG;
        int attrs = (type | unixMode) << 16;
        if (isDirectory)
        {
            attrs |= 0x10; // MS-DOS 目录属性
        }
        return attrs;
    }

    public static void Create(string inputDir, string outputFile, string? rootPrefix = null)
    {
        string? outDir = Path.GetDirectoryName(Path.GetFullPath(outputFile));
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        using (var fileStream = new FileStream(outputFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        using (var zip = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: false))
        {
            if (!string.IsNullOrEmpty(rootPrefix))
            {
                AddDirectory(zip, FileEnumerator.CombineRoot(rootPrefix, string.Empty));
            }

            foreach (var item in FileEnumerator.Enumerate(inputDir))
            {
                string name = FileEnumerator.CombineRoot(rootPrefix, item.RelativePath);
                if (item.IsDirectory)
                {
                    AddDirectory(zip, name);
                    continue;
                }

                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = ClampZipTime(File.GetLastWriteTime(item.FullPath));
                entry.ExternalAttributes = ToExternalAttributes(UnixPermissions.GetFileMode(item.FullPath), isDirectory: false);
                using var src = UnixTextFiles.OpenForPackaging(item.FullPath);
                using var dst = entry.Open();
                src.CopyTo(dst);
            }
        }

        MarkCreatedOnUnix(outputFile);
    }

    private static void AddDirectory(ZipArchive zip, string name)
    {
        var entry = zip.CreateEntry(name.TrimEnd('/') + "/");
        entry.LastWriteTime = ClampZipTime(DateTime.Now);
        entry.ExternalAttributes = ToExternalAttributes(UnixPermissions.Directory, isDirectory: true);
    }

    private static DateTimeOffset ClampZipTime(DateTime t)
    {
        var min = new DateTime(1980, 1, 1);
        var max = new DateTime(2107, 12, 31);
        if (t < min) t = min;
        if (t > max) t = max;
        return new DateTimeOffset(t);
    }

    /// <summary>把中央目录每条记录的 version made by 高字节（主机系统）改为 3（Unix）。</summary>
    internal static void MarkCreatedOnUnix(string zipFile)
    {
        using var fs = new FileStream(zipFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long length = fs.Length;
        if (length < 22)
        {
            return;
        }

        // 在文件尾部查找 EOCD（无注释时位于 length-22）
        int tailLen = (int)Math.Min(length, 22 + 65535);
        var tail = new byte[tailLen];
        fs.Seek(length - tailLen, SeekOrigin.Begin);
        fs.ReadExactly(tail);
        int eocd = -1;
        for (int i = tailLen - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                eocd = i;
                break;
            }
        }
        if (eocd < 0)
        {
            throw new InvalidDataException("zip 结尾记录缺失。");
        }

        int total = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
        if (total == 0xFFFF || cdOffset == 0xFFFFFFFF)
        {
            throw new NotSupportedException("暂不支持 zip64 中央目录（客户端包远小于 4GB）。");
        }

        var cd = new byte[cdSize];
        fs.Seek(cdOffset, SeekOrigin.Begin);
        fs.ReadExactly(cd);

        int pos = 0;
        for (int n = 0; n < total; n++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos)) != 0x02014B50)
            {
                throw new InvalidDataException("zip 中央目录损坏。");
            }
            cd[pos + 5] = 3; // 主机系统 = Unix
            if (cd[pos + 4] < 20)
            {
                cd[pos + 4] = 20;
            }
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 28));
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 30));
            int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 32));
            pos += 46 + nameLen + extraLen + commentLen;
        }

        fs.Seek(cdOffset, SeekOrigin.Begin);
        fs.Write(cd);
    }
}
