using Avalonia.Headless.XUnit;
using EasyTierExt.App;
using EasyTierExt.App.Native;
using ScreenShare.Platform.Linux;
using ScreenShare.Platform.MacOS;
using ScreenShare.Platform.Unix;
using Xunit;
using MouseShareMacCapabilities = MouseShare.Platform.MacOS.MacCapabilities;
using MouseShareMacMouse = MouseShare.Platform.MacOS.MacMouse;

namespace EasyTierExt.Tests;

/// <summary>
/// 原生层审查（NAT-1 ~ NAT-7）修复的回归测试：只测能在任意系统上运行的纯函数与缓存逻辑，
/// 依赖 macOS / Linux 系统行为的部分（Apple 事件、XSMP、D-Bus、CGAssociate…）无法在本机验证。
/// </summary>
public class NativeReviewRegressionTests
{
    // ---------------- NAT-1：系统注销 / 重启 / 关机不能被取消 ----------------

    [Fact]
    public void ShutdownRequest_OnlyMacUserQuitIsDeferred_SessionEndIsNeverCancelled()
    {
        int probes = 0;
        Func<bool> sessionEnding(bool value) => () =>
        {
            probes++;
            return value;
        };

        // macOS：Cmd+Q / Dock“退出”（没有结束会话的 quit 原因）取消后走完整退出流程
        Assert.True(MainWindow.ShouldDeferShutdownRequest(false, isWindows: false, isMacOS: true, sessionEnding(false)));
        // macOS：注销 / 重启 / 关机放行，否则 applicationShouldTerminate: 返回 NSTerminateCancel 会中止整个注销
        Assert.False(MainWindow.ShouldDeferShutdownRequest(false, isWindows: false, isMacOS: true, sessionEnding(true)));
        Assert.Equal(2, probes);

        probes = 0;
        // Windows（与原版一致）与 Linux（Avalonia 只在 XSMP 通知注销 / 关机时触发）：一律放行，不查询 Apple 事件
        Assert.False(MainWindow.ShouldDeferShutdownRequest(false, isWindows: true, isMacOS: false, sessionEnding(false)));
        Assert.False(MainWindow.ShouldDeferShutdownRequest(false, isWindows: false, isMacOS: false, sessionEnding(false)));
        // 已在退出流程中（自己调用 Shutdown 时）：放行
        Assert.False(MainWindow.ShouldDeferShutdownRequest(true, isWindows: false, isMacOS: true, sessionEnding(false)));
        Assert.Equal(0, probes);
    }

    [Fact]
    public void MacSessionEnd_FourCharCodes_MatchAppleEventConstants()
    {
        Assert.Equal(0x61657674u, MacSessionEnd.CoreEventClass);        // kCoreEventClass 'aevt'
        Assert.Equal(0x71756974u, MacSessionEnd.QuitApplicationEvent);  // kAEQuitApplication 'quit'
        Assert.Equal(0x7768793Fu, MacSessionEnd.QuitReasonKeyword);     // kAEQuitReason 'why?'
        // kAELogOut 'logo'、kAEReallyLogOut 'rlgo'、kAEShowRestartDialog 'rrst'、kAEShowShutdownDialog 'rsdn'、kAERestart 'rest'、kAEShutDown 'shut'
        Assert.Equal(new uint[] { 0x6C6F676F, 0x726C676F, 0x72727374, 0x7273646E, 0x72657374, 0x73687574 }, MacSessionEnd.SessionEndReasons);
        Assert.Throws<ArgumentException>(() => MacSessionEnd.FourCharCode("abc"));
        Assert.Throws<ArgumentException>(() => MacSessionEnd.FourCharCode("abé!"));
    }

