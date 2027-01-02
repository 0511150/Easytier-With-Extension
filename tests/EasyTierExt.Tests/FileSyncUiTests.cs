using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Localization;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using FileSyncPlugin;
using FileSyncPlugin.Engine;
using Xunit;

namespace EasyTierExt.Tests;

[Collection(EnglishUiCollection.Name)]
public sealed class FileSyncUiTests : IDisposable
{
    public void Dispose() => Lang.Set(Lang.Zh);

    private static string? ShotDir => AvaloniaTestApp.ShotDirectory;

    private static FileSyncUiModel CreateModel(
        bool empty = false,
        string activeView = FileSyncUi.ViewTasks,
        ActiveSyncOverlay overlay = ActiveSyncOverlay.None,
        bool includeDraft = false)
    {
        var settings = new SyncSettings
        {
            CurrentLocalFolder = @"C:\Users\Demo\Projects\DesignAssets"
        };
        settings.Normalize();

        var states = new Dictionary<string, SyncTaskRuntimeState>(StringComparer.Ordinal);
        if (!empty)
        {
            var t1 = new SyncProfile
            {
                Id = "t1",
                Name = "DesignAssets ↔ OFFICE-PC",
                LocalFolder = @"C:\Users\Demo\Projects\DesignAssets",
                Target = new SyncTarget { Kind = SyncTargetKind.EasyTierPeer, Id = "et:office", Label = "OFFICE-PC", Host = "10.126.126.5" },
                Direction = SyncDirection.Bidirectional,
                AutoSync = true,
                AutoIntervalSec = 30,
                LastSummary = Lang.Tr("24 文件", "24 files")
            };
            var t2 = new SyncProfile
            {
                Id = "t2",
                Name = "Docs ↔ LAPTOP",
                LocalFolder = @"C:\Users\Demo\Documents\Specs",
                Target = new SyncTarget { Kind = SyncTargetKind.EasyTierPeer, Id = "et:laptop", Label = "LAPTOP", Host = "10.126.126.9" },
                Direction = SyncDirection.Bidirectional,
                LastSummary = Lang.Tr("12 文件", "12 files")
            };
            var t3 = new SyncProfile
            {
                Id = "t3",
                Name = "Photos → BackupDisk",
                LocalFolder = @"D:\Photos",
                Target = new SyncTarget { Kind = SyncTargetKind.LocalFolder, Id = @"local:E:\Backup", Label = "BackupDisk", LocalPath = @"E:\Backup" },
                Direction = SyncDirection.Push,
                LastSummary = Lang.Tr("180 文件", "180 files")
            };
            settings.Profiles = [t1, t2, t3];

            states["t1"] = new SyncTaskRuntimeState
            {
                TaskId = "t1",
                Progress = new SyncProgressSnapshot
                {
                    Running = true,
                    Phase = SyncPhase.Syncing,
                    TransferredBytes = 82L * 1024 * 1024,
                    TotalBytes = 128L * 1024 * 1024,
                    SpeedBytesPerSec = 47.2 * 1024 * 1024
                }
            };
            states["t2"] = new SyncTaskRuntimeState
            {
                TaskId = "t2",
                Progress = new SyncProgressSnapshot { Phase = SyncPhase.Done, ConflictCount = 1 },
                Items =
                [
                    new SyncPlanItem { RelPath = "specs/architecture.md", Action = SyncActionKind.Conflict, Status = SyncItemStatus.Conflict, TotalBytes = 42_500 },
                    new SyncPlanItem { RelPath = "releases/app-v2.zip", Action = SyncActionKind.Upload, Status = SyncItemStatus.Running, TotalBytes = 128L * 1024 * 1024, TransferredBytes = 82L * 1024 * 1024, ResumedBytes = 16L * 1024 * 1024, ActiveChunks = 4, Progress = 64 },
                    new SyncPlanItem { RelPath = "assets/banner.png", Action = SyncActionKind.Download, Status = SyncItemStatus.Pending, TotalBytes = 3_400_000 },
                    new SyncPlanItem { RelPath = "README.md", Action = SyncActionKind.Skip, Status = SyncItemStatus.Skipped, TotalBytes = 5_100 }
                ]
            };
            states["t3"] = new SyncTaskRuntimeState
            {
                TaskId = "t3",
                Progress = new SyncProgressSnapshot { Phase = SyncPhase.Done },
                LastDryRun = false
            };
        }

        var draft = includeDraft ? new TaskDraft
        {
            Mode = "et",
            LocalFolder = @"C:\Users\Demo\Projects\DesignAssets",
            TargetPeerId = "et:office",
            Direction = SyncDirection.Bidirectional,
            AutoSync = false,
            AdvancedExpanded = false
        } : null;

        return new FileSyncUiModel(
            Settings: settings,
            TaskStates: states,
            Peers: [new SyncPeerOption("et:office", "OFFICE-PC", "10.126.126.5"), new SyncPeerOption("et:laptop", "LAPTOP", "10.126.126.9")],
            Logs:
            [
                new SyncLogEntry(DateTimeOffset.Now.AddSeconds(-20), "info", "system", Lang.Tr("同步服务已就绪", "Sync service ready")),
                new SyncLogEntry(DateTimeOffset.Now.AddSeconds(-10), "success", "transfer", Lang.Tr("已同步：assets/banner.png", "Synced: assets/banner.png")),
                new SyncLogEntry(DateTimeOffset.Now.AddSeconds(-4), "warning", "conflict", Lang.Tr("发现冲突：specs/architecture.md", "Conflict: specs/architecture.md"))
            ],
            ActiveView: activeView,
            SelectedTaskId: empty ? null : "t2",
            ChangesFilter: "all",
            ChangesSearch: string.Empty,
            LogsFilter: "all",
            Overlay: overlay,
            Draft: draft,
            CanPickFolder: true,
            CanOpenPath: true,
            HasContainers: true,
            HasOverlay: true,
            HasFill: true,
            HasFileBrowser: true,
            LocalDeviceName: "Gaming",
            LocalPane: new FilePaneState(),
            RemotePane: new FilePaneState(),
            TransferPeerId: "et:office",
            Transfers: [],
            MkdirDraft: null);
    }

