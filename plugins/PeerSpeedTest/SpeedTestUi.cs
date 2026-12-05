using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using PeerSpeedTest.Engine;

namespace PeerSpeedTest;

/// <summary>节点列表里的一行（发现服务对端的快照）。</summary>
public sealed record PeerView(
    string Id,
    string NetworkName,
    string Hostname,
    string Ipv4,
    string RouteType,
    string Latency,
    bool Compatible,
    int MaxStreams,
    string? LastResult);

/// <summary>正在被别人测速。</summary>
public sealed record IncomingView(string Hostname, string RemoteIp);

/// <summary>
/// 页面模型：测速状态快照 + 节点 / 记录 + 纯界面状态（曲线是否展开、展开的记录）。界面完全由它派生，
/// 同一个模型重复构建得到相同的 Schema 与值。
/// </summary>
public sealed record SpeedPageModel(
    SpeedTestSnapshot Test,
    IReadOnlyList<PeerView> Peers,
    IncomingView? Incoming,
    bool BusyElsewhere,
    string? ServiceNotice,
    IReadOnlyList<HistoryEntry> History,
    bool? CurveExpanded,
    string? ExpandedHistoryId,
    int DefaultStreams,
    DateTime Now,
    bool HistoryOpen = false);

/// <summary>
/// 对端测速页面（状态驱动 + 渐进式披露）。两种布局由同一个 <see cref="SpeedPageModel"/> 派生：
/// <list type="bullet">
/// <item>新主程序（<see cref="RequiredFeatures"/> 都支持）：Schema 一次提交全部区域，按状态用 <c>visible:&lt;id&gt;</c> 显示 / 隐藏（带过渡动画），
/// 节点“测速”按钮弹出线程菜单，记录表填满剩余高度并虚拟化滚动、可展开详情。</item>
/// <item>旧主程序：只提交当前状态需要的区域（结构变化时重新 <c>ui.setSchema</c>），线程在页面内的选择行里选，记录只发最近 <see cref="LegacyHistoryRows"/> 条。</item>
/// </list>
/// </summary>
public static class SpeedTestUi
{
    /// <summary>界面上只展示节点名称；名称为空时才退回显示地址，避免空白。</summary>
    public static string Who(string? hostname, object? address) =>
        string.IsNullOrWhiteSpace(hostname) ? address?.ToString() ?? string.Empty : hostname.Trim();

    /// <summary>
    /// 主程序支持 <c>ui.notify</c> 时，“已取消 / 测速失败 / 等待超时”改为一行顶栏通知（随后回到空闲，不在页面上留结果行）；
    /// 其余状态（含测速完成的结果摘要）返回 null，照常显示在页面上。文本按通知规范精简：一行、不带句号。
    /// </summary>
    public static (string Text, string Severity)? OutcomeNotice(SpeedTestSnapshot t) => t.Phase switch
    {
        SpeedTestPhase.Cancelled => ("已取消测速", "info"),
        SpeedTestPhase.Failed when t.TimedOut => (BriefReason(t.Message, "对方未响应测速请求"), "warning"),
        SpeedTestPhase.Failed => ($"测速失败：{BriefReason(t.Message, "未知错误")}", "error"),
        _ => null
    };

