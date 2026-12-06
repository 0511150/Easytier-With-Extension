using System.Net;
using System.Security.Cryptography;
using System.Text;
using DistPackager;
using EasyTierExt.Contracts.Update;
using EasyTierExt.HostCore.Update;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>增量更新：文件归属与指纹、install-manifest、update.json 选包、暂存目录组合、打包与各种失败退回完整包。</summary>
public sealed class IncrementalUpdateTests : IDisposable
{
    private const string Rid = "win-x64";
    private static readonly string[] RuntimeNames = ["System.Private.CoreLib.dll", "coreclr.dll", "hostfxr.dll"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "et_incr_" + Guid.NewGuid().ToString("N"));

    public IncrementalUpdateTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---------- 测试数据 ----------

    private static string DepsJson(string rid = Rid) => $$"""
        {
          "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0/{{rid}}" },
          "targets": {
            ".NETCoreApp,Version=v10.0": {},
            ".NETCoreApp,Version=v10.0/{{rid}}": {
              "EasyTierClient/2.0.0": { "dependencies": { "Avalonia": "11.3.0" }, "runtime": { "EasyTierClient.dll": {} } },
              "Avalonia/11.3.0": { "runtime": { "lib/net8.0/Avalonia.dll": {} } },
              "runtimepack.Microsoft.NETCore.App.Runtime.{{rid}}/10.0.15": {
                "runtime": { "System.Private.CoreLib.dll": { "assemblyVersion": "10.0.0.0" } },
                "native": { "coreclr.dll": { "fileVersion": "10.0.15" }, "hostfxr.dll": {} }
              }
            }
          },
          "libraries": {
            "EasyTierClient/2.0.0": { "type": "project" },
            "Avalonia/11.3.0": { "type": "package" },
            "runtimepack.Microsoft.NETCore.App.Runtime.{{rid}}/10.0.15": { "type": "runtimepack", "serviceable": false, "sha512": "" }
          }
        }
        """;

    /// <summary>模拟一个 win-x64 发布目录：主程序、运行时、core/。</summary>
    private static void MakePublishTree(string dir, string appTag, string runtimeTag, string coreTag, string version = "2.0.0", string rid = Rid)
    {
        Directory.CreateDirectory(Path.Combine(dir, "core"));
        File.WriteAllText(Path.Combine(dir, "EasyTierClient.exe"), "exe " + appTag);
        File.WriteAllText(Path.Combine(dir, "EasyTierClient.dll"), "dll " + appTag);
        File.WriteAllText(Path.Combine(dir, "Avalonia.dll"), "avalonia");
        File.WriteAllText(Path.Combine(dir, "EasyTierClient.deps.json"), DepsJson());
        foreach (var name in RuntimeNames)
        {
            File.WriteAllText(Path.Combine(dir, name), name + " " + runtimeTag);
        }
        File.WriteAllText(Path.Combine(dir, "core", "easytier-core.exe"), "core " + coreTag);
        File.WriteAllText(Path.Combine(dir, "core", "wintun.dll"), "wintun " + coreTag);
        UpdatePartsBuilder.WriteInstallManifest(dir, rid, version);
    }