    private static FileSyncUiModel CreateTransferModel(
        ActiveSyncOverlay overlay = ActiveSyncOverlay.None,
        string? renamingName = null)
    {
        var settings = new SyncSettings { CurrentLocalFolder = @"D:\Project\Unity\" };
        settings.Normalize();

        long t1 = DateTimeOffset.Now.AddDays(-12).ToUnixTimeMilliseconds();
        long t2 = DateTimeOffset.Now.AddHours(-5).ToUnixTimeMilliseconds();

        var localEntries = new List<FsItemEntry>
        {
            new("land_transformer_demoA", @"D:\Project\Unity\land_transformer_demoA", true, 0, t1),
            new("MillField_Scene", @"D:\Project\Unity\MillField_Scene", true, 0, t1),
            new("TestA", @"D:\Project\Unity\TestA", true, 0, t2),
            new("ValleyView", @"D:\Project\Unity\ValleyView", true, 0, t2)
        };
        if (renamingName is not null)
        {
            localEntries.Add(new(renamingName, $@"D:\Project\Unity\{renamingName}", true, 0, t2));
        }

        var localPane = new FilePaneState
        {
            CurrentPath = @"D:\Project\Unity\",
            ParentPath = @"D:\Project",
            RenamingName = renamingName,
            Roots =
            [
                new FsRootEntry(Lang.Tr("此电脑", "This PC"), string.Empty, "pc"),
                new FsRootEntry("(C:)", @"C:\", "drive"),
                new FsRootEntry("Games (D:)", @"D:\", "drive"),
                new FsRootEntry(Lang.Tr("我的文档", "Documents"), @"C:\Users\Demo\Documents", "document"),
                new FsRootEntry(Lang.Tr("桌面", "Desktop"), @"C:\Users\Demo\Desktop", "desktop"),
                new FsRootEntry(Lang.Tr("图片", "Pictures"), @"C:\Users\Demo\Pictures", "image"),
                new FsRootEntry(Lang.Tr("视频", "Videos"), @"C:\Users\Demo\Videos", "video"),
                new FsRootEntry(Lang.Tr("音乐", "Music"), @"C:\Users\Demo\Music", "audio"),
                new FsRootEntry(Lang.Tr("下载", "Downloads"), @"C:\Users\Demo\Downloads", "download")
            ],
            Entries = localEntries
        };
        localPane.BackHistory.Push(@"D:\Project");
        if (renamingName is null) localPane.SelectedNames.Add("land_transformer_demoA");

        var remotePane = new FilePaneState
        {
            CurrentPath = @"C:\Users\ASUS\Desktop",
            ParentPath = @"C:\Users\ASUS",
            Roots =
            [
                new FsRootEntry(Lang.Tr("此电脑", "This PC"), string.Empty, "pc"),
                new FsRootEntry("(C:)", @"C:\", "drive"),
                new FsRootEntry(Lang.Tr("桌面", "Desktop"), @"C:\Users\ASUS\Desktop", "desktop")
            ],
            Entries =
            [
                new FsItemEntry("CC Switch", @"C:\Users\ASUS\Desktop\CC Switch", true, 0, t1),
                new FsItemEntry("desktop.ini", @"C:\Users\ASUS\Desktop\desktop.ini", false, 1024, t1),
                new FsItemEntry("Easytier-Ext", @"C:\Users\ASUS\Desktop\Easytier-Ext", true, 0, t2),
                new FsItemEntry("emcp", @"C:\Users\ASUS\Desktop\emcp", true, 0, t2),
                new FsItemEntry("Epic Games", @"C:\Users\ASUS\Desktop\Epic Games", true, 0, t2),
                new FsItemEntry("land_transformer_demoA", @"C:\Users\ASUS\Desktop\land_transformer_demoA", true, 0, t2)
            ]
        };

        var transfers = new List<DirectTransferSnapshot>
        {
            new("j1", DirectTransferDirection.Upload, "et:office", "Mac_Killer", "land_transformer_demoA", true,
                @"D:\Project\Unity\land_transformer_demoA", @"C:\Users\ASUS\Desktop", @"C:\Users\ASUS\Desktop\land_transformer_demoA",
                DirectTransferStatus.Running, 6_796_785_664L, 4_349_942_824L, 42, 27, 48.5 * 1024 * 1024, null),
            new("j2", DirectTransferDirection.Upload, "et:office", "Mac_Killer", "geek.exe", false,
                @"D:\Win\geek.exe", @"C:\Users\ASUS\Desktop", @"C:\Users\ASUS\Desktop\geek.exe",
                DirectTransferStatus.Done, 7_580_000L, 7_580_000L, 1, 1, 0, null)
        };

        var mkdirDraft = overlay == ActiveSyncOverlay.NewFolder
            ? new NewFolderDraft { IsRemote = false, ParentPath = @"D:\Project\Unity\", Name = string.Empty }
            : null;

        return new FileSyncUiModel(
            Settings: settings,
            TaskStates: new Dictionary<string, SyncTaskRuntimeState>(),
            Peers: [new SyncPeerOption("et:office", "Mac_Killer", "10.126.126.5"), new SyncPeerOption("et:laptop", "LAPTOP", "10.126.126.9")],
            Logs: [],
            ActiveView: FileSyncUi.ViewTransfer,
            SelectedTaskId: null,
            ChangesFilter: "all",
            ChangesSearch: string.Empty,
            LogsFilter: "all",
            Overlay: overlay,
            Draft: null,
            CanPickFolder: true,
            CanOpenPath: true,
            HasContainers: true,
            HasOverlay: true,
            HasFill: true,
            HasFileBrowser: true,
            LocalDeviceName: "Gaming",
            LocalPane: localPane,
            RemotePane: remotePane,
            TransferPeerId: "et:office",
            Transfers: transfers,
            MkdirDraft: mkdirDraft);
    }

    private static (Window Window, StackPanel Root) RenderShell(FileSyncUiModel model, double width, double height, string? shotName = null)
    {
        var window = new Window { Width = width, Height = height, Background = new SolidColorBrush(Color.Parse("#141416")) };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport) { TitleBarSupported = true };
        var body = renderer.Render("file-sync", "main", FileSyncUi.BuildPage(model), null);

        var shell = new DockPanel();
        var titleBar = new Border
        {
            Height = 46,
            Background = new SolidColorBrush(Color.Parse("#1B1B1E")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2B2B33")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 0)
        };
        var titleRow = new DockPanel { LastChildFill = false };
        var left = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = Lang.Tr("文件同步", "File Sync"),
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Colors.White),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        });
        if (renderer.TitleBarStatus is not null) left.Children.Add(renderer.TitleBarStatus);
        DockPanel.SetDock(left, Dock.Left);
        titleRow.Children.Add(left);
        if (renderer.TitleBarContent is not null)
        {
            renderer.TitleBarContent.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            DockPanel.SetDock(renderer.TitleBarContent, Dock.Right);
            titleRow.Children.Add(renderer.TitleBarContent);
        }
        titleBar.Child = titleRow;
        DockPanel.SetDock(titleBar, Dock.Top);
        shell.Children.Add(titleBar);
        shell.Children.Add(new Border { Padding = new Thickness(18, 14), Child = body });

        var probeRoot = new StackPanel();
        window.Content = shell;
        window.Show();
        for (int i = 0; i < 12; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
        }

        if (shotName is not null && ShotDir is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            window.CaptureRenderedFrame()?.Save(Path.Combine(dir, $"{shotName}.png"));
        }

        return (window, probeRoot);
    }

    private static List<string> CollectVisibleTexts(Window window) =>
        window.GetLogicalDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
            .Select(t => t.Text!)
            .Distinct()
            .ToList();

    [Fact]
    public void BuildPage_V3SchemaRoundTrips_AndHasNoPorts()
    {
        var schema = FileSyncUi.BuildPage(CreateModel(empty: false, activeView: FileSyncUi.ViewTasks));
        string json = JsonSerializer.Serialize(schema);
        var back = JsonSerializer.Deserialize<UiPageSchema>(json)!;

        Assert.DoesNotContain("65000", json);
        Assert.DoesNotContain("39765", json);
        Assert.DoesNotContain("39766", json);
        Assert.Contains(back.Sections, s => s.Id == FileSyncUi.SectionTitle && s.Layout == "title");
        var title = back.Sections.Single(s => s.Id == FileSyncUi.SectionTitle);
        Assert.Contains(title.Items, i => i.Key == FileSyncUi.KeyNavTabs && i.Column == "left");
        Assert.Contains(title.Items, i => i.Key == FileSyncUi.KeyAddTask);
        Assert.DoesNotContain("口令", json);
        Assert.DoesNotContain("并发", json);
        Assert.DoesNotContain("分段大小", json);

        var modalSchema = FileSyncUi.BuildPage(CreateModel(empty: false, activeView: FileSyncUi.ViewTasks, overlay: ActiveSyncOverlay.TaskEditor, includeDraft: true));
        string modalJson = JsonSerializer.Serialize(modalSchema);
        Assert.DoesNotContain("IP 地址", modalJson);
        Assert.DoesNotContain("IP address", modalJson);
        Assert.DoesNotContain("task_direct_host", modalJson);

        var xferSchema = FileSyncUi.BuildPage(CreateTransferModel());
        string xferJson = JsonSerializer.Serialize(xferSchema);
        var xferBack = JsonSerializer.Deserialize<UiPageSchema>(xferJson)!;
        Assert.Contains(xferBack.Sections, s => s.Id == FileSyncUi.SectionTransferPanes);
        Assert.Contains(xferBack.Sections, s => s.Id == FileSyncUi.SectionTransferQueue);
        Assert.DoesNotContain("65000", xferJson);
        Assert.DoesNotContain("39765", xferJson);
        Assert.DoesNotContain("39766", xferJson);
        Assert.DoesNotContain("口令", xferJson);
        Assert.DoesNotContain("并发", xferJson);
        Assert.DoesNotContain("分段大小", xferJson);
        Assert.DoesNotContain("IP 地址", xferJson);
        Assert.DoesNotContain("IP address", xferJson);

        var panesSection = xferBack.Sections.Single(s => s.Id == FileSyncUi.SectionTransferPanes);
        var browsers = panesSection.Items.SelectMany(i => i.Items ?? []).ToList();
        Assert.Contains(browsers, i => i.Key == FileSyncUi.KeyLocalBrowser && i.Type == "file_browser");
        Assert.Contains(browsers, i => i.Key == FileSyncUi.KeyRemoteBrowser && i.Type == "file_browser");
    }

    [AvaloniaFact]
    public void HeadlessUi_CapturesAllV4Screenshots_ZeroPortsZeroPassphraseZeroHyperparams()
    {
        Lang.Set(Lang.Zh);
        var cases = new (string Name, FileSyncUiModel Model, double W, double H)[]
        {
            ("v4-01-empty", CreateModel(empty: true), 1180, 680),
            ("v4-02-tasks", CreateModel(empty: false, activeView: FileSyncUi.ViewTasks), 1180, 680),
            ("v4-03-changes", CreateModel(empty: false, activeView: FileSyncUi.ViewChanges), 1180, 680),
            ("v4-04-task-modal", CreateModel(empty: false, activeView: FileSyncUi.ViewTasks, overlay: ActiveSyncOverlay.TaskEditor, includeDraft: true), 1180, 720),
            ("v4-05-narrow-720", CreateModel(empty: false, activeView: FileSyncUi.ViewTasks), 720, 640),
            ("v7-01-transfer-wide", CreateTransferModel(), 1180, 780),
            ("v7-02-transfer-rename", CreateTransferModel(renamingName: "新建文件夹"), 1180, 780),
            ("v7-03-transfer-narrow", CreateTransferModel(), 760, 780)
        };

        foreach (var (name, model, w, h) in cases)
        {
            var (win, _) = RenderShell(model, w, h, name);
            var texts = CollectVisibleTexts(win);
            Assert.DoesNotContain(texts, t =>
                t.Contains("65000") || t.Contains("39765") || t.Contains("39766") ||
                t.Contains("口令") || t.Contains("并发") || t.Contains("分段大小") ||
                t.Contains("IP 地址") || t.Contains("IP address"));
            win.Close();
        }
    }

    [AvaloniaFact]
    public void HeadlessUi_EnglishMode_ZeroChineseLeftovers()
    {
        Lang.Set(Lang.En);
        static bool HasCjk(string s) => s.Any(c => c is >= '\u4E00' and <= '\u9FFF');
        var models = new[]
        {
            CreateModel(empty: true),
            CreateModel(empty: false, activeView: FileSyncUi.ViewTasks),
            CreateModel(empty: false, activeView: FileSyncUi.ViewChanges),
            CreateModel(empty: false, activeView: FileSyncUi.ViewLogs),
            CreateModel(empty: false, activeView: FileSyncUi.ViewTasks, overlay: ActiveSyncOverlay.TaskEditor, includeDraft: true),
            CreateTransferModel(),
            CreateTransferModel(ActiveSyncOverlay.NewFolder)
        };

        foreach (var model in models)
        {
            var (win, _) = RenderShell(model, 1100, 700);
            var leftovers = CollectVisibleTexts(win).Where(HasCjk).ToList();
            Assert.Empty(leftovers);
            win.Close();
        }
    }

    private sealed class SmokeUiBridge : IHostUiBridge
    {
        public ConcurrentQueue<UiPageSchema> Schemas { get; } = new();
        public IReadOnlyList<string> HostFeatureList => [HostFeatures.PickFiles, HostFeatures.PickFolder, HostFeatures.OpenPath, HostFeatures.Notify, HostFeatures.NotifyActions];
        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) => Schemas.Enqueue(schema);
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());
    }

