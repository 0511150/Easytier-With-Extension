using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using FileSharePlugin.Engine;
using Xunit;

namespace EasyTierExt.Tests;

public class FileShareLogicTests
{
    private const string DevA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string DevB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string DevC = "cccccccccccccccccccccccccccccccc";

    // ---------------- 文件名与路径安全 ----------------

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"..\..\Windows\win.ini", "win.ini")]
    [InlineData("C:\\x\\y.txt", "y.txt")]
    [InlineData("a<b>:c|d?e*.txt", "a_b__c_d_e_.txt")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    [InlineData("   ", "file")]
    [InlineData(".bashrc", "bashrc")]
    [InlineData("name. . ", "name")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("a\u0001b\u202Ec.txt", "a_b_c.txt")]
    [InlineData("文件 分享.docx", "文件 分享.docx")]
    public void Sanitize_ProducesSingleSafeSegment(string input, string expected)
    {
        Assert.Equal(expected, SafeFileNames.Sanitize(input));
    }

    [Fact]
    public void Sanitize_LongName_IsTruncatedKeepingExtension()
    {
        var name = SafeFileNames.Sanitize(new string('x', 500) + ".zip");
        Assert.True(name.Length <= SafeFileNames.MaxNameLength);
        Assert.EndsWith(".zip", name);
    }

    [Fact]
    public void UniquePath_AddsNumberSuffix_WithoutOverwriting()
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fs-unique"));
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(dir, "a.txt"),
            Path.Combine(dir, "a (1).txt")
        };
        Assert.Equal(Path.Combine(dir, "b.txt"), SafeFileNames.UniquePath(dir, "b.txt", taken.Contains));
        Assert.Equal(Path.Combine(dir, "a (2).txt"), SafeFileNames.UniquePath(dir, "a.txt", taken.Contains));
        taken.Add(Path.Combine(dir, "noext"));
        Assert.Equal(Path.Combine(dir, "noext (1)"), SafeFileNames.UniquePath(dir, "noext", taken.Contains));
    }

    [Fact]
    public void Combine_StaysInsideDirectory()
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fs-combine"));
        Assert.True(SafeFileNames.IsInside(dir, SafeFileNames.Combine(dir, "x.bin")));
        Assert.False(SafeFileNames.IsInside(dir, Path.Combine(dir, "..", "x.bin")));
        Assert.False(SafeFileNames.IsInside(dir, Path.Combine(dir, "sub", "x.bin")));
        Assert.Throws<InvalidOperationException>(() => SafeFileNames.Combine(dir, Path.Combine("..", "escape.bin")));
    }

    [Fact]
    public void PartialDownloadKeepsOriginalDirectoryUntilDiscarded()
    {
        var original = Directory.CreateTempSubdirectory("et-part-");
        try
        {
            var current = Path.Combine(original.FullName, "new");
            string name = SafeFileNames.PartFileName("a.iso", DevA, "f1f1f1f1f1", new string('1', 64));
            var partials = new Dictionary<string, string> { [name] = original.FullName };
            string path = Path.Combine(original.FullName, name);
            File.WriteAllText(path, "part");
            Assert.Equal(original.FullName, SafeFileNames.DownloadDirectoryFor(current, partials, name));
            Assert.Equal(current, SafeFileNames.DownloadDirectoryFor(current, partials, "different.part"));
            File.Delete(path);
            Assert.Equal(current, SafeFileNames.DownloadDirectoryFor(current, partials, name));
        }
        finally { original.Delete(true); }
    }

    [Fact]
    public void PartFileName_IsStablePerVersion()
    {
        string sha1 = new('1', 64), sha2 = new('2', 64);
        var p1 = SafeFileNames.PartFileName("a.iso", DevA, "f1f1f1f1f1", sha1);
        Assert.Equal(p1, SafeFileNames.PartFileName("a.iso", DevA, "f1f1f1f1f1", sha1));
        Assert.NotEqual(p1, SafeFileNames.PartFileName("a.iso", DevA, "f1f1f1f1f1", sha2));
        Assert.NotEqual(p1, SafeFileNames.PartFileName("a.iso", DevB, "f1f1f1f1f1", sha1));
        Assert.StartsWith("a.iso.", p1);
        Assert.EndsWith(".part", p1);
    }

    [Fact]
    public void ParseXdgDownloadDir_HandlesHomeAndDisabledDir()
    {
        Assert.Equal("/home/u/下载", SafeFileNames.ParseXdgDownloadDir(["# c", "XDG_DOWNLOAD_DIR=\"$HOME/下载\""], "/home/u"));
        Assert.Equal("/data/dl", SafeFileNames.ParseXdgDownloadDir(["XDG_DOWNLOAD_DIR=\"/data/dl\""], "/home/u"));
        Assert.Null(SafeFileNames.ParseXdgDownloadDir(["XDG_DOWNLOAD_DIR=\"$HOME/\""], "/home/u"));
        Assert.Null(SafeFileNames.ParseXdgDownloadDir(["XDG_DESKTOP_DIR=\"$HOME/Desktop\""], "/home/u"));
        Assert.Null(SafeFileNames.ParseXdgDownloadDir(["XDG_DOWNLOAD_DIR=\"relative\""], "/home/u"));
    }

    // ---------------- 协议编解码 ----------------

    [Fact]
    public async Task Protocol_RoundTrip_AndRejectsBadFrames()
    {
        var msg = new FileMessage
        {
            Type = FileShareProtocol.TypeFiles,
            Files = [new RemoteFileInfo { Id = "0123456789ab", Name = "a.txt", Size = 5, Online = true, Sha256 = new string('a', 64) }]
        };
        using var ms = new MemoryStream(FileShareProtocol.Encode(msg));
        var back = await FileShareProtocol.ReadAsync(ms, FileShareProtocol.MaxResponseFrameBytes, CancellationToken.None);
        Assert.NotNull(back);
        Assert.Equal(FileShareProtocol.TypeFiles, back!.Type);
        Assert.Equal("a.txt", Assert.Single(back.Files!).Name);
        Assert.Null(await FileShareProtocol.ReadAsync(ms, 1024, CancellationToken.None)); // EOF

        var tooBig = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tooBig, FileShareProtocol.MaxRequestFrameBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => FileShareProtocol.ReadAsync(new MemoryStream(tooBig), FileShareProtocol.MaxRequestFrameBytes, CancellationToken.None));

        var truncated = FileShareProtocol.Encode(msg)[..10];
        await Assert.ThrowsAsync<EndOfStreamException>(() => FileShareProtocol.ReadAsync(new MemoryStream(truncated), 1 << 20, CancellationToken.None));

        var garbage = new byte[] { 3, 0, 0, 0, (byte)'{', (byte)'x', (byte)'}' };
        await Assert.ThrowsAsync<InvalidDataException>(() => FileShareProtocol.ReadAsync(new MemoryStream(garbage), 1024, CancellationToken.None));
    }

    [Fact]
    public void Protocol_Validators()
    {
        Assert.True(FileShareProtocol.IsValidDeviceId(DevA));
        Assert.False(FileShareProtocol.IsValidDeviceId("short"));
        Assert.False(FileShareProtocol.IsValidDeviceId("../../../../etc"));
        Assert.True(FileShareProtocol.IsValidSha256(new string('f', 64)));
        Assert.False(FileShareProtocol.IsValidSha256(new string('F', 64)));
        Assert.False(FileShareProtocol.IsValidFileId("../abcdefgh"));
    }

    // ---------------- 分享列表 ----------------

    private sealed class FakeFs
    {
        public readonly Dictionary<string, FileStat> Files = new(StringComparer.OrdinalIgnoreCase);
        public FileStat? Stat(string p) => Files.TryGetValue(p, out var s) ? s : null;
    }

    private static string P(string name) => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fs-fake", name));

    [Fact]
    public void Store_OnlineFollowsOriginalPath_AndNewVersionClearsHash()
    {
        var fs = new FakeFs();
        fs.Files[P("a.bin")] = new FileStat(10, 100);
        var store = new ShareStore(null, fs.Stat);
        var (added, skipped) = store.Add([P("a.bin"), P("missing.bin")], allDevices: false, [DevB]);
        var share = Assert.Single(added);
        Assert.Single(skipped);
        Assert.True(share.Online);

        Assert.True(store.CompleteHash(share.Id, new FileStat(10, 100), new string('a', 64)));
        Assert.Equal(new string('a', 64), store.Get(share.Id)!.Sha256);

        // 移走（或改名、删除）→ 离线；放回原处 → 恢复在线，版本不变则校验值保留
        fs.Files.Remove(P("a.bin"));
        Assert.True(store.Refresh());
        Assert.False(store.Get(share.Id)!.Online);
        Assert.Null(Assert.Single(store.ListFor(DevB)).Sha256);
        fs.Files[P("a.bin")] = new FileStat(10, 100);
        store.Refresh();
        Assert.True(store.Get(share.Id)!.Online);
        Assert.Equal(new string('a', 64), store.Get(share.Id)!.Sha256);

        // 内容变化 → 新版本，校验值清空；旧版本的校验结果不再生效
        fs.Files[P("a.bin")] = new FileStat(12, 200);
        store.Refresh();
        Assert.Null(store.Get(share.Id)!.Sha256);
        Assert.Equal(12, store.Get(share.Id)!.Size);
        Assert.False(store.CompleteHash(share.Id, new FileStat(10, 100), new string('b', 64)));
        Assert.Equal(share.Id, store.NextHashJob()!.Id);
    }

    [Fact]
    public void Store_AudienceMatching_AllIncludesFutureDevices()
    {
        var fs = new FakeFs();
        fs.Files[P("x")] = new FileStat(1, 1);
        fs.Files[P("y")] = new FileStat(1, 1);
        var store = new ShareStore(null, fs.Stat);
        var x = store.Add([P("x")], false, [DevB]).Added[0];
        var y = store.Add([P("y")], true, []).Added[0];

        Assert.Equal(2, store.ListFor(DevB).Count);
        Assert.Equal(y.Id, Assert.Single(store.ListFor(DevC)).Id); // 后来加入的设备也能看到“所有人”
        Assert.Empty(store.ListFor("not a device"));
        Assert.Empty(store.ListFor(null));

        Assert.True(store.SetAudience(x.Id, false, [DevC]));
        Assert.DoesNotContain(store.ListFor(DevB), f => f.Id == x.Id);
        Assert.Contains(store.ListFor(DevC), f => f.Id == x.Id);

        // 同一路径再次添加只更新分享对象
        var again = store.Add([P("x")], true, []).Added;
        Assert.Equal(x.Id, Assert.Single(again).Id);
        Assert.Equal(2, store.Snapshot().Count);
        Assert.True(store.Get(x.Id)!.AllDevices);

        Assert.True(store.Remove(x.Id));
        Assert.Null(store.Get(x.Id));
    }

    [Fact]
    public void Store_CheckDownload_ErrorsDoNotRevealOtherShares()
    {
        var fs = new FakeFs();
        fs.Files[P("d")] = new FileStat(100, 5);
        var store = new ShareStore(null, fs.Stat);
        var s = store.Add([P("d")], false, [DevB]).Added[0];
        string sha = new('c', 64);

        Assert.Equal(FileShareProtocol.ErrorNotReady, store.CheckDownload(DevB, s.Id, null, 0).Error);
        store.CompleteHash(s.Id, new FileStat(100, 5), sha);
        Assert.Null(store.CheckDownload(DevB, s.Id, sha, 0).Error);
        Assert.Null(store.CheckDownload(DevB, s.Id, sha, 100).Error);
        Assert.Equal(FileShareProtocol.ErrorRange, store.CheckDownload(DevB, s.Id, sha, 101).Error);
        Assert.Equal(FileShareProtocol.ErrorChanged, store.CheckDownload(DevB, s.Id, new string('d', 64), 0).Error);
        // 未授权设备与不存在的文件返回同一错误
        Assert.Equal(FileShareProtocol.ErrorNotFound, store.CheckDownload(DevC, s.Id, sha, 0).Error);
        Assert.Equal(FileShareProtocol.ErrorNotFound, store.CheckDownload(DevB, "ffffffffffff", sha, 0).Error);

        fs.Files[P("d")] = new FileStat(100, 6);
        Assert.Equal(FileShareProtocol.ErrorChanged, store.CheckDownload(DevB, s.Id, sha, 0).Error);
        fs.Files.Remove(P("d"));
        Assert.Equal(FileShareProtocol.ErrorOffline, store.CheckDownload(DevB, s.Id, null, 0).Error);
    }

    [Fact]
    public void Store_PersistsSharesDevicesAndDownloads()
    {
        var dir = Directory.CreateTempSubdirectory("fs-store-");
        try
        {
            var file = Path.Combine(dir.FullName, "keep.txt");
            File.WriteAllText(file, "hello");
            var json = Path.Combine(dir.FullName, "shares.json");
            var store = new ShareStore(json);
            var s = store.Add([file], false, [DevB]).Added[0];
            store.RememberDevices([(DevB, "laptop"), (DevC, "pc")]);
            store.RecordDownload(s.Id, DevB, "laptop");
            store.RecordDownload(s.Id, DevB, "laptop");
            store.RecordDownload(s.Id, DevC, "pc");

            var reloaded = new ShareStore(json);
            var r = Assert.Single(reloaded.Snapshot());
            Assert.Equal(file, r.Path);
            Assert.True(r.Online);
            Assert.Equal(new[] { DevB }, r.DeviceIds);
            Assert.Equal(new[] { DevC, DevB }, r.Downloads.Select(d => d.DeviceId));
            Assert.Equal("laptop", reloaded.KnownDevices()[DevB]);

            File.Delete(file);
            var offline = new ShareStore(json);
            Assert.False(Assert.Single(offline.Snapshot()).Online); // 重启后仍在列表中，只是离线
        }
        finally
        {
            dir.Delete(true);
        }
    }
}

