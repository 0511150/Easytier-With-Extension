using System.Diagnostics;
using ScreenShare.Platform;
using ScreenShare.Platform.Windows;
using ScreenShare.Streaming;
using Xunit;
using Xunit.Abstractions;

namespace EasyTierExt.Tests;

/// <summary>按程序采集声音：共享窗口只录该程序；共享屏幕可不录某些程序（进程选择、混音、采集范围）。</summary>
public sealed class ScreenShareAppAudioTests(ITestOutputHelper output)
{
    // 进程树：1 explorer → 10 oopz（不录制）→ 11 oopz 子进程；1 → 20 game；1 → 30 chrome → 31 chrome 音频子进程；40 独立进程
    private static readonly Dictionary<int, (int Parent, string Name)> Tree = new()
    {
        [1] = (0, "explorer.exe"),
        [10] = (1, "Oopz.exe"),
        [11] = (10, "Oopz.exe"),
        [20] = (1, "game.exe"),
        [30] = (1, "chrome.exe"),
        [31] = (30, "chrome.exe"),
        [40] = (0, "music.exe"),
        [99] = (1, "ScreenShare.exe")
    };

    private static IReadOnlySet<int> Plan(int[] sessions, params string[] excluded) =>
        AppAudioPlan.CaptureRoots(sessions, p => Tree.TryGetValue(p, out var t) ? t.Parent : 0, p => Tree.TryGetValue(p, out var t) ? t.Name : "", excluded, selfPid: 99);

    [Fact]
    public void Plan_SkipsExcludedApps_AndTheirAncestors_AndSelf()
    {
        // 资源管理器的进程树包含 Oopz：包含它就会录到 Oopz，因此不采集资源管理器本身
        Assert.Equal([20, 40], Plan([1, 11, 20, 40, 99], "oopz").Order());
        // 名称不区分大小写、可带 .exe 与路径
        Assert.Equal([20], Plan([11, 20], @"C:\Apps\OOPZ.EXE").Order());
    }

    [Fact]
    public void Plan_ChildCoveredByAncestorTree_NotCapturedTwice()
    {
        // chrome 主进程与音频子进程都有会话：只采集主进程（包含子进程），声音不重复
        Assert.Equal([20, 30], Plan([30, 31, 20], "oopz").Order());
        // 资源管理器有会话、但没有要排除的程序在播放：资源管理器的进程树已包含其余程序
        Assert.Equal([1, 40], Plan([1, 20, 30, 40], "oopz").Order());
    }

    [Fact]
    public void Ancestor_StopsOnCycles()
    {
        var cyc = new Dictionary<int, int> { [5] = 6, [6] = 5 };
        Assert.False(AppAudioPlan.IsAncestor(7, 5, p => cyc.TryGetValue(p, out var x) ? x : 0));
        Assert.True(AppAudioPlan.IsAncestor(6, 5, p => cyc.TryGetValue(p, out var x) ? x : 0));
    }

    [Fact]
    public void Mixer_SumsSources_WithSaturation_AfterPrebuffer()
    {
        var mixer = new PcmMixer();
        mixer.AddSource(1);
        mixer.AddSource(2);
        var frame = new short[PcmMixer.FrameSamples];
        // 只写了 20 ms：还在预缓冲，不出声
        mixer.Write(1, Enumerable.Repeat((short)3000, PcmMixer.FrameSamples).ToArray());
        Assert.False(mixer.ReadFrame(frame));
        mixer.Write(1, Enumerable.Repeat((short)3000, PcmMixer.FrameSamples).ToArray());
        mixer.Write(2, Enumerable.Repeat((short)30000, PcmMixer.PrebufferSamples).ToArray());
        Assert.True(mixer.ReadFrame(frame));
        Assert.All(frame, v => Assert.Equal(short.MaxValue, v)); // 3000 + 30000 饱和
        Assert.True(mixer.ReadFrame(frame));
        Assert.False(mixer.ReadFrame(frame)); // 两路都用完
    }

