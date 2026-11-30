using Avalonia;
using Avalonia.Controls;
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
    private const string MarketDefaultCategory = "扩展工具";

    private List<SourcedRegistryPlugin> _cachedOfficialItems = [];
    private List<SourcedRegistryPlugin> _cachedThirdPartyItems = [];
    private bool _registryLoaded;
    private bool _registryLoading;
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
        tabsBar.Children.Add(MarketCreateTabButton(MarketTabOfficial, "官方商店"));
        tabsBar.Children.Add(MarketCreateTabButton(MarketTabThirdParty, "第三方商店"));

        var actionBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var importBtn = new Button { Content = "本地导入 (.zip)" };
        importBtn.Click += async (_, _) => await MarketImportLocalZipAsync();

        var sourceMgrBtn = new Button
        {
            Content = "⚙ 来源管理",
            Background = MarketBrush(39, 39, 46),
            BorderBrush = MarketBrush(63, 63, 74)
        };
        sourceMgrBtn.Click += async (_, _) => await MarketShowSourceManagerDialogAsync();

        actionBar.Children.Add(importBtn);
        actionBar.Children.Add(sourceMgrBtn);
        Grid.SetColumn(tabsBar, 0);
        Grid.SetColumn(actionBar, 1);
        topRow.Children.Add(tabsBar);
        topRow.Children.Add(actionBar);
        stack.Children.Add(topRow);
        stack.Children.Add(new Border { Height = 1, Background = MarketBrush(40, 40, 46), Margin = new Thickness(0, -10, 0, 2) });

        // 2. 标题、搜索、分类、刷新同一行
        var filterGrid = new Grid { ColumnSpacing = 10 };
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headingText = new TextBlock
        {
            Text = _activeMarketTab == MarketTabOfficial ? "官方商店" : "第三方商店",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = MarketBrush(243, 244, 246),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };

        var refreshBtn = new Button
        {
            Content = _registryLoading ? "刷新中..." : "刷新",
            IsEnabled = !_registryLoading,
            VerticalAlignment = VerticalAlignment.Center
        };
        refreshBtn.Click += (_, _) =>
        {
            if (!_registryLoading)
            {
                _ = LoadMarketplaceRegistryAsync();
            }
        };

        var searchBox = new TextBox
        {
            Watermark = "搜索插件...",
            Text = _marketSearchQuery,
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

        var activeItems = _activeMarketTab == MarketTabOfficial ? _cachedOfficialItems : _cachedThirdPartyItems;
        var categories = activeItems
            .Select(x => MarketCategoryOf(x.Entry.Category))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var catCombo = new ComboBox { MinWidth = 150, VerticalAlignment = VerticalAlignment.Center };
        catCombo.Items.Add(new ComboBoxItem { Content = "全部分类", Tag = MarketAllCategories });
        foreach (var cat in categories)
        {
            catCombo.Items.Add(new ComboBoxItem { Content = cat, Tag = cat });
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
        stack.Children.Add(filterGrid);

        // 3. 插件卡片列表
        _marketCardsContainer = new StackPanel { Spacing = 10 };
        stack.Children.Add(_marketCardsContainer);

        if (!_registryLoaded && !_registryLoading)
        {
            _ = LoadMarketplaceRegistryAsync();
        }
        MarketRefreshCardsList();

        ContentHost.Children.Clear();
        ContentHost.Children.Add(new ScrollViewer { Content = stack });
    }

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
        _marketCardsContainer.Children.Clear();

        if (!_registryLoaded && _registryLoading)
        {
            _marketCardsContainer.Children.Add(new TextBlock
            {
                Text = "正在加载插件列表...",
                Foreground = MarketBrush(156, 163, 175),
                Margin = new Thickness(4, 12, 4, 4)
            });
            return;
        }

        var installed = _pluginManager.GetInstalledPlugins();
        var activeItems = _activeMarketTab == MarketTabOfficial ? _cachedOfficialItems : _cachedThirdPartyItems;
        var query = _marketSearchQuery.Trim();

        var filtered = activeItems
            .Where(item => MarketMatchesFilter(item.Entry, _marketSelectedCategory, query))
            .ToList();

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
                    Text = $"以下插件源加载失败（网络不通或地址有误），其中的插件没有显示：{string.Join("、", failedSources)}。可点击右上角「刷新」重试。",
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
                    Text = "尚未添加或启用第三方插件源",
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = MarketBrush(229, 231, 235),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                emptyStack.Children.Add(new TextBlock
                {
                    Text = "点击右上角「来源管理」可订阅其他厂商或社区维护的插件仓库。",
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    Foreground = MarketBrush(156, 163, 175),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                var openMgrBtn = new Button
                {
                    Content = "⚙ 打开来源管理",
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                openMgrBtn.Click += async (_, _) => await MarketShowSourceManagerDialogAsync();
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
                        ? "无法连接官方插件商店，请检查网络后点击右上角「刷新」重试"
                        : "暂无匹配的插件",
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

        // 官方商店页同时列出不在官方插件源中的本地导入 / 已安装插件
        if (_activeMarketTab == MarketTabOfficial)
        {
            var officialIds = _cachedOfficialItems.Select(x => x.Entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var localOnly = installed
                .Where(i => !officialIds.Contains(i.Manifest.Id))
                .Where(i => string.IsNullOrEmpty(query) ||
                            (i.Manifest.Name ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            (i.Manifest.Description ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (localOnly.Count > 0)
            {
                _marketCardsContainer.Children.Add(new TextBlock
                {
                    Text = "本地导入 / 已安装插件",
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
                            Version = inst.Manifest.Version,
                            Author = string.IsNullOrWhiteSpace(inst.Manifest.Author) ? "本地导入" : inst.Manifest.Author,
                            Description = inst.Manifest.Description,
                            Icon = inst.Manifest.Icon,
                            Category = inst.Manifest.Category,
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
        info.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = MarketBrush(243, 244, 246)
        });

        var authorPart = string.IsNullOrWhiteSpace(entry.Author) ? "Unknown" : entry.Author;
        var metaText = item.IsOfficial || isLocalOnly
            ? $"{authorPart} · v{entry.Version}"
            : $"{item.SourceName} · {authorPart} · v{entry.Version}";
        info.Children.Add(new TextBlock
        {
            Text = metaText,
            FontSize = 12,
            Foreground = MarketBrush(156, 163, 175)
        });

        info.Children.Add(new TextBlock
        {
            Text = entry.Description,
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
                Text = $"ⓘ 该插件暂无 {MarketPlatformLabel(_marketplace.Rid)} 版，本机使用 {MarketPlatformLabel(usedRid!)} 版，以 x64 仿真运行",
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
            var declared = declaredList.Count > 0 ? string.Join("、", declaredList) : PluginPlatforms.DescribeDeclared(null);
            info.Children.Add(new TextBlock
            {
                Text = $"⚠ 已安装的插件暂不支持当前平台（{_marketplace.Rid}），无法启用。插件声明支持：{declared}",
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

        if (inst is null && !entrySupported)
        {
            var unsupportedBtn = new Button { Content = "不支持本平台", IsEnabled = false };
            ToolTip.SetTip(unsupportedBtn, MarketplaceService.UnsupportedPlatformMessage(_marketplace.Rid));
            ToolTip.SetShowOnDisabled(unsupportedBtn, true);
            actions.Children.Add(unsupportedBtn);
        }
        else if (inst is null || hasUpdate)
        {
            var idleText = hasUpdate ? $"更新 v{entry.Version}" : "安装";
            var installBtn = new Button { Content = idleText };
            MarketApplyAccent(installBtn);
            if (PluginPlatforms.IsEmulatedFallback(usedRid, _marketplace.Rid))
            {
                ToolTip.SetTip(installBtn, MarketplaceService.EmulatedPackageMessage(_marketplace.Rid, usedRid!));
            }
            installBtn.Click += async (_, _) =>
            {
                installBtn.IsEnabled = false;
                installBtn.Content = "准备下载...";
                var progress = new Progress<double>(pct => Dispatcher.UIThread.Post(() =>
                {
                    if (!installBtn.IsEnabled)
                    {
                        installBtn.Content = $"下载中 {(int)pct}%";
                    }
                }));
                bool wasRunning = inst?.Running == true;
                PluginManifest? manifest = null;
                try
                {
                    await _pluginManager.StopPluginAsync(entry.Id);
                    // 插件源在本次读取之后重新发布过（包的 SHA256 变了）时，服务会重新读取插件源并用新条目重试一次
                    var (installedManifest, refreshedEntry) = await _marketplace.InstallFromRegistryWithRefreshAsync(
                        entry,
                        item.SourceUrl,
                        _config.GithubMirrorPrefix,
                        progress);
                    manifest = installedManifest;
                    // 新安装的插件启用并启动；更新保持原来的启用状态，用户停用过的插件更新后不会自己运行
                    bool enable = inst is null || inst.Enabled;
                    _pluginStates[manifest.Id] = enable;
                    _configStore.SavePluginStates(_pluginStates);
                    _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
                    if (enable) await _pluginManager.StartPluginAsync(manifest.Id);
                    RebuildPluginMenus();
                    MarketRerenderIfActive();
                    ShowNotification($"{(hasUpdate ? "已更新" : "已安装")} {manifest.Name}", UiNotifySeverities.Success);
                    if (refreshedEntry is not null)
                    {
                        // 缓存的插件源列表已过期：后台重新读取，之后其他插件的安装 / 更新按最新的包校验
                        _ = LoadMarketplaceRegistryAsync();
                    }
                }
                catch (Exception ex)
                {
                    installBtn.Content = idleText;
                    installBtn.IsEnabled = true;
                    if (manifest is null && wasRunning)
                    {
                        // 更新失败：恢复运行更新前的版本
                        try { await _pluginManager.StartPluginAsync(entry.Id); } catch { }
                    }
                    if (manifest is not null)
                    {
                        RebuildPluginMenus();
                        MarketRerenderIfActive();
                    }
                    await ShowMessageAsync("安装失败", ex.Message);
                }
            };
            actions.Children.Add(installBtn);
        }
        else
        {
            actions.Children.Add(new Button
            {
                Content = "已安装",
                IsEnabled = false
            });
        }

        if (inst is not null)
        {
            var pluginId = inst.Manifest.Id;
            var toggle = new ToggleSwitch
            {
                IsChecked = inst.Enabled && platformSupportedByInstalled,
                IsEnabled = platformSupportedByInstalled,
                OnContent = "已启用",
                OffContent = "已停用",
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!platformSupportedByInstalled)
            {
                ToolTip.SetTip(toggle, "该插件不支持当前平台，无法启用");
                ToolTip.SetShowOnDisabled(toggle, true);
            }

            bool suppressToggle = false;
            toggle.IsCheckedChanged += async (_, _) =>
            {
                if (suppressToggle || !inst.IsPlatformSupported) return;
                bool on = toggle.IsChecked == true;
                _pluginStates[pluginId] = on;
                _configStore.SavePluginStates(_pluginStates);
                inst.Enabled = on;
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
                    RebuildPluginMenus();
                    await ShowMessageAsync(on ? "启用插件失败" : "停用插件失败", ex.Message);
                    return;
                }
                RebuildPluginMenus();
            };

            var uninstBtn = new Button { Content = "卸载" };
            uninstBtn.Click += async (_, _) =>
            {
                uninstBtn.IsEnabled = false;
                try
                {
                    await _pluginManager.StopPluginAsync(pluginId);
                    _pluginStates.Remove(pluginId);
                    _configStore.SavePluginStates(_pluginStates);
                    _marketplace.UninstallPlugin(pluginId);
                    RemovePluginFromSidebar(pluginId);
                    ShowNotification($"已卸载 {inst.Manifest.Name}", UiNotifySeverities.Success);
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync("卸载失败", ex.Message);
                }
                _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
                RebuildPluginMenus();
                MarketRerenderIfActive();
            };

            actions.Children.Add(toggle);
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
            ToolTip.SetTip(tag, emulated ? $"{rid}（当前平台 {_marketplace.Rid} 上以 x64 仿真运行）" : isCurrent ? $"{rid}（当前平台）" : rid);
            panel.Children.Add(tag);
        }
        return panel;
    }

    private async Task MarketImportLocalZipAsync()
    {
        string? zipPath;
        try
        {
            zipPath = await PlatformShell.PickZipFileAsync(this);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("导入失败", $"无法打开文件选择框: {ex.Message}");
            return;
        }
        if (string.IsNullOrWhiteSpace(zipPath)) return;

        PluginManifest? manifest = null;
        try
        {
            manifest = _marketplace.InstallFromLocalZip(zipPath);
            // 与插件中心一致：新插件启用，覆盖已安装的插件时保持原来的启用状态
            bool enable = !_pluginStates.TryGetValue(manifest.Id, out var wasEnabled) || wasEnabled;
            _pluginStates[manifest.Id] = enable;
            _configStore.SavePluginStates(_pluginStates);
            _pluginManager.SetInstalledPlugins(_marketplace.ScanInstalledPlugins(_pluginStates));
            if (enable) await _pluginManager.StartPluginAsync(manifest.Id);
            RebuildPluginMenus();
            MarketRerenderIfActive();
            ShowNotification($"已导入 {manifest.Name}", UiNotifySeverities.Success);
        }
        catch (Exception ex)
        {
            if (manifest is not null)
            {
                RebuildPluginMenus();
                MarketRerenderIfActive();
            }
            await ShowMessageAsync("导入失败", ex.Message);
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

    private async Task MarketShowSourceManagerDialogAsync()
    {
        _config.EnsureSourcesNormalized();
        var rootPanel = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch };

        // 标题“来源管理”由对话框显示，这里只放副标题
        rootPanel.Children.Add(new TextBlock
        {
            Text = "管理第三方插件订阅来源",
            FontSize = 12.5,
            Foreground = MarketBrush(156, 163, 175),
            Margin = new Thickness(0, -10, 0, 0)
        });

        // 第三方来源：标题 + 内联编辑器 + 列表
        var thirdHeader = new Grid { ColumnSpacing = 12 };
        thirdHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        thirdHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        thirdHeader.Children.Add(new TextBlock
        {
            Text = "第三方来源",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = MarketBrush(209, 213, 219)
        });

        var addSourceBtn = new Button { Content = "+ 添加来源", VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(addSourceBtn, 1);
        thirdHeader.Children.Add(addSourceBtn);
        rootPanel.Children.Add(thirdHeader);

        string? editingSourceId = null;
        var editorNameBox = new TextBox { Watermark = "如：Community Store" };
        var editorUrlBox = new TextBox { Watermark = "https://vendor.github.io/store/registry.json" };
        var editorStatusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = MarketBrush(248, 113, 113),
            IsVisible = false
        };
        var editorSaveBtn = new Button { Content = "保存并校验" };
        MarketApplyAccent(editorSaveBtn);
        var editorCancelBtn = new Button { Content = "取消" };
        var editorBtnBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        editorBtnBar.Children.Add(editorCancelBtn);
        editorBtnBar.Children.Add(editorSaveBtn);

        var editorStack = new StackPanel { Spacing = 8 };
        editorStack.Children.Add(new TextBlock { Text = "来源名称", FontSize = 12, Foreground = MarketBrush(209, 213, 219) });
        editorStack.Children.Add(editorNameBox);
        editorStack.Children.Add(new TextBlock { Text = "索引地址 (registry.json URL)", FontSize = 12, Foreground = MarketBrush(209, 213, 219) });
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
            Width = 440,
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 10, Blur = 32, Color = Color.FromArgb(150, 0, 0, 0) }),
            Child = editorStack
        };
        // 编辑器弹出为覆盖在列表上方的浮层（锚在“+ 添加来源”或该来源的“编辑”按钮下方），不推动下面的来源列表
        var editorPopup = new Popup
        {
            Child = new Border { Padding = new Thickness(12, 4, 12, 20), Child = editorCard },
            IsLightDismissEnabled = true,
            OverlayDismissEventPassThrough = false,
            Placement = PlacementMode.BottomEdgeAlignedRight,
            HorizontalOffset = 12,
            PlacementTarget = addSourceBtn
        };
        thirdHeader.Children.Add(editorPopup);
        void ShowEditor(Control anchor)
        {
            editorPopup.PlacementTarget = anchor;
            editorPopup.IsOpen = true;
            Dispatcher.UIThread.Post(() => editorNameBox.Focus(), DispatcherPriority.Loaded);
        }
        void HideEditor() => editorPopup.IsOpen = false;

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
                    Text = "暂无第三方订阅来源，点击右上角「+ 添加来源」新增。",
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
                    Text = src.Name,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = MarketBrush(243, 244, 246)
                });
                titleStack.Children.Add(new TextBlock
                {
                    Text = $"{src.CachedPluginCount} 个插件",
                    FontSize = 12,
                    Foreground = MarketBrush(156, 163, 175)
                });

                var enableSwitch = new ToggleSwitch
                {
                    IsChecked = src.Enabled,
                    OnContent = "● 启用",
                    OffContent = "停用",
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center
                };
                enableSwitch.IsCheckedChanged += (_, _) =>
                {
                    src.Enabled = enableSwitch.IsChecked == true;
                    _configStore.Save(_config);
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
                var refBtn = new Button { Content = "刷新" };
                refBtn.Click += async (_, _) =>
                {
                    refBtn.IsEnabled = false;
                    refBtn.Content = "刷新中...";
                    try
                    {
                        var url = MarketplaceService.ApplyGithubMirror(src.Url, _config.GithubMirrorPrefix);
                        var idx = await _marketplace.FetchRegistryAsync(url);
                        src.CachedPluginCount = idx.Plugins.Count;
                        _configStore.Save(_config);
                        RebuildThirdPartyCards();
                    }
                    catch
                    {
                        refBtn.Content = "刷新失败";
                        refBtn.IsEnabled = true;
                    }
                };
                var editBtn = new Button { Content = "编辑" };
                editBtn.Click += (_, _) =>
                {
                    editingSourceId = src.Id;
                    editorNameBox.Text = src.Name;
                    editorUrlBox.Text = src.Url;
                    editorStatusText.IsVisible = false;
                    ShowEditor(editBtn);
                };
                var delBtn = new Button { Content = "移除" };
                delBtn.Click += (_, _) =>
                {
                    _config.MarketplaceSources.Remove(src);
                    _configStore.Save(_config);
                    if (editingSourceId == src.Id)
                    {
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
                editorStatusText.Text = "名称和索引地址均不能为空。";
                editorStatusText.IsVisible = true;
                return;
            }

            editorSaveBtn.IsEnabled = false;
            editorSaveBtn.Content = "校验中...";
            editorStatusText.IsVisible = false;
            int count = 0;
            string? validationError = null;
            try
            {
                var fetchUrl = MarketplaceService.ApplyGithubMirror(url, _config.GithubMirrorPrefix);
                var idx = await _marketplace.FetchRegistryAsync(fetchUrl);
                count = idx.Plugins.Count;
            }
            catch (Exception ex)
            {
                validationError = $"校验失败（仍可保存后重试）: {ex.Message}";
            }

            MarketplaceSourceConfig? target;
            if (editingSourceId is null)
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
                target = _config.MarketplaceSources.FirstOrDefault(s => s.Id == editingSourceId);
                if (target is not null)
                {
                    target.Name = name;
                    target.Url = url;
                    target.CachedPluginCount = count;
                }
            }

            _configStore.Save(_config);
            editorSaveBtn.Content = "保存并校验";
            editorSaveBtn.IsEnabled = true;
            if (validationError is null)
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
            editingSourceId = null;
            editorNameBox.Text = string.Empty;
            editorUrlBox.Text = string.Empty;
            editorStatusText.IsVisible = false;
            ShowEditor(addSourceBtn);
        };

        editorCancelBtn.Click += (_, _) => HideEditor();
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
            Watermark = "可选，如 https://ghfast.top/（留空直连，仅作用于 GitHub 直链）"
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
            Header = "GitHub 下载加速（可选）",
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

        // TextChanged 在文本变化后异步触发：只在内容与校验失败时不同才隐藏提示
        string? rejectedMirrorText = null;
        mirrorBox.TextChanged += (_, _) =>
        {
            if (mirrorBox.Text != rejectedMirrorText)
            {
                mirrorErrorText.IsVisible = false;
            }
        };

        await AppDialogs.ShowCustomAsync(
            this,
            "来源管理",
            rootPanel,
            primaryText: "完成",
            closeText: "关闭",
            onPrimary: () =>
            {
                if (MarketIsValidMirrorPrefix(mirrorBox.Text))
                {
                    return Task.FromResult(true);
                }
                rejectedMirrorText = mirrorBox.Text;
                mirrorErrorText.Text = "加速前缀需为以 http:// 或 https:// 开头的完整地址，如 https://ghfast.top/";
                mirrorErrorText.IsVisible = true;
                mirrorExpander.IsExpanded = true;
                return Task.FromResult(false);
            },
            width: 540);

        // 来源的增删改已即时保存；加速前缀在关闭时保存（格式不正确时保留原值）
        var prefix = (mirrorBox.Text ?? string.Empty).Trim();
        if (MarketIsValidMirrorPrefix(prefix))
        {
            _config.GithubMirrorPrefix = prefix;
        }
        _configStore.Save(_config);
        _ = LoadMarketplaceRegistryAsync();
    }

    #endregion

    #region Registry Loading

    private async Task LoadMarketplaceRegistryAsync()
    {
        if (_registryLoading) return;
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
            _cachedOfficialItems = await officialTask;
            _cachedThirdPartyItems = await thirdTask;
            _configStore.Save(_config);
        }
        catch
        {
            _cachedOfficialItems = [];
            _cachedThirdPartyItems = [];
        }
        finally
        {
            _registryLoaded = true;
            _registryLoading = false;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_activeRoute == MarketRoute)
            {
                RenderMarketplacePage();
            }
        });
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

    /// <summary>插件分类；未填写时归入“扩展工具”。</summary>
    internal static string MarketCategoryOf(string? category) =>
        string.IsNullOrWhiteSpace(category) ? MarketDefaultCategory : category.Trim();

    /// <summary>插件源条目是否符合分类与搜索条件（搜索匹配名称、说明、作者、ID，忽略大小写）。</summary>
    internal static bool MarketMatchesFilter(RegistryPluginEntry entry, string selectedCategory, string query)
    {
        if (selectedCategory != MarketAllCategories &&
            !string.Equals(MarketCategoryOf(entry.Category), selectedCategory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        return (entry.Name ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (entry.Description ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase) ||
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
