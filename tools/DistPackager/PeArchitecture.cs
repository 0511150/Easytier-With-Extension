namespace DistPackager;

/// <summary>
/// 读取 Windows PE 文件（.exe / .dll / .sys）的 COFF Machine 字段与 CLR 头，检查分发目录里的原生文件是否都是目标架构，
/// 防止 win-arm64 包里混进 x64 原生文件（或反过来）。
/// <list type="bullet">
/// <item>x64 应为 0x8664，arm64 应为 0xAA64（ReadyToRun 编译过的托管程序集的 Machine 也是目标架构）；</item>
/// <item>纯 IL 的 AnyCPU 托管程序集（有 CLR 头、ILONLY、未要求 32 位、Machine 为 0x14C）与架构无关，跳过；</item>
/// <item>扩展名是 .exe / .dll / .sys 却不是 PE 的文件（例如占位用的文本文件）视为错误。</item>
/// </list>
/// </summary>
public static class PeArchitecture
{
    public const ushort MachineI386 = 0x014C;
    public const ushort MachineArm = 0x01C4;
    public const ushort MachineAmd64 = 0x8664;
    public const ushort MachineArm64 = 0xAA64;
    public const ushort MachineArm64EC = 0xA641;

    public const uint ComImageFlagsIlOnly = 0x00000001;
    public const uint ComImageFlags32BitRequired = 0x00000002;

    private const int ClrDirectoryIndex = 14; // IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR

    /// <summary>参与检查的扩展名（.sys 视为驱动，也要检查）。</summary>
    public static readonly IReadOnlyList<string> CheckedExtensions = [".exe", ".dll", ".sys"];

    /// <summary>一个 PE 文件的头信息。<see cref="Error"/> 不为空时表示不是有效的 PE 文件。</summary>
    public readonly record struct PeInfo(ushort Machine, bool HasClrHeader, uint CorFlags, string? Error)
    {
        public bool IsPe => Error is null;

        /// <summary>纯 IL、AnyCPU 的托管程序集（与处理器架构无关）。</summary>
        public bool IsIlOnlyAnyCpu =>
            IsPe && HasClrHeader && Machine == MachineI386 &&
            (CorFlags & ComImageFlagsIlOnly) != 0 && (CorFlags & ComImageFlags32BitRequired) == 0;
    }

    public sealed record Mismatch(string RelativePath, string Actual);

    public sealed record VerifyResult(string Arch, int CheckedFiles, int SkippedIlOnly, IReadOnlyList<Mismatch> Mismatches)
    {
        public bool Success => Mismatches.Count == 0;
    }

    /// <summary>把 --arch 参数换算成 Machine 值：x64 / amd64 / x86_64 → 0x8664，arm64 / aarch64 → 0xAA64。</summary>
    public static ushort ParseArch(string arch)
    {
        ArgumentNullException.ThrowIfNull(arch);
        return arch.Trim().ToLowerInvariant() switch
        {
            "x64" or "amd64" or "x86_64" => MachineAmd64,
            "arm64" or "aarch64" => MachineArm64,
            _ => throw new ArgumentException($"不支持的架构：{arch}（可选 x64、arm64）。")
        };
    }

    public static string DescribeMachine(ushort machine) => machine switch
    {
        MachineI386 => "x86",
        MachineArm => "arm",
        MachineAmd64 => "x64",
        MachineArm64 => "arm64",
        MachineArm64EC => "arm64ec",
        _ => $"0x{machine:X4}"
    };

    public static PeInfo Read(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(fs);
    }

    /// <summary>解析 DOS 头 → PE 签名 → COFF 头 → 可选头的 CLR 目录 → COR20 头的 Flags。</summary>
    public static PeInfo Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        long length = stream.Length;
        static PeInfo Bad(string error) => new(0, false, 0, error);

        if (length < 0x40 || ReadUInt16(stream, 0) != 0x5A4D) // "MZ"
        {
            return Bad("不是 PE 文件（缺少 MZ 头）");
        }
        long peOffset = ReadUInt32(stream, 0x3C);
        if (peOffset <= 0 || peOffset + 24 > length || ReadUInt32(stream, peOffset) != 0x00004550) // "PE\0\0"
        {
            return Bad("不是 PE 文件（缺少 PE 签名）");
        }

