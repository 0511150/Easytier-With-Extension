using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.HostCore.Update;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>客户端更新的平台差异：按 RID 选包、zip / tar.gz 解压、.app 定位与 POSIX sh 更新脚本。</summary>
public class ClientUpdateCrossPlatformTests
{
    private const string MultiPlatformRelease = """
    {
      "tag_name": "v2.0.0",
      "name": "v2.0.0",
      "assets": [
        { "name": "EasyTier-with-Extension-osx-x64-v2.0.0.zip", "browser_download_url": "https://example.com/osx-x64.zip", "size": 3, "digest": "sha256:03" },
        { "name": "EasyTier-with-Extension-osx-arm64-v2.0.0.zip", "browser_download_url": "https://example.com/osx-arm64.zip", "size": 4, "digest": "sha256:04" },
        { "name": "EasyTier-with-Extension-linux-x64-v2.0.0.zip", "browser_download_url": "https://example.com/linux-x64.zip", "size": 5 },
        { "name": "EasyTier-with-Extension-linux-x64-v2.0.0.tar.gz", "browser_download_url": "https://example.com/linux-x64.tar.gz", "size": 6, "digest": "sha256:06" },
        { "name": "EasyTier-with-Extension-linux-arm64-v2.0.0.tar.gz", "browser_download_url": "https://example.com/linux-arm64.tar.gz", "size": 9, "digest": "sha256:09" },
        { "name": "EasyTier-with-Extension-win-arm64-v2.0.0.zip", "browser_download_url": "https://example.com/win-arm64.zip", "size": 8, "digest": "sha256:08" },
        { "name": "EasyTier-with-Extension-win-x64-v2.0.0.zip", "browser_download_url": "https://example.com/win-x64.zip", "size": 7, "digest": "sha256:07" }
      ]
    }
    """;

    [Theory]
    [InlineData("win-x64", "EasyTier-with-Extension-win-x64-v2.0.0.zip", "07")]
    [InlineData("win-arm64", "EasyTier-with-Extension-win-arm64-v2.0.0.zip", "08")]
    [InlineData("linux-x64", "EasyTier-with-Extension-linux-x64-v2.0.0.tar.gz", "06")]
    [InlineData("linux-arm64", "EasyTier-with-Extension-linux-arm64-v2.0.0.tar.gz", "09")]
    [InlineData("osx-arm64", "EasyTier-with-Extension-osx-arm64-v2.0.0.zip", "04")]
    [InlineData("osx-x64", "EasyTier-with-Extension-osx-x64-v2.0.0.zip", "03")]
    public void ParseReleaseJson_SelectsPackageByRid(string rid, string expectedAsset, string expectedSha)
    {
        var result = ClientUpdateService.ParseReleaseJson(MultiPlatformRelease, "1.4.2", rid);
        Assert.True(result.HasUpdate);
        Assert.Equal(expectedAsset, result.AssetName);
        Assert.Equal(expectedSha, result.ExpectedSha256);
        Assert.Equal(rid, result.PackageRid);
    }

    [Theory]
    [InlineData("win-x64", "EasyTier-with-Extension-win-x64-v2.0.0.zip")]
    [InlineData("win-arm64", "EasyTier-with-Extension-win-arm64-v2.0.0.zip")]
    [InlineData("linux-x64", "EasyTier-with-Extension-linux-x64-v2.0.0.tar.gz")]
    [InlineData("linux-arm64", "EasyTier-with-Extension-linux-arm64-v2.0.0.tar.gz")]
    [InlineData("osx-arm64", "EasyTier-with-Extension-osx-arm64-v2.0.0.zip")]
    [InlineData("osx-x64", "EasyTier-with-Extension-osx-x64-v2.0.0.zip")]
    public void GetPackageFileName_MatchesReleaseNaming(string rid, string expected)
    {
        Assert.Equal(expected, ClientUpdateService.GetPackageFileName(rid, "2.0.0"));
        Assert.Equal(expected, ClientUpdateService.GetPackageFileName(rid, "v2.0.0"));
    }

