using System.Net;
using ScreenShare.Media;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>弱网改进：观看端多帧重组（乱序、重传、判丢）与共享端限速发送 / 重传留存。</summary>
public class ScreenShareWeakNetworkTests
{
    private sealed class Clock
    {
        public long Us;
        public long Now() => Us;
    }

    private static byte[] Slice(uint frame, int index) => [(byte)frame, (byte)index];

    private static List<AssembledFrame> Drain(FrameAssembler a)
    {
        var list = new List<AssembledFrame>();
        while (a.TryTake(out var f)) list.Add(f);
        return list;
    }

    [Fact]
    public void Assembler_ToleratesReordering_AndDeliversInOrder()
    {
        var clock = new Clock();
        var a = new FrameAssembler(clock.Now);
        // 帧 1 的最后一片晚于帧 2 的分片到达（旧实现会直接丢掉帧 1）
        a.Add(1, 0, 2, 100, VideoCodec.Hevc, Slice(1, 0));
        a.Add(2, 0, 1, 200, VideoCodec.Hevc, Slice(2, 0));
        Assert.Empty(Drain(a));
        a.Add(1, 1, 2, 100, VideoCodec.Hevc, Slice(1, 1));
        var frames = Drain(a);
        Assert.Equal([1u, 2u], frames.Select(f => f.FrameId));
        Assert.Equal([1, 0, 1, 1], frames[0].Data);
        Assert.Equal(100, frames[0].PtsUs);
        Assert.All(frames, f => Assert.False(f.Lost));

        // 迟到的重复分片忽略
        a.Add(1, 0, 2, 100, VideoCodec.Hevc, Slice(1, 0));
        Assert.Empty(Drain(a));
        Assert.Equal(0, a.PendingCount);
    }

    [Fact]
    public void Assembler_NacksMissingSlices_AndWholeMissingFrames()
    {
        var clock = new Clock();
        var a = new FrameAssembler(clock.Now) { NackDelayUs = 15_000, NackIntervalUs = 60_000, MaxNacks = 2, GiveUpUs = 1_000_000 };
        a.Add(5, 0, 3, 0, VideoCodec.H264, Slice(5, 0));
        a.Add(5, 2, 3, 0, VideoCodec.H264, Slice(5, 2));
        a.Add(7, 0, 1, 0, VideoCodec.H264, Slice(7, 0)); // 帧 6 整帧没到
        Assert.Empty(a.CollectNacks()); // 还没等够

        clock.Us += 16_000;
        var nacks = a.CollectNacks();
        Assert.Equal(2, nacks.Count);
        Assert.Equal(5u, nacks[0].FrameId);
        Assert.Equal([1], nacks[0].Slices!);
        Assert.Equal(6u, nacks[1].FrameId);
        Assert.Null(nacks[1].Slices);

        clock.Us += 30_000;
        Assert.Empty(a.CollectNacks()); // 重试间隔未到

        // 重传补齐帧 5，帧 6 重传整帧
        a.Add(5, 1, 3, 0, VideoCodec.H264, Slice(5, 1));
        a.Add(6, 0, 1, 0, VideoCodec.H264, Slice(6, 0));
        Assert.Equal([5u, 6u, 7u], Drain(a).Select(f => f.FrameId));
    }

    [Fact]
    public void Assembler_GivesUpAfterRetriesOrTimeout()
    {
        var clock = new Clock();
        var a = new FrameAssembler(clock.Now) { NackDelayUs = 10_000, NackIntervalUs = 20_000, MaxNacks = 2, GiveUpUs = 500_000 };
        a.Add(1, 0, 2, 0, VideoCodec.Hevc, Slice(1, 0));
        a.Add(2, 0, 1, 0, VideoCodec.Hevc, Slice(2, 0));
        clock.Us += 11_000;
        Assert.Single(a.CollectNacks());
        clock.Us += 21_000;
        Assert.Single(a.CollectNacks());
        clock.Us += 21_000;
        Assert.Empty(a.CollectNacks()); // 重试次数用完
        Assert.Empty(Drain(a)); // 最后一次请求的补发可能还在路上：再等两倍间隔
        clock.Us += 20_000;
        var frames = Drain(a);
        Assert.Equal(2, frames.Count);
        Assert.True(frames[0].Lost);
        Assert.False(frames[1].Lost);
        Assert.Equal(1, a.LostFrames);

        // 远控时的超时更短：不再等重试用完
        var b = new FrameAssembler(clock.Now) { GiveUpUs = 200_000 };
        b.Add(10, 0, 2, 0, VideoCodec.Hevc, Slice(10, 0));
        clock.Us += 201_000;
        Assert.True(Assert.Single(Drain(b)).Lost);
    }

