namespace ScreenShare.Platform.Linux;

/// <summary>窗口列表的筛选规则（EWMH 属性 → 是否列出、进程名、是否本程序窗口）。纯函数，便于在任何系统上测试。</summary>
public static class LinuxWindowFilter
{
    /// <summary>不作为“程序窗口”列出的类型（桌面、面板、菜单、提示、通知等，对应 Windows 版过滤的工具窗口）。</summary>
    private static readonly HashSet<string> ExcludedTypes = new(StringComparer.Ordinal)
    {
        "_NET_WM_WINDOW_TYPE_DESKTOP",
        "_NET_WM_WINDOW_TYPE_DOCK",
        "_NET_WM_WINDOW_TYPE_TOOLBAR",
        "_NET_WM_WINDOW_TYPE_MENU",
        "_NET_WM_WINDOW_TYPE_UTILITY",
        "_NET_WM_WINDOW_TYPE_SPLASH",
        "_NET_WM_WINDOW_TYPE_DROPDOWN_MENU",
        "_NET_WM_WINDOW_TYPE_POPUP_MENU",
        "_NET_WM_WINDOW_TYPE_TOOLTIP",
        "_NET_WM_WINDOW_TYPE_NOTIFICATION",
        "_NET_WM_WINDOW_TYPE_COMBO",
        "_NET_WM_WINDOW_TYPE_DND"
    };

    private static readonly HashSet<string> NormalTypes = new(StringComparer.Ordinal)
    {
        "_NET_WM_WINDOW_TYPE_NORMAL",
        "_NET_WM_WINDOW_TYPE_DIALOG"
    };

    /// <summary>
    /// _NET_WM_WINDOW_TYPE（按偏好排序的列表）是否表示普通程序窗口：没有类型、或第一个可识别的类型是 NORMAL / DIALOG 时列出。
    /// </summary>
    public static bool IsCapturableType(IEnumerable<string> windowTypes)
    {
        foreach (var type in windowTypes)
        {
            if (NormalTypes.Contains(type)) return true;
            if (ExcludedTypes.Contains(type)) return false;
        }
        return true;
    }

    /// <summary>
    /// _NET_WM_STATE 是否允许列出：最小化（HIDDEN）的窗口不列出；不在任务栏显示（SKIP_TASKBAR）的窗口也不列出
    /// （<paramref name="allowSkipTaskbar"/> 为 true 时除外，用于判断已选中窗口是否仍然可见）。
    /// </summary>
    public static bool IsListedState(IEnumerable<string> states, bool allowSkipTaskbar = false)
    {
        foreach (var state in states)
        {
            if (state == "_NET_WM_STATE_HIDDEN") return false;
            if (!allowSkipTaskbar && state == "_NET_WM_STATE_SKIP_TASKBAR") return false;
        }
        return true;
    }

    /// <summary>卡片上显示的进程名：/proc/&lt;pid&gt;/comm → WM_CLASS 类名 → 实例名 → “App”（与 Windows 版缺省一致）。</summary>
    public static string ProcessName(string? comm, string? className, string? instance)
    {
        foreach (var candidate in new[] { comm, className, instance })
        {
            var trimmed = candidate?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) return trimmed;
        }
        return "App";
    }

    /// <summary>本插件或主程序（EasyTierClient）的窗口：按 PID、进程名或 WM_CLASS 判断（主程序是另一个进程）。</summary>
    public static bool IsSelfWindow(int pid, int selfPid, string? comm, string? instance, string? className, string hostProcessName)
    {
        if (pid > 0 && pid == selfPid) return true;
        return Matches(comm) || Matches(instance) || Matches(className);

        bool Matches(string? name) => !string.IsNullOrWhiteSpace(name) &&
                                     string.Equals(name.Trim(), hostProcessName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>读取 /proc/&lt;pid&gt;/comm（最多 15 个字符的进程名）；进程不存在或在其他 PID 命名空间（如 Flatpak）时返回 null。</summary>
    public static string? ReadProcessName(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            var text = File.ReadAllText($"/proc/{pid}/comm").Trim();
            return text.Length == 0 ? null : text;
        }
        catch
        {
            return null;
        }
    }
}