    private string NewDir(string name)
    {
        var d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static Dictionary<string, string> HashTree(string dir) =>
        UpdatePackages.EnumerateRelativeFiles(dir).ToDictionary(r => r, r => UpdatePackages.ComputeFileSha256(Path.Combine(dir, r)));

    // ---------- 文件归属与指纹 ----------

    [Fact]
    public void ParseRuntimeFiles_TakesOnlyRuntimePackEntries()
    {
        var names = UpdatePackages.ParseRuntimeFiles(DepsJson());
        Assert.Equal(RuntimeNames.OrderBy(n => n), names.OrderBy(n => n));
        Assert.DoesNotContain("Avalonia.dll", names);
        Assert.DoesNotContain("EasyTierClient.dll", names);
        Assert.Contains("CORECLR.DLL", names); // 大小写不敏感
    }

    [Fact]
    public void ParseRuntimeFiles_NoRuntimePack_ReturnsEmpty()
    {
        Assert.Empty(UpdatePackages.ParseRuntimeFiles("""{"targets":{"x":{"A/1":{"runtime":{"a.dll":{}}}}},"libraries":{"A/1":{"type":"package"}}}"""));
        Assert.Empty(UpdatePackages.ParseRuntimeFiles("{}"));
    }

    [Theory]
    [InlineData("core/easytier-core.exe", UpdateComponent.Core)]
    [InlineData("core\\wintun.dll", UpdateComponent.Core)]
    [InlineData("core/sub/x.bin", UpdateComponent.Core)]
    [InlineData("coreclr.dll", UpdateComponent.Runtime)]
    [InlineData("System.Private.CoreLib.dll", UpdateComponent.Runtime)]
    [InlineData("sub/coreclr.dll", UpdateComponent.App)]
    [InlineData("corex/a.dll", UpdateComponent.App)]
    [InlineData("EasyTierClient.exe", UpdateComponent.App)]
    [InlineData("EasyTierClient.deps.json", UpdateComponent.App)]
    [InlineData("install-manifest.json", UpdateComponent.App)]
    [InlineData("Avalonia.dll", UpdateComponent.App)]
    public void Classify_AssignsComponents(string path, UpdateComponent expected)
    {
        var runtime = UpdatePackages.ParseRuntimeFiles(DepsJson());
        Assert.Equal(expected, UpdatePackages.Classify(path, runtime));
    }

    [Fact]
    public void Fingerprint_IsSortedPathPlusSha_AndOrderIndependent()
    {
        var a = new ComponentFile("b.dll", new string('B', 64));
        var b = new ComponentFile("a.dll", new string('a', 64));
        var expected = Sha(Encoding.UTF8.GetBytes($"a.dll\n{new string('a', 64)}\nb.dll\n{new string('b', 64)}\n"));
        Assert.Equal(expected, UpdatePackages.ComputeFingerprint([a, b]));
        Assert.Equal(expected, UpdatePackages.ComputeFingerprint([b, a]));
        Assert.Equal(expected, UpdatePackages.ComputeFingerprint([a with { Path = "b.dll" }, b with { Path = "\\a.dll" }]));
    }

    [Fact]
    public void Fingerprint_ChangesWithPathOrContent()
    {
        var baseFp = UpdatePackages.ComputeFingerprint([new ComponentFile("a", new string('1', 64))]);
        Assert.NotEqual(baseFp, UpdatePackages.ComputeFingerprint([new ComponentFile("b", new string('1', 64))]));
        Assert.NotEqual(baseFp, UpdatePackages.ComputeFingerprint([new ComponentFile("a", new string('2', 64))]));
        Assert.NotEqual(baseFp, UpdatePackages.ComputeFingerprint([new ComponentFile("a", new string('1', 64)), new ComponentFile("c", new string('1', 64))]));
    }

    // ---------- install-manifest.json ----------

    [Fact]
    public void InstallManifest_RecordsRuntimeAndCore_AndVerifies()
    {
        var dir = NewDir("install");
        MakePublishTree(dir, "a1", "r1", "c1");
        var m = InstallManifest.TryRead(dir);
        Assert.NotNull(m);
        Assert.Equal(Rid, m.Rid);
        Assert.Equal(RuntimeNames.Order(StringComparer.Ordinal), m.Runtime.Files.Select(f => f.Path));
        Assert.Equal(["core/easytier-core.exe", "core/wintun.dll"], m.Core.Files.Select(f => f.Path));

        var state = LocalInstallState.Read(dir);
        Assert.NotNull(state);
        Assert.Equal(m.Runtime.Fingerprint, state.RuntimeFingerprint);
        Assert.Equal(m.Core.Fingerprint, state.CoreFingerprint);

        // 核心被单独换掉：core 指纹核对不上，runtime 不受影响
        File.WriteAllText(Path.Combine(dir, "core", "easytier-core.exe"), "core other");
        state = LocalInstallState.Read(dir);
        Assert.Null(state!.CoreFingerprint);
        Assert.Equal(m.Runtime.Fingerprint, state.RuntimeFingerprint);

        // 运行时文件缺失
        File.Delete(Path.Combine(dir, "hostfxr.dll"));
        Assert.Null(LocalInstallState.Read(dir)!.RuntimeFingerprint);
    }

    [Fact]
    public void InstallManifest_MissingOrInvalid_MeansUnknown()
    {
        var dir = NewDir("old");
        Assert.Null(LocalInstallState.Read(dir));
        File.WriteAllText(Path.Combine(dir, UpdatePackages.InstallManifestFileName), "{ not json");
        Assert.Null(LocalInstallState.Read(dir));
        File.WriteAllText(Path.Combine(dir, UpdatePackages.InstallManifestFileName), """{"schema":2,"rid":"win-x64","runtime":{"fingerprint":"a","files":[{"path":"a","sha256":"b"}]},"core":{"fingerprint":"a","files":[{"path":"a","sha256":"b"}]}}""");
        Assert.Null(LocalInstallState.Read(dir));
    }

    [Fact]
    public void InstallManifest_PathTraversal_FailsVerification()
    {
        var dir = NewDir("trav");
        var comp = new InstallComponent { Fingerprint = "x", Files = [new ComponentFile("../x.dll", new string('0', 64))] };
        Assert.Null(InstallManifest.VerifyComponent(dir, comp));
    }

    // ---------- 选包 ----------

    private const string Fp1 = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string Fp2 = "2222222222222222222222222222222222222222222222222222222222222222";

    private static UpdatePackageRef Pkg(string name, string? fp, long size = 100, string? url = null, string? sha = null) => new()
    {
        Url = url ?? UpdatePackages.ReleaseAssetUrl("v2.0.1", name),
        Sha256 = sha ?? new string('a', 64),
        Size = size,
        Fingerprint = fp
    };

    private static UpdateManifest Manifest(string runtimeFp = Fp1, string coreFp = Fp1, Action<UpdateRidPackages>? edit = null)
    {
        var p = new UpdateRidPackages
        {
            App = Pkg("app-win-x64-v2.0.1.zip", null, 10),
            Runtime = Pkg("runtime-win-x64-111111111111.zip", runtimeFp, 70),
            Core = Pkg("core-win-x64-111111111111.zip", coreFp, 20)
        };
        edit?.Invoke(p);
        var m = new UpdateManifest { Version = "2.0.1" };
        m.Rids[Rid] = p;
        return m;
    }

    public static TheoryData<string?, string?, string[]> Combinations => new()
    {
        { Fp1, Fp1, ["app"] },
        { Fp2, Fp1, ["app", "runtime"] },
        { Fp1, Fp2, ["app", "core"] },
        { Fp2, Fp2, ["app", "runtime", "core"] },
        { null, Fp1, ["app", "runtime"] },   // 本机运行时核对不上
        { Fp1, null, ["app", "core"] },      // 本机核心被改过
        { null, null, ["app", "runtime", "core"] }
    };

    [Theory]
    [MemberData(nameof(Combinations))]
    public void Select_DownloadsOnlyChangedComponents(string? localRuntime, string? localCore, string[] expected)
    {
        var s = IncrementalUpdatePlanner.Select(Manifest(), "v2.0.1", Rid, new LocalInstallState(Rid, localRuntime, localCore));
        Assert.True(s.Incremental, s.Reason);
        Assert.Equal(expected, s.Parts.Select(p => p.Component.ToString().ToLowerInvariant()));
        Assert.Equal(s.Parts.Sum(p => p.Package.Size), s.TotalBytes);
        Assert.Equal(string.Join(" + ", expected), s.Describe());
    }

    public static TheoryData<string, UpdateManifest?, string, LocalInstallState?> FallbackCases()
    {
        var ok = new LocalInstallState(Rid, Fp1, Fp1);
        return new TheoryData<string, UpdateManifest?, string, LocalInstallState?>
        {
            { "清单读不到", null, "2.0.1", ok },
            { "schema 不支持", new UpdateManifest { Schema = 2, Version = "2.0.1", Rids = Manifest().Rids }, "2.0.1", ok },
            { "版本不符", Manifest(), "2.0.2", ok },
            { "没有本平台", Manifest(), "2.0.1", ok with { Rid = "win-arm64" } },
            { "缺少 app", Manifest(edit: p => p.App = null), "2.0.1", ok },
            { "缺少 core", Manifest(edit: p => p.Core = null), "2.0.1", ok },
            { "其他主机", Manifest(edit: p => p.App = Pkg("a.zip", null, url: "https://example.com/a.zip")), "2.0.1", ok },
            { "其他仓库", Manifest(edit: p => p.App = Pkg("a.zip", null, url: "https://github.com/evil/repo/releases/download/v2.0.1/a.zip")), "2.0.1", ok },
            { "http", Manifest(edit: p => p.App = Pkg("a.zip", null, url: "http://github.com/0511150/Easytier-With-Extension-Updates/releases/download/v2.0.1/a.zip")), "2.0.1", ok },
            { "SHA256 格式", Manifest(edit: p => p.Runtime = Pkg("r.zip", Fp1, sha: "xyz")), "2.0.1", ok },
            { "大小无效", Manifest(edit: p => p.Core = Pkg("c.zip", Fp1, size: 0)), "2.0.1", ok },
            { "缺少指纹", Manifest(edit: p => p.Runtime = Pkg("r.zip", null)), "2.0.1", ok },
            { "指纹未知（老安装）", Manifest(), "2.0.1", null },
        };
    }

    [Theory]
    [MemberData(nameof(FallbackCases))]
    public void Select_FallsBackToFullPackage(string label, UpdateManifest? manifest, string target, LocalInstallState? local)
    {
        var s = IncrementalUpdatePlanner.Select(manifest, target, Rid, local);
        Assert.False(s.Incremental, label);
        Assert.Empty(s.Parts);
        Assert.False(string.IsNullOrWhiteSpace(s.Reason));
    }

    [Theory]
    [InlineData("https://github.com/0511150/Easytier-With-Extension-Updates/releases/download/v2.0.1/app.zip", true)]
    [InlineData("https://github.com/0511150/Easytier-With-Extension/releases/download/v2.0.1/app.zip", true)]
    [InlineData("https://github.com/0511150/Easytier-With-Extension-Updates/releases/download/../../x/app.zip", false)]
    [InlineData("https://github.com/0511150/Easytier_Extension_v2_Registry/releases/download/packages/a.zip", false)]
    [InlineData("https://10.126.126.1:65000/app.zip", false)]
    [InlineData("", false)]
    public void IsAllowedUrl_OnlyGitHubUpdateOrMainRepo(string url, bool allowed) =>
        Assert.Equal(allowed, IncrementalUpdatePlanner.IsAllowedUrl(url));

    // ---------- 打包 ----------

    [Fact]
    public void UpdateParts_SplitComponents_AndFingerprintsMatchInstallManifest()
    {
        var pub = NewDir("pub");
        MakePublishTree(pub, "a1", "r1", "c1");
        var outDir = NewDir("out");
        var m = UpdatePartsBuilder.Build(pub, "", Rid, "2.0.0", outDir, null, null);
        var p = m.Rids[Rid];
        var install = InstallManifest.TryRead(pub)!;
        Assert.Equal(install.Runtime.Fingerprint, p.Runtime!.Fingerprint);
        Assert.Equal(install.Core.Fingerprint, p.Core!.Fingerprint);
        Assert.Null(p.App!.Fingerprint);
        Assert.Equal(UpdatePackages.ReleaseAssetUrl("v2.0.0", "app-win-x64-v2.0.0.zip"), p.App.Url);
        Assert.EndsWith($"runtime-win-x64-{install.Runtime.Fingerprint[..12]}.zip", p.Runtime.Url);
        Assert.EndsWith($"core-win-x64-{install.Core.Fingerprint[..12]}.zip", p.Core.Url);
        Assert.True(File.Exists(Path.Combine(outDir, "update.json")));

        var appEntries = ZipEntries(Path.Combine(outDir, "app-win-x64-v2.0.0.zip"));
        Assert.Contains("EasyTierClient.exe", appEntries);
        Assert.Contains("install-manifest.json", appEntries);
        Assert.DoesNotContain(appEntries, e => e.StartsWith("core/", StringComparison.Ordinal) || RuntimeNames.Contains(e));
        Assert.Equal(RuntimeNames.Order(StringComparer.Ordinal), ZipEntries(Path.Combine(outDir, Path.GetFileName(p.Runtime.Url))).Order(StringComparer.Ordinal));
        Assert.Equal(["core/easytier-core.exe", "core/wintun.dll"], ZipEntries(Path.Combine(outDir, Path.GetFileName(p.Core.Url))).Order(StringComparer.Ordinal));
        Assert.Equal(Sha(File.ReadAllBytes(Path.Combine(outDir, "app-win-x64-v2.0.0.zip"))), p.App.Sha256);
    }

    private static List<string> ZipEntries(string zip)
    {
        using var a = System.IO.Compression.ZipFile.OpenRead(zip);
        return a.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e => e.FullName).ToList();
    }

