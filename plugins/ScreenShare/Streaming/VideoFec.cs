using System.Buffers.Binary;

namespace ScreenShare.Streaming;

/// <summary>
/// 视频前向纠错（插件 2.0.25 起，观众 hello 带 <c>features</c> 含 <see cref="ScreenShareProtocol.Features.Fec"/> 时才发送）：
/// 一帧的数据分片按顺序分成若干组（每组不超过 <see cref="SendGroupSize"/> 片），每组生成若干校验包（Cauchy Reed-Solomon，GF(2^8)）。
/// 一组收到的数据片与校验包合计不少于该组数据片数时，缺的数据片可以直接还原，不必等重传。
/// <para>
/// 校验包类型 0x05，头 <see cref="HeaderSize"/> 字节（小端）：'E''T'、0x05、frameId(u32)、sliceCnt(u16，整帧数据片数)、
/// groupStart(u16)、groupSize(u8)、parityIdx(u8)、parityCnt(u8)、数据包类型(u8，0x03 / 0x04)、ptsUs(i64)；
/// 之后是校验符号。每个数据片的符号为“u16 长度 + 数据，补零到组内最长”，校验符号与之等长。旧观众不认识 0x05，直接忽略。
/// </para>
/// 校验包只发给支持的观众，不进重传留存（nack 只重发数据片）。
/// </summary>
public static class VideoFec
{
    public const byte PacketType = 0x05;

    public const int HeaderSize = 23;

    /// <summary>数据包头长度（见 <see cref="ScreenShareServer"/> 的 BuildVideoPackets）。</summary>
    public const int DataHeaderSize = 19;

    /// <summary>发送端每组最多的数据片数。</summary>
    public const int SendGroupSize = 32;

    /// <summary>接收端接受的组大小 / 每组校验包数上限（Cauchy 矩阵的行列编号各占 0~63 与 64~127，互不重叠）。</summary>
    public const int MaxGroupSize = 64;

    public const int MaxParityPerGroup = 64;

    /// <summary>冗余比例上限（校验包数 / 数据片数，用于旧版线性公式）。</summary>
    public const double MaxRatio = 0.5;

    /// <summary>尾部目标自适应 FEC 的冗余比例上限（高丢包 15%~20% 时允许到 65%）。</summary>
    public const double MaxTailRatio = 0.65;

    /// <summary>关键帧的最低冗余：关键帧丢一片就要整帧重传或重新请求关键帧，代价远大于这点带宽。</summary>
    public const double KeyFrameRatio = 0.1;

    /// <summary>丢包率低于它时普通帧不加校验包（只靠重传）。</summary>
    public const double LossThreshold = 0.01;

    /// <summary>尾部目标自适应 FEC 启用普通帧校验的丢包阈值（0.5%）。</summary>
    public const double TailLossThreshold = 0.005;

    /// <summary>关键帧尾部残余丢包率目标（0.1%）。</summary>
    public const double KeyFrameTargetResidual = 0.001;

    /// <summary>普通帧尾部残余丢包率目标（0.5%）。</summary>
    public const double DeltaTargetResidual = 0.005;

    /// <summary>单侧 95% 置信区间 z 值。</summary>
    private const double Z95 = 1.6448536269514722;

    private static readonly double[] LogFact = BuildLogFact(MaxGroupSize + MaxParityPerGroup + 2);

    private static double[] BuildLogFact(int max)
    {
        var table = new double[max + 1];
        for (int i = 2; i <= max; i++) table[i] = table[i - 1] + Math.Log(i);
        return table;
    }

    /// <summary>
    /// 按观众的丢包率（重传、纠错之前的分片丢失比例，0~1）给出冗余比例：丢包率低于 1% 时普通帧为 0；
    /// 否则为丢包率的 2 倍加 5%，介于 10% 与 50% 之间。关键帧至少 <see cref="KeyFrameRatio"/>。
    /// </summary>
    public static double RatioFor(double loss, bool keyFrame)
    {
        double ratio = double.IsNaN(loss) || loss < LossThreshold ? 0 : Math.Clamp(loss * 2 + 0.05, 0.1, MaxRatio);
        return keyFrame ? Math.Max(ratio, KeyFrameRatio) : ratio;
    }