    [Fact]
    public void MacSessionEnd_RecognizesOnlySessionEndQuitEvents()
    {
        uint aevt = MacSessionEnd.CoreEventClass;
        uint quit = MacSessionEnd.QuitApplicationEvent;
        foreach (var reason in MacSessionEnd.SessionEndReasons)
        {
            Assert.True(MacSessionEnd.IsSessionEndQuit(aevt, quit, reason));
        }
        // Dock“退出”：quit 事件不带原因
        Assert.False(MacSessionEnd.IsSessionEndQuit(aevt, quit, 0));
        Assert.False(MacSessionEnd.IsSessionEndQuit(aevt, quit, MacSessionEnd.FourCharCode("abcd")));
        // 其他 Apple 事件（如重新打开 'rapp'）、其他事件类
        Assert.False(MacSessionEnd.IsSessionEndQuit(aevt, MacSessionEnd.FourCharCode("rapp"), MacSessionEnd.FourCharCode("shut")));
        Assert.False(MacSessionEnd.IsSessionEndQuit(MacSessionEnd.FourCharCode("misc"), quit, MacSessionEnd.FourCharCode("rest")));
    }

    // ---------------- NAT-6：托盘可用性在后台刷新，两种变化都要生效 ----------------

    [Fact]
    public async Task TrayAvailabilityMonitor_RefreshUpdatesCacheInBothDirections()
    {
        bool next = false;
        var monitor = new TrayAvailabilityMonitor(() => next, initial: true);
        Assert.True(monitor.Current);

        // 托盘宿主在运行中消失（面板崩溃、关闭 AppIndicator 扩展）：原先“可用”之后再也不检测
        Assert.False(await monitor.RefreshAsync());
        Assert.False(monitor.Current);

        // 面板重新出现 / 晚于本程序启动
        next = true;
        Assert.True(await monitor.RefreshAsync());
        Assert.True(monitor.Current);
    }

