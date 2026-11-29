#if DISTPACKAGER_TESTS
// 需要测试工程引用 tools/DistPackager 并定义 DISTPACKAGER_TESTS（EasyTierExt.Tests.csproj 已经配置）：
//   <ProjectReference Include="..\..\tools\DistPackager\DistPackager.csproj" />
//   <DefineConstants>$(DefineConstants);DISTPACKAGER_TESTS</DefineConstants>
// 未配置时本文件整体不参与编译。
using System.Formats.Tar;
using System.IO.Compression;
using DistPackager;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class DistPackagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "et_distpkg_test_" + Guid.NewGuid().ToString("N"));

    public DistPackagerTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string MakeDist()
    {
        string dist = Path.Combine(_root, "dist");
        Directory.CreateDirectory(Path.Combine(dist, "core"));
        File.WriteAllBytes(Path.Combine(dist, "EasyTierClient"), new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0 });
        File.WriteAllBytes(Path.Combine(dist, "libfoo.dylib"), new byte[] { 0xCF, 0xFA, 0xED, 0xFE, 0x0C, 0, 0, 1 });
        File.WriteAllBytes(Path.Combine(dist, "fat.bin"), new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 2 });
        File.WriteAllBytes(Path.Combine(dist, "Hello.class"), new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 65 });
        File.WriteAllText(Path.Combine(dist, "EasyTierClient.dll"), "MZ managed");
        File.WriteAllText(Path.Combine(dist, "run.sh"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(dist, "LICENSE"), "text");
        File.WriteAllText(Path.Combine(dist, "core", "easytier-core"), "placeholder");
        File.WriteAllText(Path.Combine(dist, "core", "readme.txt"), "text");
        return dist;
    }

    [Fact]
    public void HeaderDetection_RecognizesElfMachOAndFat()
    {
        Assert.True(UnixPermissions.IsNativeExecutableHeader(new byte[] { 0x7F, 0x45, 0x4C, 0x46 }));
        Assert.True(UnixPermissions.IsNativeExecutableHeader(new byte[] { 0xFE, 0xED, 0xFA, 0xCF }));
        Assert.True(UnixPermissions.IsNativeExecutableHeader(new byte[] { 0xCF, 0xFA, 0xED, 0xFE }));
        Assert.True(UnixPermissions.IsNativeExecutableHeader(new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 2 }));
        Assert.False(UnixPermissions.IsNativeExecutableHeader(new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 65 }));
        Assert.False(UnixPermissions.IsNativeExecutableHeader(new byte[] { (byte)'M', (byte)'Z', 0, 0 }));
        Assert.False(UnixPermissions.IsNativeExecutableHeader(new byte[] { 1, 2 }));
    }

    [Fact]
    public void GetFileMode_FollowsRules()
    {
        string dist = MakeDist();
        Assert.Equal(0b111_101_101, UnixPermissions.GetFileMode(Path.Combine(dist, "EasyTierClient")));
        Assert.Equal(0b111_101_101, UnixPermissions.GetFileMode(Path.Combine(dist, "libfoo.dylib")));
        Assert.Equal(0b111_101_101, UnixPermissions.GetFileMode(Path.Combine(dist, "fat.bin")));
        Assert.Equal(0b111_101_101, UnixPermissions.GetFileMode(Path.Combine(dist, "run.sh")));
        Assert.Equal(0b111_101_101, UnixPermissions.GetFileMode(Path.Combine(dist, "core", "easytier-core")));
        Assert.Equal(0b110_100_100, UnixPermissions.GetFileMode(Path.Combine(dist, "Hello.class")));
        Assert.Equal(0b110_100_100, UnixPermissions.GetFileMode(Path.Combine(dist, "EasyTierClient.dll")));
        Assert.Equal(0b110_100_100, UnixPermissions.GetFileMode(Path.Combine(dist, "LICENSE")));
    }

    [Fact]
    public void Tar_WritesPermissionsAndRoot()
    {
        string dist = MakeDist();
        string output = Path.Combine(_root, "out.tar.gz");
        TarPackager.Create(dist, output, "pkg");

        using var fs = File.OpenRead(output);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new TarReader(gz);
        var modes = new Dictionary<string, UnixFileMode>();
        TarEntry? e;
        while ((e = reader.GetNextEntry()) != null)
        {
            modes[e.Name] = e.Mode;
        }

        Assert.Equal((UnixFileMode)0b111_101_101, modes["pkg/EasyTierClient"]);
        Assert.Equal((UnixFileMode)0b111_101_101, modes["pkg/core/easytier-core"]);
        Assert.Equal((UnixFileMode)0b111_101_101, modes["pkg/run.sh"]);
        Assert.Equal((UnixFileMode)0b110_100_100, modes["pkg/LICENSE"]);
        Assert.Equal((UnixFileMode)0b111_101_101, modes["pkg/core/"]);
    }

    [Fact]
    public void Zip_WritesUnixAttributesAndHostMarker()
    {
        string dist = MakeDist();
        string output = Path.Combine(_root, "out.zip");
        ZipPackager.Create(dist, output, "pkg");

        using (var zip = ZipFile.OpenRead(output))
        {
            int Mode(string name) => (zip.GetEntry(name)!.ExternalAttributes >> 16) & 0xFFFF;
            Assert.Equal(0x8000 | 0b111_101_101, Mode("pkg/EasyTierClient"));
            Assert.Equal(0x8000 | 0b111_101_101, Mode("pkg/core/easytier-core"));
            Assert.Equal(0x8000 | 0b110_100_100, Mode("pkg/LICENSE"));
            Assert.Equal(0x4000 | 0b111_101_101, Mode("pkg/core/"));
        }

        // 中央目录第一条记录的 version made by 主机标识应为 3（Unix）
        byte[] bytes = File.ReadAllBytes(output);
        int eocd = bytes.Length - 22;
        Assert.Equal(0x06054B50u, BitConverter.ToUInt32(bytes, eocd));
        int cdOffset = (int)BitConverter.ToUInt32(bytes, eocd + 16);
        Assert.Equal(0x02014B50u, BitConverter.ToUInt32(bytes, cdOffset));
        Assert.Equal(3, bytes[cdOffset + 5]);
    }

    [Fact]
    public void UnixTextFiles_ConvertsCrLfToLf_OnlyForShellAndDesktopFiles()
    {
        Assert.True(UnixTextFiles.RequiresLf("install.sh"));
        Assert.True(UnixTextFiles.RequiresLf("x/UNINSTALL.SH"));
        Assert.True(UnixTextFiles.RequiresLf("run.command"));
        Assert.True(UnixTextFiles.RequiresLf("easytier-with-extension.desktop"));
        Assert.False(UnixTextFiles.RequiresLf("EasyTierClient"));
        Assert.False(UnixTextFiles.RequiresLf("readme.txt"));
        Assert.False(UnixTextFiles.RequiresLf("lib.dll"));

        Assert.Equal("a\nb\n"u8.ToArray(), UnixTextFiles.ToLf("a\r\nb\r\n"u8));
        Assert.Equal("a\rb\n"u8.ToArray(), UnixTextFiles.ToLf("a\rb\n"u8)); // 单独的 CR 保持不变
        Assert.Equal("x\r"u8.ToArray(), UnixTextFiles.ToLf("x\r"u8));
        Assert.Empty(UnixTextFiles.ToLf(ReadOnlySpan<byte>.Empty));
    }

    /// <summary>
    /// 源码经 core.autocrlf=true 的 Windows 检出（如 GitHub 的 windows-latest）后脚本是 CRLF：
    /// 打包进 tar.gz / zip 时必须换成 LF，否则 Linux 上 “/usr/bin/env: 'bash\r'”；二进制文件原样写入。
    /// </summary>
    [Fact]
    public void Packages_WriteShellScriptsAndDesktopFilesWithLf_AndKeepOtherBytes()
    {
        string dist = MakeDist();
        File.WriteAllText(Path.Combine(dist, "install.sh"), "#!/usr/bin/env bash\r\nset -euo pipefail\r\necho ok\r\n");
        File.WriteAllText(Path.Combine(dist, "easytier-with-extension.desktop"), "[Desktop Entry]\r\nType=Application\r\n");
        byte[] binary = [0x7F, (byte)'E', (byte)'L', (byte)'F', 0x0D, 0x0A, 0x00, 0x0D, 0x0A];
        File.WriteAllBytes(Path.Combine(dist, "core", "easytier-cli"), binary);
        File.WriteAllText(Path.Combine(dist, "notes.txt"), "keep\r\n");

        string tarPath = Path.Combine(_root, "lf.tar.gz");
        TarPackager.Create(dist, tarPath, "pkg");
        var tarFiles = new Dictionary<string, byte[]>();
        using (var fs = File.OpenRead(tarPath))
        using (var gz = new GZipStream(fs, CompressionMode.Decompress))
        using (var reader = new TarReader(gz))
        {
            TarEntry? e;
            while ((e = reader.GetNextEntry()) != null)
            {
                if (e.EntryType != TarEntryType.RegularFile) continue;
                using var ms = new MemoryStream();
                e.DataStream?.CopyTo(ms);
                tarFiles[e.Name] = ms.ToArray();
            }
        }

        string zipPath = Path.Combine(_root, "lf.zip");
        ZipPackager.Create(dist, zipPath);
        var zipFiles = new Dictionary<string, byte[]>();
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in zip.Entries.Where(x => !x.FullName.EndsWith('/')))
            {
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                zipFiles[entry.FullName] = ms.ToArray();
            }
        }

        foreach (var (files, prefix) in new[] { (tarFiles, "pkg/"), (zipFiles, "") })
        {
            Assert.Equal("#!/usr/bin/env bash\nset -euo pipefail\necho ok\n"u8.ToArray(), files[prefix + "install.sh"]);
            Assert.Equal("[Desktop Entry]\nType=Application\n"u8.ToArray(), files[prefix + "easytier-with-extension.desktop"]);
            Assert.Equal(binary, files[prefix + "core/easytier-cli"]);
            Assert.Equal("keep\r\n"u8.ToArray(), files[prefix + "notes.txt"]);
        }
    }

    [Fact]
    public void MacApp_AssemblesBundleLayout()
    {
        string dist = MakeDist();
        string app = MacAppAssembler.Assemble(dist, Path.Combine(_root, "out"), "2.0.0");

        Assert.EndsWith("EasyTier with Extension.app", app);
        Assert.True(File.Exists(Path.Combine(app, "Contents", "MacOS", "EasyTierClient")));
        Assert.True(File.Exists(Path.Combine(app, "Contents", "MacOS", "core", "easytier-core")));
        string plist = File.ReadAllText(Path.Combine(app, "Contents", "Info.plist"));
        Assert.Contains("<key>CFBundleExecutable</key>", plist);
        Assert.Contains("<string>EasyTierClient</string>", plist);
        Assert.Contains("<string>com.easytier.withextension</string>", plist);
        Assert.Contains("<string>12.0</string>", plist);
        Assert.Contains("<key>NSHighResolutionCapable</key>", plist);
        Assert.Contains("<string>APPL</string>", plist);
        Assert.Contains("<string>2.0.0</string>", plist);
    }

    [Fact]
    public void MacApp_InfoPlist_DeclaresPrivacyUsageDescriptions()
    {
        // 插件子进程的隐私权限记在主程序名下：缺少用途说明时系统直接拒绝（不弹窗）。
        // 屏幕共享采集画面需要屏幕录制，经 BlackHole 采集系统声音需要麦克风，提权启动核心需要 Apple 事件
        var doc = System.Xml.Linq.XDocument.Parse(MacAppAssembler.BuildInfoPlist(MacAppAssembler.DefaultAppName, "2.0.0"));
        var items = doc.Root!.Element("dict")!.Elements().ToList();
        foreach (var key in new[] { "NSScreenCaptureUsageDescription", "NSMicrophoneUsageDescription", "NSAppleEventsUsageDescription" })
        {
            int at = items.FindIndex(e => e.Name.LocalName == "key" && e.Value == key);
            Assert.True(at >= 0, $"Info.plist 缺少 {key}");
            Assert.Equal("string", items[at + 1].Name.LocalName);
            Assert.False(string.IsNullOrWhiteSpace(items[at + 1].Value), $"{key} 的说明为空");
        }
    }

    [Fact]
    public void MacApp_RequiresMainExecutable()
    {
        string empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        Assert.Throws<FileNotFoundException>(() => MacAppAssembler.Assemble(empty, Path.Combine(_root, "out2"), "2.0.0"));
    }

    [Fact]
    public void Program_ParsesCommands()
    {
        string dist = MakeDist();
        string output = Path.Combine(_root, "cli.zip");
        Assert.Equal(0, Program.Run(new[] { "zip", "--input", dist, "--output", output }));
        Assert.True(File.Exists(output));
        Assert.Equal(2, Program.Run(new[] { "bogus" }));
        Assert.Throws<ArgumentException>(() => Program.Run(new[] { "tar", "--input", dist }));
    }
}
#endif
