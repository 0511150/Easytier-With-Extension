using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Platform;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    private string _peerFilterNetworkId = "__all__";
    private ScrollViewer? _overviewScrollViewer;
    private TextBlock? _overviewCoreInfoText;
    private StackPanel? _overviewPeerRowsPanel;
    private readonly Dictionary<string, ToggleSwitch> _overviewToggles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _togglingNetworkIds = new(StringComparer.Ordinal);
    private bool _suppressOverviewToggleEvents;

    private void RenderOverviewPage()
    {
        // 上面的网络卡片按内容高度排列，Peer 节点卡片占满剩余高度、行在卡片内滚动（表头与上面的内容不随之滚走）
        var stack = new FillStackPanel { Spacing = 14 };
        var statuses = _etManager.GetNetworkStatuses(_config.Networks);
        UpdateNetworkIndicators(statuses);

        // 核心就绪时不占一行（3.0.4 起），只在核心缺失时显示警告
        var infoText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _overviewCoreInfoText = infoText;
        UpdateCoreInfoText();
        stack.Children.Add(infoText);

        // 新建网络实例：图标 + 文字，放在“组网 Peer 节点列表”标题右边（3.0.4 起）
        var addContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (UiIcons.Create(UiIconNames.Plus, 14, RgbBrush(229, 231, 235)) is { } plusIcon)
        {
            plusIcon.VerticalAlignment = VerticalAlignment.Center;
            addContent.Children.Add(plusIcon);
        }
        addContent.Children.Add(new TextBlock { Text = Tr("新建网络实例", "New network"), VerticalAlignment = VerticalAlignment.Center });
        var addBtn = new Button { Content = addContent, VerticalAlignment = VerticalAlignment.Center, Tag = OverviewAddNetworkTag };
        addBtn.Click += (_, _) =>
        {
            var np = NetworkProfile.CreateNew(Tr($"网络 {_config.Networks.Count + 1}", $"Network {_config.Networks.Count + 1}"));
            _config.Networks.Add(np);
            _selectedNetworkId = np.NetworkId;
            SaveConfig();
            RenderActiveRoute();
        };

        _overviewToggles.Clear();
        // 网络卡片可拖动排序（按住卡片空白处上下拖），顺序决定各处的显示顺序
        var networksPanel = new StackPanel { Spacing = 14 };
        stack.Children.Add(networksPanel);
        foreach (var net in _config.Networks)
        {
            var st = statuses.FirstOrDefault(s => s.NetworkId == net.NetworkId) ?? new HostNetworkStatus();

            var statusGrid = new Grid { ColumnSpacing = 12 };
            statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            statusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleText = new TextBlock
            {
                Text = net.Label,
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = RgbBrush(243, 244, 246),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var toggle = new ToggleSwitch
            {
                IsChecked = st.Running,
                OnContent = Tr("已连接", "Connected"),
                OffContent = Tr("已断开", "Disconnected"),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            _overviewToggles[net.NetworkId] = toggle;
            toggle.IsCheckedChanged += async (_, _) =>
            {
                if (_suppressOverviewToggleEvents) return;
                CancelCoreReconnect(net.NetworkId, resetFailures: true);
                _togglingNetworkIds.Add(net.NetworkId);
                toggle.IsEnabled = false;
                try
                {
                    if (toggle.IsChecked == true)
                        await _etManager.StartNetworkAsync(net, () => _config.Networks);
                    else if (!await _etManager.StopNetworkAsync(net.NetworkId, () => _config.Networks))
                        ShowNotification(Tr($"未能断开“{net.DisplayName}”：核心进程仍在运行，可以再试一次", $"Couldn't disconnect \"{net.DisplayName}\": the core process is still running. Try again"), EasyTierExt.Contracts.Ipc.UiNotifySeverities.Error);
                }
                catch (Exception ex)
                {
                    await ShowErrorAsync(Tr("操作失败", "Operation failed"), ex);
                }
                finally
                {
                    _togglingNetworkIds.Remove(net.NetworkId);
                    toggle.IsEnabled = true;
                    RefreshOverviewInPlace();
                }
            };

            var delBtn = new Button
            {
                Content = Tr("删除", "Delete"),
                IsEnabled = _config.Networks.Count > 1,
                VerticalAlignment = VerticalAlignment.Center
            };
            delBtn.Click += async (_, _) =>
            {
                if (!await ConfirmInWindowAsync(Tr("删除网络", "Delete network"),
                        Tr($"删除网络“{net.DisplayName}”？它的配置（网络名称、密钥等）会一起删除，无法恢复。正在运行的话会先断开。",
                            $"Delete network \"{net.DisplayName}\"? Its config (network name, secret and so on) is deleted too and can't be recovered. If it's running, it's disconnected first."),
                        primaryText: Tr("删除", "Delete"), danger: true))
                {
                    return;
                }
                if (!_config.Networks.Contains(net)) return;
                CancelCoreReconnect(net.NetworkId, resetFailures: true);
                if (!await _etManager.StopNetworkAsync(net.NetworkId, () => _config.Networks))
                {
                    // 核心还在运行时不删除：删了就再也无法从界面停止它
                    ShowNotification(Tr($"未能删除“{net.DisplayName}”：核心进程仍在运行，请先断开", $"Couldn't delete \"{net.DisplayName}\": the core process is still running. Disconnect it first"), EasyTierExt.Contracts.Ipc.UiNotifySeverities.Error);
                    RenderActiveRoute();
                    return;
                }
                _config.Networks.Remove(net);
                CloseTomlEditor(net.NetworkId);
                if (_selectedNetworkId == net.NetworkId)
                    _selectedNetworkId = _config.Networks[0].NetworkId;
                SaveConfig();
                RenderActiveRoute();
            };

            Grid.SetColumn(titleText, 0);
            Grid.SetColumn(toggle, 1);
            Grid.SetColumn(delBtn, 2);
            statusGrid.Children.Add(titleText);
            statusGrid.Children.Add(toggle);
            statusGrid.Children.Add(delBtn);

            var card = new Border
            {
                Background = RgbBrush(34, 34, 38),
                BorderBrush = RgbBrush(46, 46, 53),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(18, 10, 18, 10),
                Child = statusGrid,
                Tag = net.NetworkId,
                Cursor = new Cursor(StandardCursorType.SizeNorthSouth)
            };
            EnableNetworkDrag(networksPanel, card);
            networksPanel.Children.Add(card);
        }

        // Merged Peer Nodes Card
        var peerCard = CreateCard(Tr("组网 Peer 节点列表", "Peers on the network"));
        var peerStack = (StackPanel)peerCard.Child!;

        var filterBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var filterCombo = new ComboBox { MinWidth = 220 };
        filterCombo.Items.Add(new ComboBoxItem { Content = Tr("全部在线网络", "All online networks"), Tag = "__all__" });
        foreach (var n in _config.Networks)
        {
            filterCombo.Items.Add(new ComboBoxItem { Content = n.Label, Tag = n.NetworkId });
        }
        filterCombo.SelectedIndex = Math.Max(0, _config.Networks.FindIndex(n => n.NetworkId == _peerFilterNetworkId) + 1);
        filterCombo.SelectionChanged += (_, _) =>
        {
            if (filterCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag != _peerFilterNetworkId)
            {
                _peerFilterNetworkId = tag;
                RefreshOverviewPeersRows();
            }
        };
        var refreshBtn = UiIcons.IconButton(UiIconNames.Refresh, Tr("刷新节点", "Refresh peers"));
        refreshBtn.Click += (_, _) => RefreshOverviewInPlace();
        filterBar.Children.Add(filterCombo);
        filterBar.Children.Add(refreshBtn);
        // 标题与筛选栏同一行：标题在左、紧跟“新建网络实例”，网络下拉与刷新靠右
        var title = peerStack.Children[0];
        peerStack.Children.RemoveAt(0);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.Margin = new Thickness(0);
        filterBar.HorizontalAlignment = HorizontalAlignment.Right;
        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 12 };
        headerRow.Children.Add(title);
        Grid.SetColumn(addBtn, 1);
        headerRow.Children.Add(addBtn);
        Grid.SetColumn(filterBar, 3);
        headerRow.Children.Add(filterBar);
        peerStack.Children.Insert(0, headerRow);

        peerStack.Children.Add(CreatePeerRow(Tr("所属网络", "Network"), Tr("主机名", "Hostname"), Tr("虚拟 IP", "Virtual IP"), Tr("传输模式", "Transport"),
            Tr("延迟 (RTT)", "Latency (RTT)"), Tr("丢包率", "Packet loss"), Tr("NAT 类型", "NAT type"), isHeader: true));
        _overviewPeerRowsPanel = new StackPanel();
        peerStack.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _overviewPeerRowsPanel
        });
        RefreshOverviewPeersRows();

        // 卡片内容改为表格行布局：标题、筛选栏、表头按内容高度，节点行占满其余高度
        var peerGrid = new Grid { RowSpacing = peerStack.Spacing };
        foreach (var child in peerStack.Children.ToList())
        {
            peerStack.Children.Remove(child);
            peerGrid.RowDefinitions.Add(new RowDefinition(child is ScrollViewer ? new GridLength(1, GridUnitType.Star) : GridLength.Auto));
            Grid.SetRow(child, peerGrid.RowDefinitions.Count - 1);
            peerGrid.Children.Add(child);
        }
        peerCard.Child = peerGrid;

        stack.Children.Add(peerCard);
        stack.FillChild = peerCard;

        _overviewScrollViewer = new ScrollViewer { Content = stack };
        _overviewScrollViewer.SizeChanged += (_, e) => stack.ViewportHeight = e.NewSize.Height;
        ContentHost.Children.Clear();
        ContentHost.Children.Add(_overviewScrollViewer);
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
    /// 网络卡片拖动排序：在卡片空白处（不是开关、按钮）按下并移动超过几像素后开始拖动，经过其他卡片时即时换位，
    /// 松开后按新顺序保存（<see cref="ReorderNetworks"/>）。
    /// </summary>
    private void EnableNetworkDrag(StackPanel panel, Border card)
    {
        Point? pressedAt = null;
        bool dragging = false;

        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
            if (e.Source is Visual src && src.GetSelfAndVisualAncestors().TakeWhile(v => v != card)
                    .Any(v => v is Avalonia.Controls.Primitives.ToggleButton or Button)) return;
            pressedAt = e.GetPosition(panel);
        };
        card.PointerMoved += (_, e) =>
        {
            if (pressedAt is not { } start) return;
            var pos = e.GetPosition(panel);
            if (!dragging)
            {
                if (Math.Abs(pos.Y - start.Y) < 5) return;
                dragging = true;
                e.Pointer.Capture(card);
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
            if (!dragging) return;
            dragging = false;
            card.Opacity = 1;
            card.BorderBrush = RgbBrush(46, 46, 53);
            if (apply) ReorderNetworks([.. panel.Children.Select(c => c.Tag).OfType<string>()]);
        }
        card.PointerReleased += (_, e) =>
        {
            e.Pointer.Capture(null);
            End(apply: true);
        };
        card.PointerCaptureLost += (_, _) => End(apply: true);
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

    private void RefreshOverviewInPlace(List<HostNetworkStatus>? statuses = null)
    {
        if (_activeRoute != "core:overview") return;
        if (_overviewScrollViewer is null || _overviewToggles.Count != _config.Networks.Count ||
            _config.Networks.Any(n => !_overviewToggles.ContainsKey(n.NetworkId)))
        {
            RenderOverviewPage();
            return;
        }

        statuses ??= _etManager.GetNetworkStatuses(_config.Networks);
        UpdateNetworkIndicators(statuses);
        UpdateCoreInfoText();

        foreach (var net in _config.Networks)
        {
            if (_togglingNetworkIds.Contains(net.NetworkId)) continue;
            if (!_overviewToggles.TryGetValue(net.NetworkId, out var toggle)) continue;

            var running = statuses.FirstOrDefault(s => s.NetworkId == net.NetworkId)?.Running ?? false;
            if (toggle.IsChecked != running)
            {
                _suppressOverviewToggleEvents = true;
                try
                {
                    toggle.IsChecked = running;
                }
                finally
                {
                    _suppressOverviewToggleEvents = false;
                }
            }
        }

        RefreshOverviewPeersRows();
    }

    /// <summary>测试用：概览节点列表改用这些节点（不读核心）。</summary>
    internal IReadOnlyList<HostPeerInfo>? PeersForTest { get; set; }

    private void RefreshOverviewPeersRows()
    {
        if (_overviewPeerRowsPanel is null) return;

        _overviewPeerRowsPanel.Children.Clear();
        var peers = (PeersForTest ?? _etManager.GetPeers(_peerFilterNetworkId == "__all__" ? null : _peerFilterNetworkId, includeSelf: true))
            .Where(EasyTierManager.IsVisiblePeer)
            .ToList();
        if (peers.Count == 0)
        {
            _overviewPeerRowsPanel.Children.Add(new TextBlock
            {
                Text = Tr("当前暂无在线节点", "No peers online"),
                Foreground = RgbBrush(107, 114, 128),
                Margin = new Thickness(8, 12, 8, 4)
            });
            return;
        }

        // 按网络分组：每个网络一个主题色描边的分组，本机在组内第一行（深色底），组内行之间是浅色分隔线
        var order = _config.Networks.Select((n, i) => (n.NetworkId, i)).ToDictionary(x => x.NetworkId, x => x.i);
        var groups = peers.GroupBy(p => p.NetworkId)
            .OrderBy(g => order.TryGetValue(g.Key, out var i) ? i : int.MaxValue)
            .ThenBy(g => g.First().NetworkName, StringComparer.CurrentCulture);
        foreach (var group in groups)
        {
            var rows = group.OrderByDescending(p => p.IsSelf).ToList();
            var stack = new StackPanel();
            for (int i = 0; i < rows.Count; i++)
            {
                var p = rows[i];
                var displayIp = string.IsNullOrWhiteSpace(p.Ipv4) ? "-" : p.Ipv4;
                stack.Children.Add(CreatePeerRow(p.NetworkName, p.Hostname, displayIp, p.RouteType.ToUpperInvariant(), p.LatencyMs, p.LossRate, p.NatType,
                    isHeader: false, isSelf: p.IsSelf, isFirstInGroup: i == 0, isLastInGroup: i == rows.Count - 1));
            }
            _overviewPeerRowsPanel.Children.Add(CreatePeerGroup(stack));
        }
    }
}
