using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Cli;

/// <summary>
/// Full Shell Access 的轻量自省确认门禁：
/// 1. 首次调用某类操作时先不执行，返回一次性 <c>confirm_token</c> 让 AI 自行 double check 是否确为用户意图；
/// 2. AI 附带同一 <c>confirm_token</c> 重发后立即执行，并在短时间内（默认 5 分钟）自动放行同类操作，减少重复确认；
/// 3. Downloads / Desktop 不算敏感路径（归为普通操作）；系统级路径（含读取）与个人敏感路径各自独立归类，触发专门的 double check 提示。
/// </summary>
public sealed class ShellDoubleCheck
{
    public static readonly TimeSpan DefaultApprovalWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultChallengeTtl = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _approvalWindow;
    private readonly TimeSpan _challengeTtl;
    private readonly Func<DateTimeOffset> _nowUtc;
    private readonly ConcurrentDictionary<string, PendingChallenge> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _approvedUntil = new(StringComparer.Ordinal);

    public ShellDoubleCheck(TimeSpan? approvalWindow = null, TimeSpan? challengeTtl = null, Func<DateTimeOffset>? nowUtc = null)
    {
        _approvalWindow = approvalWindow ?? DefaultApprovalWindow;
        _challengeTtl = challengeTtl ?? DefaultChallengeTtl;
        _nowUtc = nowUtc ?? (() => DateTimeOffset.UtcNow);
    }

    public sealed record CheckOutcome(bool Allowed, string? ConfirmToken = null, string? Prompt = null, string Category = "general");

    private sealed record PendingChallenge(string Token, string Command, string? Cwd, string CategoryKey, DateTimeOffset ExpiresAtUtc);

    private sealed record CommandClassification(string CategoryKey, string LabelZh, string LabelEn);

