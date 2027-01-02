using System.Net;
using System.Security.Cryptography;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.PluginKit;
using FileSyncPlugin;
using FileSyncPlugin.Engine;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class FileSyncEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"et_filesync_test_{Guid.NewGuid():N}");

    public FileSyncEngineTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string NewDir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private static byte[] RandomBytes(int size)
    {
        var buf = new byte[size];
        RandomNumberGenerator.Fill(buf);
        return buf;
    }

    [Fact]
    public void Filter_RespectsIgnoreIncludeAndBuiltIns()
    {
        var f = new SyncFilter("debug/, *.tmp, build/out/", "*.cs, *.md", caseInsensitive: true);
        Assert.False(f.ShouldInclude("debug/a.cs"));
        Assert.False(f.ShouldInclude("sub/debug/b.cs"));
        Assert.False(f.ShouldInclude("test.tmp"));
        Assert.False(f.ShouldInclude("build/out/x.cs"));
        Assert.False(f.ShouldInclude(".filesync_backup/20270101/a.cs"));
        Assert.False(f.ShouldInclude(".filesync_tmp/abc.part"));
        Assert.False(f.ShouldInclude("notes.txt")); // not in include list
        Assert.True(f.ShouldInclude("src/main.cs"));
        Assert.True(f.ShouldInclude("README.md"));
        Assert.True(f.ShouldSkipDirectory("debug"));
        Assert.True(f.ShouldSkipDirectory("nested/debug"));
        Assert.False(f.ShouldSkipDirectory("src"));
    }

    [Fact]
    public void SafeSyncPaths_RejectsTraversalReservedAndNestedFolders()
    {
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.NormalizeRelativePath("../secret.txt"));
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.NormalizeRelativePath("/etc/passwd"));
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.NormalizeRelativePath("C:/Windows/win.ini"));
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.NormalizeRelativePath("CON.txt"));
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.NormalizeRelativePath(".filesync_backup/x"));
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.NormalizeRelativePath("a/./b"));
        Assert.Equal("dir/sub/file.txt", SafeSyncPaths.NormalizeRelativePath(@"dir\sub\file.txt"));

        string a = NewDir("folderA");
        string child = NewDir(Path.Combine("folderA", "child"));
        string b = NewDir("folderB");

        Assert.Throws<ArgumentException>(() => SafeSyncPaths.ValidateFolderPair(a, a));
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.ValidateFolderPair(a, child));
        Assert.Throws<ArgumentException>(() => SafeSyncPaths.ValidateFolderPair(child, a));
        SafeSyncPaths.ValidateFolderPair(a, b); // valid
    }

    [Fact]
    public async Task LocalFolderSync_Bidirectional_DetectsConflictsAndSkipsEqualHash()
    {
        string dirA = NewDir("localA");
        string dirB = NewDir("localB");
        string dataDir = NewDir("data1");

        // 双方内容相同但 mtime 不同 -> 应跳过不报错
        string sameA = Path.Combine(dirA, "same.txt");
        string sameB = Path.Combine(dirB, "same.txt");
        File.WriteAllText(sameA, "hello same content");
        File.WriteAllText(sameB, "hello same content");
        File.SetLastWriteTimeUtc(sameA, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(sameB, DateTime.UtcNow.AddHours(-1));

        // 仅本机 / 仅对方 -> 互相补齐
        File.WriteAllText(Path.Combine(dirA, "onlyA.txt"), "from A");
        File.WriteAllText(Path.Combine(dirB, "onlyB.txt"), "from B");

        // 首次同步且内容不同 -> 哈希冲突
        File.WriteAllText(Path.Combine(dirA, "conflict.txt"), "version A");
        File.WriteAllText(Path.Combine(dirB, "conflict.txt"), "version B");

        var cache = new HashCache(Path.Combine(dataDir, "hash.json"));
        var state = new SyncStateStore(dataDir);
        var logs = new SyncLogStore(dataDir);
        var transfers = new SyncTransferManager();
        var engine = new SyncEngine(cache, state, logs);
        var target = new LocalFolderSyncTarget(dirB, cache, transfers);

        var snap = await engine.SyncAsync(dirA, target, SyncDirection.Bidirectional, false, ConflictPolicy.Report, "", "", 4, 1);

        Assert.Equal(SyncPhase.Done, snap.Phase);
        Assert.Equal(1, snap.ConflictCount);
        Assert.Equal(1, snap.SkippedCount);
        Assert.Equal("from A", File.ReadAllText(Path.Combine(dirB, "onlyA.txt")));
        Assert.Equal("from B", File.ReadAllText(Path.Combine(dirA, "onlyB.txt")));
        // 冲突文件未被覆盖
        Assert.Equal("version A", File.ReadAllText(Path.Combine(dirA, "conflict.txt")));
        Assert.Equal("version B", File.ReadAllText(Path.Combine(dirB, "conflict.txt")));

        // 解决冲突：保留双方
        await engine.ResolveConflictAsync("conflict.txt", ConflictResolution.KeepBoth, 4, 1);
        Assert.Equal("version B", File.ReadAllText(Path.Combine(dirA, "conflict.txt")));
        Assert.Equal("version B", File.ReadAllText(Path.Combine(dirB, "conflict.txt")));
        var conflictCopiesA = Directory.GetFiles(dirA, "conflict.conflict-*.txt");
        var conflictCopiesB = Directory.GetFiles(dirB, "conflict.conflict-*.txt");
        Assert.Single(conflictCopiesA);
        Assert.Single(conflictCopiesB);
        Assert.Equal("version A", File.ReadAllText(conflictCopiesA[0]));

        // 二次同步：单向改动应自动传播（基于基线三方检测）
        File.WriteAllText(Path.Combine(dirA, "same.txt"), "updated on A");
        var snap2 = await engine.SyncAsync(dirA, target, SyncDirection.Bidirectional, false, ConflictPolicy.Report, "", "", 4, 1);
        Assert.Equal(0, snap2.ConflictCount);
        Assert.Equal("updated on A", File.ReadAllText(Path.Combine(dirB, "same.txt")));
    }

    [Fact]
    public async Task LocalFolderSync_OneWayDeleteExtra_CreatesBackupFirst()
    {
        string dirA = NewDir("pushA");
        string dirB = NewDir("pushB");
        string dataDir = NewDir("dataPush");

        File.WriteAllText(Path.Combine(dirA, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(dirB, "extra.txt"), "delete me with backup");

        var cache = new HashCache();
        var engine = new SyncEngine(cache, new SyncStateStore(dataDir), new SyncLogStore(dataDir));
        var target = new LocalFolderSyncTarget(dirB, cache, new SyncTransferManager());

        var snap = await engine.SyncAsync(dirA, target, SyncDirection.Push, deleteExtra: true, ConflictPolicy.Report, "", "", 2, 1);
        Assert.Equal(SyncPhase.Done, snap.Phase);
        Assert.False(File.Exists(Path.Combine(dirB, "extra.txt")));
        Assert.True(File.Exists(Path.Combine(dirB, "keep.txt")));

        string backupRoot = Path.Combine(dirB, SafeSyncPaths.InternalBackupDir);
        Assert.True(Directory.Exists(backupRoot));
        var backedUp = Directory.GetFiles(backupRoot, "extra.txt", SearchOption.AllDirectories);
        Assert.Single(backedUp);
        Assert.Equal("delete me with backup", File.ReadAllText(backedUp[0]));
    }

    [Fact]
    public async Task RemoteSync_Gateway_Auth_ParallelSegmented_And_BidirectionalResume()
    {
        int gwPort = GatewayTestNode.FreePort();
        await using var nodeServer = new GatewayTestNode("127.0.0.2", gwPort, "file-sync");
        await using var nodeClient = new GatewayTestNode("127.0.0.3", gwPort, "file-sync");

        string serverRoot = NewDir("srvRoot");
        string clientRoot = NewDir("cliRoot");
        string srvData = NewDir("srvData");
        string cliData = NewDir("cliData");

        var srvCache = new HashCache(Path.Combine(srvData, "hash.json"));
        var cliCache = new HashCache(Path.Combine(cliData, "hash.json"));
        var srvTransfers = new SyncTransferManager();
        var cliTransfers = new SyncTransferManager();
        var srvLogs = new SyncLogStore(srvData);
        var cliLogs = new SyncLogStore(cliData);

        bool trustPeers = false;

        await using var server = new SyncServer(
            getRootDir: () => serverRoot,
            getDeviceId: () => "server-dev-123456",
            getDeviceName: () => "SRV-NODE",
            isTrustedEasyTierPeer: _ => trustPeers,
            getIgnoreRules: () => "",
            getIncludeRules: () => "",
            srvCache,
            srvTransfers,
            srvLogs);
        await server.StartGatewayAsync(nodeServer.Registrar);

        var gwAddr = new SyncPeerAddress(nodeServer.Address, gwPort, null, SyncProtocol.GatewayService);

        // 1. 非信任网络自动拒绝（无需口令）
        var untrustedTarget = new RemotePeerSyncTarget("SRV", "et:srv", [gwAddr], "client-dev-123456", "CLI-NODE", cliCache, cliTransfers);
        var reqEx = await Assert.ThrowsAsync<SyncException>(() => untrustedTarget.PingAsync(CancellationToken.None));
        Assert.Equal(SyncProtocol.ErrorUntrusted, reqEx.Code);

        // 2. 信任网络免密钥直通 -> 准备 4.5 MiB 文件验证多路分段并行下载 + 断点续传
        trustPeers = true;
        byte[] downPayload = RandomBytes(4 * 1024 * 1024 + 512 * 1024);
        string downFile = Path.Combine(serverRoot, "big_download.bin");
        await File.WriteAllBytesAsync(downFile, downPayload);
        string downSha = await FileHasher.ComputeSha256Async(downFile);
        var downEntry = new FileEntry("big_download.bin", downPayload.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(downFile)).ToUnixTimeMilliseconds(), downSha);

        // 预置前 2 个分段已完成，模拟上次断线后恢复下载
        int chunkSize = 1024 * 1024;
        var preMeta = cliTransfers.InitOrResumeReceive(clientRoot, "big_download.bin", downPayload.Length, downEntry.MtimeMs, downSha, chunkSize);
        await cliTransfers.WriteChunkAsync(clientRoot, preMeta.TransferKey, 0, 0, downPayload.AsMemory(0, chunkSize), FileHasher.ComputeBytesSha256(downPayload.AsSpan(0, chunkSize)));
        await cliTransfers.WriteChunkAsync(clientRoot, preMeta.TransferKey, 1, chunkSize, downPayload.AsMemory(chunkSize, chunkSize), FileHasher.ComputeBytesSha256(downPayload.AsSpan(chunkSize, chunkSize)));
        cliTransfers.FlushSessionMeta(clientRoot, preMeta.TransferKey);

        var okTarget = new RemotePeerSyncTarget("SRV", "et:srv", [gwAddr], "client-dev-123456", "CLI-NODE", cliCache, cliTransfers);
        var (gotDownSha, downResumed) = await okTarget.DownloadFileAsync(downEntry, clientRoot, concurrency: 4, chunkSizeBytes: chunkSize, backupExisting: false, sessionTag: "t1", progress: null, CancellationToken.None);

        Assert.Equal(downSha, gotDownSha);
        Assert.Equal(2L * chunkSize, downResumed); // 确认从第 2 块断点续传！
        Assert.Equal(downSha, await FileHasher.ComputeSha256Async(Path.Combine(clientRoot, "big_download.bin")));

        // 3. 准备 4.2 MiB 文件验证多路分段并行上传 + 断点续传
        byte[] upPayload = RandomBytes(4 * 1024 * 1024 + 200 * 1024);
        string upFile = Path.Combine(clientRoot, "big_upload.bin");
        await File.WriteAllBytesAsync(upFile, upPayload);
        string upSha = await FileHasher.ComputeSha256Async(upFile);
        var upEntry = new FileEntry("big_upload.bin", upPayload.Length, new DateTimeOffset(File.GetLastWriteTimeUtc(upFile)).ToUnixTimeMilliseconds(), upSha);

        // 在服务端预置前 1 个分段已完成，模拟上传断点续传
        var upMeta = srvTransfers.InitOrResumeReceive(serverRoot, "big_upload.bin", upPayload.Length, upEntry.MtimeMs, upSha, chunkSize);
        await srvTransfers.WriteChunkAsync(serverRoot, upMeta.TransferKey, 0, 0, upPayload.AsMemory(0, chunkSize), FileHasher.ComputeBytesSha256(upPayload.AsSpan(0, chunkSize)));
        srvTransfers.FlushSessionMeta(serverRoot, upMeta.TransferKey);

        var (gotUpSha, upResumed) = await okTarget.UploadFileAsync(upEntry, clientRoot, concurrency: 4, chunkSizeBytes: chunkSize, backupExisting: false, sessionTag: "t2", progress: null, CancellationToken.None);
        Assert.Equal(upSha, gotUpSha);
        Assert.Equal(chunkSize, upResumed); // 确认上传断点续传！
        Assert.Equal(upSha, await FileHasher.ComputeSha256Async(Path.Combine(serverRoot, "big_upload.bin")));

        // 4. 端到端 DeleteRemote（先备份）
        string? backup = await okTarget.DeleteFileAsync("big_download.bin", "del1", CancellationToken.None);
        Assert.NotNull(backup);
        Assert.False(File.Exists(Path.Combine(serverRoot, "big_download.bin")));
        Assert.True(File.Exists(backup));

        srvTransfers.DisposeAllHandles();
        cliTransfers.DisposeAllHandles();
    }

    [Fact]
    public async Task GatewayServer_TrustedPeerAllowedWithoutToken_UntrustedRequiresToken()
    {
        int gwPort = GatewayTestNode.FreePort();
        await using var nodeServer = new GatewayTestNode("127.0.0.2", gwPort, "file-sync");
        string srvRoot = NewDir("tSrv");
        string cliRoot = NewDir("tCli");
        var srvCache = new HashCache();
        var cliCache = new HashCache();
        var srvTransfers = new SyncTransferManager();
        var cliTransfers = new SyncTransferManager();

        bool trusted = false;
        await using var server = new SyncServer(
            () => srvRoot, () => "gw-srv-12345678", () => "GW-SRV",
            _ => trusted, () => "", () => "", srvCache, srvTransfers, new SyncLogStore(NewDir("tSrvLog")));
        await server.StartGatewayAsync(nodeServer.Registrar);

        File.WriteAllText(Path.Combine(srvRoot, "doc.txt"), "trusted gateway sync");

        var addr = new SyncPeerAddress(nodeServer.Address, gwPort, null, SyncProtocol.GatewayService);
        var target = new RemotePeerSyncTarget("GW", "et:gw", [addr], "gw-cli-12345678", "GW-CLI", cliCache, cliTransfers);

        // 非信任网络自动拒绝
        var ex = await Assert.ThrowsAsync<SyncException>(() => target.PingAsync(CancellationToken.None));
        Assert.Equal(SyncProtocol.ErrorUntrusted, ex.Code);

        // 完全信任网络免密钥直通并完成自适应拉取
        trusted = true;
        var (name, _, count) = await target.PingAsync(CancellationToken.None);
        Assert.Equal("GW-SRV", name);
        Assert.Equal(1, count);

        var engine = new SyncEngine(cliCache, new SyncStateStore(NewDir("tCliState")), new SyncLogStore(NewDir("tCliLog")));
        var snap = await engine.SyncAsync(cliRoot, target, SyncDirection.Pull, false, ConflictPolicy.Report, "", "");
        Assert.Equal(SyncPhase.Done, snap.Phase);
        Assert.Equal("trusted gateway sync", File.ReadAllText(Path.Combine(cliRoot, "doc.txt")));
        Assert.InRange(SyncEngine.AutoConcurrency, 4, 8);
        Assert.Equal(1024 * 1024, SyncEngine.AutoChunkSizeBytes(8L * 1024 * 1024));
        Assert.Equal(2 * 1024 * 1024, SyncEngine.AutoChunkSizeBytes(64L * 1024 * 1024));
        Assert.Equal(4 * 1024 * 1024, SyncEngine.AutoChunkSizeBytes(256L * 1024 * 1024));
    }

    [Fact]
    public void LocalFileBrowser_ListCreateAndWalk_Works()
    {
        string dir = NewDir("browserRoot");
        string sub = Path.Combine(dir, "alpha_dir");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(Path.Combine(sub, "empty_nested"));
        Directory.CreateDirectory(Path.Combine(dir, SafeSyncPaths.InternalTempDir));
        File.WriteAllText(Path.Combine(dir, "b.txt"), "hello");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "world!");
        File.WriteAllText(Path.Combine(sub, "inside.bin"), "123456");

        var roots = LocalFileBrowser.GetRoots();
        Assert.NotEmpty(roots);
        Assert.All(roots, r => Assert.False(string.IsNullOrWhiteSpace(r.Icon)));
        Assert.Equal("txt", LocalFileBrowser.FormatEntryKind(new FsItemEntry("a.TXT", "", false, 1, 0)));
        Assert.False(string.IsNullOrEmpty(LocalFileBrowser.FormatEntryDate(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));

        var (u1Name, u1Path) = LocalFileBrowser.CreateUniqueFolder(dir, "新建文件夹");
        var (u2Name, u2Path) = LocalFileBrowser.CreateUniqueFolder(dir, "新建文件夹");
        Assert.Equal("新建文件夹", u1Name);
        Assert.Equal("新建文件夹 (2)", u2Name);
        Assert.True(Directory.Exists(u1Path));
        Assert.True(Directory.Exists(u2Path));

        string renamed = LocalFileBrowser.RenameItem(dir, u2Name, "已重命名");
        Assert.True(Directory.Exists(renamed));
        Assert.False(Directory.Exists(u2Path));
        Assert.Throws<ArgumentException>(() => LocalFileBrowser.RenameItem(dir, u1Name, "../bad"));

        LocalFileBrowser.DeleteItem(dir, u1Name);
        LocalFileBrowser.DeleteItem(dir, "已重命名");
        Assert.False(Directory.Exists(u1Path));
        Assert.False(Directory.Exists(renamed));

        var list = LocalFileBrowser.ListDirectory(dir);
        Assert.Equal(3, list.Entries.Count); // excludes .filesync_tmp
        Assert.True(list.Entries[0].IsDir);
        Assert.Equal("alpha_dir", list.Entries[0].Name);
        Assert.Equal("a.txt", list.Entries[1].Name);
        Assert.Equal("b.txt", list.Entries[2].Name);

        string created = LocalFileBrowser.CreateDirectory(dir, "new_folder");
        Assert.True(Directory.Exists(created));
        Assert.Throws<ArgumentException>(() => LocalFileBrowser.CreateDirectory(dir, "../escape"));
        Assert.Throws<ArgumentException>(() => LocalFileBrowser.CreateDirectory(dir, "a/b"));

        var fileWalk = LocalFileBrowser.WalkForTransfer(Path.Combine(dir, "a.txt"));
        Assert.False(fileWalk.IsDir);
        Assert.Single(fileWalk.Files);
        Assert.Equal("a.txt", fileWalk.Files[0].RelPath);

        var dirWalk = LocalFileBrowser.WalkForTransfer(sub);
        Assert.True(dirWalk.IsDir);
        Assert.Single(dirWalk.Files);
        Assert.Equal("inside.bin", dirWalk.Files[0].RelPath);
        Assert.Contains("empty_nested", dirWalk.EmptyDirs);
    }

    [Fact]
    public async Task RemoteDualPaneTransfer_BrowseUploadDownload_OverGateway()
    {
        int gwPort = GatewayTestNode.FreePort();
        await using var nodeServer = new GatewayTestNode("127.0.0.2", gwPort, "file-sync");
        string remoteRoot = NewDir("dpRemote");
        string localRoot = NewDir("dpLocal");
        string uploadSrc = Path.Combine(localRoot, "project_dir");
        Directory.CreateDirectory(Path.Combine(uploadSrc, "sub"));
        Directory.CreateDirectory(Path.Combine(uploadSrc, "empty_dir"));
        byte[] bigData = RandomBytes(3 * 1024 * 1024 + 200 * 1024);
        string bigSrc = Path.Combine(uploadSrc, "sub", "asset.bin");
        await File.WriteAllBytesAsync(bigSrc, bigData);
        string bigSha = await FileHasher.ComputeSha256Async(bigSrc);

        byte[] downData = RandomBytes(2 * 1024 * 1024 + 12345);
        string downSrc = Path.Combine(remoteRoot, "from_remote.dat");
        await File.WriteAllBytesAsync(downSrc, downData);
        string downSha = await FileHasher.ComputeSha256Async(downSrc);

        var srvCache = new HashCache();
        var cliCache = new HashCache();
        var srvTransfers = new SyncTransferManager();
        var cliTransfers = new SyncTransferManager();
        var cliLogs = new SyncLogStore(NewDir("dpLogs"));

        bool trusted = false;
        await using var server = new SyncServer(
            () => remoteRoot, () => "dp-srv-12345678", () => "DP-SRV",
            _ => trusted, () => "", () => "", srvCache, srvTransfers, new SyncLogStore(NewDir("dpSrvLogs")));
        await server.StartGatewayAsync(nodeServer.Registrar);

        var addr = new SyncPeerAddress(nodeServer.Address, gwPort, null, SyncProtocol.GatewayService);
        var client = new RemotePeerSyncTarget("DP-SRV", "et:dp", [addr], "dp-cli-12345678", "DP-CLI", cliCache, cliTransfers);

        // 非信任网络拒绝浏览
        var unEx = await Assert.ThrowsAsync<SyncException>(() => client.FsRootsAsync(CancellationToken.None));
        Assert.Equal(SyncProtocol.ErrorUntrusted, unEx.Code);
        var unListEx = await Assert.ThrowsAsync<SyncException>(() => client.FsListAsync(remoteRoot, CancellationToken.None));
        Assert.Equal(SyncProtocol.ErrorUntrusted, unListEx.Code);

        // 信任网络浏览 + 新建目录 + 扫描
        trusted = true;
        var (defPath, roots) = await client.FsRootsAsync(CancellationToken.None);
        Assert.NotEmpty(roots);
        Assert.False(string.IsNullOrWhiteSpace(defPath));

        var list = await client.FsListAsync(remoteRoot, CancellationToken.None);
        Assert.Contains(list.Entries, e => e.Name == "from_remote.dat" && !e.IsDir);

        string mkdirPath = await client.FsMkdirAsync(remoteRoot, "uploaded_here", CancellationToken.None);
        Assert.True(Directory.Exists(mkdirPath));

        var (uniqName, uniqPath) = await client.FsCreateUniqueFolderAsync(remoteRoot, CancellationToken.None);
        Assert.True(Directory.Exists(uniqPath));
        await client.FsRenameAsync(remoteRoot, uniqName, "renamed_remote", CancellationToken.None);
        Assert.True(Directory.Exists(Path.Combine(remoteRoot, "renamed_remote")));
        await client.FsDeleteAsync(remoteRoot, "renamed_remote", CancellationToken.None);
        Assert.False(Directory.Exists(Path.Combine(remoteRoot, "renamed_remote")));

        var walk = await client.FsWalkAsync(downSrc, CancellationToken.None);
        Assert.False(walk.IsDir);
        Assert.Single(walk.Files);

        // 通过队列执行整文件夹上传 + 单文件下载
        var queue = new FileTransferQueue(cliCache, cliTransfers, cliLogs);
        string upId = queue.Enqueue(
            DirectTransferDirection.Upload, "et:dp", "DP-SRV", [addr], "dp-cli-12345678", "DP-CLI",
            new FsItemEntry("project_dir", uploadSrc, IsDir: true, Size: 0, MtimeMs: 0), mkdirPath);
        string downId = queue.Enqueue(
            DirectTransferDirection.Download, "et:dp", "DP-SRV", [addr], "dp-cli-12345678", "DP-CLI",
            new FsItemEntry("from_remote.dat", downSrc, IsDir: false, Size: downData.Length, MtimeMs: 0), localRoot);

        bool allDone = false;
        for (int i = 0; i < 100; i++)
        {
            var snap = queue.Snapshot();
            if (snap.Count == 2 && snap.All(s => s.Status == DirectTransferStatus.Done))
            {
                allDone = true;
                break;
            }
            Assert.DoesNotContain(snap, s => s.Status == DirectTransferStatus.Failed);
            await Task.Delay(100);
        }
        Assert.True(allDone, "Transfer queue jobs did not finish in time");

        string uploadedAsset = Path.Combine(mkdirPath, "project_dir", "sub", "asset.bin");
        Assert.True(File.Exists(uploadedAsset));
        Assert.Equal(bigSha, await FileHasher.ComputeSha256Async(uploadedAsset));
        Assert.True(Directory.Exists(Path.Combine(mkdirPath, "project_dir", "empty_dir")));
        Assert.False(Directory.Exists(Path.Combine(mkdirPath, "project_dir", SafeSyncPaths.InternalTempDir)));

        string downloadedFile = Path.Combine(localRoot, "from_remote.dat");
        Assert.True(File.Exists(downloadedFile));
        Assert.Equal(downSha, await FileHasher.ComputeSha256Async(downloadedFile));
        Assert.False(Directory.Exists(Path.Combine(localRoot, SafeSyncPaths.InternalTempDir)));

        queue.CancelAllAndWait();
        srvTransfers.DisposeAllHandles();
        cliTransfers.DisposeAllHandles();
    }
}
