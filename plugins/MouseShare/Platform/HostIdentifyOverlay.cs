using EasyTierExt.Contracts.Ipc;
using EasyTierExt.PluginKit;

namespace MouseShare.Platform;

/// <summary>
/// “识别”编号优先交给主程序显示（<c>ui.showScreenLabels</c>，主程序 2.1.0 起，<see cref="HostFeatures.ScreenLabels"/>）：
/// 外观与主程序一致，插件不必自己画窗口。主程序不支持或请求失败时退回平台自己的实现。
/// 只用于输入坐标为物理像素的平台（Windows、X11），与主程序的屏幕坐标一致；macOS 的坐标是点，仍用自己的实现。
/// </summary>
internal sealed class HostIdentifyOverlay(Func<PluginHost?> host, IIdentifyOverlay fallback) : IIdentifyOverlay
{
    /// <summary>与平台实现相同的显示时长。</summary>
    public const int DurationMs = 2500;

    public void ShowIdentify(IReadOnlyList<IdentifyLabel> labels)
    {
        // 在输入线程上调用，不得阻塞：请求异步发出（平台实现只能在输入线程上调用，请求失败时不再回退）
        if (host() is not { CanShowScreenLabels: true } h)
        {
            fallback.ShowIdentify(labels);
            return;
        }
        var request = labels.Select(l => new UiScreenLabel { Text = l.Text, X = l.Bounds.X, Y = l.Bounds.Y, W = l.Bounds.W, H = l.Bounds.H }).ToList();
        _ = h.ShowScreenLabelsAsync(request, DurationMs);
    }
}
