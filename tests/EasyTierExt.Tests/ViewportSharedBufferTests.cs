using System.Buffers.Binary;
using EasyTierExt.Contracts.Ipc;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>viewport shared_memory 模式的帧文件：写读往返、seqlock 拒绝过期 / 写入中的帧、文件头校验。</summary>
public class ViewportSharedBufferTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"et_vp_{Guid.NewGuid():N}");

    public ViewportSharedBufferTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string NewPath() => Path.Combine(_dir, $"frame_{Guid.NewGuid():N}.bin");

    private static byte[] Pattern(int width, int height, int stride, byte seed)
    {
        var data = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width * 4; x++)
            {
                data[y * stride + x] = (byte)(seed + y * 7 + x);
            }
        }
        return data;
    }

    [Fact]
    public void WriteThenRead_RoundTripsPixels_WithDifferentStrides()
    {
        var path = NewPath();
        using var writer = ViewportSharedBuffer.CreateWriter(path, 64, 32);
        using var reader = ViewportSharedBuffer.OpenReader(path);
        Assert.True(writer.IsWriter);
        Assert.False(reader.IsWriter);
        Assert.Equal(writer.SlotCapacity, reader.SlotCapacity);
        Assert.Equal(0, reader.LatestSeq);

        const int w = 20, h = 10, srcStride = 96; // 源 stride 大于 w*4（带行填充）
        var pixels = Pattern(w, h, srcStride, 3);
        var (slot, seq) = writer.WriteFrame(pixels, w, h, srcStride);
        Assert.Equal(0, slot);
        Assert.Equal(1, seq);
        Assert.Equal(1, reader.LatestSeq);

        Assert.True(reader.TryPeekFrameSize(slot, seq, out int pw, out int ph));
        Assert.Equal((w, h), (pw, ph));

        const int dstStride = w * 4;
        var dest = new byte[dstStride * h];
        Assert.True(reader.TryReadFrame(slot, seq, dest, dstStride, out int rw, out int rh));
        Assert.Equal((w, h), (rw, rh));
        for (int y = 0; y < h; y++)
        {
            Assert.Equal(pixels.AsSpan(y * srcStride, w * 4).ToArray(), dest.AsSpan(y * dstStride, w * 4).ToArray());
        }
    }

    [Fact]
    public void Seqlock_RejectsOverwrittenAndMismatchedFrames()
    {
        var path = NewPath();
        using var writer = ViewportSharedBuffer.CreateWriter(path, 8, 8);
        using var reader = ViewportSharedBuffer.OpenReader(path);
        var dest = new byte[8 * 4 * 8];

        var frames = new List<(int Slot, long Seq)>();
        for (int i = 0; i < ViewportSharedBuffer.SlotCount + 1; i++)
        {
            frames.Add(writer.WriteFrame(Pattern(8, 8, 32, (byte)i), 8, 8, 32));
        }
        // 三个槽位轮转：第 4 帧覆盖了第 1 帧的槽位
        Assert.Equal(frames[0].Slot, frames[^1].Slot);
        Assert.False(reader.TryReadFrame(frames[0].Slot, frames[0].Seq, dest, 32, out _, out _));
        Assert.False(reader.TryPeekFrameSize(frames[0].Slot, frames[0].Seq, out _, out _));
        Assert.True(reader.TryReadFrame(frames[^1].Slot, frames[^1].Seq, dest, 32, out _, out _));
        Assert.Equal(Pattern(8, 8, 32, 3), dest);
        Assert.True(reader.TryReadFrame(frames[1].Slot, frames[1].Seq, dest, 32, out _, out _));

        // 通知里的 seq 与槽位不符、槽位越界、seq 非正都被拒绝
        Assert.False(reader.TryReadFrame(frames[1].Slot, frames[2].Seq, dest, 32, out _, out _));
        Assert.False(reader.TryReadFrame(-1, frames[1].Seq, dest, 32, out _, out _));
        Assert.False(reader.TryReadFrame(ViewportSharedBuffer.SlotCount, frames[1].Seq, dest, 32, out _, out _));
        Assert.False(reader.TryReadFrame(frames[1].Slot, 0, dest, 32, out _, out _));

        // 目标缓冲区过小
        Assert.False(reader.TryReadFrame(frames[1].Slot, frames[1].Seq, new byte[16], 32, out _, out _));
        Assert.False(reader.TryReadFrame(frames[1].Slot, frames[1].Seq, dest, 16, out _, out _));
    }

    [Fact]
    public void Seqlock_RejectsFrameBeingWritten()
    {
        var path = NewPath();
        using var writer = ViewportSharedBuffer.CreateWriter(path, 4, 4);
        using var reader = ViewportSharedBuffer.OpenReader(path);
        var (slot, seq) = writer.WriteFrame(Pattern(4, 4, 16, 1), 4, 4, 16);

        // 模拟写端正在写该槽位：槽位头的 seq 被置为 -1
        long slotHeaderOffset = 32 + slot * 32;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Span<byte> minusOne = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(minusOne, -1);
            fs.Position = slotHeaderOffset;
            fs.Write(minusOne);
            fs.Flush();
        }
        var dest = new byte[4 * 4 * 4];
        Assert.False(reader.TryReadFrame(slot, seq, dest, 16, out _, out _));
        Assert.False(reader.TryPeekFrameSize(slot, seq, out _, out _));

        // 写端写完下一帧后照常可读
        var next = writer.WriteFrame(Pattern(4, 4, 16, 9), 4, 4, 16);
        Assert.True(reader.TryReadFrame(next.Slot, next.Seq, dest, 16, out _, out _));
    }

    [Fact]
    public void Writer_ValidatesGeometry_AndReaderCannotWrite()
    {
        var path = NewPath();
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewportSharedBuffer.CreateWriter(NewPath(), 0, 10));
        using var writer = ViewportSharedBuffer.CreateWriter(path, 4, 4);
        // 槽位容量按 4096 对齐，超出容量的帧被拒绝
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.WriteFrame(new byte[8192 * 4], 8192, 1, 8192 * 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.WriteFrame(new byte[64], 4, 4, 8)); // stride < w*4
        Assert.Throws<ArgumentException>(() => writer.WriteFrame(new byte[10], 4, 4, 16)); // 数据不足

        using var reader = ViewportSharedBuffer.OpenReader(path);
        Assert.Throws<InvalidOperationException>(() => reader.WriteFrame(new byte[64], 4, 4, 16));

        Assert.True(ViewportSharedBuffer.IsGeometryValid(4, 4, 16, 64));
        Assert.False(ViewportSharedBuffer.IsGeometryValid(4, 4, 16, 63));
        Assert.False(ViewportSharedBuffer.IsGeometryValid(0, 4, 16, 64));
    }

    [Fact]
    public void OpenReader_ValidatesHeader()
    {
        // 过小
        var tiny = NewPath();
        File.WriteAllBytes(tiny, new byte[100]);
        Assert.Throws<InvalidDataException>(() => ViewportSharedBuffer.OpenReader(tiny));

        // 先生成一个合法文件，再逐项破坏文件头
        var valid = NewPath();
        using (ViewportSharedBuffer.CreateWriter(valid, 16, 16))
        {
        }
        var good = File.ReadAllBytes(valid);
        using (ViewportSharedBuffer.OpenReader(valid))
        {
        }

        void AssertCorrupt(Action<byte[]> corrupt)
        {
            var bytes = (byte[])good.Clone();
            corrupt(bytes);
            var path = NewPath();
            File.WriteAllBytes(path, bytes);
            Assert.Throws<InvalidDataException>(() => ViewportSharedBuffer.OpenReader(path));
        }

        AssertCorrupt(b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0), 0x12345678));             // magic
        AssertCorrupt(b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 2));                        // version
        AssertCorrupt(b => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), 4));                        // slotCount
        AssertCorrupt(b => BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), 0));                       // capacity 0
        AssertCorrupt(b => BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), ViewportSharedBuffer.MaxSlotCapacity + 1));
        AssertCorrupt(b => BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), (b.Length - ViewportSharedBuffer.HeaderSize) / ViewportSharedBuffer.SlotCount + 4096)); // 文件比声明的容量短

        Assert.Equal(ViewportSharedBuffer.Magic, BinaryPrimitives.ReadUInt32LittleEndian(good));
        Assert.Equal(ViewportSharedBuffer.FormatVersion, BinaryPrimitives.ReadInt32LittleEndian(good.AsSpan(4)));
        Assert.Equal(ViewportSharedBuffer.SlotCount, BinaryPrimitives.ReadInt32LittleEndian(good.AsSpan(8)));
    }

    [Fact]
    public void DefaultDirectory_Exists()
    {
        var dir = ViewportSharedBuffer.GetDefaultDirectory();
        Assert.True(Directory.Exists(dir));
        if (OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"))
        {
            Assert.Equal("/dev/shm", dir);
        }
    }

    [Fact]
    public void Reader_ReturnsFalse_InsteadOfCrashing_WhenFileIsTruncated()
    {
        var path = NewPath();
        (int Slot, long Seq) frame;
        var pixels = Pattern(64, 64, 256, 5);
        using (var writer = ViewportSharedBuffer.CreateWriter(path, 64, 64))
        {
            frame = writer.WriteFrame(pixels, 64, 64, 256);
        }
        using var reader = ViewportSharedBuffer.OpenReader(path);
        Assert.Equal(1, reader.LatestSeq);

        // 行距相同（一次读入）与不同（分块读入再逐行拷贝）两条路径
        var same = new byte[256 * 64];
        Assert.True(reader.TryReadFrame(frame.Slot, frame.Seq, same, 256, out _, out _));
        Assert.Equal(pixels, same);
        var wide = new byte[300 * 64];
        Assert.True(reader.TryReadFrame(frame.Slot, frame.Seq, wide, 300, out _, out _));
        for (int y = 0; y < 64; y++)
        {
            Assert.Equal(pixels.AsSpan(y * 256, 256).ToArray(), wide.AsSpan(y * 300, 256).ToArray());
        }

        // 插件截断了文件：宿主按偏移读取只会读到短数据并丢弃该帧（映射方式会触发 SIGBUS）
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.SetLength(ViewportSharedBuffer.HeaderSize + 100);
        }
        Assert.False(reader.TryReadFrame(frame.Slot, frame.Seq, same, 256, out _, out _));
        Assert.False(reader.TryReadFrame(frame.Slot, frame.Seq, wide, 300, out _, out _));
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.SetLength(0);
        }
        Assert.Equal(0, reader.LatestSeq);
        Assert.False(reader.TryPeekFrameSize(frame.Slot, frame.Seq, out _, out _));
        Assert.False(reader.TryReadFrame(frame.Slot, frame.Seq, same, 256, out _, out _));
    }

    [Fact]
    public void CreateWriter_OnUnix_ReplacesExistingPath_WithoutTruncatingOldFileOrFollowingLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var path = NewPath();
        var pixels = Pattern(64, 64, 256, 9);
        var first = ViewportSharedBuffer.CreateWriter(path, 64, 64);
        var frame = first.WriteFrame(pixels, 64, 64, 256);
        using var reader = ViewportSharedBuffer.OpenReader(path);

        // 同一路径再次创建（更小的尺寸）：旧文件只被解除目录项，宿主手里的旧文件内容不变
        using (var second = ViewportSharedBuffer.CreateWriter(path, 8, 8))
        {
            first.Dispose();
            var dest = new byte[256 * 64];
            Assert.True(reader.TryReadFrame(frame.Slot, frame.Seq, dest, 256, out _, out _));
            Assert.Equal(pixels, dest);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        // 路径是预先放好的符号链接：替换链接本身，不写入链接指向的文件
        var victim = NewPath();
        File.WriteAllText(victim, "victim");
        var link = NewPath();
        File.CreateSymbolicLink(link, victim);
        using (ViewportSharedBuffer.CreateWriter(link, 4, 4))
        {
        }
        Assert.Equal("victim", File.ReadAllText(victim));
        Assert.Null(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public void WriterFile_IsPrivate_OnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var path = NewPath();
        using var writer = ViewportSharedBuffer.CreateWriter(path, 4, 4);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }
}
