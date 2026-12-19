using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using FileSharePlugin;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>文件分享新布局（FileShareUi）、新界面能力的声明与兼容，以及 ui.openPath 的校验与安全规则。</summary>
public sealed class FileShareUiTests
{
    // ---------------- 能力与布局选择 ----------------

    [Fact]
    public void ModernLayout_OnlyWhenHostDeclaresAllFeatures()
    {
        bool All(string _) => true;
        bool None(string _) => false;
        Assert.True(FileShareUi.Supported(All, All));
        Assert.False(FileShareUi.Supported(None, All));
        Assert.False(FileShareUi.Supported(All, None));
        // 缺任何一项界面能力都退回旧布局
        foreach (var missing in new[] { UiFeatures.SectionHeader, UiFeatures.FileList, UiFeatures.DropZone, UiFeatures.PathBar })
        {
            Assert.False(FileShareUi.Supported(f => f != missing, All));
        }
        Assert.False(FileShareUi.Supported(All, f => f != HostFeatures.PickFiles));

        // 旧主程序不返回 ui_features / features：视为都不支持
        var old = JsonSerializer.Deserialize<PluginHelloResult>("""{"host_version":"2.0.0"}""")!;
        Assert.False(FileShareUi.Supported(old.HasUiFeature, old.HasFeature));
        var current = new PluginHelloResult
        {
            UiFeatures = [.. UiFeatures.All],
            Features = [HostFeatures.PickFiles, HostFeatures.PickFolder, HostFeatures.OpenPath]
        };
        Assert.True(FileShareUi.Supported(current.HasUiFeature, current.HasFeature));
    }

    [Fact]
    public void NewSchemaFields_AreOptional_AndRoundTrip()
    {
        // 旧插件的 Schema（没有新字段）照常解析
        var legacy = JsonSerializer.Deserialize<UiPageSchema>("""{"sections":[{"id":"a","title":"t","items":[{"key":"k","type":"button","label":"b"}]}]}""")!;
        Assert.Null(legacy.Sections[0].Icon);
        Assert.Null(legacy.Sections[0].HeaderItems);
        Assert.Null(legacy.Sections[0].Items[0].Menu);

        var page = FileShareUi.BuildPage(Model());
        var json = JsonSerializer.Serialize(page);
        var back = JsonSerializer.Deserialize<UiPageSchema>(json)!;
        // 分享和接收合在一张“文件”卡片里
        // 页面名称与在线网络数在主程序顶栏，页面里不再重复标题行
        Assert.Equal(["files"], back.Sections.Select(s => s.Id));
        Assert.Equal(UiIconNames.Folder, back.Sections[0].Icon);
        Assert.Equal(["pending_badge", "btn_refresh", "btn_download_all", "btn_add"], back.Sections[0].HeaderItems!.Select(i => i.Key));
        Assert.Equal(["drop_zone", "file_list", "path"], back.Sections[0].Items.Select(i => i.Type));
        // 主程序不支持 visibility 时拖放区一直显示
        Assert.Null(back.Sections[0].Items[0].Hidden);
        // 先选文件再选分享对象：拖放区不再有“新分享默认给”
        Assert.Null(back.Sections[0].Items[0].Placeholder);
        Assert.Null(back.Sections[0].Items[0].Menu);
        // 主程序不支持顶栏通知：保留一行提示
        Assert.Equal(["header", "files"], FileShareUi.BuildPage(Model() with { LegacyNotice = true }).Sections.Select(s => s.Id));
        var path = back.Sections[0].Items.Single(i => i.Type == "path");
        Assert.Equal(["change", "open_dir"], path.RowActions!.Select(a => a.Id));
        Assert.Equal(UiItemStyles.Link, path.RowActions![0].Style);
        Assert.Equal(UiIconNames.External, path.RowActions![1].Icon);
    }