/// <summary>本机回环端到端：分享端与接收端经 127.0.0.1 分享 → 列出 → 下载 → 校验。</summary>
public sealed class FileShareLoopbackTests : IAsyncLifetime
{
    private const string Sharer = "5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a";
    private const string Allowed = "b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0";
    private const string Stranger = "c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0";
    private const string Latecomer = "d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0";

    private DirectoryInfo _root = null!;
    private string _shareDir = null!;
    private string _downloadDir = null!;
    private ShareStore _store = null!;
    private ShareHasher _hasher = null!;
    private FileShareServer _server = null!;
    private List<PeerAddress> _addr = null!;

    public Task InitializeAsync()
    {
        _root = Directory.CreateTempSubdirectory("fs-e2e-");
        _shareDir = Directory.CreateDirectory(Path.Combine(_root.FullName, "share")).FullName;
        _downloadDir = Path.Combine(_root.FullName, "downloads");
        _store = new ShareStore(Path.Combine(_root.FullName, "shares.json"));
        _hasher = new ShareHasher(_store);
        _store.Changed += _hasher.Kick;
        _server = new FileShareServer(_store, port: 0);
        _server.SetBindAddresses([IPAddress.Loopback]);
        int port = _server.GetBoundPort(IPAddress.Loopback);
        Assert.True(port > 0, _server.LastBindError);
        _addr = [new PeerAddress(IPAddress.Loopback, port, null)];
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        await _hasher.DisposeAsync();
        try { _root.Delete(true); } catch { }
    }

