using EasyTierExt.PluginKit.Setup;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// 查找 ffmpeg / ffprobe。顺序：环境变量 <see cref="OverrideVariable"/> 指定的路径 → 插件随包 <c>native/bin</c> → PATH → 常见安装目录。
/// macOS 上从访达 / 程序坞启动的 GUI 程序不继承 shell 的 PATH，Homebrew 的 /opt/homebrew/bin（Apple 芯片）与 /usr/local/bin（Intel）必须单独查找；
/// Linux 上额外查找 /usr/bin 与 /snap/bin（snap 安装的 ffmpeg）。
/// </summary>
public static class FfmpegLocator
{
    /// <summary>可选：直接指定 ffmpeg 可执行文件的完整路径（调试或非常规安装位置）。</summary>
    public const string OverrideVariable = "EASYTIER_FFMPEG";

    /// <summary>PATH 之后追加查找的目录（Unix）。</summary>
    public static readonly IReadOnlyList<string> ExtraUnixDirectories = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/snap/bin"];

    /// <summary>在当前环境中查找 <paramref name="toolName"/>（"ffmpeg" 或 "ffprobe"），找不到返回 null。</summary>
    public static string? Find(string toolName = "ffmpeg") => Resolve(
        toolName,
        Environment.GetEnvironmentVariable("PATH"),
        toolName == "ffmpeg" ? Environment.GetEnvironmentVariable(OverrideVariable) : null,
        OperatingSystem.IsWindows(),
        IsExecutableFile,
        [BundledNative.BinDirectory]);

    /// <summary>
    /// 纯函数：按顺序返回第一个满足 <paramref name="isExecutable"/> 的候选路径。
    /// <paramref name="overridePath"/> 非空时优先检查它（不存在时继续按常规顺序查找）。
    /// </summary>
    public static string? Resolve(
        string toolName,
        string? pathVariable,
        string? overridePath,
        bool isWindows,
        Func<string, bool> isExecutable,
        IEnumerable<string>? bundledDirectories = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(isExecutable);

        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var trimmed = overridePath.Trim().Trim('"');
            if (SafeCheck(isExecutable, trimmed))
            {
                return trimmed;
            }
        }

        foreach (var candidate in CandidatePaths(toolName, pathVariable, isWindows, bundledDirectories))
        {
            if (SafeCheck(isExecutable, candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>纯函数：候选路径（<paramref name="bundledDirectories"/> 在前，再 PATH 各目录，最后 <see cref="ExtraUnixDirectories"/>；去重，忽略空项与相对路径）。</summary>
    public static IReadOnlyList<string> CandidatePaths(
        string toolName,
        string? pathVariable,
        bool isWindows,
        IEnumerable<string>? bundledDirectories = null)
    {
        char separator = isWindows ? ';' : ':';
        string fileName = isWindows && !toolName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? toolName + ".exe" : toolName;
        var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var result = new List<string>();

        void Add(string directory)
        {
            var dir = directory.Trim().Trim('"');
            if (dir.Length == 0) return;
            bool rooted = isWindows ? Path.IsPathFullyQualified(dir) : dir.StartsWith('/');
            if (!rooted) return;
            dir = dir.TrimEnd(isWindows ? ['\\', '/'] : ['/']);
            if (dir.Length == 0) dir = "/";
            string full = isWindows ? dir + "\\" + fileName : (dir == "/" ? "/" + fileName : dir + "/" + fileName);
            if (seen.Add(full)) result.Add(full);
        }

        if (bundledDirectories is not null)
        {
            foreach (var dir in bundledDirectories)
            {
                if (!string.IsNullOrEmpty(dir)) Add(dir);
            }
        }

        if (!string.IsNullOrEmpty(pathVariable))
        {
            foreach (var part in pathVariable.Split(separator))
            {
                Add(part);
            }
        }

        if (!isWindows)
        {
            foreach (var dir in ExtraUnixDirectories)
            {
                Add(dir);
            }
        }
        return result;
    }

    /// <summary>文件存在且（Unix 上）有执行权限。</summary>
    public static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeCheck(Func<string, bool> isExecutable, string path)
    {
        try
        {
            return isExecutable(path);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 进程内共享的 ffmpeg 探测结果。首次使用时查找并探测；<see cref="Refresh"/> 重新探测（用户装好 ffmpeg 后重新进入页面即可生效）。
/// </summary>
public sealed class FfmpegToolchain
{
    private readonly Func<string?> _locate;
    private readonly Func<string, FfmpegInfo?> _probe;
    private readonly object _lock = new();
    private FfmpegInfo? _info;
    private bool _probed;

    public FfmpegToolchain(Func<string?>? locate = null, Func<string, FfmpegInfo?>? probe = null)
    {
        _locate = locate ?? (() => FfmpegLocator.Find());
        _probe = probe ?? (path => FfmpegProbe.Probe(path, TimeSpan.FromSeconds(5)));
    }

    public static FfmpegToolchain Shared { get; } = new();

    /// <summary>当前 ffmpeg；未安装或无法运行时为 null。首次调用会运行几次 ffmpeg（约数十毫秒）。</summary>
    public FfmpegInfo? Get()
    {
        lock (_lock)
        {
            if (!_probed)
            {
                _info = LocateAndProbe();
                _probed = true;
            }
            return _info;
        }
    }

    /// <summary>重新查找与探测（只在上次没找到、或找到的文件已不存在时才真正重跑）。</summary>
    public FfmpegInfo? Refresh(bool force = false)
    {
        lock (_lock)
        {
            if (force || !_probed || _info is null || !File.Exists(_info.Path))
            {
                _info = LocateAndProbe();
                _probed = true;
            }
            return _info;
        }
    }

    private FfmpegInfo? LocateAndProbe()
    {
        try
        {
            var path = _locate();
            return path is null ? null : _probe(path);
        }
        catch
        {
            return null;
        }
    }
}
