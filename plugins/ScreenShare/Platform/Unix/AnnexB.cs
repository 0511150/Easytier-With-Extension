using ScreenShare.Media;

namespace ScreenShare.Platform.Unix;

/// <summary>一个完整的访问单元（一帧）：H.265 Annex B 字节（含起始码）。</summary>
/// <param name="IsKeyFrame">含 IRAP 图像（NAL 16~21），观看端可以从这里开始解码。</param>
/// <param name="HasParameterSets">含 VPS 或 SPS，与 <see cref="VideoCodecs.ContainsParameterSets(ReadOnlySpan{byte})"/> 一致。</param>
public readonly record struct EncodedAccessUnit(byte[] Data, bool IsKeyFrame, bool HasParameterSets);

/// <summary>H.265 Annex B 码流辅助函数（纯函数）。</summary>
public static class AnnexB
{
    /// <summary>H.265 访问单元分隔符（nal_unit_type 35，pic_type = 2）。</summary>
    public static readonly byte[] AccessUnitDelimiter = [0, 0, 0, 1, 0x46, 0x01, 0x50];

    /// <summary>
    /// 从 <paramref name="from"/> 起查找起始码，返回起始码第一个字节的位置（四字节起始码 00 00 00 01 返回第一个 00），
    /// <paramref name="payloadOffset"/> 为 NAL 头位置；找不到返回 -1。
    /// </summary>
    public static int FindStartCode(ReadOnlySpan<byte> data, int from, out int payloadOffset)
    {
        payloadOffset = -1;
        if (from < 0) from = 0;
        for (int i = from; i + 2 < data.Length; i++)
        {
            if (data[i + 2] > 1)
            {
                // 第三个字节既不是 0 也不是 1：向后跳 3 个字节（常见的快速跳过）
                i += 2;
                continue;
            }
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                payloadOffset = i + 3;
                return i > from && data[i - 1] == 0 ? i - 1 : i;
            }
        }
        return -1;
    }

    /// <summary>H.264 访问单元分隔符（nal_unit_type 9，primary_pic_type = 7：任意片类型）。</summary>
    public static readonly byte[] H264AccessUnitDelimiter = [0, 0, 0, 1, 0x09, 0xF0];

    /// <summary>按格式取访问单元分隔符。</summary>
    public static byte[] AccessUnitDelimiterOf(VideoCodec codec) => codec == VideoCodec.H264 ? H264AccessUnitDelimiter : AccessUnitDelimiter;

    /// <summary>NAL 类型：H.265 为 (header &gt;&gt; 1) &amp; 0x3F（两字节 NAL 头的第一个字节）。</summary>
    public static int NalType(byte header) => NalType(VideoCodec.Hevc, header);

    /// <summary>NAL 类型：H.265 为 (header &gt;&gt; 1) &amp; 0x3F，H.264 为 header &amp; 0x1F。</summary>
    public static int NalType(VideoCodec codec, byte header) => VideoCodecs.NalType(codec, header);

    /// <summary>VCL NAL（图像数据）：H.265 类型 0~31；H.264 类型 1~5。</summary>
    public static bool IsVcl(int type) => IsVcl(VideoCodec.Hevc, type);

    public static bool IsVcl(VideoCodec codec, int type) => codec == VideoCodec.H264 ? type is >= 1 and <= 5 : type <= 31;

    /// <summary>可作为解码起点的图像：H.265 IRAP（BLA / IDR / CRA）类型 16~21；H.264 IDR 类型 5。</summary>
    public static bool IsKeyFrameNal(int type) => IsKeyFrameNal(VideoCodec.Hevc, type);

    public static bool IsKeyFrameNal(VideoCodec codec, int type) => codec == VideoCodec.H264 ? type == 5 : type is >= 16 and <= 21;

    /// <summary>参数集：H.265 VPS(32) / SPS(33) / PPS(34)；H.264 SPS(7) / PPS(8)。</summary>
    public static bool IsParameterSet(int type) => IsParameterSet(VideoCodec.Hevc, type);

    public static bool IsParameterSet(VideoCodec codec, int type) => codec == VideoCodec.H264 ? type is 7 or 8 : type is 32 or 33 or 34;

    /// <summary>“有参数集”的判定类型：H.265 VPS / SPS，H.264 SPS（与 <see cref="VideoCodecs.ContainsParameterSets(VideoCodec, ReadOnlySpan{byte})"/> 一致）。</summary>
    public static bool IsLeadingParameterSet(VideoCodec codec, int type) => codec == VideoCodec.H264 ? type == 7 : type is 32 or 33;

    public static bool IsAccessUnitDelimiter(int type) => IsAccessUnitDelimiter(VideoCodec.Hevc, type);

    public static bool IsAccessUnitDelimiter(VideoCodec codec, int type) => type == (codec == VideoCodec.H264 ? 9 : 35);

    /// <summary>
    /// 该非 VCL NAL 出现时，若当前访问单元已有图像数据，则意味着新访问单元开始
    /// （H.265 7.4.2.4.4：AUD、VPS、SPS、PPS、前缀 SEI、41~44、48~55；H.264 7.4.1.2.3：SEI 6、SPS 7、PPS 8、AUD 9、14~18）。
    /// </summary>
    public static bool StartsNewAccessUnit(int type) => StartsNewAccessUnit(VideoCodec.Hevc, type);

    public static bool StartsNewAccessUnit(VideoCodec codec, int type) => codec == VideoCodec.H264
        ? type is 6 or 7 or 8 or 9 or (>= 14 and <= 18)
        : type is 32 or 33 or 34 or 35 or 39 or (>= 41 and <= 44) or (>= 48 and <= 55);

    /// <summary>
    /// VCL NAL 是否为一幅图像的第一个片。<paramref name="nal"/> 从 NAL 头开始。
    /// H.265：first_slice_segment_in_pic_flag（两字节 NAL 头之后的首位）；
    /// H.264：first_mb_in_slice == 0，即一字节 NAL 头之后的首位为 1（ue(v) 的 0）。
    /// </summary>
    public static bool IsFirstSliceOfPicture(ReadOnlySpan<byte> nal) => IsFirstSliceOfPicture(VideoCodec.Hevc, nal);

    public static bool IsFirstSliceOfPicture(VideoCodec codec, ReadOnlySpan<byte> nal) =>
        codec == VideoCodec.H264 ? nal.Length > 1 && (nal[1] & 0x80) != 0 : nal.Length > 2 && (nal[2] & 0x80) != 0;

    /// <summary>NAL 单元列表（偏移指向起始码，长度含起始码）。</summary>
    public static List<(int Offset, int Length, int HeaderOffset)> SplitNalUnits(ReadOnlySpan<byte> annexB)
    {
        var result = new List<(int, int, int)>();
        int start = FindStartCode(annexB, 0, out int header);
        while (start >= 0)
        {
            int next = FindStartCode(annexB, header, out int nextHeader);
            int end = next >= 0 ? next : annexB.Length;
            if (header < end) result.Add((start, end - start, header));
            start = next;
            header = nextHeader;
        }
        return result;
    }

    /// <summary>去掉访问单元开头的分隔符 NAL（解码端会在每帧后自行补一个，避免出现只有分隔符的空访问单元）。</summary>
    public static ReadOnlySpan<byte> StripLeadingAccessUnitDelimiter(ReadOnlySpan<byte> annexB) =>
        StripLeadingAccessUnitDelimiter(VideoCodec.Hevc, annexB);

    public static ReadOnlySpan<byte> StripLeadingAccessUnitDelimiter(VideoCodec codec, ReadOnlySpan<byte> annexB)
    {
        int start = FindStartCode(annexB, 0, out int header);
        if (start < 0 || header >= annexB.Length || !IsAccessUnitDelimiter(codec, NalType(codec, annexB[header])))
        {
            return annexB;
        }
        int next = FindStartCode(annexB, header, out _);
        return next >= 0 ? annexB[next..] : ReadOnlySpan<byte>.Empty;
    }

    /// <summary>
    /// 关键帧缺少参数集时在前面补上 <paramref name="cachedParameterSets"/>（个别编码器只在码流开头输出参数集，
    /// 观看端必须能从任意关键帧开始解码）。不需要补时原样返回。
    /// </summary>
    public static EncodedAccessUnit EnsureParameterSets(EncodedAccessUnit unit, byte[]? cachedParameterSets)
    {
        if (!unit.IsKeyFrame || unit.HasParameterSets || cachedParameterSets is not { Length: > 0 })
        {
            return unit;
        }
        var merged = new byte[cachedParameterSets.Length + unit.Data.Length];
        Buffer.BlockCopy(cachedParameterSets, 0, merged, 0, cachedParameterSets.Length);
        Buffer.BlockCopy(unit.Data, 0, merged, cachedParameterSets.Length, unit.Data.Length);
        return unit with { Data = merged, HasParameterSets = true };
    }
}