    private string MakeFile(string name, int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        var path = Path.Combine(_shareDir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private async Task<List<RemoteFileInfo>> ListReadyAsync(string device)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var files = await FileShareClient.ListAsync(_addr, device, "peer", CancellationToken.None);
            if (files.All(f => !f.Online || f.Sha256 is not null)) return files;
            Assert.True(DateTime.UtcNow < deadline, "分享端未在 20 秒内算完校验值");
            await Task.Delay(20);
        }
    }

    private Task<string> DownloadAsync(string device, RemoteFileInfo file, Action<DownloadProgress>? progress = null) =>
        FileShareClient.DownloadAsync(_addr, device, "peer-" + device[..4], Sharer, file, _downloadDir, progress, CancellationToken.None);

    [Fact]
    public async Task ShareListDownloadVerify_OnlyAuthorizedDevices()
    {
        var src = MakeFile("大文件.bin", 3 * 1024 * 1024 + 123);
        var share = _store.Add([src], false, [Allowed]).Added[0];

        var files = await ListReadyAsync(Allowed);
        var f = Assert.Single(files);
        Assert.Equal("大文件.bin", f.Name);
        Assert.DoesNotContain(_shareDir, f.Name); // 只给文件名，不暴露路径
        Assert.Equal(new FileInfo(src).Length, f.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(src))), f.Sha256);

        // 未授权设备看不到，也下载不了（即使知道 file_id 和校验值）
        Assert.Empty(await FileShareClient.ListAsync(_addr, Stranger, "x", CancellationToken.None));
        var denied = await Assert.ThrowsAsync<FileShareException>(() => DownloadAsync(Stranger, f));
        Assert.Equal(FileShareProtocol.ErrorNotFound, denied.Code);

        var path = await DownloadAsync(Allowed, f);
        Assert.Equal(Path.Combine(Path.GetFullPath(_downloadDir), "大文件.bin"), path);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_downloadDir, "*.part"));
        Assert.True(await TestWait.UntilAsync(() => _store.Get(share.Id)!.Downloads.Any(d => d.DeviceId == Allowed), TimeSpan.FromSeconds(5)));

        // 再下载一次：重名自动加序号，不覆盖
        var second = await DownloadAsync(Allowed, f);
        Assert.Equal(Path.Combine(Path.GetFullPath(_downloadDir), "大文件 (1).bin"), second);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Resume_FromPartFile()
    {
        var src = MakeFile("resume.dat", 2 * 1024 * 1024, seed: 7);
        _store.Add([src], true, []);
        var f = Assert.Single(await ListReadyAsync(Allowed));

        // 模拟上次下载到一半：.part 里已有前 700000 字节
        Directory.CreateDirectory(_downloadDir);
        var part = Path.Combine(_downloadDir, SafeFileNames.PartFileName("resume.dat", Sharer, f.Id, f.Sha256!));
        var bytes = File.ReadAllBytes(src);
        File.WriteAllBytes(part, bytes[..700_000]);

        long firstReported = -1;
        var path = await DownloadAsync(Allowed, f, p => { if (firstReported < 0) firstReported = p.Received; });
        Assert.Equal(700_000, firstReported);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.False(File.Exists(part));
    }

    [Fact]
    public async Task CorruptPart_FailsVerification_AndIsDeleted()
    {
        var src = MakeFile("c.bin", 500_000, seed: 3);
        _store.Add([src], true, []);
        var f = Assert.Single(await ListReadyAsync(Allowed));
        Directory.CreateDirectory(_downloadDir);
        var part = Path.Combine(_downloadDir, SafeFileNames.PartFileName("c.bin", Sharer, f.Id, f.Sha256!));
        File.WriteAllBytes(part, new byte[1000]); // 与原文件不同的前缀

        var ex = await Assert.ThrowsAsync<FileShareException>(() => DownloadAsync(Allowed, f));
        Assert.Contains("校验失败", ex.Message);
        Assert.False(File.Exists(part));
        Assert.Empty(Directory.GetFiles(_downloadDir));

        // 重新下载即成功
        var path = await DownloadAsync(Allowed, f);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(path));
    }

    [Fact]
    public async Task AllDevices_IncludesLatecomer_AndOfflineAndChangedFilesAreRefused()
    {
        var src = MakeFile("all.txt", 1000);
        var share = _store.Add([src], true, []).Added[0];
        var f = Assert.Single(await ListReadyAsync(Latecomer));
        Assert.True(f.Online);

        // 内容变化 → 旧版本被拒绝，列表给出新校验值
        File.WriteAllBytes(src, new byte[2000]);
        File.SetLastWriteTimeUtc(src, DateTime.UtcNow.AddMinutes(1));
        var changed = await Assert.ThrowsAsync<FileShareException>(() => DownloadAsync(Latecomer, f));
        Assert.Equal(FileShareProtocol.ErrorChanged, changed.Code);
        var updated = Assert.Single(await ListReadyAsync(Latecomer));
        Assert.Equal(2000, updated.Size);
        Assert.NotEqual(f.Sha256, updated.Sha256);

        // 移走 → 离线，不能下载；放回原处 → 自动恢复
        var moved = src + ".moved";
        File.Move(src, moved);
        var offlineEx = await Assert.ThrowsAsync<FileShareException>(() => DownloadAsync(Latecomer, updated));
        Assert.Equal(FileShareProtocol.ErrorOffline, offlineEx.Code);
        Assert.False(Assert.Single(await FileShareClient.ListAsync(_addr, Latecomer, "x", CancellationToken.None)).Online);
        File.Move(moved, src);
        _store.Refresh();
        var back = Assert.Single(await ListReadyAsync(Latecomer));
        Assert.True(back.Online);
        var path = await DownloadAsync(Latecomer, back);
        Assert.Equal(2000, new FileInfo(path).Length);

        // 取消分享后不再列出
        _store.Remove(share.Id);
        Assert.Empty(await FileShareClient.ListAsync(_addr, Latecomer, "x", CancellationToken.None));
    }

    [Fact]
    public async Task MaliciousRemoteName_IsSavedInsideDownloadDirectory()
    {
        // 接收端不信任分享端给的文件名：用伪造的列表项直接下载真实分享的文件
        var src = MakeFile("evil.txt", 100);
        _store.Add([src], true, []);
        var f = Assert.Single(await ListReadyAsync(Allowed));
        f.Name = "../../outside.txt";
        var path = await DownloadAsync(Allowed, f);
        Assert.Equal(Path.Combine(Path.GetFullPath(_downloadDir), "outside.txt"), path);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "outside.txt")));
    }

    [Fact]
    public async Task ParallelRangeDownload_TransfersMultiChunkFile_AndResumesCleanly()
    {
        // 192 KiB 文件，按 16 KiB 分段、4 路并发下载（阈值设为 32 KiB 以便快速测试）
        var src = MakeFile("big.bin", 192 * 1024 + 321);
        byte[] expectedBytes = File.ReadAllBytes(src);
        _store.Add([src], true, []);
        var f = Assert.Single(await ListReadyAsync(Allowed));

        int deliveredCount = 0;
        var deliveredOnce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Delivered += (_, _, _) =>
        {
            Interlocked.Increment(ref deliveredCount);
            deliveredOnce.TrySetResult();
        };

        var progresses = new List<DownloadProgress>();
        var saved = await FileShareClient.DownloadAsync(
            _addr, Allowed, "recv", "sharer-id", f, _downloadDir,
            p => { lock (progresses) progresses.Add(p); },
            parallelStreams: 4, parallelThresholdBytes: 32 * 1024, rangeChunkBytes: 16 * 1024,
            CancellationToken.None);

        Assert.Equal(expectedBytes, File.ReadAllBytes(saved));
        // 客户端收到末段即返回，服务端触发 Delivered 事件可能晚几毫秒
        await deliveredOnce.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref deliveredCount) >= 1);
        Assert.All(progresses, p => Assert.Equal(f.Size, p.Total));
        Assert.Contains(progresses, p => p.Verifying);

        // 预写 40 KiB 连续前缀 .part 后再用多路并发续传，结果同样完整一致
        var resumeDir = Path.Combine(_root.FullName, "resume-parallel");
        Directory.CreateDirectory(resumeDir);
        string partPath = SafeFileNames.Combine(resumeDir, SafeFileNames.PartFileName(SafeFileNames.Sanitize(f.Name), "sharer-id", f.Id, f.Sha256!));
        File.WriteAllBytes(partPath, expectedBytes[..(40 * 1024)]);

        var resumed = await FileShareClient.DownloadAsync(
            _addr, Allowed, "recv", "sharer-id", f, resumeDir, null,
            parallelStreams: 4, parallelThresholdBytes: 32 * 1024, rangeChunkBytes: 16 * 1024,
            CancellationToken.None);

        Assert.Equal(expectedBytes, File.ReadAllBytes(resumed));
    }
}