    [Fact]
    public async Task TrayAvailabilityMonitor_ProbesOffCallingThread_CoalescesConcurrentRequests()
    {
        int callerThread = Environment.CurrentManagedThreadId;
        int probeThread = -1;
        int calls = 0;
        using var gate = new ManualResetEventSlim(false);
        var monitor = new TrayAvailabilityMonitor(() =>
        {
            Interlocked.Increment(ref calls);
            probeThread = Environment.CurrentManagedThreadId;
            gate.Wait(TimeSpan.FromSeconds(10));
            return true;
        }, initial: false);

        var first = monitor.RefreshAsync();
        var second = monitor.RefreshAsync();
        // 检测（D-Bus 查询，可能阻塞数秒）不在调用方（界面线程）上执行，调用立即返回；进行中的检测被复用
        Assert.False(first.IsCompleted);
        Assert.Same(first, second);
        Assert.False(monitor.Current);

        gate.Set();
        Assert.True(await first);
        Assert.True(monitor.Current);
        Assert.Equal(1, calls);
        Assert.NotEqual(callerThread, probeThread);

        // 上一次完成后再请求：重新检测
        Assert.True(await monitor.RefreshAsync());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TrayAvailabilityMonitor_ProbeFailureCountsAsUnavailable()
    {
        var monitor = new TrayAvailabilityMonitor(() => throw new InvalidOperationException("bus"), initial: true);
        Assert.False(await monitor.RefreshAsync());
        Assert.False(monitor.Current);
    }

    [Fact]
    public void LinuxStatusNotifier_CommandLineToolsShareOneDeadline()
    {
        var total = TimeSpan.FromSeconds(2);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), LinuxStatusNotifier.RemainingCommandTimeout(total, TimeSpan.FromMilliseconds(500)));
        // 总时限快用完 / 已用完：每个工具仍至少等 200 毫秒，而不是每个都再等满 2 秒
        Assert.Equal(LinuxStatusNotifier.MinimumCommandTimeout, LinuxStatusNotifier.RemainingCommandTimeout(total, TimeSpan.FromMilliseconds(1900)));
        Assert.Equal(LinuxStatusNotifier.MinimumCommandTimeout, LinuxStatusNotifier.RemainingCommandTimeout(total, TimeSpan.FromSeconds(5)));
    }

    [AvaloniaFact]
    public async Task TrayIconService_CheckAvailability_IsImmediateOffLinux_AndFalseAfterDispose()
    {
        var tray = new TrayIconService(() => { }, () => false, () => { }, () => { });
        try
        {
            var check = tray.CheckAvailabilityAsync();
            if (!OperatingSystem.IsLinux())
            {
                // Windows / macOS：关闭窗口时立即得到结果、当场隐藏，与原版一致
                Assert.True(check.IsCompleted);
                Assert.True(await check);
            }
            Assert.Equal(await check, tray.IsAvailable);
        }
        finally
        {
            tray.Dispose();
        }

        var afterDispose = tray.CheckAvailabilityAsync();
        Assert.True(afterDispose.IsCompleted);
        Assert.False(await afterDispose);
        Assert.False(tray.IsAvailable);
    }

    // ---------------- NAT-5：ffmpeg 4.3 之前的 NVENC 预设 ----------------

    [Fact]
    public void NvencCodecArgs_UseLegacyPresetBeforeFfmpeg43()
    {
        var nvenc = FfmpegEncoderProfiles.Nvenc;

        // 4.2（Ubuntu 20.04）/ 4.1（Debian 10）：没有 p1–p7 与 -tune
        foreach (var old in new[] { new Version(4, 2, 7), new Version(4, 1), new Version(3, 4, 8) })
        {
            var args = FfmpegEncoderProfiles.CodecArgsFor(nvenc, old);
            Assert.Equal(new[] { "-preset", "llhp", "-zerolatency", "1", "-delay", "0", "-rc", "cbr", "-forced-idr", "1" }, args.ToArray());
        }

        // 4.3 起、版本未知（git 快照）：原样使用新预设
        Assert.Same(nvenc.CodecArgs, FfmpegEncoderProfiles.CodecArgsFor(nvenc, new Version(4, 3)));
        Assert.Same(nvenc.CodecArgs, FfmpegEncoderProfiles.CodecArgsFor(nvenc, new Version(6, 1)));
        Assert.Same(nvenc.CodecArgs, FfmpegEncoderProfiles.CodecArgsFor(nvenc, null));

        // 其他编码器不受影响（QSV 的 -preset veryfast 不能被改写）
        var qsv = FfmpegEncoderProfiles.Qsv;
        Assert.Same(qsv.CodecArgs, FfmpegEncoderProfiles.CodecArgsFor(qsv, new Version(4, 2)));
        var vaapi = FfmpegEncoderProfiles.Vaapi();
        Assert.Same(vaapi.CodecArgs, FfmpegEncoderProfiles.CodecArgsFor(vaapi, new Version(4, 2)));

        // 用 with 改写过的模板：-tune 在 -preset 之前也能识别
        var custom = nvenc with { CodecArgs = ["-tune", "ll", "-preset", "p6", "-rc", "cbr"] };
        Assert.Equal(new[] { "-preset", "llhq", "-rc", "cbr" }, FfmpegEncoderProfiles.CodecArgsFor(custom, new Version(4, 2)).ToArray());
    }

    [Theory]
    [InlineData("p1", "ull", "llhp")]
    [InlineData("p4", "ll", "llhp")]
    [InlineData("p5", "ull", "llhq")]
    [InlineData("p7", "ll", "llhq")]
    [InlineData("p2", null, "fast")]
    [InlineData("p4", "hq", "medium")]
    [InlineData("p7", null, "slow")]
    [InlineData("llhq", "ull", "llhq")]
    [InlineData("p8", "ull", "p8")]
    [InlineData("default", null, "default")]
    public void LegacyNvencPreset_MapsNewPresets(string preset, string? tune, string expected)
    {
        Assert.Equal(expected, FfmpegEncoderProfiles.LegacyNvencPreset(preset, tune));
    }

    [Fact]
    public void BuildEncode_And_LinuxEncodeProbe_UseVersionAppropriateNvencArgs()
    {
        var input = new[] { "-f", "lavfi", "-i", "testsrc2" };
        var old = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
            FfmpegEncoderProfiles.Nvenc, input, 1920, 1080, 1920, 1080, 30, 8, 1.0, new Version(4, 2, 7)));
        Assert.Equal("llhp", ValueAfter(old, "-preset"));
        Assert.DoesNotContain("-tune", old);
        Assert.Equal("passthrough", ValueAfter(old, "-vsync"));
        Assert.Equal("hevc_nvenc", ValueAfter(old, "-c:v"));

        var modern = FfmpegArgs.BuildEncode(new FfmpegEncodeRequest(
            FfmpegEncoderProfiles.Nvenc, input, 1920, 1080, 1920, 1080, 30, 8, 1.0, new Version(4, 4)));
        Assert.Equal("p1", ValueAfter(modern, "-preset"));
        Assert.Equal("ull", ValueAfter(modern, "-tune"));

        // 试编码与正式共享用同一套参数：旧版本试编码不再因 -preset p1 无法解析而误判“没有硬件编码器”
        var probe = LinuxMediaDevices.BuildEncodeProbeArgs(FfmpegEncoderProfiles.Nvenc, new Version(4, 2));
        Assert.Equal("llhp", ValueAfter(probe, "-preset"));
        Assert.DoesNotContain("-tune", probe);
    }

    // ---------------- NAT-3：远程模式检查光标是否离开停放点 ----------------

    [Fact]
    public void MacMouse_IsAwayFromPark_ComparesFlooredEventLocation()
    {
        // 关联真正断开时事件位置恒为停放点：不放回
        Assert.False(MouseShareMacMouse.IsAwayFromPark(500, 300, 500, 300));
        Assert.False(MouseShareMacMouse.IsAwayFromPark(500.9, 300.4, 500, 300));
        Assert.False(MouseShareMacMouse.IsAwayFromPark(-1.5, 20, -2, 20));
        // 关联没有生效、光标跟着鼠标走：放回
        Assert.True(MouseShareMacMouse.IsAwayFromPark(501, 300, 500, 300));
        Assert.True(MouseShareMacMouse.IsAwayFromPark(499.99, 300, 500, 300));
        Assert.True(MouseShareMacMouse.IsAwayFromPark(500, 0, 500, 300));
        Assert.True(MouseShareMacMouse.IsAwayFromPark(double.NaN, 300, 500, 300));
    }

    // ---------------- NAT-7：ad-hoc 签名更新后需要移除并重新添加授权 ----------------

    [Fact]
    public void MacPermissionHints_ExplainReAddingAfterUpdate()
    {
        Assert.Contains(MouseShareMacCapabilities.ReAddAfterUpdateHint, MouseShareMacCapabilities.AccessibilityIssue.Message);
        Assert.Contains(MouseShareMacCapabilities.ReAddAfterUpdateHint, MouseShareMacCapabilities.InputMonitoringIssue.Message);
        Assert.Contains("更新客户端", MouseShareMacCapabilities.ListenFailedIssue.Message);
        Assert.Contains("移除", MouseShareMacCapabilities.ListenFailedIssue.Message);

        Assert.Contains(UnixDependencyHints.MacReAddAfterUpdate, MacHints.ScreenRecordingPermission);
        Assert.Contains(UnixDependencyHints.MacReAddAfterUpdate, UnixDependencyHints.MacAccessibilityPermission);
        Assert.Contains("移除", UnixDependencyHints.MacReAddAfterUpdate);
    }

    private static string ValueAfter(List<string> args, string key)
    {
        int index = args.IndexOf(key);
        Assert.True(index >= 0 && index + 1 < args.Count, $"缺少参数 {key}");
        return args[index + 1];
    }
}
