using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// H.264 硬件解码探测样本的确定性生成器：Annex B 的 Constrained Baseline 单个 IDR 帧（SPS + PPS + IDR 片），
/// 全部宏块用 I_PCM（原始采样，CAVLC，不需要任何预测 / 变换 / 熵编码表），因此无需 ffmpeg 就能得到一段合法码流。
/// 画面是一幅亮度渐变图（色度恒为 128），采样值都在 16~235 之间。
/// <para>
/// 宽高不是 16 的倍数时，编码尺寸向上取到 16 的倍数，并在 SPS 里用 frame cropping 裁回（宽高必须是偶数，4:2:0 的裁剪单位为 2）。
/// </para>
/// </summary>
public static class H264ProbeSample
{
    /// <summary>Annex B 起始码（四字节）。</summary>
    private static readonly byte[] StartCode = [0, 0, 0, 1];

    /// <summary>
    /// 生成 <paramref name="width"/>×<paramref name="height"/> 的 H.264 Annex B 单帧：
    /// <c>00 00 00 01 67 …(SPS) 00 00 00 01 68 …(PPS) 00 00 00 01 65 …(IDR 片)</c>。同样的输入总是得到同样的字节。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">宽高不是不小于 16 的偶数，或超过 H.264 最大 level 的帧大小。</exception>
    public static byte[] Create(int width, int height)
    {
        if (width < 16 || height < 16 || (width & 1) != 0 || (height & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), Tr("宽高必须是不小于 16 的偶数。", "Width and height must be even numbers of at least 16."));
        }
        int mbWidth = (width + 15) / 16;
        int mbHeight = (height + 15) / 16;
        int mbCount = mbWidth * mbHeight;
        if (mbCount > 36864)
        {
            throw new ArgumentOutOfRangeException(nameof(width), Tr("画面超过 H.264 允许的最大帧大小。", "The picture exceeds the maximum frame size allowed by H.264."));
        }

