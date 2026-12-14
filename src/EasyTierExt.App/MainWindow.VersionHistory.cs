using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Diagnostics;
using EasyTierExt.HostCore.Update;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

public sealed partial class MainWindow
{
    private VersionHistory? _versions;
    private StackPanel? _versionPanel;

    private void ObserveVersions()
    {
        if (_marketUpdatingAll) return; // 一键更新只记一次
        try
        {
            _versions = _configStore.ObserveVersions(ClientUpdateService.GetCurrentVersion(),
                _pluginManager.GetInstalledPlugins().Select(p =>
                    new PluginVersion(p.Manifest.Id, p.Manifest.DisplayName, p.Manifest.Version)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ClientLog.Write($"版本历史写入失败：{ex.Message}");
            _versions = null;
        }
        RenderVersions();
    }

    private void RenderVersions()
    {
        if (_versionPanel is not { } panel) return;
        panel.Children.Clear();
        panel.Children.Add(SubTitle(Tr("版本历史", "Version history")));
        if (_versions is null)
        {
            panel.Children.Add(new TextBlock { Text = Tr("暂无版本记录", "No version records available") });
            return;
        }

        void AddSnapshot(string label, VersionSnapshot snapshot)
        {
            var rows = new StackPanel { Spacing = 6 };
            foreach (var plugin in snapshot.Plugins)
            {
                var name = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.Id : plugin.Name;
                var row = OptionRow(name, new TextBlock { Text = $"v{plugin.Version}" });
                ToolTip.SetTip(row, plugin.Id);
                rows.Children.Add(row);
            }
            if (snapshot.Plugins.Length == 0)
                rows.Children.Add(new TextBlock { Text = Tr("未安装插件", "No plugins installed") });
            panel.Children.Add(new Expander
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Header = new TextBlock
                {
                    Text = label + "   ·   " + Tr($"主程序 v{snapshot.Client}", $"Client v{snapshot.Client}"),
                    TextWrapping = TextWrapping.Wrap
                },
                Content = rows
            });
        }
        AddSnapshot(Tr("当前版本", "Current"), _versions.Current);
        panel.Children.Add(new TextBlock
        {
            Text = _versions.Previous.Length == 0
                ? Tr("尚无更新记录。更新后将保留最近 10 次更新前的版本。", "No updates recorded yet. Versions before the last 10 updates will appear here.")
                : Tr("最近 10 次更新前的版本，展开查看插件版本。", "Versions before the last 10 updates. Expand to see plugin versions."),
            TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = RgbBrush(156, 163, 175)
        });
        foreach (var item in _versions.Previous)
            AddSnapshot(item.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), item.Before);
    }
}