    [Fact]
    public void Mixer_PartialSource_PadsWithSilence_AndBacklogIsBounded()
    {
        var mixer = new PcmMixer();
        mixer.AddSource(1);
        mixer.Write(1, Enumerable.Repeat((short)7, PcmMixer.PrebufferSamples + 10).ToArray());
        var frame = new short[PcmMixer.FrameSamples];
        Assert.True(mixer.ReadFrame(frame));
        Assert.True(mixer.ReadFrame(frame));
        Assert.True(mixer.ReadFrame(frame)); // 只剩 10 个采样：其余补静音
        Assert.Equal(7, frame[9]);
        Assert.Equal(0, frame[10]);

        mixer.Write(1, new short[PcmMixer.MaxBufferedSamples * 3]);
        int frames = 0;
        while (mixer.ReadFrame(frame)) frames++;
        Assert.Equal(PcmMixer.MaxBufferedSamples / PcmMixer.FrameSamples, frames); // 积压最多 200 ms

        mixer.RemoveSource(1);
        Assert.Equal(0, mixer.SourceCount);
    }

    [Fact]
    public void Mixer_ContinuousStream_DoesNotResetPrimedWhenExactlyDrained()
    {
        var mixer = new PcmMixer();
        mixer.AddSource(1);
        var frame = new short[PcmMixer.FrameSamples];
        mixer.Write(1, Enumerable.Repeat((short)100, PcmMixer.PrebufferSamples).ToArray());
        Assert.True(mixer.ReadFrame(frame));
        Assert.True(mixer.ReadFrame(frame)); // 恰好读空（Count == 0），但不应立刻取消 Primed

        // 紧接着到达 1 帧（20 ms）：应直接播出，而不是重新空等 40 ms 预缓冲
        mixer.Write(1, Enumerable.Repeat((short)200, PcmMixer.FrameSamples).ToArray());
        Assert.True(mixer.ReadFrame(frame));
        Assert.Equal(200, frame[0]);

        // 真正停播：读空后下一帧返回 false 并重置 Primed
        Assert.False(mixer.ReadFrame(frame));
        mixer.Write(1, Enumerable.Repeat((short)300, PcmMixer.FrameSamples).ToArray());
        Assert.False(mixer.ReadFrame(frame)); // 已重置，需要重新攒够预缓冲
    }

    [Fact]
    public void AudioPlayoutRing_DeviceStillPlaying_DoesNotRebufferBetweenPackets()
    {
        var ring = new AudioPlayoutRing();
        var frame = new short[AudioPlayoutRing.FrameSamples];
        for (int i = 0; i < 3; i++) ring.Enqueue(frame);
        for (int i = 0; i < 3; i++) Assert.True(ring.TryDequeue(frame, out _));
        for (int i = 0; i < 500; i++)
        {
            for (uint padding = 1920; padding > 960; padding -= 240)
                Assert.False(ring.TryDequeue(frame, out _, padding));
            ring.Enqueue(frame);
            Assert.True(ring.TryDequeue(frame, out _, 960));
        }
        for (int i = 0; i < AudioPlayoutRing.UnderrunGraceReads; i++)
            Assert.False(ring.TryDequeue(frame, out _, 0));
        Assert.False(ring.IsPrimed);
    }

    [Fact]
    public void AudioPlayoutRing_BurstKeepsNewestFramesAndAccountsForDevicePadding()
    {
        var ring = new AudioPlayoutRing();
        var frame = new short[AudioPlayoutRing.FrameSamples];
        for (short i = 1; i <= 5; i++)
        {
            frame[0] = i;
            ring.Enqueue(frame);
        }
        ring.TrimBacklog(0);
        Assert.Equal(5, ring.Count);
        ring.TrimBacklog(960);
        Assert.Equal(2, ring.Count);
        Assert.True(ring.TryDequeue(frame, out _));
        Assert.Equal(4, frame[0]);
        Assert.True(ring.TryDequeue(frame, out _));
        Assert.Equal(5, frame[0]);
    }