    [Fact]
    public void BuildPage_DropZoneHiddenUntilShareButton()
    {
        var closed = FileShareUi.BuildPage(Model() with { CanToggleDrop = true, DropOpen = false });
        var files = closed.Sections.Single(s => s.Id == "files");
        Assert.True(files.Items.Single(i => i.Key == "drop").Hidden);
        Assert.Equal("分享文件", files.HeaderItems!.Single(i => i.Key == "btn_add").Label);

        var open = FileShareUi.BuildPage(Model() with { CanToggleDrop = true, DropOpen = true });
        files = open.Sections.Single(s => s.Id == "files");
        Assert.False(files.Items.Single(i => i.Key == "drop").Hidden);
        // 展开后文字不变，按钮宽度不变
        Assert.Equal("分享文件", files.HeaderItems!.Single(i => i.Key == "btn_add").Label);
    }

    [Fact]
    public void BuildPage_PageFileDrop_OmitsDropZoneAndEnablesWholePageDrop()
    {
        var page = FileShareUi.BuildPage(Model() with { PageFileDrop = true, DropOverlay = true, DropOpen = true });
        Assert.NotNull(page.FileDrop);
        Assert.Equal("drop", page.FileDrop!.Key);
        Assert.Equal("将文件拖到这里", page.FileDrop.Label);
        Assert.DoesNotContain(page.Sections, s => s.Id == FileShareUi.DropPanelId);
        Assert.DoesNotContain(page.Sections.SelectMany(s => s.Items), i => i.Type == "drop_zone");

        // JSON 往返保留 file_drop
        var back = JsonSerializer.Deserialize<UiPageSchema>(JsonSerializer.Serialize(page))!;
        Assert.NotNull(back.FileDrop);
        Assert.Equal("drop", back.FileDrop!.Key);
        Assert.Equal("将文件拖到这里", back.FileDrop.Label);
    }

    [Fact]
    public void BuildPage_TitleBarTools_MovesButtonsToTitleBarAndHidesHeaderAndPlaceholder()
    {
        var page = FileShareUi.BuildPage(Model() with { TitleBarTools = true, DropOverlay = true });
        Assert.Equal(["title_tools", "files"], page.Sections.Select(s => s.Id));
        var title = page.Sections[0];
        Assert.Equal("title", title.Layout);
        Assert.Equal(["pending_chips", "btn_refresh", "btn_download_all", "btn_add"], title.Items.Select(i => i.Key));
        var files = page.Sections[1];
        Assert.Equal(string.Empty, files.Title);
        Assert.Null(files.Icon);
        Assert.Null(files.HeaderItems);
        Assert.Null(files.Items.Single(i => i.Key == "files").Placeholder);
    }

    [Fact]
    public void BuildPage_SettingsAndEditSections_AndNoOpenDirWithoutOpenPath()
    {
        var page = FileShareUi.BuildPage(Model() with { ShowSettings = true, PendingShareCount = 3, EditingName = "a.zip", CanOpenPath = false });
        Assert.Equal(["settings", "edit", "files"], page.Sections.Select(s => s.Id));
        var settings = page.Sections.Single(s => s.Id == "settings");
        Assert.Contains(settings.Items, i => i.Key == "new_devices" && i.Type == "checklist");
        // 添加文件后弹出“分享 3 个文件”，在浮层里选分享对象
        Assert.Equal("分享 3 个文件", settings.Title);
        Assert.Equal("分享", settings.Items.Single(i => i.Key == "btn_settings_done").Label);
        Assert.Equal("segmented", settings.Items.Single(i => i.Key == "new_audience").Type);
        Assert.DoesNotContain(page.Sections[^1].Items.Single(i => i.Type == "path").RowActions!, a => a.Id == "open_dir");

        // “⋯”菜单标出当前的默认对象
        var menu = FileShareUi.SettingsMenu(false).EnumerateArray().ToList();
        Assert.True(menu[2].GetProperty("checked").GetBoolean());
        Assert.False(menu[1].GetProperty("checked").GetBoolean());
    }

