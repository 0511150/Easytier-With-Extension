using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    private enum OverviewFilterTab
    {
        All,
        Connected,
        Disconnected
    }

    private OverviewFilterTab _overviewTab = OverviewFilterTab.All;
    private string _overviewSearch = string.Empty;
    private readonly HashSet<string> _collapsedNetworkIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedPeerKeys = new(StringComparer.Ordinal);
    private ScrollViewer? _overviewScrollViewer;
    private TextBlock? _overviewCoreInfoText;
    private StackPanel? _overviewCardsPanel;
    private StackPanel? _overviewTabBar;
    private TextBlock? _overviewFooterSummary;
    private TextBlock? _overviewFooterTime;
    private readonly Dictionary<string, ToggleSwitch> _overviewToggles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _overviewStatusTexts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _togglingNetworkIds = new(StringComparer.Ordinal);
    private bool _suppressOverviewToggleEvents;
    private bool _overviewDragging;
    private string _overviewLastRenderSig = string.Empty;

    private void RenderOverviewPage()
    {
        var statuses = _etManager.GetNetworkStatuses(_config.Networks);
        UpdateNetworkIndicators(statuses);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto")
        };

        // Row 0：核心就绪时不占高度，只在核心缺失时显示警告
        var infoText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 8)
        };
        _overviewCoreInfoText = infoText;
        UpdateCoreInfoText();
        Grid.SetRow(infoText, 0);
        root.Children.Add(infoText);

        // Row 1：顶部标题行（网络图标 + 组网管理 | 刷新 + 紫色“新建网络”主按钮）
        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center };
        if (UiIcons.Create(UiIconNames.Network, 20, RgbBrush(167, 139, 250)) is { } netIcon)
        {
            titleLeft.Children.Add(netIcon);
        }
        titleLeft.Children.Add(new TextBlock
        {
            Text = Tr("组网管理", "Network management"),
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = RgbBrush(243, 244, 246),
            VerticalAlignment = VerticalAlignment.Center
        });
        headerRow.Children.Add(titleLeft);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var refreshBtn = UiIcons.IconButton(UiIconNames.Refresh, Tr("刷新节点", "Refresh peers"), bordered: true, size: 34);
        refreshBtn.Background = RgbBrush(28, 28, 34);
        refreshBtn.BorderBrush = RgbBrush(48, 48, 58);
        refreshBtn.BorderThickness = new Thickness(1);
        refreshBtn.Click += (_, _) => RefreshOverviewInPlace(forceRebuild: true);

        var addContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (UiIcons.Create(UiIconNames.Plus, 14, Brushes.White) is { } plusIcon)
        {
            plusIcon.VerticalAlignment = VerticalAlignment.Center;
            addContent.Children.Add(plusIcon);
        }
        addContent.Children.Add(new TextBlock
        {
            Text = Tr("新建网络", "New network"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        });
        var addBtn = new Button
        {
            Content = addContent,
            Height = 34,
            Padding = new Thickness(14, 0, 16, 0),
            CornerRadius = new CornerRadius(8),
            Background = RgbBrush(124, 92, 255),
            BorderThickness = new Thickness(0),
            Foreground = Brushes.White,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Tag = OverviewAddNetworkTag
        };
        addBtn.Click += (_, _) =>
        {
            var np = NetworkProfile.CreateNew(Tr($"网络 {_config.Networks.Count + 1}", $"Network {_config.Networks.Count + 1}"));
            _config.Networks.Add(np);
            _selectedNetworkId = np.NetworkId;
            SaveConfig();
            RenderActiveRoute();
        };

        headerActions.Children.Add(refreshBtn);
        headerActions.Children.Add(addBtn);
        Grid.SetColumn(headerActions, 1);
        headerRow.Children.Add(headerActions);
        Grid.SetRow(headerRow, 1);
        root.Children.Add(headerRow);

        // Row 2：搜索框（按网络名、主机名或 IP 实时过滤）
        var searchGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        if (UiIcons.Create(UiIconNames.Search, 15, RgbBrush(107, 114, 128)) is { } searchIcon)
        {
            searchIcon.Margin = new Thickness(12, 0, 6, 0);
            searchGrid.Children.Add(searchIcon);
        }
        var searchBox = new TextBox
        {
            Text = _overviewSearch,
            Watermark = Tr("搜索网络、主机或 IP", "Search networks, hosts, or IP"),
            FontSize = 13,
            Foreground = RgbBrush(243, 244, 246),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 8, 12, 8),
            VerticalContentAlignment = VerticalAlignment.Center,
            Tag = OverviewSearchBoxTag
        };
        searchBox.TextChanged += (_, _) =>
        {
            string next = searchBox.Text ?? string.Empty;
            if (next == _overviewSearch) return;
            _overviewSearch = next;
            RefreshOverviewInPlace(forceRebuild: true);
        };
        Grid.SetColumn(searchBox, 1);
        searchGrid.Children.Add(searchBox);
        var searchBorder = new Border
        {
            Background = RgbBrush(24, 24, 29),
            BorderBrush = RgbBrush(44, 44, 54),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            MinHeight = 38,
            Margin = new Thickness(0, 0, 0, 14),
            Child = searchGrid
        };
        Grid.SetRow(searchBorder, 2);
        root.Children.Add(searchBorder);

        // Row 3：状态筛选标签行（全部网络 / 已连接 / 已断开 + 计数徽标 + 紫色下划线）
        _overviewTabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20 };
        var tabBarBorder = new Border
        {
            BorderBrush = RgbBrush(40, 40, 48),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Margin = new Thickness(0, 0, 0, 14),
            Child = _overviewTabBar
        };
        Grid.SetRow(tabBarBorder, 3);
        root.Children.Add(tabBarBorder);

        // Row 4：可折叠的网络 + 节点一体化卡片列表（仅列表区滚动）
        _overviewCardsPanel = new StackPanel { Spacing = 14 };
        _overviewScrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _overviewCardsPanel
        };
        Grid.SetRow(_overviewScrollViewer, 4);
        root.Children.Add(_overviewScrollViewer);

        // Row 5：底部状态摘要栏
        var footerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _overviewFooterSummary = new TextBlock
        {
            FontSize = 12,
            Foreground = RgbBrush(156, 163, 175),
            VerticalAlignment = VerticalAlignment.Center
        };
        _overviewFooterTime = new TextBlock
        {
            FontSize = 12,
            Foreground = RgbBrush(107, 114, 128),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        footerGrid.Children.Add(_overviewFooterSummary);
        Grid.SetColumn(_overviewFooterTime, 1);
        footerGrid.Children.Add(_overviewFooterTime);
        var footerBorder = new Border
        {
            BorderBrush = RgbBrush(38, 38, 46),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(2, 10, 2, 0),
            Margin = new Thickness(0, 10, 0, 0),
            Child = footerGrid
        };
        Grid.SetRow(footerBorder, 5);
        root.Children.Add(footerBorder);

        _overviewLastRenderSig = string.Empty;
        ContentHost.Children.Clear();
        ContentHost.Children.Add(root);
        RefreshOverviewInPlace(statuses, forceRebuild: true);
    }

    /// <summary>
    /// 概览页顶部的核心状态。Windows 文案与原版一致；Linux / macOS 另外显示核心启动方式（直接启动 / 特权助手）。
    /// </summary>
    private void UpdateCoreInfoText()
    {
        if (_overviewCoreInfoText is null) return;

        bool available = _etManager.IsCoreAvailable;
        string text;
        if (!available)
        {
            text = Tr($"警告: ./core/{PlatformInfo.CoreExeName} 缺失", $"Warning: ./core/{PlatformInfo.CoreExeName} is missing");
        }
        else if (OperatingSystem.IsWindows())
        {
            text = Tr($"核心就绪 ({PlatformInfo.CoreExeName})", $"Core ready ({PlatformInfo.CoreExeName})");
        }
        else
        {
            text = Tr($"核心就绪 ({PlatformInfo.CoreExeName}) · 启动方式: {_etManager.CoreLaunchDescription}",
                $"Core ready ({PlatformInfo.CoreExeName}) · Launch mode: {_etManager.CoreLaunchDescription}");
        }

        _overviewCoreInfoText.Text = text;
        _overviewCoreInfoText.IsVisible = !available;
        _overviewCoreInfoText.Foreground = available ? RgbBrush(156, 163, 175) : RgbBrush(248, 113, 113);
        ToolTip.SetTip(_overviewCoreInfoText, text);
    }

    /// <summary>
    /// 网络卡片拖动排序：在卡片头部空白处（不是开关、删除按钮）按下并上下移动超过 5px 后拖动换位，
    /// 仅点击左侧标题/箭头未拖动时切换该网络节点的展开/收起。
    /// </summary>
    private void EnableNetworkCardInteraction(StackPanel panel, Border card, Border header, string networkId, bool canReorder)
    {
        Point? pressedAt = null;
        bool dragging = false;
        bool startedOnToggleCollapse = false;

        header.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) return;
            if (e.Source is Visual src && src.GetSelfAndVisualAncestors().TakeWhile(v => v != header)
                    .Any(v => v is Avalonia.Controls.Primitives.ToggleButton or Button)) return;
            pressedAt = e.GetPosition(panel);
            startedOnToggleCollapse = true;
        };

        header.PointerMoved += (_, e) =>
        {
            if (!canReorder || pressedAt is not { } start) return;
            var pos = e.GetPosition(panel);
            if (!dragging)
            {
                if (Math.Abs(pos.Y - start.Y) < 5) return;
                dragging = true;
                startedOnToggleCollapse = false;
                _overviewDragging = true;
                e.Pointer.Capture(header);
                card.Opacity = 0.85;
                card.BorderBrush = RgbBrush(124, 92, 255);
            }
            int from = panel.Children.IndexOf(card);
            int to = 0;
            for (int i = 0; i < panel.Children.Count; i++)
            {
                var other = panel.Children[i];
                if (other == card) continue;
                if (pos.Y > other.Bounds.Y + other.Bounds.Height / 2) to = i < from ? i + 1 : i;
            }
            to = Math.Clamp(to, 0, panel.Children.Count - 1);
            if (to != from) panel.Children.Move(from, to);
        };

        void End(bool apply)
        {
            pressedAt = null;
            if (dragging)
            {
                dragging = false;
                _overviewDragging = false;
                card.Opacity = 1;
                card.BorderBrush = RgbBrush(43, 43, 54);
                if (apply)
                {
                    var ordered = panel.Children
                        .OfType<Border>()
                        .Select(c => c.Tag as string)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .Cast<string>()
                        .ToList();
                    ReorderNetworks(ordered);
                }
                return;
            }
            if (apply && startedOnToggleCollapse)
            {
                startedOnToggleCollapse = false;
                if (!_collapsedNetworkIds.Add(networkId)) _collapsedNetworkIds.Remove(networkId);
                RefreshOverviewInPlace(forceRebuild: true);
            }
        }

        header.PointerReleased += (_, e) =>
        {
            if (ReferenceEquals(e.Pointer.Captured, header)) e.Pointer.Capture(null);
            End(apply: true);
        };
        header.PointerCaptureLost += (_, _) => End(apply: true);
    }

    /// <summary>按给定的网络 ID 顺序重排网络并保存（没列出的保持原有相对顺序排在后面）；顺序变化时刷新页面。</summary>
    internal void ReorderNetworks(IReadOnlyList<string> orderedIds)
    {
        var rank = orderedIds.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
        var reordered = _config.Networks
            .Select((n, i) => (n, key: rank.TryGetValue(n.NetworkId, out var r) ? r : orderedIds.Count + i))
            .OrderBy(x => x.key).Select(x => x.n).ToList();
        if (reordered.SequenceEqual(_config.Networks)) return;
        _config.Networks.Clear();
        _config.Networks.AddRange(reordered);
        SaveConfig();
        RenderActiveRoute();
    }

    private void RefreshOverviewInPlace(List<HostNetworkStatus>? statuses = null, bool forceRebuild = false)
    {
        if (_activeRoute != "core:overview") return;
        if (_overviewCardsPanel is null || _overviewTabBar is null)
        {
            RenderOverviewPage();
            return;
        }
        if (_overviewDragging) return;

        statuses ??= _etManager.GetNetworkStatuses(_config.Networks);
        UpdateNetworkIndicators(statuses);
        UpdateCoreInfoText();

        var allPeers = (PeersForTest ?? _etManager.GetPeers(null, includeSelf: true))
            .Where(EasyTierManager.IsVisiblePeer)
            .ToList();
        var peersByNet = allPeers
            .GroupBy(p => p.NetworkId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.IsSelf).ThenBy(p => p.Hostname, StringComparer.CurrentCulture).ToList(), StringComparer.Ordinal);

        // 组装展示条目：先按配置顺序展示全部已配置网络，再补充运行期或测试注入的额外网络
        var entries = new List<(NetworkProfile? Profile, string NetworkId, string Name, bool Running, List<HostPeerInfo> Peers)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var net in _config.Networks)
        {
            seen.Add(net.NetworkId);
            bool running = statuses.FirstOrDefault(s => s.NetworkId == net.NetworkId)?.Running ?? false;
            var netPeers = peersByNet.TryGetValue(net.NetworkId, out var list) ? list : [];
            if (netPeers.Count > 0) running = true;
            entries.Add((net, net.NetworkId, net.Label, running, netPeers));
        }
        foreach (var (netId, list) in peersByNet.OrderBy(kv => kv.Value.First().NetworkName, StringComparer.CurrentCulture))
        {
            if (seen.Contains(netId)) continue;
            entries.Add((null, netId, list[0].NetworkName, true, list));
        }

        int totalNets = entries.Count;
        int connectedNets = entries.Count(e => e.Running);
        int disconnectedNets = totalNets - connectedNets;

        // 更新底部摘要栏
        if (_overviewFooterSummary is not null)
        {
            _overviewFooterSummary.Text = Tr(
                $"{connectedNets} / {totalNets} 个网络已连接  ·  {allPeers.Count} 个在线节点",
                $"{connectedNets} / {totalNets} networks connected  ·  {allPeers.Count} online peers");
        }
        if (_overviewFooterTime is not null)
        {
            _overviewFooterTime.Text = Tr($"{DateTime.Now:HH:mm:ss} 更新", $"Updated {DateTime.Now:HH:mm:ss}");
        }

        // 更新状态筛选标签
        RebuildOverviewTabs(totalNets, connectedNets, disconnectedNets);

        // 按标签 + 搜索词筛选
        string query = _overviewSearch.Trim();
        var visible = new List<(NetworkProfile? Profile, string NetworkId, string Name, bool Running, List<HostPeerInfo> Peers)>();
        foreach (var entry in entries)
        {
            if (_overviewTab == OverviewFilterTab.Connected && !entry.Running) continue;
            if (_overviewTab == OverviewFilterTab.Disconnected && entry.Running) continue;

            if (query.Length == 0)
            {
                visible.Add(entry);
                continue;
            }

            bool netMatch = entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (netMatch)
            {
                visible.Add(entry);
                continue;
            }
            var matchedPeers = entry.Peers
                .Where(p => p.Hostname.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            p.Ipv4.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchedPeers.Count > 0)
            {
                visible.Add((entry.Profile, entry.NetworkId, entry.Name, entry.Running, matchedPeers));
            }
        }

        // 构造结构签名：内容无变化时仅原地同步开关状态，避免每 2 秒重建控件导致悬停/点击闪烁
        string sig = BuildOverviewSignature(visible, query);
        if (!forceRebuild && sig == _overviewLastRenderSig)
        {
            SyncOverviewTogglesInPlace(visible);
            return;
        }
        _overviewLastRenderSig = sig;

        _overviewCardsPanel.Children.Clear();
        _overviewToggles.Clear();
        _overviewStatusTexts.Clear();

        if (visible.Count == 0)
        {
            _overviewCardsPanel.Children.Add(new Border
            {
                Background = RgbBrush(26, 26, 32),
                BorderBrush = RgbBrush(43, 43, 54),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(20, 28),
                Child = new TextBlock
                {
                    Text = query.Length > 0
                        ? Tr("没有匹配的网络或节点", "No matching networks or peers")
                        : _overviewTab == OverviewFilterTab.Connected
                            ? Tr("当前没有已连接的网络", "No connected networks")
                            : _overviewTab == OverviewFilterTab.Disconnected
                                ? Tr("当前没有已断开的网络", "No disconnected networks")
                                : Tr("当前暂无在线节点", "No peers online"),
                    FontSize = 13,
                    Foreground = RgbBrush(156, 163, 175),
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            });
            return;
        }

        foreach (var entry in visible)
        {
            _overviewCardsPanel.Children.Add(BuildUnifiedNetworkCard(entry.Profile, entry.NetworkId, entry.Name, entry.Running, entry.Peers, query.Length > 0));
        }
    }

    private void RebuildOverviewTabs(int total, int connected, int disconnected)
    {
        if (_overviewTabBar is null) return;
        _overviewTabBar.Children.Clear();

        void AddTab(OverviewFilterTab tab, string label, int count)
        {
            bool active = _overviewTab == tab;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 13.5,
                FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = active ? RgbBrush(243, 244, 246) : RgbBrush(156, 163, 175),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 1, 6, 1),
                Background = active ? RgbBrush(49, 38, 80) : RgbBrush(36, 36, 44),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = count.ToString(CultureInfo.InvariantCulture),
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = active ? RgbBrush(196, 181, 253) : RgbBrush(156, 163, 175)
                }
            });
            var indicator = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(0, 8, 0, 0),
                Background = active ? RgbBrush(139, 92, 246) : Brushes.Transparent
            };
            var container = new Border
            {
                Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.Hand),
                Padding = new Thickness(2, 2, 2, 0),
                Child = new StackPanel { Children = { row, indicator } },
                Tag = $"overview-tab:{tab}"
            };
            container.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(container).Properties.IsLeftButtonPressed || _overviewTab == tab) return;
                _overviewTab = tab;
                RefreshOverviewInPlace(forceRebuild: true);
            };
            _overviewTabBar.Children.Add(container);
        }

        AddTab(OverviewFilterTab.All, Tr("全部网络", "All networks"), total);
        AddTab(OverviewFilterTab.Connected, Tr("已连接", "Connected"), connected);
        AddTab(OverviewFilterTab.Disconnected, Tr("已断开", "Disconnected"), disconnected);
    }

    private void SyncOverviewTogglesInPlace(List<(NetworkProfile? Profile, string NetworkId, string Name, bool Running, List<HostPeerInfo> Peers)> visible)
    {
        foreach (var entry in visible)
        {
            if (_togglingNetworkIds.Contains(entry.NetworkId)) continue;
            if (_overviewToggles.TryGetValue(entry.NetworkId, out var toggle) && toggle.IsChecked != entry.Running)
            {
                _suppressOverviewToggleEvents = true;
                try { toggle.IsChecked = entry.Running; }
                finally { _suppressOverviewToggleEvents = false; }
            }
            if (_overviewStatusTexts.TryGetValue(entry.NetworkId, out var statusText))
            {
                statusText.Text = entry.Running ? Tr("已连接", "Connected") : Tr("已断开", "Disconnected");
                statusText.Foreground = entry.Running ? RgbBrush(209, 213, 219) : RgbBrush(107, 114, 128);
            }
        }
    }

    private string BuildOverviewSignature(
        List<(NetworkProfile? Profile, string NetworkId, string Name, bool Running, List<HostPeerInfo> Peers)> visible,
        string query)
    {
        var sb = new StringBuilder();
        sb.Append(_overviewTab).Append('|').Append(query).Append('|').Append(_config.Networks.Count);
        foreach (var e in visible)
        {
            bool collapsed = query.Length == 0 && _collapsedNetworkIds.Contains(e.NetworkId);
            sb.Append('\n').Append(e.NetworkId).Append('|').Append(e.Name).Append('|').Append(e.Running ? '1' : '0')
              .Append('|').Append(collapsed ? 'C' : 'E').Append('|').Append(e.Profile is not null ? 'P' : 'X');
            foreach (var p in e.Peers)
            {
                string key = PeerRowKey(e.NetworkId, p);
                sb.Append(';').Append(p.Hostname).Append(',').Append(p.Ipv4).Append(',').Append(p.RouteType)
                  .Append(',').Append(p.LatencyMs).Append(',').Append(p.LossRate).Append(',').Append(p.NatType)
                  .Append(',').Append(p.IsSelf ? 'S' : 'R').Append(',').Append(_expandedPeerKeys.Contains(key) ? '1' : '0');
            }
        }
        return sb.ToString();
    }

    private Border BuildUnifiedNetworkCard(
        NetworkProfile? profile,
        string networkId,
        string displayName,
        bool running,
        List<HostPeerInfo> peers,
        bool forceExpanded)
    {
        bool collapsed = !forceExpanded && _collapsedNetworkIds.Contains(networkId);
        bool canReorder = profile is not null && _overviewTab == OverviewFilterTab.All && string.IsNullOrWhiteSpace(_overviewSearch);

        // 卡片头部：折叠箭头 + 紫色网络图标 + 名称 | 状态文字 + 开关 + 删除图标
        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),
            ColumnSpacing = 10
        };

        var leftGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (UiIcons.Create(collapsed ? UiIconNames.ChevronRight : UiIconNames.ChevronDown, 14, RgbBrush(156, 163, 175)) is { } chevron)
        {
            leftGroup.Children.Add(chevron);
        }
        if (UiIcons.Create(UiIconNames.Network, 16, RgbBrush(167, 139, 250)) is { } netIcon)
        {
            leftGroup.Children.Add(netIcon);
        }
        leftGroup.Children.Add(new TextBlock
        {
            Text = displayName,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = RgbBrush(243, 244, 246),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        headerGrid.Children.Add(leftGroup);

        var dragSpacer = new Border
        {
            Background = Brushes.Transparent,
            Cursor = canReorder ? new Cursor(StandardCursorType.SizeNorthSouth) : new Cursor(StandardCursorType.Hand)
        };
        Grid.SetColumn(dragSpacer, 1);
        headerGrid.Children.Add(dragSpacer);

        var statusText = new TextBlock
        {
            Text = running ? Tr("已连接", "Connected") : Tr("已断开", "Disconnected"),
            FontSize = 12.5,
            Foreground = running ? RgbBrush(209, 213, 219) : RgbBrush(107, 114, 128),
            VerticalAlignment = VerticalAlignment.Center
        };
        _overviewStatusTexts[networkId] = statusText;
        Grid.SetColumn(statusText, 2);
        headerGrid.Children.Add(statusText);

        if (profile is not null)
        {
            var toggle = new ToggleSwitch
            {
                IsChecked = running,
                OnContent = null,
                OffContent = null,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            _overviewToggles[networkId] = toggle;
            toggle.IsCheckedChanged += async (_, _) =>
            {
                if (_suppressOverviewToggleEvents) return;
                CancelCoreReconnect(profile.NetworkId, resetFailures: true);
                _togglingNetworkIds.Add(profile.NetworkId);
                toggle.IsEnabled = false;
                try
                {
                    if (toggle.IsChecked == true)
                        await _etManager.StartNetworkAsync(profile, () => _config.Networks);
                    else if (!await _etManager.StopNetworkAsync(profile.NetworkId, () => _config.Networks))
                        ShowNotification(Tr($"未能断开“{profile.DisplayName}”：核心进程仍在运行，可以再试一次", $"Couldn't disconnect \"{profile.DisplayName}\": the core process is still running. Try again"), UiNotifySeverities.Error);
                }
                catch (Exception ex)
                {
                    await ShowErrorAsync(Tr("操作失败", "Operation failed"), ex);
                }
                finally
                {
                    _togglingNetworkIds.Remove(profile.NetworkId);
                    toggle.IsEnabled = true;
                    RefreshOverviewInPlace(forceRebuild: true);
                }
            };
            Grid.SetColumn(toggle, 3);
            headerGrid.Children.Add(toggle);

            var delBtn = UiIcons.IconButton(UiIconNames.Trash, Tr("删除网络", "Delete network"), bordered: false, size: 30);
            delBtn.Foreground = RgbBrush(156, 163, 175);
            delBtn.IsEnabled = _config.Networks.Count > 1;
            delBtn.Opacity = delBtn.IsEnabled ? 1.0 : 0.35;
            delBtn.Click += async (_, _) =>
            {
                if (!await ConfirmInWindowAsync(Tr("删除网络", "Delete network"),
                        Tr($"删除网络“{profile.DisplayName}”？它的配置（网络名称、密钥等）会一起删除，无法恢复。正在运行的话会先断开。",
                            $"Delete network \"{profile.DisplayName}\"? Its config (network name, secret and so on) is deleted too and can't be recovered. If it's running, it's disconnected first."),
                        primaryText: Tr("删除", "Delete"), danger: true))
                {
                    return;
                }
                if (!_config.Networks.Contains(profile)) return;
                CancelCoreReconnect(profile.NetworkId, resetFailures: true);
                if (!await _etManager.StopNetworkAsync(profile.NetworkId, () => _config.Networks))
                {
                    ShowNotification(Tr($"未能删除“{profile.DisplayName}”：核心进程仍在运行，请先断开", $"Couldn't delete \"{profile.DisplayName}\": the core process is still running. Disconnect it first"), UiNotifySeverities.Error);
                    RenderActiveRoute();
                    return;
                }
                _config.Networks.Remove(profile);
                CloseTomlEditor(profile.NetworkId);
                if (_selectedNetworkId == profile.NetworkId)
                    _selectedNetworkId = _config.Networks[0].NetworkId;
                SaveConfig();
                RenderActiveRoute();
            };
            Grid.SetColumn(delBtn, 4);
            headerGrid.Children.Add(delBtn);
        }

        var header = new Border
        {
            Background = RgbBrush(35, 33, 46),
            Padding = new Thickness(14, 10, 12, 10),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = headerGrid
        };

        var cardStack = new StackPanel();
        cardStack.Children.Add(header);

        if (!collapsed)
        {
            var bodyStack = new StackPanel();
            if (peers.Count == 0)
            {
                bodyStack.Children.Add(new TextBlock
                {
                    Text = Tr("当前暂无在线节点", "No peers online"),
                    FontSize = 12.5,
                    Foreground = RgbBrush(107, 114, 128),
                    Margin = new Thickness(16, 12, 16, 12)
                });
            }
            else
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    bodyStack.Children.Add(BuildOverviewPeerRow(networkId, peers[i], isLast: i == peers.Count - 1));
                }
            }

            var bodyBorder = new Border
            {
                Tag = PeerGroupTag,
                BorderBrush = RgbBrush(43, 43, 54),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = bodyStack
            };
            cardStack.Children.Add(bodyBorder);
        }

        var card = new Border
        {
            Background = RgbBrush(26, 26, 32),
            BorderBrush = RgbBrush(43, 43, 54),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Tag = networkId,
            Child = cardStack
        };

        EnableNetworkCardInteraction(_overviewCardsPanel!, card, header, networkId, canReorder);
        return card;
    }

    private Border BuildOverviewPeerRow(string networkId, HostPeerInfo peer, bool isLast)
    {
        string peerKey = PeerRowKey(networkId, peer);
        bool expanded = _expandedPeerKeys.Contains(peerKey);
        string bareIp = StripMask(peer.Ipv4);
        string route = string.IsNullOrWhiteSpace(peer.RouteType)
            ? (peer.IsSelf ? "LOCAL" : "-")
            : peer.RouteType.ToUpperInvariant();

        var mainGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 12
        };

        // 左列：主机名 + 虚拟 IP 与一键复制
        var leftStack = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var hostLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (UiIcons.Create(UiIconNames.Monitor, 14, RgbBrush(156, 163, 175)) is { } monIcon)
        {
            hostLine.Children.Add(monIcon);
        }
        hostLine.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(peer.Hostname) ? "-" : peer.Hostname,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = RgbBrush(243, 244, 246),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        leftStack.Children.Add(hostLine);

        var ipLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        ipLine.Children.Add(new TextBlock
        {
            Text = bareIp,
            FontSize = 13,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
            Foreground = RgbBrush(56, 189, 248),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (bareIp != "-")
        {
            var copyBtn = UiIcons.IconButton(UiIconNames.Copy, Tr($"复制 {bareIp}", $"Copy {bareIp}"), bordered: false, size: 22);
            copyBtn.Foreground = RgbBrush(107, 114, 128);
            copyBtn.Content = UiIcons.CreateFollowingForeground(UiIconNames.Copy, 13, copyBtn);
            copyBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                try
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } clip)
                    {
                        await clip.SetTextAsync(bareIp);
                        ShowNotification(Tr($"已复制 IP：{bareIp}", $"Copied IP: {bareIp}"), UiNotifySeverities.Success);
                    }
                }
                catch
                {
                }
            };
            ipLine.Children.Add(copyBtn);
        }
        leftStack.Children.Add(ipLine);
        mainGrid.Children.Add(leftStack);

        // 右列：路由模式徽标（LOCAL / P2P / RELAY）+ 信号条与延迟
        var rightStack = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var (badgeBg, badgeFg) = RouteBadgeColors(peer.IsSelf, route);
        rightStack.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 2, 9, 2),
            Background = badgeBg,
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = new TextBlock
            {
                Text = route,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = badgeFg
            }
        });

        var latencyRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        string formattedLatency = FormatLatency(peer.IsSelf, peer.LatencyMs, out double? latencyValue);
        if (latencyValue is { } ms)
        {
            latencyRow.Children.Add(CreateSignalBars(ms));
        }
        latencyRow.Children.Add(new TextBlock
        {
            Text = formattedLatency,
            FontSize = 12.5,
            Foreground = latencyValue is not null ? RgbBrush(209, 213, 219) : RgbBrush(107, 114, 128),
            VerticalAlignment = VerticalAlignment.Center
        });
        rightStack.Children.Add(latencyRow);
        Grid.SetColumn(rightStack, 1);
        mainGrid.Children.Add(rightStack);

        // 最右侧展开箭头
        if (UiIcons.Create(expanded ? UiIconNames.ChevronDown : UiIconNames.ChevronRight, 14, RgbBrush(107, 114, 128)) is { } detailChevron)
        {
            detailChevron.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(detailChevron, 2);
            mainGrid.Children.Add(detailChevron);
        }

        var rowContent = new StackPanel();
        rowContent.Children.Add(mainGrid);

        // 点击展开的内联详情条（展示丢包率、NAT 类型、完整网段等）
        if (expanded)
        {
            var details = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 18, LineSpacing = 6 };
            void AddMeta(string label, string? val)
            {
                string display = string.IsNullOrWhiteSpace(val) ? "—" : val;
                var pair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                pair.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = RgbBrush(107, 114, 128) });
                pair.Children.Add(new TextBlock { Text = display, FontSize = 12, Foreground = RgbBrush(229, 231, 235) });
                details.Children.Add(pair);
            }
            AddMeta(Tr("虚拟 IP", "Virtual IP"), string.IsNullOrWhiteSpace(peer.Ipv4) ? "—" : peer.Ipv4);
            AddMeta(Tr("传输模式", "Transport"), route);
            AddMeta(Tr("延迟 (RTT)", "Latency (RTT)"), formattedLatency);
            AddMeta(Tr("丢包率", "Packet loss"), peer.LossRate);
            AddMeta(Tr("NAT 类型", "NAT type"), peer.NatType);

            rowContent.Children.Add(new Border
            {
                Margin = new Thickness(0, 10, 0, 0),
                Padding = new Thickness(12, 8),
                CornerRadius = new CornerRadius(6),
                Background = RgbBrush(20, 20, 25),
                BorderBrush = RgbBrush(40, 40, 50),
                BorderThickness = new Thickness(1),
                Child = details
            });
        }

        var rowBorder = new Border
        {
            Padding = new Thickness(16, 12, 14, 12),
            Background = peer.IsSelf ? RgbBrush(31, 29, 44) : Brushes.Transparent,
            BorderBrush = RgbBrush(38, 38, 47),
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Tag = OverviewPeerRowTag,
            Child = rowContent
        };
        rowBorder.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed) return;
            if (e.Source is Visual src && src.GetSelfAndVisualAncestors().TakeWhile(v => v != rowBorder).Any(v => v is Button)) return;
            if (!_expandedPeerKeys.Add(peerKey)) _expandedPeerKeys.Remove(peerKey);
            RefreshOverviewInPlace(forceRebuild: true);
        };
        return rowBorder;
    }

    private static string PeerRowKey(string networkId, HostPeerInfo peer) =>
        $"{networkId}|{peer.Hostname}|{peer.Ipv4}";

    private static string StripMask(string? ipv4)
    {
        if (string.IsNullOrWhiteSpace(ipv4)) return "-";
        int slash = ipv4.IndexOf('/');
        return slash > 0 ? ipv4[..slash] : ipv4;
    }

    private static string FormatLatency(bool isSelf, string? raw, out double? ms)
    {
        ms = null;
        if (isSelf || string.IsNullOrWhiteSpace(raw) || raw.Trim() == "-") return "—";
        string trimmed = raw.Trim();
        string numeric = trimmed.EndsWith("ms", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^2].Trim()
            : trimmed;
        if (double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) && v >= 0)
        {
            ms = v;
            return $"{v.ToString("0.##", CultureInfo.InvariantCulture)} ms";
        }
        return trimmed;
    }

    private static (IBrush Background, IBrush Foreground) RouteBadgeColors(bool isSelf, string route)
    {
        if (isSelf || route == "LOCAL")
            return (new ImmutableSolidColorBrush(Color.FromArgb(62, 124, 92, 255)), RgbBrush(196, 181, 253));
        if (route is "P2P" or "DIRECT")
            return (new ImmutableSolidColorBrush(Color.FromArgb(52, 16, 185, 129)), RgbBrush(52, 211, 153));
        return (new ImmutableSolidColorBrush(Color.FromArgb(52, 245, 158, 11)), RgbBrush(251, 191, 36));
    }

    private static StackPanel CreateSignalBars(double latencyMs)
    {
        int activeBars = latencyMs < 60 ? 3 : latencyMs < 150 ? 2 : 1;
        IBrush activeBrush = latencyMs < 60 ? RgbBrush(52, 211, 153)
            : latencyMs < 150 ? RgbBrush(251, 191, 36)
            : RgbBrush(248, 113, 113);
        IBrush mutedBrush = RgbBrush(64, 64, 76);

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 2)
        };
        double[] heights = [4, 7, 10];
        for (int i = 0; i < heights.Length; i++)
        {
            panel.Children.Add(new Border
            {
                Width = 3,
                Height = heights[i],
                CornerRadius = new CornerRadius(1),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = i < activeBars ? activeBrush : mutedBrush
            });
        }
        return panel;
    }

    /// <summary>测试用：概览节点列表改用这些节点（不读核心）。</summary>
    internal IReadOnlyList<HostPeerInfo>? PeersForTest { get; set; }
}
