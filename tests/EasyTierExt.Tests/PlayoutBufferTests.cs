using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>屏幕共享观看端的直播缓存：按发送端时间戳推迟固定时长、抹平到达抖动、按到达顺序交出。</summary>
public sealed class PlayoutBufferTests
{
    private sealed class Clock
    {
        public long NowUs = 50_000_000;
        public void Advance(long us) => NowUs += us;
    }

    private static (PlayoutBuffer<int> Buffer, List<int> Out, Clock Clock) Create(int delayMs)
    {
        var clock = new Clock();
        var output = new List<int>();
        var buffer = new PlayoutBuffer<int>(output.Add, "test", () => clock.NowUs, startThread: false)
        {
            Delay = TimeSpan.FromMilliseconds(delayMs)
        };
        return (buffer, output, clock);
    }

    [Fact]
    public void ReducingDelay_SkipsStaleAudioButKeepsVideoReferences()
    {
        var (video, frames, clock) = Create(1000);
        using var videoBuffer = video;
        var packets = new List<int>();
        using var audio = new PlayoutBuffer<int>(packets.Add, "audio", () => clock.NowUs, startThread: false)
        {
            Delay = TimeSpan.FromMilliseconds(960),
            MaxLatenessUs = 40_000
        };
        for (int i = 0; i < 50; i++)
        {
            audio.Enqueue(i, i * 20_000);
            video.Enqueue(i, i * 20_000);
            clock.Advance(20_000);
        }
        audio.Delay = video.Delay = TimeSpan.Zero;
        audio.Pump();
        video.Pump();
        Assert.Equal([48, 49], packets);
        Assert.Equal(50, frames.Count);
        audio.Enqueue(50, 1_000_000);
        Assert.Equal([48, 49, 50], packets);
    }