    [Fact]
    public void Assembler_ResyncsOnLargeJump()
    {
        var a = new FrameAssembler(new Clock().Now);
        a.Add(1, 0, 2, 0, VideoCodec.Hevc, Slice(1, 0));
        a.Add(1 + FrameAssembler.MaxAheadFrames + 5, 0, 1, 0, VideoCodec.Hevc, Slice(9, 0));
        var frames = Drain(a);
        Assert.Equal(2, frames.Count);
        Assert.True(frames[0].Lost);
        Assert.Equal(1 + FrameAssembler.MaxAheadFrames + 5, frames[1].FrameId);
        Assert.Equal(0, a.PendingCount);
    }

    private static byte[][] Packets(int count, int size) =>
        Enumerable.Range(0, count).Select(i => { var p = new byte[size]; p[0] = (byte)i; return p; }).ToArray();

    [Fact]
    public void Pacer_SpreadsBurstsAtPacingRate()
    {
        var clock = new Clock();
        var sent = new List<(byte[] Packet, IPEndPoint To)>();
        using var pacer = new MediaPacer((p, to) => sent.Add((p, to)), clock.Now, startThread: false) { BitrateMbps = 4 };
        Assert.Equal(10, pacer.PacingMbps); // 4 × 2.5
        var viewer = new IPEndPoint(IPAddress.Loopback, 5000);
        pacer.AddViewer("v", viewer);

        // 300 个 1200 字节的分片（约 360 KB 的关键帧）
        pacer.SendFrame(1, Packets(300, 1200));
        pacer.Pump();
        Assert.Empty(sent); // 令牌从 0 开始

        // 10 Mbps = 1250 字节 / ms：每 1ms 约发一片；单次最多攒 20ms（约 21 片）
        clock.Us += 1_000;
        pacer.Pump();
        Assert.Single(sent);
        clock.Us += 100_000;
        pacer.Pump();
        Assert.InRange(sent.Count, 20, 23);
        // 全部发完约需 288ms
        for (int i = 0; i < 400 && pacer.QueuedBytes("v") > 0; i++)
        {
            clock.Us += 1_000;
            pacer.Pump();
        }
        Assert.Equal(300, sent.Count);
        Assert.All(sent, s => Assert.Equal(viewer, s.To));
        Assert.Equal(Enumerable.Range(0, 300).Select(i => (byte)i), sent.Select(s => s.Packet[0]));
    }

    [Fact]
    public void Pacer_ResendsFromHistory_AheadOfNewData_ToRequesterOnly()
    {
        var clock = new Clock();
        var sent = new List<(byte[] Packet, IPEndPoint To)>();
        using var pacer = new MediaPacer((p, to) => sent.Add((p, to)), clock.Now, startThread: false) { BitrateMbps = 20 };
        var a = new IPEndPoint(IPAddress.Loopback, 1);
        var b = new IPEndPoint(IPAddress.Loopback, 2);
        pacer.AddViewer("a", a);
        pacer.AddViewer("b", b);
        var frame1 = Packets(3, 100);
        pacer.SendFrame(1, frame1);
        clock.Us += 100_000;
        pacer.Pump();
        sent.Clear();

        pacer.SendFrame(2, Packets(3, 100));
        Assert.Equal(1, pacer.Resend("a", 1, [2, 2, 9, -1]));
        Assert.Equal(3, pacer.Resend("b", 1, null));
        Assert.Equal(0, pacer.Resend("a", 99, null)); // 不在留存里
        clock.Us += 100_000;
        pacer.Pump();

        var toA = sent.Where(s => s.To.Equals(a)).Select(s => s.Packet).ToList();
        Assert.Same(frame1[2], toA[0]); // 重传插在新帧前面
        Assert.Equal(4, toA.Count);
        Assert.Equal(6, sent.Count(s => s.To.Equals(b)));
        Assert.Equal(4, pacer.Retransmitted);
    }

    [Fact]
    public void Pacer_DropsOldestWhenBacklogTooLarge_AndForgetsOldHistory()
    {
        var clock = new Clock();
        using var pacer = new MediaPacer((_, _) => { }, clock.Now, startThread: false) { BitrateMbps = 1 };
        pacer.AddViewer("v", new IPEndPoint(IPAddress.Loopback, 1));
        for (uint f = 1; f <= MediaPacer.HistoryFrames + 10; f++)
        {
            pacer.SendFrame(f, Packets(80, 1200));
        }
        Assert.True(pacer.QueuedBytes("v") <= MediaPacer.MaxQueueBytes);
        Assert.True(pacer.Dropped > 0);
        Assert.Equal(0, pacer.Resend("v", 1, null)); // 最早的帧已不在留存里
        Assert.Equal(80, pacer.Resend("v", MediaPacer.HistoryFrames + 10, null));
    }