/// <summary>
/// 把 ffmpeg 输出的连续 H.265 Annex B 字节流切分为访问单元（一帧一个）。数据可以在任意位置断开分批送入。
/// 一个访问单元在下一个访问单元的第一个 NAL 到达时才算完整（流结束时调用 <see cref="Flush"/> 取最后一帧）。
/// 同时缓存最近的参数集，供 <see cref="AnnexB.EnsureParameterSets"/> 使用。不是线程安全的。
/// </summary>
public sealed class AnnexBAccessUnitSplitter
{
    private readonly VideoCodec _codec;
    private byte[] _buffer = new byte[256 * 1024];
    private int _length;
    private int _nalStart = -1;
    private int _nalHeader = -1;
    private int _scanFrom;

    private readonly MemoryStream _current = new();
    private bool _currentHasVcl;
    private bool _currentIsKey;
    private bool _currentHasParamSets;

    // 参数集缓存：按类型保存最近一次的 NAL（含四字节起始码）
    private readonly SortedDictionary<int, byte[]> _parameterSets = [];
    private byte[]? _cachedParameterSets;

    public AnnexBAccessUnitSplitter(VideoCodec codec = VideoCodec.Hevc) => _codec = codec;

    public VideoCodec Codec => _codec;

    /// <summary>最近见到的完整参数集（H.265 VPS+SPS+PPS；H.264 SPS+PPS；按类型顺序拼接）；还没有时为 null。</summary>
    public byte[]? CachedParameterSets => _cachedParameterSets;