    /// <summary>失败原因的第一小句（去掉括号里的补充说明与“，”之后的建议），为空时用 <paramref name="fallback"/>。</summary>
    public static string BriefReason(string? message, string fallback)
    {
        string text = (message ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        int cut = text.IndexOfAny(['（', '，', '。', '(']);
        if (cut > 0) text = text[..cut];
        text = text.Trim();
        return text.Length == 0 ? fallback : text;
    }

    public const int LegacyHistoryRows = 20;
    public const int HistoryPageSize = 20;

    private const string UpColor = "#3B82F6";
    private const string DownColor = "#34D399";

    // 新布局的键
    public const string SectionSpeed = "speed";
    public const string SectionConsole = "console";
    public const string SectionHistory = "history";
    public const string KeyNotice = "notice";
    public const string KeyPeers = "peers";
    public const string KeyIncoming = "incoming";
    public const string KeyTask = "task";
    public const string KeyMetrics = "metrics";
    public const string KeyChart = "chart";
    public const string KeyHistory = "history_table";
    public const string KeyRefresh = "btn_refresh";
    public const string KeyClearHistory = "btn_clear_history";
    public const string KeyHistoryButton = "btn_history";

    // 旧布局的键
    public const string SectionConfig = "config";
    public const string KeyPeersTable = "peers_table";
    public const string KeyStatus = "status";
    public const string KeyPhase = "phase";
    public const string KeyLive = "live";
    public const string KeyStreams = "cfg_streams";
    public const string KeyConfigStatus = "cfg_status";
    public const string KeyStart = "btn_start";
    public const string KeyCancel = "btn_cancel";
    public const string KeyDismiss = "btn_dismiss";
    public const string KeyToggleChart = "btn_toggle_chart";

    // 行操作 / 任务按钮
    public const string ActionTest = "test";
    public const string ActionToggle = "toggle";
    public const string TaskCancel = "cancel";
    public const string TaskStop = "stop";
    public const string TaskRetry = "retry";
    public const string TaskDismiss = "dismiss";
    public const string TaskAbort = "abort";
    public const string TaskToggleChart = "toggle_chart";
    public const string TaskStreamsPrefix = "streams:";

    /// <summary>新布局需要的主程序界面能力；缺任何一项都用旧布局。</summary>
    public static readonly string[] RequiredFeatures =
    [
        UiFeatures.Visibility, UiFeatures.RowActionMenu, UiFeatures.ItemList, UiFeatures.Activity, UiFeatures.Metrics,
        UiFeatures.TablePaging, UiFeatures.TableRowDetail, UiFeatures.SectionFill, UiFeatures.SectionHeader, UiFeatures.ItemStyle
    ];

    public static bool SupportsModern(Func<string, bool> hasUiFeature) => RequiredFeatures.All(hasUiFeature);

    // ---------------- 派生状态 ----------------

    /// <summary>速率曲线是否展开：测速中默认展开、完成后默认收起；用户点过“查看 / 收起曲线”后以用户的选择为准（不会被强制收起）。</summary>
    public static bool ChartVisible(SpeedPageModel m) => m.Test.Phase switch
    {
        SpeedTestPhase.Running => m.CurveExpanded ?? true,
        SpeedTestPhase.Completed => m.CurveExpanded ?? false,
        _ => false
    };

    /// <summary>新布局各区域的显示状态（分组 id / 控件 key → 是否显示）。</summary>
    public static IReadOnlyDictionary<string, bool> Visibility(SpeedPageModel m)
    {
        var t = m.Test;
        bool peers = PeerRowsSource(m).Count > 0;
        bool notice = !peers || m.ServiceNotice is not null;
        bool incoming = m.Incoming is not null;
        bool task = t.Phase is SpeedTestPhase.Configuring or SpeedTestPhase.Pending or SpeedTestPhase.Running or SpeedTestPhase.Cancelled or SpeedTestPhase.Failed;
        bool metrics = t.Phase is SpeedTestPhase.Running or SpeedTestPhase.Completed;
        bool chart = ChartVisible(m);
        return new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [KeyNotice] = notice,
            [KeyPeers] = peers,
            [SectionConsole] = incoming || task || metrics,
            [KeyIncoming] = incoming,
            [KeyTask] = task,
            [KeyMetrics] = metrics,
            [KeyChart] = chart
        };
    }

    private static List<PeerView> PeerRowsSource(SpeedPageModel m)
    {
        var t = m.Test;
        if (t.IsActive && t.Target is { } target)
        {
            // 等待 / 测速中只保留被测节点，其他节点暂时不能测速
            var own = m.Peers.FirstOrDefault(p => p.Id == target.PeerId)
                      ?? new PeerView(target.PeerId, target.NetworkName, target.Hostname, target.Ipv4, target.RouteType, target.Latency, true, target.MaxStreams, null);
            return [own];
        }
        return m.Peers.ToList();
    }

    // ---------------- Schema ----------------

    public static UiPageSchema BuildSchema(SpeedPageModel m, bool modern, UiSection? consent = null)
    {
        var sections = new List<UiSection>();
        if (consent is not null) sections.Add(consent);
        sections.AddRange(modern ? ModernSections(m) : LegacySections(m));
        return new UiPageSchema { Sections = sections };
    }

    /// <summary>旧布局的结构签名：变化时需要重新提交 Schema。</summary>
    public static string StructureSignature(SpeedPageModel m) =>
        string.Join("|", LegacySections(m).Select(s => $"{s.Id}:{s.Title}:{string.Join(",", s.Items.Select(i => i.Key + "/" + i.Label))}"));

