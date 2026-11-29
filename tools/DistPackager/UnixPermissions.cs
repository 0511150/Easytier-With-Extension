using System.Buffers.Binary;

namespace DistPackager;

/// <summary>按文件头魔数与名称规则决定打包时的 Unix 权限。</summary>
public static class UnixPermissions
{
    public const int Executable = 0b111_101_101; // 0755
    public const int Regular = 0b110_100_100;    // 0644
    public const int Directory = 0b111_101_101;  // 0755

    /// <summary>无扩展名、但必须可执行的程序名（apphost 与核心程序；即使不是 ELF / Mach-O 也按可执行处理）。</summary>
    private static readonly HashSet<string> KnownExecutableNames = new(StringComparer.Ordinal)
    {
        "EasyTierClient", "easytier-core", "easytier-cli",
    };

    private static readonly string[] ScriptExtensions = { ".sh", ".command" };

    /// <summary>判断文件的前若干字节是否为 ELF 或 Mach-O（含胖二进制）。</summary>
    public static bool IsNativeExecutableHeader(ReadOnlySpan<byte> head)
    {
        if (head.Length < 4)
        {
            return false;
        }

        // ELF：7F 'E' 'L' 'F'
        if (head[0] == 0x7F && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F')
        {
            return true;
        }

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(head);
        switch (magic)
        {
            case 0xFEEDFACE: // Mach-O 32 位
            case 0xFEEDFACF: // Mach-O 64 位
            case 0xCEFAEDFE: // Mach-O 32 位（小端存储）
            case 0xCFFAEDFE: // Mach-O 64 位（小端存储，x86_64 / arm64 常见）
                return true;
            case 0xCAFEBABE: // 胖二进制（与 Java class 同魔数：fat 的第二个字段是架构数，很小；class 文件是版本号 >= 45）
            case 0xCAFEBABF: // 64 位胖二进制
                if (head.Length < 8)
                {
                    return true;
                }
                return BinaryPrimitives.ReadUInt32BigEndian(head[4..]) is >= 1 and < 40;
            default:
                return false;
        }
    }

    /// <summary>某个文件应使用的 Unix 权限位（不含类型位）。</summary>
    public static int GetFileMode(string filePath)
    {
        string name = Path.GetFileName(filePath);
        string ext = Path.GetExtension(name);

        foreach (string scriptExt in ScriptExtensions)
        {
            if (string.Equals(ext, scriptExt, StringComparison.OrdinalIgnoreCase))
            {
                return Executable;
            }
        }

        if (ext.Length == 0 && KnownExecutableNames.Contains(name))
        {
            return Executable;
        }

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> head = stackalloc byte[8];
            int read = stream.Read(head);
            if (IsNativeExecutableHeader(head[..read]))
            {
                return Executable;
            }
        }
        catch (IOException)
        {
        }

        return Regular;
    }
}