    /// <summary>送入一段数据，完整的访问单元追加到 <paramref name="output"/>。</summary>
    public void Push(ReadOnlySpan<byte> chunk, List<EncodedAccessUnit> output)
    {
        if (chunk.IsEmpty) return;
        EnsureCapacity(_length + chunk.Length);
        chunk.CopyTo(_buffer.AsSpan(_length));
        _length += chunk.Length;

        while (true)
        {
            var data = _buffer.AsSpan(0, _length);
            if (_nalStart < 0)
            {
                int first = AnnexB.FindStartCode(data, 0, out int header);
                if (first < 0)
                {
                    // 还没有起始码：只保留最后 3 个字节（可能是被截断的起始码）
                    int keep = Math.Min(3, _length);
                    Buffer.BlockCopy(_buffer, _length - keep, _buffer, 0, keep);
                    _length = keep;
                    return;
                }
                _nalStart = first;
                _nalHeader = header;
                _scanFrom = header;
            }

            int next = AnnexB.FindStartCode(data, _scanFrom, out int nextHeader);
            if (next < 0)
            {
                _scanFrom = Math.Max(_nalHeader, _length - 3);
                break;
            }

            if (next > _nalHeader)
            {
                ProcessNal(data[_nalStart..next], _nalHeader - _nalStart, output);
            }
            _nalStart = next;
            _nalHeader = nextHeader;
            _scanFrom = nextHeader;
        }

        Compact();
    }

    /// <summary>流结束：把缓冲中最后一个 NAL 视为完整，剩余的访问单元追加到 <paramref name="output"/>（没有图像数据的部分丢弃）。</summary>
    public void Flush(List<EncodedAccessUnit> output)
    {
        if (_nalStart >= 0 && _length > _nalHeader)
        {
            ProcessNal(_buffer.AsSpan(_nalStart, _length - _nalStart), _nalHeader - _nalStart, output);
        }
        _length = 0;
        _nalStart = -1;
        _nalHeader = -1;
        _scanFrom = 0;
        var last = TakeCurrent();
        if (last is not null) output.Add(last.Value);
    }