    [Fact]
    public void UpdateParts_Reuse_PointsToPreviousRelease_WhenFingerprintSame()
    {
        var prevPub = NewDir("prevpub");
        MakePublishTree(prevPub, "a1", "r1", "c1", "2.0.0");
        var prevOut = NewDir("prevout");
        UpdatePartsBuilder.Build(prevPub, "", Rid, "2.0.0", prevOut, null, null);

        var pub = NewDir("pub2");
        MakePublishTree(pub, "a2", "r1", "c2", "2.0.1");
        var outDir = NewDir("out2");
        var fresh = UpdatePartsBuilder.Build(pub, "", Rid, "2.0.1", outDir, null, null);

        var upload = UpdatePartsBuilder.ReuseFromPrevious(Path.Combine(outDir, "update.json"), Path.Combine(prevOut, "update.json"));
        var m = UpdateManifest.Parse(File.ReadAllText(Path.Combine(outDir, "update.json")));
        var prev = UpdateManifest.Parse(File.ReadAllText(Path.Combine(prevOut, "update.json")));

        Assert.Equal(prev.Rids[Rid].Runtime!.Url, m.Rids[Rid].Runtime!.Url);            // 运行时未变：引用 v2.0.0
        Assert.Equal(prev.Rids[Rid].Runtime!.Sha256, m.Rids[Rid].Runtime!.Sha256);
        Assert.Contains("/v2.0.0/", m.Rids[Rid].Runtime!.Url);
        Assert.Contains("/v2.0.1/", m.Rids[Rid].Core!.Url);                              // 核心变了：上传新包
        Assert.Equal(["app-win-x64-v2.0.1.zip", Path.GetFileName(fresh.Rids[Rid].Core!.Url), "update.json"], upload);

        // 没有上一版时全部上传
        var outDir3 = NewDir("out3");
        UpdatePartsBuilder.Build(pub, "", Rid, "2.0.1", outDir3, null, null);
        Assert.Equal(4, UpdatePartsBuilder.ReuseFromPrevious(Path.Combine(outDir3, "update.json"), null).Count);
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("linux-x64")]
    [InlineData("osx-arm64")]
    public void UpdateSplit_FromFullPackage_MatchesInstallManifest(string rid)
    {
        var pub = NewDir("split-pub-" + rid);
        var pkg = Path.Combine(_root, "split-" + rid + (rid.StartsWith("linux") ? ".tar.gz" : ".zip"));
        string? root = null;
        string baseDir = pub;
        if (rid.StartsWith("osx", StringComparison.Ordinal))
        {
            baseDir = Path.Combine(pub, "EasyTier with Extension.app", "Contents", "MacOS");
            Directory.CreateDirectory(baseDir);
            File.WriteAllText(Path.Combine(pub, "EasyTier with Extension.app", "Contents", "Info.plist"), "<plist/>");
        }
        MakePublishTree(baseDir, "a1", "r1", "c1", "2.0.1", rid);
        if (rid.StartsWith("linux", StringComparison.Ordinal))
        {
            root = "EasyTier-with-Extension-" + rid;
            TarPackager.Create(pub, pkg, root);
        }
        else
        {
            ZipPackager.Create(pub, pkg);
        }

        var outDir = NewDir("split-out-" + rid);
        var m = UpdateSplitter.Split(pkg, rid, "2.0.1", outDir, null);
        var p = m.Rids[rid];
        var install = InstallManifest.TryRead(baseDir)!;
        Assert.Equal(install.Runtime.Fingerprint, p.Runtime!.Fingerprint);
        Assert.Equal(install.Core.Fingerprint, p.Core!.Fingerprint);

        var runtimeEntries = ZipEntries(Path.Combine(outDir, Path.GetFileName(p.Runtime.Url)));
        var prefix = rid.StartsWith("osx", StringComparison.Ordinal) ? "EasyTier with Extension.app/Contents/MacOS/"
            : root is null ? "" : root + "/";
        Assert.Equal(RuntimeNames.Select(n => prefix + n).Order(StringComparer.Ordinal), runtimeEntries.Order(StringComparer.Ordinal));
        Assert.All(ZipEntries(Path.Combine(outDir, Path.GetFileName(p.Core.Url))), e => Assert.StartsWith(prefix + "core/", e));
        if (rid.StartsWith("osx", StringComparison.Ordinal))
        {
            Assert.Contains("EasyTier with Extension.app/Contents/Info.plist", ZipEntries(Path.Combine(outDir, Path.GetFileName(p.App!.Url))));
        }
    }

