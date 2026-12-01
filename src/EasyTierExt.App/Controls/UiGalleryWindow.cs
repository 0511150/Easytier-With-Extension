using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

/// <summary>
/// 控件预览窗口（EasyTierClient --ui-gallery）：用示例 Schema 渲染全部声明式控件，
/// 供插件开发者查看效果，也用于检查各种窗口宽度下的布局。不加载配置、不启动网络与插件。
/// </summary>
public sealed partial class UiGalleryWindow : Window
{
    private const string PluginId = "ui-gallery";
    private const string MenuId = "main";

    private static readonly Color BackgroundColor = Color.FromArgb(255, 20, 20, 22);

    private readonly DeclarativePluginRenderer _renderer;
    private readonly ViewportHostController _viewport;

    public UiGalleryWindow()
    {
        Title = "EasyTier with Extension - 控件预览";
        Width = 1100;
        Height = 900;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(BackgroundColor);
        try
        {
            Icon = TrayIconService.CreateAppIcon();
        }
        catch
        {
            // 图标绘制失败不影响预览
        }

        var host = new Border { Padding = new Thickness(20), Background = new SolidColorBrush(BackgroundColor) };
        Content = host;

        // 示例 Schema 不含 viewport，插件通知回调为空操作
        _viewport = new ViewportHostController(this, (_, _) => Task.CompletedTask);
        _renderer = new DeclarativePluginRenderer((_, _, action) =>
        {
            var text = $"{action.Key} · {action.Action}" +
                       (action.Value is { } v ? $" · {v.GetRawText()}" : string.Empty) +
                       (action.RowId is { } r ? $" · 行 {r}" : string.Empty);
            _renderer!.ApplyValues(new Dictionary<string, JsonElement> { ["last_action"] = JsonSerializer.SerializeToElement(text) });
            return Task.CompletedTask;
        }, _viewport);

        host.Child = _renderer.Render(PluginId, MenuId, BuildSchema(), null);
        Closed += (_, _) => _viewport.Dispose();
    }

    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static UiSelectOption O<T>(string label, T value) => new() { Label = label, Value = J(value) };

