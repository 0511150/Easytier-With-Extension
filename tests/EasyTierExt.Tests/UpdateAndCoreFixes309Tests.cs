using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DistPackager;
using EasyTierExt.App;
using EasyTierExt.Contracts.Update;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.HostCore.Update;
using Xunit;
using RemoteCoreRelease = RemoteEasyTier.Remote.CoreRelease;
using RemoteOperationException = RemoteEasyTier.Remote.RemoteOperationException;

namespace EasyTierExt.Tests;

/// <summary>
/// 3.0.9 客户端更新、核心版本管理、核心下载安全与启动器更新回归测试。
/// </summary>
public sealed class UpdateAndCoreFixes309Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"et_upd309_{Guid.NewGuid():N}");

    public UpdateAndCoreFixes309Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string NewDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] CreateZipBytes(Action<string> populate, string rootFolder)
    {
        Directory.CreateDirectory(rootFolder);
        populate(rootFolder);
        var zipPath = rootFolder + ".zip";
        if (File.Exists(zipPath)) File.Delete(zipPath);
        ZipFile.CreateFromDirectory(rootFolder, zipPath);
        return File.ReadAllBytes(zipPath);
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public Dictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> Routes { get; } = new(StringComparer.Ordinal);

        public void Serve(string url, byte[] body, HttpStatusCode status = HttpStatusCode.OK) =>
            Routes[url] = (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Enqueue(url);
            if (Routes.TryGetValue(url, out var fn))
            {
                return fn(request, cancellationToken);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StallThenHangStream : Stream
    {
        private readonly byte[] _initial;
        private int _pos;

        public StallThenHangStream(byte[] initial) => _initial = initial;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos < _initial.Length)
            {
                int n = Math.Min(buffer.Length, _initial.Length - _pos);
                _initial.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    // ---------------- 1. P0-12: Unix 可执行位 & Windows EasyTier.exe 启动器 ----------------

    [Fact]
    public void StageFromArchive_IncludesCoreSubdirectoryExecutables()
    {
        var zipBytes = CreateZipBytes(dir =>
        {
            var coreDir = Path.Combine(dir, "core");
            Directory.CreateDirectory(coreDir);
            File.WriteAllText(Path.Combine(dir, "EasyTierClient"), "app");
            File.WriteAllText(Path.Combine(coreDir, "easytier-core"), "core");
            File.WriteAllText(Path.Combine(coreDir, "easytier-cli"), "cli");
        }, Path.Combine(_root, "linux-core-src"));

        var zipPath = Path.Combine(_root, "linux-core.zip");
        File.WriteAllBytes(zipPath, zipBytes);
        var stageDir = NewDir("linux-core-stage");
        var staged = ClientUpdateService.StageFromArchive(zipPath, stageDir, "3.0.9", Sha(zipBytes), "linux-x64");
        Assert.True(File.Exists(Path.Combine(staged.ExtractedAppRoot, "core", "easytier-core")));
        Assert.True(File.Exists(Path.Combine(staged.ExtractedAppRoot, "core", "easytier-cli")));

        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(Path.Combine(staged.ExtractedAppRoot, "core", "easytier-core")).HasFlag(UnixFileMode.UserExecute));
            Assert.True(File.GetUnixFileMode(Path.Combine(staged.ExtractedAppRoot, "core", "easytier-cli")).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [Fact]
    public void BuildUpdaterShellScript_ChmodsCoreSubdirectory_OnLinuxAndMac()
    {
        var linuxScript = ClientUpdateService.BuildUpdaterShellScript("/tmp/st", "/tmp/st/extracted", "/opt/et", 10, HostOs.Linux);
        Assert.Contains("core/easytier-core", linuxScript);
        Assert.Contains("core/easytier-cli", linuxScript);

        var macScript = ClientUpdateService.BuildUpdaterShellScript(
            "/tmp/st",
            "/tmp/st/extracted/EasyTier with Extension.app",
            "/Applications/EasyTier with Extension.app/Contents/MacOS",
            10,
            HostOs.MacOS);
        Assert.Contains("$new/Contents/MacOS/$f", macScript);
        Assert.Contains("core/easytier-core", macScript);
        Assert.Contains("core/easytier-cli", macScript);
    }

    [Fact]
    public void ComposeFromParts_FillMissingComponents_KeepsFilesIntactAndPreservesUnixMode()
    {
        const string rid = "win-x64";
        var install = NewDir("fill-install");
        Directory.CreateDirectory(Path.Combine(install, "core"));
        File.WriteAllText(Path.Combine(install, "EasyTierClient.exe"), "app1");
        File.WriteAllText(Path.Combine(install, "EasyTierClient.dll"), "dll1");
        File.WriteAllText(Path.Combine(install, "EasyTierClient.deps.json"), """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0/win-x64" },
              "targets": {
                ".NETCoreApp,Version=v10.0/win-x64": {
                  "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.15": {
                    "runtime": { "System.Private.CoreLib.dll": {} }
                  }
                }
              },
              "libraries": {
                "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.15": { "type": "runtimepack" }
              }
            }
            """);
        File.WriteAllText(Path.Combine(install, "System.Private.CoreLib.dll"), "rt1");
        File.WriteAllText(Path.Combine(install, "core", "easytier-core.exe"), "core1");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(install, "core", "easytier-core.exe"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
        UpdatePartsBuilder.WriteInstallManifest(install, rid, "3.0.8");

        var pubNew = NewDir("fill-new");
        Directory.CreateDirectory(Path.Combine(pubNew, "core"));
        File.WriteAllText(Path.Combine(pubNew, "EasyTierClient.exe"), "app2");
        File.WriteAllText(Path.Combine(pubNew, "EasyTierClient.dll"), "dll2");
        File.WriteAllText(Path.Combine(pubNew, "EasyTierClient.deps.json"), File.ReadAllText(Path.Combine(install, "EasyTierClient.deps.json")));
        File.WriteAllText(Path.Combine(pubNew, "System.Private.CoreLib.dll"), "rt1");
        File.WriteAllText(Path.Combine(pubNew, "core", "easytier-core.exe"), "core1");
        UpdatePartsBuilder.WriteInstallManifest(pubNew, rid, "3.0.9");

        var partsOut = NewDir("fill-parts");
        var manifest = UpdatePartsBuilder.Build(pubNew, "", rid, "3.0.9", partsOut, null, null);
        var appPkg = manifest.Rids[rid].App!;

        var staged = ClientUpdateService.ComposeFromParts(
            [new DownloadedUpdatePart(UpdateComponent.App, Path.Combine(partsOut, Path.GetFileName(appPkg.Url)), appPkg.Sha256)],
            NewDir("fill-stage"),
            "3.0.9",
            rid,
            install);

        var filledCore = Path.Combine(staged.ExtractedAppRoot, "core", "easytier-core.exe");
        Assert.Equal("core1", File.ReadAllText(filledCore));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(filledCore);
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
            Assert.True(mode.HasFlag(UnixFileMode.GroupExecute));
        }
    }

    [Fact]
    public void BuildUpdaterPowerShellScript_SyncsRootLauncher_WhenTargetIsAppSubdirectory()
    {
        var script = ClientUpdateService.BuildUpdaterPowerShellScript(
            @"C:\Temp\stage",
            @"C:\Temp\stage\extracted\app",
            @"C:\Apps\EasyTier\app",
            1234);

        Assert.Contains("$srcLauncher = Join-Path (Split-Path -Parent $src) 'EasyTier.exe'", script);
        Assert.Contains("Test-Path -LiteralPath $srcLauncher -PathType Leaf", script);
        Assert.Contains("Test-Locked $launcher", script);
        Assert.Contains("Move-Aside $launcher", script);
        Assert.Contains("Copy-Item -LiteralPath $srcLauncher -Destination $launcher -Force", script);

        int roboIdx = script.IndexOf("& robocopy", StringComparison.Ordinal);
        int copyLauncherIdx = script.IndexOf("Copy-Item -LiteralPath $srcLauncher", StringComparison.Ordinal);
        int startIdx = script.IndexOf("Start-Process -FilePath $launcher", StringComparison.Ordinal);
        Assert.True(roboIdx >= 0 && copyLauncherIdx > roboIdx && startIdx > copyLauncherIdx);
    }

    // ---------------- 2. 完整包镜像校验回退、停滞超时、update.json 独立超时、并发增量 ----------------

    [Fact]
    public async Task FullPackage_MirrorShaMismatch_FallsBackToDirectAndSucceeds()
    {
        var prevDelay = MarketplaceService.MirrorRetryDelay;
        MarketplaceService.MirrorRetryDelay = TimeSpan.Zero;
        try
        {
            var validZip = CreateZipBytes(d => File.WriteAllBytes(Path.Combine(d, "EasyTierClient.exe"), [0x4D, 0x5A, 1, 2]), Path.Combine(_root, "full-valid"));
            var rawUrl = "https://github.com/0511150/Easytier-With-Extension/releases/download/v3.0.9/EasyTier-with-Extension-win-x64-v3.0.9.zip";
            var mirrorPrefix = "https://mirror.example/";

            var http = new MockHttpHandler();
            http.Serve(mirrorPrefix + rawUrl, Encoding.UTF8.GetBytes("<html>mirror 200 error page</html>"));
            http.Serve(rawUrl, validZip);

            var check = new ClientUpdateCheckResult
            {
                CurrentVersion = "3.0.8",
                LatestVersion = "3.0.9",
                TagName = "v3.0.9",
                HasUpdate = true,
                AssetName = "EasyTier-with-Extension-win-x64-v3.0.9.zip",
                DownloadUrl = rawUrl,
                AssetSizeBytes = validZip.Length,
                ExpectedSha256 = Sha(validZip),
                PackageRid = "win-x64"
            };

            var staged = await new ClientUpdateService(new HttpClient(http))
                .DownloadAndStageUpdateAsync(check, mirrorPrefix, null, NewDir("full-install"));
            try
            {
                Assert.False(staged.Incremental);
                Assert.True(File.Exists(Path.Combine(staged.ExtractedAppRoot, "EasyTierClient.exe")));
                Assert.Contains(mirrorPrefix + rawUrl, http.Requests);
                Assert.Contains(rawUrl, http.Requests);
            }
            finally
            {
                Directory.Delete(staged.StagingRootDirectory, recursive: true);
            }
        }
        finally
        {
            MarketplaceService.MirrorRetryDelay = prevDelay;
        }
    }

    [Fact]
    public async Task FullPackage_StalledMirrorStream_TimesOutAndFallsBackToDirect()
    {
        var prevStall = ClientUpdateService.ReadStallTimeout;
        var prevDelay = MarketplaceService.MirrorRetryDelay;
        ClientUpdateService.ReadStallTimeout = TimeSpan.FromMilliseconds(120);
        MarketplaceService.MirrorRetryDelay = TimeSpan.Zero;
        try
        {
            var validZip = CreateZipBytes(d => File.WriteAllBytes(Path.Combine(d, "EasyTierClient.exe"), [0x4D, 0x5A, 9, 9]), Path.Combine(_root, "stall-valid"));
            var rawUrl = "https://github.com/0511150/Easytier-With-Extension/releases/download/v3.0.9/EasyTier-with-Extension-win-x64-v3.0.9.zip";
            var mirrorPrefix = "https://mirror.example/";

            var http = new MockHttpHandler();
            http.Routes[mirrorPrefix + rawUrl] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallThenHangStream([0x50, 0x4B]))
            });
            http.Serve(rawUrl, validZip);

            var check = new ClientUpdateCheckResult
            {
                CurrentVersion = "3.0.8",
                LatestVersion = "3.0.9",
                TagName = "v3.0.9",
                HasUpdate = true,
                AssetName = "EasyTier-with-Extension-win-x64-v3.0.9.zip",
                DownloadUrl = rawUrl,
                AssetSizeBytes = validZip.Length,
                ExpectedSha256 = Sha(validZip),
                PackageRid = "win-x64"
            };

            var staged = await new ClientUpdateService(new HttpClient(http))
                .DownloadAndStageUpdateAsync(check, mirrorPrefix, null, NewDir("stall-install"));
            try
            {
                Assert.True(File.Exists(Path.Combine(staged.ExtractedAppRoot, "EasyTierClient.exe")));
                Assert.Contains(rawUrl, http.Requests);
            }
            finally
            {
                Directory.Delete(staged.StagingRootDirectory, recursive: true);
            }
        }
        finally
        {
            ClientUpdateService.ReadStallTimeout = prevStall;
            MarketplaceService.MirrorRetryDelay = prevDelay;
        }
    }

    [Fact]
    public async Task FetchUpdateManifestAsync_MirrorTimeout_FallsBackToDirect()
    {
        var prevTimeout = ClientUpdateService.ManifestRequestTimeout;
        var prevDelay = MarketplaceService.MirrorRetryDelay;
        ClientUpdateService.ManifestRequestTimeout = TimeSpan.FromMilliseconds(150);
        MarketplaceService.MirrorRetryDelay = TimeSpan.Zero;
        try
        {
            var manifest = new UpdateManifest { Version = "3.0.9" };
            var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJson());
            var manifestUrl = UpdatePackages.ReleaseAssetUrl("v3.0.9", "update.json");
            var mirrorPrefix = "https://mirror.example/";

            var http = new MockHttpHandler();
            http.Serve(ClientUpdateService.UpdatesReleaseApiUrl("v3.0.9"), Encoding.UTF8.GetBytes($$"""
                {"tag_name":"v3.0.9","assets":[{"name":"update.json","browser_download_url":"{{manifestUrl}}","size":{{manifestBytes.Length}},"digest":"sha256:{{Sha(manifestBytes)}}"}]}
                """));
            http.Routes[mirrorPrefix + manifestUrl] = async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            };
            http.Serve(manifestUrl, manifestBytes);

            var parsed = await new ClientUpdateService(new HttpClient(http))
                .FetchUpdateManifestAsync("v3.0.9", mirrorPrefix, CancellationToken.None);

            Assert.Equal("3.0.9", parsed.Version);
            Assert.Contains(mirrorPrefix + manifestUrl, http.Requests);
            Assert.Contains(manifestUrl, http.Requests);
        }
        finally
        {
            ClientUpdateService.ManifestRequestTimeout = prevTimeout;
            MarketplaceService.MirrorRetryDelay = prevDelay;
        }
    }

    [Fact]
    public async Task IncrementalDownload_PartsDownloadConcurrently_AndReport100Percent()
    {
        const string rid = "win-x64";
        string deps = """
            {
              "runtimeTarget": { "name": ".NETCoreApp,Version=v10.0/win-x64" },
              "targets": {
                ".NETCoreApp,Version=v10.0/win-x64": {
                  "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.15": {
                    "runtime": { "System.Private.CoreLib.dll": {} }
                  }
                }
              },
              "libraries": {
                "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.15": { "type": "runtimepack" }
              }
            }
            """;

        void BuildTree(string dir, string app, string rt, string core, string ver)
        {
            Directory.CreateDirectory(Path.Combine(dir, "core"));
            File.WriteAllText(Path.Combine(dir, "EasyTierClient.exe"), "exe " + app);
            File.WriteAllText(Path.Combine(dir, "EasyTierClient.deps.json"), deps);
            File.WriteAllText(Path.Combine(dir, "System.Private.CoreLib.dll"), "rt " + rt);
            File.WriteAllText(Path.Combine(dir, "core", "easytier-core.exe"), "core " + core);
            UpdatePartsBuilder.WriteInstallManifest(dir, rid, ver);
        }

        var install = NewDir("conc-install");
        BuildTree(install, "a1", "r1", "c1", "3.0.8");

        var pubNew = NewDir("conc-new");
        BuildTree(pubNew, "a2", "r2", "c2", "3.0.9");
        var partsDir = NewDir("conc-parts");
        var manifest = UpdatePartsBuilder.Build(pubNew, "", rid, "3.0.9", partsDir, null, null);
        var manifestBytes = File.ReadAllBytes(Path.Combine(partsDir, "update.json"));
        var manifestUrl = UpdatePackages.ReleaseAssetUrl("v3.0.9", "update.json");

        var fullZip = CreateZipBytes(d =>
        {
            foreach (var f in Directory.GetFiles(pubNew, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(pubNew, f);
                var dest = Path.Combine(d, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(f, dest);
            }
        }, Path.Combine(_root, "conc-full"));
        var fullUrl = "https://github.com/0511150/Easytier-With-Extension/releases/download/v3.0.9/EasyTier-with-Extension-win-x64-v3.0.9.zip";

        var http = new MockHttpHandler();
        http.Serve(ClientUpdateService.UpdatesReleaseApiUrl("v3.0.9"), Encoding.UTF8.GetBytes($$"""
            {"tag_name":"v3.0.9","assets":[{"name":"update.json","browser_download_url":"{{manifestUrl}}","size":{{manifestBytes.Length}},"digest":"sha256:{{Sha(manifestBytes)}}"}]}
            """));
        http.Serve(manifestUrl, manifestBytes);
        http.Serve(fullUrl, fullZip);

        // 三个组件请求必须同时到达（至少 2 个并入）才放行，否则死锁超时 -> 直接证明并发下载
        int arrived = 0;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var part in new[] { manifest.Rids[rid].App!, manifest.Rids[rid].Runtime!, manifest.Rids[rid].Core! })
        {
            var body = File.ReadAllBytes(Path.Combine(partsDir, Path.GetFileName(part.Url)));
            http.Routes[part.Url] = async (_, token) =>
            {
                if (Interlocked.Increment(ref arrived) >= 3)
                {
                    barrier.TrySetResult();
                }
                await barrier.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            };
        }

        var check = new ClientUpdateCheckResult
        {
            CurrentVersion = "3.0.8",
            LatestVersion = "3.0.9",
            TagName = "v3.0.9",
            HasUpdate = true,
            AssetName = Path.GetFileName(fullUrl),
            DownloadUrl = fullUrl,
            AssetSizeBytes = fullZip.Length,
            ExpectedSha256 = Sha(fullZip),
            PackageRid = rid
        };

        var reported = new ConcurrentBag<double>();
        var prog = new Progress<double>(p => reported.Add(p));
        var staged = await new ClientUpdateService(new HttpClient(http))
            .DownloadAndStageUpdateAsync(check, null, prog, install);
        try
        {
            Assert.True(staged.Incremental);
            Assert.DoesNotContain(fullUrl, http.Requests);
            Assert.Equal("exe a2", File.ReadAllText(Path.Combine(staged.ExtractedAppRoot, "EasyTierClient.exe")));
            Assert.Equal("rt r2", File.ReadAllText(Path.Combine(staged.ExtractedAppRoot, "System.Private.CoreLib.dll")));
            Assert.Equal("core c2", File.ReadAllText(Path.Combine(staged.ExtractedAppRoot, "core", "easytier-core.exe")));
            Assert.Contains(100.0, reported);
        }
        finally
        {
            Directory.Delete(staged.StagingRootDirectory, recursive: true);
        }
    }

    // ---------------- 3. CoreUpdateService / ClientConfigStore / EasyTierManager / MainWindow ----------------

    [Fact]
    public void CoreUpdateService_ParseReleases_ExtractsSha256Digest()
    {
        const string json = """
            [
              {
                "tag_name": "v2.6.4",
                "prerelease": false,
                "draft": false,
                "assets": [
                  {
                    "name": "easytier-windows-x86_64-v2.6.4.zip",
                    "browser_download_url": "https://github.com/EasyTier/EasyTier/releases/download/v2.6.4/easytier-windows-x86_64-v2.6.4.zip",
                    "size": 123,
                    "digest": "sha256:abcdef0123456789"
                  }
                ]
              }
            ]
            """;
        var releases = CoreUpdateService.ParseReleases(json, "win-x64");
        Assert.Single(releases);
        Assert.Equal("abcdef0123456789", releases[0].ExpectedSha256);
    }

    [Fact]
    public async Task CoreUpdateService_Install_NoSha256_IgnoresMirror_DirectOnly()
    {
        var zipBytes = CreateZipBytes(d =>
        {
            File.WriteAllText(Path.Combine(d, PlatformInfo.CoreExeName), "new-core");
            File.WriteAllText(Path.Combine(d, PlatformInfo.CliExeName), "new-cli");
        }, Path.Combine(_root, "core-nosha"));

        var url = "https://github.com/EasyTier/EasyTier/releases/download/v2.6.4/easytier.zip";
        var mirror = "https://mirror.example/";
        var http = new MockHttpHandler();
        http.Serve(url, zipBytes);

        var coreDir = NewDir("core-nosha-dst");
        var dataDir = NewDir("core-nosha-data");
        var release = new CoreRelease("v2.6.4", false, null, "easytier.zip", url, zipBytes.Length, ExpectedSha256: null);

        await new CoreUpdateService(new HttpClient(http))
            .InstallAsync(release, coreDir, dataDir, mirror, null);

        Assert.DoesNotContain(mirror + url, http.Requests);
        Assert.Contains(url, http.Requests);
        Assert.Equal("new-core", File.ReadAllText(Path.Combine(coreDir, PlatformInfo.CoreExeName)));
    }

    [Fact]
    public async Task CoreUpdateService_Install_WithSha256_MirrorMismatchFallsBackToDirect_AndSnapshotsBundled()
    {
        var prevDelay = MarketplaceService.MirrorRetryDelay;
        MarketplaceService.MirrorRetryDelay = TimeSpan.Zero;
        try
        {
            var zipBytes = CreateZipBytes(d =>
            {
                File.WriteAllText(Path.Combine(d, PlatformInfo.CoreExeName), "v264-core");
                File.WriteAllText(Path.Combine(d, PlatformInfo.CliExeName), "v264-cli");
            }, Path.Combine(_root, "core-withsha"));

            var url = "https://github.com/EasyTier/EasyTier/releases/download/v2.6.4/easytier.zip";
            var mirror = "https://mirror.example/";
            var http = new MockHttpHandler();
            http.Serve(mirror + url, Encoding.UTF8.GetBytes("tampered-payload"));
            http.Serve(url, zipBytes);

            var coreDir = NewDir("core-withsha-dst");
            File.WriteAllText(Path.Combine(coreDir, PlatformInfo.CoreExeName), "bundled-v250-core");
            File.WriteAllText(Path.Combine(coreDir, PlatformInfo.CliExeName), "bundled-v250-cli");
            var dataDir = NewDir("core-withsha-data");

            var release = new CoreRelease("v2.6.4", false, null, "easytier.zip", url, zipBytes.Length, ExpectedSha256: Sha(zipBytes));
            await new CoreUpdateService(new HttpClient(http))
                .InstallAsync(release, coreDir, dataDir, mirror, null, snapshotCurrentAsBundled: true);

            Assert.Contains(mirror + url, http.Requests);
            Assert.Contains(url, http.Requests);
            Assert.Equal("v264-core", File.ReadAllText(Path.Combine(coreDir, PlatformInfo.CoreExeName)));

            var bundledExe = Path.Combine(CoreUpdateService.BundledBackupDirectory(dataDir), PlatformInfo.CoreExeName);
            Assert.True(File.Exists(bundledExe));
            Assert.Equal("bundled-v250-core", File.ReadAllText(bundledExe));
        }
        finally
        {
            MarketplaceService.MirrorRetryDelay = prevDelay;
        }
    }

    [Fact]
    public void CoreUpdateService_RestoreFromCache_AndRestoreBundled_BehaveCorrectly()
    {
        if (!CoreUpdateService.IsSupported) return;

        var dataDir = NewDir("restore-data");
        var coreDir = NewDir("restore-core");

        // 准备缓存的 v2.6.4
        var cache264 = CoreUpdateService.CacheDirectory(dataDir, "v2.6.4");
        Directory.CreateDirectory(cache264);
        File.WriteAllText(Path.Combine(cache264, PlatformInfo.CoreExeName), "cached-2.6.4");

        // 场景 A：主程序更新带来了随包 2.7.0（非锁定状态），不降级覆盖，刷新 .bundled 并返回 SupersededByBundled
        File.WriteAllText(Path.Combine(coreDir, PlatformInfo.CoreExeName), "bundled-2.7.0");
        var outcomeUnpinned = CoreUpdateService.RestoreFromCache("v2.6.4", coreDir, dataDir, pinned: false, versionReader: _ => "2.7.0");
        Assert.False(outcomeUnpinned.Restored);
        Assert.True(outcomeUnpinned.SupersededByBundled);
        Assert.Equal("bundled-2.7.0", File.ReadAllText(Path.Combine(coreDir, PlatformInfo.CoreExeName)));
        Assert.Equal("bundled-2.7.0", File.ReadAllText(Path.Combine(CoreUpdateService.BundledBackupDirectory(dataDir), PlatformInfo.CoreExeName)));

        // 场景 B：普通重启时 coreDir 仍是缓存的 2.6.4（与缓存同内容），不误清 CoreVersion
        var coreDirRestart = NewDir("restore-restart");
        File.WriteAllText(Path.Combine(coreDirRestart, PlatformInfo.CoreExeName), "cached-2.6.4");
        var outcomeRestart = CoreUpdateService.RestoreFromCache("v2.6.4", coreDirRestart, dataDir, pinned: false, versionReader: _ => "2.6.4");
        Assert.False(outcomeRestart.Restored);
        Assert.False(outcomeRestart.SupersededByBundled);

        // 场景 C：用户手动锁定了 v2.6.4（pinned: true），随包 2.7.0 先备份到 .bundled，再恢复 v2.6.4
        var outcomePinned = CoreUpdateService.RestoreFromCache("v2.6.4", coreDir, dataDir, pinned: true, versionReader: _ => "2.7.0");
        Assert.True(outcomePinned.Restored);
        Assert.False(outcomePinned.SupersededByBundled);
        Assert.Equal("cached-2.6.4", File.ReadAllText(Path.Combine(coreDir, PlatformInfo.CoreExeName)));
        Assert.Equal("bundled-2.7.0", File.ReadAllText(Path.Combine(CoreUpdateService.BundledBackupDirectory(dataDir), PlatformInfo.CoreExeName)));

        // 场景 D：一键恢复随包版本
        Assert.True(CoreUpdateService.RestoreBundled(coreDir, dataDir));
        Assert.Equal("bundled-2.7.0", File.ReadAllText(Path.Combine(coreDir, PlatformInfo.CoreExeName)));
    }

    [Fact]
    public void ClientConfigStore_FixesCaseInsensitivePluginStates_AndNullCollections()
    {
        var dataDir = NewDir("cfg-fix");
        var store = new ClientConfigStore(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "config", "plugins_state.json"), """{"Screen-Share":true}""");
        var states = store.LoadPluginStates();
        Assert.True(states["screen-share"]);

        File.WriteAllText(Path.Combine(dataDir, "config", "client.json"),
            """{"networks":null,"marketplace_sources":null,"core_version":"v2.6.3","core_version_pinned":true}""");
        var cfg = store.Load();
        Assert.NotNull(cfg.Networks);
        Assert.Single(cfg.Networks);
        Assert.NotNull(cfg.MarketplaceSources);
        Assert.Equal("v2.6.3", cfg.CoreVersion);
        Assert.True(cfg.CoreVersionPinned);
    }

    [AvaloniaFact]
    public void ClientTab_CoreVersionPinning_AndRestoreBundledButton()
    {
        if (!CoreUpdateService.IsSupported) return;
        var dir = NewDir("ui-core");
        var baseName = CoreUpdateService.AssetBaseName(PlatformInfo.Rid)!.Replace("easytier-", "");
        var releases = CoreUpdateService.ParseReleases($$"""
            [
              { "tag_name": "v2.6.4", "prerelease": false, "draft": false,
                "assets": [ { "name": "easytier-{{baseName}}-v2.6.4.zip", "browser_download_url": "https://example.invalid/264.zip", "size": 10 } ] },
              { "tag_name": "v2.6.3", "prerelease": false, "draft": false,
                "assets": [ { "name": "easytier-{{baseName}}-v2.6.3.zip", "browser_download_url": "https://example.invalid/263.zip", "size": 10 } ] }
            ]
            """, PlatformInfo.Rid);

        string? current = "2.6.4";
        int restoreCalls = 0;
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 760 };
        main.CoreReleaseLoader = _ => Task.FromResult(releases);
        main.CoreVersionReader = () => current;
        main.CoreInstaller = (r, _) => { current = r.Version; return Task.CompletedTask; };
        main.BundledCoreRestorer = () => { restoreCalls++; current = "2.6.4"; return true; };

        try
        {
            main.Show();
            main.SelectNetworkConfigTab(MainWindow.NetworkTabClient);
            main.NavigateTo("core:quick");
            NetworkAdvancedUiTests.Pump(main);

            void OpenVersions()
            {
                main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.CoreVersionButtonTag))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                NetworkAdvancedUiTests.Pump(main);
                Assert.NotNull(main.CoreVersionsPopup);
            }

            // 初始随主程序：恢复随包按钮不可见
            OpenVersions();
            var restoreBtn = main.CoreVersionsPopup!.Child!.GetLogicalDescendants().OfType<Button>()
                .Single(b => Equals(b.Tag, MainWindow.CoreRestoreBundledButtonTag));
            Assert.False(restoreBtn.IsVisible);

            // 从列表手动选旧版 v2.6.3 -> CoreVersionPinned = true
            main.CoreVersionsPopup.Child!.GetLogicalDescendants().OfType<Button>()
                .Single(b => Equals(b.Tag, MainWindow.CoreVersionRowTagPrefix + "v2.6.3"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }
            var cfg = new ClientConfigStore(dir, AppContext.BaseDirectory).Load();
            Assert.Equal("v2.6.3", cfg.CoreVersion);
            Assert.True(cfg.CoreVersionPinned);

            // 再次打开弹窗：恢复随包按钮可见；点击恢复随包版本
            OpenVersions();
            restoreBtn = main.CoreVersionsPopup!.Child!.GetLogicalDescendants().OfType<Button>()
                .Single(b => Equals(b.Tag, MainWindow.CoreRestoreBundledButtonTag));
            Assert.True(restoreBtn.IsVisible);
            restoreBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }

            Assert.Equal(1, restoreCalls);
            var afterRestore = new ClientConfigStore(dir, AppContext.BaseDirectory).Load();
            Assert.Null(afterRestore.CoreVersion);
            Assert.False(afterRestore.CoreVersionPinned);
        }
        finally
        {
            main.Close();
        }
    }

    [Fact]
    public async Task EasyTierManager_RefreshCoreProcessHost_ExecutesSafely()
    {
        var baseDir = NewDir("mgr-base");
        var dataDir = NewDir("mgr-data");
        Directory.CreateDirectory(Path.Combine(baseDir, "core"));
        await using var mgr = new EasyTierManager(baseDir, NoopChildProcessGuard.Instance, dataRootDirectory: dataDir);
        mgr.RefreshCoreProcessHost();
        Assert.False(string.IsNullOrWhiteSpace(mgr.CoreLaunchDescription));
    }

    private sealed class NoopChildProcessGuard : IChildProcessGuard
    {
        public static readonly NoopChildProcessGuard Instance = new();
        public void AssignProcess(System.Diagnostics.Process process) { }
        public void Dispose() { }
    }

    // ---------------- 4. P0-7: RemoteEasyTier 下载核心 SHA256 校验 ----------------

    [Fact]
    public async Task RemoteCoreRelease_TryGetExpectedSha256_ParsesDigest()
    {
        var http = new MockHttpHandler();
        var tag = "v2.6.4";
        var asset = RemoteCoreRelease.AssetName("x86_64", tag);
        http.Serve($"https://api.github.com/repos/{RemoteCoreRelease.Repo}/releases/tags/{tag}",
            Encoding.UTF8.GetBytes($$"""{"assets":[{"name":"{{asset}}","digest":"sha256:0123456789abcdef"}]}"""));

        var sha = await RemoteCoreRelease.TryGetExpectedSha256Async(
            "x86_64", tag, _ => new HttpClient(http, disposeHandler: false), CancellationToken.None);
        Assert.Equal("0123456789abcdef", sha);
    }

    [Fact]
    public async Task RemoteCoreRelease_Download_WithoutSha256_DoesNotUseGhProxy()
    {
        var http = new MockHttpHandler();
        var cacheDir = NewDir("remote-nosha");
        var url = RemoteCoreRelease.DownloadUrl("x86_64", "v2.6.4");
        // API 无 digest（返回 404），且直连失败 -> 绝不回退 GhProxy
        http.Routes[url] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));

        await Assert.ThrowsAsync<RemoteOperationException>(() =>
            RemoteCoreRelease.DownloadAsync("x86_64", "v2.6.4", cacheDir, null,
                _ => new HttpClient(http, disposeHandler: false), CancellationToken.None));

        Assert.Contains(url, http.Requests);
        Assert.DoesNotContain(RemoteCoreRelease.GhProxy + url, http.Requests);
    }

    [Fact]
    public async Task RemoteCoreRelease_Download_WithSha256_VerifiesCacheAndRejectsTamperedProxy()
    {
        var cacheDir = NewDir("remote-withsha");
        const string tag = "v2.6.4";
        var asset = RemoteCoreRelease.AssetName("x86_64", tag);
        var url = RemoteCoreRelease.DownloadUrl("x86_64", tag);
        var validPayload = Encoding.UTF8.GetBytes("real-easytier-zip-content");
        var validSha = Sha(validPayload);

        // 已有损坏缓存文件
        var cachedPath = Path.Combine(cacheDir, asset);
        File.WriteAllText(cachedPath, "corrupted-old-cache");

        var http = new MockHttpHandler();
        http.Serve($"https://api.github.com/repos/{RemoteCoreRelease.Repo}/releases/tags/{tag}",
            Encoding.UTF8.GetBytes($$"""{"assets":[{"name":"{{asset}}","digest":"sha256:{{validSha}}"}]}"""));
        http.Serve(url, Encoding.UTF8.GetBytes("bad-direct-payload"));
        http.Serve(RemoteCoreRelease.GhProxy + url, validPayload);

        var downloaded = await RemoteCoreRelease.DownloadAsync(
            "x86_64", tag, cacheDir, null, _ => new HttpClient(http, disposeHandler: false), CancellationToken.None);

        Assert.Equal(cachedPath, downloaded);
        Assert.Equal(validPayload, File.ReadAllBytes(downloaded));
        Assert.False(File.Exists(cachedPath + ".part"));

        // 若直连与代理 SHA256 均不匹配，则拒绝保存并抛 RemoteOperationException
        var cacheDir2 = NewDir("remote-bothbad");
        var httpBad = new MockHttpHandler();
        httpBad.Serve($"https://api.github.com/repos/{RemoteCoreRelease.Repo}/releases/tags/{tag}",
            Encoding.UTF8.GetBytes($$"""{"assets":[{"name":"{{asset}}","digest":"sha256:{{validSha}}"}]}"""));
        httpBad.Serve(url, Encoding.UTF8.GetBytes("evil1"));
        httpBad.Serve(RemoteCoreRelease.GhProxy + url, Encoding.UTF8.GetBytes("evil2"));

        await Assert.ThrowsAsync<RemoteOperationException>(() =>
            RemoteCoreRelease.DownloadAsync("x86_64", tag, cacheDir2, null,
                _ => new HttpClient(httpBad, disposeHandler: false), CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(cacheDir2, asset)));
        Assert.False(File.Exists(Path.Combine(cacheDir2, asset + ".part")));
    }
}
