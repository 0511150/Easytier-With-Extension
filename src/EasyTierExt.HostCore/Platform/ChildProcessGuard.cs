using System.Diagnostics;
using EasyTierExt.HostCore.Native;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// 托管主程序启动的子进程（easytier-core、插件）：主程序退出时一并结束它们。
/// Windows 用 Job Object；Linux / macOS 见 <see cref="UnixChildProcessGuard"/>。
/// </summary>
public interface IChildProcessGuard : IDisposable
{
    void AssignProcess(Process process);
}

public static class ChildProcessGuard
{
    /// <summary>按当前平台创建。<paramref name="stateDirectory"/> 供 Unix 实现记录子进程 PID，便于崩溃后下次启动清理。</summary>
    public static IChildProcessGuard CreateForCurrentPlatform(string? stateDirectory = null)
    {
        if (OperatingSystem.IsWindows())
        {
            return new JobObjectManager();
        }
        return new UnixChildProcessGuard(stateDirectory);
    }
}