    private static List<UiSection> ModernSections(SpeedPageModel m)
    {
        var vis = Visibility(m);
        bool Hidden(string id) => !vis[id];
        var sections = new List<UiSection>
        {
            new UiSection
            {
                Id = SectionSpeed,
                Title = "网络测速",
                HeaderItems =
                [
                    new UiItem { Key = KeyRefresh, Type = "icon_button", Label = "刷新节点", Icon = UiIconNames.Refresh },
                    // 测速记录收在按钮里（浮层），页面上只有节点与当前测速
                    new UiItem { Key = KeyHistoryButton, Type = "button", Label = "测速记录", Icon = UiIconNames.Document }
                ],
                Items =
                [
                    new UiItem { Key = KeyNotice, Type = "text", Hidden = Hidden(KeyNotice) },
                    new UiItem
                    {
                        Key = KeyPeers,
                        Type = "item_list",
                        Hidden = Hidden(KeyPeers),
                        RowActions =
                        [
                            new UiRowAction
                            {
                                Id = ActionTest, Label = "测速", Style = UiItemStyles.Accent,
                                WhenKey = "action", WhenEquals = UiValues.Json(ActionTest), Menu = UiValues.Json(StreamsMenu(m.DefaultStreams, SpeedProtocol.MaxStreams))
                            },
                            new UiRowAction
                            {
                                Id = ActionTest, Label = "重新测速", Style = UiItemStyles.Link,
                                WhenKey = "action", WhenEquals = UiValues.Json("retest"), Menu = UiValues.Json(StreamsMenu(m.DefaultStreams, SpeedProtocol.MaxStreams))
                            }
                        ]
                    }
                ]
            },
            new UiSection
            {
                Id = SectionConsole,
                Hidden = Hidden(SectionConsole),
                // 当前测速占满剩余高度、内容过高时在卡片内滚动，页面本身不滚动
                Fill = true,
                Items =
                [
                    new UiItem { Key = KeyIncoming, Type = "activity", Hidden = Hidden(KeyIncoming) },
                    new UiItem { Key = KeyTask, Type = "activity", Hidden = Hidden(KeyTask) },
                    new UiItem { Key = KeyMetrics, Type = "metrics", Hidden = Hidden(KeyMetrics) },
                    new UiItem { Key = KeyChart, Type = "chart", Hidden = Hidden(KeyChart), Value = UiValues.Json(BuildChart(m)) }
                ]
            }
        };
        if (!m.HistoryOpen) return sections;
        sections.Add(
            new UiSection
            {
                Id = SectionHistory,
                Title = "测速记录",
                Overlay = KeyHistoryButton,
                HeaderItems = [new UiItem { Key = KeyClearHistory, Type = "button", Label = "清空" }],
                Items =
                [
                    new UiItem
                    {
                        Key = KeyHistory,
                        Type = "table",
                        Placeholder = "暂无测速记录",
                        Expandable = true,
                        PageSize = HistoryPageSize,
                        Columns =
                        [
                            new() { Key = "peer", Label = "节点" },
                            new() { Key = "up", Label = "↑ 上行" },
                            new() { Key = "down", Label = "↓ 下行" },
                            new() { Key = "time", Label = "时间" }
                        ],
                        Rows = []
                    }
                ]
            });
        return sections;
    }

    private static List<UiSection> LegacySections(SpeedPageModel m)
    {
        var t = m.Test;
        var sections = new List<UiSection>();
        bool hasPeers = PeerRowsSource(m).Count > 0;

        var peerItems = new List<UiItem>();
        if (!hasPeers || m.ServiceNotice is not null)
        {
            peerItems.Add(new UiItem { Key = KeyNotice, Type = "text" });
        }
        if (hasPeers)
        {
            peerItems.Add(new UiItem
            {
                Key = KeyPeersTable,
                Type = "table",
                Label = "在线节点",
                Columns =
                [
                    new() { Key = "network_name", Label = "所属网络" },
                    new() { Key = "hostname", Label = "节点名称" },
                    new() { Key = "route_type", Label = "链路" },
                    new() { Key = "latency", Label = "延迟" },
                    new() { Key = "state", Label = "状态" },
                    new() { Key = "last_result", Label = "最近结果" }
                ],
                RowActions = [new() { Id = ActionTest, Label = "测速", WhenKey = "can_test", WhenEquals = UiValues.Json(true) }],
                Rows = []
            });
        }
        sections.Add(new UiSection { Id = SectionSpeed, Title = "组网内可测速节点", Items = peerItems });

        if (t.Phase == SpeedTestPhase.Configuring && t.Target is { } cfgTarget)
        {
            sections.Add(new UiSection
            {
                Id = SectionConfig,
                Title = $"测速配置 · {cfgTarget.Hostname}",
                Compact = true,
                Items =
                [
                    new UiItem { Key = KeyConfigStatus, Type = "status" },
                    new UiItem
                    {
                        Key = KeyStreams, Type = "segmented", Label = "并发线程",
                        Options = SpeedProtocol.StreamOptions.Select(n => UiValues.Option(StreamsText(n), n)).ToList()
                    },
                    new UiItem { Key = KeyStart, Type = "button", Label = "开始测速", Style = UiItemStyles.Accent },
                    new UiItem { Key = KeyCancel, Type = "button", Label = "取消" }
                ]
            });
        }

        bool console = m.Incoming is not null || t.IsActive || t.IsTerminal;
        if (console)
        {
            var items = new List<UiItem> { new() { Key = KeyStatus, Type = "status", Label = "当前状态" } };
            switch (t.Phase)
            {
                case SpeedTestPhase.Pending:
                    items.Add(new UiItem { Key = KeyPhase, Type = "progress", Label = "等待对方同意" });
                    break;
                case SpeedTestPhase.Running:
                    items.Add(new UiItem { Key = KeyLive, Type = "stats" });
                    if (ChartVisible(m)) items.Add(new UiItem { Key = KeyChart, Type = "chart", Label = "速率曲线" });
                    items.Add(new UiItem { Key = KeyPhase, Type = "progress", Label = "阶段进度" });
                    break;
                case SpeedTestPhase.Completed:
                    items.Add(new UiItem { Key = KeyLive, Type = "stats" });
                    if (ChartVisible(m)) items.Add(new UiItem { Key = KeyChart, Type = "chart", Label = "速率曲线" });
                    break;
            }
            if (t.Phase is SpeedTestPhase.Running or SpeedTestPhase.Completed)
            {
                items.Add(new UiItem { Key = KeyToggleChart, Type = "button", Label = ChartVisible(m) ? "收起曲线" : "查看曲线" });
            }
            if (t.IsActive)
            {
                items.Add(new UiItem { Key = KeyCancel, Type = "button", Label = t.Phase == SpeedTestPhase.Pending ? "取消" : "停止测速", Danger = true });
            }
            else if (m.Incoming is not null)
            {
                items.Add(new UiItem { Key = KeyCancel, Type = "button", Label = "中止被测速", Danger = true });
            }
            if (t.IsTerminal)
            {
                items.Add(new UiItem { Key = KeyDismiss, Type = "button", Label = "关闭" });
            }
            sections.Add(new UiSection { Id = SectionConsole, Title = "测速", Items = items });
        }

        sections.Add(new UiSection
        {
            Id = SectionHistory,
            Title = "测速记录",
            Items =
            [
                new UiItem
                {
                    Key = KeyHistory,
                    Type = "table",
                    Label = "最近记录",
                    Placeholder = "暂无测速记录",
                    Columns =
                    [
                        new() { Key = "time", Label = "时间" },
                        new() { Key = "peer", Label = "节点" },
                        new() { Key = "route_type", Label = "链路" },
                        new() { Key = "ping", Label = "延迟 / 抖动" },
                        new() { Key = "up", Label = "上传（后 5 秒）" },
                        new() { Key = "down", Label = "下载（后 5 秒）" },
                        new() { Key = "note", Label = "备注" }
                    ],
                    Rows = []
                },
                new UiItem { Key = KeyClearHistory, Type = "button", Label = "清空记录" }
            ]
        });
        return sections;
    }