        long coff = peOffset + 4;
        ushort machine = ReadUInt16(stream, coff);
        ushort sectionCount = ReadUInt16(stream, coff + 2);
        ushort optionalHeaderSize = ReadUInt16(stream, coff + 16);
        long optional = coff + 20;
        if (optionalHeaderSize < 2 || optional + optionalHeaderSize > length)
        {
            return new PeInfo(machine, false, 0, null);
        }

        ushort magic = ReadUInt16(stream, optional);
        int dirCountOffset = magic switch { 0x10B => 92, 0x20B => 108, _ => -1 };
        if (dirCountOffset < 0 || dirCountOffset + 4 > optionalHeaderSize)
        {
            return new PeInfo(machine, false, 0, null);
        }
        uint dirCount = ReadUInt32(stream, optional + dirCountOffset);
        long clrDir = optional + dirCountOffset + 4 + ClrDirectoryIndex * 8L;
        if (dirCount <= ClrDirectoryIndex || clrDir + 8 > optional + optionalHeaderSize)
        {
            return new PeInfo(machine, false, 0, null);
        }
        uint clrRva = ReadUInt32(stream, clrDir);
        uint clrSize = ReadUInt32(stream, clrDir + 4);
        if (clrRva == 0 || clrSize == 0)
        {
            return new PeInfo(machine, false, 0, null);
        }

        // CLR 头的 RVA 换算成文件偏移（查节表）
        long sections = optional + optionalHeaderSize;
        long? corOffset = null;
        for (int i = 0; i < sectionCount; i++)
        {
            long s = sections + i * 40L;
            if (s + 40 > length) break;
            uint virtualSize = ReadUInt32(stream, s + 8);
            uint virtualAddress = ReadUInt32(stream, s + 12);
            uint rawSize = ReadUInt32(stream, s + 16);
            uint rawPointer = ReadUInt32(stream, s + 20);
            uint span = Math.Max(virtualSize, rawSize);
            if (clrRva >= virtualAddress && clrRva < (long)virtualAddress + span)
            {
                corOffset = rawPointer + (long)(clrRva - virtualAddress);
                break;
            }
        }
        // 有 CLR 目录但读不到 COR20 头：按托管程序集处理，Flags 记为 0（不视为纯 IL）
        uint flags = corOffset is { } off && off + 20 <= length ? ReadUInt32(stream, off + 16) : 0;
        return new PeInfo(machine, true, flags, null);
    }

    /// <summary>递归检查 <paramref name="inputDir"/> 下所有 .exe / .dll / .sys 是否为 <paramref name="arch"/> 架构。</summary>
    public static VerifyResult Verify(string inputDir, string arch)
    {
        ushort expected = ParseArch(arch);
        string root = Path.GetFullPath(inputDir);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"输入目录不存在：{root}");
        }

        int checkedFiles = 0;
        int skipped = 0;
        var mismatches = new List<Mismatch>();
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => CheckedExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Select(f => (Full: f, Rel: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .OrderBy(f => f.Rel, StringComparer.Ordinal);
        foreach (var (full, rel) in files)
        {
            checkedFiles++;
            PeInfo info;
            try
            {
                info = Read(full);
            }
            catch (EndOfStreamException)
            {
                info = new PeInfo(0, false, 0, "PE 头不完整");
            }
            if (!info.IsPe)
            {
                mismatches.Add(new Mismatch(rel, info.Error!));
                continue;
            }
            if (info.IsIlOnlyAnyCpu)
            {
                skipped++;
                continue;
            }
            if (info.Machine != expected)
            {
                string kind = info.HasClrHeader ? "托管程序集 " : string.Empty;
                mismatches.Add(new Mismatch(rel, $"{kind}{DescribeMachine(info.Machine)}"));
            }
        }
        return new VerifyResult(DescribeMachine(expected), checkedFiles, skipped, mismatches);
    }

    private static ushort ReadUInt16(Stream s, long offset)
    {
        Span<byte> b = stackalloc byte[2];
        ReadAt(s, offset, b);
        return (ushort)(b[0] | (b[1] << 8));
    }

    private static uint ReadUInt32(Stream s, long offset)
    {
        Span<byte> b = stackalloc byte[4];
        ReadAt(s, offset, b);
        return (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
    }

    private static void ReadAt(Stream s, long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset + buffer.Length > s.Length)
        {
            throw new EndOfStreamException();
        }
        s.Position = offset;
        s.ReadExactly(buffer);
    }
}
