using System.Text.RegularExpressions;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Update;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 发布与插件源工作流的静态检查：客户端包命名与 1.x 客户端的选包规则兼容；
/// Windows 运行器上 run 的默认 shell 是 pwsh，步骤里不能直接写 bash heredoc。
/// </summary>
[Collection(nameof(PackagingScriptCollection))]
public class ReleaseWorkflowTests
{
    private static readonly string Root = FindRepoRoot();

    private static string ReleaseWorkflow => Path.Combine(Root, ".github", "workflows", "release.yml");

    [Fact]
    public void ReleaseWorkflow_UploadsPackagesNamedLikeClientUpdateService()
    {
        var lines = File.ReadAllLines(ReleaseWorkflow);
        int filesLine = Array.FindIndex(lines, l => l.TrimStart().StartsWith("files: |", StringComparison.Ordinal));
        Assert.True(filesLine >= 0, "release.yml 缺少 files 列表");
        var uploaded = lines.Skip(filesLine + 1)
            .TakeWhile(l => l.TrimStart().StartsWith("artifacts/", StringComparison.Ordinal))
            .Select(l => l.Trim()["artifacts/".Length..].Replace("-v*", "-v2.0.0", StringComparison.Ordinal))
            .ToList();

        var expected = PluginPlatforms.Official.Select(rid => ClientUpdateService.GetPackageFileName(rid, "2.0.0")).ToList();
        Assert.Equal(6, expected.Count);
        Assert.Equal(expected.Order(StringComparer.Ordinal), uploaded.Order(StringComparer.Ordinal));
        // win-arm64 包紧跟在 win-x64 包之后上传
        Assert.Equal(ClientUpdateService.GetPackageFileName(PluginPlatforms.WinX64, "2.0.0"), uploaded[0]);
        Assert.Equal(ClientUpdateService.GetPackageFileName(PluginPlatforms.WinArm64, "2.0.0"), uploaded[1]);

        // 所有平台同一前缀，不再保留 1.x 的 EasyTierWithExtension 命名与升级说明
        Assert.All(uploaded, n => Assert.StartsWith(ClientUpdateService.AssetPrefix + "-", n, StringComparison.Ordinal));
        var workflowText = File.ReadAllText(ReleaseWorkflow);
        Assert.DoesNotContain("EasyTierWithExtension", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("1.x", workflowText, StringComparison.Ordinal);

        // “Verify Client Packages” 步骤检查的文件名与上传的一致
        var text = File.ReadAllText(ReleaseWorkflow);
        foreach (var name in expected)
        {
            Assert.Contains("\"" + name.Replace("2.0.0", "$ver", StringComparison.Ordinal) + "\"", text);
        }
    }

    /// <summary>
    /// 发布前的 “Verify Client Packages” 步骤：期望列表含全部六个平台的包，缺一个就失败。
    /// 取出步骤里的 PowerShell，用伪造的 artifacts 实际执行（没有 pwsh 时只做静态检查）。
    /// </summary>
    [Fact]
    public void ReleaseWorkflow_VerifyStep_ExpectsAllPlatforms()
    {
        var lines = File.ReadAllLines(ReleaseWorkflow);
        int stepLine = Array.FindIndex(lines, l => l.Contains("name: Verify Client Packages", StringComparison.Ordinal));
        int runLine = Array.FindIndex(lines, stepLine, l => l.TrimStart().StartsWith("run: |", StringComparison.Ordinal));
        int linuxCheck = Array.FindIndex(lines, runLine, l => l.Contains("Add-Type -AssemblyName System.Formats.Tar", StringComparison.Ordinal));
        Assert.True(stepLine > 0 && runLine > stepLine && linuxCheck > runLine, "release.yml 缺少 Verify Client Packages 步骤");
        int indent = lines[runLine + 1].Length - lines[runLine + 1].TrimStart().Length;
        var block = lines[(runLine + 1)..linuxCheck].Select(l => l.Length >= indent ? l[indent..] : l.TrimStart()).ToList();
        var blockText = string.Join('\n', block);
        Assert.Contains("\"EasyTier-with-Extension-win-arm64-v$ver.zip\"", blockText);

        // 下载 win-arm64 核心、-Rids 含全部官方平台
        var text = File.ReadAllText(ReleaseWorkflow);
        Assert.Contains("@{ Rid = 'WIN_ARM64';   Name = 'easytier-windows-arm64' }", text);
        Assert.Contains("-Rids " + string.Join(',', PluginPlatforms.Official), text);
        Assert.Contains("@{ Rid = 'LINUX_ARM64'; Name = 'easytier-linux-aarch64' }", text);
        Assert.Contains("\"EasyTier-with-Extension-linux-arm64-v$ver.tar.gz\"", blockText);

        var pwsh = FindExecutable(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (pwsh is null)
        {
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), $"et_verify_{Guid.NewGuid():N}");
        try
        {
            var artifacts = Path.Combine(root, "artifacts");
            Directory.CreateDirectory(artifacts);
            foreach (var rid in PluginPlatforms.Official)
            {
                File.WriteAllText(Path.Combine(artifacts, ClientUpdateService.GetPackageFileName(rid, "2.0.0")), "x");
            }
            var harness = Path.Combine(root, "verify.ps1");
            File.WriteAllText(harness, "$ErrorActionPreference = 'Stop'\n$env:APP_VERSION = '2.0.0'\nSet-Location -LiteralPath $PSScriptRoot\n" + blockText + "\n");
            RunPwshScript(pwsh, harness, expectSuccess: true);

            // 缺少 win-arm64 包时失败
            File.Delete(Path.Combine(artifacts, ClientUpdateService.GetPackageFileName(PluginPlatforms.WinArm64, "2.0.0")));
            var output = RunPwshScript(pwsh, harness, expectSuccess: false);
            Assert.Contains("EasyTier-with-Extension-win-arm64-v2.0.0.zip", output);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void BuildDistScript_UsesSingleAssetPrefix()
    {
        var script = File.ReadAllText(Path.Combine(Root, "scripts", "build-dist.ps1"));
        Assert.Contains($"\"{ClientUpdateService.AssetPrefix}-$Rid-v$Version\"", script);
        Assert.Contains($"--root \"{ClientUpdateService.AssetPrefix}-$Rid\"", script);
        // 默认平台与 SupportedRids 都包含全部官方平台
        var officialList = string.Join(", ", PluginPlatforms.Official.Select(r => $"'{r}'"));
        Assert.Contains($"[string[]]$Rids = @({officialList})", script);
        Assert.Contains($"$SupportedRids = @({officialList})", script);
        Assert.Contains("[string[]]$ExtractRids = @('win-arm64')", script);
        Assert.Contains("'win-arm64' { $candidates += (Join-Path $CoreCacheDir 'xcore\\core-windows-arm64') }", script);
    }

    /// <summary>
    /// build-dist.ps1 的 Get-PackageBaseName、Get-HostRid、Copy-CoreFiles 与 Expand-PackageArchive：
    /// 包名与 ClientUpdateService.GetPackageFileName 一致；ARM64 Windows 主机得到 win-arm64；
    /// win-arm64 不复制 WinDivert64.sys 占位文件；解压目录与包内容一致。用 pwsh 实际执行（没有 pwsh 时跳过）。
    /// </summary>
    [Fact]
    public void BuildDistScript_Functions_HandleWinArm64()
    {
        var pwsh = FindExecutable(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (pwsh is null)
        {
            return;
        }
        var script = File.ReadAllLines(Path.Combine(Root, "scripts", "build-dist.ps1"));
        var functions = string.Join('\n', new[] { "Get-HostRid", "Get-PackageBaseName", "Copy-CoreFiles", "Remove-DirectorySafe", "Expand-PackageArchive", "Get-RidArch" }
            .Select(name => ExtractFunction(script, name)));

        var root = Path.Combine(Path.GetTempPath(), $"et_bdfn_{Guid.NewGuid():N}");
        try
        {
            var core = Path.Combine(root, "core-src");
            Directory.CreateDirectory(core);
            foreach (var name in new[] { "easytier-core.exe", "easytier-cli.exe", "wintun.dll", "Packet.dll" })
            {
                File.WriteAllText(Path.Combine(core, name), "x");
            }
            File.WriteAllText(Path.Combine(core, "WinDivert64.sys"), new string('x', 84)); // 官方 ARM64 核心包里的占位文本
            var realCore = Path.Combine(root, "core-x64");
            Directory.CreateDirectory(realCore);
            foreach (var name in new[] { "easytier-core.exe", "easytier-cli.exe", "wintun.dll", "Packet.dll" })
            {
                File.WriteAllText(Path.Combine(realCore, name), "x");
            }
            File.WriteAllBytes(Path.Combine(realCore, "WinDivert64.sys"), new byte[4096]);

            var zipSrc = Path.Combine(root, "zip-src");
            Directory.CreateDirectory(Path.Combine(zipSrc, "core"));
            File.WriteAllText(Path.Combine(zipSrc, "EasyTierClient.exe"), "exe");
            File.WriteAllText(Path.Combine(zipSrc, "core", "easytier-core.exe"), "core");
            var zip = Path.Combine(root, "EasyTier-with-Extension-win-arm64-v2.0.0.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(zipSrc, zip);
            var extract = Path.Combine(root, "EasyTier-with-Extension-win-arm64-v2.0.0");
            Directory.CreateDirectory(extract);
            File.WriteAllText(Path.Combine(extract, "stale.txt"), "old");

            var results = Path.Combine(root, "results.txt");
            var harness = Path.Combine(root, "fn.ps1");
            File.WriteAllText(harness, "param([string]$Root)\n$ErrorActionPreference = 'Stop'\n" + functions + "\n" +
                """
                $out = @()
                foreach ($rid in 'win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64') { $out += "name $rid " + (Get-PackageBaseName -Rid $rid -Version '2.0.0') }
                $out += 'host ' + (Get-HostRid -Os windows -Architecture Arm64)
                $out += 'host ' + (Get-HostRid -Os windows -Architecture X64)
                $out += 'host ' + (Get-HostRid -Os macos -Architecture Arm64)
                $out += 'host ' + (Get-HostRid -Os linux -Architecture X64)
                $out += 'host ' + (Get-HostRid -Os linux -Architecture Arm64)
                $out += 'arch ' + (Get-RidArch 'win-arm64') + ' ' + (Get-RidArch 'win-x64')
                Copy-CoreFiles -Rid 'win-arm64' -Source (Join-Path $Root 'core-src') -Destination (Join-Path $Root 'out-arm64') 3>&1 | ForEach-Object { if ($_ -is [System.Management.Automation.WarningRecord]) { $out += "warn $_" } }
                Copy-CoreFiles -Rid 'win-x64' -Source (Join-Path $Root 'core-src') -Destination (Join-Path $Root 'out-x64-placeholder') 3>&1 | ForEach-Object { if ($_ -is [System.Management.Automation.WarningRecord]) { $out += "warn $_" } }
                Copy-CoreFiles -Rid 'win-x64' -Source (Join-Path $Root 'core-x64') -Destination (Join-Path $Root 'out-x64') 3>&1 | ForEach-Object { if ($_ -is [System.Management.Automation.WarningRecord]) { $out += "warn $_" } }
                Expand-PackageArchive -Archive (Join-Path $Root 'EasyTier-with-Extension-win-arm64-v2.0.0.zip') -Destination (Join-Path $Root 'EasyTier-with-Extension-win-arm64-v2.0.0')
                $out | Set-Content -LiteralPath (Join-Path $Root 'results.txt') -Encoding utf8
                """ + "\n");
            RunPwshScript(pwsh, harness, expectSuccess: true, "-Root", root);

            var lines = File.ReadAllLines(results);
            foreach (var rid in PluginPlatforms.Official)
            {
                var expectedName = ClientUpdateService.GetPackageFileName(rid, "2.0.0");
                var baseName = lines.Single(l => l.StartsWith($"name {rid} ", StringComparison.Ordinal))[$"name {rid} ".Length..];
                Assert.StartsWith(baseName + ".", expectedName, StringComparison.Ordinal);
            }
            Assert.Equal(["host win-arm64", "host win-x64", "host osx-arm64", "host linux-x64", "host linux-arm64"], lines.Where(l => l.StartsWith("host ", StringComparison.Ordinal)));
            Assert.Contains("arch arm64 x64", lines);
            Assert.DoesNotContain(lines, l => l.StartsWith("warn ", StringComparison.Ordinal)); // 不为 WinDivert 占位文件打警告

            Assert.False(File.Exists(Path.Combine(root, "out-arm64", "WinDivert64.sys")));
            Assert.True(File.Exists(Path.Combine(root, "out-arm64", "Packet.dll")));
            Assert.True(File.Exists(Path.Combine(root, "out-arm64", "wintun.dll")));
            Assert.False(File.Exists(Path.Combine(root, "out-x64-placeholder", "WinDivert64.sys"))); // 小于 1 KB 的 .sys 一律跳过
            Assert.True(File.Exists(Path.Combine(root, "out-x64", "WinDivert64.sys")));

            Assert.False(File.Exists(Path.Combine(extract, "stale.txt"))); // 解压前删除同名旧目录
            Assert.Equal("exe", File.ReadAllText(Path.Combine(extract, "EasyTierClient.exe")));
            Assert.Equal("core", File.ReadAllText(Path.Combine(extract, "core", "easytier-core.exe")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// 测试工程的 Platform 跟随 dotnet 的架构（Windows on ARM 上的 arm64 SDK 不能启动 x64 testhost）：
    /// build-dist 不能再写死 -p:Platform=x64，Get-DotnetTestPlatform 按 PE 头返回 ARM64 / x64。用 pwsh 实际执行（没有 pwsh 时跳过）。
    /// </summary>
    [Fact]
    public void BuildDistScript_TestPlatform_FollowsDotnetArchitecture()
    {
        var lines = File.ReadAllLines(Path.Combine(Root, "scripts", "build-dist.ps1"));
        Assert.DoesNotContain(lines, l => l.Contains("Platform=x64", StringComparison.Ordinal) && l.Contains("Invoke-Dotnet test", StringComparison.Ordinal));
        Assert.Equal(2, lines.Count(l => l.Contains("Invoke-Dotnet test", StringComparison.Ordinal) && l.Contains("@TestPlatformProps", StringComparison.Ordinal)));

        var pwsh = FindExecutable(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (pwsh is null)
        {
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), $"et_bdtp_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            static byte[] FakePe(ushort machine)
            {
                var bytes = new byte[0x100];
                bytes[0] = (byte)'M';
                bytes[1] = (byte)'Z';
                BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
                "PE\0\0"u8.ToArray().CopyTo(bytes, 0x80);
                BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
                return bytes;
            }
            File.WriteAllBytes(Path.Combine(root, "arm64.exe"), FakePe(0xAA64));
            File.WriteAllBytes(Path.Combine(root, "x64.exe"), FakePe(0x8664));

            var harness = Path.Combine(root, "fn.ps1");
            File.WriteAllText(harness, "param([string]$Root)\n$ErrorActionPreference = 'Stop'\n" + ExtractFunction(lines, "Get-DotnetTestPlatform") + "\n" +
                """
                @(
                    (Get-DotnetTestPlatform -DotnetPath (Join-Path $Root 'arm64.exe')),
                    (Get-DotnetTestPlatform -DotnetPath (Join-Path $Root 'x64.exe'))
                ) | Set-Content -LiteralPath (Join-Path $Root 'results.txt') -Encoding utf8
                """ + "\n");
            RunPwshScript(pwsh, harness, expectSuccess: true, "-Root", root);
            Assert.Equal(["ARM64", "x64"], File.ReadAllLines(Path.Combine(root, "results.txt")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>取出脚本中顶格书写的 <c>function 名称 { ... }</c>（到下一个顶格的 <c>}</c> 为止）。</summary>
    private static string ExtractFunction(string[] script, string name)
    {
        int start = Array.FindIndex(script, l => l.StartsWith($"function {name} ", StringComparison.Ordinal) || l == $"function {name} {{");
        Assert.True(start >= 0, $"build-dist.ps1 缺少函数 {name}");
        int end = Array.FindIndex(script, start + 1, l => l == "}");
        Assert.True(end > start, $"build-dist.ps1 中函数 {name} 没有结束");
        return string.Join('\n', script[start..(end + 1)]);
    }

    private static string RunPwshScript(string pwsh, string script, bool expectSuccess, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(pwsh)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-File", script }.Concat(args))
        {
            psi.ArgumentList.Add(a);
        }
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000));
        var output = stdout.Result + stderr.Result;
        Assert.True((p.ExitCode == 0) == expectSuccess, $"退出码 {p.ExitCode}：{output}");
        return output;
    }

    /// <summary>
    /// build-dist 开始打包前删除 artifacts 里以前留下的客户端包与插件包（旧命名的 macOS 包会被 1.x 客户端选中），
    /// 其他文件不动。取出脚本中的清理代码，用 pwsh 在临时目录里实际执行（没有 pwsh 时跳过）。
    /// </summary>
    [Fact]
    public void BuildDistScript_RemovesOnlyStalePackages()
    {
        var script = File.ReadAllLines(Path.Combine(Root, "scripts", "build-dist.ps1"));
        int start = Array.FindIndex(script, l => l.TrimStart().StartsWith("$StalePackages = ", StringComparison.Ordinal));
        int end = Array.FindIndex(script, start + 1, l => l.TrimStart().StartsWith("$HostRid = ", StringComparison.Ordinal));
        int firstPublish = Array.FindIndex(script, l => l.Contains("Invoke-Dotnet publish", StringComparison.Ordinal));
        Assert.True(start > 0 && end > start, "build-dist.ps1 缺少清理旧产物的代码");
        Assert.True(end < firstPublish, "旧产物必须在发布、打包之前清理");

        var pwsh = FindExecutable(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (pwsh is null)
        {
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), $"et_stale_{Guid.NewGuid():N}");
        try
        {
            var artifacts = Path.Combine(root, "artifacts");
            var plugins = Path.Combine(artifacts, "plugins");
            Directory.CreateDirectory(plugins);
            string[] stale =
            [
                "EasyTierWithExtension-osx-arm64-v2.0.0.zip", // 旧命名的 macOS 包
                "EasyTierWithExtension-win-x64-v1.9.0.zip",
                "EasyTierWithExtension-linux-x64-v1.9.0.tar.gz",
                "EasyTier-with-Extension-osx-x64-v1.9.0.zip",
                "EasyTier-with-Extension-win-arm64-v1.9.0.zip",
                "EasyTierWithExtension-win-arm64-v1.9.0.zip",
            ];
            string[] keep = ["notes.txt", "EasyTierWithExtension-win-x64-v1.9.0.zip.sha256"];
            foreach (var name in stale.Concat(keep))
            {
                File.WriteAllText(Path.Combine(artifacts, name), "x");
            }
            // 旧版本解压出来的客户端目录（含只读文件）也要删除；其他目录（.tools、plugins、自建目录）保留
            string[] staleDirs = ["EasyTier-with-Extension-win-arm64-v1.9.0", "EasyTier-with-Extension-win-arm64-v2.0.0", "EasyTierWithExtension-win-x64-v1.9.0"];
            foreach (var dir in staleDirs)
            {
                var sub = Path.Combine(artifacts, dir, "core");
                Directory.CreateDirectory(sub);
                var ro = Path.Combine(sub, "easytier-core.exe");
                File.WriteAllText(ro, "x");
                File.SetAttributes(ro, FileAttributes.ReadOnly);
            }
            string[] keepDirs = [".tools", "my-notes", "EasyTier-with-Extension-notes"];
            foreach (var dir in keepDirs)
            {
                Directory.CreateDirectory(Path.Combine(artifacts, dir));
            }
            File.WriteAllText(Path.Combine(plugins, "screen-share-1.3.0-win-x64.zip"), "x");
            File.WriteAllText(Path.Combine(plugins, "readme.txt"), "x");

            var block = string.Join('\n', script[start..end]);
            var harness = Path.Combine(root, "cleanup.ps1");
            File.WriteAllText(harness,
                "param([string]$Artifacts, [string]$PluginArtifacts, [switch]$SkipPlugins)\n$ErrorActionPreference = 'Stop'\n" + block + "\n");

            RunPwsh(pwsh, harness, artifacts, plugins, skipPlugins: true);
            Assert.All(stale, n => Assert.False(File.Exists(Path.Combine(artifacts, n)), n));
            Assert.All(keep, n => Assert.True(File.Exists(Path.Combine(artifacts, n)), n));
            Assert.All(staleDirs, n => Assert.False(Directory.Exists(Path.Combine(artifacts, n)), n));
            Assert.All(keepDirs, n => Assert.True(Directory.Exists(Path.Combine(artifacts, n)), n));
            Assert.True(Directory.Exists(plugins));
            Assert.True(File.Exists(Path.Combine(plugins, "screen-share-1.3.0-win-x64.zip"))); // -SkipPlugins 时保留插件包

            RunPwsh(pwsh, harness, artifacts, plugins, skipPlugins: false);
            Assert.False(File.Exists(Path.Combine(plugins, "screen-share-1.3.0-win-x64.zip")));
            Assert.True(File.Exists(Path.Combine(plugins, "readme.txt")));
            Assert.All(keep, n => Assert.True(File.Exists(Path.Combine(artifacts, n)), n));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void RunPwsh(string pwsh, string script, string artifacts, string plugins, bool skipPlugins)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(pwsh)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-File", script, "-Artifacts", artifacts, "-PluginArtifacts", plugins })
        {
            psi.ArgumentList.Add(a);
        }
        if (skipPlugins)
        {
            psi.ArgumentList.Add("-SkipPlugins");
        }
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000));
        Assert.True(p.ExitCode == 0, stdout.Result + stderr.Result);
    }

    private static string? FindExecutable(string fileName)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                var d = dir.Trim();
                if (d.Length == 0) continue;
                var candidate = Path.Combine(d, fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
            }
        }
        return null;
    }

    /// <summary>含 Windows 目标框架的插件必须允许在 Linux / macOS 主机上还原与构建（否则 NETSDK1100）。</summary>
    [Fact]
    public void PluginsWithWindowsTargetFramework_EnableWindowsTargeting()
    {
        var projects = Directory.GetFiles(Path.Combine(Root, "plugins"), "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(projects);
        int windowsProjects = 0;
        foreach (var csproj in projects)
        {
            var doc = System.Xml.Linq.XDocument.Load(csproj);
            bool targetsWindows = doc.Descendants()
                .Where(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks")
                .Any(e => e.Value.Contains("-windows", StringComparison.OrdinalIgnoreCase));
            if (!targetsWindows) continue;
            windowsProjects++;
            Assert.True(
                doc.Descendants().Any(e => e.Name.LocalName == "EnableWindowsTargeting" && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)),
                $"{Path.GetFileName(csproj)} 含 Windows 目标框架但没有设置 EnableWindowsTargeting=true");
        }
        Assert.True(windowsProjects >= 3);
    }

    public static TheoryData<string> WorkflowFiles()
    {
        var data = new TheoryData<string>();
        // registry/ 是插件源仓库 Easytier_Extension_v2_Registry 的副本（含工作流）
        foreach (var dir in new[] { Path.Combine(Root, ".github", "workflows"), Path.Combine(Root, "registry", ".github", "workflows") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.yml").Order(StringComparer.Ordinal))
            {
                data.Add(Path.GetRelativePath(Root, file));
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(WorkflowFiles))]
    public void WorkflowSteps_DoNotUseBashHeredocWithoutBashShell(string relativePath)
    {
        var lines = File.ReadAllLines(Path.Combine(Root, relativePath));
        bool defaultBash = lines.Any(l => Regex.IsMatch(l, @"^\s+shell:\s*(bash|sh)\s*$")) &&
                           lines.Any(l => l.TrimStart().StartsWith("defaults:", StringComparison.Ordinal));
        foreach (var step in SplitSteps(lines))
        {
            bool hasHeredoc = step.Any(l => Regex.IsMatch(l, @"<<-?\s*['""]?[A-Za-z_]+"));
            if (!hasHeredoc) continue;
            var shell = step.Select(l => Regex.Match(l, @"^\s+shell:\s*(\S+)")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            bool bash = shell is "bash" or "sh" || (shell is null && defaultBash);
            Assert.True(bash, $"{relativePath}：步骤 “{step[0].Trim()}” 写了 heredoc，但没有声明 shell: bash（Windows 运行器默认是 pwsh）");
        }
    }

    /// <summary>按 “- ” 开头的步骤切分（只切 steps 下的列表项，块内更深缩进的行归同一步骤）。</summary>
    private static List<List<string>> SplitSteps(string[] lines)
    {
        var steps = new List<List<string>>();
        List<string>? current = null;
        int indent = -1;
        bool inSteps = false;
        int stepsIndent = -1;
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0)
            {
                current?.Add(line);
                continue;
            }
            int lead = line.Length - line.TrimStart().Length;
            if (line.TrimStart().StartsWith("steps:", StringComparison.Ordinal))
            {
                inSteps = true;
                stepsIndent = lead;
                current = null;
                continue;
            }
            if (!inSteps) continue;
            if (lead <= stepsIndent)
            {
                inSteps = false;
                current = null;
                continue;
            }
            if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal) && (indent < 0 || lead <= indent))
            {
                indent = lead;
                current = [line];
                steps.Add(current);
                continue;
            }
            current?.Add(line);
        }
        return steps;
    }

    [Fact]
    public void SplitSteps_FindsHeredocInStep()
    {
        string[] yaml =
        [
            "jobs:",
            "  build:",
            "    runs-on: windows-latest",
            "    steps:",
            "      - name: A",
            "        run: echo a",
            "      - name: B",
            "        run: |",
            "          python - <<'PY'",
            "          print(1)",
            "          PY",
        ];
        var steps = SplitSteps(yaml);
        Assert.Equal(2, steps.Count);
        Assert.Contains(steps[1], l => l.Contains("<<'PY'", StringComparison.Ordinal));
        Assert.DoesNotContain(steps[0], l => l.Contains("<<", StringComparison.Ordinal));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EasyTierExtension.sln")))
        {
            dir = dir.Parent;
        }
        if (dir is not null)
        {
            return dir.FullName;
        }
        // 本地构建把 bin 放在系统临时目录：从源码文件位置向上找
        var source = new DirectoryInfo(Path.GetDirectoryName(SourceFile())!);
        while (source is not null && !File.Exists(Path.Combine(source.FullName, "EasyTierExtension.sln")))
        {
            source = source.Parent;
        }
        return source?.FullName ?? throw new InvalidOperationException("找不到仓库根目录");
    }

    private static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
