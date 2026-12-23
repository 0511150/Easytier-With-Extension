using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 插件中心：官方 / 第三方商店、搜索与分类筛选、安装 / 更新 / 启停 / 卸载、本地导入与来源管理。
/// 插件源条目与已安装插件按平台标识（RID）判断能否在本机安装 / 启用。
/// </summary>
public sealed partial class MainWindow
{
    private const string MarketRoute = "market:main";
    private const string MarketTabOfficial = "official";
    private const string MarketTabThirdParty = "third_party";
    private const string MarketAllCategories = "__all__";
    private static readonly string[] NetworkCategories = ["公用网络", "专用网络", "无需网络"];

    private List<SourcedRegistryPlugin> _cachedOfficialItems = [];
    private List<SourcedRegistryPlugin> _cachedThirdPartyItems = [];

    /// <summary>
    /// 第三方插件里来源仍在、仍启用的那些：刷新期间移除或停用的来源，它的插件不再显示（刷新结果回来时也不会把它带回列表）。
    /// </summary>
    private List<SourcedRegistryPlugin> CurrentThirdPartyItems()
    {
        var live = _config.MarketplaceSources.Where(s => !s.IsOfficial && s.Enabled).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        return _cachedThirdPartyItems.Where(p => live.Contains(p.SourceId)).ToList();
    }
    private bool _registryLoaded;
    private bool _registryLoading;
    private bool _registryReloadRequested;
    private string _activeMarketTab = MarketTabOfficial;
    private string _marketSearchQuery = string.Empty;
    private string _marketSelectedCategory = MarketAllCategories;
    private StackPanel? _marketCardsContainer;
    private bool _suppressMarketFilterEvents;

    #region Marketplace Page

