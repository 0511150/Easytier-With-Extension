using Avalonia.Controls;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;

namespace EasyTierExt.App;

/// <summary>
/// 网络配置页的“高级设置”标签：表单在 <see cref="NetworkConfigForms"/>（与插件的 <c>network_config</c> 控件共用），
/// 功能开关与各项设置，下面依次是访问控制、端口转发；每个控件直接改写当前网络的 TOML，保存仍由页面上的“保存配置”完成。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>当前在网络配置页编辑的网络（测试用）。</summary>
    internal NetworkProfile SelectedProfileForTest => GetSelectedProfile();

    /// <summary>“高级设置”标签的内容。<paramref name="get"/> / <paramref name="set"/> 读写页面当前的 TOML。</summary>
    private Control BuildAdvancedTab(Func<string> get, Action<string> set)
    {
        // 完全信任该网络：本程序自己的设置（不写入 TOML），切换后立即保存并通知插件
        var profile = GetSelectedProfile();
        var trustBox = new CheckBox { Content = TrustNetworkLabel, IsChecked = profile.TrustNetwork, MinWidth = 0 };
        trustBox.IsCheckedChanged += (_, _) => SetTrustNetwork(profile, trustBox.IsChecked == true);
        return NetworkConfigForms.BuildAdvancedTab(get, set, () => this,
            NetworkConfigToml.GetDefaultDeviceName(HostCore.Platform.HostOsInfo.Current) ?? "系统分配", trustBox);
    }

    internal const string TrustNetworkLabel = "完全信任该网络（所有插件都无需配对，无需申请同意）";

    /// <summary>切换“完全信任该网络”：保存到该网络的档案，并立即把最新网络列表推送给插件。</summary>
    internal void SetTrustNetwork(NetworkProfile profile, bool trusted)
    {
        if (profile.TrustNetwork == trusted) return;
        profile.TrustNetwork = trusted;
        _configStore.Save(_config);
        _etManager.NotifyNetworksChanged(_config.Networks);
    }

    internal const string AclSectionTitle = NetworkConfigForms.AclSectionTitle;
    internal const string PortForwardSectionTitle = NetworkConfigForms.PortForwardSectionTitle;

    private static TextBlock SubTitle(string text) => NetworkConfigForms.SubTitle(text);

    private static Avalonia.Controls.Border Divider() => NetworkConfigForms.Divider();

    private static TextBlock MutedText(string text) => NetworkConfigForms.MutedText(text);
}