    [Theory]
    [InlineData(IncomingState.Ready, "待下载", "download")]
    [InlineData(IncomingState.NewVersion, "有新版本", "download")]
    [InlineData(IncomingState.Partial, "已下载一部分", "download")]
    [InlineData(IncomingState.Running, "下载中 42%", "cancel")]
    [InlineData(IncomingState.Done, "已完成", "open")]
    [InlineData(IncomingState.Failed, "连接中断", "download")]
    [InlineData(IncomingState.Offline, "离线（文件已移动或删除）", null)]
    [InlineData(IncomingState.Preparing, "分享端正在准备", null)]
    public void IncomingRow_StatusAndActions(IncomingState state, string status, string? action)
    {
        string? detail = state switch { IncomingState.Running => "下载中 42%", IncomingState.Failed => "连接中断", _ => null };
        var row = JsonSerializer.SerializeToElement(FileShareUi.IncomingRow("p|f", "项目资料.zip", "128 MB", "DESKTOP-PC", state, detail,
            state == IncomingState.Running ? 42 : null, hasPart: state == IncomingState.Partial, canOpenPath: true));
        Assert.Equal("p|f", row.GetProperty("id").GetString());
        Assert.Equal(UiIconNames.Archive, row.GetProperty("icon").GetString());
        Assert.Equal("128 MB · 来自 DESKTOP-PC", row.GetProperty("subtitle").GetString());
        Assert.Equal(status, row.GetProperty("status").GetProperty("text").GetString());
        var actions = row.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToList();
        if (action is null) Assert.Empty(actions);
        else Assert.Equal(action, Assert.Single(actions));
        double? expectedProgress = state == IncomingState.Running ? 42 : null;
        double? actualProgress = row.GetProperty("progress").ValueKind == JsonValueKind.Number ? row.GetProperty("progress").GetDouble() : null;
        Assert.Equal(expectedProgress, actualProgress);
        Assert.Equal(FileShareUi.IsPending(state), state is IncomingState.Ready or IncomingState.NewVersion or IncomingState.Partial);

        if (state == IncomingState.Partial)
        {
            Assert.Contains(row.GetProperty("menu").EnumerateArray(), m => m.GetProperty("id").GetString() == "discard");
        }
        if (state == IncomingState.Done)
        {
            Assert.Equal("success", row.GetProperty("status").GetProperty("tone").GetString());
            Assert.Equal("outline", row.GetProperty("actions")[0].GetProperty("style").GetString());
        }
    }

    [Fact]
    public void IncomingRow_DoneWithoutOpenPath_HasNoOpenButton_AndQueuedIsIndeterminate()
    {
        var done = JsonSerializer.SerializeToElement(FileShareUi.IncomingRow("k", "a.pdf", "1 MB", "pc", IncomingState.Done, null, null, false, canOpenPath: false));
        Assert.Empty(done.GetProperty("actions").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, done.GetProperty("menu").ValueKind);

        var queued = JsonSerializer.SerializeToElement(FileShareUi.IncomingRow("k", "a.pdf", "1 MB", "pc", IncomingState.Running, "等待中", null, false, true));
        Assert.True(queued.GetProperty("progress").GetDouble() < 0);
    }

    [Fact]
    public void ShareRow_MenuHasEditRevealRemove()
    {
        var row = JsonSerializer.SerializeToElement(FileShareUi.ShareRow("s1", "照片.jpg", "2 MB", "所有人", "LAPTOP", online: true, hashed: true, hashing: false, canOpenPath: true));
        Assert.Equal(UiIconNames.Image, row.GetProperty("icon").GetString());
        Assert.Equal("2 MB · 我分享给 所有人 · 已下载：LAPTOP", row.GetProperty("subtitle").GetString());
        Assert.Equal("在线", row.GetProperty("status").GetProperty("text").GetString());
        var ids = row.GetProperty("menu").EnumerateArray().Select(m => m.TryGetProperty("id", out var id) ? id.GetString() : "-").ToList();
        Assert.Equal(["edit", "reveal", "-", "remove"], ids);

        var offline = JsonSerializer.SerializeToElement(FileShareUi.ShareRow("s1", "a", "1 B", "所有人", null, online: false, hashed: false, hashing: false, canOpenPath: true));
        Assert.Equal("warning", offline.GetProperty("status").GetProperty("tone").GetString());
        Assert.DoesNotContain(offline.GetProperty("menu").EnumerateArray(), m => m.TryGetProperty("id", out var id) && id.GetString() == "reveal");
    }