    /// <summary>一组 <paramref name="groupSize"/> 片按 <paramref name="ratio"/> 需要的校验包数（比例大于 0 时至少 1 个）。</summary>
    public static int ParityCount(int groupSize, double ratio)
    {
        if (groupSize <= 0 || !(ratio > 0)) return 0;
        return Math.Clamp((int)Math.Ceiling(groupSize * Math.Min(ratio, MaxRatio)), 1, Math.Min(groupSize, MaxParityPerGroup));
    }

    /// <summary>
    /// 样本较少时用单侧 95% Wilson 置信上界保守估计真实丢包率，避免刚开播或画面刚变化时低估冗余。
    /// </summary>
    public static double UpperBoundLoss(double loss, long samples)
    {
        if (!double.IsFinite(loss) || loss <= 0) return 0;
        double p = Math.Clamp(loss, 0, 0.99);
        if (samples <= 0) return p;
        double n = Math.Min(samples, 2000);
        double z2 = Z95 * Z95;
        double denom = 1.0 + z2 / n;
        double center = p + z2 / (2.0 * n);
        double margin = Z95 * Math.Sqrt((p * (1.0 - p) + z2 / (4.0 * n)) / n);
        return Math.Clamp((center + margin) / denom, p, 0.60);
    }

    /// <summary>
    /// 基于二项分布尾概率的精确校验包数：为一组 <paramref name="groupSize"/> 片求最小校验包数 m，
    /// 使总包数 (k + m) 在丢包率 p 下不可还原的概率 P(Binomial(k + m, p) &gt; m) ≤ 目标残余丢包率。
    /// 小分组（如 3~8 片）在高丢包下不再欠保护，大分组也不浪费冗余。
    /// </summary>
    public static int ParityCountForTail(int groupSize, double loss, bool keyFrame, long samples = 0)
    {
        if (groupSize <= 0) return 0;
        int k = Math.Min(groupSize, MaxGroupSize);
        double raw = double.IsFinite(loss) && loss > 0 ? Math.Clamp(loss, 0, 0.60) : 0;
        int minParity = keyFrame ? ParityCount(k, KeyFrameRatio) : 0;
        if (raw < TailLossThreshold) return minParity;

        double p = samples > 0 ? UpperBoundLoss(raw, samples) : raw;
        double target = keyFrame ? KeyFrameTargetResidual : DeltaTargetResidual;
        int maxM = Math.Clamp((int)Math.Ceiling(k * MaxTailRatio), Math.Max(1, minParity), Math.Min(k, MaxParityPerGroup));
        int startM = Math.Max(1, minParity);
        for (int m = startM; m <= maxM; m++)
        {
            if (BinomialTailExceeds(k + m, p, m) <= target) return m;
        }
        return maxM;
    }

    /// <summary>计算 P(X &gt; m)，其中 X ~ Binomial(n, p)。</summary>
    private static double BinomialTailExceeds(int n, double p, int m)
    {
        if (p <= 0) return 0;
        if (p >= 1) return 1;
        if (m >= n) return 0;
        double logP = Math.Log(p);
        double logQ = Math.Log(1.0 - p);
        double cdf = 0;
        for (int i = 0; i <= m; i++)
        {
            double logProb = LogFact[n] - LogFact[i] - LogFact[n - i] + i * logP + (n - i) * logQ;
            cdf += Math.Exp(logProb);
        }
        return Math.Clamp(1.0 - cdf, 0, 1);
    }

