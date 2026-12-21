using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Controls;

/// <summary>
/// <c>network_config</c> 网络配置编辑器（<see cref="UiFeatures.NetworkConfig"/>）：与主程序网络配置页同一套表单
/// （普通设置 / 高级设置 / 端口转发 / 访问控制 / 运行日志，<see cref="NetworkConfigForms"/>），编辑插件给出的一份 TOML。
/// value 为 <c>{ toml, logs?, hostname?, dev_name?, busy?, restart_label?, restart_button?, tabs? }</c>（tabs 如 ["advanced","logs"]，只显示列出的标签；restart_button 为 false 时不显示“保存并重启”，2.2.15 起）：toml 变化时按新配置重建表单（丢弃未保存的修改），
/// 相同时只刷新日志与忙碌状态；未保存的修改在页面重建（<c>ui.setSchema</c>）后保留。
/// 回传 <c>action: "save"</c> / <c>"save_restart"</c>（value 为编辑后的 TOML）与 <c>"refresh_logs"</c>
/// （3.0.2 起没有“刷新日志”按钮：切到“运行日志”时立即回传一次，停留期间每 <see cref="NetworkConfigLogRefreshInterval"/> 回传一次）。
/// </summary>
public sealed partial class DeclarativePluginRenderer
{
    /// <summary>停留在“运行日志”标签时请插件重新读取日志的间隔。</summary>
    internal static TimeSpan NetworkConfigLogRefreshInterval { get; set; } = TimeSpan.FromSeconds(5);

    public const string NetworkConfigSave = "save";
    public const string NetworkConfigSaveRestart = "save_restart";
    public const string NetworkConfigRefreshLogs = "refresh_logs";

    /// <summary>value.tabs 里的标签名：只显示列出的标签（省略时全部显示）。</summary>
    public const string NetworkConfigTabGeneral = "general";
    public const string NetworkConfigTabAdvanced = "advanced";
    public const string NetworkConfigTabLogs = "logs";

    /// <summary>未保存的修改与当前标签（按 插件|页面|控件 保存，页面重建时恢复）。</summary>
    private static readonly Dictionary<string, (string Base, string Draft)> NetworkConfigDrafts = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> NetworkConfigTabs = new(StringComparer.Ordinal);

    /// <summary>编辑器的 Tag（测试用）。</summary>
    internal const string NetworkConfigTag = "network-config";

    private sealed record NetworkConfigValue(string Toml, string? Logs, string? Hostname, string? DevName, bool Busy, string? RestartLabel, IReadOnlyList<string>? Tabs = null, bool RestartButton = true)
    {
        public static NetworkConfigValue Parse(JsonElement? v)
        {
            if (v is not { ValueKind: JsonValueKind.Object } o)
            {
                return new(v is { ValueKind: JsonValueKind.String } s ? s.GetString() ?? string.Empty : string.Empty, null, null, null, false, null);
            }
            string? Str(string name) => o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            return new(Str("toml") ?? string.Empty, Str("logs"), Str("hostname"), Str("dev_name"),
                o.TryGetProperty("busy", out var b) && b.ValueKind == JsonValueKind.True, Str("restart_label"),
                o.TryGetProperty("tabs", out var t) && t.ValueKind == JsonValueKind.Array
                    ? t.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : null,
                !(o.TryGetProperty("restart_button", out var rb) && rb.ValueKind == JsonValueKind.False));
        }
    }