    [Fact]
    public async Task LiveIpcSmokeTest_V3SchemaOverlaysAndGracefulShutdown()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"et_filesync_ipc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        string dataDir = Path.Combine(temp, "data");
        string pluginDll = Path.Combine(AppContext.BaseDirectory, "FileSync.dll");
        Assert.True(File.Exists(pluginDll));

        var bridge = new SmokeUiBridge();
        var networks = new List<HostNetworkStatus>();
        var guard = new UnixChildProcessGuard(null, registerSignalHandlers: false);
        var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, $"et_fs_{Guid.NewGuid():N}"[..20], temp);
        Process? proc = null;
        try
        {
            pm.StartServer();
            pm.SetInstalledPlugins([new InstalledPluginInfo
            {
                Manifest = new PluginManifest
                {
                    Id = "file-sync",
                    Name = "文件同步",
                    Entry = "FileSync.dll",
                    Runtime = "host-dotnet",
                    Platforms = [.. PluginPlatforms.Official],
                    Menus = [new PluginMenuSpec { Id = "main", Title = "文件同步 - 同步" }]
                },
                DirectoryPath = AppContext.BaseDirectory,
                Enabled = true
            }]);
            pm.RegisterExpectedTokenForExternalClient("file-sync", "smoke-tok");

            string dotnetExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (!File.Exists(dotnetExe)) dotnetExe = "dotnet";
            var psi = new ProcessStartInfo(dotnetExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add(pluginDll);
            psi.ArgumentList.Add("--pipe");
            psi.ArgumentList.Add(pm.PipeFullName);
            psi.ArgumentList.Add("--plugin-id");
            psi.ArgumentList.Add("file-sync");
            psi.ArgumentList.Add("--token");
            psi.ArgumentList.Add("smoke-tok");
            psi.ArgumentList.Add("--data-dir");
            psi.ArgumentList.Add(dataDir);
            proc = Process.Start(psi)!;

            UiPageSchema? initialSchema = null;
            for (int i = 0; i < 60; i++)
            {
                if (bridge.Schemas.TryDequeue(out initialSchema)) break;
                await Task.Delay(100);
            }
            Assert.NotNull(initialSchema);
            Assert.Contains(initialSchema!.Sections, s => s.Id == FileSyncUi.SectionTitle);

            await pm.SendUiActionAsync("file-sync", new EventUiActionParams { MenuId = "main", Key = FileSyncUi.KeyAddTask, Action = "click" });
            UiPageSchema? taskSchema = null;
            for (int i = 0; i < 40; i++)
            {
                if (bridge.Schemas.TryDequeue(out var s) && s.Sections.Any(sec => sec.Id == FileSyncUi.SectionTaskOverlay))
                {
                    taskSchema = s;
                    break;
                }
                await Task.Delay(100);
            }
            Assert.NotNull(taskSchema);

            await pm.DisposeAsync();
            var sw = Stopwatch.StartNew();
            Assert.True(proc.WaitForExit(1500), $"FileSync did not exit within 1500ms ({sw.ElapsedMilliseconds}ms)");
        }
        finally
        {
            if (proc is not null && !proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            proc?.Dispose();
            try { await pm.DisposeAsync(); } catch { }
            await discovery.DisposeAsync();
            guard.Dispose();
            try { Directory.Delete(temp, true); } catch { }
        }
    }
}