    [Theory]
    [InlineData("项目资料.zip", UiIconNames.Archive)]
    [InlineData("设计稿.PNG", UiIconNames.Image)]
    [InlineData("说明文档.pdf", UiIconNames.Document)]
    [InlineData("movie.mkv", UiIconNames.Video)]
    [InlineData("song.flac", UiIconNames.Audio)]
    [InlineData("main.cs", UiIconNames.Code)]
    [InlineData("noext", UiIconNames.File)]
    [InlineData(null, UiIconNames.File)]
    public void FileKinds_ByExtension(string? name, string icon) => Assert.Equal(icon, UiFileKinds.ForFileName(name));

    // ---------------- ui.openPath 的安全规则 ----------------

    [Theory]
    [InlineData("report.pdf", true)]
    [InlineData("photo.JPG", true)]
    [InlineData("archive.zip", true)]
    [InlineData("setup.exe", false)]
    [InlineData("SETUP.EXE", false)]
    [InlineData("run.bat", false)]
    [InlineData("script.ps1", false)]
    [InlineData("a.lnk", false)]
    [InlineData("a.url", false)]
    [InlineData("a.msi", false)]
    [InlineData("a.js", false)]
    [InlineData("a.vbs", false)]
    [InlineData("a.hta", false)]
    [InlineData("a.reg", false)]
    [InlineData("a.scr", false)]
    [InlineData("a.jar", false)]
    [InlineData("install.sh", false)]
    [InlineData("app.desktop", false)]
    [InlineData("tool.AppImage", false)]
    [InlineData("disk.dmg", false)]
    [InlineData("a.exe.", false)]
    [InlineData("a.exe .", false)]
    [InlineData("README", false)]
    public void OpenPath_UnsafeTypesAreRevealedInstead(string name, bool safe)
    {
        Assert.Equal(safe, PlatformShell.IsSafeToOpenDirectly(Path.Combine(Path.GetTempPath(), name), unixExecutable: false));
    }