    private Control CreateNetworkConfig(string pluginId, string menuId, UiItem item, JsonElement? initial)
    {
        string draftKey = $"{pluginId}|{menuId}|{item.Key}";
        var host = new Border { Tag = NetworkConfigTag, MinHeight = InFillSlot ? 0 : 520 };
        var value = NetworkConfigValue.Parse(initial);
        string baseToml = value.Toml;
        string currentToml = baseToml;
        TextBox? logBox = null;
        // 停留在“运行日志”标签（且编辑器在界面上）时定时请插件刷新日志
        bool onLogsTab = false, attached = false;
        var logTimer = new Avalonia.Threading.DispatcherTimer { Interval = NetworkConfigLogRefreshInterval };
        logTimer.Tick += async (_, _) => await RaiseAsync(pluginId, menuId, item.Key, NetworkConfigRefreshLogs, null);
        void SyncLogTimer(bool refreshNow)
        {
            bool run = onLogsTab && logBox is not null && attached;
            if (run && !logTimer.IsEnabled)
            {
                logTimer.Start();
                if (refreshNow) _ = RaiseAsync(pluginId, menuId, item.Key, NetworkConfigRefreshLogs, null);
            }
            else if (!run && logTimer.IsEnabled)
            {
                logTimer.Stop();
            }
        }
        host.AttachedToVisualTree += (_, _) => { attached = true; SyncLogTimer(refreshNow: true); };
        host.DetachedFromVisualTree += (_, _) => { attached = false; SyncLogTimer(refreshNow: false); };
        var buttons = new List<Button>();
        var restartButtonRef = new Button[1];

        Window? Owner() => TopLevel.GetTopLevel(host) as Window;

        async Task SaveAsync(string action)
        {
            try
            {
                NetworkConfigToml.ValidateForStart(currentToml);
            }
            catch (FormatException ex)
            {
                await AppDialogs.ShowMessageAsync(Owner(), Tr("配置有误，未保存", "Config has errors and was not saved"), ex.Message);
                return;
            }
            await RaiseAsync(pluginId, menuId, item.Key, action, JsonSerializer.SerializeToElement(currentToml));
        }

        void SetToml(string toml)
        {
            currentToml = toml;
            if (toml == baseToml) NetworkConfigDrafts.Remove(draftKey);
            else NetworkConfigDrafts[draftKey] = (baseToml, toml);
        }

        void ApplyBusy(bool busy)
        {
            foreach (var b in buttons) b.IsEnabled = !busy;
        }

        void Build(NetworkConfigValue v)
        {
            buttons.Clear();
            // tabs 省略时三个标签都显示；给了就只显示列出的（至少留一个设置标签）
            bool Shows(string id) => v.Tabs is null || v.Tabs.Contains(id);
            bool showGeneral = Shows(NetworkConfigTabGeneral), showAdvanced = Shows(NetworkConfigTabAdvanced);
            if (!showGeneral && !showAdvanced) showGeneral = showAdvanced = true;
            var tabs = new List<(string Title, Control Content, bool Saves)>();
            if (showGeneral)
            {
                tabs.Add((NetworkConfigForms.TabGeneral, NetworkConfigForms.BuildGeneralForm(() => currentToml, SetToml,
                    string.IsNullOrWhiteSpace(v.Hostname) ? Tr("服务器主机名", "Server hostname") : v.Hostname!), true));
            }
            if (showAdvanced)
            {
                tabs.Add((NetworkConfigForms.TabAdvanced, NetworkConfigForms.BuildAdvancedTab(() => currentToml, SetToml, Owner,
                    string.IsNullOrWhiteSpace(v.DevName) ? Tr("核心默认", "Core default") : v.DevName!), true));
            }

            // 运行日志：插件给出的日志文本；停留在这个标签时自动请插件重新读取（没有刷新按钮）
            logBox = null;
            if (Shows(NetworkConfigTabLogs))
            {
                logBox = NetworkConfigForms.CreateLogBox(v.Logs ?? string.Empty);
                var logPanel = new Grid { Margin = new Thickness(18, 14, 18, 16) };
                logPanel.Children.Add(logBox);
                tabs.Add((NetworkConfigForms.TabLogs, logPanel, false));
            }

            var save = new Button { Content = Tr("保存配置", "Save config") };
            save.Click += async (_, _) => await SaveAsync(NetworkConfigSave);
            var saveRestart = new Button
            {
                Content = string.IsNullOrWhiteSpace(v.RestartLabel) ? Tr("保存并重启", "Save and restart") : v.RestartLabel,
                Background = NetworkConfigForms.RgbBrush(124, 92, 255),
                Foreground = Brushes.White
            };
            saveRestart.Click += async (_, _) => await SaveAsync(NetworkConfigSaveRestart);
            restartButtonRef[0] = saveRestart;
            if (!v.RestartButton)
            {
                // 插件在保存后自己询问是否重启：只留“保存配置”，作为主按钮
                saveRestart.IsVisible = false;
                save.Background = saveRestart.Background;
                save.Foreground = Brushes.White;
            }
            var fileEdit = new Button { Content = Tr("文件编辑", "Edit file"), VerticalAlignment = VerticalAlignment.Bottom };
            ToolTip.SetTip(fileEdit, Tr("在新窗口中直接编辑整份配置文件（TOML）", "Edit the whole config file (TOML) in a new window"));
            fileEdit.Click += (_, _) =>
            {
                var window = new TomlEditorWindow(item.Label is { Length: > 0 } l ? l : Tr("网络配置", "Network Config"), currentToml, async toml =>
                {
                    try
                    {
                        NetworkConfigToml.ValidateForStart(toml);
                    }
                    catch (FormatException ex)
                    {
                        return ex.Message;
                    }
                    SetToml(toml);
                    Build(v with { Logs = logBox?.Text });
                    await RaiseAsync(pluginId, menuId, item.Key, NetworkConfigSave, JsonSerializer.SerializeToElement(toml));
                    return null;
                });
                if (Owner() is { } owner) window.Show(owner);
                else window.Show();
            };
            buttons.AddRange([save, saveRestart, fileEdit]);

            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            bar.Children.Add(save);
            bar.Children.Add(saveRestart);
            var saveRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            saveRow.Children.Add(bar);
            Grid.SetColumn(fileEdit, 1);
            saveRow.Children.Add(fileEdit);

            NetworkConfigTabs.TryGetValue(draftKey, out var selected);
            var initialTab = selected is not null && tabs.Any(t => t.Title == selected) ? selected : tabs[0].Title;
            host.Child = NetworkConfigForms.CreateTabbedCard(tabs, saveRow, initialTab, t =>
            {
                NetworkConfigTabs[draftKey] = t;
                onLogsTab = t == NetworkConfigForms.TabLogs;
                SyncLogTimer(refreshNow: true);
            }, out _);
            onLogsTab = initialTab == NetworkConfigForms.TabLogs;
            SyncLogTimer(refreshNow: false);
            ApplyBusy(v.Busy);
        }

        // 页面重建前有未保存的修改，且插件给出的配置没变：恢复修改
        if (NetworkConfigDrafts.TryGetValue(draftKey, out var draft))
        {
            if (draft.Base == baseToml) currentToml = draft.Draft;
            else NetworkConfigDrafts.Remove(draftKey);
        }
        Build(value);

        _updaters[item.Key] = v =>
        {
            var next = NetworkConfigValue.Parse(v);
            if (next.Toml != baseToml)
            {
                bool sameAsEdited = next.Toml == currentToml;
                baseToml = next.Toml;
                currentToml = next.Toml;
                NetworkConfigDrafts.Remove(draftKey);
                // 插件回传的正是刚保存的内容：表单已是这份配置，不必重建
                if (!sameAsEdited)
                {
                    Build(next);
                    return;
                }
            }
            if (logBox is not null && next.Logs is not null && logBox.Text != next.Logs)
            {
                logBox.Text = next.Logs;
                logBox.CaretIndex = next.Logs.Length;
            }
            if (restartButtonRef[0] is { } r && !string.IsNullOrWhiteSpace(next.RestartLabel)) r.Content = next.RestartLabel;
            ApplyBusy(next.Busy);
        };
        return host;
    }

    /// <summary>只有一个 <c>network_config</c> 且没有标题的分组：编辑器本身就是卡片，不再套一层分组卡片。</summary>
    private static bool IsBareNetworkConfig(UiSection section) =>
        section.Items.Count == 1 && section.Items[0].Type == "network_config" && string.IsNullOrWhiteSpace(section.Title) && !HasRichTitle(section);
}
