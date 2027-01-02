using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using EasyTierExt.PluginKit;
using Microsoft.Win32.SafeHandles;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin.Engine;

/// <summary>
/// FileSync 服务端：严格只通过 EasyTier 宿主统一端口 65000 网关（服务名 <c>file-sync</c>）接收连接，
/// 不占用任何额外端口。支持 HMAC-SHA256 挑战-响应鉴权与完全信任网络免口令直通。
/// </summary>
public sealed class SyncServer(
    Func<string> getRootDir,
    Func<string> getDeviceId,
    Func<string> getDeviceName,
    Func<IPAddress, bool> isTrustedEasyTierPeer,
    Func<string> getIgnoreRules,
    Func<string> getIncludeRules,
    HashCache hashCache,
    SyncTransferManager transfers,
    SyncLogStore logs) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<IPAddress, int> _perIpConnections = new();
    private readonly SemaphoreSlim _totalSlots = new(SyncProtocol.MaxConnections, SyncProtocol.MaxConnections);
    private readonly CancellationTokenSource _cts = new();

    private GatewayTcpListener? _gatewayListener;
    private bool _disposed;

    public bool GatewayActive => _gatewayListener is not null;

    public async Task StartGatewayAsync(IGatewayRegistrar registrar)
    {
        if (_gatewayListener is not null) return;
        _gatewayListener = await GatewayTcpListener.StartAsync(registrar, SyncProtocol.GatewayService).ConfigureAwait(false);
        logs.Info(Tr("同步服务已就绪", "Sync service ready"), "system");
        _ = Task.Run(() => AcceptGatewayLoopAsync(_gatewayListener));
    }

    private async Task AcceptGatewayLoopAsync(GatewayTcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var accepted = await listener.AcceptAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(accepted.Client, accepted.RemoteEndPoint.Address));
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception) { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, IPAddress remoteIp)
    {
        if (!await _totalSlots.WaitAsync(0).ConfigureAwait(false))
        {
            client.Dispose();
            return;
        }

        int ipCount = _perIpConnections.AddOrUpdate(remoteIp, 1, (_, c) => c + 1);
        if (ipCount > SyncProtocol.MaxConnectionsPerIp)
        {
            ReleaseSlot(remoteIp);
            client.Dispose();
            return;
        }

        try
        {
            using var _ = client;
            using var stream = client.GetStream();

            // 1. 握手 + HMAC-SHA256 鉴权
            string? peerName;
            using (var hs = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                hs.CancelAfter(SyncProtocol.HandshakeTimeoutMs);
                var hello = await SyncProtocol.ReadFrameAsync(stream, SyncProtocol.MaxFrameBytes, hs.Token).ConfigureAwait(false);
                if (hello is null || hello.Type != SyncProtocol.TypeHello || hello.Magic != SyncProtocol.Magic)
                    return;
                if (hello.V != SyncProtocol.Version)
                {
                    await SyncProtocol.WriteFrameAsync(stream, SyncMessage.Error(SyncProtocol.ErrorVersion), hs.Token).ConfigureAwait(false);
                    return;
                }
                if (!SyncProtocol.IsValidDeviceId(hello.DeviceId))
                {
                    await SyncProtocol.WriteFrameAsync(stream, SyncMessage.Error(SyncProtocol.ErrorBadRequest, "Invalid hello"), hs.Token).ConfigureAwait(false);
                    return;
                }

                peerName = string.IsNullOrWhiteSpace(hello.DeviceName) ? remoteIp.ToString() : hello.DeviceName;
                if (!isTrustedEasyTierPeer(remoteIp))
                {
                    await SyncProtocol.WriteFrameAsync(stream, SyncMessage.Error(SyncProtocol.ErrorUntrusted), hs.Token).ConfigureAwait(false);
                    logs.Warning(Tr($"已拒绝非信任设备 {peerName}", $"Rejected untrusted peer {peerName}"), "system");
                    return;
                }

                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeAuthOk,
                    DeviceId = getDeviceId(),
                    DeviceName = getDeviceName()
                }, hs.Token).ConfigureAwait(false);
            }

            // 2. 鉴权后循环处理复用请求
            while (!_cts.IsCancellationRequested)
            {
                SyncMessage? req;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    req = await SyncProtocol.ReadFrameAsync(stream, SyncProtocol.MaxFrameBytes, idle.Token).ConfigureAwait(false);
                }
                if (req is null) break;

                try
                {
                    await DispatchRequestAsync(stream, req, _cts.Token).ConfigureAwait(false);
                }
                catch (SyncException ex)
                {
                    await SyncProtocol.WriteFrameAsync(stream, SyncMessage.Error(ex.Code ?? SyncProtocol.ErrorBadRequest, ex.Message), _cts.Token).ConfigureAwait(false);
                }
                catch (ArgumentException ex)
                {
                    await SyncProtocol.WriteFrameAsync(stream, SyncMessage.Error(SyncProtocol.ErrorBadRequest, ex.Message), _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await SyncProtocol.WriteFrameAsync(stream, SyncMessage.Error(SyncProtocol.ErrorIo, ex.Message), _cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            ReleaseSlot(remoteIp);
        }
    }

    private static string ResolveTransferRoot(string? baseDir, string defaultRoot)
    {
        if (string.IsNullOrWhiteSpace(baseDir)) return defaultRoot;
        if (baseDir.Contains('\0') || !Path.IsPathFullyQualified(baseDir))
            throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid base_dir");
        return Path.GetFullPath(baseDir);
    }

    private async Task DispatchRequestAsync(NetworkStream stream, SyncMessage req, CancellationToken ct)
    {
        string rootDir = getRootDir();
        switch (req.Type)
        {
            case SyncProtocol.TypePing:
            {
                string folderName = Path.GetFileName(SafeSyncPaths.NormalizeRoot(rootDir));
                int count = 0;
                if (Directory.Exists(rootDir))
                {
                    try { count = Directory.EnumerateFiles(rootDir).Count(); } catch { }
                }
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypePong,
                    DeviceId = getDeviceId(),
                    DeviceName = getDeviceName(),
                    FolderName = string.IsNullOrEmpty(folderName) ? rootDir : folderName,
                    FileCount = count
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeScan:
            {
                string combinedIgnore = string.Join(",", new[] { getIgnoreRules(), req.IgnoreRules ?? string.Empty }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                string include = !string.IsNullOrWhiteSpace(req.IncludeRules) ? req.IncludeRules! : getIncludeRules();
                var filter = new SyncFilter(combinedIgnore, include);
                var files = await FileHasher.ScanDirectoryAsync(rootDir, filter, hashCache, eagerHash: false, ct).ConfigureAwait(false);
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeFiles,
                    Files = files
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeHashBatch:
            {
                string targetRoot = ResolveTransferRoot(req.BaseDir, rootDir);
                var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var rel in (req.Paths ?? []).Take(500))
                {
                    if (!SafeSyncPaths.TryNormalizeRelativePath(rel, out var norm)) continue;
                    string full = SafeSyncPaths.ResolveSafePath(targetRoot, norm);
                    if (!File.Exists(full)) continue;
                    try
                    {
                        hashes[norm] = await hashCache.GetOrComputeAsync(full, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeHashes,
                    Hashes = hashes
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeGetChunk:
            {
                if (string.IsNullOrEmpty(req.RelPath) || req.Offset is null or < 0 || req.ChunkLen is null or <= 0 or > SyncProtocol.MaxChunkBytes)
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid get_chunk params");

                string targetRoot = ResolveTransferRoot(req.BaseDir, rootDir);
                string full = SafeSyncPaths.ResolveSafePath(targetRoot, req.RelPath);
                if (!File.Exists(full))
                    throw new SyncException(SyncProtocol.ErrorNotFound, SyncProtocol.DescribeError(SyncProtocol.ErrorNotFound, null));

                if (!string.IsNullOrEmpty(req.Sha256))
                {
                    string currentSha = await hashCache.GetOrComputeAsync(full, ct).ConfigureAwait(false);
                    if (!string.Equals(currentSha, req.Sha256, StringComparison.Ordinal))
                        throw new SyncException(SyncProtocol.ErrorChanged, SyncProtocol.DescribeError(SyncProtocol.ErrorChanged, null));
                }

                var fi = new FileInfo(full);
                if (req.Offset.Value + req.ChunkLen.Value > fi.Length)
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Chunk range out of bounds");

                var buf = new byte[req.ChunkLen.Value];
                using SafeFileHandle handle = File.OpenHandle(
                    full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    FileOptions.Asynchronous | FileOptions.RandomAccess);
                int got = 0;
                while (got < buf.Length)
                {
                    int n = await RandomAccess.ReadAsync(handle, buf.AsMemory(got), req.Offset.Value + got, ct).ConfigureAwait(false);
                    if (n == 0) throw new SyncException(SyncProtocol.ErrorChanged, "Unexpected EOF");
                    got += n;
                }
                string chunkSha = FileHasher.ComputeBytesSha256(buf);
                await SyncProtocol.WriteFrameWithPayloadAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeChunk,
                    RelPath = req.RelPath,
                    Offset = req.Offset,
                    ChunkSha256 = chunkSha
                }, buf, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypePutInit:
            {
                if (string.IsNullOrEmpty(req.RelPath) || req.Size is null or < 0 || string.IsNullOrEmpty(req.Sha256))
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid put_init params");

                string targetRoot = ResolveTransferRoot(req.BaseDir, rootDir);
                if (!string.IsNullOrWhiteSpace(req.BaseDir))
                    Directory.CreateDirectory(targetRoot);

                var meta = transfers.InitOrResumeReceive(
                    targetRoot, req.RelPath, req.Size.Value, req.MtimeMs ?? 0,
                    req.Sha256, req.ChunkSize ?? SyncProtocol.DefaultChunkBytes);

                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypePutInitOk,
                    TransferKey = meta.TransferKey,
                    TotalChunks = meta.TotalChunks,
                    CompletedChunks = meta.Completed
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypePutChunk:
            {
                if (string.IsNullOrEmpty(req.TransferKey) || req.ChunkIndex is null || req.Offset is null ||
                    req.ChunkLen is null or <= 0 or > SyncProtocol.MaxChunkBytes)
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid put_chunk params");

                string targetRoot = ResolveTransferRoot(req.BaseDir, rootDir);
                var buf = new byte[req.ChunkLen.Value];
                await SyncProtocol.ReadExactlyAsync(stream, buf, ct).ConfigureAwait(false);
                await transfers.WriteChunkAsync(
                    targetRoot, req.TransferKey, req.ChunkIndex.Value, req.Offset.Value,
                    buf, req.ChunkSha256, ct).ConfigureAwait(false);

                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypePutChunkOk,
                    ChunkIndex = req.ChunkIndex
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypePutCommit:
            {
                if (string.IsNullOrEmpty(req.TransferKey))
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid put_commit params");

                string targetRoot = ResolveTransferRoot(req.BaseDir, rootDir);
                string? backup = await transfers.CommitReceiveAsync(
                    targetRoot, req.TransferKey, req.BackupExisting ?? true,
                    req.SessionTag ?? SafeSyncPaths.BuildSessionTag(), ct).ConfigureAwait(false);

                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypePutCommitOk,
                    BackupPath = backup
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeFsRoots:
            {
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeFsRootsOk,
                    DefaultPath = LocalFileBrowser.GetDefaultPath(),
                    FsRoots = LocalFileBrowser.GetRoots()
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeFsList:
            {
                var res = LocalFileBrowser.ListDirectory(req.FsPath);
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeFsListOk,
                    FsPath = res.CurrentPath,
                    ParentPath = res.ParentPath,
                    FsEntries = res.Entries
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeFsMkdir:
            {
                if (string.IsNullOrWhiteSpace(req.FsPath))
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid fs_mkdir params");
                string name;
                string created;
                if (string.IsNullOrWhiteSpace(req.FolderName) || req.FolderName == "*")
                {
                    (name, created) = LocalFileBrowser.CreateUniqueFolder(req.FsPath);
                }
                else
                {
                    name = req.FolderName;
                    created = LocalFileBrowser.CreateDirectory(req.FsPath, req.FolderName);
                }
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeFsMkdirOk,
                    FsPath = created,
                    FolderName = name
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeFsRename:
            {
                if (string.IsNullOrWhiteSpace(req.FsPath) || string.IsNullOrWhiteSpace(req.FolderName) || string.IsNullOrWhiteSpace(req.NewName))
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid fs_rename params");
                string renamed = LocalFileBrowser.RenameItem(req.FsPath, req.FolderName, req.NewName);
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeFsRenameOk,
                    FsPath = renamed
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeFsDelete:
            {
                if (string.IsNullOrWhiteSpace(req.FsPath) || string.IsNullOrWhiteSpace(req.FolderName))
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid fs_delete params");
                LocalFileBrowser.DeleteItem(req.FsPath, req.FolderName);
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeFsDeleteOk
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeFsWalk:
            {
                if (string.IsNullOrWhiteSpace(req.FsPath))
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid fs_walk params");
                var walk = LocalFileBrowser.WalkForTransfer(req.FsPath);
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeFsWalkOk,
                    FsPath = walk.BaseDir,
                    IsDir = walk.IsDir,
                    Files = walk.Files,
                    Paths = walk.EmptyDirs
                }, ct).ConfigureAwait(false);
                break;
            }

            case SyncProtocol.TypeDelete:
            {
                if (string.IsNullOrEmpty(req.RelPath))
                    throw new SyncException(SyncProtocol.ErrorBadRequest, "Invalid delete_file params");
                string? backup = await SafeSyncPaths.BackupFileAsync(
                    rootDir, req.RelPath, req.SessionTag ?? SafeSyncPaths.BuildSessionTag(),
                    move: true, ct).ConfigureAwait(false);
                await SyncProtocol.WriteFrameAsync(stream, new SyncMessage
                {
                    Type = SyncProtocol.TypeDeleteOk,
                    BackupPath = backup
                }, ct).ConfigureAwait(false);
                break;
            }

            default:
                throw new SyncException(SyncProtocol.ErrorBadRequest, $"Unknown message type: {req.Type}");
        }
    }

    private void ReleaseSlot(IPAddress remoteIp)
    {
        _perIpConnections.AddOrUpdate(remoteIp, 0, (_, c) => Math.Max(0, c - 1));
        if (_perIpConnections.TryGetValue(remoteIp, out int val) && val <= 0)
            _perIpConnections.TryRemove(remoteIp, out _);
        _totalSlots.Release();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (_gatewayListener is not null)
        {
            await _gatewayListener.DisposeAsync().ConfigureAwait(false);
            _gatewayListener = null;
        }
        _cts.Dispose();
    }
}