    [Fact]
    public void WindowsLauncher_PatchesOnlyTheAppPathSlot()
    {
        // apphost：程序路径后面是 0 补齐的缓冲区；版本信息里的同名字符串后面不是 0
        var bytes = new List<byte>();
        bytes.AddRange(Encoding.ASCII.GetBytes("MZ-header"));
        bytes.AddRange(Encoding.UTF8.GetBytes("EasyTierClient.dll\0"));
        bytes.AddRange(new byte[1100]);
        bytes.AddRange(Encoding.UTF8.GetBytes("EasyTierClient.dll\0OriginalFilename"));
        byte[] host = bytes.ToArray();
        const string target = @"app\EasyTierClient.dll";
        byte[] patched = WindowsLauncher.Patch(host, "EasyTierClient.dll", target);
        Assert.Equal(host.Length, patched.Length);
        Assert.Equal(target + "\0", Encoding.UTF8.GetString(patched, 9, target.Length + 1));
        Assert.EndsWith("EasyTierClient.dll\0OriginalFilename", Encoding.UTF8.GetString(patched));
        Assert.Throws<InvalidDataException>(() => WindowsLauncher.Patch(Encoding.UTF8.GetBytes("no slot here"), "EasyTierClient.dll", target));
    }

    [Fact]
    public void WindowsLauncher_PatchesRealAppHost()
    {
        // 测试输出目录里的 EasyTierClient.exe 就是 SDK 生成的 apphost：只能找到一处程序路径
        string exe = Path.Combine(AppContext.BaseDirectory, "EasyTierClient.exe");
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(File.Exists(exe), exe);
        var output = Path.Combine(NewDir("launcher"), UpdatePackages.WindowsLauncherName);
        WindowsLauncher.Create(AppContext.BaseDirectory, output);
        Assert.Contains(@"app\EasyTierClient.dll" + "\0", Encoding.UTF8.GetString(File.ReadAllBytes(output)));
        Assert.Equal(new FileInfo(exe).Length, new FileInfo(output).Length);
    }

