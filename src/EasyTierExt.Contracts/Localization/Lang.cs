using System.Globalization;

namespace EasyTierExt.Contracts.Localization;

/// <summary>
/// 界面语言（主程序 3.0.3 起，3.2.14 扩展多语言）：简体中文、繁體中文、English、日本語、한국어、Русский、Deutsch、Français、Español。
/// 简体中文（包含中国大陆 zh-CN、新加坡 zh-SG、马来西亚 zh-MY、zh-Hans 等所有简体区域）不做任何修改，原样显示简体中文；
/// 繁体中文（zh-TW、zh-HK、zh-MO、zh-Hant 等）自动转换为繁體中文；其他支持语言按内置词典显示，未覆盖项回退 English。
/// </summary>
public static class Lang
{
    /// <summary>主程序传给插件进程的语言代码（如 <c>zh</c> / <c>zh-hant</c> / <c>en</c> / <c>ja</c> 等）。</summary>
    public const string EnvVar = "EASYTIER_LANG";

    public const string Zh = "zh";
    public const string ZhHant = "zh-hant";
    public const string En = "en";
    public const string Ja = "ja";
    public const string Ko = "ko";
    public const string Ru = "ru";
    public const string De = "de";
    public const string Fr = "fr";
    public const string Es = "es";

    /// <summary>设置值：跟随系统。</summary>
    public const string Auto = "auto";

    private static volatile string _current = ParseEnvOrDefault(Environment.GetEnvironmentVariable(EnvVar));

    private static string ParseEnvOrDefault(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Zh;
        return TryNormalizeExplicit(raw) ?? Zh;
    }

    /// <summary>当前是否为非中文界面（用于插件较宽控件与英文标点兼容）。</summary>
    public static bool IsEnglish => _current is not (Zh or ZhHant);

    /// <summary>当前语言代码（<see cref="Zh"/> / <see cref="ZhHant"/> / <see cref="En"/> / <see cref="Ja"/> / <see cref="Ko"/> / <see cref="Ru"/> / <see cref="De"/> / <see cref="Fr"/> / <see cref="Es"/>）。</summary>
    public static string Current => _current;

    /// <summary>设置当前语言（支持所有语言代码或 <see cref="Auto"/>，未知值按 <see cref="Auto"/>）。</summary>
    public static void Set(string? language) => _current = Resolve(language);

    /// <summary>把设置值换成实际语言：<see cref="Auto"/> 或未知值按系统界面语言。</summary>
    public static string Resolve(string? setting, CultureInfo? culture = null)
    {
        if (TryNormalizeExplicit(setting) is { } explicitLang) return explicitLang;
        return ResolveFromCulture(culture ?? CultureInfo.CurrentUICulture);
    }

    private static string? TryNormalizeExplicit(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting)) return null;
        string s = setting.Trim().Replace('_', '-').ToLowerInvariant();
        if (s == Auto) return null;

        if (s == Zh || s == "zh-hans" || s == "zh-chs" || s.StartsWith("zh-hans-", StringComparison.Ordinal)
            || s is "zh-cn" or "zh-sg" or "zh-my")
            return Zh;

        if (s == ZhHant || s == "zh-cht" || s.StartsWith("zh-hant-", StringComparison.Ordinal)
            || s is "zh-tw" or "zh-hk" or "zh-mo")
            return ZhHant;

        if (s.StartsWith("zh-", StringComparison.Ordinal))
            return Zh;

        if (s == En || s.StartsWith("en-", StringComparison.Ordinal)) return En;
        if (s == Ja || s.StartsWith("ja-", StringComparison.Ordinal)) return Ja;
        if (s == Ko || s.StartsWith("ko-", StringComparison.Ordinal)) return Ko;
        if (s == Ru || s.StartsWith("ru-", StringComparison.Ordinal)) return Ru;
        if (s == De || s.StartsWith("de-", StringComparison.Ordinal)) return De;
        if (s == Fr || s.StartsWith("fr-", StringComparison.Ordinal)) return Fr;
        if (s == Es || s.StartsWith("es-", StringComparison.Ordinal)) return Es;
        return null;
    }

    private static string ResolveFromCulture(CultureInfo culture)
    {
        string name = culture.Name.Replace('_', '-');
        if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            // 仅明确的繁体区域走繁體中文；新加坡简体 (zh-SG / zh-Hans-SG)、马来西亚简体 (zh-MY) 等全部简体区域一律走简体中文
            bool isTraditional = name.Contains("Hant", StringComparison.OrdinalIgnoreCase)
                                 || name.Contains("CHT", StringComparison.OrdinalIgnoreCase)
                                 || name.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
                                 || name.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)
                                 || name.Equals("zh-MO", StringComparison.OrdinalIgnoreCase)
                                 || name.StartsWith("zh-TW-", StringComparison.OrdinalIgnoreCase)
                                 || name.StartsWith("zh-HK-", StringComparison.OrdinalIgnoreCase)
                                 || name.StartsWith("zh-MO-", StringComparison.OrdinalIgnoreCase);
            return isTraditional ? ZhHant : Zh;
        }

        return culture.TwoLetterISOLanguageName.ToLowerInvariant() switch
        {
            "ja" => Ja,
            "ko" => Ko,
            "ru" => Ru,
            "de" => De,
            "fr" => Fr,
            "es" => Es,
            _ => En
        };
    }

    /// <summary>按当前语言选择文字。简体中文原样返回 <paramref name="zh"/>，不做任何修改。</summary>
    public static string Tr(string zh, string en) => _current switch
    {
        Zh => zh,
        ZhHant => TraditionalChinese.Convert(zh),
        En => en,
        var code => LangTranslations.TryTranslate(code, en) ?? en
    };

    /// <summary>非中文时优先用 <paramref name="en"/>（为空时退回 <paramref name="zh"/>），用于插件清单等可选的英文字段。</summary>
    public static string Pick(string zh, string? en) => _current switch
    {
        Zh => zh,
        ZhHant => TraditionalChinese.Convert(zh),
        En => !string.IsNullOrWhiteSpace(en) ? en : zh,
        var code => !string.IsNullOrWhiteSpace(en) ? (LangTranslations.TryTranslate(code, en) ?? en) : zh
    };

    /// <summary>插件分类、标签等约定词的本地化；未知的原样返回。</summary>
    public static string Term(string zh)
    {
        if (_current == Zh) return zh;
        if (_current == ZhHant) return TraditionalChinese.Convert(zh);
        string en = zh switch
        {
            "公用网络" => "Public network",
            "专用网络" => "Private network",
            "无需内网" or "无需网络" => "No network required",
            "扩展工具" => "Extensions",
            "效率工具" => "Productivity",
            "远程协作" => "Collaboration",
            "网络工具" => "Network tools",
            "全部分类" => "All categories",
            _ => zh
        };
        if (_current == En) return en;
        return LangTranslations.TryTranslate(_current, en) ?? en;
    }

    /// <summary>切换目标语言时的重启确认文案。</summary>
    public static (string Message, string ConfirmButton) RestartPrompt(string targetLang) =>
        LangTranslations.RestartPromptFor(targetLang);
}
