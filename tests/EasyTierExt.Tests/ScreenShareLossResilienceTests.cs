using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 屏幕共享抗丢包（2.0.25）：Reed-Solomon 校验包、观看端用校验包还原分片、按校验包减少重传请求、丢包统计、
/// 每位观众的校验比例、自动码率、音频冗余，以及与旧版本的兼容（不声明 features 的观众不收校验包 / 冗余音频、不影响码率）。
/// </summary>
public class ScreenShareLossResilienceTests
{
    private sealed class Clock
    {
        public long Us;
        public long Now() => Us;
    }

    private static byte[] Frame(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[][] Packets(int length, uint frameId, int seed = 1, VideoCodec codec = VideoCodec.Hevc) =>
        ScreenShareServer.BuildVideoPackets(Frame(length, seed), 1234, codec, frameId);

    private static (uint FrameId, ushort Index, ushort Count, long Pts, byte[] Payload) Data(byte[] packet) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(3, 4)),
            BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(7, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(9, 2)),
            BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(11, 8)),
            packet.AsSpan(19).ToArray());

    /// <summary>把一个 UDP 包交给重组器（数据或校验包，与 ScreenShareClient 相同的解析）。</summary>
    private static void Deliver(FrameAssembler assembler, byte[] packet)
    {
        if (packet[2] == VideoFec.PacketType)
        {
            Assert.True(VideoFec.TryParse(packet, out var h));
            Assert.True(VideoCodecs.TryFromPacketType(h.DataType, out var codec));
            assembler.AddParity(h, packet.AsSpan(VideoFec.HeaderSize).ToArray(), codec);
            return;
        }
        var (id, idx, cnt, pts, payload) = Data(packet);
        assembler.Add(id, idx, cnt, pts, VideoCodec.Hevc, payload);
    }

    // ---------------- Reed-Solomon ----------------

    [Fact]
    public void ReedSolomon_RecoversAnyErasuresUpToParityCount()
    {
        var rng = new Random(7);
        foreach (int k in new[] { 1, 2, 3, 7, 16, 32 })
        {
            for (int trial = 0; trial < 20; trial++)
            {
                int length = (k - 1) * 1160 + 1 + rng.Next(1160);
                var packets = Packets(length, 9, seed: trial);
                Assert.Equal(k, packets.Length);
                int m = 1 + rng.Next(Math.Min(k, 12));
                var parity = VideoFec.BuildParity(packets, 0, k, m, 9, VideoCodecs.HevcPacketType, 1234);
                Assert.Equal(m, parity.Length);
                int symbolLen = parity[0].Length - VideoFec.HeaderSize;

                // 随机丢 e 个数据片与若干校验包，剩下的校验包仍不少于 e
                int e = 1 + rng.Next(m);
                var slices = packets.Select(p => (byte[]?)p.AsSpan(19).ToArray()).ToArray();
                foreach (int i in Enumerable.Range(0, k).OrderBy(_ => rng.Next()).Take(e)) slices[i] = null;
                var symbols = new byte[]?[VideoFec.MaxParityPerGroup];
                var keep = Enumerable.Range(0, m).OrderBy(_ => rng.Next()).Take(e + rng.Next(m - e + 1)).ToHashSet();
                for (int j = 0; j < m; j++) symbols[j] = keep.Contains(j) ? parity[j].AsSpan(VideoFec.HeaderSize).ToArray() : null;

                Assert.Equal(e, VideoFec.TryRecover(slices, 0, k, symbols, symbolLen));
                for (int i = 0; i < k; i++) Assert.Equal(packets[i].AsSpan(19).ToArray(), slices[i]);
            }
        }
    }

    [Fact]
    public void ReedSolomon_DoesNothing_WhenTooManyMissing_OrDataInconsistent()
    {
        var packets = Packets(10 * 1160, 3);
        var parity = VideoFec.BuildParity(packets, 0, 10, 2, 3, VideoCodecs.HevcPacketType, 0);
        int symbolLen = parity[0].Length - VideoFec.HeaderSize;
        var symbols = new byte[]?[VideoFec.MaxParityPerGroup];
        symbols[0] = parity[0].AsSpan(VideoFec.HeaderSize).ToArray();
        symbols[1] = parity[1].AsSpan(VideoFec.HeaderSize).ToArray();

        // 缺 3 片、只有 2 个校验包：不还原、不改动
        var slices = packets.Select(p => (byte[]?)p.AsSpan(19).ToArray()).ToArray();
        slices[1] = slices[4] = slices[8] = null;
        Assert.Equal(0, VideoFec.TryRecover(slices, 0, 10, symbols, symbolLen));
        Assert.Equal(3, slices.Count(s => s is null));

        // 校验包被篡改：还原出的长度 / 补零不对时拒绝（不写回垃圾数据）
        slices[8] = packets[8].AsSpan(19).ToArray();
        var corrupt = (byte[]?[])symbols.Clone();
        corrupt[0] = (byte[])symbols[0]!.Clone();
        corrupt[0]![0] ^= 0xFF;
        corrupt[0]![1] ^= 0xFF;
        Assert.Equal(0, VideoFec.TryRecover(slices, 0, 10, corrupt, symbolLen));
        Assert.Null(slices[1]);
        Assert.Null(slices[4]);
        // 原样的校验包仍可还原
        Assert.Equal(2, VideoFec.TryRecover(slices, 0, 10, symbols, symbolLen));
        Assert.Equal(packets[4].AsSpan(19).ToArray(), slices[4]);
    }

    [Fact]
    public void Parity_FirstRowsDoNotDependOnHowManyAreGenerated()
    {
        var packets = Packets(20 * 1160 - 77, 5);
        var eight = VideoFec.BuildParity(packets, 0, 20, 8, 5, VideoCodecs.HevcPacketType, 99);
        var three = VideoFec.BuildParity(packets, 0, 20, 3, 5, VideoCodecs.HevcPacketType, 99);
        for (int j = 0; j < 3; j++)
        {
            // 头里的 parityCnt 不同，校验符号相同
            Assert.Equal(eight[j].AsSpan(VideoFec.HeaderSize).ToArray(), three[j].AsSpan(VideoFec.HeaderSize).ToArray());
        }
    }

    [Fact]
    public void ParityHeader_RoundTrips_AndRejectsInvalidRanges()
    {
        var packets = Packets(40 * 1160, 2);
        var groups = VideoFec.Groups(packets.Length);
        Assert.Equal([(0, 20), (20, 20)], groups);
        var parity = VideoFec.BuildParity(packets, 20, 20, 3, 77, VideoCodecs.H264PacketType, -5);
        Assert.True(VideoFec.TryParse(parity[2], out var h));
        Assert.Equal(new VideoFec.Header(77, 40, 20, 20, 2, 3, VideoCodecs.H264PacketType, -5, parity[2].Length - VideoFec.HeaderSize), h);

        static byte[] With(byte[] p, int offset, byte value)
        {
            var copy = (byte[])p.Clone();
            copy[offset] = value;
            return copy;
        }
        Assert.False(VideoFec.TryParse(With(parity[0], 11, 0), out _));      // 组大小 0
        Assert.False(VideoFec.TryParse(With(parity[0], 11, 65), out _));     // 组大小超过 64
        Assert.False(VideoFec.TryParse(With(parity[0], 11, 21), out _));     // 组超出整帧
        Assert.False(VideoFec.TryParse(With(parity[0], 12, 3), out _));      // 校验序号 ≥ 校验包数
        Assert.False(VideoFec.TryParse(With(parity[0], 2, 0x03), out _));    // 不是校验包
        Assert.False(VideoFec.TryParse(parity[0].AsSpan(0, VideoFec.HeaderSize + 1), out _));

        // 旧观众不认识 0x05：按视频包类型解析失败，直接忽略
        Assert.False(VideoCodecs.TryFromPacketType(VideoFec.PacketType, out _));
    }

    [Theory]
    [InlineData(0.0, false, 0.0)]
    [InlineData(0.005, false, 0.0)]
    [InlineData(0.0, true, 0.1)]
    [InlineData(0.02, false, 0.1)]
    [InlineData(0.10, false, 0.25)]
    [InlineData(0.40, false, 0.5)]
    [InlineData(double.NaN, false, 0.0)]
    public void FecRatio_FollowsLoss_AndKeyFramesAlwaysProtected(double loss, bool key, double expected) =>
        Assert.Equal(expected, VideoFec.RatioFor(loss, key), 3);

    [Fact]
    public void Groups_AreBalanced_AndParityCountsBounded()
    {
        Assert.Empty(VideoFec.Groups(0));
        Assert.Equal([(0, 1)], VideoFec.Groups(1));
        Assert.Equal([(0, 32)], VideoFec.Groups(32));
        Assert.Equal([(0, 17), (17, 16)], VideoFec.Groups(33));
        var big = VideoFec.Groups(261);
        Assert.Equal(261, big.Sum(g => g.Count));
        Assert.All(big, g => Assert.InRange(g.Count, 29, 32));
        Assert.Equal(0, VideoFec.ParityCount(10, 0));
        Assert.Equal(1, VideoFec.ParityCount(1, 0.1));
        Assert.Equal(1, VideoFec.ParityCount(3, 0.1));
        Assert.Equal(4, VideoFec.ParityCount(32, 0.1));
        Assert.Equal(16, VideoFec.ParityCount(32, 0.9)); // 不超过 50%
    }

    // ---------------- 观看端重组 ----------------

    [Fact]
    public void Assembler_RecoversWithParity_WithoutNack_AndCountsTheLoss()
    {
        var clock = new Clock();
        var assembler = new FrameAssembler(clock.Now);
        var packets = Packets(12 * 1160 - 300, 1);
        var parity = VideoFec.BuildParity(packets, 0, 12, 3, 1, VideoCodecs.HevcPacketType, 1234);
        foreach (var (p, i) in packets.Select((p, i) => (p, i)))
        {
            if (i is 2 or 5 or 11) continue;
            Deliver(assembler, p);
        }
        Assert.False(assembler.TryTake(out _));
        Deliver(assembler, parity[0]);
        Deliver(assembler, parity[2]);
        Assert.False(assembler.TryTake(out _)); // 缺 3 片、才 2 个校验包
        Deliver(assembler, parity[1]);
        Assert.Equal(0, assembler.FecRecoveredSlices);
        Assert.True(assembler.TryTake(out var frame));
        Assert.Equal(Frame(12 * 1160 - 300, 1), frame.Data);
        clock.Us += 1_000_000;
        Assert.Empty(assembler.CollectNacks());
        Assert.Equal(3, assembler.FecRecoveredSlices);
        Assert.Equal(12, assembler.ExpectedSlices);
        Assert.Equal(3, assembler.LostSlices);
        Assert.Equal(0, assembler.NackedSlices);
    }

    [Fact]
    public void Assembler_ParityBeforeData_AndParityOnly_StillWork()
    {
        var assembler = new FrameAssembler(() => 0);
        var packets = Packets(4 * 1160, 1, seed: 4);
        var parity = VideoFec.BuildParity(packets, 0, 4, 2, 1, VideoCodecs.HevcPacketType, 1234);
        // 校验包先到（乱序），帧状态由校验包头建立
        Deliver(assembler, parity[1]);
        Deliver(assembler, parity[0]);
        Deliver(assembler, packets[3]);
        Assert.False(assembler.TryTake(out _));
        Deliver(assembler, packets[0]);
        Assert.True(assembler.TryTake(out var frame));
        Assert.Equal(Frame(4 * 1160, 4), frame.Data);
        Assert.Equal(2, assembler.FecRecoveredSlices);
    }

    [Fact]
    public void Assembler_IgnoresParityThatDoesNotMatchTheFrame()
    {
        var assembler = new FrameAssembler(() => 0);
        var packets = Packets(4 * 1160, 1, seed: 4);
        var other = Packets(6 * 1160, 1, seed: 8); // 同帧号、分片数不同（例如来自另一次编码）
        var badParity = VideoFec.BuildParity(other, 0, 6, 2, 1, VideoCodecs.HevcPacketType, 1234);
        Deliver(assembler, packets[0]);
        Deliver(assembler, packets[1]);
        Deliver(assembler, badParity[0]);
        Deliver(assembler, badParity[1]);
        Assert.False(assembler.TryTake(out _));
        Assert.Equal(0, assembler.FecRecoveredSlices);
        Deliver(assembler, packets[2]);
        Deliver(assembler, packets[3]);
        Assert.True(assembler.TryTake(out var frame));
        Assert.Equal(Frame(4 * 1160, 4), frame.Data);
    }

    [Fact]
    public void Assembler_NacksOnlyWhatParityCannotCover()
    {
        var clock = new Clock();
        var assembler = new FrameAssembler(clock.Now);
        var packets = Packets(10 * 1160, 1, seed: 6);
        var parity = VideoFec.BuildParity(packets, 0, 10, 2, 1, VideoCodecs.HevcPacketType, 1234);
        foreach (var (p, i) in packets.Select((p, i) => (p, i)))
        {
            if (i is 1 or 4 or 6 or 9) continue; // 缺 4 片
            Deliver(assembler, p);
        }
        Deliver(assembler, parity[0]);
        Deliver(assembler, parity[1]);
        clock.Us += assembler.NackDelayUs + 1;
        var nacks = assembler.CollectNacks();
        var nack = Assert.Single(nacks);
        Assert.Equal(2, nack.Slices!.Length); // 2 个校验包可以补 2 片，只请求另外 2 片
        Assert.All(nack.Slices, i => Assert.Contains(i, new[] { 1, 4, 6, 9 }));

        // 补到请求的 2 片后，其余由校验包还原
        foreach (int i in nack.Slices) Deliver(assembler, packets[i]);
        Assert.True(assembler.TryTake(out var frame));
        Assert.Equal(Frame(10 * 1160, 6), frame.Data);
        Assert.Equal(4, assembler.LostSlices); // 第一次请求时缺 4 片
    }

    [Fact]
    public void LossyLink_WithParityAndNack_DeliversEveryFrame()
    {
        var clock = new Clock();
        var delivered = new List<byte[]>();
        var rng = new Random(42);
        var assembler = new FrameAssembler(clock.Now);
        using var pacer = new MediaPacer((p, _) => delivered.Add(p), clock.Now, startThread: false) { BitrateMbps = 20 };
        pacer.AddViewer("v", new IPEndPoint(IPAddress.Loopback, 1));
        pacer.SetViewerFec("v", true);
        pacer.SetViewerLoss("v", 0.10);
        Assert.Equal((0.25, 0.25), pacer.FecRatios("v"));

        var expected = new Dictionary<uint, byte[]>();
        var got = new Dictionary<uint, byte[]>();
        int lostOnWire = 0;
        void Take()
        {
            while (assembler.TryTake(out var frame))
            {
                Assert.False(frame.Lost);
                got[frame.FrameId] = frame.Data!;
            }
        }
        for (uint id = 1; id <= 120; id++)
        {
            int length = id % 30 == 1 ? 120_000 : 4_000 + (int)(id * 37 % 9000);
            var data = Frame(length, (int)id);
            expected[id] = data;
            pacer.SendFrame(id, ScreenShareServer.BuildVideoPackets(data, id * 1000, VideoCodec.Hevc, id), keyFrame: id % 30 == 1);
            for (int step = 0; step < 40; step++)
            {
                clock.Us += 1000;
                pacer.Pump();
                foreach (var p in delivered)
                {
                    if (rng.NextDouble() < 0.10) { lostOnWire++; continue; } // 链路随机丢 10%
                    Deliver(assembler, p);
                }
                delivered.Clear();
                foreach (var (frameId, slices) in assembler.CollectNacks()) pacer.Resend("v", frameId, slices);
                Take();
            }
        }
        for (int step = 0; step < 2000; step++)
        {
            clock.Us += 1000;
            pacer.Pump();
            foreach (var p in delivered)
            {
                if (rng.NextDouble() < 0.10) continue;
                Deliver(assembler, p);
            }
            delivered.Clear();
            foreach (var (frameId, slices) in assembler.CollectNacks()) pacer.Resend("v", frameId, slices);
            Take();
        }
        Assert.Equal(120, got.Count);
        foreach (var (id, data) in expected) Assert.Equal(data, got[id]);
        Assert.True(lostOnWire > 100);
        Assert.True(assembler.FecRecoveredSlices > 0);
        Assert.Equal(0, assembler.LostFrames);
        // 丢包统计接近链路丢包率（校验包丢失不计入分子与分母）
        double loss = (double)assembler.LostSlices / assembler.ExpectedSlices;
        Assert.InRange(loss, 0.05, 0.2);
    }

    // ---------------- 共享端发送 ----------------

    [Fact]
    public void Pacer_SendsParityOnlyToFecViewers_AndKeepsThemOutOfHistory()
    {
        var clock = new Clock();
        var sent = new List<(byte[] P, string Id)>();
        using var pacer = new MediaPacer((p, id, _) => sent.Add((p, id)), clock.Now, startThread: false) { BitrateMbps = 20 };
        pacer.AddViewer("old", new IPEndPoint(IPAddress.Loopback, 1));
        pacer.AddViewer("new", new IPEndPoint(IPAddress.Loopback, 2));
        pacer.SetViewerFec("new", true);
        Assert.Equal((0.0, 0.1), pacer.FecRatios("new"));
        Assert.Equal((0.0, 0.0), pacer.FecRatios("old"));

        var packets = Packets(64 * 1160, 1);
        pacer.SendFrame(1, packets); // 普通帧、丢包率 0：谁都没有校验包
        pacer.SendFrame(2, Packets(64 * 1160, 2, seed: 2), keyFrame: true);
        for (int i = 0; i < 200; i++)
        {
            clock.Us += 1000;
            pacer.Pump();
        }
        Assert.Equal(128, sent.Count(s => s.Id == "old"));
        Assert.DoesNotContain(sent, s => s.Id == "old" && s.P[2] == VideoFec.PacketType);
        var parity = sent.Where(s => s.Id == "new" && s.P[2] == VideoFec.PacketType).Select(s => s.P).ToList();
        Assert.Equal(8, parity.Count); // 关键帧 2 组 × 32 片 × 10% = 2 × 4
        Assert.All(parity, p => Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(3, 4))));

        // 每组数据片后紧跟该组的校验包
        var newOrder = sent.Where(s => s.Id == "new").Select(s => s.P).SkipWhile(p => BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(3, 4)) == 1).ToList();
        Assert.Equal(VideoFec.PacketType, newOrder[32][2]);
        Assert.Equal(VideoFec.PacketType, newOrder[35][2]);
        Assert.NotEqual(VideoFec.PacketType, newOrder[36][2]);

        // 重传只发数据片
        sent.Clear();
        Assert.Equal(64, pacer.Resend("new", 2, null));
        for (int i = 0; i < 100; i++)
        {
            clock.Us += 1000;
            pacer.Pump();
        }
        Assert.Equal(64, sent.Count);
        Assert.DoesNotContain(sent, s => s.P[2] == VideoFec.PacketType);

        // 丢包率高的观众，普通帧也带校验包
        pacer.SetViewerLoss("new", 0.2);
        sent.Clear();
        pacer.SendFrame(3, Packets(10 * 1160, 3, seed: 3));
        for (int i = 0; i < 100; i++)
        {
            clock.Us += 1000;
            pacer.Pump();
        }
        Assert.Equal(VideoFec.ParityCountForTail(10, 0.2, keyFrame: false), sent.Count(s => s.Id == "new" && s.P[2] == VideoFec.PacketType));
        Assert.Equal(10, sent.Count(s => s.Id == "old"));
    }

    // ---------------- 自动码率 ----------------

    [Fact]
    public void Assembler_ReusesOwnedSingleSliceAndPreservesOrderAcrossGap()
    {
        var assembler = new FrameAssembler(() => 0);
        byte[] first = [1, 2];
        assembler.Add(1, 0, 1, 100, VideoCodec.Hevc, first);
        assembler.Add(3, 1, 2, 300, VideoCodec.Hevc, [4]);
        assembler.Add(3, 0, 2, 300, VideoCodec.Hevc, [3]);
        Assert.True(assembler.TryTake(out var frame));
        Assert.Same(first, frame.Data);
        Assert.False(assembler.TryTake(out _));
        assembler.Add(2, 0, 1, 200, VideoCodec.Hevc, [2]);
        Assert.True(assembler.TryTake(out frame));
        Assert.Equal(2u, frame.FrameId);
        Assert.True(assembler.TryTake(out frame));
        Assert.Equal(new byte[] { 3, 4 }, frame.Data);
    }

    [Fact]
    public void BitrateAdapter_RejectsStaleCleanTimeButRespondsToIdleQueuePressure()
    {
        var clock = new Clock();
        var adapter = new BitrateAdapter(VideoBitrates.Auto, clock.Now);
        adapter.Report("v", 1000, 0, 0, 0);
        Assert.False(adapter.Evaluate());
        clock.Us += BitrateAdapter.IncreaseCleanUs;
        adapter.Report("v", 1000, 0, 0, 0);
        Assert.False(adapter.Evaluate());
        adapter.Report("v", 0, 0, 0, 700);
        Assert.False(adapter.Evaluate());
        clock.Us += 1_000_000;
        adapter.Report("v", 0, 0, 0, 700);
        Assert.False(adapter.Evaluate());
        clock.Us += 1_000_000;
        adapter.Report("v", 0, 0, 0, 700);
        Assert.True(adapter.Evaluate());
        Assert.Equal(BitrateAdapter.StepDown(VideoBitrates.AutoStart), adapter.Effective);
    }

    [Fact]
    public void BitrateAdapter_DoesNotReplayLossDuringIdleOrAfterGaps()
    {
        var clock = new Clock();
        var adapter = new BitrateAdapter(VideoBitrates.Auto, clock.Now);
        clock.Us += BitrateAdapter.DecreaseHoldUs;
        adapter.Report("v", 1000, 500, 1, 0);
        for (int i = 0; i < 150; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("v", 2, 0, 0, 0);
            Assert.False(adapter.Evaluate());
        }
        Assert.Equal(VideoBitrates.AutoStart, adapter.Effective);
        for (int i = 0; i < 3; i++)
        {
            clock.Us += BitrateAdapter.StaleUs + 1;
            adapter.Report("v", 1000, 500, 1, 0);
            Assert.False(adapter.Evaluate());
        }
    }

    [Fact]
    public void BitrateAdapter_RequiresFreshLossAndRecoversWithRepairedPackets()
    {
        var clock = new Clock();
        var adapter = new BitrateAdapter(VideoBitrates.Auto, clock.Now);
        clock.Us += BitrateAdapter.DecreaseHoldUs;
        adapter.Report("v", 1000, 500, 0, 0);
        adapter.Report("v", 1000, 0, 0, 0);
        Assert.False(adapter.Evaluate());
        for (int i = 0; i < BitrateAdapter.BadReportsToDecrease; i++) adapter.Report("v", 1000, 200, 2, 0);
        Assert.True(adapter.Evaluate());
        Assert.Equal(BitrateAdapter.StepDown(VideoBitrates.AutoStart), adapter.Effective);

        for (int i = 0; i <= 10; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("v", 1000, 180, 0, 75, fecRecovered: 175);
            adapter.Report("other", 1000, 0, 0, 0);
            Assert.Equal(i == 10, adapter.Evaluate());
        }
        Assert.Equal(VideoBitrates.AutoStart, adapter.Effective);
        Assert.True(adapter.LossOf("v") > 0.15);
    }

    [Fact]
    public void BitrateAdapter_StepsDownOnSustainedCongestion_WithHoldTime()
    {
        var clock = new Clock();
        var adapter = new BitrateAdapter(VideoBitrates.Auto, clock.Now);
        clock.Us += BitrateAdapter.DecreaseHoldUs;

        adapter.Report("a", 1000, 300, 0, 0);
        Assert.False(adapter.Evaluate()); // 只有一次拥塞回报
        clock.Us += 1_000_000;
        adapter.Report("a", 1000, 300, 0, 0);
        Assert.False(adapter.Evaluate()); // 只有两次拥塞回报
        clock.Us += 1_000_000;
        adapter.Report("a", 1000, 300, 0, 0);
        Assert.True(adapter.Evaluate());
        Assert.Equal(4, adapter.Effective); // 5 → 4
        Assert.Equal(99, adapter.Cap);

        // DecreaseHoldUs（12 秒）内不再降
        for (int i = 0; i < 11; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("a", 1000, 300, 0, 0);
            Assert.False(adapter.Evaluate());
        }
        clock.Us += 1_000_000;
        adapter.Report("a", 1000, 300, 0, 0);
        Assert.True(adapter.Evaluate());
        Assert.Equal(3, adapter.Effective); // 阶梯 5 → 4 → 3

        // 积压过大同样算拥塞；最低到 1
        for (int i = 0; i < 90; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("a", 1000, 0, 0, 900);
            adapter.Evaluate();
        }
        Assert.Equal(1, adapter.Effective);
    }

    [Fact]
    public void BitrateAdapter_KeepsBitrate_UnderRandomLossThatFecAndNackRepair()
    {
        var clock = new Clock();
        var adapter = new BitrateAdapter(16, clock.Now);
        for (int i = 0; i < 60; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("a", 1000, 100, 0, 5); // 稳定 10% 随机丢包，没有丢帧、没有积压
            Assert.False(adapter.Evaluate());
        }
        Assert.Equal(16, adapter.Effective);
        Assert.InRange(adapter.LossOf("a"), 0.099, 0.101);
    }

    [Fact]
    public void BitrateAdapter_RecoversAfterCleanPeriod_UpToCap()
    {
        var clock = new Clock();
        var adapter = new BitrateAdapter(VideoBitrates.Auto, clock.Now);
        clock.Us += BitrateAdapter.DecreaseHoldUs;
        for (int i = 0; i < BitrateAdapter.BadReportsToDecrease; i++) adapter.Report("a", 1000, 500, 0, 0);
        Assert.True(adapter.Evaluate());
        Assert.Equal(4, adapter.Effective);

        // 恢复到起步值（5）后继续干净则逐步爬升
        int ups = 0;
        for (int i = 0; i < 50; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("a", 1000, 0, 0, 0);
            if (adapter.Evaluate()) ups++;
        }
        Assert.True(ups >= 1);
        Assert.True(adapter.Effective >= VideoBitrates.AutoStart);
        Assert.Equal(1, BitrateAdapter.StepDown(1));
        Assert.Equal(1, BitrateAdapter.StepDown(2));
        Assert.Equal(6, BitrateAdapter.StepDown(7)); // 自定义的值不在阶梯上：降到阶梯上低于它的一档
        Assert.Equal(25, BitrateAdapter.StepUp(20));
        Assert.Equal(99, BitrateAdapter.StepUp(99));
    }

    [Fact]
    public void BitrateAdapter_SetCapResets_RemoveRestores_AndIgnoresQuietViewers()
    {
        var clock = new Clock();
        var adapter = new BitrateAdapter(VideoBitrates.Auto, clock.Now);
        clock.Us += BitrateAdapter.DecreaseHoldUs;
        for (int i = 0; i < BitrateAdapter.BadReportsToDecrease; i++) adapter.Report("a", 1000, 400, 3, 0);
        Assert.True(adapter.Evaluate());
        Assert.Equal(4, adapter.Effective);
        Assert.True(adapter.Remove("a"));
        Assert.Equal(VideoBitrates.AutoStart, adapter.Effective);

        // 手动固定码率：即使严重拥塞也严格锁死不降档
        adapter.SetCap(12);
        Assert.False(adapter.Auto);
        Assert.Equal((12, 12), (adapter.Cap, adapter.Effective));
        clock.Us += BitrateAdapter.DecreaseHoldUs;
        adapter.Report("a", 1000, 400, 3, 900);
        adapter.Report("a", 1000, 400, 3, 900);
        Assert.False(adapter.Evaluate());
        Assert.Equal(12, adapter.Effective);

        // 样本太少（画面静止）不更新丢包率；超过 5 秒没回报的观众不参与
        adapter.Report("b", 5, 5, 0, 0);
        Assert.Equal(0, adapter.LossOf("b"));
        clock.Us += BitrateAdapter.StaleUs + 1;
        Assert.False(adapter.Evaluate());
        Assert.False(adapter.Remove("missing"));
    }

    // ---------------- 协议与兼容 ----------------

    [Fact]
    public void Features_AreNegotiated_AndUnknownOnesIgnored()
    {
        Assert.Empty(ScreenShareProtocol.Features.Supported(null));
        Assert.Equal(["fec", "audio_red"], ScreenShareProtocol.Features.Supported(["audio_red", "future", "fec", "fec"]));
        var json = JsonSerializer.Serialize(new ControlMsg { Type = "hello", Features = ["fec"] });
        Assert.Contains("\"features\":[\"fec\"]", json);
        Assert.DoesNotContain("effective_mbps", json);
        Assert.Null(JsonSerializer.Deserialize<ControlMsg>("{\"type\":\"welcome\"}")!.Features);
        var stats = JsonSerializer.Deserialize<ControlMsg>("{\"type\":\"rx_stats\",\"expected\":100,\"lost\":7,\"fec\":5,\"lost_frames\":1,\"rtt_ms\":40}")!;
        Assert.Equal((100L, 7L, 5L, 1L, 40L), (stats.Expected, stats.Lost, stats.FecRecovered, stats.LostFrames, stats.RttMs));
    }

    [Fact]
    public void AudioRed_RoundTrips_AndRejectsMalformedPackets()
    {
        var prev = new byte[] { 1, 2, 3 };
        var cur = new byte[] { 9, 8 };
        var packet = ScreenShareServer.BuildAudioPacket(VideoCodecs.AudioRedPacketType, 7, 5_000_000, cur, prev);
        var parsed = ScreenShareClient.ParseRedAudio(packet)!.Value;
        Assert.Equal(7u, parsed.Seq);
        Assert.Equal(5_000_000, parsed.TimestampUs);
        Assert.Equal(prev, parsed.Previous);
        Assert.Equal(cur, parsed.Current);

        var first = ScreenShareClient.ParseRedAudio(ScreenShareServer.BuildAudioPacket(VideoCodecs.AudioRedPacketType, 1, 0, cur, null))!.Value;
        Assert.Null(first.Previous);
        Assert.Equal(cur, first.Current);

        // 旧格式（0x02）与 2.0.24 完全相同
        var plain = ScreenShareServer.BuildAudioPacket(VideoCodecs.AudioPacketType, 3, 10, cur, prev);
        Assert.Equal(15 + cur.Length, plain.Length);
        Assert.Equal(cur, plain.AsSpan(15).ToArray());

        var truncated = packet.AsSpan(0, 17 + prev.Length).ToArray(); // 没有本包
        Assert.Null(ScreenShareClient.ParseRedAudio(truncated));
        var lying = (byte[])packet.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(15, 2), 60000);
        Assert.Null(ScreenShareClient.ParseRedAudio(lying));
        Assert.Null(ScreenShareClient.ParseRedAudio(plain));
    }

    [Fact]
    public void AutoBitrate_IsShownOnlyWhenLowered()
    {
        Assert.Null(ScreenShareUi.AutoBitrateChip(8, 8));
        Assert.Null(ScreenShareUi.AutoBitrateChip(8, 0));
        var chip = ScreenShareUi.AutoBitrateChip(8, 4)!;
        Assert.Equal("warning", chip.Severity);
        Assert.Contains("4", chip.Text);
        Assert.Equal(VideoBitrates.Label(8), ScreenShareUi.BitrateText(8, 8));
        Assert.Equal(VideoBitrates.Label(8), ScreenShareUi.BitrateText(8, null));
        Assert.StartsWith(VideoBitrates.Label(4), ScreenShareUi.BitrateText(8, 4));
    }

    [Fact]
    public async Task Server_NegotiatesFeatures_AndAdaptsBitrateFromRxStats_WithoutConfusingOldViewers()
    {
        var clock = new Clock();
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0) { AdapterClock = clock.Now };
        server.Start(["127.0.0.1"]);

        await using var modern = await TestViewer.ConnectAsync(server, new
        {
            type = "hello", viewer_name = "new", udp_port = 49998, proto = ScreenShareProtocol.Version, features = new[] { "rx_stats", "fec", "audio_red", "later" }
        });
        using (var welcome = JsonDocument.Parse(await modern.ReadAsync("welcome")))
        {
            Assert.Equal(["fec", "rx_stats", "audio_red"], welcome.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(VideoBitrates.Default, welcome.RootElement.GetProperty("effective_mbps").GetInt32());
        }
        await using var old = await TestViewer.ConnectAsync(server, name: "old");
        using (var welcome = JsonDocument.Parse(await old.ReadAsync("welcome")))
        {
            Assert.False(welcome.RootElement.TryGetProperty("features", out _));
        }

        // 默认即为 Auto（5 Mbps）：旧观众不能靠 rx_stats 影响码率（它没声明支持）
        clock.Us += BitrateAdapter.DecreaseHoldUs + 1;
        for (int i = 0; i < 3; i++) await old.SendAsync(new { type = "rx_stats", expected = 1000, lost = 900, lost_frames = 5 });

        // 新观众持续高丢包：Auto 模式下连续三次拥塞回报后从 5 降一档到 4
        for (int i = 0; i < BitrateAdapter.BadReportsToDecrease; i++)
        {
            await modern.SendAsync(new { type = "rx_stats", expected = 1000, lost = 300, fec = 200, lost_frames = 0, rtt_ms = 30 });
        }
        foreach (var (viewer, expectedSel) in new[] { (modern, 99), (old, 20) })
        {
            using var state = JsonDocument.Parse(await viewer.ReadAsync("bitrate_state"));
            Assert.Equal(expectedSel, state.RootElement.GetProperty("bitrate_mbps").GetInt32());
            Assert.Equal(4, state.RootElement.GetProperty("effective_mbps").GetInt32());
        }
        Assert.Equal((VideoBitrates.Auto, 4), (server.SelectedBitrateMbps, server.BitrateMbps));
        Assert.True(await TestWait.UntilAsync(() => platform.Streamer?.Bitrates.Contains(4) == true, TimeSpan.FromSeconds(5)));

        // 观众离开后恢复到 Auto 起步值（5）
        await modern.DisposeAsync();
        Assert.True(await TestWait.UntilAsync(() => server.BitrateMbps == VideoBitrates.AutoStart, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, server.ActiveViewerCount);
    }

    [Fact]
    public async Task Server_SkipsAppLayerFecAndAudioRed_WhenUnderlayUdpFecIsEnabled()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0)
        {
            IsUnderlayFecEnabled = _ => true
        };
        server.Start(["127.0.0.1"]);

        await using var viewer = await TestViewer.ConnectAsync(server, new
        {
            type = "hello", viewer_name = "v", udp_port = 49997, proto = ScreenShareProtocol.Version,
            features = new[] { "fec", "rx_stats", "audio_red", "bitrate_auto" }
        });
        using (var welcome = JsonDocument.Parse(await viewer.ReadAsync("welcome")))
        {
            var feats = welcome.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.DoesNotContain("fec", feats);
            Assert.DoesNotContain("audio_red", feats);
            Assert.Contains("rx_stats", feats);
            Assert.Contains("bitrate_auto", feats);
        }

        // HostNetworks 辅助判断：按网段与 networkId 识别底层 UDP FEC
        var nets = new[]
        {
            new EasyTierExt.Contracts.Models.HostNetworkStatus { NetworkId = "n1", Running = true, Ipv4 = "10.10.0.1/24", UdpFec = true },
            new EasyTierExt.Contracts.Models.HostNetworkStatus { NetworkId = "n2", Running = true, Ipv4 = "10.20.0.1/24", UdpFec = false },
            new EasyTierExt.Contracts.Models.HostNetworkStatus { NetworkId = "n3", Running = false, Ipv4 = "10.30.0.1/24", UdpFec = true }
        };
        Assert.True(EasyTierExt.PluginKit.HostNetworks.HasUdpFec(nets, "n1"));
        Assert.False(EasyTierExt.PluginKit.HostNetworks.HasUdpFec(nets, "n2"));
        Assert.False(EasyTierExt.PluginKit.HostNetworks.HasUdpFec(nets, "n3"));
        Assert.True(EasyTierExt.PluginKit.HostNetworks.HasUdpFecForAddress(nets, IPAddress.Parse("10.10.0.42")));
        Assert.False(EasyTierExt.PluginKit.HostNetworks.HasUdpFecForAddress(nets, IPAddress.Parse("10.20.0.42")));
        Assert.False(EasyTierExt.PluginKit.HostNetworks.HasUdpFecForAddress(nets, IPAddress.Parse("10.30.0.42")));
    }

    // ---------------- 3.0.0：尾部目标 FEC、HARQ 增量补发与单向排队延迟 ----------------

    [Fact]
    public void TailFec_ProtectsSmallGroupsAndHighLossWithWilsonBound()
    {
        // 无丢包时普通帧 0 校验，关键帧保持最低 10% 保底
        Assert.Equal(0, VideoFec.ParityCountForTail(16, 0, keyFrame: false));
        Assert.Equal(VideoFec.ParityCount(16, VideoFec.KeyFrameRatio), VideoFec.ParityCountForTail(16, 0, keyFrame: true));

        // 15% 丢包下小分组（8 片）：线性旧公式只给 3 片，尾部目标法给出更高保护
        int smallTail = VideoFec.ParityCountForTail(8, 0.15, keyFrame: true);
        Assert.True(smallTail >= 4, $"Expected >= 4 parity for 8-slice keyframe at 15% loss, got {smallTail}");

        // 15% 丢包下大分组（32 片）：关键帧目标 0.1% 残余丢包，且不超过 MaxTailRatio (65%)
        int bigKey = VideoFec.ParityCountForTail(32, 0.15, keyFrame: true);
        int bigDelta = VideoFec.ParityCountForTail(32, 0.15, keyFrame: false);
        Assert.InRange(bigKey, 12, 21);
        Assert.True(bigKey >= bigDelta);

        // 样本量少时 Wilson 95% 上界比大样本更保守
        double lowSampleBound = VideoFec.UpperBoundLoss(0.05, samples: 20);
        double highSampleBound = VideoFec.UpperBoundLoss(0.05, samples: 2000);
        Assert.True(lowSampleBound > highSampleBound);
        Assert.True(highSampleBound >= 0.05);
    }

    [Fact]
    public void Harq_GeneratesFreshCauchyParityOnRepeatedNack_AndRecoversFrame()
    {
        var clock = new Clock();
        var sent = new List<byte[]>();
        using var pacer = new MediaPacer((p, _) => sent.Add(p), clock.Now, startThread: false) { BitrateMbps = 20 };
        pacer.AddViewer("v", new IPEndPoint(IPAddress.Loopback, 1));
        pacer.SetViewerFec("v", true);
        pacer.SetViewerLoss("v", 0.05); // 5% 丢包：首次 NACK 不触发 HARQ，二次 NACK 触发增量校验包

        var packets = Packets(10 * 1160 - 50, 7, seed: 13);
        pacer.SendFrame(7, packets, keyFrame: false);
        for (int i = 0; i < 100; i++) { clock.Us += 1_000; pacer.Pump(); }

        var initialParity = sent.Where(p => p[2] == VideoFec.PacketType).ToList();
        Assert.True(initialParity.Count > 0);
        int initialMaxParityIdx = initialParity.Select(p => (int)p[12]).Max();

        // 模拟观众丢失的片数超过首轮校验包数（首轮 FEC 不足以还原）
        var assembler = new FrameAssembler(clock.Now);
        int dropCount = initialParity.Count + 1;
        for (int i = dropCount; i < packets.Length; i++) Deliver(assembler, packets[i]);
        foreach (var p in initialParity) Deliver(assembler, p);
        Assert.False(assembler.TryTake(out _));

        // 第 1 次 NACK：仅重发数据片，不发 HARQ 增量校验包
        sent.Clear();
        pacer.Resend("v", 7, [0]);
        for (int i = 0; i < 50; i++) { clock.Us += 1_000; pacer.Pump(); }
        Assert.Equal(0, pacer.HarqRepairSent);

        // 第 2 次 NACK：触发 HARQ 增量校验包（序号紧接首轮之后）
        sent.Clear();
        pacer.Resend("v", 7, [0]);
        for (int i = 0; i < 50; i++) { clock.Us += 1_000; pacer.Pump(); }
        Assert.Equal(1, pacer.HarqRepairSent);
        var harqParity = Assert.Single(sent, p => p[2] == VideoFec.PacketType);
        Assert.Equal(initialMaxParityIdx + 1, harqParity[12]);

        // 假设重发的数据片又丢了，但 HARQ 新校验包到达 → 整帧立刻还原！
        Deliver(assembler, harqParity);
        Assert.True(assembler.TryTake(out var frame));
        Assert.Equal(Frame(10 * 1160 - 50, 13), frame.Data);
    }

    [Fact]
    public void QueueDelay_TracksOneWayInflation_AndDrivesBitrateAdapter()
    {
        var clock = new Clock { Us = 1_000_000 };
        var assembler = new FrameAssembler(clock.Now);

        // 两端时钟偏移很大（ptsUs 从 500_000 起），只要延迟稳定，排队延迟保持为 0
        for (uint f = 1; f <= 5; f++)
        {
            long pts = 500_000 + f * 33_000;
            clock.Us = 1_000_000 + f * 33_000;
            assembler.Add(f, 0, 1, pts, VideoCodec.Hevc, [1, 2, 3]);
            Assert.True(assembler.TryTake(out _));
        }
        Assert.InRange(assembler.QueueDelayMs, 0, 1);

        // 模拟缓冲区膨胀：到达时间比 pts 滞后 200ms
        for (uint f = 6; f <= 20; f++)
        {
            long pts = 500_000 + f * 33_000;
            clock.Us = 1_000_000 + f * 33_000 + 200_000;
            assembler.Add(f, 0, 1, pts, VideoCodec.Hevc, [1, 2, 3]);
            Assert.True(assembler.TryTake(out _));
        }
        Assert.True(assembler.QueueDelayMs >= 150, $"Expected QueueDelayMs >= 150, got {assembler.QueueDelayMs}");

        // BitrateAdapter（Auto 模式）：普通公网抖动（如 200ms）不误降；只有持续严重排队延迟（≥ 350ms 且连续 3 次）才降档
        var adapter = new BitrateAdapter(VideoBitrates.Auto, clock.Now);
        clock.Us += BitrateAdapter.DecreaseHoldUs;
        for (int i = 0; i < 5; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("v", expected: 100, lost: 0, lostFrames: 0, backlogMs: 0, fecRecovered: 0, queueDelayMs: 200);
            Assert.False(adapter.Evaluate());
        }
        Assert.Equal(VideoBitrates.AutoStart, adapter.Effective);

        // 静止画面（expected < MinSamples）即使带高排队延迟也不误降
        for (int i = 0; i < 4; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("v", expected: 2, lost: 0, lostFrames: 0, backlogMs: 0, fecRecovered: 0, queueDelayMs: 500);
            Assert.False(adapter.Evaluate());
        }
        Assert.Equal(VideoBitrates.AutoStart, adapter.Effective);

        // 有足够流量且持续 ≥ 350ms 排队延迟，连续 3 次后触发降档
        for (int i = 0; i < BitrateAdapter.BadReportsToDecrease; i++)
        {
            clock.Us += 1_000_000;
            adapter.Report("v", expected: 100, lost: 0, lostFrames: 0, backlogMs: 0, fecRecovered: 0, queueDelayMs: 400);
            Assert.Equal(i == BitrateAdapter.BadReportsToDecrease - 1, adapter.Evaluate());
        }
        Assert.Equal(BitrateAdapter.StepDown(VideoBitrates.AutoStart), adapter.Effective);

        // 画面长时间无新帧后，QueueDelayMs 自动归零，不再残留旧尖峰
        clock.Us += 4_000_000;
        Assert.Equal(0, assembler.QueueDelayMs);
    }
}