    [Fact]
    public void WindowsPackage_LauncherLayout_SplitsAndStagesFromAppDirectory()
    {
        // 3.0.2 起的 Windows 包：根目录 EasyTier.exe + app 子目录（内容与之前的包根目录相同）
        var pub = NewDir("winpkg");
        var app = Path.Combine(pub, UpdatePackages.WindowsAppSubdirectory);
        MakePublishTree(app, "a1", "r1", "c1", "2.0.1", "win-x64");
        File.WriteAllText(Path.Combine(pub, UpdatePackages.WindowsLauncherName), "launcher");
        var pkg = Path.Combine(_root, "winpkg.zip");
        ZipPackager.Create(pub, pkg);

        // 更新仓库拆包：按程序目录拆，包内路径与之前一样没有 app/ 前缀，也不含启动器
        var outDir = NewDir("winpkg-out");
        var p = UpdateSplitter.Split(pkg, "win-x64", "2.0.1", outDir, null).Rids["win-x64"];
        Assert.Equal(InstallManifest.TryRead(app)!.Runtime.Fingerprint, p.Runtime!.Fingerprint);
        Assert.Equal(RuntimeNames.Order(StringComparer.Ordinal), ZipEntries(Path.Combine(outDir, Path.GetFileName(p.Runtime.Url))).Order(StringComparer.Ordinal));
        var appEntries = ZipEntries(Path.Combine(outDir, Path.GetFileName(p.App!.Url)));
        Assert.Contains("EasyTierClient.exe", appEntries);
        Assert.DoesNotContain(UpdatePackages.WindowsLauncherName, appEntries);

        // 完整包更新（含旧版本的定位规则）：程序目录是 app 子目录
        var staged = ClientUpdateService.StageFromArchive(pkg, NewDir("winpkg-stage"), "2.0.1", null, "win-x64");
        Assert.Equal(UpdatePackages.WindowsAppSubdirectory, Path.GetFileName(staged.ExtractedAppRoot));
    }

    [Fact]
    public void WindowsUpdaterScript_RestartsFromLauncher_WhenInstalledUnderApp()
    {
        var script = ClientUpdateService.BuildUpdaterPowerShellScript(@"C:\s", @"C:\s\extracted", @"C:\EasyTier\app", 1);
        Assert.Contains("$launcher = Join-Path (Split-Path -Parent $dst) 'EasyTier.exe'", script);
        Assert.Contains("(Split-Path -Leaf $dst) -eq 'app'", script);
    }

    [Fact]
    public void UpdateSplit_PackageWithoutInstallManifest_Fails()
    {
        var pub = NewDir("split-old");
        MakePublishTree(pub, "a1", "r1", "c1");
        File.Delete(Path.Combine(pub, UpdatePackages.InstallManifestFileName));
        var pkg = Path.Combine(_root, "split-old.zip");
        ZipPackager.Create(pub, pkg);
        Assert.Throws<InvalidDataException>(() => UpdateSplitter.Split(pkg, Rid, "2.0.0", NewDir("split-old-out"), null));
    }

    [Fact]
    public void UpdateMerge_CombinesSameVersionOnly()
    {
        var updates = NewDir("updates");
        foreach (var (rid, ver) in new[] { ("win-x64", "2.0.1"), ("win-arm64", "2.0.1"), ("linux-x64", "1.9.0") })
        {
            var m = new UpdateManifest { Version = ver };
            m.Rids[rid] = new UpdateRidPackages { App = Pkg("a.zip", null) };
            Directory.CreateDirectory(Path.Combine(updates, rid));
            File.WriteAllText(Path.Combine(updates, rid, "update.json"), m.ToJson());
        }
        var merged = UpdatePartsBuilder.Merge(updates, "v2.0.1", Path.Combine(updates, "update.json"));
        Assert.Equal(["win-arm64", "win-x64"], merged.Rids.Keys.Order(StringComparer.Ordinal));
    }

    // ---------- 组合暂存目录 ----------

    private (string partsDir, UpdateManifest manifest) BuildRelease(string name, string appTag, string runtimeTag, string coreTag, string version, string? rootPrefix = null)
    {
        var pub = NewDir(name + "-pub");
        MakePublishTree(pub, appTag, runtimeTag, coreTag, version);
        var outDir = NewDir(name + "-out");
        var m = UpdatePartsBuilder.Build(pub, "", Rid, version, outDir, rootPrefix, null);
        return (outDir, m);
    }

