using Avalonia.Controls;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;

namespace EasyTierExt.App;

/// <summary>
/// 网络配置页的“高级设置 / 端口转发 / 访问控制”三个标签：表单在 <see cref="NetworkConfigForms"/>（与插件的 <c>network_config</c> 控件共用），
/// 每个控件直接改写当前网络的 TOML；保存仍由页面上的“保存配置”完成。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>当前在网络配置页编辑的网络（测试用）。</summary>
    internal NetworkProfile SelectedProfileForTest => GetSelectedProfile();

    /// <summary>高级设置 / 端口转发 / 访问控制三个标签的内容。<paramref name="get"/> / <paramref name="set"/> 读写页面当前的 TOML。</summary>
    private List<(string Title, Control Content)> BuildAdvancedSections(Func<string> get, Action<string> set) =>
        NetworkConfigForms.BuildAdvancedSections(get, set, () => this,
            NetworkConfigToml.GetDefaultDeviceName(HostCore.Platform.HostOsInfo.Current) ?? "系统分配");

    private static TextBlock SubTitle(string text) => NetworkConfigForms.SubTitle(text);

    private static Avalonia.Controls.Border Divider() => NetworkConfigForms.Divider();
}