    /// <summary>校验本次 shell / CLI 调用是否可直接放行；返回 Allowed=false 时应把 Prompt 返回给 AI 让其 double check。</summary>
    public CheckOutcome Check(string command, string? cwd, string? confirmToken, bool admin, string toolName = "shell")
    {
        var now = _nowUtc();
        PruneExpired(now);

        var cls = Classify(command, cwd, admin);

        // 1. 若携带了 confirm_token，核对是否与待确认挑战匹配
        if (!string.IsNullOrWhiteSpace(confirmToken))
        {
            var token = confirmToken.Trim();
            if (_pending.TryGetValue(token, out var pending)
                && pending.ExpiresAtUtc > now
                && string.Equals(pending.Command, command, StringComparison.Ordinal)
                && string.Equals(NormalizeCwd(pending.Cwd), NormalizeCwd(cwd), StringComparison.Ordinal))
            {
                _pending.TryRemove(token, out _);
                _approvedUntil[pending.CategoryKey] = now + _approvalWindow;
                return new CheckOutcome(true, Category: pending.CategoryKey);
            }
        }

        // 2. 同类操作在短时间窗口内已由 AI 确认过，直接放行
        if (_approvedUntil.TryGetValue(cls.CategoryKey, out var until) && until > now)
        {
            return new CheckOutcome(true, Category: cls.CategoryKey);
        }

        // 3. 生成一次性挑战，请 AI 自行 double check
        string newToken = "chk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        _pending[newToken] = new PendingChallenge(newToken, command, cwd, cls.CategoryKey, now + _challengeTtl);

        int minutes = Math.Max(1, (int)Math.Round(_approvalWindow.TotalMinutes));
        string paramHintZh = toolName == "shell" ? "保持 command 与 cwd 不变" : "保持原参数与 cwd 不变";
        string paramHintEn = toolName == "shell" ? "the same command and cwd" : "the same arguments and cwd";
        string prompt = Tr(
            $"[需要 Double Check] 该命令属于「{cls.LabelZh}」。\n" +
            $"请在执行前自行核对一次：\n" +
            $"1. 该操作（含目标路径与影响范围）是否确实是用户当前任务明确要求的？\n" +
            $"2. 如果确认需要执行，请{paramHintZh}，重新调用 {toolName} 并带上 confirm_token=\"{newToken}\"（可选填写 reason 说明原因）。\n" +
            $"3. 确认后，同类操作在 {minutes} 分钟内将自动放行，无需重复确认。如不确定或非用户明确要求，请先停止并询问用户。",
            $"[Double Check Required] This command falls under \"{cls.LabelEn}\".\n" +
            $"Please double check before running:\n" +
            $"1. Is this action (including target paths and impact) explicitly required by the user's current request?\n" +
            $"2. If confirmed, re-run the same {toolName} call with {paramHintEn} plus confirm_token=\"{newToken}\" (and optionally a brief reason).\n" +
            $"3. Once confirmed, similar operations will be auto-approved for {minutes} minutes. If unsure or not requested by the user, stop and ask the user first.");

        return new CheckOutcome(false, newToken, prompt, cls.CategoryKey);
    }

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var kv in _pending)
        {
            if (kv.Value.ExpiresAtUtc <= now) _pending.TryRemove(kv.Key, out _);
        }
        foreach (var kv in _approvedUntil)
        {
            if (kv.Value <= now) _approvedUntil.TryRemove(kv.Key, out _);
        }
    }

    private static string NormalizeCwd(string? cwd) => (cwd ?? string.Empty).Trim();

    /// <summary>
    /// 按风险与路径特征归类（用于短时间同类放行）。
    /// 注意：Downloads / Desktop 不视为敏感路径，归入普通操作。
    /// </summary>
    internal static string ClassifyCategory(string command, string? cwd, bool admin = false) =>
        Classify(command, cwd, admin).CategoryKey;

    private static CommandClassification Classify(string command, string? cwd, bool admin)
    {
        string combined = string.IsNullOrWhiteSpace(cwd) ? command : $"{cwd}\n{command}";
        bool isDestructive = DestructiveRegex.IsMatch(command);
        bool isSystemPath = SystemPathRegex.IsMatch(combined);

        if (isSystemPath)
        {
            bool isWrite = isDestructive || WriteIntentRegex.IsMatch(command);
            if (isWrite)
            {
                return new CommandClassification(
                    admin ? "system:write:admin" : "system:write",
                    admin ? "系统级路径修改（管理员权限）" : "系统级路径修改",
                    admin ? "system-level path modification (admin)" : "system-level path modification");
            }
            return new CommandClassification(
                "system:read",
                "系统级路径读取",
                "system-level path read");
        }

        if (isDestructive)
        {
            return new CommandClassification(
                admin ? "destructive:admin" : "destructive",
                admin ? "删除或高影响操作（管理员权限）" : "删除或高影响操作",
                admin ? "destructive or high-impact operation (admin)" : "destructive or high-impact operation");
        }

        // Downloads 和 Desktop 明确不算敏感路径：剥离后再检测敏感目录（如 Documents / .ssh / 凭据等）
        string withoutSafeUserDirs = NonSensitiveUserDirRegex.Replace(combined, " ");
        if (CredentialPathRegex.IsMatch(withoutSafeUserDirs))
        {
            return new CommandClassification(
                "sensitive:credentials",
                "凭据或敏感配置路径访问",
                "credential or sensitive config path access");
        }
        if (DocumentsPathRegex.IsMatch(withoutSafeUserDirs))
        {
            return new CommandClassification(
                "sensitive:documents",
                "个人文档路径访问",
                "personal documents path access");
        }

        if (admin)
        {
            return new CommandClassification(
                "general:admin",
                "管理员权限命令",
                "admin-privileged command");
        }

        return new CommandClassification(
            "general",
            "常规 Shell 操作",
            "general shell operation");
    }

    // Downloads / Desktop（中英文）显式排除在敏感路径之外
    private static readonly Regex NonSensitiveUserDirRegex = new(
        @"(?:^|[\\/\s""'=:])(?:downloads|desktop|下载|桌面)(?=$|[\\/\s""';|,])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 系统级路径（Windows / Linux / macOS）
    private static readonly Regex SystemPathRegex = new(
        @"(?:[a-z]:[\\/]+(?:windows|program files(?:\s*\(x86\))?|programdata|system volume information)\b|" +
        @"\b(?:system32|syswow64|hklm:|hkcr:|hkey_local_machine|hkey_classes_root)\b|" +
        @"(?:^|[\s""'=:])/(?:etc|usr|bin|sbin|boot|sys|proc|lib|lib64|system|library|private/etc)(?:/|$|[\s""';|]))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 凭据与敏感配置目录
    private static readonly Regex CredentialPathRegex = new(
        @"(?:^|[\\/\s""'=:])(?:\.ssh|\.aws|\.kube|\.gnupg|\.docker|\.npmrc|\.pypirc|\.netrc|credentials?)(?=$|[\\/\s""';|,])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 个人文档目录（不含 Downloads / Desktop）
    private static readonly Regex DocumentsPathRegex = new(
        @"(?:^|[\\/\s""'=:])(?:documents|my documents|文档)(?=$|[\\/\s""';|,])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 常见删除 / 高影响动词
    private static readonly Regex DestructiveRegex = new(
        @"(?:^|[;&|\s])(?:rm|rmdir|del|erase|rd|remove-item|clear-content|format-volume|format|diskpart|mkfs|dd|shutdown|reboot|restart-computer|stop-computer|stop-process|taskkill|kill|pkill|reg\s+delete|sc\s+delete|takeown|icacls|chmod|chown)(?=$|[\s;|\-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 写/修改意图（用于区分系统级路径读取 vs 修改）
    private static readonly Regex WriteIntentRegex = new(
        @"(?:>>?|\b(?:set-content|add-content|out-file|new-item|move-item|copy-item|rename-item|set-itemproperty|new-itemproperty|reg\s+add|mv|cp|tee|sed\s+-i|touch|mkdir|install)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
}
