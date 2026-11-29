using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace EasyTierExt.App.Native;

/// <summary>系统外壳操作：用默认浏览器打开链接、选择文件。</summary>
public static class PlatformShell
{
    /// <summary>用系统浏览器打开 http / https 链接（其他协议忽略）。</summary>
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo("open") { UseShellExecute = false };
                psi.ArgumentList.Add(uri.AbsoluteUri);
                Process.Start(psi)?.Dispose();
            }
            else if (OperatingSystem.IsLinux())
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(uri.AbsoluteUri);
                Process.Start(psi)?.Dispose();
            }
            else
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            }
        }
        catch
        {
        }
    }

    /// <summary>选择本地插件 .zip 包，返回本地路径；取消时返回 null。</summary>
    public static async Task<string?> PickZipFileAsync(TopLevel owner, string title = "选择插件压缩包 (.zip)")
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("插件压缩包 (*.zip)")
                {
                    Patterns = ["*.zip"],
                    MimeTypes = ["application/zip"],
                    AppleUniformTypeIdentifiers = ["public.zip-archive"]
                },
                // 与原版一致保留“所有文件”筛选（扩展名大小写不规范的压缩包也能选中）
                new FilePickerFileType("所有文件 (*.*)")
                {
                    Patterns = ["*"],
                    MimeTypes = ["*/*"],
                    AppleUniformTypeIdentifiers = ["public.item"]
                }
            ]
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    /// <summary>选择一个或多个本地文件（插件 ui.pickFiles），返回本地路径；取消时返回空数组。没有本地路径的项（如部分沙盒来源）忽略。</summary>
    public static async Task<string[]> PickFilesAsync(TopLevel owner, string title, bool allowMultiple)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().Where(p => p.Length > 0).Distinct().ToArray();
    }

    /// <summary>选择一个本地文件夹（插件 ui.pickFolder），返回本地路径；取消时返回 null。</summary>
    public static async Task<string?> PickFolderAsync(TopLevel owner, string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        return string.IsNullOrEmpty(path) ? null : path;
    }
}
