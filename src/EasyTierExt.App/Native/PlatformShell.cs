using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using static EasyTierExt.Contracts.Localization.Lang;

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
    public static async Task<string?> PickZipFileAsync(TopLevel owner, string? title = null)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title ?? Tr("选择插件压缩包 (.zip)", "Choose a plugin package (.zip)"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(Tr("插件压缩包 (*.zip)", "Plugin package (*.zip)"))
                {
                    Patterns = ["*.zip"],
                    MimeTypes = ["application/zip"],
                    AppleUniformTypeIdentifiers = ["public.zip-archive"]
                },
                // 与原版一致保留“所有文件”筛选（扩展名大小写不规范的压缩包也能选中）
                new FilePickerFileType(Tr("所有文件 (*.*)", "All files (*.*)"))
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

    // ---------------- 打开文件 / 在文件管理器中显示（插件 ui.openPath） ----------------

    /// <summary>
    /// 不直接打开、改为在文件管理器中显示的扩展名：可执行程序、安装包、脚本、快捷方式与系统配置类文件。
    /// 所有平台使用同一份列表（Linux / macOS 上 Wine、Mono 等也可能直接运行 Windows 程序）。
    /// </summary>
    private static readonly HashSet<string> UnsafeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows 可执行 / 安装 / 系统组件
        ".exe", ".com", ".scr", ".pif", ".cpl", ".msi", ".msp", ".mst", ".msc", ".dll", ".sys", ".ocx", ".drv",
        ".appx", ".appxbundle", ".msix", ".msixbundle", ".appref-ms", ".application", ".xbap", ".gadget", ".diagcab",
        // Windows 脚本
        ".bat", ".cmd", ".btm", ".ps1", ".psm1", ".psd1", ".ps1xml", ".ps2", ".ps2xml", ".psc1", ".psc2",
        ".vb", ".vbs", ".vbe", ".js", ".jse", ".ws", ".wsf", ".wsc", ".wsh", ".hta", ".msh", ".msh1", ".msh2", ".mshxml",
        // 快捷方式 / 注册表 / 配置与搜索连接器
        ".lnk", ".url", ".reg", ".inf", ".scf", ".settingcontent-ms", ".library-ms", ".search-ms", ".searchconnector-ms",
        ".website", ".mcf", ".chm", ".hlp", ".ins", ".isp", ".job", ".xll",
        // Java 与跨平台脚本
        ".jar", ".jnlp", ".py", ".pyw", ".pyc", ".pl", ".rb", ".php", ".lua", ".tcl",
        // Unix 可执行 / 脚本 / 安装包 / 桌面启动器
        ".sh", ".bash", ".zsh", ".csh", ".ksh", ".fish", ".command", ".tool", ".run", ".bin", ".out", ".elf",
        ".appimage", ".desktop", ".deb", ".rpm", ".apk", ".flatpakref", ".flatpak", ".snap",
        // macOS 程序包 / 安装包 / 磁盘映像 / 自动化
        ".app", ".pkg", ".mpkg", ".dmg", ".workflow", ".action", ".scpt", ".scptd", ".applescript", ".terminal",
        ".prefpane", ".kext", ".bundle", ".plugin", ".framework", ".saver", ".webloc", ".inetloc", ".fileloc"
    };

    /// <summary>
    /// 能否用默认程序直接打开该文件：扩展名不在 <see cref="UnsafeExtensions"/> 中、有扩展名，且（Linux / macOS）没有可执行位。
    /// <paramref name="unixExecutable"/> 为 Unix 上文件是否带任一执行位（Windows 传 false）。
    /// </summary>
    internal static bool IsSafeToOpenDirectly(string path, bool unixExecutable)
    {
        if (unixExecutable) return false;
        string name = Path.GetFileName(path.TrimEnd('/', '\\'));
        // Windows 会忽略文件名末尾的点和空格（“a.exe.” 按 .exe 运行）
        name = name.TrimEnd('.', ' ');
        string ext = Path.GetExtension(name);
        return ext.Length > 1 && !UnsafeExtensions.Contains(ext);
    }

    /// <summary>
    /// 文件夹能否直接打开：macOS 上 .app 等程序包是文件夹，“打开”会运行它们；Windows 上“名称.{CLSID}”形式的文件夹会被当作外壳对象打开。
    /// 这两种改为在文件管理器中显示。
    /// </summary>
    internal static bool IsSafeToOpenDirectory(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('/', '\\')).TrimEnd('.', ' ');
        return !UnsafeExtensions.Contains(Path.GetExtension(name)) && !name.Contains(".{", StringComparison.Ordinal);
    }

    /// <summary>
    /// 用默认程序打开本地文件 / 打开文件夹（<paramref name="reveal"/> = false），或在文件管理器中显示并选中。
    /// 文件（及符号链接的最终目标）属于不安全类型时改为在文件管理器中显示。返回是否为“在文件管理器中显示”。
    /// 路径不存在时抛出 <see cref="FileNotFoundException"/>。
    /// </summary>
    public static bool OpenPath(string path, bool reveal)
    {
        string full = Path.GetFullPath(path);
        bool isDir = Directory.Exists(full);
        if (!isDir && !File.Exists(full))
        {
            throw new FileNotFoundException(Tr("文件或文件夹不存在（可能已被移动或删除）。", "The file or folder doesn't exist (it may have been moved or deleted)."), full);
        }

        bool doReveal = reveal || !(isDir ? IsSafeToOpenDirectory(full) && IsSafeToOpenDirectory(ResolveFinalTarget(full, true)) : IsSafeFile(full));
        if (doReveal)
        {
            Reveal(full, isDir);
        }
        else
        {
            Launch(full);
        }
        return doReveal;
    }

    private static bool IsSafeFile(string full)
    {
        string target = ResolveFinalTarget(full, false);
        foreach (var p in target == full ? [full] : new[] { full, target })
        {
            if (!IsSafeToOpenDirectly(p, IsUnixExecutable(p))) return false;
        }
        return true;
    }

    /// <summary>符号链接的最终目标（不是链接时返回原路径；解析失败时返回原路径，由扩展名检查兜底）。</summary>
    private static string ResolveFinalTarget(string full, bool directory)
    {
        try
        {
            FileSystemInfo info = directory ? new DirectoryInfo(full) : new FileInfo(full);
            return info.LinkTarget is null ? full : info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
        }
        catch
        {
            return full;
        }
    }

    private static bool IsUnixExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            const UnixFileMode exec = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & exec) != 0;
        }
        catch
        {
            // 读不到权限时按可执行处理（只在文件管理器中显示）
            return true;
        }
    }

    private static void Launch(string full)
    {
        if (OperatingSystem.IsMacOS())
        {
            StartProcess("open", full);
        }
        else if (OperatingSystem.IsLinux())
        {
            StartProcess("xdg-open", full);
        }
        else
        {
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true, Verb = "open" })?.Dispose();
        }
    }

    private static void Reveal(string full, bool isDir)
    {
        if (OperatingSystem.IsMacOS())
        {
            StartProcess("open", "-R", full);
        }
        else if (OperatingSystem.IsLinux())
        {
            // 没有通用的“选中文件”接口：打开所在文件夹（文件夹本身则直接打开）
            StartProcess("xdg-open", isDir ? full : Path.GetDirectoryName(full) ?? full);
        }
        else
        {
            // explorer 的 /select 参数不按常规规则解析引号，路径不含引号（Windows 路径不允许引号）
            var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false,
                Arguments = $"/select,\"{full}\""
            };
            Process.Start(psi)?.Dispose();
        }
    }

    private static void StartProcess(string fileName, params string[] args)
    {
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }
}
