namespace MouseShare.Engine;

/// <summary>
/// 全网共享屏幕排列的分布式写入锁（带租约过期、单调令牌冲突裁决与断线自动释放）。
/// 规则：
/// <list type="bullet">
/// <item>任一设备开始拖动或修改排列时申请租约（默认 8 秒，拖动期间每 2.5 秒续约），松手/完成后立即广播释放。</item>
/// <item>并发争抢同一时刻加锁时，按 (Token 较大者胜；Token 相等时 HolderId 字典序较小者胜) 做确定性裁决，全网收敛一致。</item>
/// <item>持锁设备断线时立即解锁，不需等待租约过期。</item>
/// </list>
/// </summary>
public sealed class LayoutWriteLock
{
    public const int DefaultLeaseMs = 8_000;
    public const int RenewIntervalMs = 2_500;
    public const int MinLeaseMs = 1_000;
    public const int MaxLeaseMs = 15_000;

    private readonly string _localId;
    private string? _holderId;
    private long _token;
    private long _maxSeenToken;
    private long _expiresAtMs;
    private long _lastLocalBroadcastMs;

    public LayoutWriteLock(string localId)
    {
        _localId = localId;
    }

    public string? CurrentHolder(long nowMs)
    {
        ExpireIfNeeded(nowMs);
        return _holderId;
    }

    public long CurrentToken => _token;

    public bool IsHeldByLocal(long nowMs) => CurrentHolder(nowMs) == _localId;

    public bool IsLockedByOther(long nowMs) => CurrentHolder(nowMs) is { } h && h != _localId;

    public bool ExpireIfNeeded(long nowMs)
    {
        if (_holderId is null || nowMs < _expiresAtMs) return false;
        _holderId = null;
        return true;
    }

    /// <summary>本机申请写入锁；若锁已被其他在线设备持有则返回 false。</summary>
    public bool TryAcquireLocal(long nowMs, out LayoutLockMsg msg, int leaseMs = DefaultLeaseMs)
    {
        ExpireIfNeeded(nowMs);
        int ttl = Math.Clamp(leaseMs, MinLeaseMs, MaxLeaseMs);
        if (_holderId is not null && _holderId != _localId)
        {
            msg = default!;
            return false;
        }
        string op = _holderId == _localId ? LayoutLockMsg.OpRenew : LayoutLockMsg.OpAcquire;
        if (_holderId != _localId)
        {
            _token = ++_maxSeenToken;
            _holderId = _localId;
        }
        _expiresAtMs = nowMs + ttl;
        _lastLocalBroadcastMs = nowMs;
        msg = new LayoutLockMsg { Op = op, Holder = _localId, Token = _token, TtlMs = ttl };
        return true;
    }

    /// <summary>拖动进行中定期续约；到达续约间隔时返回续约消息。</summary>
    public bool TryRenewLocal(long nowMs, out LayoutLockMsg? msg, int leaseMs = DefaultLeaseMs)
    {
        ExpireIfNeeded(nowMs);
        if (_holderId != _localId || nowMs - _lastLocalBroadcastMs < RenewIntervalMs)
        {
            msg = null;
            return false;
        }
        int ttl = Math.Clamp(leaseMs, MinLeaseMs, MaxLeaseMs);
        _expiresAtMs = nowMs + ttl;
        _lastLocalBroadcastMs = nowMs;
        msg = new LayoutLockMsg { Op = LayoutLockMsg.OpRenew, Holder = _localId, Token = _token, TtlMs = ttl };
        return true;
    }

    /// <summary>返回本机当前持锁的剩余租约快照（新连接建立时同步给对端）。</summary>
    public LayoutLockMsg? CurrentLocalSnapshot(long nowMs)
    {
        ExpireIfNeeded(nowMs);
        if (_holderId != _localId) return null;
        int remaining = (int)Math.Clamp(_expiresAtMs - nowMs, MinLeaseMs, MaxLeaseMs);
        return new LayoutLockMsg { Op = LayoutLockMsg.OpAcquire, Holder = _localId, Token = _token, TtlMs = remaining };
    }

    /// <summary>本机释放写入锁。</summary>
    public bool ReleaseLocal(out LayoutLockMsg? msg)
    {
        if (_holderId != _localId)
        {
            msg = null;
            return false;
        }
        long tok = _token;
        _holderId = null;
        _expiresAtMs = 0;
        msg = new LayoutLockMsg { Op = LayoutLockMsg.OpRelease, Holder = _localId, Token = tok, TtlMs = 0 };
        return true;
    }

    /// <summary>
    /// 处理对端发来的写入锁消息。
    /// 若本机正在并发持锁且在裁决中落败，<paramref name="localLost"/> 为 true（宿主画布应立即中止本机拖动）；
    /// 若本机持锁且在裁决中胜出，<paramref name="replyWinningLocal"/> 返回本机当前锁快照，便于立即通知对端收敛。
    /// </summary>
    public bool OnRemote(string from, LayoutLockMsg msg, long nowMs, out bool localLost, out LayoutLockMsg? replyWinningLocal)
    {
        localLost = false;
        replyWinningLocal = null;
        ExpireIfNeeded(nowMs);
        if (string.IsNullOrEmpty(from) || msg.Holder != from || msg.Token <= 0) return false;
        if (msg.Token > _maxSeenToken) _maxSeenToken = msg.Token;

        if (msg.Op == LayoutLockMsg.OpRelease)
        {
            if (_holderId == from && msg.Token >= _token)
            {
                _holderId = null;
                _expiresAtMs = 0;
                return true;
            }
            return false;
        }

        if (msg.Op is not (LayoutLockMsg.OpAcquire or LayoutLockMsg.OpRenew)) return false;

        int ttl = Math.Clamp(msg.TtlMs > 0 ? msg.TtlMs : DefaultLeaseMs, MinLeaseMs, MaxLeaseMs);
        if (_holderId is null || _holderId == from)
        {
            bool changed = _holderId != from;
            _holderId = from;
            _token = Math.Max(_token, msg.Token);
            _expiresAtMs = nowMs + ttl;
            return changed;
        }

        // 并发争抢：确定性裁决（Token 较大者胜；相等时 HolderId 字典序较小者胜）
        bool incomingWins = msg.Token > _token ||
                            (msg.Token == _token && string.CompareOrdinal(from, _holderId) < 0);
        if (incomingWins)
        {
            localLost = _holderId == _localId;
            _holderId = from;
            _token = msg.Token;
            _expiresAtMs = nowMs + ttl;
            return true;
        }

        if (_holderId == _localId)
        {
            replyWinningLocal = CurrentLocalSnapshot(nowMs);
        }
        return false;
    }

    /// <summary>对端连接断开：若该对端正持有写入锁，立即释放。</summary>
    public bool OnPeerDisconnected(string peerId)
    {
        if (_holderId != peerId) return false;
        _holderId = null;
        _expiresAtMs = 0;
        return true;
    }
}
