using System;
using System.Collections.Generic;
using System.IO;

namespace MacVNC.Turbo;

/// <summary>
/// Patches incoming H.264 Annex-B SPS NAL units (type 7) on the fly to inject
/// VUI bitstream_restriction_flag=1 with max_num_reorder_frames=0.
///
/// Why this is critical for Apple VideoToolbox -> Windows Media Foundation NVDEC:
/// Apple VideoToolbox omits VUI bitstream_restriction_flag in High Profile SPS even when
/// AllowFrameReordering=false. Without max_num_reorder_frames=0, ITU-T H.264 defaults
/// reorder buffering to MaxDpbFrames (up to 16 frames), causing Windows NVDEC to hold
/// 8-16 frames before display — resulting in 1-3 seconds of typing lag on static screens.
/// With max_num_reorder_frames=0, every single frame (including single keystrokes) outputs
/// immediately on Frame #0 with 0-frame buffering delay!
/// </summary>
public static class H264SpsPatcher
{
    public static byte[] PatchAccessUnitZeroReorder(byte[] data, int offset, int length)
    {
        // Ultra-fast check: only IDR keyframes contain SPS (NAL type 7 = 0x07).
        // P-frames return immediately without parsing!
        if (!ContainsSps(data, offset, length))
        {
            if (offset == 0 && length == data.Length) return data;
            byte[] copy = new byte[length];
            Buffer.BlockCopy(data, offset, copy, 0, length);
            return copy;
        }

        int endLimit = offset + length;
        var starts = new List<int>(8);
        for (int i = offset; i <= endLimit - 4; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
                starts.Add(i);
        }
        if (starts.Count == 0)
        {
            byte[] copy = new byte[length];
            Buffer.BlockCopy(data, offset, copy, 0, length);
            return copy;
        }

        using var ms = new MemoryStream(length + 24);
        for (int k = 0; k < starts.Count; k++)
        {
            int s = starts[k];
            int e = (k + 1 < starts.Count) ? starts[k + 1] : endLimit;
            if (s + 4 < e && (data[s + 4] & 0x1F) == 7)
            {
                byte[] origSps = new byte[e - s - 4];
                Buffer.BlockCopy(data, s + 4, origSps, 0, origSps.Length);
                byte[] patched = TryPatchSpsNalu(origSps) ?? origSps;
                ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(1);
                ms.Write(patched, 0, patched.Length);
            }
            else
            {
                ms.Write(data, s, e - s);
            }
        }
        return ms.ToArray();
    }

