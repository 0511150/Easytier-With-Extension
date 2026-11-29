#if DISTPACKAGER_TESTS
// DistPackager verify-arch：按 PE 头的 Machine 字段检查 Windows 包里的原生文件架构（见 DistPackagerTests.cs 的说明）。
using System.Buffers.Binary;
using DistPackager;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class DistPackagerVerifyArchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "et_verifyarch_test_" + Guid.NewGuid().ToString("N"));

    public DistPackagerVerifyArchTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>
    /// 构造最小的 PE 文件：DOS 头（e_lfanew = 0x40）+ PE 签名 + COFF 头 + 可选头（16 个数据目录）+ 一个节；
    /// <paramref name="corFlags"/> 不为 null 时在节里放 COR20 头（RVA 0x1000 → 文件偏移 0x200）并填写 CLR 数据目录。
    /// </summary>
    internal static byte[] MakePe(ushort machine, bool pe32Plus = true, uint? corFlags = null)
    {
        var b = new byte[0x400];
        b[0] = (byte)'M';
        b[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0x3C), 0x40);
        b[0x40] = (byte)'P';
        b[0x41] = (byte)'E';
        const int coff = 0x44;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(coff), machine);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(coff + 2), 1); // NumberOfSections
        ushort optionalSize = (ushort)(pe32Plus ? 240 : 224);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(coff + 16), optionalSize);
        const int optional = coff + 20;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(optional), (ushort)(pe32Plus ? 0x20B : 0x10B));
        int dirCount = optional + (pe32Plus ? 108 : 92);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(dirCount), 16);
        if (corFlags is { } flags)
        {
            int clrDir = dirCount + 4 + 14 * 8;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(clrDir), 0x1000);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(clrDir + 4), 72);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x200), 72); // COR20.cb
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x200 + 16), flags);
        }
        int section = optional + optionalSize;
        ".text"u8.CopyTo(b.AsSpan(section));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(section + 8), 0x200);   // VirtualSize
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(section + 12), 0x1000); // VirtualAddress
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(section + 16), 0x200);  // SizeOfRawData
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(section + 20), 0x200);  // PointerToRawData
        return b;
    }

    private string Write(string relative, byte[] content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void Read_ParsesMachineAndClrHeader()
    {
        var native = PeArchitecture.Read(Write("a.dll", MakePe(PeArchitecture.MachineArm64)));
        Assert.True(native.IsPe);
        Assert.Equal(PeArchitecture.MachineArm64, native.Machine);
        Assert.False(native.HasClrHeader);
        Assert.False(native.IsIlOnlyAnyCpu);

        var anyCpu = PeArchitecture.Read(Write("il.dll", MakePe(PeArchitecture.MachineI386, pe32Plus: false, corFlags: PeArchitecture.ComImageFlagsIlOnly)));
        Assert.True(anyCpu.HasClrHeader);
        Assert.True(anyCpu.IsIlOnlyAnyCpu);

        // 要求 32 位的纯 IL 程序集（x86）、ReadyToRun 编译过的托管程序集都按 Machine 判断
        Assert.False(PeArchitecture.Read(Write("x86.dll", MakePe(PeArchitecture.MachineI386, false,
            PeArchitecture.ComImageFlagsIlOnly | PeArchitecture.ComImageFlags32BitRequired))).IsIlOnlyAnyCpu);
        var r2r = PeArchitecture.Read(Write("r2r.dll", MakePe(PeArchitecture.MachineArm64, true, 0x4)));
        Assert.True(r2r.HasClrHeader);
        Assert.False(r2r.IsIlOnlyAnyCpu);
        Assert.Equal(PeArchitecture.MachineArm64, r2r.Machine);

        // x86 原生文件（没有 CLR 头）不能当作 AnyCPU 跳过
        Assert.False(PeArchitecture.Read(Write("native-x86.dll", MakePe(PeArchitecture.MachineI386, false))).IsIlOnlyAnyCpu);

        var text = PeArchitecture.Read(Write("WinDivert64.sys", "placeholder: WinDivert does not support ARM64\n"u8.ToArray()));
        Assert.False(text.IsPe);
        var truncated = PeArchitecture.Read(Write("short.dll", MakePe(PeArchitecture.MachineArm64)[..0x50]));
        Assert.False(truncated.IsPe);
    }

    [Theory]
    [InlineData("x64", PeArchitecture.MachineAmd64)]
    [InlineData("AMD64", PeArchitecture.MachineAmd64)]
    [InlineData("arm64", PeArchitecture.MachineArm64)]
    [InlineData(" aarch64 ", PeArchitecture.MachineArm64)]
    public void ParseArch_AcceptsCommonNames(string arch, ushort expected)
    {
        Assert.Equal(expected, PeArchitecture.ParseArch(arch));
    }

    [Fact]
    public void ParseArch_RejectsUnknown()
    {
        Assert.Throws<ArgumentException>(() => PeArchitecture.ParseArch("x86"));
        Assert.Equal(1, Program.Main(["verify-arch", "--input", _root, "--arch", "mips"]));
    }

    [Fact]
    public void Verify_PassesForMatchingArchitecture_AndSkipsIlOnlyAssemblies()
    {
        Write("EasyTierClient.exe", MakePe(PeArchitecture.MachineArm64));
        Write("EasyTierClient.dll", MakePe(PeArchitecture.MachineArm64, true, 0x4)); // ReadyToRun（arm64）
        Write("Facade.dll", MakePe(PeArchitecture.MachineI386, false, PeArchitecture.ComImageFlagsIlOnly)); // 纯 IL AnyCPU
        Write("core/easytier-core.exe", MakePe(PeArchitecture.MachineArm64));
        Write("core/wintun.dll", MakePe(PeArchitecture.MachineArm64));
        Write("core/readme.txt", "不检查非 PE 扩展名"u8.ToArray());
        Write("createdump", "无扩展名的文件不检查"u8.ToArray());

        var result = PeArchitecture.Verify(_root, "arm64");
        Assert.True(result.Success);
        Assert.Equal("arm64", result.Arch);
        Assert.Equal(5, result.CheckedFiles);
        Assert.Equal(1, result.SkippedIlOnly);
        Assert.Equal(0, Program.Run(["verify-arch", "--input", _root, "--arch", "arm64"]));
        Assert.Equal(1, Program.Run(["verify-arch", "--input", _root, "--arch", "x64"]));
    }

    [Fact]
    public void Verify_ListsMismatchedAndNonPeFiles()
    {
        Write("EasyTierClient.exe", MakePe(PeArchitecture.MachineArm64));
        Write("runtimes/av_libglesv2.dll", MakePe(PeArchitecture.MachineAmd64));                       // 混进来的 x64 原生库
        Write("Managed.X64.dll", MakePe(PeArchitecture.MachineAmd64, true, PeArchitecture.ComImageFlagsIlOnly)); // 只能在 x64 上加载的托管程序集
        Write("core/WinDivert64.sys", "placeholder"u8.ToArray());                                      // 占位文本，不是 PE
        Write("core/Packet.DLL", MakePe(PeArchitecture.MachineArm64EC));

        var result = PeArchitecture.Verify(_root, "arm64");
        Assert.False(result.Success);
        Assert.Equal(
            ["Managed.X64.dll", "core/Packet.DLL", "core/WinDivert64.sys", "runtimes/av_libglesv2.dll"],
            result.Mismatches.Select(m => m.RelativePath));
        Assert.Equal("托管程序集 x64", result.Mismatches[0].Actual);
        Assert.Equal("arm64ec", result.Mismatches[1].Actual);
        Assert.Contains("不是 PE", result.Mismatches[2].Actual);
        Assert.Equal("x64", result.Mismatches[3].Actual);
        Assert.Equal(1, Program.Run(["verify-arch", "--input", _root, "--arch", "arm64"]));
    }

    [Fact]
    public void Verify_MissingDirectory_Fails()
    {
        Assert.Throws<DirectoryNotFoundException>(() => PeArchitecture.Verify(Path.Combine(_root, "missing"), "x64"));
        Assert.Equal(1, Program.Main(["verify-arch", "--input", Path.Combine(_root, "missing"), "--arch", "x64"]));
        Assert.NotEqual(0, Program.Main(["verify-arch", "--input", _root]));
    }
}
#endif