    [Fact]
    public void AudioPlayoutRing_Prebuffers_HandlesGraceAndOverflow()
    {
        var ring = new AudioPlayoutRing();
        var dst = new short[AudioPlayoutRing.FrameSamples];
        var one = new short[AudioPlayoutRing.FrameSamples];

        // 少于 PrebufferFrames（3 帧）不出声
        for (int i = 1; i < AudioPlayoutRing.PrebufferFrames; i++)
        {
            Array.Fill(one, (short)i);
            ring.Enqueue(one);
            Assert.False(ring.IsPrimed);
            Assert.False(ring.TryDequeue(dst, out _));
        }

        // 攒够 PrebufferFrames 后开始按顺序输出
        Array.Fill(one, (short)AudioPlayoutRing.PrebufferFrames);
        ring.Enqueue(one);
        Assert.True(ring.IsPrimed);
        for (int i = 1; i <= AudioPlayoutRing.PrebufferFrames; i++)
        {
            Assert.True(ring.TryDequeue(dst, out int count));
            Assert.Equal(AudioPlayoutRing.FrameSamples, count);
            Assert.Equal(i, dst[0]);
        }

        // 偶发一次读空仍在宽限期内（不重置 Primed），新帧到了直接播
        Assert.False(ring.TryDequeue(dst, out _));
        Assert.True(ring.IsPrimed);
        Array.Fill(one, (short)42);
        ring.Enqueue(one);
        Assert.True(ring.TryDequeue(dst, out _));
        Assert.Equal(42, dst[0]);

        // 连续读空达到 UnderrunGraceReads 后重置 Primed
        for (int i = 0; i < AudioPlayoutRing.UnderrunGraceReads; i++) Assert.False(ring.TryDequeue(dst, out _));
        Assert.False(ring.IsPrimed);

        // 积压超过 MaxQueuedFrames 时丢弃最旧帧回落到 TargetFrames，保留最新帧
        for (short i = 1; i <= AudioPlayoutRing.MaxQueuedFrames + 5; i++)
        {
            Array.Fill(one, i);
            ring.Enqueue(one);
        }
        Assert.InRange(ring.Count, AudioPlayoutRing.TargetFrames, AudioPlayoutRing.MaxQueuedFrames);
        short last = 0;
        while (ring.TryDequeue(dst, out _)) last = dst[0];
        Assert.Equal((short)(AudioPlayoutRing.MaxQueuedFrames + 5), last);

        ring.Clear();
        Assert.Equal(0, ring.Count);
        Assert.False(ring.IsPrimed);
    }

    [Fact]
    public void NextAudioTimestampUs_SmoothsCoarseClock_AndResyncsAfterSilence()
    {
        long last = 0;
        bool hasLast = false;

        // 模拟 15.6 ms 粗糙时钟抖动：连续包必须严格按 20 ms 步进，无锯齿
        long[] coarse = [1_000_000, 1_015_000, 1_031_000, 1_062_000, 1_078_000, 1_093_000];
        long[] pts = coarse.Select(now => ScreenShareServer.NextAudioTimestampUs(now, ref last, ref hasLast)).ToArray();
        for (int i = 1; i < pts.Length; i++)
        {
            Assert.Equal(ScreenShareServer.AudioFrameUs, pts[i] - pts[i - 1]);
        }

        // 静音停顿 500 ms 后恢复：重新对齐到当前时钟
        long afterSilence = ScreenShareServer.NextAudioTimestampUs(1_600_000, ref last, ref hasLast);
        Assert.Equal(1_600_000, afterSilence);
    }

    [Fact]
    public void OpusPcmDecoder_DecodePacketLoss_ProducesFullStereoFrame()
    {
        byte[]? encoded = null;
        var encoder = new OpusPcmEncoder(pkt => encoded = pkt);
        var pcmIn = new short[OpusAudioFormat.FrameSamplesPerChannel * OpusAudioFormat.Channels];
        for (int i = 0; i < pcmIn.Length; i++) pcmIn[i] = (short)(Math.Sin(i * 0.05) * 8000);
        encoder.Write(pcmIn);
        Assert.NotNull(encoded);

        var decoder = new OpusPcmDecoder();
        Assert.Equal(pcmIn.Length, decoder.Decode(encoded!).Length);
        Assert.Equal(pcmIn.Length, decoder.DecodePacketLoss().Length);
    }

