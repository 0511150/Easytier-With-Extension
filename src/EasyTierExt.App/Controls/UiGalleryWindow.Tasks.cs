using System.Text.Json;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.App.Controls;

public sealed partial class UiGalleryWindow
{
    /// <summary>
    /// 任务类组件示例（item_list / activity / metrics / row_action_menu / table_paging / table_row_detail / section_fill / visibility），
    /// 布局与官方插件“对端测速”相同：节点行、等待卡片、实时卡片、完成摘要与填满剩余高度的记录表。
    /// </summary>
    internal static UiSection[] TaskSections()
    {
        static JsonElement Js<T>(T v) => JsonSerializer.SerializeToElement(v);
        var streamsMenu = Js(new object[]
        {
            new { label = "并发线程", disabled = true },
            new { separator = true },
            new { id = "1", label = "1 线程 · 接近单个应用", @checked = false },
            new { id = "4", label = "4 线程", @checked = true },
            new { id = "8", label = "8 线程 · 更易跑满带宽", @checked = false }
        });
        var history = Enumerable.Range(0, 45).Select(i => new Dictionary<string, JsonElement>
        {
            ["row_id"] = Js($"h{i}"),
            ["peer"] = Js(i % 3 == 0 ? "OSAKASTAR" : "DESKTOP-PC"),
            ["up"] = Js($"↑ {18 + i % 7} Mbps"),
            ["down"] = Js($"↓ {45 + i % 11} Mbps"),
            ["time"] = Js($"11-30 {10 + i / 6:00}:{i * 7 % 60:00}")
        }).ToList();
        history[0]["detail"] = Js(new
        {
            items = new object[]
            {
                new { label = "时间", value = "2026-11-30 10:00:00" },
                new { label = "节点", value = "OSAKASTAR（10.126.126.2）" },
                new { label = "并发线程", value = "4 线程" },
                new { label = "延迟 / 抖动", value = "134 / 0.8 ms" }
            },
            chart = SampleChart(),
            note = "曲线为该次测速保存的实际采样（每 100 毫秒）"
        });
        history[1]["detail"] = Js(new
        {
            items = new object[] { new { label = "结果", value = "完成" } },
            note = "无曲线数据（该记录未保存采样）"
        });

        return
        [
            new UiSection
            {
                Id = "tk_peers",
                Title = "网络测速（item_list + 行操作菜单）",
                HeaderItems = [new UiItem { Key = "tk_refresh", Type = "icon_button", Label = "刷新节点", Icon = UiIconNames.Refresh }],
                Items =
                [
                    new UiItem
                    {
                        Key = "tk_list", Type = "item_list",
                        RowActions =
                        [
                            new UiRowAction { Id = "test", Label = "测速", Style = UiItemStyles.Accent, WhenKey = "action", WhenEquals = Js("test"), Menu = streamsMenu },
                            new UiRowAction { Id = "test", Label = "重新测速", Style = UiItemStyles.Link, WhenKey = "action", WhenEquals = Js("retest"), Menu = streamsMenu }
                        ],
                        Value = Js(new object[]
                        {
                            new { id = "p1", title = "OSAKASTAR", subtitle = "RELAY · 190 ms", dot = UiTones.Success, action = "test" },
                            new { id = "p2", title = "DESKTOP-PC", subtitle = "P2P · 3 ms", dot = UiTones.Success, action = "retest", status = new { text = "↑ 42.8 Mbps ↓ 185 Mbps", tone = UiTones.Muted } },
                            new { id = "p3", title = "OLD-LAPTOP", subtitle = "P2P · 12 ms", dot = UiTones.Muted, action = "none", status = new { text = "对方版本过旧", tone = UiTones.Warning } }
                        })
                    },
                    new UiItem { Key = "tk_empty", Type = "text", Hidden = false, Value = Js("暂无可测速节点 · 没有节点时只显示这一行提示") }
                ]
            },
            new UiSection
            {
                Id = "tk_console",
                Title = "任务状态（activity / metrics）",
                Hidden = false,
                Items =
                [
                    new UiItem
                    {
                        Key = "tk_pending", Type = "activity",
                        Value = Js(new { busy = true, text = "等待对端接受测速请求", sub = "OSAKASTAR · RELAY · 4 线程 · 对方同意后自动开始（25 秒后失效）", actions = new object[] { new { id = "cancel", label = "取消" } } })
                    },
                    new UiItem
                    {
                        Key = "tk_running", Type = "activity",
                        Value = Js(new { text = "上传阶段 · 9 / 15 秒", sub = "OSAKASTAR · RELAY · 4 线程", progress = 60, actions = new object[] { new { id = "stop", label = "停止" } } })
                    },
                    new UiItem
                    {
                        Key = "tk_failed", Type = "activity",
                        Value = Js(new { severity = "error", text = "测速失败", sub = "OSAKASTAR · 对方拒绝了测速请求", actions = new object[] { new { id = "retry", label = "重新测速", style = UiItemStyles.Accent }, new { id = "dismiss", label = "关闭" } } })
                    },
                    new UiItem
                    {
                        Key = "tk_live", Type = "metrics",
                        Value = Js(new
                        {
                            actions = new object[] { new { id = "toggle_chart", label = "收起曲线 ⌃" } },
                            items = new object[] { new { label = "实时上传", value = "42.8", unit = "Mbps", tone = UiTones.Accent }, new { label = "实时下载", value = "—", unit = "", tone = UiTones.Success } }
                        })
                    },
                    new UiItem
                    {
                        Key = "tk_done", Type = "metrics",
                        Value = Js(new
                        {
                            title = "测速完成",
                            severity = "success",
                            actions = new object[] { new { id = "toggle_chart", label = "查看曲线 ⌄" } },
                            items = new object[]
                            {
                                new { label = "上传", value = "42.8", unit = "Mbps", tone = UiTones.Accent },
                                new { label = "下载", value = "185", unit = "Mbps", tone = UiTones.Success },
                                new { label = "延迟", value = "134", unit = "ms" }
                            },
                            note = "OSAKASTAR · RELAY · 4 线程 · 抖动 0.8 ms · 结果取每个方向最后 5 秒均值"
                        })
                    }
                ]
            },
            new UiSection
            {
                Id = "tk_history",
                Title = "测速记录（可展开 + 填满剩余高度）",
                Fill = true,
                HeaderItems = [new UiItem { Key = "tk_clear", Type = "button", Label = "清空" }],
                Items =
                [
                    new UiItem
                    {
                        Key = "tk_table", Type = "table", Expandable = true, PageSize = 20, Placeholder = "暂无测速记录",
                        Columns = [new() { Key = "peer", Label = "节点" }, new() { Key = "up", Label = "↑ 上行" }, new() { Key = "down", Label = "↓ 下行" }, new() { Key = "time", Label = "时间" }],
                        Rows = history
                    }
                ]
            }
        ];
    }
}
