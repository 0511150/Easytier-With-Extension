using System.Net;
using System.Net.Sockets;
using EasyTierExt.PluginKit;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSharePlugin.Engine;

/// <summary>请求失败：<see cref="Code"/> 为协议错误码（见 <see cref="FileShareProtocol"/>），本地错误时为 null。</summary>
public sealed class FileShareException(string? code, string message) : Exception(message)
{
    public string? Code { get; } = code;
}

/// <summary>分享端的一个连接地址（同一设备可能在多个网络里，各有一个虚拟 IP）。</summary>
/// <remarks><paramref name="Service"/> 不为 null 表示经对端网关（Port 即网关端口），连上后先发该服务名的前导。</remarks>
public sealed record PeerAddress(IPAddress Address, int Port, IPAddress? LocalAddress, string? Service = null);

/// <summary>下载进度：已收到（含续传前已有的）字节数与总大小。</summary>
public readonly record struct DownloadProgress(long Received, long Total, bool Verifying);

/// <summary>接收方：向分享端请求文件列表、下载文件（.part 临时文件断点续传，完成后校验 SHA-256，重名自动加序号）。</summary>
public static class FileShareClient
{
    /// <summary>向分享端请求“分享给我的文件”。</summary>
    public static async Task<List<RemoteFileInfo>> ListAsync(IReadOnlyList<PeerAddress> addresses, string myDeviceId, string myName, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(FileShareProtocol.HandshakeTimeoutMs + FileShareProtocol.ConnectTimeoutMs);
        using var client = await ConnectAsync(addresses, cts.Token).ConfigureAwait(false);
        var stream = client.GetStream();
        await FileShareProtocol.WriteAsync(stream, NewRequest(FileShareProtocol.TypeList, myDeviceId, myName), cts.Token).ConfigureAwait(false);
        var reply = await FileShareProtocol.ReadAsync(stream, FileShareProtocol.MaxResponseFrameBytes, cts.Token).ConfigureAwait(false)
            ?? throw new FileShareException(null, Tr("对方关闭了连接", "The other device closed the connection"));
        ThrowIfError(reply);
        if (reply.Type != FileShareProtocol.TypeFiles) throw new FileShareException(null, Tr("对方的应答无效", "Invalid reply from the other device"));
        return (reply.Files ?? [])
            .Where(f => FileShareProtocol.IsValidFileId(f.Id) && f.Size >= 0 && (f.Sha256 is null || FileShareProtocol.IsValidSha256(f.Sha256)))
            .GroupBy(f => f.Id).Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// 下载 <paramref name="file"/> 到 <paramref name="directory"/>，返回最终文件路径。
    /// 中途失败或取消时保留 .part 临时文件，下次下载同一版本自动续传；弱网瞬断时自动重试续传，大文件自动启用多路并发分段下载。
    /// </summary>
    public static Task<string> DownloadAsync(
        IReadOnlyList<PeerAddress> addresses, string myDeviceId, string myName, string sharerDeviceId,
        RemoteFileInfo file, string directory, Action<DownloadProgress>? progress, CancellationToken ct) =>
        DownloadAsync(addresses, myDeviceId, myName, sharerDeviceId, file, directory, progress,
            FileShareProtocol.DefaultParallelStreams, FileShareProtocol.ParallelThresholdBytes, FileShareProtocol.RangeChunkBytes, ct);

    /// <summary>支持自定义并发参数（便于单元测试验证多路分段与旧版回退）。</summary>
    internal static async Task<string> DownloadAsync(
        IReadOnlyList<PeerAddress> addresses, string myDeviceId, string myName, string sharerDeviceId,
        RemoteFileInfo file, string directory, Action<DownloadProgress>? progress,
        int parallelStreams, long parallelThresholdBytes, int rangeChunkBytes, CancellationToken ct)
    {
        if (file.Sha256 is not { } sha || !FileShareProtocol.IsValidSha256(sha))
        {
            throw new FileShareException(FileShareProtocol.ErrorNotReady, FileShareProtocol.DescribeError(FileShareProtocol.ErrorNotReady, null));
        }
        Directory.CreateDirectory(directory);
        string safeName = SafeFileNames.Sanitize(file.Name);
        string partPath = SafeFileNames.Combine(directory, SafeFileNames.PartFileName(safeName, sharerDeviceId, file.Id, sha));

        int transientRetries = 0;
        bool resetOnce = false;
        while (true)
        {
            long offset = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            if (offset > file.Size)
            {
                File.Delete(partPath);
                offset = 0;
            }
            try
            {
                await ReceiveAsync(addresses, myDeviceId, myName, file, sha, partPath, offset, progress,
                    parallelStreams, parallelThresholdBytes, rangeChunkBytes, ct).ConfigureAwait(false);
                break;
            }
            catch (FileShareException ex) when (ex.Code == FileShareProtocol.ErrorRange && offset > 0 && !resetOnce)
            {
                // 续传位置不被接受：丢弃临时文件从头下载一次
                resetOnce = true;
                TryDelete(partPath);
            }
            catch (FileShareException ex) when (ex.Code is FileShareProtocol.ErrorChanged or FileShareProtocol.ErrorNotFound)
            {
                // 这个版本已经不存在，临时文件不可能再续传
                TryDelete(partPath);
                throw;
            }
            catch (FileShareException ex) when (ex.Code is null && !ct.IsCancellationRequested && transientRetries < FileShareProtocol.MaxAutoRetries)
            {
                // 弱网瞬断或空闲超时：保留已落盘进度，指数退避后自动续传
                long afterOffset = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                if (afterOffset > offset) transientRetries = 0; // 有实质进展则重置重试计数
                else transientRetries++;
                await Task.Delay(300 * (1 << Math.Clamp(transientRetries - 1, 0, 2)), ct).ConfigureAwait(false);
            }
        }

        progress?.Invoke(new DownloadProgress(file.Size, file.Size, true));
        string actual = await ShareHasher.Sha256OfFileAsync(partPath, ct).ConfigureAwait(false);
        if (actual != sha)
        {
            TryDelete(partPath);
            throw new FileShareException(null, Tr("校验失败（文件可能在传输时被修改），已删除临时文件，请重新下载",
                "Checksum mismatch (the file may have changed during transfer). The temporary file was deleted, please download again"));
        }
        return MoveToUniqueName(partPath, directory, safeName);
    }

    private static async Task ReceiveAsync(
        IReadOnlyList<PeerAddress> addresses, string myDeviceId, string myName, RemoteFileInfo file, string sha,
        string partPath, long offset, Action<DownloadProgress>? progress,
        int parallelStreams, long parallelThresholdBytes, int rangeChunkBytes, CancellationToken ct)
    {
        long remaining = file.Size - offset;
        EnsureFreeSpace(partPath, remaining);
        if (remaining == 0)
        {
            progress?.Invoke(new DownloadProgress(file.Size, file.Size, false));
            return;
        }

        bool tryParallel = parallelStreams > 1 && rangeChunkBytes > 0 && remaining >= Math.Max(parallelThresholdBytes, (long)rangeChunkBytes * 2);
        long? probeLength = tryParallel ? Math.Min(rangeChunkBytes, remaining) : null;

        using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hs.CancelAfter(FileShareProtocol.HandshakeTimeoutMs + FileShareProtocol.ConnectTimeoutMs);
        using var client = await ConnectAsync(addresses, hs.Token).ConfigureAwait(false);
        var stream = client.GetStream();
        var request = NewRequest(FileShareProtocol.TypeGet, myDeviceId, myName);
        request.FileId = file.Id;
        request.Sha256 = sha;
        request.Offset = offset;
        request.Length = probeLength;
        await FileShareProtocol.WriteAsync(stream, request, hs.Token).ConfigureAwait(false);
        var reply = await FileShareProtocol.ReadAsync(stream, FileShareProtocol.MaxRequestFrameBytes, hs.Token).ConfigureAwait(false)
            ?? throw new FileShareException(null, Tr("对方关闭了连接", "The other device closed the connection"));
        ThrowIfError(reply);
        if (reply.Type != FileShareProtocol.TypeFile || reply.Size != file.Size || reply.Sha256 != sha || reply.Offset != offset)
        {
            throw new FileShareException(FileShareProtocol.ErrorChanged, FileShareProtocol.DescribeError(FileShareProtocol.ErrorChanged, null));
        }

        await using var fs = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, System.IO.FileShare.Read, FileShareProtocol.ChunkBytes, FileOptions.Asynchronous);
        fs.SetLength(offset);
        fs.Seek(offset, SeekOrigin.Begin);

        // 服务端不支持范围请求（旧版 v1）或不需要并发时，直接用当前连接读完整个文件
        if (probeLength is null || reply.Length != probeLength)
        {
            await ReadStreamToFileAsync(stream, fs, offset, file.Size, file.Size, progress, ct).ConfigureAwait(false);
            await fs.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        // 首段已握手且服务端确认支持范围请求：先读完首段落盘，再启动多路并发分段拉取剩余部分
        long firstEnd = offset + probeLength.Value;
        await ReadStreamToFileAsync(stream, fs, offset, firstEnd, file.Size, progress, ct).ConfigureAwait(false);
        client.Dispose();

        await ReceiveRangesParallelAsync(
            addresses, myDeviceId, myName, file, sha, fs, firstEnd,
            parallelStreams, rangeChunkBytes, progress, ct).ConfigureAwait(false);
        await fs.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task ReadStreamToFileAsync(
        NetworkStream stream, FileStream fs, long startOffset, long targetEnd, long totalSize, Action<DownloadProgress>? progress, CancellationToken ct)
    {
        long received = startOffset;
        progress?.Invoke(new DownloadProgress(received, totalSize, false));
        var buffer = new byte[FileShareProtocol.ChunkBytes];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long lastReport = Environment.TickCount64;
        while (received < targetEnd)
        {
            idle.CancelAfter(FileShareProtocol.IdleTimeoutMs);
            int want = (int)Math.Min(buffer.Length, targetEnd - received);
            int n;
            try
            {
                n = await stream.ReadAsync(buffer.AsMemory(0, want), idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new FileShareException(null, Tr("传输超时，已保留进度，可稍后继续下载", "Transfer timed out. Progress is kept, so you can resume later"));
            }
            catch (IOException)
            {
                throw new FileShareException(null, ConnectionLostText);
            }
            if (n == 0) throw new FileShareException(null, ConnectionLostText);
            await fs.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            received += n;
            long now = Environment.TickCount64;
            if (now - lastReport >= 200 || received == targetEnd)
            {
                lastReport = now;
                progress?.Invoke(new DownloadProgress(received, totalSize, false));
            }
        }
    }

    /// <summary>
    /// 多路并发分段拉取 [<paramref name="startOffset"/>, file.Size)：
    /// 使用有界滑动窗口（最多 2 × parallelStreams 段驻留内存）按顺序连续落盘，
    /// 保证 .part 始终是合法连续前缀（随时中断都能无缝断点续传），单段弱网掉线可独立重试不拖垮其他路。
    /// </summary>
    private static async Task ReceiveRangesParallelAsync(
        IReadOnlyList<PeerAddress> addresses, string myDeviceId, string myName, RemoteFileInfo file, string sha,
        FileStream fs, long startOffset, int parallelStreams, int chunkSize, Action<DownloadProgress>? progress, CancellationToken ct)
    {
        long total = file.Size;
        if (startOffset >= total) return;

        int workerCount = Math.Clamp(parallelStreams, 1, 8);
        long maxWindowBytes = (long)chunkSize * workerCount * 2;
        long nextAssign = startOffset;
        long committed = startOffset;
        long lastReport = Environment.TickCount64;
        var completed = new Dictionary<long, byte[]>();
        var stateLock = new object();
        using var windowSignal = new SemaphoreSlim(0, int.MaxValue);
        using var writeGate = new SemaphoreSlim(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task WorkerAsync()
        {
            while (!linked.Token.IsCancellationRequested)
            {
                long chunkOffset;
                int chunkLen;
                while (true)
                {
                    lock (stateLock)
                    {
                        if (nextAssign >= total) return;
                        if (nextAssign - committed < maxWindowBytes)
                        {
                            chunkOffset = nextAssign;
                            chunkLen = (int)Math.Min(chunkSize, total - chunkOffset);
                            nextAssign += chunkLen;
                            break;
                        }
                    }
                    await windowSignal.WaitAsync(linked.Token).ConfigureAwait(false);
                }

                byte[] data = await FetchChunkWithRetryAsync(
                    addresses, myDeviceId, myName, file, sha, chunkOffset, chunkLen, linked.Token).ConfigureAwait(false);

                await writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    lock (stateLock)
                    {
                        completed[chunkOffset] = data;
                    }
                    while (true)
                    {
                        byte[]? nextData;
                        lock (stateLock)
                        {
                            if (!completed.Remove(committed, out nextData)) break;
                        }
                        await fs.WriteAsync(nextData, linked.Token).ConfigureAwait(false);
                        int released = 0;
                        lock (stateLock)
                        {
                            committed += nextData.Length;
                            released = workerCount;
                        }
                        if (released > 0) windowSignal.Release(released);
                        long now = Environment.TickCount64;
                        if (now - lastReport >= 200 || committed == total)
                        {
                            lastReport = now;
                            progress?.Invoke(new DownloadProgress(committed, total, false));
                        }
                    }
                }
                finally
                {
                    writeGate.Release();
                }
            }
        }

        var workers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++) workers[i] = Task.Run(WorkerAsync, CancellationToken.None);
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch
        {
            linked.Cancel();
            try { await Task.WhenAll(workers).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private static async Task<byte[]> FetchChunkWithRetryAsync(
        IReadOnlyList<PeerAddress> addresses, string myDeviceId, string myName, RemoteFileInfo file, string sha,
        long offset, int length, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hs.CancelAfter(FileShareProtocol.HandshakeTimeoutMs + FileShareProtocol.ConnectTimeoutMs);
                using var client = await ConnectAsync(addresses, hs.Token).ConfigureAwait(false);
                var stream = client.GetStream();
                var request = NewRequest(FileShareProtocol.TypeGet, myDeviceId, myName);
                request.FileId = file.Id;
                request.Sha256 = sha;
                request.Offset = offset;
                request.Length = length;
                await FileShareProtocol.WriteAsync(stream, request, hs.Token).ConfigureAwait(false);
                var reply = await FileShareProtocol.ReadAsync(stream, FileShareProtocol.MaxRequestFrameBytes, hs.Token).ConfigureAwait(false)
                    ?? throw new FileShareException(null, ConnectionLostText);
                ThrowIfError(reply);
                if (reply.Type != FileShareProtocol.TypeFile || reply.Size != file.Size || reply.Sha256 != sha ||
                    reply.Offset != offset || reply.Length != length)
                {
                    throw new FileShareException(FileShareProtocol.ErrorChanged, FileShareProtocol.DescribeError(FileShareProtocol.ErrorChanged, null));
                }

                var data = new byte[length];
                int read = 0;
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (read < length)
                {
                    idle.CancelAfter(FileShareProtocol.ChunkIdleTimeoutMs);
                    int n;
                    try
                    {
                        n = await stream.ReadAsync(data.AsMemory(read, length - read), idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new FileShareException(null, Tr("分段传输超时", "Chunk transfer timed out"));
                    }
                    catch (IOException)
                    {
                        throw new FileShareException(null, ConnectionLostText);
                    }
                    if (n == 0) throw new FileShareException(null, ConnectionLostText);
                    read += n;
                }
                return data;
            }
            catch (FileShareException ex) when (ex.Code is null && !ct.IsCancellationRequested && attempt < FileShareProtocol.MaxAutoRetries)
            {
                await Task.Delay(250 * (1 << Math.Min(attempt, 2)), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>把校验通过的临时文件改成最终文件名；重名时加序号（与其他程序同时创建同名文件也不会覆盖）。</summary>
    public static string MoveToUniqueName(string partPath, string directory, string safeName)
    {
        for (int i = 0; i < 20; i++)
        {
            string target = SafeFileNames.UniquePath(directory, safeName);
            try
            {
                File.Move(partPath, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target) && File.Exists(partPath))
            {
                // 刚好被别人占用了这个名字：换下一个序号
            }
        }
        throw new FileShareException(null, Tr("无法保存文件：找不到可用的文件名", "Can't save the file: no free file name available"));
    }

    private static string ConnectionLostText => Tr("连接中断，已保留进度，可稍后继续下载", "Connection lost. Progress is kept, so you can resume later");

    private static void EnsureFreeSpace(string path, long needed)
    {
        if (needed <= 0) return;
        long free;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return;
            free = new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return; // 无法判断（如网络路径）时不检查
        }
        if (free < needed) throw new FileShareException(null, Tr($"下载目录所在磁盘空间不足（还需要 {needed / 1048576.0:0.#} MB）",
            $"Not enough disk space for the download folder ({needed / 1048576.0:0.#} MB more needed)"));
    }

    private static FileMessage NewRequest(string type, string deviceId, string name) => new()
    {
        Type = type,
        Magic = FileShareProtocol.Magic,
        V = FileShareProtocol.Version,
        DeviceId = deviceId,
        Name = name.Length > 64 ? name[..64] : name
    };

    private static void ThrowIfError(FileMessage reply)
    {
        if (reply.Type == FileShareProtocol.TypeError)
        {
            throw new FileShareException(reply.Code, FileShareProtocol.DescribeError(reply.Code, reply.Message));
        }
    }

    private static async Task<TcpClient> ConnectAsync(IReadOnlyList<PeerAddress> addresses, CancellationToken ct)
    {
        if (addresses.Count == 0) throw new FileShareException(null, Tr("对方不在线", "The other device is offline"));
        Exception? last = null;
        int lastPort = EasyTierExt.Contracts.Ipc.PortGatewayProtocol.Port;
        foreach (var a in addresses)
        {
            var client = new TcpClient(a.Address.AddressFamily) { NoDelay = true };
            try
            {
                if (a.LocalAddress is { } local && local.AddressFamily == a.Address.AddressFamily)
                {
                    client.Client.Bind(new IPEndPoint(local, 0));
                }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(FileShareProtocol.ConnectTimeoutMs);
                await client.ConnectAsync(a.Address, a.Port, cts.Token).ConfigureAwait(false);
                if (a.Service is { } service)
                {
                    await PortGatewayClient.SendPreambleAsync(client.Client, service, cts.Token).ConfigureAwait(false);
                }
                return client;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
                lastPort = a.Port;
                client.Dispose();
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
        throw new FileShareException(null, Tr(
            $"无法连接到对方（请确认对方在线并允许插件通过防火墙 TCP {lastPort}）{(last is null ? "" : "：" + last.Message)}",
            $"Can't connect to the other device (make sure it's online and the plugin is allowed through the firewall on TCP {lastPort}){(last is null ? "" : ": " + last.Message)}"));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