    /// <summary>预览用的示例 Schema（与 Windows 原版完全相同）。</summary>
    internal static UiPageSchema BuildSchema()
    {
        var cards = new[] { "Easytier_Extension/插件开发规范.md - Visual Studio Code", "Claude", "Antigravity", "ChatGPT", "CC Switch", "EasyTier with Extension" }
            .Select((t, i) => new UiSourceCard { Id = $"w{i}", Title = t, Subtitle = "进程: demo.exe" })
            .ToList();

        return new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "toolbar",
                    Title = "紧凑工具栏（compact）",
                    Compact = true,
                    Items =
                    [
                        new UiItem { Key = "last_action", Type = "status", Value = J("最近操作会显示在这里；拖动窗口宽度查看各控件的自适应效果") },
                        new UiItem { Key = "tb_mute", Type = "button", Label = "静音" },
                        new UiItem { Key = "tb_control", Type = "button", Label = "对方未开启被控", Disabled = true },
                        new UiItem { Key = "tb_exit", Type = "button", Label = "断开并返回", Danger = true }
                    ]
                },
                new UiSection
                {
                    Id = "consent",
                    Title = "对端请求确认（style: success / danger）",
                    Compact = true,
                    Items =
                    [
                        new UiItem { Key = "consent_status", Type = "status", Value = J("GAMING（10.10.10.100）请求共享键盘和鼠标 · 25 秒后自动拒绝") },
                        new UiItem { Key = "btn_accept", Type = "button", Label = "同意", Style = UiItemStyles.Success },
                        new UiItem { Key = "btn_reject", Type = "button", Label = "拒绝", Danger = true, Style = UiItemStyles.Danger }
                    ]
                },
                new UiSection
                {
                    Id = "split",
                    Title = "左右分栏（split，窄屏自动上下堆叠）",
                    Layout = "split",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "source", Type = "source_picker", Column = "left", ActiveTab = "window", Value = J("w1"),
                            Tabs = [O("程序", "window"), O("屏幕", "fullscreen")], Cards = cards
                        },
                        new UiItem
                        {
                            Key = "quality", Type = "segmented", Stacked = true, Label = "画质", Subtitle = "同画质下，帧率越低单帧画面越清晰",
                            Value = J(6), Options = [O("2 Mbps", 2), O("4 Mbps", 4), O("6 Mbps", 6)]
                        },
                        new UiItem { Key = "fps", Type = "segmented", Stacked = true, Label = "帧率", Value = J(15), Options = [O("15 FPS", 15), O("30 FPS", 30), O("60 FPS", 60)] },
                        new UiItem { Key = "audio", Type = "switch", Label = "共享声音", Value = J(true) },
                        new UiItem { Key = "remote", Type = "switch", Label = "允许远控", Value = J(false) },
                        new UiItem { Key = "share_status", Type = "status", Label = "当前状态", Value = J("未开启 · 就绪（生效到全部 1 个在线网络）") },
                        new UiItem { Key = "share", Type = "button", Primary = true, Label = "开始共享" }
                    ]
                },
                new UiSection
                {
                    Id = "inputs",
                    Title = "输入控件",
                    Items =
                    [
                        new UiItem { Key = "sw", Type = "switch", Label = "开关 switch", Subtitle = "标签与说明文字会自动换行", Value = J(true) },
                        new UiItem { Key = "sel", Type = "select", Label = "下拉框 select", Value = J("b"), Options = [O("选项 A", "a"), O("较长的选项 B", "b"), O("选项 C", "c")] },
                        new UiItem
                        {
                            Key = "seg", Type = "segmented", Label = "分段按钮 segmented（5 项）", Value = J(3),
                            Options = [O("自动", 0), O("1 线程", 1), O("2 线程", 2), O("4 线程", 3), O("8 线程", 4)]
                        },
                        new UiItem { Key = "inp", Type = "input", Label = "文本框 input", Placeholder = "请输入名称", Value = J("") },
                        new UiItem { Key = "pwd", Type = "password", Label = "密码框 password", Placeholder = "仅本机保存" },
                        new UiItem { Key = "num", Type = "number", Label = "数字框 number", Min = 1, Max = 65535, Value = J(39700) },
                        new UiItem { Key = "sld", Type = "slider", Label = "滑块 slider", Min = 0, Max = 100, Step = 5, Unit = "%", Value = J(60) },
                        new UiItem { Key = "chk", Type = "checkbox", Label = "复选框 checkbox：开机后自动连接", Subtitle = "复选框的说明文字", Value = J(true) },
                        new UiItem { Key = "rad", Type = "radio", Label = "单选 radio", Value = J("udp"), Options = [O("TCP", "tcp"), O("UDP", "udp"), O("QUIC", "quic"), O("WebSocket", "ws")] },
                        new UiItem
                        {
                            Key = "chl", Type = "checklist", Label = "多选 checklist", Value = J(new[] { "lan", "game" }),
                            Options = [O("局域网发现", "lan"), O("游戏加速", "game"), O("文件共享", "file"), O("远程桌面", "rdp"), O("打印机共享", "print")]
                        },
                        new UiItem { Key = "txa", Type = "textarea", Label = "多行文本 textarea", Placeholder = "每行一个地址" },
                        new UiItem { Key = "btn", Type = "button", Label = "普通按钮 button" },
                        new UiItem
                        {
                            Key = "grp", Type = "button_group", Label = "按钮组 button_group",
                            Options = [O("刷新", "refresh"), O("导出记录", "export"), O("复制诊断信息", "copy"), O("打开日志目录", "logs")]
                        },
                        new UiItem { Key = "lnk", Type = "link", Label = "链接 link", Url = "https://github.com/0511150/Easytier_Extension_v2", Value = J("项目主页") },
                        new UiItem { Key = "st", Type = "status", Label = "状态 status", Value = J("这是一段很长的状态文字，用来检查在窄窗口下会不会被裁切：空闲 · 本机测速服务已在 2 个网络开放 · 正被其他节点测速") }
                    ]
                },
                new UiSection
                {
                    Id = "display",
                    Title = "展示控件",
                    Items =
                    [
                        new UiItem { Key = "txt", Type = "text", Label = "说明文字 text", Value = J("text 用于大段说明，会按宽度自动换行，并且可以选中复制。插件可以用它展示使用说明、注意事项或协议条款。") },
                        new UiItem { Key = "al1", Type = "alert", Label = "提示 alert（info）", Severity = "info", Value = J("对方同意后才会开始测速。") },
                        new UiItem { Key = "al2", Type = "alert", Label = "成功（success）", Severity = "success", Value = J("测速完成：上传 95.0 Mbps，下载 88.1 Mbps。") },
                        new UiItem { Key = "al3", Type = "alert", Label = "警告（warning）", Severity = "warning", Value = J("当前为中转链路，速度可能受服务器带宽限制。") },
                        new UiItem { Key = "al4", Type = "alert", Label = "错误（error）", Severity = "error", Value = J("无法监听 TCP 39700：端口已被占用。") },
                        new UiItem { Key = "bdg", Type = "badge", Label = "标签 badge", Severity = "success", Value = J("P2P 直连") },
                        new UiItem { Key = "bdg2", Type = "badge", Label = "标签 badge（warning）", Severity = "warning", Value = J("中转") },
                        new UiItem { Key = "div", Type = "divider" },
                        new UiItem { Key = "prg", Type = "progress", Label = "进度条 progress", Value = J(new { value = 42, text = "42% · 剩余 9 秒" }) },
                        new UiItem { Key = "prg2", Type = "progress", Label = "不确定进度", Subtitle = "value 为空或负数时显示为加载动画" },
                        new UiItem
                        {
                            Key = "kv", Type = "key_value", Label = "键值列表 key_value",
                            Value = J(new[]
                            {
                                new { label = "虚拟 IP", value = "10.126.126.2/24" },
                                new { label = "NAT 类型", value = "端口受限锥形" },
                                new { label = "隧道协议", value = "udp" },
                                new { label = "节点 ID", value = "3125987412" },
                                new { label = "版本", value = "2.6.4-8428a89d" }
                            })
                        },
                        new UiItem
                        {
                            Key = "sts", Type = "stats", Label = "统计卡片 stats",
                            Value = J(new object[]
                            {
                                new { label = "在线节点", value = "12", sub = "较昨日 +3" },
                                new { label = "平均延迟", value = "18.4 ms", severity = "success" },
                                new { label = "丢包率", value = "2.1%", severity = "warning" },
                                new { label = "已发送", value = "150.13 GB" }
                            })
                        },
                        new UiItem { Key = "img", Type = "image", Label = "图片 image", Max = 120, Value = J(Convert.ToBase64String(SamplePng())) }
                    ]
                },
                new UiSection
                {
                    Id = "data",
                    Title = "表格与图表",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "tbl", Type = "table", Label = "表格", Subtitle = "列过多时横向滚动，过长的单元格省略并在悬停时显示全文",
                            Columns =
                            [
                                new() { Key = "net", Label = "所属网络" }, new() { Key = "host", Label = "节点名称" }, new() { Key = "ip", Label = "虚拟 IP" },
                                new() { Key = "route", Label = "链路" }, new() { Key = "lat", Label = "延迟" }, new() { Key = "state", Label = "状态" },
                                new() { Key = "last", Label = "最近结果" }
                            ],
                            RowActions = [new() { Id = "test", Label = "测速" }, new() { Id = "watch", Label = "观看", WhenKey = "sharing", WhenEquals = J(true) }],
                            Rows =
                            [
                                Row("1", "家里的网络", "DESKTOP-WORKSTATION-01", "10.126.126.2", "P2P", "12 ms", "可测速", "↑ 95.0 Mbps · ↓ 88.1 Mbps", true),
                                Row("2", "公司", "laptop", "10.126.126.15", "RELAY", "48 ms", "对方版本过旧", "-", false)
                            ]
                        },
                        new UiItem { Key = "empty_tbl", Type = "table", Label = "空表格", Placeholder = "暂无测速记录", Columns = [new() { Key = "a", Label = "时间" }, new() { Key = "b", Label = "节点" }] },
                        new UiItem { Key = "cht", Type = "chart", Label = "速率曲线 chart", Value = SampleChart() }
                    ]
                },
                new UiSection
                {
                    Id = "cards",
                    Title = "卡片列表",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "crd", Type = "card_list", Label = "卡片列表 card_list", Subtitle = "左侧色条由 accent 指定；按 id 复用卡片，超过 50 张时显示“显示更多”",
                            Placeholder = "暂无记录",
                            RowActions = [new() { Id = "copy", Label = "复制" }, new() { Id = "delete", Label = "删除", WhenKey = "deletable", WhenEquals = J(true) }],
                            Value = J(new
                            {
                                legend = new[]
                                {
                                    new { label = "1 分钟内", color = "#10B981" },
                                    new { label = "10 分钟内", color = "#3B82F6" },
                                    new { label = "1 小时内", color = "#8B5CF6" },
                                    new { label = "更早", color = "#6B7280" }
                                },
                                cards = new object[]
                                {
                                    new { id = "c1", accent = "#10B981", title = "文本 · 42 字", subtitle = "本机 · 14:03:22", text = "这是一段剪贴板文本，卡片正文最多显示 4 行，超出部分省略。\n第二行\n第三行\n第四行\n第五行不会显示", deletable = true },
                                    new { id = "c2", accent = "#3B82F6", title = "图片 · 96×54", tag = "重连合并", subtitle = "来自 DESKTOP-WORKSTATION-01 · 13:58:10", image_base64 = Convert.ToBase64String(SamplePng()), deletable = true },
                                    new { id = "c3", accent = "#6B7280", title = "文本 · 12 字", subtitle = "来自 laptop · 12:30:45", text = "https://github.com/0511150/Easytier_Extension_v2", deletable = false }
                                }
                            })
                        },
                        new UiItem { Key = "crd_empty", Type = "card_list", Placeholder = "暂无剪贴板记录，复制任意文字或图片后会显示在这里" }
                    ]
                },
                new UiSection
                {
                    Id = "screens",
                    Title = "屏幕排列",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "scr", Type = "screen_layout", Label = "屏幕排列 screen_layout", Subtitle = "同一 group 整体拖动，靠近边缘时吸附；点击选中，右键回传 context；pointer 为精确光标位置",
                            Value = J(new
                            {
                                selected = "pc:1",
                                screens = new object[]
                                {
                                    new { id = "mac:1", group = "mac", x = -2150, y = 420, w = 2150, h = 1344, number = "1", title = "MacBook", subtitle = "2560 × 1600", tone = "peer" },
                                    new { id = "pc:1", group = "pc", x = 0, y = 0, w = 2560, h = 1440, number = "2", title = "主电脑", subtitle = "2560 × 1440", tone = "self", active = true },
                                    new { id = "pc:2", group = "pc", x = 2560, y = -720, w = 1080, h = 1920, number = "3", title = "副屏", subtitle = "1080 × 1920", tone = "self" },
                                    new { id = "nb:1", group = "nb", x = 420, y = 1440, w = 1920, h = 1080, number = "4", title = "笔记本", subtitle = "1920 × 1080", tone = "offline" }
                                },
                                pointer = new { id = "pc:1", x = 0.62, y = 0.4 }
                            })
                        }
                    ]
                },
                .. FileSections(),
                .. TaskSections()
            ]
        };
    }

    /// <summary>
    /// 文件类组件示例（section_header / file_list / drop_zone / path_bar）：页面标题行、带操作区的卡片标题、拖放区、文件列表与路径行。
    /// 布局与官方插件“文件分享”相同。
    /// </summary>
    internal static UiSection[] FileSections()
    {
        static object Row(string id, string title, string subtitle, object status, object[] actions, object[]? menu = null, double? progress = null) =>
            new { id, title, subtitle, status, actions, menu, progress };
        var shareMenu = new object[]
        {
            new { id = "edit", label = "修改分享对象" },
            new { id = "reveal", label = "在文件夹中显示" },
            new { separator = true },
            new { id = "remove", label = "取消分享" }
        };

        return
        [
            new UiSection
            {
                Id = "fs_header",
                Title = "文件分享",
                Icon = UiIconNames.Folder,
                Layout = "header",
                Items =
                [
                    new UiItem { Key = "fs_net", Type = "status", Icon = UiIconNames.CheckCircle, Severity = "success", Value = J("在线网络：1") },
                    new UiItem { Key = "fs_device", Type = "status", Column = "right", Value = J("GAMING") }
                ]
            },
            new UiSection
            {
                Id = "fs_share",
                Title = "我分享的文件",
                Icon = UiIconNames.Upload,
                HeaderItems = [new UiItem { Key = "fs_add", Type = "button", Label = "分享文件", Icon = UiIconNames.Plus, Style = UiItemStyles.Accent }],
                Items =
                [
                    new UiItem
                    {
                        Key = "fs_drop", Type = "drop_zone", Label = "将文件拖到这里，或点击选择文件", Placeholder = "分享设置",
                        Menu = J(new object[]
                        {
                            new { label = "新分享默认给", disabled = true },
                            new { id = "aud_all", label = "所有人", @checked = true },
                            new { id = "aud_devices", label = "指定设备…", @checked = false }
                        })
                    },
                    new UiItem
                    {
                        Key = "fs_shares", Type = "file_list",
                        Value = J(new[]
                        {
                            Row("s1", "季度汇报.pptx", "36 MB · 所有人", new { text = "在线", tone = UiTones.Success }, [], shareMenu),
                            Row("s2", "旧版本安装包.zip", "1.2 GB · LAPTOP、DESKTOP-PC", new { text = "离线（文件已移动或删除）", tone = UiTones.Warning }, [], shareMenu)
                        })
                    }
                ]
            },
            new UiSection
            {
                Id = "fs_incoming",
                Title = "接收文件",
                Icon = UiIconNames.Download,
                HeaderItems =
                [
                    new UiItem { Key = "fs_pending", Type = "badge", Severity = "info", Value = J("2 个待下载") },
                    new UiItem { Key = "fs_refresh", Type = "icon_button", Label = "刷新", Icon = UiIconNames.Refresh },
                    new UiItem { Key = "fs_all", Type = "button", Label = "全部下载", Style = UiItemStyles.Accent }
                ],
                Items =
                [
                    new UiItem
                    {
                        Key = "fs_files", Type = "file_list", Placeholder = "暂时没有分享给你的文件",
                        Value = J(new[]
                        {
                            Row("r1", "项目资料.zip", "128 MB · DESKTOP-PC", new { text = "待下载", tone = UiTones.Muted }, [new { id = "download", label = "下载", style = UiItemStyles.Accent }]),
                            Row("r2", "设计稿.png", "8.4 MB · LAPTOP", new { text = "42% · 3.2 MB/s", tone = UiTones.Accent }, [new { id = "cancel", label = "取消", style = UiItemStyles.Outline }], progress: 42),
                            Row("r3", "说明文档.pdf", "2.1 MB · DESKTOP-PC", new { text = "已完成", tone = UiTones.Success }, [new { id = "open", label = "打开", style = UiItemStyles.Outline }], [new { id = "reveal", label = "在文件夹中显示" }]),
                            Row("r4", "录屏.mp4", "860 MB · LAPTOP", new { text = "分享者暂时无法连接", tone = UiTones.Error }, [])
                        })
                    },
                    new UiItem
                    {
                        Key = "fs_dir", Type = "path", Label = "保存至", Value = J(@"D:\Win\Downloads"),
                        RowActions =
                        [
                            new() { Id = "change", Label = "更改", Style = UiItemStyles.Link },
                            new() { Id = "open_dir", Label = "打开目录", Icon = UiIconNames.External }
                        ]
                    }
                ]
            }
        ];
    }

    private static Dictionary<string, JsonElement> Row(string id, string net, string host, string ip, string route, string lat, string state, string last, bool sharing) => new()
    {
        ["row_id"] = J(id), ["net"] = J(net), ["host"] = J(host), ["ip"] = J(ip), ["route"] = J(route),
        ["lat"] = J(lat), ["state"] = J(state), ["last"] = J(last), ["sharing"] = J(sharing)
    };

    /// <summary>示例速率曲线（固定随机种子，每次打开相同）。</summary>
    internal static JsonElement SampleChart()
    {
        var rnd = new Random(7);
        double[][] Series(double level) => Enumerable.Range(1, 150)
            .Select(i => new[] { i / 10.0, Math.Max(0, level * Math.Min(1, i / 12.0) * (0.9 + rnd.NextDouble() * 0.2)) })
            .ToArray();
        return J(new
        {
            subtitle = "DESKTOP-WORKSTATION-01（10.126.126.2） · 延迟 12.3 ms · 抖动 0.8 ms",
            x_max = 15, x_unit = "s", y_format = "bps",
            series = new object[]
            {
                new { name = "上传", icon = "↑", color = "#3B82F6", mark = 39.2e6, legend = "39 Mbps", points = Series(39.2e6) },
                new { name = "下载", icon = "↓", color = "#9CA3AF", mark = 61.1e6, legend = "61 Mbps", points = Series(61.1e6) }
            },
            stats = new object[]
            {
                new { label = "已发送", weight = 1, value = "77 MB" },
                new { label = "已接收", weight = 1, value = "49 MB" },
                new { label = "后 5 秒均值", weight = 2, value = "↑ 39 Mbps  ↓ 61 Mbps" }
            }
        });
    }

    /// <summary>生成一张 96×54 的渐变 PNG，作为 image 控件的示例。</summary>
    internal static byte[] SamplePng()
    {
        const int w = 96, h = 54;
        var raw = new byte[(w * 3 + 1) * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = y * (w * 3 + 1) + 1 + x * 3;
                raw[o] = (byte)(40 + x * 2);
                raw[o + 1] = (byte)(80 + y * 2);
                raw[o + 2] = 200;
            }
        }

        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WriteChunk(png, "IHDR", ihdr);
        using (var compressed = new MemoryStream())
        {
            using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);
            WriteChunk(png, "IDAT", compressed.ToArray());
        }
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var typed = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(typed, 0);
        data.CopyTo(typed, 4);
        s.Write(typed);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typed));
        s.Write(crc);
    }
}
