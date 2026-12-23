using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using EasyTierExt.App;
using EasyTierExt.Contracts.Localization;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>界面语言是全局状态：英文界面测试单独运行，不与其他（中文）测试并行。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnglishUiCollection
{
    public const string Name = "english-ui";
}

/// <summary>
/// 英文界面（3.0.3 起）：主程序各页面切到 English 后不应残留中文；
/// 设置 <c>EASYTIER_UI_SHOTS</c> 时保存各页面截图供人工查看。
/// </summary>
[Collection(EnglishUiCollection.Name)]
public sealed class EnglishUiTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"et_en_ui_{Guid.NewGuid():N}");

    public void Dispose()
    {
        Lang.Set(Lang.Zh);
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    /// <summary>允许出现的中文/汉字：语言选择项本身，以及用户数据（网络名等）。</summary>
    private static readonly string[] AllowedChinese = ["简体中文", "繁體中文", "日本語", "Follow System / 跟随系统", "Follow System / 跟隨系統", "Language / 语言", "Language / 語言"];

    private static bool HasCjk(string s) => s.Any(c => c is >= '一' and <= '鿿');

    /// <summary>页面上用户能看到的文字：文本、按钮、占位文字、悬停提示、开关文字、下拉项。</summary>
    private static IEnumerable<string> VisibleTexts(Control root)
    {
        foreach (var c in root.GetLogicalDescendants().OfType<Control>().Prepend(root))
        {
            if (!c.IsEffectivelyVisible) continue;
            if (c is TextBlock { Text: { Length: > 0 } t }) yield return t;
            if (c is TextBox { Watermark: { Length: > 0 } w }) yield return w;
            if (c is ContentControl { Content: string { Length: > 0 } s }) yield return s;
            if (c is ToggleSwitch ts)
            {
                if (ts.OnContent is string on) yield return on;
                if (ts.OffContent is string off) yield return off;
            }
            if (c is ItemsControl ic)
            {
                foreach (var item in ic.Items) if (item is string str && str.Length > 0) yield return str;
            }
            if (ToolTip.GetTip(c) is string tip && tip.Length > 0) yield return tip;
        }
    }

    private List<string> LeftoverChinese(Control root) =>
        VisibleTexts(root).Where(HasCjk).Where(t => !AllowedChinese.Contains(t)).Distinct().ToList();

    private static void Pump(Window window)
    {
        for (int i = 0; i < 10; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
        }
    }

    private void Shot(Window window, string name)
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, $"en-{name}.png"));
    }

    /// <summary>官方插件源指向本地索引：由仓库里各官方插件的清单生成（含 name_en / description_en），不依赖在线插件源。</summary>
    private void UseLocalOfficialStore(string dataRoot)
    {
        var entries = new List<EasyTierExt.Contracts.Models.RegistryPluginEntry>();
        foreach (var file in Directory.GetFiles(Path.Combine(SecurityHardeningTests.FindRepoRoot(), "plugins"), "manifest.json", SearchOption.AllDirectories))
        {
            var entry = System.Text.Json.JsonSerializer.Deserialize<EasyTierExt.Contracts.Models.RegistryPluginEntry>(File.ReadAllText(file))!;
            entry.Category = "网络工具";
            entries.Add(entry);
        }
        string registry = Path.Combine(_root, "registry.json");
        Directory.CreateDirectory(_root);
        File.WriteAllText(registry, System.Text.Json.JsonSerializer.Serialize(new EasyTierExt.Contracts.Models.RegistryIndex { SchemaVersion = 3, StoreName = "EasyTier", Plugins = entries }));
        var store = new EasyTierExt.HostCore.Configuration.ClientConfigStore(dataRoot);
        var config = store.Load();
        config.EnsureSourcesNormalized();
        config.MarketplaceSources.First(s => s.IsOfficial).Url = registry;
        store.Save(config);
    }

    [AvaloniaFact]
    public async Task MainPages_InEnglish_HaveNoChineseLeft()
    {
        Lang.Set(Lang.En);
        string dataRoot = Path.Combine(_root, "data");
        UseLocalOfficialStore(dataRoot);
        var window = new MainWindow(new MainWindowOptions { DataRootDirectory = dataRoot, StartBackgroundServices = false });
        window.Show();
        var leftovers = new Dictionary<string, List<string>>();
        try
        {
            window.UpdateNetworkIndicators(5);
            Assert.Contains("5", Assert.IsType<string>(ToolTip.GetTip(window.BrandNetworkRow)));
            Assert.False(window.StatusPill.IsVisible);
            window.StatusPill.SetAction(() => Task.CompletedTask, null);
            Assert.Equal("Pair devices", window.StatusPill.Content);
            window.StatusPill.SetAction(null, null);
            Assert.Equal("Resize sidebar", Avalonia.Automation.AutomationProperties.GetName(window.SidebarSplitter));
            Assert.Equal("Drag or use the left and right arrow keys to resize the sidebar", ToolTip.GetTip(window.SidebarSplitter));

            void Check(string page)
            {
                Pump(window);
                Shot(window, page);
                var left = LeftoverChinese(window);
                if (left.Count > 0) leftovers[page] = left;
            }

            window.NavigateTo("core:overview");
            Check("overview");
            Assert.DoesNotContain(window.GetLogicalDescendants().OfType<Control>(), c => c.Name == "SidebarLanguageHost");
            window.NavigateTo("core:quick");
            foreach (var (tab, name) in new[]
                     {
                         (MainWindow.NetworkTabGeneral, "config-general"),
                         (MainWindow.NetworkTabAdvanced, "config-advanced"),
                         (MainWindow.NetworkTabClient, "config-client"),
                         (MainWindow.NetworkTabLogs, "config-logs")
                     })
            {
                window.SelectNetworkConfigTab(tab);
                Check(name);
            }
            window.NavigateTo("market:main");
            for (int i = 0; i < 40 && VisibleTexts(window).Any(t => t.Contains("Loading", StringComparison.OrdinalIgnoreCase)); i++)
            {
                await Task.Delay(100);
                Pump(window);
            }
            Check("market");
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
        foreach (var (page, texts) in leftovers) output.WriteLine($"{page}: {string.Join(" | ", texts)}");
        Assert.True(leftovers.Count == 0, "English UI still shows Chinese:\n" + string.Join("\n", leftovers.Select(kv => $"{kv.Key}: {string.Join(" | ", kv.Value)}")));
    }

    [Fact]
    public void Lang_TrPickTerm_FollowCurrentLanguage()
    {
        Lang.Set(Lang.Zh);
        Assert.Equal("保存", Lang.Tr("保存", "Save"));
        Assert.Equal("名称", Lang.Pick("名称", "Name"));
        Assert.Equal("公用网络", Lang.Term("公用网络"));
        Lang.Set(Lang.En);
        Assert.Equal("Save", Lang.Tr("保存", "Save"));
        Assert.Equal("Name", Lang.Pick("名称", "Name"));
        Assert.Equal("名称", Lang.Pick("名称", null));
        Assert.Equal("Public network", Lang.Term("公用网络"));
        Assert.Equal("自定义", Lang.Term("自定义"));
        Assert.Equal(Lang.En, Lang.Resolve("EN"));
        Assert.Equal(Lang.Zh, Lang.Resolve("zh"));
    }

    [Fact]
    public void LanguageSetting_DefaultsToAuto()
    {
        var root = Path.Combine(_root, "cfg");
        Assert.Equal(Lang.Auto, EasyTierExt.HostCore.Configuration.ClientConfigStore.ReadLanguageSetting(root));
        var store = new EasyTierExt.HostCore.Configuration.ClientConfigStore(root);
        var cfg = store.Load();
        Assert.Equal(Lang.Auto, cfg.Language);
        Assert.Equal(Lang.Auto, EasyTierExt.HostCore.Configuration.ClientConfigStore.ReadLanguageSetting(root));
        cfg.Language = null;
        store.Save(cfg);
        Assert.Equal(Lang.Auto, EasyTierExt.HostCore.Configuration.ClientConfigStore.ReadLanguageSetting(root));
        Assert.Equal(Lang.Auto, store.Load().EffectiveLanguage);
    }

    [Fact]
    public void FollowSystemLabel_KeepsEnglishAndSystemLanguage_OrChineseForEnglishSystem()
    {
        Assert.Equal("Follow System / 跟随系统", MainWindow.FormatAutoLanguageLabel(new System.Globalization.CultureInfo("en-US")));
        Assert.Equal("Follow System / 跟随系统", MainWindow.FormatAutoLanguageLabel(new System.Globalization.CultureInfo("zh-CN")));
        Assert.Equal("Follow System / 跟隨系統", MainWindow.FormatAutoLanguageLabel(new System.Globalization.CultureInfo("zh-TW")));
        Assert.Equal("Follow System / システムに従う", MainWindow.FormatAutoLanguageLabel(new System.Globalization.CultureInfo("ja-JP")));
        Assert.Equal("Follow System / 시스템 설정 따르기", MainWindow.FormatAutoLanguageLabel(new System.Globalization.CultureInfo("ko-KR")));
        Assert.Equal("Follow System / Suivre le système", MainWindow.FormatAutoLanguageLabel(new System.Globalization.CultureInfo("fr-FR")));
        Assert.Equal("Follow System / System folgen", MainWindow.FormatAutoLanguageLabel(new System.Globalization.CultureInfo("de-DE")));

        Assert.Equal("Language / 语言", MainWindow.FormatLanguageRowLabel(new System.Globalization.CultureInfo("en-US")));
        Assert.Equal("Language / 语言", MainWindow.FormatLanguageRowLabel(new System.Globalization.CultureInfo("zh-CN")));
        Assert.Equal("Language / 語言", MainWindow.FormatLanguageRowLabel(new System.Globalization.CultureInfo("zh-TW")));
        Assert.Equal("Language / 言語", MainWindow.FormatLanguageRowLabel(new System.Globalization.CultureInfo("ja-JP")));
    }

    [Fact]
    public void MultiLanguage_ResolveAndTranslate_KeepsAllSimplifiedChineseUntouched()
    {
        // 所有简体中文区域（含新加坡 zh-SG / zh-Hans-SG、马来西亚 zh-MY）均解析为简体中文且不做任何修改
        foreach (var cultureName in new[] { "zh", "zh-CN", "zh-SG", "zh-Hans", "zh-Hans-CN", "zh-Hans-SG", "zh-MY" })
        {
            Assert.Equal(Lang.Zh, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo(cultureName)));
            Assert.Equal(Lang.Zh, Lang.Resolve(cultureName));
        }
        Lang.Set(Lang.Zh);
        Assert.Equal("默认软件网络配置", Lang.Tr("默认软件网络配置", "Default software network config"));
        Assert.False(Lang.IsEnglish);

        // 繁体中文区域解析为 zh-hant 并转换为繁體中文
        foreach (var cultureName in new[] { "zh-TW", "zh-HK", "zh-MO", "zh-Hant", "zh-Hant-TW", "zh-Hant-HK" })
        {
            Assert.Equal(Lang.ZhHant, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo(cultureName)));
            Assert.Equal(Lang.ZhHant, Lang.Resolve(cultureName));
        }
        Lang.Set(Lang.ZhHant);
        Assert.Equal("預設軟體網路設定", Lang.Tr("默认软件网络配置", "Default software network config"));
        Assert.Equal("外掛中心", Lang.Tr("插件中心", "Plugin Center"));
        Assert.False(Lang.IsEnglish);

        // 其他语言自动识别与翻译
        Assert.Equal(Lang.Ja, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo("ja-JP")));
        Assert.Equal(Lang.Ko, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo("ko-KR")));
        Assert.Equal(Lang.Ru, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo("ru-RU")));
        Assert.Equal(Lang.De, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo("de-DE")));
        Assert.Equal(Lang.Fr, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo("fr-FR")));
        Assert.Equal(Lang.Es, Lang.Resolve(Lang.Auto, new System.Globalization.CultureInfo("es-ES")));

        Lang.Set(Lang.Ja);
        Assert.Equal("概要", Lang.Tr("网络概览", "Overview"));
        Assert.Equal("プラグインセンター", Lang.Tr("插件中心", "Plugin Center"));
        Assert.True(Lang.IsEnglish);

        Lang.Set(Lang.Ko);
        Assert.Equal("개요", Lang.Tr("网络概览", "Overview"));

        Lang.Set(Lang.Ru);
        Assert.Equal("Обзор", Lang.Tr("网络概览", "Overview"));

        Lang.Set(Lang.De);
        Assert.Equal("Übersicht", Lang.Tr("网络概览", "Overview"));

        Lang.Set(Lang.Fr);
        Assert.Equal("Aperçu", Lang.Tr("网络概览", "Overview"));

        Lang.Set(Lang.Es);
        Assert.Equal("Resumen", Lang.Tr("网络概览", "Overview"));
    }
}