    private static DownloadedUpdatePart Part(string dir, UpdateComponent c, UpdatePackageRef p) =>
        new(c, Path.Combine(dir, Path.GetFileName(p.Url)), p.Sha256);

    [Fact]
    public void Compose_AppOnly_ContainsOnlyAppFiles()
    {
        var (dir, m) = BuildRelease("v1", "a2", "r1", "c1", "2.0.1");
        var stage = NewDir("stage");
        var staged = ClientUpdateService.ComposeFromParts([Part(dir, UpdateComponent.App, m.Rids[Rid].App!)], stage, "2.0.1", Rid);
        var files = UpdatePackages.EnumerateRelativeFiles(staged.ExtractedAppRoot);
        Assert.Contains("EasyTierClient.exe", files);
        Assert.DoesNotContain(files, f => f.StartsWith("core/", StringComparison.Ordinal) || RuntimeNames.Contains(f));
        Assert.True(staged.Incremental);
    }

    [Fact]
    public void Compose_AllParts_EqualsFullTree_WithRootPrefix()
    {
        var (dir, m) = BuildRelease("v1r", "a2", "r2", "c2", "2.0.1", rootPrefix: "EasyTier-with-Extension-win-x64");
        var p = m.Rids[Rid];
        var stage = NewDir("stage-r");
        var staged = ClientUpdateService.ComposeFromParts(
            [Part(dir, UpdateComponent.App, p.App!), Part(dir, UpdateComponent.Runtime, p.Runtime!), Part(dir, UpdateComponent.Core, p.Core!)],
            stage, "2.0.1", Rid);
        Assert.EndsWith("EasyTier-with-Extension-win-x64", staged.ExtractedAppRoot);
        Assert.Equal(HashTree(Path.Combine(_root, "v1r-pub")), HashTree(staged.ExtractedAppRoot));
    }

    [Fact]
    public void Compose_FillFromInstall_ProducesCompleteTree()
    {
        // 本机 v2.0.0；新版只有界面变化（macOS 整体替换时要求暂存目录完整）
        var install = NewDir("installed");
        MakePublishTree(install, "a1", "r1", "c1", "2.0.0");
        var (dir, m) = BuildRelease("v2", "a2", "r1", "c1", "2.0.1");
        var stage = NewDir("stage-fill");
        var staged = ClientUpdateService.ComposeFromParts([Part(dir, UpdateComponent.App, m.Rids[Rid].App!)], stage, "2.0.1", Rid, install);
        Assert.Equal(HashTree(Path.Combine(_root, "v2-pub")), HashTree(staged.ExtractedAppRoot));
    }

    [Fact]
    public void Compose_Rejects_ShaMismatch_MissingApp_AndForeignFiles()
    {
        var (dir, m) = BuildRelease("v3", "a2", "r2", "c2", "2.0.1");
        var p = m.Rids[Rid];
        Assert.Throws<InvalidDataException>(() => ClientUpdateService.ComposeFromParts(
            [new DownloadedUpdatePart(UpdateComponent.App, Path.Combine(dir, Path.GetFileName(p.App!.Url)), new string('0', 64))], NewDir("s1"), "2.0.1", Rid));
        Assert.Throws<InvalidDataException>(() => ClientUpdateService.ComposeFromParts(
            [Part(dir, UpdateComponent.Runtime, p.Runtime!)], NewDir("s2"), "2.0.1", Rid));
        // 把 core 包当成 runtime 包：出现了未下载组件（core）的文件
        var coreAsRuntime = new DownloadedUpdatePart(UpdateComponent.Runtime, Path.Combine(dir, Path.GetFileName(p.Core!.Url)), p.Core.Sha256);
        Assert.Throws<InvalidDataException>(() => ClientUpdateService.ComposeFromParts(
            [Part(dir, UpdateComponent.App, p.App!), coreAsRuntime], NewDir("s3"), "2.0.1", Rid));
    }

    // ---------- 下载流程（模拟 GitHub）与退回完整包 ----------

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<HttpResponseMessage>> Routes = new(StringComparer.Ordinal);
        public readonly List<string> Requests = [];

        public void Serve(string url, byte[] body) => Routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            return Task.FromResult(Routes.TryGetValue(url, out var f) ? f() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>读到一半断开的响应流。</summary>
    private sealed class BrokenStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => Position > 8 ? throw new IOException("连接中断") : base.Read(buffer, offset, Math.Min(count, 8));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position > 8 ? throw new IOException("连接中断") : base.ReadAsync(buffer[..Math.Min(buffer.Length, 8)], cancellationToken);
    }

    private sealed record Scenario(FakeGitHub Http, string InstallDir, string NewPub, ClientUpdateCheckResult Check, UpdateManifest Manifest, string PartsDir, byte[] UpdateJson);

    private const string FullUrl = "https://github.com/0511150/Easytier-With-Extension/releases/download/v2.0.1/EasyTier-with-Extension-win-x64-v2.0.1.zip";

