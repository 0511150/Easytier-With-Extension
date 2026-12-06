using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform;

/// <summary>
/// 声音采集范围：共享窗口时只录该窗口所属程序（含其子进程）的声音；共享屏幕时录全部声音，但不录 <see cref="ExcludedApps"/> 里的程序
/// （如 Oopz 等语音软件：对方在语音里说话，再从共享声音里听到一遍自己）。平台不支持按程序采集时都退回录全部声音。
/// </summary>
/// <param name="WindowId">所选窗口的平台标识（Windows HWND）；0 为共享屏幕。</param>
/// <param name="ExcludedApps">不录制的程序（进程名，不含 .exe，不区分大小写）。</param>
public sealed record AudioCaptureScope(long WindowId, IReadOnlyCollection<string> ExcludedApps)
{
    public static readonly AudioCaptureScope Everything = new(0, []);

    /// <summary>用于判断范围是否变化（变化时重开采集）。</summary>
    public string Key => WindowId != 0
        ? "w:" + WindowId
        : "x:" + string.Join(',', ExcludedApps.Select(AppAudioNames.Normalize).Where(n => n.Length > 0).Distinct().Order(StringComparer.Ordinal));
}

/// <summary>正在使用声音的程序（选择“不录制”的列表）。</summary>
/// <param name="Name">进程名（不含 .exe，小写），作为不录制列表里的标识。</param>
/// <param name="DisplayName">显示名（程序说明，取不到时为进程名）。</param>
/// <param name="Playing">正在播放声音。</param>
public sealed record AudioApp(string Name, string DisplayName, bool Playing);

/// <summary>按程序采集声音的能力（Windows 10 2004 起的进程环回采集）。</summary>
public interface IAppAudioSupport
{
    /// <summary>当前在默认播放设备上有声音会话的程序（不含本插件与系统声音），按名称去重。取不到时返回空列表，不抛异常。</summary>
    IReadOnlyList<AudioApp> ListAudioApps();
}

public static class AppAudioNames
{
    /// <summary>进程名规范化：去掉路径与 .exe，小写。</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string n = name.Trim().Replace('\\', '/');
        int slash = n.LastIndexOf('/');
        if (slash >= 0) n = n[(slash + 1)..];
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        return n.ToLowerInvariant();
    }
}

/// <summary>
/// 共享屏幕且有不录制的程序时，选出要分别采集的进程（纯函数）：Windows 的进程环回只能“包含某进程及其子进程”，
/// 所以对每个有声音会话、且不在不录制列表里的进程各采集一路再混音。
/// <list type="bullet">
/// <item>某进程的子孙里有不录制的进程（如资源管理器启动了语音软件），包含它就会录到语音软件，因此不采集它本身；</item>
/// <item>祖先进程已在采集（包含整棵进程树）时，子进程不再单独采集，避免声音重复。</item>
/// </list>
/// </summary>
public static class AppAudioPlan
{
    public static IReadOnlySet<int> CaptureRoots(IEnumerable<int> sessionPids, Func<int, int> parentOf, Func<int, string> nameOf,
        IReadOnlyCollection<string> excludedApps, int selfPid)
    {
        var excluded = excludedApps.Select(AppAudioNames.Normalize).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        var sessions = sessionPids.Where(p => p > 0 && p != selfPid).Distinct().ToList();
        var excludedPids = sessions.Where(p => excluded.Contains(AppAudioNames.Normalize(nameOf(p)))).ToList();
        var candidates = sessions.Where(p => !excludedPids.Contains(p))
            .Where(p => !excludedPids.Any(e => IsAncestor(p, e, parentOf)))
            .ToList();
        return candidates.Where(p => !candidates.Any(a => a != p && IsAncestor(a, p, parentOf))).ToHashSet();
    }

    /// <summary><paramref name="ancestor"/> 是否为 <paramref name="pid"/> 的祖先（沿父进程最多走 64 层，防止进程号复用形成环）。</summary>
    public static bool IsAncestor(int ancestor, int pid, Func<int, int> parentOf)
    {
        int current = pid;
        for (int depth = 0; depth < 64; depth++)
        {
            int parent = parentOf(current);
            if (parent <= 0 || parent == current) return false;
            if (parent == ancestor) return true;
            current = parent;
        }
        return false;
    }
}

/// <summary>
/// 多路 PCM（s16 交错立体声 48 kHz）混音：各路采集线程写入，混音线程每 20 ms 取一帧相加（饱和）。
/// 每路先攒够 <see cref="PrebufferSamples"/> 再参与混音（抹平各路 10 ms 一包的抖动），用空后重新攒；积压超过 <see cref="MaxBufferedSamples"/> 时丢掉最旧的，延迟不累积。
/// 线程安全。
/// </summary>
public sealed class PcmMixer
{
    public const int FrameSamples = OpusAudioFormat.FrameSamplesPerChannel * OpusAudioFormat.Channels;
    /// <summary>40 ms。</summary>
    public const int PrebufferSamples = FrameSamples * 2;
    /// <summary>200 ms。</summary>
    public const int MaxBufferedSamples = FrameSamples * 10;

    private sealed class Source
    {
        public readonly Queue<short> Samples = new();
        public bool Primed;
    }

    private readonly object _lock = new();
    private readonly Dictionary<int, Source> _sources = new();
    private readonly int[] _acc = new int[FrameSamples];

    public void AddSource(int id)
    {
        lock (_lock) _sources.TryAdd(id, new Source());
    }

    public void RemoveSource(int id)
    {
        lock (_lock) _sources.Remove(id);
    }

    public int SourceCount
    {
        get { lock (_lock) return _sources.Count; }
    }

    public void Write(int id, ReadOnlySpan<short> interleaved)
    {
        lock (_lock)
        {
            if (!_sources.TryGetValue(id, out var s)) return;
            foreach (var v in interleaved) s.Samples.Enqueue(v);
            while (s.Samples.Count > MaxBufferedSamples) s.Samples.Dequeue();
        }
    }

    /// <summary>混出一帧（20 ms）到 <paramref name="frame"/>；没有任何一路有声音数据时返回 false（不发包，与系统环回静音时一致）。</summary>
    public bool ReadFrame(Span<short> frame)
    {
        if (frame.Length < FrameSamples) throw new ArgumentException(Tr("帧太短", "Frame is too short"), nameof(frame));
        bool any = false;
        lock (_lock)
        {
            Array.Clear(_acc);
            foreach (var s in _sources.Values)
            {
                if (!s.Primed)
                {
                    if (s.Samples.Count < PrebufferSamples) continue;
                    s.Primed = true;
                }
                int n = Math.Min(FrameSamples, s.Samples.Count);
                for (int i = 0; i < n; i++) _acc[i] += s.Samples.Dequeue();
                if (n > 0) any = true;
                if (s.Samples.Count == 0) s.Primed = false;
            }
        }
        if (!any) return false;
        for (int i = 0; i < FrameSamples; i++) frame[i] = (short)Math.Clamp(_acc[i], short.MinValue, short.MaxValue);
        return true;
    }
}
