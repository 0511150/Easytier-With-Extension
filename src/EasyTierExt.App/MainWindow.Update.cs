using Avalonia.Controls;
using Avalonia.Input;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Update;

namespace EasyTierExt.App;

/// <summary>
/// 软件版本与更新：左上角“with Extension · vX.Y.Z Update”。点版本号检查更新（结果用顶栏通知），
/// 有新版本时右侧出现“Update”，点它下载并重启（没有本平台包时打开 Release 页）；下载进度显示在“Update”处。不弹窗。
/// </summary>
public sealed partial class MainWindow
{
    private string? _updateLinkProgress;

    private void InitializeUpdateLink()
    {
        AppVersionLink.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(AppVersionLink).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            await CheckForClientUpdateAsync(manual: true);
        };
        AppUpdateLink.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(AppUpdateLink).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            await StartClientUpdateAsync();
        };
        RefreshUpdateUi();
    }

    /// <summary>测试用：设置检查结果并刷新。</summary>
    internal void SetLatestUpdateForTest(ClientUpdateCheckResult? result)
    {
        _latestUpdate = result;
        RefreshUpdateUi();
    }

    /// <summary>点“Update”：有本平台包时下载并重启，否则打开 Release 页。</summary>
    internal async Task StartClientUpdateAsync()
    {
        if (_latestUpdate is not { HasUpdate: true } latest || _applyingUpdate) return;
        if (string.IsNullOrWhiteSpace(latest.DownloadUrl))
        {
            PlatformShell.OpenUrl(latest.HtmlUrl);
            return;
        }
        await ApplyClientUpdateAndRestartAsync();
    }

    /// <summary>下载更新时“Update”处显示进度（null 恢复）。</summary>
    private void SetUpdateLinkProgress(string? text)
    {
        _updateLinkProgress = text;
        RefreshUpdateUi();
    }

    /// <summary>刷新版本号与“Update”（检查 / 下载状态变化后调用）。</summary>
    private void RefreshUpdateUi()
    {
        string current = ClientUpdateService.GetCurrentVersion();
        AppVersionLink.Text = _checkingUpdate ? $"v{current} · 检查中" : $"v{current}";
        ToolTip.SetTip(AppVersionLink, "点击检查更新");

        bool hasUpdate = _latestUpdate is { HasUpdate: true };
        AppUpdateLink.IsVisible = hasUpdate || _updateLinkProgress is not null;
        AppUpdateLink.Text = _updateLinkProgress ?? "Update";
        AppUpdateLink.Cursor = _applyingUpdate ? Cursor.Default : new Cursor(StandardCursorType.Hand);
        if (_latestUpdate is { HasUpdate: true } latest)
        {
            string action = string.IsNullOrWhiteSpace(latest.DownloadUrl) ? $"前往 Release v{latest.LatestVersion}" : $"更新至 v{latest.LatestVersion} 并重启";
            string notes = (latest.ReleaseNotes ?? "").Trim();
            if (notes.Length > 600) notes = notes[..600] + "…";
            ToolTip.SetTip(AppUpdateLink, notes.Length > 0 ? $"{action}\n\n{notes}" : action);
        }
    }

    private void NotifyUpdateCheckResult(ClientUpdateCheckResult res)
    {
        if (res.HasUpdate) ShowNotification($"发现新版本 v{res.LatestVersion}，点左上角 Update 更新", UiNotifySeverities.Info);
        else ShowNotification("已是最新版本", UiNotifySeverities.Success);
    }
}