    /// <summary>只认本平台、本前缀的包：旧的 EasyTierWithExtension 命名、其他平台或其他架构的包一律不选。</summary>
    [Fact]
    public void ParseReleaseJson_OnlyExactPlatformPackage_NoFallbacks()
    {
        const string mixed = """
        { "tag_name": "v2.0.1", "assets": [
          { "name": "EasyTierWithExtension-win-x64-v2.0.1.zip", "browser_download_url": "https://example.com/old-x64.zip" },
          { "name": "EasyTierWithExtension-v2.0.1.zip", "browser_download_url": "https://example.com/legacy.zip" },
          { "name": "client-win-x64.zip", "browser_download_url": "https://example.com/client.zip" },
          { "name": "EasyTier-with-Extension-win-x64-v2.0.1.zip", "browser_download_url": "https://example.com/x64.zip" },
          { "name": "EasyTier-with-Extension-osx-arm64-v2.0.1.zip", "browser_download_url": "https://example.com/mac.zip" } ] }
        """;
        Assert.Equal("EasyTier-with-Extension-win-x64-v2.0.1.zip", ClientUpdateService.ParseReleaseJson(mixed, "2.0.0", "win-x64").AssetName);

        // 没有本平台的包：不回退到其他平台（win-arm64 不选 x64 包，Linux 不选 macOS 包），界面提示没有本平台的更新包
        foreach (var rid in new[] { "win-arm64", "linux-x64", "osx-x64" })
        {
            var res = ClientUpdateService.ParseReleaseJson(mixed, "2.0.0", rid);
            Assert.True(res.HasUpdate);
            Assert.Equal(string.Empty, res.AssetName);
            Assert.Equal(string.Empty, res.DownloadUrl);
            Assert.Equal(rid, res.PackageRid);
        }

        // 旧命名的包不再被识别
        const string oldNamingOnly = """
        { "tag_name": "v2.0.1", "assets": [
          { "name": "EasyTierWithExtension-win-x64-v2.0.1.zip", "browser_download_url": "https://example.com/old-x64.zip" },
          { "name": "EasyTierWithExtension-linux-x64-v2.0.1.tar.gz", "browser_download_url": "https://example.com/old-linux.tgz" } ] }
        """;
        Assert.Equal(string.Empty, ClientUpdateService.ParseReleaseJson(oldNamingOnly, "2.0.0", "win-x64").DownloadUrl);
        Assert.Equal(string.Empty, ClientUpdateService.ParseReleaseJson(oldNamingOnly, "2.0.0", "linux-x64").DownloadUrl);
    }

    [Theory]
    [InlineData("win-x64", System.Runtime.InteropServices.Architecture.Arm64, new[] { "win-arm64", "win-x64" })] // x64 版在 Windows on ARM 上仿真运行
    [InlineData("win-x64", System.Runtime.InteropServices.Architecture.X64, new[] { "win-x64" })]
    [InlineData("win-arm64", System.Runtime.InteropServices.Architecture.Arm64, new[] { "win-arm64" })]
    [InlineData("osx-x64", System.Runtime.InteropServices.Architecture.Arm64, new[] { "osx-x64" })] // Rosetta 不换平台
    [InlineData("linux-x64", System.Runtime.InteropServices.Architecture.X64, new[] { "linux-x64" })]
    [InlineData("linux-arm64", System.Runtime.InteropServices.Architecture.Arm64, new[] { "linux-arm64" })]
    public void ComputeClientUpdateRids_MigratesEmulatedX64ClientToArm64(string processRid, System.Runtime.InteropServices.Architecture os, string[] expected)
    {
        Assert.Equal(expected, PlatformInfo.ComputeClientUpdateRids(processRid, os));
    }

    [Fact]
    public void ParseReleaseJson_EmulatedX64OnArm64_PrefersArm64Package_FallsBackToX64()
    {
        string[] emulated = ["win-arm64", "win-x64"];
        const string both = """
        { "tag_name": "v2.0.1", "assets": [
          { "name": "EasyTier-with-Extension-win-x64-v2.0.1.zip", "browser_download_url": "https://example.com/x64.zip" },
          { "name": "EasyTier-with-Extension-win-arm64-v2.0.1.zip", "browser_download_url": "https://example.com/arm.zip" } ] }
        """;
        var res = ClientUpdateService.ParseReleaseJson(both, "2.0.0", emulated);
        Assert.Equal("EasyTier-with-Extension-win-arm64-v2.0.1.zip", res.AssetName);
        Assert.Equal("win-arm64", res.PackageRid);

        // Release 没有 ARM64 包：仍更新 x64 版
        const string x64Only = """
        { "tag_name": "v2.0.1", "assets": [
          { "name": "EasyTier-with-Extension-win-x64-v2.0.1.zip", "browser_download_url": "https://example.com/x64.zip" } ] }
        """;
        var fallback = ClientUpdateService.ParseReleaseJson(x64Only, "2.0.0", emulated);
        Assert.Equal("EasyTier-with-Extension-win-x64-v2.0.1.zip", fallback.AssetName);
        Assert.Equal("win-x64", fallback.PackageRid);

        // 单个平台的重载
        Assert.Equal("win-x64", ClientUpdateService.ParseReleaseJson(both, "2.0.0", "win-x64").PackageRid);
    }

