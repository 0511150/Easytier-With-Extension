using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ClipboardShare.Engine;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Update;
using MouseShare.Engine;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using Xunit;
using MousePairRequest = MouseShare.Engine.PairRequestInfo;

namespace EasyTierExt.Tests;

/// <summary>
/// 安全审查修复的回归测试：插件管道（随机名称、CurrentUserOnly）、帧文件命名、屏幕共享 / 剪贴板共享的读取上限与连接数限制、
/// 观看端 UDP 来源校验、共享鼠标再配对提示、更新包镜像策略、Linux 安装脚本的安装目录检查。
/// </summary>
public class SecurityHardeningTests
{
    // ---------------- 插件管道 ----------------

    [Fact]
    public void HostPipeName_HasRandomSuffixOnUnix_AndIsUnchangedOnWindows()
    {
        Assert.Equal("easytier_ext_ipc_1234", PipeEndpoint.CreateHostPipeName(1234, isWindows: true));
        var a = PipeEndpoint.CreateHostPipeName(1234, isWindows: false);
        var b = PipeEndpoint.CreateHostPipeName(1234, isWindows: false);
        Assert.Matches("^easytier_ext_ipc_1234_[0-9a-f]{12}$", a);
        Assert.NotEqual(a, b);
        // $TMPDIR/CoreFxPipe_<name> 仍在 sun_path 上限（macOS 104 字节）以内：macOS 的 $TMPDIR 约 49 字节
        const string macTmp = "/var/folders/zz/zyxvpxvq6csfxvn_n0000000000000/T/";
        Assert.True(Encoding.UTF8.GetByteCount(macTmp + "CoreFxPipe_" + PipeEndpoint.CreateHostPipeName(99999999, false)) < 104);
    }

    [Fact]
    public void PluginPipeClient_UsesCurrentUserOnly_OnUnixOnly()
    {
        var expected = OperatingSystem.IsWindows()
            ? PipeOptions.Asynchronous
            : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        Assert.Equal(expected, PipeEndpoint.ClientOptions);
    }

    // ---------------- 屏幕共享帧文件 ----------------

    [Fact]
    public void ScreenShareSurfaceFileName_HasRandomPart()
    {
        var a = SharedMemoryViewportPresenter.BuildSurfaceFileName(42, 7);
        var b = SharedMemoryViewportPresenter.BuildSurfaceFileName(42, 7);
        Assert.Matches("^easytier-screenshare-42-7-[0-9a-f]{16}\\.etvp$", a);
        Assert.NotEqual(a, b);
    }

    // ---------------- 屏幕共享：按行读取上限与连接限制 ----------------

    [Fact]
    public async Task BoundedLineReader_SplitsLines_DecodesAcrossBuffers_AndRejectsOverlongLines()
    {
        var reader = new BoundedLineReader(new MemoryStream(Encoding.UTF8.GetBytes("a\r\nab中文中文中文\n\nlast")), 32, bufferSize: 16);
        Assert.Equal("a", await reader.ReadLineAsync());
        Assert.Equal("ab中文中文中文", await reader.ReadLineAsync());
        Assert.Equal(string.Empty, await reader.ReadLineAsync());
        Assert.Equal("last", await reader.ReadLineAsync()); // 最后一行没有换行符
        Assert.Null(await reader.ReadLineAsync());

        // 恰好等于上限（行尾 \r 不计入）
        var exact = new BoundedLineReader(new MemoryStream(Encoding.ASCII.GetBytes(new string('x', 16) + "\r\nnext\n")), 16, bufferSize: 16);
        Assert.Equal(new string('x', 16), await exact.ReadLineAsync());
        Assert.Equal("next", await exact.ReadLineAsync());

        var tooLong = new BoundedLineReader(new MemoryStream(Encoding.ASCII.GetBytes(new string('x', 17) + "\n")), 16, bufferSize: 16);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await tooLong.ReadLineAsync());