    [Fact]
    public void Assembler_SpacesNacksByMeasuredRtt_AndWaitsForGiveUp()
    {
        // 中继链路往返 150ms：旧实现 60ms 一次、5 次约 0.3 秒用完就判丢；现在按往返时间拉开间隔，等满 GiveUpUs
        var clock = new Clock();
        var a = new FrameAssembler(clock.Now) { GiveUpUs = 750_000 };
        a.Add(1, 0, 2, 0, VideoCodec.H264, Slice(1, 0));
        clock.Us += 16_000;
        Assert.Single(a.CollectNacks());
        clock.Us += 150_000; // 重传在 150ms 后到达
        a.Add(1, 1, 2, 0, VideoCodec.H264, Slice(1, 1));
        Assert.Equal(150_000, a.SmoothedRttUs);
        Assert.Equal(245_000, a.EffectiveNackIntervalUs);
        Assert.False(Assert.Single(Drain(a)).Lost);

        // 帧 2 缺一片，前两次重传都丢了，第三次在约 0.55 秒时补到：仍交出完整帧
        a.Add(2, 0, 2, 0, VideoCodec.H264, Slice(2, 0));
        int nacks = 0;
        for (int t = 0; t < 550; t += 10)
        {
            clock.Us += 10_000;
            nacks += a.CollectNacks().Count;
            Assert.Empty(Drain(a));
        }
        Assert.InRange(nacks, 2, 3); // 不会每 60ms 请求一次
        a.Add(2, 1, 2, 0, VideoCodec.H264, Slice(2, 1));
        Assert.False(Assert.Single(Drain(a)).Lost);

        // 一直补不到：等满 GiveUpUs 才判丢
        a.Add(3, 0, 2, 0, VideoCodec.H264, Slice(3, 0));
        clock.Us += 700_000;
        a.CollectNacks();
        Assert.Empty(Drain(a));
        clock.Us += 60_000;
        Assert.True(Assert.Single(Drain(a)).Lost);
    }

    [Theory]
    [InlineData(0, 600_000)]
    [InlineData(1, 750_000)]
    [InlineData(2, 1_750_000)]
    public void ViewingGiveUp_UsesMostOfTheBuffer(int bufferSeconds, long expectedUs) =>
        Assert.Equal(expectedUs, ScreenShareClient.ViewingGiveUpUsFor(TimeSpan.FromSeconds(bufferSeconds)));

    [Fact]
    public void Pacer_DoesNotQueueTheSameResendTwice()
    {
        var clock = new Clock();
        using var pacer = new MediaPacer((_, _) => { }, clock.Now, startThread: false) { BitrateMbps = 1 };
        pacer.AddViewer("v", new IPEndPoint(IPAddress.Loopback, 1));
        pacer.SendFrame(1, Packets(4, 1200));
        Assert.Equal(2, pacer.Resend("v", 1, [1, 2]));
        Assert.Equal(0, pacer.Resend("v", 1, [1, 2])); // 还在队列里：不重复排入
        Assert.Equal(1, pacer.Resend("v", 1, [1, 3]));
        while (pacer.Pump()) clock.Us += 100_000;
        Assert.Equal(2, pacer.Resend("v", 1, [1, 2])); // 发出去之后可以再次请求
    }

    [Fact]
    public void NackMessage_RoundTrips()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ControlMsg { Type = ScreenShareProtocol.Types.Nack, FrameId = 42, Slices = [1, 3] });
        Assert.Contains("\"type\":\"nack\"", json);
        Assert.Contains("\"frame_id\":42", json);
        Assert.Contains("\"slices\":[1,3]", json);
        var whole = System.Text.Json.JsonSerializer.Deserialize<ControlMsg>("{\"type\":\"nack\",\"frame_id\":7}")!;
        Assert.Equal(7u, whole.FrameId);
        Assert.Null(whole.Slices);
        // 其他消息不带这两个字段
        Assert.DoesNotContain("frame_id", System.Text.Json.JsonSerializer.Serialize(new ControlMsg { Type = ScreenShareProtocol.Types.Pli }));
    }
}
