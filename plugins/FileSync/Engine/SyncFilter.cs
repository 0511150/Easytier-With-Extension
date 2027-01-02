using System.Text.RegularExpressions;

namespace FileSyncPlugin.Engine;

/// <summary>
/// 忽略/仅同步规则匹配器：
/// - 逗号或换行分隔；
/// - 以 <c>/</c> 结尾视为目录规则（如 <c>debug/</c>、<c>node_modules/</c>、<c>a/b/</c>）；
/// - 支持 <c>*</c>、<c>?</c>、<c>**</c> 通配符；
/// - 始终自动忽略内部目录 <c>.filesync_backup/</c>、<c>.filesync_tmp/</c> 与临时后缀。
/// </summary>
public sealed class SyncFilter
{
    private static readonly string[] BuiltInIgnorePatterns =
    [
        ".filesync_backup/",
        ".filesync_tmp/",
        "*.filesync.part",
        "*.filesync.meta.json"
    ];

    private readonly List<Rule> _ignoreRules;
    private readonly List<Rule> _includeRules;
    private readonly bool _caseInsensitive;

    public SyncFilter(string? ignoreSpec, string? includeSpec, bool? caseInsensitive = null)
    {
        _caseInsensitive = caseInsensitive ?? OperatingSystem.IsWindows();
        _ignoreRules = [.. BuiltInIgnorePatterns.Select(p => Compile(p, _caseInsensitive))];
        foreach (var raw in SplitRules(ignoreSpec))
            _ignoreRules.Add(Compile(raw, _caseInsensitive));

        _includeRules = [];
        foreach (var raw in SplitRules(includeSpec))
            _includeRules.Add(Compile(raw, _caseInsensitive));
    }

    public int UserIgnoreCount => Math.Max(0, _ignoreRules.Count - BuiltInIgnorePatterns.Length);
    public int IncludeCount => _includeRules.Count;

    public static IReadOnlyList<string> SplitRules(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return [];
        return spec.Split([',', '，', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.Replace('\\', '/'))
            .Where(s => s.Length > 0)
            .ToList();
    }

    /// <summary>判断某个相对路径（正斜杠）是否应当参与同步。</summary>
    public bool ShouldInclude(string relPath)
    {
        string norm = relPath.Replace('\\', '/').TrimStart('/');
        if (norm.Length == 0) return false;

        foreach (var rule in _ignoreRules)
        {
            if (rule.MatchesFile(norm)) return false;
        }

        if (_includeRules.Count == 0) return true;

        foreach (var rule in _includeRules)
        {
            if (rule.MatchesFile(norm)) return true;
        }
        return false;
    }

    /// <summary>判断某个相对目录路径是否被目录忽略规则剪枝（可跳过整个子树遍历）。</summary>
    public bool ShouldSkipDirectory(string relDirPath)
    {
        string norm = relDirPath.Replace('\\', '/').Trim('/');
        if (norm.Length == 0) return false;

        foreach (var rule in _ignoreRules)
        {
            if (rule.IsDirectory && rule.MatchesDirectory(norm)) return true;
        }
        return false;
    }

    private static Rule Compile(string raw, bool caseInsensitive)
    {
        string p = raw.Replace('\\', '/').Trim();
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];

        bool isDir = p.EndsWith('/');
        p = p.Trim('/');
        var options = RegexOptions.Compiled | RegexOptions.CultureInvariant;
        if (caseInsensitive) options |= RegexOptions.IgnoreCase;

        if (isDir)
        {
            // "debug/" 匹配任意层级的 debug 目录；"src/bin/" 仅匹配根部 src/bin
            bool anchored = p.Contains('/');
            string core = GlobToRegexBody(p);
            string pattern = anchored
                ? $"^{core}(/|$)"
                : $"(^|/){core}(/|$)";
            return new Rule(true, new Regex(pattern, options));
        }
        else
        {
            bool anchored = p.Contains('/');
            string core = GlobToRegexBody(p);
            string pattern = anchored
                ? $"^{core}$"
                : $"(^|/){core}$";
            return new Rule(false, new Regex(pattern, options));
        }
    }

    private static string GlobToRegexBody(string glob)
    {
        var sb = new System.Text.StringBuilder(glob.Length * 2);
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    // "**/" 匹配零或多层目录
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i += 1;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        return sb.ToString();
    }

    private sealed record Rule(bool IsDirectory, Regex Pattern)
    {
        public bool MatchesFile(string relPath) => Pattern.IsMatch(relPath);
        public bool MatchesDirectory(string relDirPath) => Pattern.IsMatch(relDirPath + "/");
    }
}