    [Fact]
    public void Scope_FromSettings_AndKeyChangesWithTarget()
    {
        var s = new ShareSettings { CaptureSource = "window", TargetWindowId = 123, ExcludedAudioApps = ["oopz"] };
        var window = s.ToAudioScope();
        Assert.Equal(123, window.WindowId);
        Assert.Empty(window.ExcludedApps); // 共享窗口只录该程序，不看不录制列表

        s.CaptureSource = "fullscreen";
        var screen = s.ToAudioScope();
        Assert.Equal(0, screen.WindowId);
        Assert.Equal("x:oopz", screen.Key);
        Assert.Equal(screen.Key, new AudioCaptureScope(0, ["OOPZ.exe", "oopz"]).Key);
        Assert.NotEqual(screen.Key, AudioCaptureScope.Everything.Key);
        Assert.NotEqual(window.Key, new AudioCaptureScope(124, []).Key);
    }

    [Fact]
    public void Settings_ExcludedAppsRoundTrip()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ShareSettings { ExcludedAudioApps = ["oopz", "discord"] });
        Assert.Contains("\"excluded_audio_apps\":[\"oopz\",\"discord\"]", json);
        Assert.Equal(["oopz", "discord"], System.Text.Json.JsonSerializer.Deserialize<ShareSettings>(json)!.ExcludedAudioApps);
        Assert.Empty(System.Text.Json.JsonSerializer.Deserialize<ShareSettings>("{}")!.ExcludedAudioApps);
    }

    [Fact]
    public void Names_Normalize()
    {
        Assert.Equal("oopz", AppAudioNames.Normalize(@"C:\Program Files\Oopz\Oopz.exe"));
        Assert.Equal("game", AppAudioNames.Normalize(" GAME "));
        Assert.Equal("", AppAudioNames.Normalize(null));
    }

    /// <summary>Windows：进程环回能激活并初始化（不需要声卡在播放）；列出声音会话不抛异常。</summary>
    [Fact]
    public void Windows_ProcessLoopback_Activates()
    {
        if (!OperatingSystem.IsWindows() || !AppAudioNative.Supported) return;
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var client = ProcessLoopbackSource.Activate(child.Id);
            Assert.NotNull(client);
            using var source = new ProcessLoopbackSource(child.Id, _ => { });
            Assert.Null(source.Start());
        }
        finally
        {
            try { child.Kill(true); } catch { }
        }
        var sessions = AppAudioNative.ListSessions();
        output.WriteLine("声音会话：" + string.Join(", ", sessions));
        var processes = AppAudioNative.SnapshotProcesses();
        Assert.True(processes.TryGetValue(Environment.ProcessId, out var self));
        Assert.True(processes.ContainsKey(self.Parent) || self.Parent == 0);
        Assert.NotNull(new WindowsAppAudioSupport().ListAudioApps());
        Assert.NotNull(new WindowsScreenSharePlatform().AppAudio);
    }

    /// <summary>Windows：共享窗口用进程环回、共享屏幕有不录制的程序时混音、否则录全部声音。</summary>
    [Fact]
    public void Windows_CapturerByScope()
    {
        if (!OperatingSystem.IsWindows() || !AppAudioNative.Supported) return;
        IScreenSharePlatform platform = new WindowsScreenSharePlatform();
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            Assert.IsType<WasapiLoopbackOpusCapturer>(platform.CreateAudioCapturer(AudioCaptureScope.Everything, _ => { }));
            Assert.IsType<ExcludingAppAudioCapturer>(platform.CreateAudioCapturer(new AudioCaptureScope(0, ["oopz"]), _ => { }));
            // 窗口不存在（取不到进程）：录全部声音
            Assert.IsType<WasapiLoopbackOpusCapturer>(platform.CreateAudioCapturer(new AudioCaptureScope(0x7FFF_FFF0, []), _ => { }));
            using var excluding = platform.CreateAudioCapturer(new AudioCaptureScope(0, ["oopz"]), _ => { })!;
            excluding.Start();
            Thread.Sleep(300);
        }
        finally
        {
            try { child.Kill(true); } catch { }
        }
    }
}