    private static bool ContainsSps(byte[] data, int offset, int length)
    {
        // SPS always precedes IDR at the start of the Access Unit; scan first 256 bytes quickly
        int scanEnd = Math.Min(offset + length - 5, offset + 256);
        for (int i = offset; i <= scanEnd; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1 && (data[i + 4] & 0x1F) == 7)
                return true;
        }
        return false;
    }

    public static byte[]? TryPatchSpsNalu(byte[] nalu)
    {
        if (nalu.Length < 4 || (nalu[0] & 0x1F) != 7) return null;

        try
        {
            // Strip emulation prevention bytes (00 00 03 -> 00 00)
            var rbsp = new List<byte>(nalu.Length);
            for (int i = 1; i < nalu.Length; i++)
            {
                if (i >= 3 && nalu[i] == 3 && nalu[i - 1] == 0 && nalu[i - 2] == 0)
                    continue;
                rbsp.Add(nalu[i]);
            }

            var r = new BitReader(rbsp.ToArray());
            var w = new BitWriter();

            int profileIdc = r.ReadBits(8); w.WriteBits(profileIdc, 8);
            int constraints = r.ReadBits(8); w.WriteBits(constraints, 8);
            int levelIdc = r.ReadBits(8); w.WriteBits(levelIdc, 8);
            CopyUE(r, w); // seq_parameter_set_id

            if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                uint chromaFormatIdc = CopyUE(r, w);
                if (chromaFormatIdc == 3) CopyBit(r, w); // separate_colour_plane_flag
                CopyUE(r, w); // bit_depth_luma_minus8
                CopyUE(r, w); // bit_depth_chroma_minus8
                CopyBit(r, w); // qpprime_y_zero_transform_bypass_flag
                if (CopyBit(r, w) == 1) // seq_scaling_matrix_present_flag
                {
                    int listCount = chromaFormatIdc != 3 ? 8 : 12;
                    for (int i = 0; i < listCount; i++)
                    {
                        if (CopyBit(r, w) == 1)
                        {
                            int size = i < 6 ? 16 : 64;
                            int lastScale = 8, nextScale = 8;
                            for (int j = 0; j < size; j++)
                            {
                                if (nextScale != 0)
                                {
                                    int delta = CopySE(r, w);
                                    nextScale = (lastScale + delta + 256) % 256;
                                }
                                lastScale = nextScale == 0 ? lastScale : nextScale;
                            }
                        }
                    }
                }
            }

            CopyUE(r, w); // log2_max_frame_num_minus4
            uint pocType = CopyUE(r, w);
            if (pocType == 0)
            {
                CopyUE(r, w); // log2_max_pic_order_cnt_lsb_minus4
            }
            else if (pocType == 1)
            {
                CopyBit(r, w);
                CopySE(r, w);
                CopySE(r, w);
                uint numRefInCycle = CopyUE(r, w);
                for (int i = 0; i < numRefInCycle; i++) CopySE(r, w);
            }

            uint maxNumRefFrames = CopyUE(r, w);
            CopyBit(r, w); // gaps_in_frame_num_value_allowed_flag
            CopyUE(r, w); // pic_width_in_mbs_minus1
            CopyUE(r, w); // pic_height_in_map_units_minus1
            if (CopyBit(r, w) == 0) CopyBit(r, w); // frame_mbs_only_flag + mb_adaptive_frame_field_flag
            CopyBit(r, w); // direct_8x8_inference_flag
            if (CopyBit(r, w) == 1) // frame_cropping_flag
            {
                CopyUE(r, w); CopyUE(r, w); CopyUE(r, w); CopyUE(r, w);
            }

            // Emit clean BT.709 VUI with bitstream_restriction_flag=1 and max_num_reorder_frames=0!
            w.WriteBit(1);      // vui_parameters_present_flag
            w.WriteBit(0);      // aspect_ratio_info_present_flag
            w.WriteBit(0);      // overscan_info_present_flag
            w.WriteBit(1);      // video_signal_type_present_flag
            w.WriteBits(5, 3);  // video_format = unspecified
            w.WriteBit(0);      // video_full_range_flag = 0 (video range, matches VideoToolbox)
            w.WriteBit(1);      // colour_description_present_flag
            w.WriteBits(1, 8);  // colour_primaries = BT.709
            w.WriteBits(1, 8);  // transfer_characteristics = BT.709
            w.WriteBits(1, 8);  // matrix_coefficients = BT.709
            w.WriteBit(0);      // chroma_loc_info_present_flag
            w.WriteBit(0);      // timing_info_present_flag
            w.WriteBit(0);      // nal_hrd_parameters_present_flag
            w.WriteBit(0);      // vcl_hrd_parameters_present_flag
            w.WriteBit(0);      // pic_struct_present_flag
            w.WriteBit(1);      // bitstream_restriction_flag = 1
            w.WriteBit(1);      // motion_vectors_over_pic_boundaries_flag
            w.WriteUE(0);       // max_bytes_per_pic_denom
            w.WriteUE(0);       // max_bits_per_mb_denom
            w.WriteUE(16);      // log2_max_mv_length_horizontal
            w.WriteUE(16);      // log2_max_mv_length_vertical
            w.WriteUE(0);       // max_num_reorder_frames = 0 (INSTANT ZERO-FRAME DELAY!)
            w.WriteUE(Math.Max(1u, maxNumRefFrames)); // max_dec_frame_buffering >= max_num_ref_frames
            w.WriteTrailingBits();

            // Re-insert NAL header byte + emulation prevention bytes (00 00 03)
            byte[] rawRbsp = w.ToBytes();
            var outNal = new List<byte>(rawRbsp.Length + 4) { nalu[0] };
            int zeros = 0;
            foreach (byte b in rawRbsp)
            {
                if (zeros == 2 && b <= 3)
                {
                    outNal.Add(3);
                    zeros = 0;
                }
                outNal.Add(b);
                zeros = (b == 0) ? zeros + 1 : 0;
            }
            return outNal.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static int CopyBit(BitReader r, BitWriter w) { int b = r.ReadBit(); w.WriteBit(b); return b; }
    private static uint CopyUE(BitReader r, BitWriter w) { uint v = r.ReadUE(); w.WriteUE(v); return v; }
    private static int CopySE(BitReader r, BitWriter w) { int v = r.ReadSE(); w.WriteSE(v); return v; }

    private sealed class BitReader
    {
        private readonly byte[] _b;
        private int _pos;

        public BitReader(byte[] b) => _b = b;

        public int ReadBit()
        {
            if ((_pos >> 3) >= _b.Length) throw new EndOfStreamException();
            int v = (_b[_pos >> 3] >> (7 - (_pos & 7))) & 1;
            _pos++;
            return v;
        }

        public int ReadBits(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++) v = (v << 1) | ReadBit();
            return v;
        }

        public uint ReadUE()
        {
            int z = 0;
            while (ReadBit() == 0 && z < 31) z++;
            return ((1u << z) - 1u) + (uint)ReadBits(z);
        }

        public int ReadSE()
        {
            uint u = ReadUE();
            return (u & 1) != 0 ? (int)((u + 1) >> 1) : -(int)(u >> 1);
        }
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _b = new(32);
        private byte _cur;
        private int _cnt;

        public void WriteBit(int bit)
        {
            _cur = (byte)((_cur << 1) | (bit & 1));
            if (++_cnt == 8)
            {
                _b.Add(_cur);
                _cur = 0;
                _cnt = 0;
            }
        }

        public void WriteBits(int val, int n)
        {
            for (int i = n - 1; i >= 0; i--)
                WriteBit((val >> i) & 1);
        }

        public void WriteUE(uint val)
        {
            uint vp = val + 1;
            int bits = 0;
            uint t = vp;
            while (t > 0) { bits++; t >>= 1; }
            for (int i = 0; i < bits - 1; i++) WriteBit(0);
            WriteBits((int)vp, bits);
        }

        public void WriteSE(int val)
        {
            uint u = val > 0 ? (uint)(2 * val - 1) : (uint)(-2 * val);
            WriteUE(u);
        }

        public void WriteTrailingBits()
        {
            WriteBit(1);
            while (_cnt != 0) WriteBit(0);
        }

        public byte[] ToBytes() => _b.ToArray();
    }
}
