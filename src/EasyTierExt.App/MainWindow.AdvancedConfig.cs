using Avalonia.Controls;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 网络配置页的“高级设置”标签：表单在 <see cref="NetworkConfigForms"/>（与插件的 <c>network_config</c> 控件共用），
/// 功能开关与各项设置，下面依次是访问控制、端口转发；每个控件直接改写当前网络的 TOML，保存仍由页面上的“保存配置”完成。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>当前在网络配置页编辑的网络（测试用）。</summary>
    internal NetworkProfile SelectedProfileForTest => GetSelectedProfile();

    /// <summary>客户端配置（测试用）。</summary>
    internal ClientConfig ConfigForTest => _config;

    /// <summary>切换正在编辑的网络并重新显示当前页面（与页面上的网络下拉相同，测试用）。</summary>
    internal void SelectNetworkForTest(string networkId)
    {
        _selectedNetworkId = networkId;
        RenderActiveRoute();
    }

    /// <summary>“高级设置”标签的内容。<paramref name="get"/> / <paramref name="set"/> 读写页面当前的 TOML。</summary>
    private Control BuildAdvancedTab(Func<string> get, Action<string> set) =>
        NetworkConfigForms.BuildAdvancedTab(get, set, () => this,
            NetworkConfigToml.GetDefaultDeviceName(HostCore.Platform.HostOsInfo.Current) ?? Tr("系统分配", "Assigned by the system"));

    internal static string TrustNetworkLabel => Tr("完全信任该网络（所有插件都无需配对，无需申请同意）",
        "Fully trust this network (no pairing or approval needed for any plugin)");

    internal static string TrustNetworkWarning => Tr(
        "勾选后，这个网络里的所有设备都可以直接使用本机的插件功能，不再需要配对或经你同意：" +
        "读写剪贴板、控制本机的鼠标和键盘、调用本机的 MCP 与命令行工具（开启 Full Shell Access 时可以在本机执行任意命令）。" +
        "MCP 共享和共享鼠标只在勾选了这一项的网络中可用。\n\n只在确定网络里都是自己的设备时勾选。",
        "When checked, every device on this network can use this device's plugin features directly, without pairing or your approval: " +
        "reading and writing the clipboard, controlling this device's mouse and keyboard, and calling this device's MCP and command-line tools " +
        "(with Full Shell Access on, they can run any command on this device). " +
        "MCP Share and Mouse Share are only available on networks with this option checked.\n\nOnly check it if every device on the network is yours.");

    internal static string TrustNetworkSecretTooShortTitle => Tr("无法开启完全信任", "Cannot enable full trust");

    internal static string TrustNetworkSecretTooShortMessage => Tr(
        "为了安全，网络密钥长度必须大于 16 个字符（至少 17 位）才能开启「完全信任该网络」。请先修改网络密钥。",
        "For security, the network secret must be longer than 16 characters (at least 17 characters) to enable \"Fully trust this network\". Please update the network secret first.");

    private static string ReadCurrentSecret(string? toml, NetworkProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(toml))
        {
            try { return NetworkConfigToml.Read(toml).NetworkSecret; }
            catch (FormatException) { }
        }
        return profile.NetworkSecret;
    }

    /// <summary>
    /// 普通设置里的“完全信任该网络”：本程序自己的设置（不写入 TOML），切换后立即保存并通知插件；
    /// 勾选前先校验网络密钥长度（必须大于 16 个字符），再在窗口内弹出警告，取消或校验不通过时恢复为不勾选。
    /// </summary>
    private CheckBox BuildTrustNetworkBox(NetworkProfile profile, Func<string>? getToml = null)
    {
        var trustBox = new CheckBox { Content = TrustNetworkLabel, IsChecked = profile.TrustNetwork, MinWidth = 0 };
        bool reverting = false;
        trustBox.IsCheckedChanged += async (_, _) =>
        {
            if (reverting) return;
            bool wanted = trustBox.IsChecked == true;
            if (wanted && !profile.TrustNetwork)
            {
                var secret = ReadCurrentSecret(getToml?.Invoke(), profile);
                if (!NetworkProfile.CanTrustSecret(secret))
                {
                    reverting = true;
                    trustBox.IsChecked = false;
                    reverting = false;
                    await ShowMessageAsync(TrustNetworkSecretTooShortTitle, TrustNetworkSecretTooShortMessage, EasyTierExt.Contracts.Ipc.UiNotifySeverities.Warning);
                    return;
                }
                if (!await ConfirmInWindowAsync(Tr("完全信任该网络？", "Fully trust this network?"), TrustNetworkWarning, Tr("信任该网络", "Trust this network"), danger: true))
                {
                    reverting = true;
                    trustBox.IsChecked = false;
                    reverting = false;
                    return;
                }
            }
            SetTrustNetwork(profile, wanted);
        };
        return trustBox;
    }

    /// <summary>切换“完全信任该网络”：保存到该网络的档案，并立即把最新网络列表推送给插件。</summary>
    internal void SetTrustNetwork(NetworkProfile profile, bool trusted)
    {
        if (profile.TrustNetwork == trusted) return;
        profile.TrustNetwork = trusted;
        SaveConfig();
        _etManager.NotifyNetworksChanged(_config.Networks);
    }

    internal static string AclSectionTitle => NetworkConfigForms.AclSectionTitle;
    internal static string PortForwardSectionTitle => NetworkConfigForms.PortForwardSectionTitle;

    private static TextBlock SubTitle(string text) => NetworkConfigForms.SubTitle(text);

    private static Avalonia.Controls.Border Divider() => NetworkConfigForms.Divider();

    private static TextBlock MutedText(string text) => NetworkConfigForms.MutedText(text);
}