    /// <summary>本机 v2.0.0；新版 v2.0.1 只改了界面。</summary>
    private Scenario Setup(bool writeInstallManifest = true, string newRuntime = "r1", string newCore = "c1")
    {
        var install = NewDir("app");
        MakePublishTree(install, "a1", "r1", "c1", "2.0.0");
        if (!writeInstallManifest) File.Delete(Path.Combine(install, UpdatePackages.InstallManifestFileName));

        var (partsDir, manifest) = BuildRelease("new", "a2", newRuntime, newCore, "2.0.1");
        var newPub = Path.Combine(_root, "new-pub");
        var fullZip = Path.Combine(_root, "full.zip");
        ZipPackager.Create(newPub, fullZip);
        var fullBytes = File.ReadAllBytes(fullZip);

        var http = new FakeGitHub();
        var updateJson = File.ReadAllBytes(Path.Combine(partsDir, "update.json"));
        var updateJsonUrl = UpdatePackages.ReleaseAssetUrl("v2.0.1", "update.json");
        http.Serve(ClientUpdateService.UpdatesReleaseApiUrl("v2.0.1"), Encoding.UTF8.GetBytes($$"""
            {"tag_name":"v2.0.1","assets":[{"name":"update.json","browser_download_url":"{{updateJsonUrl}}","size":{{updateJson.Length}},"digest":"sha256:{{Sha(updateJson)}}"}]}
            """));
        http.Serve(updateJsonUrl, updateJson);
        foreach (var p in new[] { manifest.Rids[Rid].App!, manifest.Rids[Rid].Runtime!, manifest.Rids[Rid].Core! })
        {
            http.Serve(p.Url, File.ReadAllBytes(Path.Combine(partsDir, Path.GetFileName(p.Url))));
        }
        http.Serve(FullUrl, fullBytes);

        var check = new ClientUpdateCheckResult
        {
            CurrentVersion = "2.0.0",
            LatestVersion = "2.0.1",
            TagName = "v2.0.1",
            HasUpdate = true,
            AssetName = Path.GetFileName(FullUrl),
            DownloadUrl = FullUrl,
            AssetSizeBytes = fullBytes.Length,
            ExpectedSha256 = Sha(fullBytes),
            PackageRid = Rid
        };
        return new Scenario(http, install, newPub, check, manifest, partsDir, updateJson);
    }

    private static async Task<StagedClientUpdate> Stage(Scenario s) =>
        await new ClientUpdateService(new HttpClient(s.Http)).DownloadAndStageUpdateAsync(s.Check, null, null, s.InstallDir);

