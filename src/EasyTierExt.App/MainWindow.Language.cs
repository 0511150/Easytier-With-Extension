using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using EasyTierExt.Contracts.Localization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 界面语言（3.0.3 起）：客户端设置里选择“跟随系统 / 简体中文 / English”。语言在启动时确定（<see cref="Program"/>），
/// 切换后重启界面生效：核心继续运行，新界面接管（与在线更新后的重启相同）；插件随主程序重启，按新语言显示。
/// </summary>
public partial class MainWindow
{
    /// <summary>语言选择框（测试用）。</summary>
    internal const string LanguageComboTag = "language-combo";

    /// <summary>新进程等待旧进程退出的参数：<c>--wait-pid &lt;pid&gt;</c>。</summary>
    internal const string WaitPidArg = "--wait-pid";

    /// <summary>完整重启软件后需要自动恢复连接的网络 ID 列表：<c>--reconnect-networks &lt;id1,id2,...&gt;</c>。</summary>
    internal const string ReconnectNetworksArg = "--reconnect-networks";

    /// <summary>切换语言后重启（测试中替换，不真正重启）。</summary>
    internal Func<Task>? RestartForLanguageOverride { get; set; }

    /// <summary>托盘“重启软件”完整重启（测试中替换，不真正重启）。</summary>
    internal Func<Task>? RestartAppOverride { get; set; }

