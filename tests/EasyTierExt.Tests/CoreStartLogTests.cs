using EasyTierExt.HostCore.Core;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>核心启动日志行：Windows 与 2.0 之前的文字逐字一致，Linux / macOS 另外注明启动方式。</summary>
public class CoreStartLogTests
{
    [Fact]
    public void Windows_MatchesPre20TextExactly()
    {
        Assert.Equal(
            "[Host] 启动实例 我的网络 (网卡 EasyTier_With_Extension, RPC 127.0.0.1:15888, PID=1234)",
            EasyTierManager.FormatStartLogLine("我的网络", "EasyTier_With_Extension", 15888, 1234, LocalCoreProcessHost.DefaultDescription, isWindows: true));
    }

    [Fact]
    public void NonWindows_AddsLaunchMode_AndSystemAssignedDevice()
    {
        Assert.Equal(
            "[Host] 启动实例 net (网卡 easytier_ext, RPC 127.0.0.1:15888, PID=7, 启动方式 特权助手（pkexec）)",
            EasyTierManager.FormatStartLogLine("net", "easytier_ext", 15888, 7, "特权助手（pkexec）", isWindows: false));
        Assert.Equal(
            "[Host] 启动实例 net (网卡 系统分配, RPC 127.0.0.1:15889, PID=8, 启动方式 本机直接启动（root）)",
            EasyTierManager.FormatStartLogLine("net", null, 15889, 8, "本机直接启动（root）", isWindows: false));
    }
}