    private void RenderMarketplacePage()
    {
        var stack = new StackPanel { Spacing = 14 };

        // 1. 顶部：官方 / 第三方商店切换 + 操作按钮
        var topRow = new Grid { ColumnSpacing = 12 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabsBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 24,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        tabsBar.Children.Add(MarketCreateTabButton(MarketTabOfficial, Tr("官方商店", "Official Store")));
        tabsBar.Children.Add(MarketCreateTabButton(MarketTabThirdParty, Tr("第三方商店", "Third-party Stores")));

        var actionBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var sourceMgrBtn = UiIcons.IconButton(UiIconNames.Settings, Tr("来源管理", "Manage sources"));
        sourceMgrBtn.Click += (_, _) => MarketShowSourceManager(sourceMgrBtn);
        if (_sourceManagerPopup is { IsOpen: true })
        {
            // 页面重绘：浮层跟随新的按钮
            _sourceManagerPopup.PlacementTarget = sourceMgrBtn;
        }

        actionBar.Children.Add(CreateMarketUpdateAllButton());
        actionBar.Children.Add(sourceMgrBtn);
        Grid.SetColumn(tabsBar, 0);
        Grid.SetColumn(actionBar, 1);
        topRow.Children.Add(tabsBar);
        topRow.Children.Add(actionBar);
        stack.Children.Add(topRow);
        stack.Children.Add(new Border { Height = 1, Background = MarketBrush(40, 40, 46), Margin = new Thickness(0, -10, 0, 2) });

        // 2. 标题、搜索、分类、刷新放到顶栏 Plugin Center 右侧空白区域（PluginTitleSlot）
        var filterGrid = new Grid
        {
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(8, 0, 12, 0)
        };
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headingText = new TextBlock
        {
            Text = _activeMarketTab == MarketTabOfficial ? Tr("官方商店", "Official Store") : Tr("第三方商店", "Third-party Stores"),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = MarketBrush(209, 213, 219),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };

        var refreshBtn = UiIcons.IconButton(UiIconNames.Refresh, _registryLoading ? Tr("刷新中...", "Refreshing...") : Tr("刷新", "Refresh"), size: 30);
        refreshBtn.IsEnabled = !_registryLoading;
        refreshBtn.VerticalAlignment = VerticalAlignment.Center;
        refreshBtn.Click += (_, _) =>
        {
            if (!_registryLoading)
            {
                _ = LoadMarketplaceRegistryAsync();
            }
        };

        var searchBox = new TextBox
        {
            Watermark = Tr("搜索插件...", "Search plugins..."),
            Text = _marketSearchQuery,
            MinWidth = 120,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(10, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        searchBox.TextChanged += (_, _) =>
        {
            // TextChanged 异步触发（含初始赋值）：内容未变时不重复刷新
            var text = searchBox.Text ?? string.Empty;
            if (_suppressMarketFilterEvents || text == _marketSearchQuery) return;
            _marketSearchQuery = text;
            MarketRefreshCardsList();
        };

        var categories = NetworkCategories.ToList();

        var catCombo = new ComboBox
        {
            MinWidth = 136,
            Height = 30,
            MinHeight = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        catCombo.Items.Add(new ComboBoxItem { Content = Term("全部分类"), Tag = MarketAllCategories });
        foreach (var cat in categories)
        {
            catCombo.Items.Add(new ComboBoxItem { Content = Term(cat), Tag = cat });
        }

        _suppressMarketFilterEvents = true;
        try
        {
            var matchedIdx = categories.FindIndex(c => string.Equals(c, _marketSelectedCategory, StringComparison.OrdinalIgnoreCase));
            catCombo.SelectedIndex = matchedIdx >= 0 ? matchedIdx + 1 : 0;
            if (matchedIdx < 0) _marketSelectedCategory = MarketAllCategories;
        }
        finally
        {
            _suppressMarketFilterEvents = false;
        }

        catCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressMarketFilterEvents) return;
            if (catCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                _marketSelectedCategory = tag;
                MarketRefreshCardsList();
            }
        };

        Grid.SetColumn(headingText, 0);
        Grid.SetColumn(searchBox, 1);
        Grid.SetColumn(catCombo, 2);
        Grid.SetColumn(refreshBtn, 3);
        filterGrid.Children.Add(headingText);
        filterGrid.Children.Add(searchBox);
        filterGrid.Children.Add(catCombo);
        filterGrid.Children.Add(refreshBtn);
        PluginTitleSlot.Child = filterGrid;
        Controls.WindowChrome.ArrangeTitleTools(TopBarGrid, PluginStatusSlot, PluginTitleSlot, NotificationLayer);

        // 3. 插件卡片列表：上面的切换栏与搜索栏固定，只有列表滚动（3.0.4 起）
        _marketCardsContainer = new StackPanel { Spacing = 10 };

        if (!_registryLoaded && !_registryLoading)
        {
            _ = LoadMarketplaceRegistryAsync();
        }
        MarketRefreshCardsList();

        ContentHost.Children.Clear();
        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 14 };
        page.Children.Add(stack);
        var listScroll = new ScrollViewer { Content = _marketCardsContainer, Tag = MarketListScrollTag };
        Grid.SetRow(listScroll, 1);
        page.Children.Add(listScroll);
        ContentHost.Children.Add(page);
    }

    /// <summary>插件卡片列表的滚动区（测试用）。</summary>
    internal const string MarketListScrollTag = "market-list-scroll";

    private Border MarketCreateTabButton(string tabKey, string label)
    {
        bool active = _activeMarketTab == tabKey;
        var container = new StackPanel { Spacing = 6, Background = Brushes.Transparent };
        container.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 14,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = active ? MarketBrush(243, 244, 246) : MarketBrush(142, 146, 159)
        });
        container.Children.Add(new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(2),
            Background = active ? MarketBrush(124, 92, 255) : Brushes.Transparent
        });

        var wrapper = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(2, 4, 2, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = container
        };
        wrapper.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(wrapper).Properties.IsLeftButtonPressed)
            {
                return;
            }
            if (_activeMarketTab != tabKey)
            {
                _activeMarketTab = tabKey;
                _marketSelectedCategory = MarketAllCategories;
                RenderMarketplacePage();
            }
        };
        return wrapper;
    }

    private void MarketRefreshCardsList()
    {
        if (_marketCardsContainer is null) return;
        _marketJobViews.Clear();
        RefreshMarketUpdateAllButton();
        _marketCardsContainer.Children.Clear();

        if (!_registryLoaded && _registryLoading)
        {
            _marketCardsContainer.Children.Add(new TextBlock
            {
                Text = Tr("正在加载插件列表...", "Loading plugins..."),
                Foreground = MarketBrush(156, 163, 175),
                Margin = new Thickness(4, 12, 4, 4)
            });
            return;
        }

        var installed = _pluginManager.GetInstalledPlugins();
        var activeItems = _activeMarketTab == MarketTabOfficial ? _cachedOfficialItems : CurrentThirdPartyItems();
        var query = _marketSearchQuery.Trim();

        var filtered = activeItems
            .Select(item => (Item: item, Tags: MarketTagsOf(item.Entry, installed.FirstOrDefault(i =>
                string.Equals(i.Manifest.Id, item.Entry.Id, StringComparison.OrdinalIgnoreCase)))))
            .Where(x => MarketMatchesFilter(x.Item.Entry, _marketSelectedCategory, query, x.Tags))
            .OrderBy(x => NetworkRank(x.Tags, x.Item.Entry.Category))
            .Select(x => x.Item)
            .ToList();

        if (_activeMarketTab == MarketTabOfficial &&
            filtered.Count > 0 &&
            _config.MarketplaceSources.FirstOrDefault(s => s.IsOfficial)?.LastLoadFailed == true)
        {
            _marketCardsContainer.Children.Add(new TextBlock
            {
                Text = Tr("官方插件商店刷新失败（当前显示上次缓存的列表），请检查网络后点击右上角「刷新」重试。",
                    "Couldn't refresh the Official Store (showing the previously cached list). Check your network, then click Refresh at the top right."),
                TextWrapping = TextWrapping.Wrap,
                Foreground = MarketBrush(251, 191, 36),
                Margin = new Thickness(4, 4, 4, 8)
            });
        }

        if (_activeMarketTab == MarketTabThirdParty)
        {
            var failedSources = _config.MarketplaceSources
                .Where(s => !s.IsOfficial && s.Enabled && s.LastLoadFailed)
                .Select(s => string.IsNullOrWhiteSpace(s.Name) ? s.Url : s.Name)
                .ToList();
            if (failedSources.Count > 0)
            {
                _marketCardsContainer.Children.Add(new TextBlock
                {
                    Text = Tr($"以下插件源加载失败（网络不通或地址有误），其中的插件没有显示：{string.Join("、", failedSources)}。可点击右上角「刷新」重试。",
                        $"These plugin sources failed to load (no network or wrong address), so their plugins are not shown: {string.Join(", ", failedSources)}. Click Refresh at the top right to try again."),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = MarketBrush(251, 191, 36),
                    Margin = new Thickness(4, 4, 4, 8)
                });
            }
        }

        if (filtered.Count == 0)
        {
            if (_activeMarketTab == MarketTabThirdParty && !_config.MarketplaceSources.Any(s => !s.IsOfficial && s.Enabled))
            {
                var emptyCard = new Border
                {
                    Background = MarketBrush(30, 30, 35),
                    BorderBrush = MarketBrush(46, 46, 53),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(24)
                };
                var emptyStack = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
                emptyStack.Children.Add(new TextBlock
                {
                    Text = Tr("尚未添加或启用第三方插件源", "No third-party plugin sources added or enabled"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = MarketBrush(229, 231, 235),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                emptyStack.Children.Add(new TextBlock
                {
                    Text = Tr("点击右上角「来源管理」可订阅其他厂商或社区维护的插件仓库。", "Click Manage sources at the top right to subscribe to plugin stores from other vendors or the community."),
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    Foreground = MarketBrush(156, 163, 175),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                var openMgrBtn = new Button
                {
                    Content = Tr("⚙ 打开来源管理", "⚙ Manage sources"),
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                openMgrBtn.Click += (_, _) => MarketShowSourceManager(openMgrBtn);
                emptyStack.Children.Add(openMgrBtn);
                emptyCard.Child = emptyStack;
                _marketCardsContainer.Children.Add(emptyCard);
            }
            else
            {
                var officialFailed = _activeMarketTab == MarketTabOfficial
                    && string.IsNullOrEmpty(query)
                    && _marketSelectedCategory == MarketAllCategories
                    && (_config.MarketplaceSources.FirstOrDefault(s => s.IsOfficial)?.LastLoadFailed == true);
                _marketCardsContainer.Children.Add(new TextBlock
                {
                    Text = officialFailed
                        ? Tr("无法连接官方插件商店，请检查网络后点击右上角「刷新」重试", "Can't reach the Official Store. Check your network, then click Refresh at the top right.")
                        : Tr("暂无匹配的插件", "No matching plugins"),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = MarketBrush(107, 114, 128),
                    Margin = new Thickness(4, 12, 4, 4)
                });
            }
        }
        else
        {
            foreach (var item in filtered)
            {
                var inst = installed.FirstOrDefault(i => string.Equals(i.Manifest.Id, item.Entry.Id, StringComparison.OrdinalIgnoreCase));
                _marketCardsContainer.Children.Add(MarketCreatePluginCard(item, inst));
            }
        }

        // 官方商店页同时列出不在官方插件源与第三方商店中的本地导入 / 已安装插件
        if (_activeMarketTab == MarketTabOfficial)
        {
            var storeIds = _cachedOfficialItems
                .Concat(CurrentThirdPartyItems())
                .Select(x => x.Entry.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var localOnly = installed
                .Where(i => !storeIds.Contains(i.Manifest.Id))
                .Where(i => string.IsNullOrEmpty(_marketSelectedCategory) ||
                            _marketSelectedCategory == MarketAllCategories ||
                            NetworkCategory(i.Manifest.Tags, i.Manifest.Category) == _marketSelectedCategory)
                .OrderBy(i => NetworkRank(i.Manifest.Tags, i.Manifest.Category))
                .Where(i => string.IsNullOrEmpty(query) ||
                            (i.Manifest.Name ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (i.Manifest.NameEn ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (i.Manifest.Description ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (i.Manifest.DescriptionEn ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (i.Manifest.Author ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (i.Manifest.Id ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (localOnly.Count > 0)
            {
                _marketCardsContainer.Children.Add(new TextBlock
                {
                    Text = Tr("本地导入 / 已安装插件", "Imported / installed plugins"),
                    FontSize = 13,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = MarketBrush(156, 163, 175),
                    Margin = new Thickness(2, 10, 0, 2)
                });
                foreach (var inst in localOnly)
                {
                    var localItem = new SourcedRegistryPlugin
                    {
                        Entry = new RegistryPluginEntry
                        {
                            Id = inst.Manifest.Id,
                            Name = inst.Manifest.Name,
                            NameEn = inst.Manifest.NameEn,
                            DescriptionEn = inst.Manifest.DescriptionEn,
                            Version = inst.Manifest.Version,
                            Author = string.IsNullOrWhiteSpace(inst.Manifest.Author) ? Tr("本地导入", "Local import") : inst.Manifest.Author,
                            Description = inst.Manifest.Description,
                            Icon = inst.Manifest.Icon,
                            Category = inst.Manifest.Category,
                            Tags = inst.Manifest.Tags,
                            Platforms = inst.Manifest.Platforms
                        },
                        SourceId = "local",
                        SourceName = "本地安装",
                        SourceUrl = string.Empty,
                        IsOfficial = false
                    };
                    _marketCardsContainer.Children.Add(MarketCreatePluginCard(localItem, inst, isLocalOnly: true));
                }
            }
        }
    }

    /// <summary>插件卡片上作者与版本那一行（测试用）。</summary>
    internal const string MarketVersionTag = "market-version";

    private Border MarketCreatePluginCard(SourcedRegistryPlugin item, InstalledPluginInfo? inst, bool isLocalOnly = false)
    {
        var entry = item.Entry;
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(10),
            Background = MarketBrush(43, 43, 52),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.Icon) ? "🧩" : entry.Icon,
                FontSize = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        // 名称与标签（3.0.2 起）在同一行，放不下的标签不显示、不换行；插件源没有标签时用已安装清单的
        var titleRow = new SingleLineOverflowPanel { Spacing = 8, Tag = MarketTitleRowTag };
        titleRow.Children.Add(new TextBlock
        {
            Text = entry.DisplayName,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = MarketBrush(243, 244, 246)
        });
        foreach (var label in MarketTagsOf(entry, inst))
            titleRow.Children.Add(MarketCreateTagChip(label));
        info.Children.Add(titleRow);

        var authorPart = string.IsNullOrWhiteSpace(entry.Author) ? "Unknown" : entry.Author;
        var metaPrefix = item.IsOfficial || isLocalOnly ? $"{authorPart} · " : $"{MarketSourceDisplayName(item.SourceName)} · {authorPart} · ";
        // 版本：已安装时为本机的版本，未安装时为插件源的版本；有更新时显示“旧版本（删除线）-> 新版本（主题色）”，见下方 hasUpdate
        var metaBlock = new TextBlock
        {
            FontSize = 12,
            Foreground = MarketBrush(156, 163, 175),
            Tag = MarketVersionTag
        };
        info.Children.Add(metaBlock);

        info.Children.Add(new TextBlock
        {
            Text = entry.DisplayDescription,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = MarketBrush(209, 213, 219)
        });

        // 支持的平台：v3 packages 的键（本地导入的插件为清单的 platforms）；当前平台要用的包高亮
        // （win-arm64 上没有 ARM64 包时高亮 win-x64，以 x64 仿真运行，规则见 PluginPlatforms.ResolvePackageRid）
        // 插件源条目：高亮的标签、仿真提示与下面的“能否安装”取同一次选包结果（RegistryPluginEntry.ResolvePackageWithRid），
        // 不由标签列表另行推算；
        // 本地导入的插件没有插件包，按已安装清单的 platforms 判断
        var platforms = MarketOrderPlatforms(entry.GetSupportedPlatforms());
        var resolvedPackage = isLocalOnly ? null : entry.ResolvePackageWithRid(_marketplace.Rid);
        var usedRid = isLocalOnly ? PluginPlatforms.ResolvePackageRid(entry.Platforms, _marketplace.Rid) : resolvedPackage?.Rid;
        if (platforms.Count > 0)
        {
            info.Children.Add(MarketCreatePlatformTags(platforms, usedRid));
        }
        if (PluginPlatforms.IsEmulatedFallback(usedRid, _marketplace.Rid))
        {
            info.Children.Add(new TextBlock
            {
                Text = Tr($"ⓘ 该插件暂无 {MarketPlatformLabel(_marketplace.Rid)} 版，本机使用 {MarketPlatformLabel(usedRid!)} 版，以 x64 仿真运行",
                    $"ⓘ No {MarketPlatformLabel(_marketplace.Rid)} build yet. This device uses the {MarketPlatformLabel(usedRid!)} build under x64 emulation."),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = MarketBrush(156, 163, 175),
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        bool platformSupportedByInstalled = inst?.IsPlatformSupported ?? true;
        if (inst is not null && !platformSupportedByInstalled)
        {
            var declaredList = MarketOrderPlatforms(PluginPlatforms.Effective(inst.Manifest.Platforms)).Select(MarketPlatformLabel).ToList();
            var declared = declaredList.Count > 0 ? string.Join(Tr("、", ", "), declaredList) : PluginPlatforms.DescribeDeclared(null);
            info.Children.Add(new TextBlock
            {
                Text = Tr($"⚠ 已安装的插件暂不支持当前平台（{_marketplace.Rid}），无法启用。插件声明支持：{declared}",
                    $"⚠ The installed plugin doesn't support this platform ({_marketplace.Rid}) and can't be enabled. Supported platforms: {declared}"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = MarketBrush(251, 191, 36),
                Margin = new Thickness(0, 2, 0, 0)
            });
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };

        // 插件源条目没有当前平台的插件包时不能安装；新版本不支持本平台时也不提示更新
        bool entrySupported = resolvedPackage is not null;
        bool hasUpdate = inst is not null && !isLocalOnly && entrySupported &&
                         MarketplaceService.IsUpdateAvailable(inst.Manifest.Version, entry.Version);
        string currentHostVersion = ClientUpdateService.GetCurrentVersion();
        bool hostVersionOk = isLocalOnly || MarketplaceService.IsHostVersionSatisfied(entry.MinHostVersion, currentHostVersion);
        if ((inst is null || hasUpdate) && entrySupported && !hostVersionOk)
        {
            info.Children.Add(new TextBlock
            {
                Text = Tr($"⚠ 需要主程序 v{entry.MinHostVersion} 或更高版本（当前 v{currentHostVersion}），请先更新主程序",
                    $"⚠ Requires app v{entry.MinHostVersion} or later (current: v{currentHostVersion}). Please update the app first."),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = MarketBrush(251, 191, 36),
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
        var shownVersion = inst?.Manifest.Version is { Length: > 0 } installedVersion ? installedVersion : entry.Version;
        metaBlock.Inlines!.Add(new Run(metaPrefix));
        if (hasUpdate)
        {
            metaBlock.Inlines.Add(new Run($"v{shownVersion}") { TextDecorations = TextDecorations.Strikethrough });
            metaBlock.Inlines.Add(new Run(" -> "));
            metaBlock.Inlines.Add(new Run($"v{entry.Version}") { Foreground = MarketBrush(124, 92, 255), FontWeight = FontWeight.SemiBold });
        }
        else
        {
            metaBlock.Inlines.Add(new Run($"v{shownVersion}"));
        }
        // 插件源带历史版本时版本号可点：列出各版本，可安装任一版本（MainWindow.MarketVersions.cs）
        if (!isLocalOnly) MarketAttachVersionHistory(metaBlock, item, inst);
        // 正在安装 / 更新（包括切到别的页面再回来）：按钮显示进度，描述下方显示进度条
        bool installing = !isLocalOnly && _marketJobs.ContainsKey(entry.Id);
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 4,
            MinHeight = 4,
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 0)
        };
        info.Children.Add(progressBar);

        Button? installBtn = null;
        if (inst is null && !entrySupported)
        {
            var unsupportedBtn = new Button { Content = Tr("不支持本平台", "Not supported here"), IsEnabled = false };
            ToolTip.SetTip(unsupportedBtn, MarketplaceService.UnsupportedPlatformMessage(_marketplace.Rid));
            ToolTip.SetShowOnDisabled(unsupportedBtn, true);
            actions.Children.Add(unsupportedBtn);
        }
        else if ((inst is null || hasUpdate) && !installing && !hostVersionOk)
        {
            var updateHostBtn = new Button
            {
                Content = Tr("更新主程序", "Update app"),
                MinWidth = 108,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            MarketApplyAccent(updateHostBtn);
            ToolTip.SetTip(updateHostBtn, Tr(
                $"“{entry.Name}” v{entry.Version} 需要主程序 v{entry.MinHostVersion} 或更高版本（当前 v{currentHostVersion}），点击检查主程序更新",
                $"\"{entry.DisplayName}\" v{entry.Version} requires app v{entry.MinHostVersion} or later (current: v{currentHostVersion}). Click to check for app updates"));
            updateHostBtn.Click += async (_, _) =>
            {
                ShowNotification(Tr(
                    $"“{entry.Name}” v{entry.Version} 需要主程序 v{entry.MinHostVersion} 或更高版本，请先更新主程序",
                    $"\"{entry.DisplayName}\" v{entry.Version} requires app v{entry.MinHostVersion} or later. Please update the app first"),
                    UiNotifySeverities.Warning);
                if (_latestUpdate is { HasUpdate: true })
                    await StartClientUpdateAsync();
                else
                    await CheckForClientUpdateAsync(manual: true);
            };
            actions.Children.Add(updateHostBtn);
        }
        else if (inst is null || hasUpdate || installing)
        {
            var idleText = hasUpdate ? Tr($"更新 v{entry.Version}", $"Update v{entry.Version}") : Tr("安装", "Install");
            // 固定最小宽度：文字在“更新”“下载中 45%”“安装中...”之间变化时旁边的按钮不左右移动
            installBtn = new Button { Content = idleText, MinWidth = 108, HorizontalContentAlignment = HorizontalAlignment.Center };
            MarketApplyAccent(installBtn);
            if (PluginPlatforms.IsEmulatedFallback(usedRid, _marketplace.Rid))
            {
                ToolTip.SetTip(installBtn, MarketplaceService.EmulatedPackageMessage(_marketplace.Rid, usedRid!));
            }
            // 下载 / 安装由主窗口的任务完成（MainWindow.MarketInstall.cs），切到其他页面时继续；按钮与进度条只显示任务状态
            installBtn.Click += (_, _) => _ = MarketInstallAsync(item, showErrorDialog: true);
            actions.Children.Add(installBtn);
            if (!_marketJobViews.TryGetValue(entry.Id, out var views))
            {
                views = [];
                _marketJobViews[entry.Id] = views;
            }
            views.Add((installBtn, progressBar));
            UpdateMarketJobView(entry.Id);
        }
        else
        {
            actions.Children.Add(new Button
            {
                Content = Tr("已安装", "Installed"),
                IsEnabled = false
            });
        }

        if (inst is not null)
        {
            var pluginId = inst.Manifest.Id;
            var toggle = new ToggleSwitch
            {
                IsChecked = inst.Enabled && platformSupportedByInstalled,
                IsEnabled = platformSupportedByInstalled && !installing,
                OnContent = Tr("已启用", "Enabled"),
                OffContent = Tr("已停用", "Disabled"),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!platformSupportedByInstalled)
            {
                ToolTip.SetTip(toggle, Tr("该插件不支持当前平台，无法启用", "This plugin doesn't support this platform and can't be enabled"));
                ToolTip.SetShowOnDisabled(toggle, true);
            }

            var restartBtn = new Button
            {
                Content = Tr("重启", "Restart"),
                Tag = MarketRestartPluginButtonTag,
                IsEnabled = inst.Enabled && platformSupportedByInstalled && !installing && !_restartingPlugins.Contains(pluginId)
            };
            ToolTip.SetTip(restartBtn, Tr("重新启动此插件进程", "Restart this plugin process"));
            restartBtn.Click += async (_, _) =>
            {
                restartBtn.IsEnabled = false;
                try
                {
                    await RestartPluginFromUiAsync(pluginId);
                }
                finally
                {
                    restartBtn.IsEnabled = inst.Enabled && platformSupportedByInstalled && !_marketJobs.ContainsKey(pluginId) && !_restartingPlugins.Contains(pluginId);
                }
            };

            bool suppressToggle = false;
            toggle.IsCheckedChanged += async (_, _) =>
            {
                if (suppressToggle || !inst.IsPlatformSupported) return;
                bool on = toggle.IsChecked == true;
                _pluginStates[pluginId] = on;
                _configStore.SavePluginStates(_pluginStates);
                inst.Enabled = on;
                restartBtn.IsEnabled = false;
                try
                {
                    if (on)
                        await _pluginManager.StartPluginAsync(pluginId);
                    else
                        await _pluginManager.StopPluginAsync(pluginId);
                }
                catch (Exception ex)
                {
                    if (on)
                    {
                        // 启动失败：恢复为停用，避免菜单指向未运行的插件
                        _pluginStates[pluginId] = false;
                        _configStore.SavePluginStates(_pluginStates);
                        inst.Enabled = false;
                        suppressToggle = true;
                        try { toggle.IsChecked = false; } finally { suppressToggle = false; }
                    }
                    restartBtn.IsEnabled = inst.Enabled && platformSupportedByInstalled && !_marketJobs.ContainsKey(pluginId);
                    RebuildPluginMenus();
                    await ShowErrorAsync(on ? Tr("启用插件失败", "Couldn't enable the plugin") : Tr("停用插件失败", "Couldn't disable the plugin"), ex);
                    return;
                }
                restartBtn.IsEnabled = inst.Enabled && platformSupportedByInstalled && !_marketJobs.ContainsKey(pluginId);
                RebuildPluginMenus();
            };

            var uninstBtn = new Button { Content = Tr("卸载", "Uninstall"), IsEnabled = !installing };
            uninstBtn.Click += async (_, _) =>
            {
                uninstBtn.IsEnabled = false;
                restartBtn.IsEnabled = false;
                toggle.IsEnabled = false;
                if (installBtn is not null) installBtn.IsEnabled = false;
                try
                {
                    await _pluginManager.StopPluginAsync(pluginId);
                    // 先删文件（被占用时重试），成功后再清除启用状态；删不掉时插件保留，状态不丢
                    await _marketplace.UninstallPluginAsync(pluginId);
                    _pluginStates.Remove(pluginId);
                    _configStore.SavePluginStates(_pluginStates);
                    RemovePluginFromSidebar(pluginId);
                    ShowNotification(Tr($"已卸载 {inst.Manifest.Name}", $"Uninstalled {inst.Manifest.DisplayName}"), UiNotifySeverities.Success);
                }
                catch (Exception ex)
                {
                    // 没卸载掉：原来在运行的插件恢复运行
                    if (inst.Enabled) { try { await _pluginManager.StartPluginAsync(pluginId); } catch { } }
                    uninstBtn.IsEnabled = true;
                    toggle.IsEnabled = platformSupportedByInstalled && !_marketJobs.ContainsKey(pluginId);
                    restartBtn.IsEnabled = inst.Enabled && platformSupportedByInstalled && !_marketJobs.ContainsKey(pluginId);
                    if (installBtn is not null) installBtn.IsEnabled = !_marketJobs.ContainsKey(pluginId);
                    await ShowErrorAsync(Tr("卸载失败", "Uninstall failed"), ex);
                }
                _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
                ObserveVersions();
                RebuildPluginMenus();
                MarketRerenderIfActive();
            };

            actions.Children.Add(toggle);
            actions.Children.Add(restartBtn);
            actions.Children.Add(uninstBtn);
        }

        Grid.SetColumn(iconBox, 0);
        Grid.SetColumn(info, 1);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(iconBox);
        grid.Children.Add(info);
        grid.Children.Add(actions);

        return new Border
        {
            Background = MarketBrush(34, 34, 38),
            BorderBrush = MarketBrush(46, 46, 53),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 16, 18, 16),
            Child = grid
        };
    }

    /// <summary>平台小标签行；当前平台要用的包（<paramref name="usedRid"/>）以强调色显示。</summary>
    /// <summary>插件卡片的名称与标签那一行（测试用）。</summary>
    internal const string MarketTitleRowTag = "market-title-row";

    /// <summary>卡片上显示的标签：插件源条目的，没有时用已安装清单的；去掉空白与重复，最多 4 个。</summary>
    internal static IReadOnlyList<string> MarketTagsOf(RegistryPluginEntry entry, InstalledPluginInfo? inst) =>
        ((entry.Tags is { Count: > 0 } ? entry.Tags : inst?.Manifest.Tags) ?? [])
            .Select(NormalizeTag)
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

    /// <summary>标签外观：已知标签有固定的图标与颜色，其余为中性色。</summary>
    private static (string Icon, Color Color) MarketTagStyle(string label) => label switch
    {
        "公用网络" => (UiIconNames.Globe, Color.FromRgb(96, 165, 250)),
        "专用网络" => (UiIconNames.Lock, Color.FromRgb(192, 132, 252)),
        "无需网络" => (UiIconNames.Cloud, Color.FromRgb(52, 211, 153)),
        _ => (UiIconNames.Link, Color.FromRgb(156, 163, 175))
    };

    private static Border MarketCreateTagChip(string label)
    {
        var (icon, color) = MarketTagStyle(label);
        var fg = new SolidColorBrush(color);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (UiIcons.Create(icon, 12, fg) is { } iconControl) row.Children.Add(iconControl);
        row.Children.Add(new TextBlock { Text = Term(label), FontSize = 11, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 7, 2),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(color, 0.12),
            BorderBrush = new SolidColorBrush(color, 0.40),
            VerticalAlignment = VerticalAlignment.Center,
            Child = row
        };
    }

    private WrapPanel MarketCreatePlatformTags(IReadOnlyList<string> rids, string? usedRid)
    {
        var panel = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 4,
            Margin = new Thickness(0, 4, 0, 0)
        };
        foreach (var rid in rids)
        {
            bool isCurrent = usedRid is not null && string.Equals(rid, usedRid, StringComparison.OrdinalIgnoreCase);
            bool emulated = isCurrent && PluginPlatforms.IsEmulatedFallback(rid, _marketplace.Rid);
            var tag = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 1, 7, 2),
                BorderThickness = new Thickness(1),
                Background = isCurrent ? MarketBrush(124, 92, 255, 40) : MarketBrush(43, 43, 52),
                BorderBrush = isCurrent ? MarketBrush(124, 92, 255, 110) : MarketBrush(58, 58, 68),
                Child = new TextBlock
                {
                    Text = MarketPlatformLabel(rid),
                    FontSize = 11,
                    Foreground = isCurrent ? MarketBrush(196, 181, 253) : MarketBrush(156, 163, 175)
                }
            };
            ToolTip.SetTip(tag, emulated
                ? Tr($"{rid}（当前平台 {_marketplace.Rid} 上以 x64 仿真运行）", $"{rid} (runs under x64 emulation on this platform, {_marketplace.Rid})")
                : isCurrent ? Tr($"{rid}（当前平台）", $"{rid} (this platform)") : rid);
            panel.Children.Add(tag);
        }
        return panel;
    }

    /// <summary>来源管理里“导入 .zip”按钮的 Tag（测试用）。</summary>
    internal const string LocalImportButtonTag = "local-import";

    private async Task MarketImportLocalZipAsync(TopLevel? pickerOwner = null)
    {
        string? zipPath;
        try
        {
            zipPath = await PlatformShell.PickZipFileAsync(pickerOwner ?? this);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync(Tr("无法打开文件选择框", "Couldn't open the file picker"), ex);
            return;
        }
        if (string.IsNullOrWhiteSpace(zipPath)) return;

        PluginManifest? manifest = null;
        string? stoppedId = null;
        bool wasInstalled = false;
        try
        {
            // 覆盖已安装的插件时，校验通过后先停止旧版本（等进程退出）再替换文件，否则文件被占用无法覆盖
            manifest = await _marketplace.InstallFromLocalZipAsync(zipPath, async m =>
            {
                var existing = _pluginManager.GetInstalledPlugins()
                    .FirstOrDefault(p => string.Equals(p.Manifest.Id, m.Id, StringComparison.OrdinalIgnoreCase));
                wasInstalled = existing is not null;
                if (existing?.Running == true) stoppedId = m.Id;
                await _pluginManager.StopPluginAsync(m.Id);
            });
            bool wasPreviouslyEnabled = wasInstalled && _pluginStates.TryGetValue(manifest.Id, out var prevEnabled) && prevEnabled;
            // 与插件中心一致：新插件启用，覆盖已安装的插件时保持原来的启用状态
            bool enable = !_pluginStates.TryGetValue(manifest.Id, out var wasEnabled) || wasEnabled;
            _pluginStates[manifest.Id] = enable;
            _configStore.SavePluginStates(_pluginStates);
            _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
            ObserveVersions();
            if (enable)
            {
                try
                {
                    await _pluginManager.StartPluginAsync(manifest.Id);
                }
                catch (Exception startEx)
                {
                    if (!wasPreviouslyEnabled)
                    {
                        _pluginStates[manifest.Id] = false;
                        _configStore.SavePluginStates(_pluginStates);
                        _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
                        ObserveVersions();
                    }
                    RebuildPluginMenus();
                    MarketRerenderIfActive();
                    RefreshMarketUpdateAllButton();
                    var startFailTitle = wasInstalled
                        ? Tr($"已更新 {manifest.Name}，但启动失败", $"Updated {manifest.DisplayName}, but it failed to start")
                        : Tr($"已导入 {manifest.Name}，但启动失败", $"Imported {manifest.DisplayName}, but it failed to start");
                    await ShowErrorAsync(startFailTitle, startEx);
                    return;
                }
            }
            RebuildPluginMenus();
            MarketRerenderIfActive();
            ShowNotification(Tr($"已导入 {manifest.Name}", $"Imported {manifest.DisplayName}"), UiNotifySeverities.Success);
        }
        catch (Exception ex)
        {
            if (manifest is null && stoppedId is not null)
            {
                // 替换失败时旧版本已恢复：重新运行它
                try { await _pluginManager.StartPluginAsync(stoppedId); } catch { }
            }
            if (manifest is not null)
            {
                RebuildPluginMenus();
                MarketRerenderIfActive();
            }
            await ShowErrorAsync(Tr("导入失败", "Import failed"), ex);
        }
    }

    /// <summary>安装 / 卸载等异步操作结束时，仅在仍停留在插件中心时重绘（避免覆盖用户已切换到的页面）。</summary>
    private void MarketRerenderIfActive()
    {
        if (_activeRoute == MarketRoute)
        {
            RenderMarketplacePage();
        }
    }

    #endregion

    #region Source Manager

    /// <summary>来源管理浮层（画在主窗口内、锚在打开它的按钮下方；测试用）。</summary>
    internal Popup? SourceManagerPopup => _sourceManagerPopup;

    private Popup? _sourceManagerPopup;

    /// <summary>打开来源管理浮层：点浮层外或按 Esc 关闭，关闭时保存加速前缀并重新加载插件源。</summary>
    private void MarketShowSourceManager(Control anchor)
    {
        if (_sourceManagerPopup is { IsOpen: true })
        {
            _sourceManagerPopup.PlacementTarget = anchor;
            return;
        }
        _config.EnsureSourcesNormalized();
        var rootPanel = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch };
        rootPanel.Children.Add(new TextBlock
        {
            Text = Tr("来源管理", "Manage sources"),
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = MarketBrush(243, 244, 246)
        });

        // 第三方来源：标题 + 内联编辑器 + 列表
        var thirdHeader = new Grid { ColumnSpacing = 12 };
        thirdHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        thirdHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        thirdHeader.Children.Add(new TextBlock
        {
            Text = Tr("第三方来源", "Third-party sources"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = MarketBrush(209, 213, 219)
        });

        var addSourceBtn = new Button { Content = Tr("+ 添加来源", "+ Add source"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(addSourceBtn, 1);
        thirdHeader.Children.Add(addSourceBtn);
        rootPanel.Children.Add(thirdHeader);

        string? editingSourceId = null;
        string? validatingSourceId = null;
        CancellationTokenSource? editorValidateCts = null;
        int editorSaveSeq = 0;
        bool sourcesDirty = false;
        var editorNameBox = new TextBox { Watermark = Tr("如：Community Store", "e.g. Community Store") };
        var editorUrlBox = new TextBox { Watermark = "https://vendor.github.io/store/registry.json" };
        var editorStatusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = MarketBrush(248, 113, 113),
            IsVisible = false
        };
        var editorSaveBtn = new Button { Content = Tr("保存并校验", "Save and check"), MinWidth = 104, HorizontalContentAlignment = HorizontalAlignment.Center };
        MarketApplyAccent(editorSaveBtn);
        var editorCancelBtn = new Button { Content = Tr("取消", "Cancel") };
        var editorBtnBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        editorBtnBar.Children.Add(editorCancelBtn);
        editorBtnBar.Children.Add(editorSaveBtn);

        var editorStack = new StackPanel { Spacing = 8 };
        editorStack.Children.Add(new TextBlock { Text = Tr("来源名称", "Source name"), FontSize = 12, Foreground = MarketBrush(209, 213, 219) });
        editorStack.Children.Add(editorNameBox);
        editorStack.Children.Add(new TextBlock { Text = Tr("索引地址 (registry.json URL)", "Index address (registry.json URL)"), FontSize = 12, Foreground = MarketBrush(209, 213, 219) });
        editorStack.Children.Add(editorUrlBox);
        editorStack.Children.Add(editorStatusText);
        editorStack.Children.Add(editorBtnBar);

        var editorCard = new Border
        {
            Background = MarketBrush(26, 26, 32),
            BorderBrush = MarketBrush(124, 92, 255),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14),
            IsVisible = false,
            Child = editorStack
        };
        // 新增 / 编辑来源的表单直接显示在列表上方（浮层里不再嵌套浮层）
        rootPanel.Children.Add(editorCard);
        void ShowEditor()
        {
            editorCard.IsVisible = true;
            Dispatcher.UIThread.Post(() => editorNameBox.Focus(), DispatcherPriority.Loaded);
        }
        void HideEditor() => editorCard.IsVisible = false;
        void CancelPendingEditorValidation()
        {
            editorSaveSeq++;
            var old = editorValidateCts;
            editorValidateCts = null;
            validatingSourceId = null;
            old?.Cancel();
            editorSaveBtn.Content = Tr("保存并校验", "Save and check");
            editorSaveBtn.IsEnabled = true;
        }

        var thirdListPanel = new StackPanel { Spacing = 8 };
        rootPanel.Children.Add(thirdListPanel);

        void RebuildThirdPartyCards()
        {
            thirdListPanel.Children.Clear();
            var list = _config.MarketplaceSources.Where(s => !s.IsOfficial).ToList();
            if (list.Count == 0)
            {
                thirdListPanel.Children.Add(new TextBlock
                {
                    Text = Tr("暂无第三方订阅来源，点击右上角「+ 添加来源」新增。", "No third-party sources yet. Click + Add source at the top right to add one."),
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = MarketBrush(107, 114, 128),
                    Margin = new Thickness(2, 4, 2, 4)
                });
                return;
            }

            foreach (var src in list)
            {
                var card = new Border
                {
                    Background = MarketBrush(34, 34, 38),
                    BorderBrush = MarketBrush(46, 46, 53),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(14, 12, 14, 12)
                };
                var cs = new StackPanel { Spacing = 4 };
                var top = new Grid { ColumnSpacing = 12 };
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titleStack = new StackPanel { Spacing = 2 };
                titleStack.Children.Add(new TextBlock
                {
                    Text = MarketSourceDisplayName(src.Name),
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = MarketBrush(243, 244, 246)
                });
                titleStack.Children.Add(new TextBlock
                {
                    Text = Tr($"{src.CachedPluginCount} 个插件", src.CachedPluginCount == 1 ? "1 plugin" : $"{src.CachedPluginCount} plugins"),
                    FontSize = 12,
                    Foreground = MarketBrush(156, 163, 175)
                });

                var enableSwitch = new ToggleSwitch
                {
                    IsChecked = src.Enabled,
                    OnContent = Tr("● 启用", "● Enabled"),
                    OffContent = Tr("停用", "Disabled"),
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center
                };
                enableSwitch.IsCheckedChanged += (_, _) =>
                {
                    var enabled = enableSwitch.IsChecked == true;
                    if (src.Enabled != enabled)
                    {
                        src.Enabled = enabled;
                        sourcesDirty = true;
                        SaveConfig();
                    }
                };

                Grid.SetColumn(titleStack, 0);
                Grid.SetColumn(enableSwitch, 1);
                top.Children.Add(titleStack);
                top.Children.Add(enableSwitch);
                cs.Children.Add(top);

                var urlText = new TextBlock
                {
                    Text = src.Url,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = MarketBrush(107, 114, 128)
                };
                ToolTip.SetTip(urlText, src.Url);
                cs.Children.Add(urlText);

                var btns = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                // 图标按钮：刷新中只禁用、不改文字，旁边的按钮不移动
                var refBtn = UiIcons.IconButton(UiIconNames.Refresh, Tr("刷新", "Refresh"));
                refBtn.Click += async (_, _) =>
                {
                    refBtn.IsEnabled = false;
                    ToolTip.SetTip(refBtn, Tr("刷新中...", "Refreshing..."));
                    try
                    {
                        var idx = await _marketplace.FetchRegistryAsync(src.Url, _config.GithubMirrorPrefix);
                        src.CachedPluginCount = idx.Plugins.Count;
                        src.LastLoadFailed = false;
                        sourcesDirty = true;
                        SaveConfig();
                        RebuildThirdPartyCards();
                    }
                    catch
                    {
                        ToolTip.SetTip(refBtn, Tr("刷新失败，点击重试", "Refresh failed. Click to try again"));
                        refBtn.IsEnabled = true;
                        ShowNotification(Tr($"插件源刷新失败：{src.Name}", $"Couldn't refresh plugin source: {MarketSourceDisplayName(src.Name)}"), UiNotifySeverities.Error);
                    }
                };
                var editBtn = new Button { Content = Tr("编辑", "Edit") };
                editBtn.Click += (_, _) =>
                {
                    CancelPendingEditorValidation();
                    editingSourceId = src.Id;
                    editorNameBox.Text = src.Name;
                    editorUrlBox.Text = src.Url;
                    editorStatusText.IsVisible = false;
                    ShowEditor();
                };
                var delBtn = new Button { Content = Tr("移除", "Remove") };
                delBtn.Click += (_, _) =>
                {
                    _config.MarketplaceSources.Remove(src);
                    sourcesDirty = true;
                    SaveConfig();
                    if (editingSourceId == src.Id || validatingSourceId == src.Id)
                    {
                        CancelPendingEditorValidation();
                        editingSourceId = null;
                        HideEditor();
                    }
                    RebuildThirdPartyCards();
                };

                btns.Children.Add(refBtn);
                btns.Children.Add(editBtn);
                btns.Children.Add(delBtn);
                cs.Children.Add(btns);
                card.Child = cs;
                thirdListPanel.Children.Add(card);
            }
        }

        async Task SaveEditorAsync()
        {
            var name = (editorNameBox.Text ?? string.Empty).Trim();
            var url = (editorUrlBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                editorStatusText.Text = Tr("名称和索引地址均不能为空。", "Enter both a name and an index address.");
                editorStatusText.IsVisible = true;
                return;
            }

            CancelPendingEditorValidation();
            var mySeq = ++editorSaveSeq;
            var cts = new CancellationTokenSource();
            editorValidateCts = cts;
            var token = cts.Token;
            var savingId = editingSourceId;
            validatingSourceId = savingId;
            editorSaveBtn.IsEnabled = false;
            editorSaveBtn.Content = Tr("校验中...", "Checking...");
            editorStatusText.IsVisible = false;
            int count = 0;
            string? validationError = null;
            try
            {
                var idx = await _marketplace.FetchRegistryAsync(url, _config.GithubMirrorPrefix, token);
                count = idx.Plugins.Count;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || mySeq != editorSaveSeq)
            {
                return;
            }
            catch (Exception ex)
            {
                validationError = Tr($"校验失败（仍可保存后重试）: {ex.Message}", $"Check failed (saved anyway; you can try again): {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(editorValidateCts, cts))
                {
                    editorValidateCts = null;
                    validatingSourceId = null;
                }
                cts.Dispose();
            }

            if (mySeq != editorSaveSeq || (savingId is not null && !_config.MarketplaceSources.Any(s => s.Id == savingId)))
            {
                return;
            }

            MarketplaceSourceConfig? target;
            if (savingId is null)
            {
                target = new MarketplaceSourceConfig
                {
                    Name = name,
                    Url = url,
                    Enabled = true,
                    IsOfficial = false,
                    CachedPluginCount = count
                };
                _config.MarketplaceSources.Add(target);
            }
            else
            {
                target = _config.MarketplaceSources.FirstOrDefault(s => s.Id == savingId);
                if (target is not null)
                {
                    target.Name = name;
                    target.Url = url;
                    target.CachedPluginCount = count;
                }
            }

            sourcesDirty = true;
            SaveConfig();
            editorSaveBtn.Content = Tr("保存并校验", "Save and check");
            editorSaveBtn.IsEnabled = true;
            if (editingSourceId != savingId)
            {
                // 编辑器已换成别的来源：不动它的内容，只提示这次保存的结果
                ShowNotification(validationError is null
                        ? Tr($"插件源已保存：{name}", $"Plugin source saved: {name}")
                        : Tr($"插件源已保存，但{validationError}", $"Plugin source saved, but: {validationError}"),
                    validationError is null ? UiNotifySeverities.Success : UiNotifySeverities.Warning);
            }
            else if (validationError is null)
            {
                HideEditor();
            }
            else
            {
                // 来源已保存：编辑器保持打开并显示校验错误，修改后再次保存即更新同一来源
                editingSourceId = target?.Id;
                editorStatusText.Text = validationError;
                editorStatusText.IsVisible = true;
            }
            RebuildThirdPartyCards();
        }

        addSourceBtn.Click += (_, _) =>
        {
            CancelPendingEditorValidation();
            editingSourceId = null;
            editorNameBox.Text = string.Empty;
            editorUrlBox.Text = string.Empty;
            editorStatusText.IsVisible = false;
            ShowEditor();
        };

        editorCancelBtn.Click += (_, _) =>
        {
            CancelPendingEditorValidation();
            editingSourceId = null;
            HideEditor();
        };
        editorSaveBtn.Click += async (_, _) => await SaveEditorAsync();

        // 编辑器内回车保存来源，而不是触发对话框的“完成”
        void OnEditorKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (editorSaveBtn.IsEnabled)
                {
                    _ = SaveEditorAsync();
                }
            }
        }
        editorNameBox.KeyDown += OnEditorKeyDown;
        editorUrlBox.KeyDown += OnEditorKeyDown;

        RebuildThirdPartyCards();

        // GitHub 下载加速前缀（可选）
        var mirrorBox = new TextBox
        {
            Text = _config.GithubMirrorPrefix,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Watermark = Tr("可选，如 https://ghfast.top/（留空直连，仅作用于 GitHub 直链）", "Optional, e.g. https://ghfast.top/ (leave empty to connect directly; GitHub links only)")
        };
        var mirrorErrorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = MarketBrush(248, 113, 113),
            IsVisible = false
        };
        var mirrorStack = new StackPanel { Spacing = 6 };
        mirrorStack.Children.Add(mirrorBox);
        mirrorStack.Children.Add(mirrorErrorText);

        var mirrorExpander = new Expander
        {
            Header = Tr("GitHub 下载加速（可选）", "GitHub download mirror (optional)"),
            IsExpanded = !string.IsNullOrWhiteSpace(_config.GithubMirrorPrefix),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = MarketBrush(28, 28, 32),
            BorderBrush = MarketBrush(46, 46, 53),
            Content = mirrorStack
        };
        // Fluent 主题的折叠标题栏另取资源配色：与内容区统一为深色
        mirrorExpander.Resources["ExpanderHeaderBackground"] = MarketBrush(28, 28, 32);
        mirrorExpander.Resources["ExpanderHeaderBackgroundPointerOver"] = MarketBrush(35, 35, 41);
        mirrorExpander.Resources["ExpanderHeaderBackgroundPressed"] = MarketBrush(28, 28, 32);
        mirrorExpander.Resources["ExpanderHeaderBorderBrush"] = MarketBrush(46, 46, 53);
        mirrorExpander.Resources["ExpanderHeaderBorderBrushPointerOver"] = MarketBrush(46, 46, 53);
        mirrorExpander.Resources["ExpanderHeaderBorderBrushPressed"] = MarketBrush(46, 46, 53);
        mirrorExpander.Resources["ExpanderContentBorderBrush"] = MarketBrush(46, 46, 53);
        rootPanel.Children.Add(mirrorExpander);

        // 本地插件：从 .zip 安装（开发调试用），文件选择框挂在本对话框上
        var localRow = new Grid { ColumnSpacing = 12 };
        localRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        localRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        localRow.Children.Add(new TextBlock
        {
            Text = Tr("本地插件", "Local plugins"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = MarketBrush(209, 213, 219)
        });
        var importBtn = new Button { Content = Tr("导入 .zip", "Import .zip"), Tag = LocalImportButtonTag, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(importBtn, Tr("从 .zip 安装插件（开发调试用）", "Install a plugin from a .zip (for development)"));
        importBtn.Click += async (_, _) => await MarketImportLocalZipAsync(TopLevel.GetTopLevel(importBtn));
        Grid.SetColumn(importBtn, 1);
        localRow.Children.Add(importBtn);
        rootPanel.Children.Add(localRow);

        // 加速前缀边输入边校验（TextChanged 异步触发，含初始赋值）
        mirrorBox.TextChanged += (_, _) =>
        {
            bool ok = MarketIsValidMirrorPrefix(mirrorBox.Text);
            mirrorErrorText.Text = ok ? string.Empty : MirrorPrefixError;
            mirrorErrorText.IsVisible = !ok;
        };

        var card = new Border
        {
            Background = MarketBrush(34, 34, 38),
            BorderBrush = MarketBrush(58, 58, 66),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16, 18, 18),
            Width = 520,
            Focusable = true,
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 32, Color = Color.FromArgb(150, 0, 0, 0) }),
            Child = new ScrollViewer
            {
                Content = rootPanel,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            }
        };
        var popup = new Popup
        {
            // 画在主窗口内（不是独立窗口），锚在打开它的按钮下方
            ShouldUseOverlayLayer = true,
            Child = new Border { Padding = new Thickness(12, 4, 12, 20), Child = card },
            IsLightDismissEnabled = true,
            // 点浮层外只关闭浮层，不同时点到下面的控件
            OverlayDismissEventPassThrough = false,
            Placement = PlacementMode.BottomEdgeAlignedRight,
            HorizontalOffset = 12,
            PlacementTarget = anchor
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            popup.IsOpen = false;
        };
        popup.Opened += (_, _) =>
        {
            card.MaxHeight = Math.Max(240, ClientSize.Height * 0.8);
            card.Focus();
        };
        popup.Closed += (_, _) =>
        {
            CancelPendingEditorValidation();
            RootGrid.Children.Remove(popup);
            if (ReferenceEquals(_sourceManagerPopup, popup)) _sourceManagerPopup = null;

            // 来源的增删改已即时保存；加速前缀在关闭时保存（格式不正确时保留原值并提示）
            var prefix = (mirrorBox.Text ?? string.Empty).Trim();
            bool mirrorChanged = false;
            if (MarketIsValidMirrorPrefix(prefix))
            {
                if (!string.Equals(_config.GithubMirrorPrefix, prefix, StringComparison.Ordinal))
                {
                    _config.GithubMirrorPrefix = prefix;
                    mirrorChanged = true;
                    sourcesDirty = true;
                }
            }
            else
            {
                ShowNotification(Tr("加速前缀格式不正确，未保存", "The mirror prefix is not valid and was not saved"), UiNotifySeverities.Error);
            }
            if (mirrorChanged)
            {
                SaveConfig();
            }
            if (sourcesDirty)
            {
                _ = LoadMarketplaceRegistryAsync();
            }
        };
        // 挂在主窗口根部：插件中心页面重绘时浮层不随之销毁
        Grid.SetColumnSpan(popup, 2);
        RootGrid.Children.Add(popup);
        _sourceManagerPopup = popup;
        popup.IsOpen = true;
    }

    private static string MirrorPrefixError => Tr("加速前缀需为以 http:// 或 https:// 开头的完整地址，如 https://ghfast.top/",
        "The mirror prefix must be a full address starting with http:// or https://, e.g. https://ghfast.top/");

    /// <summary>插件源的显示名称：官方商店保存的名称为中文“官方插件商店”（数据，不改），English 时显示为 Official Store。</summary>
    internal static string MarketSourceDisplayName(string? name) =>
        string.Equals(name, "官方插件商店", StringComparison.Ordinal) ? Tr("官方插件商店", "Official Store") : name ?? string.Empty;

    #endregion

    #region Registry Loading

    private DateTime _registryLoadedAt = DateTime.MinValue;

    /// <summary>打开插件中心时自动检查插件源与更新（刚检查过 10 秒内不重复）。</summary>
    private void RefreshMarketplaceOnOpen()
    {
        if (_registryLoading || DateTime.UtcNow - _registryLoadedAt < TimeSpan.FromSeconds(10)) return;
        _ = LoadMarketplaceRegistryAsync();
    }

    private async Task LoadMarketplaceRegistryAsync()
    {
        if (_registryLoading)
        {
            _registryReloadRequested = true;
            return;
        }
        _registryLoading = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_activeRoute == MarketRoute)
            {
                MarketRefreshCardsList();
            }
        });

        try
        {
            _config.EnsureSourcesNormalized();
            var official = _config.MarketplaceSources.First(s => s.IsOfficial);
            var officialTask = _marketplace.FetchOfficialStoreAsync(official, _config.GithubMirrorPrefix);
            var thirdTask = _marketplace.FetchThirdPartyStoresAsync(_config.MarketplaceSources, _config.GithubMirrorPrefix);
            await Task.WhenAll(officialTask, thirdTask);
            var officialItems = await officialTask;
            if (!(official.LastLoadFailed && officialItems.Count == 0 && _cachedOfficialItems.Count > 0))
            {
                _cachedOfficialItems = officialItems;
            }
            _cachedThirdPartyItems = await thirdTask;
            _cachedThirdPartyItems = CurrentThirdPartyItems();
            SaveConfig();
        }
        catch
        {
            if (_cachedOfficialItems.Count == 0)
            {
                _cachedOfficialItems = [];
            }
            _cachedThirdPartyItems = [];
        }
        finally
        {
            _registryLoaded = true;
            _registryLoading = false;
            _registryLoadedAt = DateTime.UtcNow;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_activeRoute == MarketRoute)
            {
                RenderMarketplacePage();
            }
        });

        if (_registryReloadRequested)
        {
            _registryReloadRequested = false;
            await LoadMarketplaceRegistryAsync();
        }
    }

    #endregion

    #region Marketplace Helpers

    private static IBrush MarketBrush(byte r, byte g, byte b, byte a = 255) =>
        new ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));

    /// <summary>强调色（紫色）按钮；悬停 / 按下保持紫色系，禁用时沿用主题的灰色。</summary>
    private static void MarketApplyAccent(Button button)
    {
        button.Background = MarketBrush(124, 92, 255);
        button.Foreground = Brushes.White;
        button.Resources["ButtonBackgroundPointerOver"] = MarketBrush(140, 112, 255);
        button.Resources["ButtonBackgroundPressed"] = MarketBrush(106, 76, 230);
        button.Resources["ButtonForegroundPointerOver"] = Brushes.White;
        button.Resources["ButtonForegroundPressed"] = Brushes.White;
    }

    /// <summary>兼容旧插件源的网络标签。</summary>
    private static string NormalizeTag(string? value) => value?.Trim() switch
    {
        "无需内网" => "无需网络",
        var label => label ?? string.Empty
    };

    internal static string? NetworkCategory(IEnumerable<string>? tags, string? category) =>
        NetworkCategories.FirstOrDefault(c => tags?.Any(t => NormalizeTag(t) == c) == true)
        ?? NetworkCategories.FirstOrDefault(c => NormalizeTag(category) == c);

    private static int NetworkRank(IEnumerable<string>? tags, string? category)
    {
        int rank = Array.IndexOf(NetworkCategories, NetworkCategory(tags, category));
        return rank >= 0 ? rank : NetworkCategories.Length;
    }

    internal static bool MarketMatchesFilter(RegistryPluginEntry entry, string selectedCategory, string query,
        IReadOnlyList<string>? tags = null)
    {
        if (selectedCategory != MarketAllCategories && NetworkCategory(tags ?? entry.Tags, entry.Category) != selectedCategory)
            return false;

        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        return (entry.Name ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entry.NameEn ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entry.Description ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entry.DescriptionEn ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entry.Author ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entry.Id ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>平台标识的显示名称；未知平台原样显示。</summary>
    internal static string MarketPlatformLabel(string rid)
    {
        var key = (rid ?? string.Empty).Trim();
        if (key.Equals(PluginPlatforms.WinX64, StringComparison.OrdinalIgnoreCase)) return "Win(x64)";
        if (key.Equals(PluginPlatforms.WinArm64, StringComparison.OrdinalIgnoreCase)) return "Win(arm64)";
        if (key.Equals(PluginPlatforms.LinuxX64, StringComparison.OrdinalIgnoreCase)) return "Linux(x64)";
        if (key.Equals(PluginPlatforms.LinuxArm64, StringComparison.OrdinalIgnoreCase)) return "Linux(arm64)";
        if (key.Equals(PluginPlatforms.OsxX64, StringComparison.OrdinalIgnoreCase)) return "Mac(x64)";
        if (key.Equals(PluginPlatforms.OsxArm64, StringComparison.OrdinalIgnoreCase)) return "Mac(arm64)";
        return key;
    }

    /// <summary>去重（忽略大小写与首尾空白）并按 Win(x64)、Win(arm64)、Linux(x64)、Linux(arm64)、Mac(x64)、Mac(arm64)、其他平台排序。</summary>
    internal static IReadOnlyList<string> MarketOrderPlatforms(IEnumerable<string>? rids)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in rids ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var rid = raw.Trim();
            if (seen.Add(rid)) list.Add(rid);
        }

        int Rank(string rid)
        {
            for (int i = 0; i < PluginPlatforms.Official.Count; i++)
            {
                if (string.Equals(PluginPlatforms.Official[i], rid, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return int.MaxValue;
        }

        return [.. list.OrderBy(Rank).ThenBy(r => r, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>GitHub 加速前缀：留空，或以 http:// / https:// 开头的完整地址。</summary>
    internal static bool MarketIsValidMirrorPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return true;
        }
        return Uri.TryCreate(prefix.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host);
    }

    #endregion
}