    [Fact]
    public void ZeroDelay_OutputsImmediatelyOnCallingThread()
    {
        var (buffer, output, _) = Create(0);
        buffer.Enqueue(1, 0);
        buffer.Enqueue(2, 33_000);
        Assert.Equal([1, 2], output);
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void Delay_HoldsItemsUntilDue()
    {
        var (buffer, output, clock) = Create(2000);
        buffer.Enqueue(1, 1_000_000);
        Assert.Equal(2_000_000, buffer.Pump());
        clock.Advance(1_999_000);
        buffer.Pump();
        Assert.Empty(output);
        clock.Advance(1_000);
        Assert.Equal(-1, buffer.Pump());
        Assert.Equal([1], output);
    }

    [Fact]
    public void Jitter_IsSmoothedToSenderTiming()
    {
        // 发送端每 100 ms 一帧；第 2、3 帧在网络上被耽搁，与第 4 帧一起到达
        var (buffer, output, clock) = Create(1000);
        buffer.Enqueue(0, 0);
        clock.Advance(300_000);
        buffer.Enqueue(1, 100_000);
        buffer.Enqueue(2, 200_000);
        buffer.Enqueue(3, 300_000);

        // 交出时刻按时间戳间隔：第一帧到达后 1.0 / 1.1 / 1.2 / 1.3 秒
        var times = new List<(int Item, long At)>();
        long start = clock.NowUs - 300_000;
        while (output.Count < 4)
        {
            int before = output.Count;
            long wait = buffer.Pump();
            for (int i = before; i < output.Count; i++) times.Add((output[i], clock.NowUs - start));
            if (wait > 0) clock.Advance(wait);
        }
        Assert.Equal([(0, 1_000_000L), (1, 1_100_000L), (2, 1_200_000L), (3, 1_300_000L)], times);
    }

    [Fact]
    public void EarlierArrival_PullsTheBaseForward_OrderIsPreserved()
    {
        var (buffer, output, clock) = Create(500);
        buffer.Enqueue(1, 0); // 这一帧在路上耽搁了 200 ms
        clock.Advance(100_000);
        buffer.Enqueue(2, 300_000); // 后面的帧反而“提前”：基准随之提前，但仍按到达顺序交出
        clock.Advance(400_000);
        buffer.Pump();
        Assert.Equal([1], output);
        clock.Advance(1_000_000);
        buffer.Pump();
        Assert.Equal([1, 2], output);
    }

    [Fact]
    public void TimestampJump_Resyncs_InsteadOfWaitingForever()
    {
        // 共享端重启编码器，时间戳回到 0：按新时间戳重新对齐，不会把帧压到很久以后
        var (buffer, output, clock) = Create(1000);
        buffer.Enqueue(1, 600_000_000);
        clock.Advance(1_000_000);
        buffer.Pump();
        buffer.Enqueue(2, 0);
        clock.Advance(1_000_000);
        buffer.Pump();
        Assert.Equal([1, 2], output);
    }

    [Fact]
    public void ShorteningTheDelay_ReleasesQueuedItems()
    {
        var (buffer, output, clock) = Create(5000);
        buffer.Enqueue(1, 0);
        buffer.Enqueue(2, 10_000);
        clock.Advance(100_000);
        buffer.Pump();
        Assert.Empty(output);
        buffer.Delay = TimeSpan.Zero;
        buffer.Pump();
        Assert.Equal([1, 2], output);

        // 关闭缓存后队列已空：直接交出
        buffer.Enqueue(3, 20_000);
        Assert.Equal([1, 2, 3], output);
    }

    [Fact]
    public void Clear_DropsQueuedItems_AndResyncs()
    {
        var (buffer, output, clock) = Create(1000);
        buffer.Enqueue(1, 0);
        buffer.Clear();
        Assert.Equal(0, buffer.Count);
        buffer.Enqueue(2, 999_000_000);
        clock.Advance(1_000_000);
        buffer.Pump();
        Assert.Equal([2], output);
    }

    [Fact]
    public void Overflow_ReleasesOldestItems()
    {
        var (buffer, output, _) = Create(5000);
        for (int i = 0; i < PlayoutBuffer<int>.MaxQueued + 5; i++) buffer.Enqueue(i, i);
        buffer.Pump();
        Assert.Equal([0, 1, 2, 3, 4], output);
    }

    [Fact]
    public async Task Thread_OutputsAfterDelay()
    {
        var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var buffer = new PlayoutBuffer<int>(_ => done.TrySetResult(sw.ElapsedMilliseconds), "test") { Delay = TimeSpan.FromMilliseconds(300) };
        buffer.Enqueue(1, 0);
        long at = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(at, 250, 2000);
    }

    [Fact]
    public void Options_AreZeroOneTwoThreeFiveSeconds_DefaultOne()
    {
        Assert.Equal([0, 1, 2, 3, 5], PlayoutBufferSeconds.Options);
        Assert.Equal(1, PlayoutBufferSeconds.Default);
        Assert.Equal(1, PlayoutBufferSeconds.Normalize(4));
        Assert.Equal(0, PlayoutBufferSeconds.Normalize(0));
        Assert.True(PlayoutBufferSeconds.IsValid(0));
        Assert.Equal("缓存 2s", PlayoutBufferSeconds.Label(2));
        Assert.Equal("缓存 0s", PlayoutBufferSeconds.Label(0));
    }

    [Fact]
    public void Settings_OldFileMigratesToOneSecondOnce()
    {
        // 旧设置（2.0.17 及以前，没有迁移标记）：不论保存的是几秒都改为 1 秒
        var old = System.Text.Json.JsonSerializer.Deserialize<ShareSettings>("""{"playout_buffer_seconds":2}""")!;
        Assert.True(old.MigratePlayoutBuffer());
        Assert.Equal(1, old.PlayoutBufferSeconds);
        // 迁移后用户再选 3 秒：保存、读回后保持 3 秒
        old.PlayoutBufferSeconds = 3;
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<ShareSettings>(System.Text.Json.JsonSerializer.Serialize(old))!;
        Assert.False(reloaded.MigratePlayoutBuffer());
        Assert.Equal(3, reloaded.PlayoutBufferSeconds);
    }

    [Fact]
    public void Settings_ViewerBitrateAndMute_ArePersisted()
    {
        // 旧设置没有这两项：沿用共享端码率、声音开启
        var old = System.Text.Json.JsonSerializer.Deserialize<ShareSettings>("""{"playout_buffer_seconds":2}""")!;
        Assert.Equal(-1, old.PreferredViewerBitrate);
        Assert.False(old.ViewerMuted);
        old.ViewerBitrate = 0;
        old.ViewerMuted = true;
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<ShareSettings>(System.Text.Json.JsonSerializer.Serialize(old))!;
        Assert.Equal(0, reloaded.PreferredViewerBitrate);
        Assert.True(reloaded.ViewerMuted);
        // 2.0.26 及更早只有 viewer_bitrate_mbps（0 表示没选过）
        Assert.Equal(8, System.Text.Json.JsonSerializer.Deserialize<ShareSettings>("""{"viewer_bitrate_mbps":8}""")!.PreferredViewerBitrate);
        Assert.Equal(-1, System.Text.Json.JsonSerializer.Deserialize<ShareSettings>("""{"viewer_bitrate_mbps":0}""")!.PreferredViewerBitrate);
        Assert.Equal(30, System.Text.Json.JsonSerializer.Deserialize<ShareSettings>("""{"viewer_bitrate_mbps":8,"viewer_bitrate":30}""")!.PreferredViewerBitrate);
    }

    [Fact]
    public void SharedClock_AlignsAudioAndVideoWithDifferentArrivalLatencies()
    {
        var clock = new Clock { NowUs = 5_000_000 };
        var shared = new PlayoutClock();
        var videoOut = new List<long>();
        var audioOut = new List<long>();
        using var video = new PlayoutBuffer<int>(_ => videoOut.Add(clock.NowUs), "video", () => clock.NowUs, startThread: false, sharedClock: shared)
        {
            Delay = TimeSpan.FromMilliseconds(500)
        };
        using var audio = new PlayoutBuffer<int>(_ => audioOut.Add(clock.NowUs), "audio", () => clock.NowUs, startThread: false, sharedClock: shared)
        {
            Delay = TimeSpan.FromMilliseconds(500)
        };

        // 发送端同一时刻 pts = 1_000_000：音频仅 10ms 到达，视频因编码+分片重组晚 80ms 到达
        clock.NowUs = 5_010_000;
        audio.Enqueue(1, 1_000_000);
        clock.NowUs = 5_090_000;
        video.Enqueue(1, 1_000_000);

        clock.NowUs = 5_509_000;
        audio.Pump();
        video.Pump();
        Assert.Empty(audioOut);
        Assert.Empty(videoOut);

        // 在 5_510_000 时两条流在同一本机时刻同步交出（音画对齐，差值为 0）
        clock.NowUs = 5_510_000;
        audio.Pump();
        video.Pump();
        Assert.Single(audioOut);
        Assert.Single(videoOut);
        Assert.Equal(audioOut[0], videoOut[0]);
    }

    [Fact]
    public void SharedClock_FallsBackIndependently_WhenLegacySharerUsesDifferentVideoEpoch()
    {
        var clock = new Clock { NowUs = 50_000_000 };
        var shared = new PlayoutClock();
        var videoOut = new List<int>();
        var audioOut = new List<int>();
        using var audio = new PlayoutBuffer<int>(audioOut.Add, "audio", () => clock.NowUs, startThread: false, sharedClock: shared)
        {
            Delay = TimeSpan.FromMilliseconds(200)
        };
        using var video = new PlayoutBuffer<int>(videoOut.Add, "video", () => clock.NowUs, startThread: false, sharedClock: shared)
        {
            Delay = TimeSpan.FromMilliseconds(200)
        };

        // 音频用单调时钟（40s），旧版共享端视频从 0 开始（相差 40s > EpochMismatchUs）
        audio.Enqueue(1, 40_000_000);
        video.Enqueue(1, 0);

        clock.NowUs = 50_200_000;
        audio.Pump();
        video.Pump();
        Assert.Equal([1], audioOut);
        Assert.Equal([1], videoOut);
    }
}