    // ---------------- 值 ----------------

    /// <summary>当前状态下全部控件的值（新布局含 <c>visible:</c> 键）。调用方按 JSON 比较，只推送变化的键。</summary>
    public static Dictionary<string, object?> BuildValues(SpeedPageModel m, bool modern)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (modern)
        {
            foreach (var (id, visible) in Visibility(m)) values[UiVisibility.Key(id)] = visible;
            values[KeyNotice] = NoticeText(m);
            values[KeyPeers] = PeerRows(m);
            values[KeyIncoming] = IncomingValue(m);
            values[KeyTask] = TaskValue(m);
            values[KeyMetrics] = MetricsValue(m);
            values[KeyChart] = BuildChart(m);
            values[KeyHistory] = HistoryRows(m);
        }
        else
        {
            values[KeyNotice] = NoticeText(m);
            values[KeyPeersTable] = LegacyPeerRows(m);
            values[KeyStatus] = LegacyStatus(m);
            values[KeyConfigStatus] = m.Test.Target is { } target ? ConfigHint(target) : string.Empty;
            values[KeyStreams] = m.DefaultStreams;
            values[KeyPhase] = LegacyPhase(m);
            values[KeyLive] = LegacyLive(m);
            values[KeyChart] = BuildChart(m);
            values[KeyHistory] = LegacyHistoryRowsValue(m);
        }
        return values;
    }

    private static string NoticeText(SpeedPageModel m) =>
        m.ServiceNotice ?? (PeerRowsSource(m).Count == 0 ? "暂无可测速节点 · 组网内其他节点安装并启用“对端测速”后会显示在这里" : string.Empty);

    /// <summary>线程数的显示文字：1 为“单线程”，多条为“多线程”，未知为“-”。</summary>
    public static string StreamsText(int streams) => streams <= 0 ? "-" : streams == 1 ? "单线程" : "多线程";

    /// <summary>线程选择菜单：标题行 + 单线程 / 多线程（勾选上次的选择；对方只支持单线程时多线程不可选）。</summary>
    public static object[] StreamsMenu(int selected, int maxStreams) =>
    [
        new { label = "并发线程", disabled = true },
        new { separator = true },
        .. SpeedProtocol.StreamOptions.Select(n => (object)new
        {
            id = n.ToString(),
            label = n switch
            {
                1 => "单线程 · 接近单个应用",
                _ => "多线程 · 更易跑满带宽"
            } + (n > 1 && maxStreams <= 1 ? "（对方不支持）" : string.Empty),
            @checked = n == selected,
            disabled = n > 1 && maxStreams <= 1
        })
    ];

    private static string PeerSubtitle(PeerView p, bool multipleNetworks)
    {
        var parts = new List<string>();
        if (multipleNetworks && !string.IsNullOrEmpty(p.NetworkName)) parts.Add(p.NetworkName);
        parts.Add(SpeedFormat.Route(p.RouteType));
        if (p.Latency != "-") parts.Add(p.Latency);
        return string.Join(" · ", parts);
    }

    private static List<Dictionary<string, object?>> PeerRows(SpeedPageModel m)
    {
        var t = m.Test;
        bool multiple = m.Peers.Select(p => p.NetworkName).Distinct().Count() > 1;
        bool canStart = !t.IsActive && !m.BusyElsewhere;
        return PeerRowsSource(m).Select(p =>
        {
            bool isTarget = t.Target?.PeerId == p.Id;
            object? status = null;
            if (isTarget && t.Phase == SpeedTestPhase.Pending) status = new { text = "等待确认", tone = UiTones.Accent };
            else if (isTarget && t.Phase == SpeedTestPhase.Running) status = new { text = "测速中", tone = UiTones.Accent };
            else if (!p.Compatible) status = new { text = "对方版本过旧", tone = UiTones.Warning };
            else if (!string.IsNullOrEmpty(p.LastResult)) status = new { text = p.LastResult, tone = UiTones.Muted };

            string action = !p.Compatible || !canStart ? "none" : isTarget && t.IsTerminal ? "retest" : ActionTest;
            return new Dictionary<string, object?>
            {
                ["id"] = p.Id,
                ["title"] = p.Hostname,
                ["subtitle"] = PeerSubtitle(p, multiple),
                ["dot"] = p.Compatible ? UiTones.Success : UiTones.Muted,
                ["status"] = status,
                ["action"] = action,
                ["menus"] = new Dictionary<string, object> { [ActionTest] = StreamsMenu(m.DefaultStreams, p.MaxStreams) }
            };
        }).ToList();
    }

    private static object? IncomingValue(SpeedPageModel m) => m.Incoming is { } s
        ? new
        {
            busy = true,
            text = $"正在被 {Who(s.Hostname, s.RemoteIp)} 测速",
            sub = $"测速流量会占用本机带宽，可随时中止",
            actions = new object[] { new { id = TaskAbort, label = "中止", style = UiItemStyles.Danger } }
        }
        : new { text = string.Empty };

    private static string ConfigHint(SpeedTestTarget target) =>
        $"{Who(target.Hostname, target.Ipv4)} · 多线程更容易跑满带宽，单线程更接近单个应用的实际速度" +
        (target.MaxStreams < SpeedProtocol.MaxStreams ? $" · 对方最多支持 {target.MaxStreams} 线程" : string.Empty);

    private static int PendingSecondsLeft(SpeedPageModel m) =>
        m.Test.PendingSince is { } since
            ? Math.Max(0, (int)Math.Ceiling(SpeedProtocol.ConsentTimeoutMs / 1000.0 - (m.Now - since).TotalSeconds))
            : SpeedProtocol.ConsentTimeoutMs / 1000;

    private static (string Text, double Percent) StageProgress(SpeedTestSnapshot t)
    {
        double total = SpeedProtocol.PhaseDurationMs / 1000.0;
        switch (t.Stage)
        {
            case SpeedTestStage.Upload:
            {
                double s = t.UpSamples.Count > 0 ? t.UpSamples[^1].Seconds : 0;
                return ($"上传阶段 · {Math.Floor(s):0} / {total:0} 秒", Math.Clamp(s / total * 100, 0, 100));
            }
            case SpeedTestStage.Download:
            {
                double s = t.DownSamples.Count > 0 ? t.DownSamples[^1].Seconds : 0;
                return ($"下载阶段 · {Math.Floor(s):0} / {total:0} 秒", Math.Clamp(s / total * 100, 0, 100));
            }
            default:
                return ("延迟测试", -1);
        }
    }

    private static string TargetLine(SpeedTestSnapshot t)
    {
        if (t.Target is not { } target) return string.Empty;
        var parts = new List<string> { target.Hostname, SpeedFormat.Route(target.RouteType), StreamsText(t.Streams) };
        if (t.StreamsNote is { } note) parts.Add(note);
        return string.Join(" · ", parts);
    }

    private static object TaskValue(SpeedPageModel m)
    {
        var t = m.Test;
        object[] RetryActions() => t.Target is not null && m.Peers.Any(p => p.Id == t.Target.PeerId && p.Compatible) && !m.BusyElsewhere
            ? [new { id = TaskRetry, label = "重新测速", style = UiItemStyles.Accent }, new { id = TaskDismiss, label = "关闭" }]
            : [new { id = TaskDismiss, label = "关闭" }];

        switch (t.Phase)
        {
            case SpeedTestPhase.Configuring when t.Target is { } target:
                return new
                {
                    text = $"选择并发线程 · {target.Hostname}",
                    sub = ConfigHint(target),
                    actions = SpeedProtocol.StreamOptions
                        .Select(n => (object)new
                        {
                            id = TaskStreamsPrefix + n,
                            label = StreamsText(n),
                            style = n == m.DefaultStreams ? UiItemStyles.Accent : null,
                            disabled = n > 1 && target.MaxStreams <= 1
                        })
                        .Append(new { id = TaskCancel, label = "取消" })
                        .ToArray()
                };
            case SpeedTestPhase.Pending:
                return new
                {
                    busy = true,
                    text = "等待对端接受测速请求",
                    sub = $"{TargetLine(t)} · 对方同意后自动开始（{PendingSecondsLeft(m)} 秒后失效）",
                    actions = new object[] { new { id = TaskCancel, label = "取消" } }
                };
            case SpeedTestPhase.Running:
            {
                var (text, percent) = StageProgress(t);
                return new
                {
                    text,
                    sub = TargetLine(t),
                    progress = percent,
                    actions = new object[] { new { id = TaskStop, label = "停止" } }
                };
            }
            case SpeedTestPhase.Cancelled:
                return new { severity = "warning", text = "已取消测速", sub = $"{t.Target?.Hostname} · 测速连接已释放", actions = RetryActions() };
            case SpeedTestPhase.Failed:
                return new
                {
                    severity = "error",
                    text = t.TimedOut ? "等待超时" : "测速失败",
                    sub = string.IsNullOrEmpty(t.Target?.Hostname) ? t.Message : $"{t.Target!.Hostname} · {t.Message}",
                    actions = RetryActions()
                };
            default:
                return new { text = string.Empty };
        }
    }

    private static object MetricItem(string label, double? mbps, string tone)
    {
        if (mbps is not { } v) return new { label, value = "—", unit = string.Empty, tone };
        var (value, unit) = SpeedFormat.RateParts(v);
        return new { label, value, unit, tone };
    }

    private static double? LiveMbps(IReadOnlyList<SpeedSample> samples, PhaseResult? result) =>
        result is not null ? result.AverageBps / 1e6 : samples.Count > 0 ? samples[^1].Bps / 1e6 : null;

    private static object MetricsValue(SpeedPageModel m)
    {
        var t = m.Test;
        bool chart = ChartVisible(m);
        var toggle = new object[] { new { id = TaskToggleChart, label = chart ? "收起曲线 ⌃" : "查看曲线 ⌄" } };
        switch (t.Phase)
        {
            case SpeedTestPhase.Running:
                return new
                {
                    actions = toggle,
                    items = new[]
                    {
                        MetricItem(t.Up is null ? "实时上传" : "上传（后 5 秒）", LiveMbps(t.UpSamples, t.Up), UiTones.Accent),
                        MetricItem(t.Down is null ? "实时下载" : "下载（后 5 秒）", t.Stage == SpeedTestStage.Download || t.Down is not null ? LiveMbps(t.DownSamples, t.Down) : null, UiTones.Success)
                    },
                    note = t.Ping is { } livePing ? $"延迟 {SpeedFormat.Number(livePing.AvgMs)} ms · 抖动 {SpeedFormat.Number(livePing.JitterMs)} ms" : null
                };
            case SpeedTestPhase.Completed:
            {
                var ping = t.Ping;
                return new
                {
                    title = "测速完成",
                    severity = "success",
                    actions = toggle,
                    items = new object[]
                    {
                        MetricItem("上传", t.Up?.AverageBps / 1e6, UiTones.Accent),
                        MetricItem("下载", t.Down?.AverageBps / 1e6, UiTones.Success),
                        new { label = "延迟", value = ping is null ? "—" : SpeedFormat.Number(ping.AvgMs), unit = ping is null ? string.Empty : "ms", tone = (string?)null }
                    },
                    note = string.Join(" · ", new[]
                    {
                        TargetLine(t),
                        ping is null ? null : $"抖动 {SpeedFormat.Number(ping.JitterMs)} ms",
                        "结果取每个方向最后 5 秒均值"
                    }.Where(s => !string.IsNullOrEmpty(s)))
                };
            }
            default:
                return new { items = Array.Empty<object>() };
        }
    }

    /// <summary>当前（或上一次）测速的速率曲线。</summary>
    public static object BuildChart(SpeedPageModel m)
    {
        var t = m.Test;
        string? label = t.Target is { } target ? $"{Who(target.Hostname, target.Ipv4)}" : null;
        return BuildChart(label, t.Ping?.AvgMs, t.Ping?.JitterMs, t.UpSamples, t.DownSamples, t.Up?.AverageBps, t.Down?.AverageBps,
            t.Up?.TotalBytes, t.Down?.TotalBytes);
    }

    /// <summary>
    /// 速率曲线（实时 / 记录详情共用）：上传蓝、下载绿，均值处画虚线，底部为已发送 / 已接收 / 后 5 秒均值。
    /// 方向未结束时已发送 / 已接收按采样估算（只用于显示，结果仍取后 5 秒均值）。
    /// </summary>
    public static object BuildChart(string? peerLabel, double? pingMs, double? jitterMs, IReadOnlyList<SpeedSample> up, IReadOnlyList<SpeedSample> down,
        double? upAvgBps, double? downAvgBps, long? sentBytes, long? receivedBytes)
    {
        static string Legend(IReadOnlyList<SpeedSample> samples, double? avg) =>
            avg is { } a ? SpeedFormat.Bps(a) : samples.Count > 0 ? SpeedFormat.Bps(samples[^1].Bps) : "-";

        static long? Estimate(IReadOnlyList<SpeedSample> samples)
        {
            if (samples.Count == 0) return null;
            double bytes = 0, last = 0;
            foreach (var s in samples)
            {
                bytes += s.Bps * Math.Max(0, s.Seconds - last) / 8;
                last = s.Seconds;
            }
            return (long)bytes;
        }

        string subtitle;
        if (string.IsNullOrEmpty(peerLabel))
        {
            subtitle = "上传 15 秒 + 下载 15 秒，每 100 毫秒采样；结果取每个方向最后 5 秒的平均值";
        }
        else
        {
            var parts = new List<string> { peerLabel };
            if (pingMs is { } p) parts.Add($"延迟 {SpeedFormat.Number(p)} ms · 抖动 {SpeedFormat.Number(jitterMs ?? 0)} ms");
            double upPeak = up.Count > 0 ? up.Max(s => s.Bps) : 0;
            double downPeak = down.Count > 0 ? down.Max(s => s.Bps) : 0;
            if (upPeak > 0 || downPeak > 0) parts.Add($"峰值 ↑ {SpeedFormat.Bps(upPeak)} ↓ {SpeedFormat.Bps(downPeak)}");
            subtitle = string.Join(" · ", parts);
        }

        long? sent = sentBytes ?? Estimate(up);
        long? received = receivedBytes ?? Estimate(down);
        return new
        {
            subtitle,
            x_max = SpeedProtocol.PhaseDurationMs / 1000,
            x_unit = "s",
            y_format = "bps",
            series = new object[]
            {
                new { name = "上传", icon = "↑", color = UpColor, mark = upAvgBps, legend = Legend(up, upAvgBps), points = up.Select(s => new[] { s.Seconds, s.Bps }).ToList() },
                new { name = "下载", icon = "↓", color = DownColor, mark = downAvgBps, legend = Legend(down, downAvgBps), points = down.Select(s => new[] { s.Seconds, s.Bps }).ToList() }
            },
            stats = new object[]
            {
                new { label = "已发送", weight = 1, value = sent is { } sb ? SpeedFormat.Bytes(sb) : "-" },
                new { label = "已接收", weight = 1, value = received is { } rb ? SpeedFormat.Bytes(rb) : "-" },
                new
                {
                    label = "后 5 秒均值",
                    weight = 2,
                    value = $"↑ {(upAvgBps is { } ua ? SpeedFormat.Bps(ua) : "-")}  ↓ {(downAvgBps is { } da ? SpeedFormat.Bps(da) : "-")}"
                }
            }
        };
    }

    // ---------------- 记录 ----------------

    private static List<Dictionary<string, object?>> HistoryRows(SpeedPageModel m) =>
        m.History.Select(h =>
        {
            var row = new Dictionary<string, object?>
            {
                ["row_id"] = h.Id,
                ["peer"] = h.Error is null ? h.Hostname : $"{h.Hostname}（{h.Error}）",
                ["up"] = h.UpMbps is { } u ? $"↑ {SpeedFormat.Rate(u)}" : "—",
                ["down"] = h.DownMbps is { } d ? $"↓ {SpeedFormat.Rate(d)}" : "—",
                ["time"] = h.Time.ToString("MM-dd HH:mm")
            };
            if (h.Id == m.ExpandedHistoryId) row["detail"] = HistoryDetail(h);
            return row;
        }).ToList();

    /// <summary>记录详情：摘要 + 保存了采样时的实际曲线；没有采样时注明“无曲线数据”，不生成曲线。</summary>
    public static object HistoryDetail(HistoryEntry h)
    {
        var items = new List<object>
        {
            new { label = "时间", value = h.Time.ToString("yyyy-MM-dd HH:mm:ss") },
            new { label = "节点", value = $"{Who(h.Hostname, h.Ipv4)}" },
            new { label = "网络 / 链路", value = $"{(string.IsNullOrEmpty(h.NetworkName) ? "-" : h.NetworkName)} · {SpeedFormat.Route(h.RouteType)}" },
            new { label = "并发线程", value = StreamsText(h.Streams) },
            new { label = "延迟 / 抖动", value = h.PingMs is { } p ? $"{SpeedFormat.Number(p)} / {SpeedFormat.Number(h.JitterMs ?? 0)} ms" : "-" },
            new { label = "上传（后 5 秒）", value = h.UpMbps is { } u ? SpeedFormat.Rate(u) : "-" },
            new { label = "下载（后 5 秒）", value = h.DownMbps is { } d ? SpeedFormat.Rate(d) : "-" },
            new { label = "已发送 / 已接收", value = $"{(h.SentBytes is { } s ? SpeedFormat.Bytes(s) : "-")} / {(h.ReceivedBytes is { } r ? SpeedFormat.Bytes(r) : "-")}" },
            new { label = "结果", value = h.Error ?? "完成" }
        };
        if (!h.HasCurve)
        {
            return new { items, note = "无曲线数据（该记录未保存采样）" };
        }
        return new
        {
            items,
            chart = BuildChart($"{Who(h.Hostname, h.Ipv4)}", h.PingMs, h.JitterMs, HistoryEntry.FromCurve(h.UpCurve), HistoryEntry.FromCurve(h.DownCurve),
                h.UpMbps * 1e6, h.DownMbps * 1e6, h.SentBytes, h.ReceivedBytes),
            note = "曲线为该次测速保存的实际采样（每 100 毫秒）"
        };
    }

    private static List<Dictionary<string, object?>> LegacyHistoryRowsValue(SpeedPageModel m) =>
        m.History.Take(LegacyHistoryRows).Select(h => new Dictionary<string, object?>
        {
            ["row_id"] = h.Id,
            ["time"] = h.Time.ToString("MM-dd HH:mm:ss"),
            ["peer"] = $"{Who(h.Hostname, h.Ipv4)}",
            ["route_type"] = SpeedFormat.Route(h.RouteType),
            ["ping"] = h.PingMs is { } ping ? $"{SpeedFormat.Number(ping)} / {SpeedFormat.Number(h.JitterMs ?? 0)} ms" : "-",
            ["up"] = h.UpMbps is { } u ? SpeedFormat.Rate(u) : "-",
            ["down"] = h.DownMbps is { } d ? SpeedFormat.Rate(d) : "-",
            ["note"] = h.Error ?? StreamsText(h.Streams)
        }).ToList();

    // ---------------- 旧布局 ----------------

    private static List<Dictionary<string, object?>> LegacyPeerRows(SpeedPageModel m)
    {
        var t = m.Test;
        bool canStart = !t.IsActive && !m.BusyElsewhere;
        return PeerRowsSource(m).Select(p =>
        {
            bool isTarget = t.Target?.PeerId == p.Id;
            string state = isTarget && t.Phase == SpeedTestPhase.Pending ? "等待确认"
                : isTarget && t.Phase == SpeedTestPhase.Running ? "测速中"
                : isTarget && t.Phase == SpeedTestPhase.Configuring ? "配置中"
                : p.Compatible ? "可测速" : "对方版本过旧";
            return new Dictionary<string, object?>
            {
                ["row_id"] = p.Id,
                ["network_name"] = p.NetworkName,
                ["hostname"] = p.Hostname,
                ["route_type"] = SpeedFormat.Route(p.RouteType),
                ["latency"] = p.Latency,
                ["state"] = state,
                ["last_result"] = string.IsNullOrEmpty(p.LastResult) ? "-" : p.LastResult,
                ["can_test"] = p.Compatible && canStart
            };
        }).ToList();
    }

    private static string LegacyStatus(SpeedPageModel m)
    {
        var t = m.Test;
        string target = t.Target is { } tg ? $"{Who(tg.Hostname, tg.Ipv4)}" : string.Empty;
        string? incoming = m.Incoming is { } s ? $"正在被 {Who(s.Hostname, s.RemoteIp)} 测速，可随时中止" : null;
        string own = t.Phase switch
        {
            SpeedTestPhase.Configuring => $"选择并发线程后开始测速 {target}",
            SpeedTestPhase.Pending => $"等待 {target} 同意（{PendingSecondsLeft(m)} 秒后失效）· {StreamsText(t.Streams)}",
            SpeedTestPhase.Running => $"正在测速 {target} · {StageProgress(t).Text} · {StreamsText(t.Streams)}" + (t.StreamsNote is { } n ? $" · {n}" : string.Empty),
            SpeedTestPhase.Completed => $"测速完成 {target} · {StreamsText(t.Streams)}",
            SpeedTestPhase.Cancelled => $"已取消 {target}",
            SpeedTestPhase.Failed => $"{(t.TimedOut ? "等待超时" : "测速失败")}：{t.Message}",
            _ => string.Empty
        };
        return incoming is null ? own : own.Length == 0 ? incoming : $"{own} · {incoming}";
    }

    private static object LegacyPhase(SpeedPageModel m)
    {
        var t = m.Test;
        if (t.Phase == SpeedTestPhase.Pending) return new { value = -1, text = $"{PendingSecondsLeft(m)} 秒" };
        var (text, percent) = StageProgress(t);
        return new { value = percent, text };
    }

    private static object LegacyLive(SpeedPageModel m)
    {
        var t = m.Test;
        string Rate(double? mbps) => mbps is { } v ? SpeedFormat.Rate(v) : "—";
        if (t.Phase == SpeedTestPhase.Completed)
        {
            return new object[]
            {
                new { label = "上传", value = Rate(t.Up?.AverageBps / 1e6), severity = "info" },
                new { label = "下载", value = Rate(t.Down?.AverageBps / 1e6), severity = "success" },
                new { label = "延迟", value = t.Ping is { } p ? $"{SpeedFormat.Number(p.AvgMs)} ms" : "—" }
            };
        }
        return new object[]
        {
            new { label = "实时上传", value = Rate(LiveMbps(t.UpSamples, t.Up)), severity = "info" },
            new { label = "实时下载", value = Rate(t.Stage == SpeedTestStage.Download || t.Down is not null ? LiveMbps(t.DownSamples, t.Down) : null), severity = "success" }
        };
    }
}