    [Fact]
    public void OpenPath_UnixExecutableBit_AndBundleDirectories()
    {
        Assert.False(PlatformShell.IsSafeToOpenDirectly("/home/me/report.pdf", unixExecutable: true));
        Assert.False(PlatformShell.IsSafeToOpenDirectory("/Applications/Evil.app"));
        Assert.False(PlatformShell.IsSafeToOpenDirectory("/Applications/Evil.app/"));
        Assert.False(PlatformShell.IsSafeToOpenDirectory(@"C:\x\folder.{20D04FE0-3AEA-1069-A2D8-08002B30309D}"));
        Assert.True(PlatformShell.IsSafeToOpenDirectory("/home/me/Downloads"));
        Assert.True(PlatformShell.IsSafeToOpenDirectory(@"C:\Users\me\Downloads\"));
    }

    [Fact]
    public void ValidateOpenPath_RejectsRelativeMissingAndNetworkPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_open_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "a.txt");
            File.WriteAllText(file, "x");
            Assert.Equal(Path.GetFullPath(file), PluginManager.ValidateOpenPath(file));
            Assert.Equal(Path.GetFullPath(dir), PluginManager.ValidateOpenPath(dir));

            Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(null));
            Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(""));
            Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath("a.txt"));
            Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(Path.Combine(dir, "missing.txt")));
            Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(file + "\n"));
            Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(new string('a', UiOpenPathParams.MaxPathLength + 1)));
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(@"\\server\share\a.txt"));
                Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(@"\\?\C:\Windows"));
                Assert.Throws<ArgumentException>(() => PluginManager.ValidateOpenPath(@"\\.\PhysicalDrive0"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------- ui.openPath 的转发 ----------------

    private sealed class OpenBridge(bool supported) : IHostUiBridge
    {
        public ConcurrentQueue<(string MenuId, string Path, bool Reveal)> Requests { get; } = new();

        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());

        public IReadOnlyList<string> HostFeatureList => supported ? [HostFeatures.PickFiles, HostFeatures.PickFolder, HostFeatures.OpenPath] : [];

        public Task<bool> OpenPathAsync(string pluginId, string menuId, string path, bool reveal)
        {
            if (!supported) return Task.FromException<bool>(new NotSupportedException("当前宿主不支持打开文件。"));
            Requests.Enqueue((menuId, path, reveal));
            return Task.FromResult(path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || reveal);
        }
    }

    [Fact]
    public async Task OpenPath_IsValidatedAndForwarded()
    {
        var bridge = new OpenBridge(supported: true);
        var temp = Path.Combine(Path.GetTempPath(), $"et_openpm_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var file = Path.Combine(temp, "doc.pdf");
        var exe = Path.Combine(temp, "tool.exe");
        File.WriteAllText(file, "x");
        File.WriteAllText(exe, "x");
        var guard = new UnixChildProcessGuard(null, registerSignalHandlers: false);
        var networks = new List<HostNetworkStatus>();
        var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, $"et_op_{Guid.NewGuid():N}"[..20], temp);
        pm.StartServer();
        pm.SetInstalledPlugins([new InstalledPluginInfo
        {
            Manifest = new PluginManifest
            {
                Id = "open-plug", Name = "打开", Entry = "Open.exe", Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "main", Title = "打开 - 主页" }]
            },
            DirectoryPath = temp,
            Enabled = true
        }]);
        pm.RegisterExpectedTokenForExternalClient("open-plug", "tok");
        var client = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        var conn = new JsonRpcPipeConnection(client);
        conn.Start(null, (_, _) => Task.CompletedTask);
        try
        {
            var hello = await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "open-plug", Token = "tok" });
            Assert.True(hello!.HasFeature(HostFeatures.OpenPath));
            foreach (var f in new[] { UiFeatures.SectionHeader, UiFeatures.FileList, UiFeatures.DropZone, UiFeatures.PathBar })
            {
                Assert.True(hello.HasUiFeature(f));
            }

            var opened = await conn.SendRequestAsync<UiOpenPathResult>(IpcMethods.UiOpenPath, new UiOpenPathParams { MenuId = "main", Path = file });
            Assert.False(opened!.Revealed);
            var revealed = await conn.SendRequestAsync<UiOpenPathResult>(IpcMethods.UiOpenPath, new UiOpenPathParams { MenuId = "main", Path = exe });
            Assert.True(revealed!.Revealed);
            Assert.True(bridge.Requests.TryDequeue(out var first));
            Assert.Equal(("main", Path.GetFullPath(file), false), first);

            // 未声明的菜单、相对路径、不存在的路径都不转发
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<UiOpenPathResult>(IpcMethods.UiOpenPath, new UiOpenPathParams { MenuId = "other", Path = file }));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<UiOpenPathResult>(IpcMethods.UiOpenPath, new UiOpenPathParams { MenuId = "main", Path = "doc.pdf" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<UiOpenPathResult>(IpcMethods.UiOpenPath, new UiOpenPathParams { MenuId = "main", Path = Path.Combine(temp, "nope.pdf") }));
            Assert.Single(bridge.Requests);
        }
        finally
        {
            await conn.DisposeAsync();
            await client.DisposeAsync();
            await pm.DisposeAsync();
            await discovery.DisposeAsync();
            guard.Dispose();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static FileSharePageModel Model() =>
        new(false, [], [("dev1", "LAPTOP")], false, 0, null, false, [], true, "/home/me/Downloads");
}