    internal static List<string> ParseReconnectNetworksArg(string[] args)
    {
        int i = Array.IndexOf(args, ReconnectNetworksArg);
        if (i < 0 || i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
        {
            return [];
        }
        return args[i + 1]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    internal static string FormatAutoLanguageLabel(CultureInfo? culture = null)
    {
        var c = culture ?? CultureInfo.CurrentUICulture;
        string localized = GetLocalizedFollowSystem(c);
        return $"Follow System / {localized}";
    }

    internal static string FormatLanguageRowLabel(CultureInfo? culture = null)
    {
        var c = culture ?? CultureInfo.CurrentUICulture;
        string localized = GetLocalizedLanguageWord(c);
        return $"Language / {localized}";
    }

    private static bool IsTraditionalChinese(CultureInfo culture)
    {
        string name = culture.Name;
        return name.Contains("Hant", StringComparison.OrdinalIgnoreCase)
               || name.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
               || name.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)
               || name.Equals("zh-MO", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetLocalizedFollowSystem(CultureInfo culture)
    {
        string lang = culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (lang == "en") return "跟随系统";
        if (lang == "zh") return IsTraditionalChinese(culture) ? "跟隨系統" : "跟随系统";
        return lang switch
        {
            "ja" => "システムに従う",
            "ko" => "시스템 설정 따르기",
            "fr" => "Suivre le système",
            "de" => "System folgen",
            "es" => "Seguir al sistema",
            "pt" => "Seguir o sistema",
            "ru" => "Как в системе",
            "it" => "Segui sistema",
            "vi" => "Theo hệ thống",
            "th" => "ตามระบบ",
            "ar" => "اتباع النظام",
            "tr" => "Sistemi takip et",
            "pl" => "Zgodnie z systemem",
            "nl" => "Systeem volgen",
            "id" => "Ikuti sistem",
            "uk" => "Як у системі",
            _ => "跟随系统"
        };
    }

    private static string GetLocalizedLanguageWord(CultureInfo culture)
    {
        string lang = culture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (lang == "en") return "语言";
        if (lang == "zh") return IsTraditionalChinese(culture) ? "語言" : "语言";
        return lang switch
        {
            "ja" => "言語",
            "ko" => "언어",
            "fr" => "Langue",
            "de" => "Sprache",
            "es" => "Idioma",
            "pt" => "Idioma",
            "ru" => "Язык",
            "it" => "Lingua",
            "vi" => "Ngôn ngữ",
            "th" => "ภาษา",
            "ar" => "اللغة",
            "tr" => "Dil",
            "pl" => "Język",
            "nl" => "Taal",
            "id" => "Bahasa",
            "uk" => "Мова",
            _ => "语言"
        };
    }

    private static (string Value, string Label)[] GetLanguageOptions(CultureInfo? culture = null) =>
    [
        (Auto, FormatAutoLanguageLabel(culture)),
        (Zh, "简体中文"),
        (ZhHant, "繁體中文"),
        (En, "English"),
        (Ja, "日本語"),
        (Ko, "한국어"),
        (Ru, "Русский"),
        (De, "Deutsch"),
        (Fr, "Français"),
        (Es, "Español")
    ];

    private Control CreateLanguageRow()
    {
        var options = GetLanguageOptions();
        var combo = new ComboBox { MinWidth = 180, Tag = LanguageComboTag };
        foreach (var (_, label) in options) combo.Items.Add(label);
        string current = _config.EffectiveLanguage;
        int index = Array.FindIndex(options, o => string.Equals(o.Value, current, StringComparison.OrdinalIgnoreCase));
        combo.SelectedIndex = index < 0 ? 0 : index;
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0) return;
            string value = options[combo.SelectedIndex].Value;
            if (string.Equals(value, _config.EffectiveLanguage, StringComparison.OrdinalIgnoreCase)) return;
            _ = ApplyLanguageAsync(value);
        };
        // 标题始终保留英文 + 当前系统语言（英文系统时显示中文）：选错语言后也能找回来
        return OptionRow(FormatLanguageRowLabel(), combo, Tr("切换后重启界面生效，网络不会断开。", "Takes effect after the app restarts. Your networks stay connected."));
    }

    private async Task ApplyLanguageAsync(string value)
    {
        _config.Language = value;
        SaveConfig();
        string target = Resolve(value);
        if (target == Current) return;
        var (msg, confirmBtn) = RestartPrompt(target);
        bool restart = await ConfirmInWindowAsync(
            Tr("切换语言", "Switch language"),
            msg,
            confirmBtn);
        if (!restart)
        {
            ShowNotification(Tr("下次启动时切换语言", "The language changes the next time the app starts"));
            return;
        }
        await RestartForLanguageAsync();
    }

    /// <summary>重启界面：核心继续运行（新界面接管），插件随之重启。新进程等本进程退出后再启动。</summary>
    private async Task RestartForLanguageAsync()
    {
        if (RestartForLanguageOverride is { } over)
        {
            await over();
            return;
        }
        await RestartSelfProcessAsync(keepCoresRunning: true);
    }

    /// <summary>
    /// 完整重启整个软件（托盘“重启软件”）：彻底停止全部插件、统一端口网关、发现服务与 EasyTier 核心进程后重新启动；
    /// 重启前正在连接的网络会通过 <see cref="ReconnectNetworksArg"/> 在新进程启动时自动恢复连接。
    /// </summary>
    internal async Task RestartApplicationAsync()
    {
        if (RestartAppOverride is { } over)
        {
            await over();
            return;
        }
        await RestartSelfProcessAsync(keepCoresRunning: false);
    }

    private async Task RestartSelfProcessAsync(bool keepCoresRunning)
    {
        if (_isExitingForReal && _servicesDisposed)
        {
            return;
        }
        if (Environment.ProcessPath is not { Length: > 0 } exe)
        {
            ShowNotification(Tr("无法自动重启，请手动重新打开程序", "Couldn't restart automatically. Please reopen the app."), EasyTierExt.Contracts.Ipc.UiNotifySeverities.Error);
            return;
        }

        List<string> runningNetworkIds = [];
        if (!keepCoresRunning)
        {
            runningNetworkIds = _config.Networks
                .Where(n => _etManager.IsNetworkRunning(n.NetworkId))
                .Select(n => n.NetworkId)
                .ToList();
        }

        _isExitingForReal = true;
        if (keepCoresRunning)
        {
            _etManager.KeepCoresRunningOnDispose();
        }
        await DisposeServicesAsync();
        try
        {
            var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
            psi.ArgumentList.Add(WaitPidArg);
            psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (runningNetworkIds.Count > 0)
            {
                psi.ArgumentList.Add(ReconnectNetworksArg);
                psi.ArgumentList.Add(string.Join(",", runningNetworkIds));
            }
            Process.Start(psi);
        }
        catch
        {
            // 启动失败：照常退出，避免旧实例僵死
        }
        Close();
        ExitApplication();
    }
}