        // 对方一直发送不含换行的数据：读到上限即抛出，而不是无限缓存
        var endless = new BoundedLineReader(new EndlessStream(), 64 * 1024);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await endless.ReadLineAsync());
    }

    [Fact]
    public async Task ScreenShareServer_ClosesConnections_ThatNeverSendHello()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0)
        {
            HelloTimeout = TimeSpan.FromMilliseconds(400)
        };
        server.Start(["127.0.0.1"]);
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, server.BoundControlPort!.Value);
        Assert.True(await IsClosedByPeerAsync(idle, TimeSpan.FromSeconds(10)));
        Assert.True(await TestWait.UntilAsync(() => server.ConnectionCount == 0, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, server.ActiveViewerCount);
    }

    [Fact]
    public async Task ScreenShareServer_ClosesConnection_OnOverlongLine()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0)
        {
            HelloTimeout = TimeSpan.FromSeconds(60)
        };
        server.Start(["127.0.0.1"]);
        using var flood = new TcpClient();
        await flood.ConnectAsync(IPAddress.Loopback, server.BoundControlPort!.Value);
        var chunk = Enumerable.Repeat((byte)'x', 32 * 1024).ToArray();
        try
        {
            var stream = flood.GetStream();
            for (int i = 0; i < 8; i++)
            {
                await stream.WriteAsync(chunk);
            }
        }
        catch (IOException)
        {
            // 共享端已断开
        }
        // 远早于 60 秒的 hello 超时就被断开：是行长上限生效
        Assert.True(await IsClosedByPeerAsync(flood, TimeSpan.FromSeconds(10)));
        Assert.True(await TestWait.UntilAsync(() => server.ConnectionCount == 0, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ScreenShareServer_LimitsPendingConnectionsPerIp_UntilHelloArrives()
    {
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0)
        {
            HelloTimeout = TimeSpan.FromSeconds(60)
        };
        server.Start(["127.0.0.1"]);
        int port = server.BoundControlPort!.Value;
        var pending = new List<TcpClient>();
        try
        {
            for (int i = 0; i < ScreenShareProtocol.MaxPendingConnectionsPerIp; i++)
            {
                var c = new TcpClient();
                pending.Add(c);
                await c.ConnectAsync(IPAddress.Loopback, port);
            }
            Assert.True(await TestWait.UntilAsync(() => server.ConnectionCount == ScreenShareProtocol.MaxPendingConnectionsPerIp, TimeSpan.FromSeconds(5)));

            // 同一 IP 再来一条未握手的连接：直接关闭
            using (var extra = new TcpClient())
            {
                await extra.ConnectAsync(IPAddress.Loopback, port);
                Assert.True(await IsClosedByPeerAsync(extra, TimeSpan.FromSeconds(5)));
            }

            // 其中一条发出 hello 成为观众后，不再占用未握手名额
            var stream = pending[0].GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"viewer_name\":\"t\",\"udp_port\":49990,\"proto\":2}\n"));
            var reader = new BoundedLineReader(stream, ScreenShareProtocol.MaxSharerMessageBytes);
            var welcome = await reader.ReadLineAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("\"welcome\"", welcome);
            Assert.True(await TestWait.UntilAsync(() => server.ActiveViewerCount == 1, TimeSpan.FromSeconds(5)));

            using var next = new TcpClient();
            await next.ConnectAsync(IPAddress.Loopback, port);
            Assert.False(await IsClosedByPeerAsync(next, TimeSpan.FromMilliseconds(800)));
        }
        finally
        {
            foreach (var c in pending)
            {
                c.Dispose();
            }
        }
    }

    // ---------------- 屏幕共享观看端：UDP 来源 ----------------

    [Fact]
    public void ScreenShareViewer_AcceptsMediaOnlyFromSharerAddress()
    {
        var sharer = IPAddress.Parse("10.144.0.2");
        Assert.True(ScreenShareClient.IsFromSharer(new IPEndPoint(IPAddress.Parse("10.144.0.2"), 39601), sharer));
        Assert.True(ScreenShareClient.IsFromSharer(new IPEndPoint(IPAddress.Parse("::ffff:10.144.0.2"), 5000), sharer));
        Assert.False(ScreenShareClient.IsFromSharer(new IPEndPoint(IPAddress.Parse("10.144.0.3"), 39601), sharer));
        Assert.False(ScreenShareClient.IsFromSharer(null, sharer));
    }

    // ---------------- 剪贴板共享：鉴权前的帧与连接 ----------------

    [Fact]
    public async Task ClipProtocol_DoesNotAllocateDeclaredLength_AndLimitsHandshakeFrames()
    {
        // 只发一个声明 40 MB 的长度头再加几个字节：不会按声明的长度预先分配
        var truncated = new MemoryStream();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 40 * 1024 * 1024);
        truncated.Write(header);
        truncated.Write(new byte[10]);
        truncated.Position = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        await Assert.ThrowsAsync<EndOfStreamException>(() => ClipProtocol.ReadAsync(truncated, CancellationToken.None));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 4 * 1024 * 1024, $"分配了 {allocated} 字节");

        // 握手阶段的帧上限
        var big = new MemoryStream();
        BinaryPrimitives.WriteInt32LittleEndian(header, ClipProtocol.MaxHandshakeFrameBytes + 1);
        big.Write(header);
        big.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => ClipProtocol.ReadAsync(big, ClipProtocol.MaxHandshakeFrameBytes, CancellationToken.None));

        // 大于初始分配的正常帧照常往返
        var text = new string('剪', 600_000);
        var roundTrip = new MemoryStream();
        await ClipProtocol.WriteAsync(roundTrip, new ClipMessage
        {
            Type = ClipProtocol.TypeClip,
            Clip = new ClipPayload { Id = "id1", Kind = ClipProtocol.KindText, Text = text, Time = 1 }
        }, CancellationToken.None);
        roundTrip.Position = 0;
        var read = await ClipProtocol.ReadAsync(roundTrip, CancellationToken.None);
        Assert.Equal(text, read!.Clip!.Text);
    }

    [Fact]
    public async Task ClipSyncNode_LimitsUnauthenticatedInboundConnectionsPerIp()
    {
        await using var node = new ClipSyncNode(Guid.NewGuid().ToString("N"), () => "node", new PairingStore(null),
            new ClipHistory(TimeSpan.FromHours(1)), (_, _) => Task.FromResult(false), port: 0);
        node.SetBindAddresses([IPAddress.Loopback]);
        int port = node.GetBoundPort(IPAddress.Loopback);
        Assert.True(port > 0, node.LastBindError);

        var pending = new List<TcpClient>();
        try
        {
            for (int i = 0; i < ClipProtocol.MaxPendingInboundPerIp; i++)
            {
                var c = new TcpClient();
                pending.Add(c);
                await c.ConnectAsync(IPAddress.Loopback, port);
                // 每条连接先收到 challenge，之后不发 hello，停在握手阶段
                var challenge = await ClipProtocol.ReadAsync(c.GetStream(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(ClipProtocol.TypeChallenge, challenge!.Type);
            }
            Assert.Equal(ClipProtocol.MaxPendingInboundPerIp, node.PendingInboundCount);

            using var extra = new TcpClient();
            await extra.ConnectAsync(IPAddress.Loopback, port);
            Assert.True(await IsClosedByPeerAsync(extra, TimeSpan.FromSeconds(5)));
        }
        finally
        {
            foreach (var c in pending)
            {
                c.Dispose();
            }
        }
        Assert.True(await TestWait.UntilAsync(() => node.PendingInboundCount == 0, TimeSpan.FromSeconds(5)));
    }

    // ---------------- 共享鼠标：再配对 ----------------

    [Fact]
    public void MouseShareName_IsSanitizedAndTruncated()
    {
        Assert.Equal("Alice-PC", PeerHub.SanitizeName(" Alice‮-PC\u0007\n ", "fallback"));
        Assert.Equal("fallback", PeerHub.SanitizeName("\u0001‎ ", "fallback"));
        Assert.Equal("fallback", PeerHub.SanitizeName(null, "fallback"));
        var longName = PeerHub.SanitizeName(new string('长', 63) + "😀" + new string('x', 100), "f");
        Assert.True(longName.Length <= PeerHub.MaxNameLength);
        Assert.False(char.IsHighSurrogate(longName[^1]));
    }

    [Fact]
    public async Task MouseShareRepair_WithKnownIdButDifferentKey_IsFlagged_AndSavedNameIsSanitized()
    {
        string idA = Guid.NewGuid().ToString("N");
        string idB = Guid.NewGuid().ToString("N");
        var keysB = new Dictionary<string, byte[]> { [idA] = RandomNumberGenerator.GetBytes(Protocol.KeyBytes) };
        string claimedName = "Alice‮-PC\u0007" + new string('长', 200);

        // 冒用 Alice 的设备 ID、换一把密钥发起配对
        await using var impostor = new PeerHub(idA, () => claimedName, _ => null, port: 0);
        await using var b = new PeerHub(idB, () => "B", id => keysB.GetValueOrDefault(id), port: 0);
        var asked = new List<MousePairRequest>();
        string? savedName = null;
        b.ConsentAsync = (info, _) =>
        {
            lock (asked) asked.Add(info);
            return Task.FromResult(false);
        };
        b.Paired = (_, name, _) => savedName = name;
        b.SetBindAddresses([IPAddress.Loopback]);
        var endpoint = new IPEndPoint(IPAddress.Loopback, b.GetBoundPort(IPAddress.Loopback));

        var (outcome, _) = await impostor.RequestPairAsync(idB, endpoint, RandomNumberGenerator.GetBytes(Protocol.KeyBytes), CancellationToken.None);
        Assert.Equal(PairOutcome.Rejected, outcome);
        var request = Assert.Single(asked);
        Assert.True(request.ReplacesExistingKey);
        Assert.True(request.Name.Length <= PeerHub.MaxNameLength);
        Assert.StartsWith("Alice-PC", request.Name);
        Assert.Null(savedName);

        // 全新设备：不带“替换密钥”标记；同意后保存的是清理后的名称
        b.ConsentAsync = (info, _) =>
        {
            lock (asked) asked.Add(info);
            return Task.FromResult(true);
        };
        string idC = Guid.NewGuid().ToString("N");
        await using var c = new PeerHub(idC, () => claimedName, _ => null, port: 0);
        var (accepted, _) = await c.RequestPairAsync(idB, endpoint, RandomNumberGenerator.GetBytes(Protocol.KeyBytes), CancellationToken.None);
        Assert.Equal(PairOutcome.Accepted, accepted);
        Assert.False(asked[^1].ReplacesExistingKey);
        Assert.Equal(asked[^1].Name, savedName);
        Assert.DoesNotContain('‮', savedName!);
        Assert.True(savedName!.Length <= PeerHub.MaxNameLength);
    }

    // ---------------- 客户端更新：镜像 ----------------

    [Fact]
    public void ClientUpdate_UsesMirror_OnlyWhenSha256IsKnown()
    {
        const string mirror = "https://mirror.example/";
        Assert.Null(ClientUpdateService.EffectiveMirrorPrefix(new ClientUpdateCheckResult { ExpectedSha256 = null }, mirror));
        Assert.Null(ClientUpdateService.EffectiveMirrorPrefix(new ClientUpdateCheckResult { ExpectedSha256 = " " }, mirror));
        Assert.Equal(mirror, ClientUpdateService.EffectiveMirrorPrefix(new ClientUpdateCheckResult { ExpectedSha256 = "ab12" }, mirror));
        Assert.Null(ClientUpdateService.EffectiveMirrorPrefix(new ClientUpdateCheckResult { ExpectedSha256 = "ab12" }, null));
    }

    // ---------------- Linux 安装脚本 ----------------

    private static string InstallScriptSource => Path.Combine(FindRepoRoot(), "packaging", "linux", "install.sh");

    [Fact]
    public void InstallScript_SystemInstall_MakesFilesRootOwnedAndNotWritableByOthers()
    {
        var script = File.ReadAllText(InstallScriptSource);
        Assert.Contains("chmod -R go-w \"$INSTALL_DIR\"", script);
        Assert.Contains("chown -R -h 0:0 \"$INSTALL_DIR\"", script);
        Assert.DoesNotContain("\r\n", script); // 换行必须是 LF
    }

    [Fact]
    public void InstallScript_RefusesDangerousTargets_AndKeepsTheirFiles()
    {
        var bash = FindBash();
        if (bash is null)
        {
            return; // 没有 bash（例如未装 Git 的 Windows）时跳过
        }
        var root = Path.Combine(Path.GetTempPath(), $"etinst-{Guid.NewGuid():N}");
        try
        {
            var pkg = Path.Combine(root, "pkg");
            Directory.CreateDirectory(Path.Combine(pkg, "core"));
            File.Copy(InstallScriptSource, Path.Combine(pkg, "install.sh"));
            File.Copy(Path.Combine(Path.GetDirectoryName(InstallScriptSource)!, "easytier-with-extension.desktop"), Path.Combine(pkg, "easytier-with-extension.desktop"));
            File.WriteAllText(Path.Combine(pkg, "EasyTierClient"), "client");
            File.WriteAllText(Path.Combine(pkg, "core", "easytier-core"), "core");
            var home = Path.Combine(root, "home");
            Directory.CreateDirectory(home);

            // 已有其他文件的目录（例如把 --prefix 理解成上级目录）：拒绝，文件原样保留
            var victim = Path.Combine(root, "victim");
            Directory.CreateDirectory(Path.Combine(victim, "sub"));
            File.WriteAllText(Path.Combine(victim, "important.txt"), "keep");
            Assert.Equal(2, RunInstall(bash, pkg, home, victim).ExitCode);
            Assert.Equal("keep", File.ReadAllText(Path.Combine(victim, "important.txt")));
            Assert.True(Directory.Exists(Path.Combine(victim, "sub")));

            // 安装包所在目录的上级：拒绝（否则会删除安装包本身）
            Assert.Equal(2, RunInstall(bash, pkg, home, root).ExitCode);
            Assert.True(File.Exists(Path.Combine(pkg, "EasyTierClient")));

            // 家目录与系统目录：拒绝
            Assert.Equal(2, RunInstall(bash, pkg, home, home).ExitCode);
            Assert.Equal(2, RunInstall(bash, pkg, home, "/opt", convert: false).ExitCode);

            // 含 sed / 菜单项 Exec 特殊字符的路径：在任何改动之前拒绝
            var (pipeExit, _) = RunInstall(bash, pkg, home, ToBashPath(root) + "/a|b", convert: false);
            Assert.Equal(2, pipeExit);
            Assert.Equal(2, RunInstall(bash, pkg, home, ToBashPath(root) + "/a$b", convert: false).ExitCode);

            // 新目录（含空格）：正常安装；覆盖以前的安装时清掉旧文件
            var target = Path.Combine(root, "new dir", "app");
            var (exit, output) = RunInstall(bash, pkg, home, target);
            Assert.True(exit == 0, output);
            Assert.True(File.Exists(Path.Combine(target, "EasyTierClient")));
            Assert.True(File.Exists(Path.Combine(target, "core", "easytier-core")));
            File.WriteAllText(Path.Combine(target, "stale.txt"), "old");
            (exit, output) = RunInstall(bash, pkg, home, target);
            Assert.True(exit == 0, output);
            Assert.False(File.Exists(Path.Combine(target, "stale.txt")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static (int ExitCode, string Output) RunInstall(string bash, string pkg, string home, string prefix, bool convert = true)
    {
        var psi = new ProcessStartInfo(bash)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        psi.ArgumentList.Add(ToBashPath(Path.Combine(pkg, "install.sh")));
        psi.ArgumentList.Add("--no-setcap");
        psi.ArgumentList.Add("--prefix");
        psi.ArgumentList.Add(convert ? ToBashPath(prefix) : prefix);
        psi.Environment["HOME"] = ToBashPath(home);
        psi.Environment["XDG_DATA_HOME"] = ToBashPath(Path.Combine(home, "share"));
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000));
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>Windows 上的 Git Bash 使用 /c/... 形式的路径（脚本会拒绝含反斜杠的安装目录）。</summary>
    internal static string ToBashPath(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }
        var full = Path.GetFullPath(path);
        return "/" + char.ToLowerInvariant(full[0]) + full[2..].Replace('\\', '/');
    }

    internal static string? FindBash()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new[] { "/bin/bash", "/usr/bin/bash" }.FirstOrDefault(File.Exists);
        }
        // 只用 Git for Windows 的 bash（与 sh.exe 同目录），不用 System32 下的 WSL 启动器
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                var d = dir.Trim();
                if (d.Length == 0 || d.Contains("System32", StringComparison.OrdinalIgnoreCase)) continue;
                var bash = Path.Combine(d, "bash.exe");
                if (File.Exists(bash) && File.Exists(Path.Combine(d, "sh.exe"))) return bash;
            }
            catch
            {
            }
        }
        return null;
    }

    internal static string FindRepoRoot()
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

    // ---------------- 公共 ----------------

    /// <summary>对方关闭连接（读到 EOF 或连接被重置）时返回 true；超时仍未关闭返回 false。</summary>
    private static async Task<bool> IsClosedByPeerAsync(TcpClient client, TimeSpan timeout)
    {
        var buffer = new byte[64 * 1024];
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var stream = client.GetStream();
            while (true)
            {
                int n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>永远读出 'x' 的流。</summary>
    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)'x');
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