    [Fact]
    public void BuildUpdaterPowerShellScript_RemovesWinDivertWhenNewPackageHasNone()
    {
        var script = ClientUpdateService.BuildUpdaterPowerShellScript(@"C:\Temp\stage", @"C:\Temp\stage\app", @"C:\Apps\EasyTier", 1);
        Assert.Contains("core\\WinDivert64.sys", script);
        Assert.Contains("$oldDriver = Join-Path $dst 'core\\WinDivert64.sys'", script);
        Assert.Contains("Remove-Item -LiteralPath $oldDriver", script);
        // 删除放在复制之后；仍被占用（运行中的核心加载了驱动）时改名
        Assert.True(script.IndexOf("& robocopy", StringComparison.Ordinal) < script.IndexOf("Remove-Item -LiteralPath $oldDriver", StringComparison.Ordinal));
        Assert.Contains("Move-Aside $oldDriver", script);
    }

    [Fact]
    public void DescribeExpectedAsset_PerPlatform()
    {
        Assert.Equal("EasyTier-with-Extension-win-x64-*.zip", ClientUpdateService.DescribeExpectedAsset("win-x64"));
        Assert.Equal("EasyTier-with-Extension-win-arm64-*.zip", ClientUpdateService.DescribeExpectedAsset("win-arm64"));
        Assert.Equal("EasyTier-with-Extension-linux-x64-*.tar.gz", ClientUpdateService.DescribeExpectedAsset("linux-x64"));
        Assert.Equal("EasyTier-with-Extension-linux-arm64-*.tar.gz", ClientUpdateService.DescribeExpectedAsset("linux-arm64"));
        Assert.Equal("EasyTier-with-Extension-osx-arm64-*.zip", ClientUpdateService.DescribeExpectedAsset("osx-arm64"));
    }

