using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using EasyTierExt.App;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class MarketplaceFixes309Tests : IDisposable
{
    private static readonly string CurrentRid = PlatformInfo.Rid;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"et_mkt309_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string DataDir => Path.Combine(_root, "data");
    private string RegistryPath => Path.Combine(_root, "store", "registry.json");

    private static string MakeZip(string dir, string id, string version, string name = "示例插件")
    {
        var src = Path.Combine(dir, $"src_{id}_{version}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(src);
        var manifest = new PluginManifest
        {
            Id = id,
            Name = name,
            Version = version,
            Entry = "Sample.exe",
            Platforms = [.. PluginPlatforms.Official],
            Menus = [new PluginMenuSpec { Id = "home", Title = $"{name} - 主页" }]
        };
        File.WriteAllText(Path.Combine(src, "manifest.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllBytes(Path.Combine(src, PluginPlatforms.ResolveEntryFileName("Sample.exe", PlatformInfo.Rid)), [0x4D, 0x5A]);
        var zip = Path.Combine(dir, $"{id}-{version}-{Guid.NewGuid():N}.zip");
        ZipFile.CreateFromDirectory(src, zip);
        return zip;
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public List<string> Requests { get; } = [];

        public FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return _handler(request, cancellationToken);
        }
    }

    private sealed class BlockingStallStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData("1.0.0-beta.1", "1.0.0", true)]
    [InlineData("2.0.0-beta1", "2.0.0", true)]
    [InlineData("1.0.0", "1.0.0-rc1", false)]
    [InlineData("1.0.0-beta1", "1.0.0-beta2", true)]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10", true)]
    [InlineData("1.0.0-1", "1.0.0-beta", true)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", true)]
    [InlineData("1.0.0+build1", "1.0.0+build2", false)]
    [InlineData("1.0.0-beta.1+exp", "1.0.0+rel", true)]
    public void IsUpdateAvailable_HandlesSemVerPrereleaseCorrectly(string installed, string remote, bool expected)
    {
        Assert.Equal(expected, MarketplaceService.IsUpdateAvailable(installed, remote));
    }

    [Fact]
    public void IsHostVersionSatisfied_ChecksReleaseVersionsReasonably()
    {
        Assert.True(MarketplaceService.IsHostVersionSatisfied("3.0.0", "3.0.0"));
        Assert.True(MarketplaceService.IsHostVersionSatisfied("3.0.0", "3.0.1"));
        Assert.False(MarketplaceService.IsHostVersionSatisfied("3.0.1", "3.0.0"));
    }

    [Fact]
    public async Task InstallFromRegistry_WithoutSha256_BypassesMirrorAndDownloadsDirectly()
    {
        Directory.CreateDirectory(_root);
        var zipPath = MakeZip(_root, "direct-plug", "1.0.0");
        var zipBytes = await File.ReadAllBytesAsync(zipPath);

        const string rawUrl = "https://github.com/test-owner/test-repo/releases/download/v1.0.0/direct-plug.zip";
        const string mirrorPrefix = "https://mirror.example/";
        var handler = new FakeHttpHandler((req, _) =>
        {
            if (req.RequestUri!.ToString() == rawUrl)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var svc = new MarketplaceService(_root, null, CurrentRid, handler);
        var entry = new RegistryPluginEntry
        {
            Id = "direct-plug",
            Name = "示例插件",
            Version = "1.0.0",
            Platforms = [CurrentRid],
            Packages = new Dictionary<string, RegistryPackage>
            {
                [CurrentRid] = new() { DownloadUrl = rawUrl, Sha256 = "" }
            }
        };

        var manifest = await svc.InstallFromRegistryAsync(entry, "https://store.example/registry.json", mirrorPrefix, null);
        Assert.Equal("direct-plug", manifest.Id);
        Assert.Equal([rawUrl], handler.Requests);
    }

    [Fact]
    public async Task InstallFromRegistry_WithSha256_FallsBackToDirectWhenMirrorReturnsCorruptContent()
    {
        Directory.CreateDirectory(_root);
        var zipPath = MakeZip(_root, "mirror-plug", "1.0.0");
        var zipBytes = await File.ReadAllBytesAsync(zipPath);
        var sha = MarketplaceService.ComputeSha256(zipPath);

        const string rawUrl = "https://github.com/test-owner/test-repo/releases/download/v1.0.0/mirror-plug.zip";
        const string mirrorPrefix = "https://mirror.example/";
        const string mirroredUrl = mirrorPrefix + rawUrl;

        var handler = new FakeHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url == mirroredUrl)
            {
                // 镜像返回 HTTP 200 限流页面（哈希不符）
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>rate limited</html>", Encoding.UTF8, "text/html")
                });
            }
            if (url == rawUrl)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var svc = new MarketplaceService(_root, null, CurrentRid, handler);
        var entry = new RegistryPluginEntry
        {
            Id = "mirror-plug",
            Name = "示例插件",
            Version = "1.0.0",
            Platforms = [CurrentRid],
            Packages = new Dictionary<string, RegistryPackage>
            {
                [CurrentRid] = new() { DownloadUrl = rawUrl, Sha256 = sha }
            }
        };

        var manifest = await svc.InstallFromRegistryAsync(entry, "https://store.example/registry.json", mirrorPrefix, null);
        Assert.Equal("mirror-plug", manifest.Id);
        // 脏镜像触发非临时 InvalidDataException，立即跳过二次镜像重试，改走直连一次成功
        Assert.Equal([mirroredUrl, rawUrl], handler.Requests);
    }

    [Fact]
    public async Task InstallFromRegistry_MismatchedManifestId_RejectsWithoutCallingBeforeReplace()
    {
        Directory.CreateDirectory(_root);
        var officialZip = MakeZip(_root, "official-plug", "1.0.0", "官方插件");
        var rogueZip = MakeZip(_root, "rogue-plug", "9.9.9", "冒充插件");
        var rogueSha = MarketplaceService.ComputeSha256(rogueZip);

        var regPath = Path.Combine(_root, "registry.json");
        await File.WriteAllTextAsync(regPath, "{}");

        var svc = new MarketplaceService(_root, null, CurrentRid);
        await svc.InstallFromLocalZipAsync(officialZip);

        var entry = new RegistryPluginEntry
        {
            Id = "official-plug",
            Name = "官方插件",
            Version = "2.0.0",
            Platforms = [CurrentRid],
            Packages = new Dictionary<string, RegistryPackage>
            {
                [CurrentRid] = new() { DownloadUrl = rogueZip, Sha256 = rogueSha }
            }
        };

        bool beforeReplaceCalled = false;
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            svc.InstallFromRegistryAsync(entry, regPath, null, null, beforeReplace: _ =>
            {
                beforeReplaceCalled = true;
                return Task.CompletedTask;
            }));

        Assert.False(beforeReplaceCalled);
        Assert.Contains("rogue-plug", ex.Message);
        Assert.Contains("official-plug", ex.Message);
        var installed = Assert.Single(svc.ScanInstalledPlugins(new Dictionary<string, bool>()));
        Assert.Equal("official-plug", installed.Manifest.Id);
        Assert.Equal("1.0.0", installed.Manifest.Version);
    }

    [Fact]
    public async Task Download_StreamStallTimeout_ThrowsTimeoutException()
    {
        Directory.CreateDirectory(_root);
        var oldTimeout = MarketplaceService.DownloadStallTimeout;
        MarketplaceService.DownloadStallTimeout = TimeSpan.FromMilliseconds(120);
        try
        {
            var handler = new FakeHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingStallStream())
                }));

            var svc = new MarketplaceService(_root, null, CurrentRid, handler);
            var entry = new RegistryPluginEntry
            {
                Id = "stall-plug",
                Name = "卡死插件",
                Version = "1.0.0",
                Platforms = [CurrentRid],
                Packages = new Dictionary<string, RegistryPackage>
                {
                    [CurrentRid] = new() { DownloadUrl = "https://cdn.example.com/stall.zip" }
                }
            };

            await Assert.ThrowsAsync<TimeoutException>(() =>
                svc.InstallFromRegistryAsync(entry, "https://cdn.example.com/registry.json"));
        }
        finally
        {
            MarketplaceService.DownloadStallTimeout = oldTimeout;
        }
    }

    [Fact]
    public async Task StagingDirectory_IsIgnoredAndCleanedByScan_AndSupportsAtomicReplace()
    {
        Directory.CreateDirectory(_root);
        var svc = new MarketplaceService(_root, null, CurrentRid);

        // 在 .staging 下预置残留目录（即使带 manifest.json），ScanInstalledPlugins 不得识别为插件且会清理
        var staleDir = Path.Combine(svc.PluginsRoot, ".staging", "stale-dir");
        Directory.CreateDirectory(staleDir);
        await File.WriteAllTextAsync(Path.Combine(staleDir, "manifest.json"), JsonSerializer.Serialize(new PluginManifest
        {
            Id = "stale-plug",
            Name = "残留",
            Version = "1.0.0",
            Entry = "Sample.exe",
            Platforms = [.. PluginPlatforms.Official],
            Menus = [new PluginMenuSpec { Id = "home", Title = "残留 - 主页" }]
        }));

        Assert.Empty(svc.ScanInstalledPlugins(new Dictionary<string, bool>()));
        Assert.False(Directory.Exists(staleDir));

        var v1 = MakeZip(_root, "stage-plug", "1.0.0");
        var v2 = MakeZip(_root, "stage-plug", "2.0.0");
        await svc.InstallFromLocalZipAsync(v1);
        await svc.InstallFromLocalZipAsync(v2);

        var installed = Assert.Single(svc.ScanInstalledPlugins(new Dictionary<string, bool>()));
        Assert.Equal("2.0.0", installed.Manifest.Version);
        var stagingRoot = Path.Combine(svc.PluginsRoot, ".staging");
        Assert.True(!Directory.Exists(stagingRoot) || Directory.GetDirectories(stagingRoot).Length == 0);
    }

    [Fact]
    public async Task FetchStores_UserCancellation_DoesNotMarkLastLoadFailed()
    {
        Directory.CreateDirectory(_root);
        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var svc = new MarketplaceService(_root, null, CurrentRid, handler);
        var official = new MarketplaceSourceConfig
        {
            Id = "official",
            Name = "官方插件商店",
            Url = "https://store.example/registry.json",
            IsOfficial = true,
            Enabled = true
        };
        var third = new MarketplaceSourceConfig
        {
            Id = "third",
            Name = "Third",
            Url = "https://third.example/registry.json",
            IsOfficial = false,
            Enabled = true
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.FetchOfficialStoreAsync(official, null, cts.Token));
        Assert.False(official.LastLoadFailed);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.FetchThirdPartyStoresAsync([third], null, cts.Token));
        Assert.False(third.LastLoadFailed);
    }

    [AvaloniaFact]
    public async Task MarketUpdatableItems_OfficialAtLatest_BlocksThirdPartyHigherVersion()
    {
        PrepareEnvironment(
            [CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具", "1.0.0")],
            installed: [Manifest("test.alpha", "Alpha 插件", [CurrentRid], "1.0.0"), Manifest("test.tp", "TP 插件", [CurrentRid], "1.0.0")]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            var tpSource = new MarketplaceSourceConfig { Id = "tp1", Name = "ThirdParty", Url = "https://tp.example/registry.json", Enabled = true };
            window.ConfigForTest.MarketplaceSources.Add(tpSource);
            window.SetThirdPartyItemsForTest(
            [
                new SourcedRegistryPlugin
                {
                    Entry = CrossPlatformEntry("test.alpha", "Alpha 第三方劫持", "网络工具", "2.0.0"),
                    SourceId = tpSource.Id,
                    SourceName = tpSource.Name,
                    SourceUrl = tpSource.Url,
                    IsOfficial = false
                },
                new SourcedRegistryPlugin
                {
                    Entry = CrossPlatformEntry("test.tp", "TP 插件", "网络工具", "2.0.0"),
                    SourceId = tpSource.Id,
                    SourceName = tpSource.Name,
                    SourceUrl = tpSource.Url,
                    IsOfficial = false
                }
            ]);

            var updatable = window.MarketUpdatableItems();
            var single = Assert.Single(updatable);
            Assert.Equal("test.tp", single.Entry.Id);
            Assert.DoesNotContain(updatable, i => i.Entry.Id == "test.alpha");
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task VersionHistory_PrereleaseInstalled_ShowsUpdateForRelease()
    {
        var entry = CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具", "2.0.0");
        entry.History =
        [
            new RegistryPluginVersion
            {
                Version = "2.0.0-beta1",
                PublishedAt = "2026-12-01T00:00:00Z",
                Packages = PluginPlatforms.Official.ToDictionary(r => r, r => new RegistryPackage { DownloadUrl = $"a-2.0.0-beta1-{r}.zip" })
            }
        ];
        PrepareEnvironment([entry], installed: [Manifest("test.alpha", "Alpha 插件", [CurrentRid], "2.0.0-beta1")]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            var version = window.ContentHost.GetLogicalDescendants().OfType<TextBlock>().Single(t => Equals(t.Tag, MainWindow.MarketVersionTag));
            window.MarketShowVersions(window.MarketItemsForTest.Single(i => i.Entry.Id == "test.alpha"), window.InstalledForTest("test.alpha"), version);
            Dispatcher.UIThread.RunJobs();

            var popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(window.PluginVersionsPopup);
            var buttons = popup.Child!.GetLogicalDescendants().OfType<Button>().Where(b => Equals(b.Tag, MainWindow.PluginVersionInstallTag)).ToList();
            var btn = Assert.Single(buttons);
            Assert.Equal("更新", btn.Content as string);
            Assert.True(btn.IsEnabled);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task SourceManager_CancelOrRemoveDuringValidation_DoesNotSaveSource()
    {
        PrepareEnvironment([CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具")]);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptTask = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var buf = new byte[1024];
                        _ = await stream.ReadAsync(buf);
                        requestSeen.TrySetResult();
                        await releaseResponse.Task;
                        var body = Encoding.UTF8.GetBytes("{\"schema_version\":3,\"plugins\":[]}");
                        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        try
                        {
                            await stream.WriteAsync(header);
                            await stream.WriteAsync(body);
                            await stream.FlushAsync();
                        }
                        catch { }
                    }
                });
            }
        });

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            Buttons(window.PluginTitleSlot).Single(b => ToolTip.GetTip(b) as string == "来源管理")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(window.SourceManagerPopup);
            var panel = (Control)popup.Child!;

            // 1) 新增来源校验期间点“取消”：即使远端随后返回 200 OK，也不能保存或提示
            Buttons(panel).Single(b => b.Content as string == "+ 添加来源").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var boxes = panel.GetLogicalDescendants().OfType<TextBox>().ToList();
            boxes.Single(t => t.Watermark as string == "如：Community Store").Text = "CanceledStore";
            boxes.Single(t => t.Watermark as string == "https://vendor.github.io/store/registry.json").Text = $"http://127.0.0.1:{port}/registry.json";

            var saveBtn = Buttons(panel).Single(b => b.Content as string == "保存并校验");
            saveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();

            Buttons(panel).Single(b => b.Content as string == "取消").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(saveBtn.IsEnabled);
            Assert.Equal("保存并校验", saveBtn.Content as string);

            releaseResponse.TrySetResult();
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();

            Assert.DoesNotContain(window.ConfigForTest.MarketplaceSources, s => s.Name == "CanceledStore");
            Assert.DoesNotContain(new ClientConfigStore(DataDir).Load().MarketplaceSources, s => s.Name == "CanceledStore");
            Assert.DoesNotContain("插件源已保存", window.Notification.DisplayText);

            // 2) 编辑已有来源校验期间点“移除”：同样放弃保存
            popup.IsOpen = false;
            Dispatcher.UIThread.RunJobs();
            var existing = new MarketplaceSourceConfig { Name = "EditStore", Url = RegistryPath, Enabled = true };
            window.ConfigForTest.MarketplaceSources.Add(existing);

            requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Buttons(window.PluginTitleSlot).Single(b => ToolTip.GetTip(b) as string == "来源管理")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(window.SourceManagerPopup);
            panel = (Control)popup.Child!;

            Buttons(panel).Single(b => b.Content as string == "编辑").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            boxes = panel.GetLogicalDescendants().OfType<TextBox>().ToList();
            boxes.Single(t => t.Watermark as string == "https://vendor.github.io/store/registry.json").Text = $"http://127.0.0.1:{port}/registry2.json";
            Buttons(panel).Single(b => b.Content as string == "保存并校验").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();

            Buttons(panel).Single(b => b.Content as string == "移除").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            releaseResponse.TrySetResult();
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();

            Assert.DoesNotContain(window.ConfigForTest.MarketplaceSources, s => s.Id == existing.Id);
            Assert.DoesNotContain(new ClientConfigStore(DataDir).Load().MarketplaceSources, s => s.Id == existing.Id);
            Assert.DoesNotContain("插件源已保存", window.Notification.DisplayText);
        }
        finally
        {
            releaseResponse.TrySetResult();
            listener.Stop();
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task OfficialTab_LocalOnly_ExcludesThirdPartyPlugins_AndFiltersCategoryAndAuthor()
    {
        var tpManifest = Manifest("tp.plug", "第三方已装插件", [CurrentRid], "1.0.0");
        var localManifest = Manifest("local.only", "纯本地插件", [CurrentRid], "1.0.0");
        localManifest.Category = "媒体";
        localManifest.Author = "LocalMaker";
        localManifest.Tags = ["专用网络"];
        var alpha = CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具");
        alpha.Tags = ["公用网络"];

        PrepareEnvironment(
            [alpha],
            installed: [tpManifest, localManifest]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            var tpSource = new MarketplaceSourceConfig { Id = "tp1", Name = "TP", Url = "https://tp.example/reg.json", Enabled = true };
            window.ConfigForTest.MarketplaceSources.Add(tpSource);
            window.SetThirdPartyItemsForTest(
            [
                new SourcedRegistryPlugin
                {
                    Entry = CrossPlatformEntry("tp.plug", "第三方已装插件", "网络工具"),
                    SourceId = tpSource.Id,
                    SourceName = tpSource.Name,
                    SourceUrl = tpSource.Url
                }
            ]);

            // 重新触发官方页渲染
            var search = window.PluginTitleSlot.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Watermark as string == "搜索插件...");
            search.Text = "LocalMaker";
            Dispatcher.UIThread.RunJobs();
            var texts = Texts(window.ContentHost);
            Assert.Contains("纯本地插件", texts);
            Assert.DoesNotContain("第三方已装插件", texts);

            search.Text = "tp.plug";
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("第三方已装插件", Texts(window.ContentHost));

            // 选定公用网络时，专用网络的纯本地插件应被过滤掉
            search.Text = string.Empty;
            Dispatcher.UIThread.RunJobs();
            var combo = window.PluginTitleSlot.GetLogicalDescendants().OfType<ComboBox>().Single();
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => i.Content as string == "公用网络");
            Dispatcher.UIThread.RunJobs();
            texts = Texts(window.ContentHost);
            Assert.Contains("Alpha 插件", texts);
            Assert.DoesNotContain("纯本地插件", texts);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    private MainWindow CreateWindow(string? marketplaceRid = null) =>
        new(new MainWindowOptions { DataRootDirectory = DataDir, StartBackgroundServices = false, MarketplaceRid = marketplaceRid });

    private static async Task OpenMarketplaceAsync(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.NavigateTo("market:main");
        Dispatcher.UIThread.RunJobs();
        await WaitUntilAsync(
            () => !Texts(window.ContentHost).Contains("正在加载插件列表...") &&
                  Buttons(window.PluginTitleSlot).Any(b => ToolTip.GetTip(b) as string == "刷新" && b.IsEnabled),
            "插件列表加载完成");
    }

    private void PrepareEnvironment(List<RegistryPluginEntry> entries, PluginManifest[]? installed = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RegistryPath)!);
        File.WriteAllText(RegistryPath, JsonSerializer.Serialize(new RegistryIndex
        {
            SchemaVersion = 3,
            StoreName = "测试商店",
            Plugins = entries
        }));

        var store = new ClientConfigStore(DataDir);
        var config = store.Load();
        config.EnsureSourcesNormalized();
        config.MarketplaceSources.First(s => s.IsOfficial).Url = RegistryPath;
        store.Save(config);

        foreach (var manifest in installed ?? Array.Empty<PluginManifest>())
        {
            var dir = Path.Combine(DataDir, "plugins", manifest.Id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest));
            File.WriteAllText(Path.Combine(dir, "Local.exe"), "stub");
        }
    }

    private static RegistryPluginEntry CrossPlatformEntry(string id, string name, string category, string version = "1.0.0") => new()
    {
        Id = id,
        Name = name,
        Version = version,
        Author = "测试作者",
        Description = $"{name} 的说明",
        Category = category,
        Platforms = [.. PluginPlatforms.Official],
        Packages = PluginPlatforms.Official.ToDictionary(rid => rid, rid => new RegistryPackage { DownloadUrl = $"{id}-{rid}.zip" })
    };

    private static PluginManifest Manifest(string id, string name, List<string> platforms, string version = "1.0.0") => new()
    {
        Id = id,
        Name = name,
        Version = version,
        Entry = "Local.exe",
        Platforms = platforms,
        Menus = [new PluginMenuSpec { Id = "main", Title = $"{name} - 主页" }]
    };

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 300; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"等待超时：{what}");
    }

    private static List<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();

    private static List<Button> Buttons(Control root) =>
        root.GetLogicalDescendants().OfType<Button>().ToList();
}