    /// <summary>把 <paramref name="sliceCount"/> 片均匀分组（每组不超过 <see cref="SendGroupSize"/>，相邻组大小最多差 1）。</summary>
    public static List<(int Start, int Count)> Groups(int sliceCount)
    {
        var groups = new List<(int, int)>();
        if (sliceCount <= 0) return groups;
        int n = (sliceCount + SendGroupSize - 1) / SendGroupSize;
        int baseSize = sliceCount / n, extra = sliceCount % n, start = 0;
        for (int g = 0; g < n; g++)
        {
            int size = baseSize + (g < extra ? 1 : 0);
            groups.Add((start, size));
            start += size;
        }
        return groups;
    }

    /// <summary>
    /// 为一组数据包生成前 <paramref name="parityCount"/> 个校验包（数据包为完整 UDP 包，含 19 字节头）。
    /// 同一组取前 m 个与取前 m' 个（m' &lt; m）时前 m' 个完全相同，所以可以按最大需要生成一次、按观众各取前若干个。
    /// </summary>
    public static byte[][] BuildParity(byte[][] dataPackets, int groupStart, int groupSize, int parityCount, uint frameId, byte dataType, long ptsUs)
    {
        if (parityCount <= 0 || groupSize <= 0 || groupSize > MaxGroupSize || parityCount > MaxParityPerGroup ||
            groupStart < 0 || groupStart + groupSize > dataPackets.Length || dataPackets.Length > ushort.MaxValue)
        {
            return [];
        }
        int maxLen = 0;
        for (int i = 0; i < groupSize; i++) maxLen = Math.Max(maxLen, dataPackets[groupStart + i].Length - DataHeaderSize);
        int symbolLen = 2 + maxLen;
        var parity = new byte[parityCount][];
        var symbol = new byte[symbolLen];
        for (int j = 0; j < parityCount; j++)
        {
            var packet = new byte[HeaderSize + symbolLen];
            packet[0] = 0x45;
            packet[1] = 0x54;
            packet[2] = PacketType;
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(3, 4), frameId);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7, 2), (ushort)dataPackets.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9, 2), (ushort)groupStart);
            packet[11] = (byte)groupSize;
            packet[12] = (byte)j;
            packet[13] = (byte)parityCount;
            packet[14] = dataType;
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(15, 8), ptsUs);
            parity[j] = packet;
        }
        for (int i = 0; i < groupSize; i++)
        {
            FillSymbol(dataPackets[groupStart + i].AsSpan(DataHeaderSize), symbol);
            for (int j = 0; j < parityCount; j++)
            {
                Gf.MulAdd(parity[j].AsSpan(HeaderSize), symbol, Coefficient(j, i));
            }
        }
        return parity;
    }

    /// <summary>
    /// 为指定分组按需生成单个增量校验包（序号 <paramref name="parityIndex"/>，用于 HARQ 二次补发）。
    /// Cauchy 矩阵的任意子集均可逆，接收端已有的校验包与新补发的校验包可直接联合解码。
    /// </summary>
    public static byte[]? BuildSingleParity(byte[][] dataPackets, int groupStart, int groupSize, int parityIndex, uint frameId, byte dataType, long ptsUs)
    {
        if (groupSize <= 0 || groupSize > MaxGroupSize || parityIndex < 0 || parityIndex >= MaxParityPerGroup ||
            groupStart < 0 || groupStart + groupSize > dataPackets.Length || dataPackets.Length > ushort.MaxValue)
        {
            return null;
        }
        int maxLen = 0;
        for (int i = 0; i < groupSize; i++) maxLen = Math.Max(maxLen, dataPackets[groupStart + i].Length - DataHeaderSize);
        int symbolLen = 2 + maxLen;
        var packet = new byte[HeaderSize + symbolLen];
        var symbol = new byte[symbolLen];
        packet[0] = 0x45;
        packet[1] = 0x54;
        packet[2] = PacketType;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(3, 4), frameId);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(7, 2), (ushort)dataPackets.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9, 2), (ushort)groupStart);
        packet[11] = (byte)groupSize;
        packet[12] = (byte)parityIndex;
        packet[13] = (byte)(parityIndex + 1);
        packet[14] = dataType;
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(15, 8), ptsUs);
        for (int i = 0; i < groupSize; i++)
        {
            FillSymbol(dataPackets[groupStart + i].AsSpan(DataHeaderSize), symbol);
            Gf.MulAdd(packet.AsSpan(HeaderSize), symbol, Coefficient(parityIndex, i));
        }
        return packet;
    }

    /// <summary>校验包头。</summary>
    public readonly record struct Header(uint FrameId, int SliceCount, int GroupStart, int GroupSize, int ParityIndex, int ParityCount, byte DataType, long PtsUs, int SymbolLength);

    /// <summary>解析校验包头并检查取值范围；不合法时返回 false。</summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out Header header)
    {
        header = default;
        if (packet.Length <= HeaderSize + 2 || packet[0] != 0x45 || packet[1] != 0x54 || packet[2] != PacketType) return false;
        uint frameId = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(3, 4));
        int sliceCount = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(7, 2));
        int groupStart = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(9, 2));
        int groupSize = packet[11], parityIndex = packet[12], parityCount = packet[13];
        if (sliceCount == 0 || groupSize == 0 || groupSize > MaxGroupSize || groupStart + groupSize > sliceCount ||
            parityCount == 0 || parityCount > MaxParityPerGroup || parityIndex >= parityCount)
        {
            return false;
        }
        header = new Header(frameId, sliceCount, groupStart, groupSize, parityIndex, parityCount, packet[14],
            BinaryPrimitives.ReadInt64LittleEndian(packet.Slice(15, 8)), packet.Length - HeaderSize);
        return true;
    }

    /// <summary>
    /// 还原一组里缺的数据片。<paramref name="slices"/> 为整帧的数据片（null 为缺），<paramref name="parity"/> 按校验序号存放校验符号（null 为没收到）。
    /// 缺片数不超过收到的校验包数时还原并写回 <paramref name="slices"/>，返回还原的片数；不能还原（或数据不一致）时返回 0、不改动。
    /// </summary>
    public static int TryRecover(byte[]?[] slices, int groupStart, int groupSize, byte[]?[] parity, int symbolLen)
    {
        if (groupStart < 0 || groupSize <= 0 || groupSize > MaxGroupSize || groupStart + groupSize > slices.Length || symbolLen < 3) return 0;
        var missing = new List<int>();
        for (int i = 0; i < groupSize; i++)
        {
            var s = slices[groupStart + i];
            if (s is null) missing.Add(i);
            else if (s.Length > symbolLen - 2) return 0; // 与校验包不一致（不是同一次编码），不还原
        }
        int e = missing.Count;
        if (e == 0) return 0;
        var rows = new List<int>(e);
        for (int j = 0; j < parity.Length && rows.Count < e; j++)
        {
            if (parity[j] is { } p && p.Length == symbolLen) rows.Add(j);
        }
        if (rows.Count < e) return 0;

        // b_r = P_r − Σ_{已收到的 i} C(r,i)·D_i（GF(2^8) 中减法即异或）
        var b = new byte[e][];
        var symbol = new byte[symbolLen];
        for (int r = 0; r < e; r++) b[r] = (byte[])parity[rows[r]]!.Clone();
        for (int i = 0; i < groupSize; i++)
        {
            if (slices[groupStart + i] is not { } data) continue;
            FillSymbol(data, symbol);
            for (int r = 0; r < e; r++) Gf.MulAdd(b[r], symbol, Coefficient(rows[r], i));
        }

        // 解 A·x = b，A[r][t] = C(rows[r], missing[t])（Cauchy 子矩阵，必可逆）
        var a = new byte[e, e];
        for (int r = 0; r < e; r++)
        {
            for (int t = 0; t < e; t++) a[r, t] = Coefficient(rows[r], missing[t]);
        }
        var inv = Gf.Invert(a, e);
        if (inv is null) return 0;

        var recovered = new byte[e][];
        for (int t = 0; t < e; t++)
        {
            var x = new byte[symbolLen];
            for (int r = 0; r < e; r++) Gf.MulAdd(x, b[r], inv[t, r]);
            int len = BinaryPrimitives.ReadUInt16LittleEndian(x.AsSpan(0, 2));
            if (len == 0 || len > symbolLen - 2) return 0;
            for (int k = 2 + len; k < symbolLen; k++)
            {
                if (x[k] != 0) return 0; // 补零部分不为零：数据不一致
            }
            recovered[t] = x.AsSpan(2, len).ToArray();
        }
        for (int t = 0; t < e; t++) slices[groupStart + missing[t]] = recovered[t];
        return e;
    }

    /// <summary>数据 → 符号（u16 长度 + 数据 + 补零）。</summary>
    private static void FillSymbol(ReadOnlySpan<byte> data, byte[] symbol)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(symbol.AsSpan(0, 2), (ushort)data.Length);
        data.CopyTo(symbol.AsSpan(2));
        symbol.AsSpan(2 + data.Length).Clear();
    }

    /// <summary>Cauchy 系数 1 / (x_j + y_i)，x_j = j（0~63），y_i = 64 + i（64~127）。</summary>
    internal static byte Coefficient(int parityIndex, int dataIndex) => Gf.Inverse((byte)(parityIndex ^ (MaxParityPerGroup + dataIndex)));

    /// <summary>GF(2^8) 运算（本原多项式 x^8 + x^4 + x^3 + x^2 + 1）。</summary>
    internal static class Gf
    {
        private static readonly byte[] Exp = new byte[512];
        private static readonly byte[] Log = new byte[256];
        private static readonly byte[] MulTable = new byte[256 * 256];

        static Gf()
        {
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                Exp[i] = (byte)x;
                Log[x] = (byte)i;
                x <<= 1;
                if ((x & 0x100) != 0) x ^= 0x11D;
            }
            for (int i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
            for (int a = 1; a < 256; a++)
            {
                for (int b = 1; b < 256; b++) MulTable[(a << 8) | b] = Exp[Log[a] + Log[b]];
            }
        }

        public static byte Mul(byte a, byte b) => MulTable[(a << 8) | b];

        public static byte Inverse(byte a) => a == 0 ? throw new DivideByZeroException() : Exp[255 - Log[a]];

        /// <summary>dst[k] ^= c · src[k]（按 dst 与 src 中较短的长度）。</summary>
        public static void MulAdd(Span<byte> dst, ReadOnlySpan<byte> src, byte c)
        {
            if (c == 0) return;
            int n = Math.Min(dst.Length, src.Length);
            if (c == 1)
            {
                for (int k = 0; k < n; k++) dst[k] ^= src[k];
                return;
            }
            var row = MulTable.AsSpan(c << 8, 256);
            for (int k = 0; k < n; k++) dst[k] ^= row[src[k]];
        }

        /// <summary>高斯-约当求逆；奇异时返回 null。</summary>
        public static byte[,]? Invert(byte[,] m, int n)
        {
            var a = (byte[,])m.Clone();
            var inv = new byte[n, n];
            for (int i = 0; i < n; i++) inv[i, i] = 1;
            for (int col = 0; col < n; col++)
            {
                int pivot = -1;
                for (int r = col; r < n; r++)
                {
                    if (a[r, col] != 0) { pivot = r; break; }
                }
                if (pivot < 0) return null;
                if (pivot != col)
                {
                    for (int k = 0; k < n; k++)
                    {
                        (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
                        (inv[col, k], inv[pivot, k]) = (inv[pivot, k], inv[col, k]);
                    }
                }
                byte f = Inverse(a[col, col]);
                for (int k = 0; k < n; k++)
                {
                    a[col, k] = Mul(a[col, k], f);
                    inv[col, k] = Mul(inv[col, k], f);
                }
                for (int r = 0; r < n; r++)
                {
                    if (r == col || a[r, col] == 0) continue;
                    byte g = a[r, col];
                    for (int k = 0; k < n; k++)
                    {
                        a[r, k] ^= Mul(g, a[col, k]);
                        inv[r, k] ^= Mul(g, inv[col, k]);
                    }
                }
            }
            return inv;
        }
    }
}