    /// <summary>
    /// 输入暂停时（编码器一次写出一整帧之后一段时间没有新数据）把缓冲中的图像当作完整的一帧交出：
    /// 缓冲里最后一个 NAL 是图像数据（VCL）或当前访问单元已有图像数据时，结束并输出它，返回 true；
    /// 只有参数集等非图像数据时保持不动（等后续数据），返回 false。之后送入的数据从新的访问单元开始。
    /// 用于画面静止时采集设备不再出帧的情况（否则最后一帧要等下一帧到达才能送出）。
    /// </summary>
    public bool TryCompletePicture(List<EncodedAccessUnit> output)
    {
        bool pendingVcl = _nalStart >= 0 && _nalHeader < _length && AnnexB.IsVcl(_codec, AnnexB.NalType(_codec, _buffer[_nalHeader]));
        if (!pendingVcl && !_currentHasVcl) return false;
        if (_nalStart >= 0 && _nalHeader < _length && pendingVcl)
        {
            ProcessNal(_buffer.AsSpan(_nalStart, _length - _nalStart), _nalHeader - _nalStart, output);
            _length = 0;
            _nalStart = -1;
            _nalHeader = -1;
            _scanFrom = 0;
        }
        var unit = TakeCurrent();
        if (unit is null) return false;
        output.Add(unit.Value);
        return true;
    }

    private void ProcessNal(ReadOnlySpan<byte> nalWithStartCode, int headerOffset, List<EncodedAccessUnit> output)
    {
        // 去掉 NAL 末尾的 trailing_zero_8bits（下一个四字节起始码的前导 0 已经归到下一个 NAL）
        int end = nalWithStartCode.Length;
        while (end > headerOffset + 1 && nalWithStartCode[end - 1] == 0) end--;
        var nal = nalWithStartCode[..end];
        var payload = nal[headerOffset..];
        if (payload.IsEmpty) return;

        int type = AnnexB.NalType(_codec, payload[0]);
        bool vcl = AnnexB.IsVcl(_codec, type);
        bool newUnit = _currentHasVcl && (vcl ? AnnexB.IsFirstSliceOfPicture(_codec, payload) : AnnexB.StartsNewAccessUnit(_codec, type));
        if (newUnit)
        {
            var completed = TakeCurrent();
            if (completed is not null) output.Add(completed.Value);
        }

        if (AnnexB.IsParameterSet(_codec, type))
        {
            CacheParameterSet(type, payload);
            // 与 VideoCodecs.ContainsParameterSets 一致：H.265 看 VPS / SPS，H.264 看 SPS
            if (AnnexB.IsLeadingParameterSet(_codec, type)) _currentHasParamSets = true;
        }
        if (vcl)
        {
            _currentHasVcl = true;
            if (AnnexB.IsKeyFrameNal(_codec, type)) _currentIsKey = true;
        }
        _current.Write(nal);
    }

    private EncodedAccessUnit? TakeCurrent()
    {
        EncodedAccessUnit? unit = null;
        if (_currentHasVcl && _current.Length > 0)
        {
            unit = new EncodedAccessUnit(_current.ToArray(), _currentIsKey, _currentHasParamSets);
        }
        _current.SetLength(0);
        _currentHasVcl = false;
        _currentIsKey = false;
        _currentHasParamSets = false;
        return unit;
    }

    private void CacheParameterSet(int type, ReadOnlySpan<byte> payload)
    {
        var bytes = new byte[payload.Length + 4];
        bytes[3] = 1;
        payload.CopyTo(bytes.AsSpan(4));
        _parameterSets[type] = bytes;

        bool complete = _codec == VideoCodec.H264
            ? _parameterSets.ContainsKey(7) && _parameterSets.ContainsKey(8)
            : _parameterSets.ContainsKey(32) && _parameterSets.ContainsKey(33) && _parameterSets.ContainsKey(34);
        if (complete)
        {
            using var ms = new MemoryStream();
            foreach (var set in _parameterSets.Values) ms.Write(set);
            _cachedParameterSets = ms.ToArray();
        }
    }

    private void Compact()
    {
        if (_nalStart <= 0) return;
        int remaining = _length - _nalStart;
        Buffer.BlockCopy(_buffer, _nalStart, _buffer, 0, remaining);
        _length = remaining;
        _nalHeader -= _nalStart;
        _scanFrom = Math.Max(0, _scanFrom - _nalStart);
        _nalStart = 0;
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _buffer.Length) return;
        int size = _buffer.Length;
        while (size < needed) size *= 2;
        Array.Resize(ref _buffer, size);
    }
}