    [Fact]
    public async Task DownloadAndStage_WithoutPlatformPackage_ExplainsExpectedName()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ClientUpdateService().DownloadAndStageUpdateAsync(new ClientUpdateCheckResult { LatestVersion = "2.0.0" }, null));
        // 首选平台：一般是本进程平台；Windows on ARM 上的 x64 仿真进程为 win-arm64（见 PlatformInfo.ClientUpdateRids）
        Assert.Contains(ClientUpdateService.DescribeExpectedAsset(PlatformInfo.ClientUpdateRids[0]), ex.Message);
    }

    [Fact]
    public void StageFromArchive_LinuxTarGz_FindsClientInSubdirectory_AndKeepsMode()
    {
        var tempRoot = NewTemp("et_upd_tgz");
        try
        {
            var pkgRoot = Path.Combine(tempRoot, "src", "EasyTier with Extension");
            Directory.CreateDirectory(pkgRoot);
            File.WriteAllText(Path.Combine(pkgRoot, "EasyTierClient"), "#!/bin/sh\n");
            File.WriteAllText(Path.Combine(pkgRoot, "easytier-core"), "core");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Path.Combine(pkgRoot, "EasyTierClient"), (UnixFileMode)0b111_101_101);
            }

            var archive = Path.Combine(tempRoot, "package.tar.gz");
            using (var fs = File.Create(archive))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            {
                TarFile.CreateFromDirectory(Path.Combine(tempRoot, "src"), gz, includeBaseDirectory: false);
            }
            var sha = MarketplaceService.ComputeSha256(archive);

            var stage = Path.Combine(tempRoot, "stage");
            Directory.CreateDirectory(stage);
            Assert.Throws<InvalidDataException>(() => ClientUpdateService.StageFromArchive(archive, stage, "2.0.0", "bad", "linux-x64"));

            var staged = ClientUpdateService.StageFromArchive(archive, stage, "2.0.0", sha, "linux-x64");
            Assert.Equal("EasyTier with Extension", Path.GetFileName(staged.ExtractedAppRoot));
            Assert.True(File.Exists(Path.Combine(staged.ExtractedAppRoot, "EasyTierClient")));
            Assert.True(File.Exists(Path.Combine(staged.ExtractedAppRoot, "easytier-core")));
            if (!OperatingSystem.IsWindows())
            {
                Assert.True(File.GetUnixFileMode(Path.Combine(staged.ExtractedAppRoot, "EasyTierClient")).HasFlag(UnixFileMode.UserExecute));
                Assert.True(File.GetUnixFileMode(Path.Combine(staged.ExtractedAppRoot, "easytier-core")).HasFlag(UnixFileMode.UserExecute));
            }

            // Windows 包放到 Linux 上：找不到 EasyTierClient
            var winZip = Path.Combine(tempRoot, "win.zip");
            var winSrc = Path.Combine(tempRoot, "winsrc");
            Directory.CreateDirectory(winSrc);
            File.WriteAllBytes(Path.Combine(winSrc, "EasyTierClient.exe"), [0x4D, 0x5A]);
            ZipFile.CreateFromDirectory(winSrc, winZip);
            var ex = Assert.Throws<InvalidDataException>(() => ClientUpdateService.StageFromArchive(winZip, stage, "2.0.0", null, "linux-x64"));
            Assert.Contains("EasyTierClient", ex.Message);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void StageFromArchive_MacZip_ReturnsAppBundle()
    {
        var tempRoot = NewTemp("et_upd_mac");
        try
        {
            var src = Path.Combine(tempRoot, "src");
            var macOs = Path.Combine(src, "EasyTier with Extension.app", "Contents", "MacOS");
            Directory.CreateDirectory(macOs);
            File.WriteAllText(Path.Combine(macOs, "EasyTierClient"), "bin");
            File.WriteAllText(Path.Combine(src, "EasyTier with Extension.app", "Contents", "Info.plist"), "<plist/>");
            var zip = Path.Combine(tempRoot, "mac.zip");
            ZipFile.CreateFromDirectory(src, zip);

            var stage = Path.Combine(tempRoot, "stage");
            Directory.CreateDirectory(stage);
            var staged = ClientUpdateService.StageFromArchive(zip, stage, "2.0.0", null, "osx-arm64");
            Assert.Equal("EasyTier with Extension.app", Path.GetFileName(staged.ExtractedAppRoot));

            // 包在一层目录里也能找到
            var nestedZip = Path.Combine(tempRoot, "nested.zip");
            ZipFile.CreateFromDirectory(src, nestedZip, CompressionLevel.Fastest, includeBaseDirectory: true);
            var nested = ClientUpdateService.StageFromArchive(nestedZip, stage, "2.0.0", null, "osx-x64");
            Assert.Equal("EasyTier with Extension.app", Path.GetFileName(nested.ExtractedAppRoot));

            // 没有 .app 也没有平铺的 EasyTierClient
            var emptySrc = Path.Combine(tempRoot, "empty");
            Directory.CreateDirectory(Path.Combine(emptySrc, "Other.app", "Contents"));
            File.WriteAllText(Path.Combine(emptySrc, "readme.txt"), "x");
            var emptyZip = Path.Combine(tempRoot, "empty.zip");
            ZipFile.CreateFromDirectory(emptySrc, emptyZip);
            Assert.Throws<InvalidDataException>(() => ClientUpdateService.StageFromArchive(emptyZip, stage, "2.0.0", null, "osx-arm64"));
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void StageFromArchive_RejectsUnknownFormat()
    {
        var tempRoot = NewTemp("et_upd_bad");
        try
        {
            var bogus = Path.Combine(tempRoot, "package.bin");
            File.WriteAllText(bogus, "not an archive");
            Assert.Throws<InvalidDataException>(() => ClientUpdateService.StageFromArchive(bogus, tempRoot, "2.0.0", null, "linux-x64"));
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void PlanUpdateCopy_MacBundle_ReplacesWholeApp()
    {
        var root = Path.Combine(Path.GetTempPath(), "et_plan");
        var staged = Path.Combine(root, "stage", "extracted", "EasyTier with Extension.app");
        var installed = Path.Combine(root, "Applications", "EasyTier with Extension.app");
        var baseDir = Path.Combine(installed, "Contents", "MacOS") + Path.DirectorySeparatorChar;

        var plan = ClientUpdateService.PlanUpdateCopy(staged, baseDir, HostOs.MacOS);
        Assert.True(plan.ReplaceWholeBundle);
        Assert.Equal(staged, plan.SourceDirectory);
        Assert.Equal(installed, plan.TargetDirectory);
        Assert.Equal("Contents/MacOS", plan.ExecutableSubdirectory);
        Assert.Equal(installed, plan.BundleToOpen);
        Assert.Equal(installed, ClientUpdateService.ResolveUpdateTarget(baseDir, HostOs.MacOS));

        // 程序不在 .app 内（开发运行）：取新包的 Contents/MacOS 覆盖到程序目录
        var devDir = Path.Combine(root, "dev");
        var devPlan = ClientUpdateService.PlanUpdateCopy(staged, devDir, HostOs.MacOS);
        Assert.False(devPlan.ReplaceWholeBundle);
        Assert.EndsWith("EasyTier with Extension.app/Contents/MacOS", devPlan.SourceDirectory);
        Assert.Equal(devDir, devPlan.TargetDirectory);
        Assert.Null(devPlan.BundleToOpen);

        // Linux：目录对目录覆盖
        var linuxPlan = ClientUpdateService.PlanUpdateCopy("/tmp/stage/extracted/app/", "/opt/easytier/", HostOs.Linux);
        Assert.Equal(new UpdateCopyPlan("/tmp/stage/extracted/app", "/opt/easytier", false, string.Empty, null), linuxPlan);
    }

    [Fact]
    public void BuildUpdaterShellScript_Linux_WaitsCopiesRestoresModeAndRestartsWithNohup()
    {
        var script = ClientUpdateService.BuildUpdaterShellScript(
            "/tmp/et stage'1", "/tmp/et stage'1/extracted", "/home/u/EasyTier'App/", 4321, HostOs.Linux);

        Assert.StartsWith("#!/bin/sh\n", script);
        Assert.DoesNotContain("\r", script);
        Assert.Contains("pid=4321", script);
        Assert.Contains("kill -0 \"$pid\"", script);
        Assert.Contains("src='/tmp/et stage'\\''1/extracted'", script);
        Assert.Contains("dst='/home/u/EasyTier'\\''App'", script);
        Assert.Contains("stage='/tmp/et stage'\\''1'", script);
        Assert.Contains("cp -R \"$src/.\" \"$dst/\"", script);
        Assert.Contains("chmod +x \"$bin/$f\"", script);
        Assert.Contains("for f in EasyTierClient easytier-core easytier-cli; do", script);
        Assert.Contains("nohup \"$exe\"", script);
        Assert.Contains("rm -rf \"$stage\"", script);
        Assert.DoesNotContain("open \"$app\"", script);
        Assert.DoesNotContain("mv \"$dst\"", script);
        AssertShellSyntax(script);
    }

    [Fact]
    public void BuildUpdaterShellScript_Mac_SwapsBundleAndRestartsWithOpen()
    {
        var root = Path.Combine(Path.GetTempPath(), "et_mac_script");
        var staged = Path.Combine(root, "stage", "extracted", "EasyTier with Extension.app");
        var installed = Path.Combine(root, "Applications", "EasyTier with Extension.app");
        var script = ClientUpdateService.BuildUpdaterShellScript(
            Path.Combine(root, "stage"), staged, Path.Combine(installed, "Contents", "MacOS"), 99, HostOs.MacOS);

        Assert.Contains($"dst={ClientUpdateService.ShellQuote(installed)}", script);
        Assert.Contains("cp -R \"$src\" \"$new\"", script);
        Assert.Contains("mv \"$dst\" \"$old\"", script);
        Assert.Contains("mv \"$new\" \"$dst\"", script);
        Assert.Contains("open \"$app\"", script);
        Assert.Contains("bin=\"$dst/Contents/MacOS\"", script);
        Assert.Contains("chmod +x \"$bin/$f\"", script);
        Assert.Contains("rm -rf \"$stage\"", script);
        AssertShellSyntax(script);
    }

    [Fact]
    public void ShellUpdater_EndToEnd_OverwritesFilesAndCleansStage()
    {
        // 真正执行 Linux 版脚本（需要 /bin/sh；Windows 上跳过）
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh"))
        {
            return;
        }
        var tempRoot = NewTemp("et_upd_e2e");
        try
        {
            var stage = Path.Combine(tempRoot, "stage dir");
            var src = Path.Combine(stage, "extracted");
            var dst = Path.Combine(tempRoot, "app dir");
            Directory.CreateDirectory(Path.Combine(src, "sub"));
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(src, "easytier-core"), "new-core");
            File.WriteAllText(Path.Combine(src, "sub", "lib.so"), "new-lib");
            File.WriteAllText(Path.Combine(dst, "easytier-core"), "old-core");
            File.WriteAllText(Path.Combine(dst, "keep.txt"), "keep");

            // 已退出的进程 PID：脚本无需等待
            using var done = Process.Start(new ProcessStartInfo("/bin/sh", "-c true") { UseShellExecute = false })!;
            done.WaitForExit();

            var script = ClientUpdateService.BuildUpdaterShellScript(stage, src, dst, done.Id, HostOs.Linux);
            var scriptPath = Path.Combine(tempRoot, "updater.sh");
            File.WriteAllText(scriptPath, script);
            using var proc = Process.Start(new ProcessStartInfo("/bin/sh", [scriptPath]) { UseShellExecute = false })!;
            Assert.True(proc.WaitForExit(30_000));

            Assert.Equal("new-core", File.ReadAllText(Path.Combine(dst, "easytier-core")));
            Assert.Equal("new-lib", File.ReadAllText(Path.Combine(dst, "sub", "lib.so")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(dst, "keep.txt")));
            Assert.True(File.GetUnixFileMode(Path.Combine(dst, "easytier-core")).HasFlag(UnixFileMode.UserExecute));
            Assert.False(Directory.Exists(stage));
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void ShellQuote_EscapesSingleQuotes()
    {
        Assert.Equal("'a b'", ClientUpdateService.ShellQuote("a b"));
        Assert.Equal("'it'\\''s'", ClientUpdateService.ShellQuote("it's"));
        Assert.Equal("'$HOME `x`'", ClientUpdateService.ShellQuote("$HOME `x`"));
    }

    [Fact]
    public void CanWriteDirectory_DetectsWritableAndMissingDirectories()
    {
        var tempRoot = NewTemp("et_upd_write");
        try
        {
            Assert.True(ClientUpdateService.CanWriteDirectory(tempRoot));
            Assert.Empty(Directory.GetFileSystemEntries(tempRoot)); // 探测文件已删除
            Assert.False(ClientUpdateService.CanWriteDirectory(Path.Combine(tempRoot, "missing")));
            if (!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess)
            {
                var readOnly = Path.Combine(tempRoot, "ro");
                Directory.CreateDirectory(readOnly);
                File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                Assert.False(ClientUpdateService.CanWriteDirectory(readOnly));
                File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    private static string NewTemp(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>有 sh 时用 <c>sh -n</c> 检查脚本语法（Linux / macOS 测试机；Windows 上若装有 Git 的 sh 也会检查）。</summary>
    private static void AssertShellSyntax(string script)
    {
        var sh = FindSh();
        if (sh is null)
        {
            return;
        }
        var path = Path.Combine(Path.GetTempPath(), $"et_sh_syntax_{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, script);
        try
        {
            var psi = new ProcessStartInfo(sh) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add(path);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            Assert.True(p.WaitForExit(10_000));
            Assert.True(p.ExitCode == 0, $"sh -n 失败：{err}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string? FindSh()
    {
        if (!OperatingSystem.IsWindows())
        {
            return File.Exists("/bin/sh") ? "/bin/sh" : null;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "sh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    [Fact]
    public void ParseReleaseList_SkipsDrafts_PicksPlatformPackage_MarksCurrent()
    {
        const string json = """
        [
          { "tag_name": "v3.0.0", "draft": true, "assets": [] },
          { "tag_name": "v2.3.0-beta", "prerelease": true, "assets": [] },
          { "tag_name": "v2.2.0", "body": "说明", "html_url": "https://example.invalid/v2.2.0",
            "assets": [ { "name": "EasyTier-with-Extension-win-x64-2.2.0.zip", "browser_download_url": "https://example.invalid/x64.zip", "size": 3 } ] },
          { "tag_name": "v2.1.0", "assets": [ { "name": "EasyTier-with-Extension-linux-x64-2.1.0.tar.gz", "browser_download_url": "https://example.invalid/l.tgz" } ] }
        ]
        """;
        var list = ClientUpdateService.ParseReleaseListJson(json, "2.2.0", ["win-x64"]);
        Assert.Equal(["2.3.0-beta", "2.2.0", "2.1.0"], list.Select(r => r.LatestVersion).ToList());
        Assert.True(list[0].Prerelease);
        Assert.Equal("https://example.invalid/x64.zip", list[1].DownloadUrl);
        Assert.True(ClientUpdateService.IsCurrentRelease(list[1]));
        Assert.False(ClientUpdateService.IsCurrentRelease(list[2]));
        // 旧版本：不算更新，但有本平台包时可以安装；没有本平台包时只能打开 Release 页
        Assert.False(list[2].HasUpdate);
        Assert.Equal(string.Empty, list[2].DownloadUrl);
    }
}