        using var stream = new MemoryStream(mbCount * 400 + 64);
        WriteNal(stream, 0x67, BuildSps(width, height, mbWidth, mbHeight, LevelFor(mbCount)));
        WriteNal(stream, 0x68, BuildPps());
        WriteNal(stream, 0x65, BuildIdrSlice(width, height, mbWidth, mbHeight));
        return stream.ToArray();
    }

    /// <summary>满足该宏块数的最低 level_idc（MaxFS：1620 → 3.0，3600 → 3.1，8192 → 4.0，22080 → 5.0，36864 → 5.1）。</summary>
    private static int LevelFor(int mbCount) => mbCount switch
    {
        <= 1620 => 30,
        <= 3600 => 31,
        <= 8192 => 40,
        <= 22080 => 50,
        _ => 51
    };

    private static byte[] BuildSps(int width, int height, int mbWidth, int mbHeight, int level)
    {
        var w = new BitWriter();
        w.WriteBits(66, 8); // profile_idc：Baseline
        w.WriteBits(0xC0, 8); // constraint_set0_flag + constraint_set1_flag：Constrained Baseline，其余保留位为 0
        w.WriteBits(level, 8); // level_idc
        w.WriteUe(0); // seq_parameter_set_id
        w.WriteUe(0); // log2_max_frame_num_minus4（frame_num 为 4 位）
        w.WriteUe(2); // pic_order_cnt_type = 2：输出顺序 = 解码顺序，无任何 POC 语法
        w.WriteUe(1); // max_num_ref_frames
        w.WriteBit(false); // gaps_in_frame_num_value_allowed_flag
        w.WriteUe(mbWidth - 1); // pic_width_in_mbs_minus1
        w.WriteUe(mbHeight - 1); // pic_height_in_map_units_minus1
        w.WriteBit(true); // frame_mbs_only_flag
        w.WriteBit(true); // direct_8x8_inference_flag
        int cropRight = (mbWidth * 16 - width) / 2;
        int cropBottom = (mbHeight * 16 - height) / 2;
        bool crop = cropRight > 0 || cropBottom > 0;
        w.WriteBit(crop); // frame_cropping_flag
        if (crop)
        {
            w.WriteUe(0); // frame_crop_left_offset
            w.WriteUe(cropRight); // frame_crop_right_offset（单位 2 像素）
            w.WriteUe(0); // frame_crop_top_offset
            w.WriteUe(cropBottom); // frame_crop_bottom_offset（单位 2 像素）
        }
        w.WriteBit(false); // vui_parameters_present_flag
        w.WriteTrailingBits();
        return w.ToArray();
    }

    private static byte[] BuildPps()
    {
        var w = new BitWriter();
        w.WriteUe(0); // pic_parameter_set_id
        w.WriteUe(0); // seq_parameter_set_id
        w.WriteBit(false); // entropy_coding_mode_flag：CAVLC
        w.WriteBit(false); // bottom_field_pic_order_in_frame_present_flag
        w.WriteUe(0); // num_slice_groups_minus1
        w.WriteUe(0); // num_ref_idx_l0_default_active_minus1
        w.WriteUe(0); // num_ref_idx_l1_default_active_minus1
        w.WriteBit(false); // weighted_pred_flag
        w.WriteBits(0, 2); // weighted_bipred_idc
        w.WriteSe(0); // pic_init_qp_minus26
        w.WriteSe(0); // pic_init_qs_minus26
        w.WriteSe(0); // chroma_qp_index_offset
        w.WriteBit(true); // deblocking_filter_control_present_flag
        w.WriteBit(false); // constrained_intra_pred_flag
        w.WriteBit(false); // redundant_pic_cnt_present_flag
        w.WriteTrailingBits();
        return w.ToArray();
    }

    private static byte[] BuildIdrSlice(int width, int height, int mbWidth, int mbHeight)
    {
        var w = new BitWriter();
        // slice_header
        w.WriteUe(0); // first_mb_in_slice：整幅图像一个片
        w.WriteUe(7); // slice_type = 7：I（整幅图像的所有片都是 I）
        w.WriteUe(0); // pic_parameter_set_id
        w.WriteBits(0, 4); // frame_num（IDR 恒为 0）
        w.WriteUe(0); // idr_pic_id
        w.WriteBit(false); // no_output_of_prior_pics_flag（dec_ref_pic_marking）
        w.WriteBit(false); // long_term_reference_flag
        w.WriteSe(0); // slice_qp_delta
        w.WriteUe(1); // disable_deblocking_filter_idc = 1：关闭去块滤波
        // slice_data：I 片没有 mb_skip_run；每个宏块 mb_type = 25（I_PCM）+ 对齐 + 384 个原始采样
        for (int mbY = 0; mbY < mbHeight; mbY++)
        {
            for (int mbX = 0; mbX < mbWidth; mbX++)
            {
                w.WriteUe(25); // mb_type：I_PCM
                w.AlignWithZeroBits(); // pcm_alignment_zero_bit
                for (int y = 0; y < 16; y++)
                {
                    for (int x = 0; x < 16; x++)
                    {
                        w.WriteByteAligned(LumaAt(mbX * 16 + x, mbY * 16 + y, width, height));
                    }
                }
                for (int i = 0; i < 128; i++)
                {
                    w.WriteByteAligned(128); // Cb 64 个 + Cr 64 个
                }
            }
        }
        w.WriteTrailingBits(); // rbsp_slice_trailing_bits（此时已字节对齐，只写一个 0x80）
        return w.ToArray();
    }

    /// <summary>确定性的亮度渐变（16~235）。</summary>
    private static byte LumaAt(int x, int y, int width, int height)
    {
        int cx = Math.Min(x, width - 1);
        int cy = Math.Min(y, height - 1);
        int span = Math.Max(1, width + height - 2);
        return (byte)(16 + (cx + cy) * 219 / span);
    }

    /// <summary>写入一个 NAL：起始码 + NAL 头 + 加了防竞争字节（emulation prevention）的 RBSP。</summary>
    private static void WriteNal(MemoryStream stream, byte header, byte[] rbsp)
    {
        stream.Write(StartCode);
        stream.WriteByte(header);
        int zeros = 0;
        foreach (byte b in rbsp)
        {
            if (zeros >= 2 && b <= 3)
            {
                stream.WriteByte(3);
                zeros = 0;
            }
            stream.WriteByte(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
    }

    /// <summary>按位写入（高位在前），含 Exp-Golomb 编码。</summary>
    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _current;
        private int _bitCount;

        public void WriteBit(bool bit)
        {
            _current = (_current << 1) | (bit ? 1 : 0);
            if (++_bitCount == 8)
            {
                _bytes.Add((byte)_current);
                _current = 0;
                _bitCount = 0;
            }
        }

        public void WriteBits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) WriteBit(((value >> i) & 1) != 0);
        }

        /// <summary>ue(v)：codeNum + 1 的二进制前面补 (位数 - 1) 个 0。</summary>
        public void WriteUe(int value)
        {
            long v = (long)value + 1;
            int bits = 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)v);
            WriteBits(0, bits - 1);
            for (int i = bits - 1; i >= 0; i--) WriteBit(((v >> i) & 1) != 0);
        }

        /// <summary>se(v)：正数 k → 2k - 1，非正数 -k → 2k。</summary>
        public void WriteSe(int value) => WriteUe(value > 0 ? 2 * value - 1 : -2 * value);

        public void AlignWithZeroBits()
        {
            while (_bitCount != 0) WriteBit(false);
        }

        /// <summary>要求已字节对齐：直接写一个字节。</summary>
        public void WriteByteAligned(byte value)
        {
            if (_bitCount != 0) throw new InvalidOperationException(Tr("未字节对齐。", "Not byte-aligned."));
            _bytes.Add(value);
        }

        /// <summary>rbsp_trailing_bits：一个 1 位，再补 0 到字节边界。</summary>
        public void WriteTrailingBits()
        {
            WriteBit(true);
            AlignWithZeroBits();
        }

        public byte[] ToArray() => [.. _bytes];
    }
}