    [Fact]
    public async Task Download_UiOnlyChange_DownloadsOnlyAppPackage()
    {
        var s = Setup();
        var staged = await Stage(s);
        try
        {
            Assert.True(staged.Incremental);
            Assert.Equal(s.Manifest.Rids[Rid].App!.Size, staged.DownloadedBytes);
            Assert.StartsWith("增量（app，", staged.Summary);
            Assert.Contains(s.Manifest.Rids[Rid].App!.Url, s.Http.Requests);
            Assert.DoesNotContain(s.Manifest.Rids[Rid].Runtime!.Url, s.Http.Requests);
            Assert.DoesNotContain(s.Manifest.Rids[Rid].Core!.Url, s.Http.Requests);
            Assert.DoesNotContain(FullUrl, s.Http.Requests);

            // 覆盖到本机后与完整包逐个文件一致
            foreach (var rel in UpdatePackages.EnumerateRelativeFiles(staged.ExtractedAppRoot))
            {
                var dest = Path.Combine(s.InstallDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(staged.ExtractedAppRoot, rel), dest, overwrite: true);
            }
            Assert.Equal(HashTree(s.NewPub), HashTree(s.InstallDir));
        }
        finally
        {
            Directory.Delete(staged.StagingRootDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Download_RuntimeAndCoreChanged_DownloadsThem()
    {
        var s = Setup(newRuntime: "r2", newCore: "c2");
        var staged = await Stage(s);
        try
        {
            Assert.True(staged.Incremental);
            Assert.StartsWith("增量（app + runtime + core，", staged.Summary);
            Assert.Equal(HashTree(s.NewPub), HashTree(staged.ExtractedAppRoot));
            Assert.DoesNotContain(FullUrl, s.Http.Requests);
        }
        finally
        {
            Directory.Delete(staged.StagingRootDirectory, recursive: true);
        }
    }

    public static TheoryData<string> FailureModes => ["no-update-json", "update-json-sha", "part-sha", "part-404", "part-broken", "no-install-manifest", "core-tampered-fallback-ok"];

    [Theory]
    [MemberData(nameof(FailureModes))]
    public async Task Download_Failures_FallBackToFullPackage(string mode)
    {
        var s = Setup(writeInstallManifest: mode != "no-install-manifest");
        var app = s.Manifest.Rids[Rid].App!;
        switch (mode)
        {
            case "no-update-json":
                s.Http.Routes.Remove(ClientUpdateService.UpdatesReleaseApiUrl("v2.0.1"));
                break;
            case "update-json-sha":
                s.Http.Serve(UpdatePackages.ReleaseAssetUrl("v2.0.1", "update.json"), [.. s.UpdateJson, (byte)' ']);
                break;
            case "part-sha":
                s.Http.Serve(app.Url, Encoding.UTF8.GetBytes("corrupted"));
                break;
            case "part-404":
                s.Http.Routes.Remove(app.Url);
                break;
            case "part-broken":
                var bytes = File.ReadAllBytes(Path.Combine(s.PartsDir, Path.GetFileName(app.Url)));
                s.Http.Routes[app.Url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream(bytes)) };
                break;
            case "core-tampered-fallback-ok":
                // 本机核心被单独换过：不退回完整包，而是增量下载 app + core
                File.WriteAllText(Path.Combine(s.InstallDir, "core", "easytier-core.exe"), "manually updated");
                break;
        }

        var staged = await Stage(s);
        try
        {
            if (mode == "core-tampered-fallback-ok")
            {
                Assert.True(staged.Incremental);
                Assert.StartsWith("增量（app + core，", staged.Summary);
                Assert.DoesNotContain(FullUrl, s.Http.Requests);
                return;
            }
            Assert.False(staged.Incremental);
            Assert.StartsWith("完整包（", staged.Summary);
            Assert.Contains(FullUrl, s.Http.Requests);
            Assert.Equal(HashTree(s.NewPub), HashTree(staged.ExtractedAppRoot));
            // 增量失败留下的暂存目录已清理，只剩完整包的暂存目录
            Assert.DoesNotContain(Directory.GetDirectories(Path.GetTempPath(), "et_client_update_*"),
                d => d != staged.StagingRootDirectory && Directory.Exists(Path.Combine(d, "parts")));
        }
        finally
        {
            Directory.Delete(staged.StagingRootDirectory, recursive: true);
        }
    }

    /// <summary>
    /// 本机实测（环境变量 <c>EASYTIER_INCREMENTAL_E2E_ROOT</c> 指向的目录，未设置时直接通过）：
    /// <c>old/</c>、<c>new/</c> 各放一个 build-dist 生成的 win-x64 完整包，<c>new/updates/</c> 为新版的 dist/updates。
    /// 解压旧包为“已安装”，模拟 GitHub 后走真实的下载、组合与 Windows 更新脚本，确认只下载 app 包且结果与新完整包逐个文件一致。
    /// </summary>
    [Fact]
    public async Task LocalBuild_UiOnlyRelease_UpdatesWithAppPackageOnly()
    {
        var root = Environment.GetEnvironmentVariable("EASYTIER_INCREMENTAL_E2E_ROOT");
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) || !OperatingSystem.IsWindows()) return;

        var oldZip = Directory.GetFiles(Path.Combine(root, "old"), "EasyTier-with-Extension-win-x64-v*.zip").Single();
        var newZip = Directory.GetFiles(Path.Combine(root, "new"), "EasyTier-with-Extension-win-x64-v*.zip").Single();
        var manifestPath = Path.Combine(root, "new", "updates", "update.json");
        var manifest = UpdateManifest.Parse(File.ReadAllText(manifestPath));
        var version = manifest.Version;

        var install = NewDir("e2e-install");
        System.IO.Compression.ZipFile.ExtractToDirectory(oldZip, install);
        var expected = NewDir("e2e-expected");
        System.IO.Compression.ZipFile.ExtractToDirectory(newZip, expected);

        var http = new FakeGitHub();
        var updateJson = File.ReadAllBytes(manifestPath);
        var updateJsonUrl = UpdatePackages.ReleaseAssetUrl("v" + version, "update.json");
        http.Serve(ClientUpdateService.UpdatesReleaseApiUrl("v" + version), Encoding.UTF8.GetBytes($$"""
            {"tag_name":"v{{version}}","assets":[{"name":"update.json","browser_download_url":"{{updateJsonUrl}}","size":{{updateJson.Length}},"digest":"sha256:{{Sha(updateJson)}}"}]}
            """));
        http.Serve(updateJsonUrl, updateJson);
        foreach (var file in Directory.GetFiles(Path.Combine(root, "new", "updates"), "*.*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            http.Serve(UpdatePackages.ReleaseAssetUrl("v" + version, Path.GetFileName(file)), File.ReadAllBytes(file));
        }
        var fullUrl = $"https://github.com/{ClientUpdateService.DefaultRepo}/releases/download/v{version}/{Path.GetFileName(newZip)}";
        var fullBytes = File.ReadAllBytes(newZip);
        http.Serve(fullUrl, fullBytes);

        var check = new ClientUpdateCheckResult
        {
            LatestVersion = version, TagName = "v" + version, HasUpdate = true, AssetName = Path.GetFileName(newZip),
            DownloadUrl = fullUrl, AssetSizeBytes = fullBytes.Length, ExpectedSha256 = Sha(fullBytes), PackageRid = Rid
        };
        var staged = await new ClientUpdateService(new HttpClient(http)).DownloadAndStageUpdateAsync(check, null, null, install);

        Assert.True(staged.Incremental, "应为增量更新");
        var downloads = http.Requests.Where(u => u.EndsWith(".zip", StringComparison.Ordinal)).ToList();
        Assert.Equal([manifest.Rids[Rid].App!.Url], downloads);

        // 真实的 Windows 更新脚本（去掉最后启动新主程序的一步）
        var script = ClientUpdateService.BuildUpdaterPowerShellScript(staged.StagingRootDirectory, staged.ExtractedAppRoot, install, int.MaxValue - 2)
            .Replace("Start-Process -FilePath $exe -WorkingDirectory $dst", "# (测试) 不启动主程序", StringComparison.Ordinal);
        var scriptPath = Path.Combine(_root, "e2e-updater.ps1");
        File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath }) psi.ArgumentList.Add(a);
        using (var ps = System.Diagnostics.Process.Start(psi)!) await ps.WaitForExitAsync();

        var actual = HashTree(install);
        var want = HashTree(expected);
        Assert.Equal(want.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (rel, sha) in want) Assert.True(sha == actual[rel], $"{rel} 与完整包不一致");
        File.WriteAllText(Path.Combine(root, "e2e-result.txt"),
            $"{staged.Summary}\n下载：{string.Join(", ", downloads)}\n比对 {want.Count} 个文件，全部一致\n");
    }

    [Fact]
    public void WindowsUpdaterScript_KeepsDriver_WhenCoreNotStaged()
    {
        var script = ClientUpdateService.BuildUpdaterPowerShellScript("C:\\s", "C:\\s\\extracted", "C:\\app", 1);
        Assert.Contains("if ((Test-Path -LiteralPath $srcCore) -and -not (Test-Path -LiteralPath (Join-Path $src 'core\\WinDivert64.sys'))", script);
    }
}
