using System;
using System.Collections.Generic;

namespace ScreenLink.Windows.Core.Media
{
    /// <summary>
    /// 把 H.264 SPS 里的 VUI 色彩信息改成和我们的数据一致：**全范围（0~255）+ BT.709**。
    ///
    /// <para><b>为什么需要它</b></para>
    /// <list type="bullet">
    /// <item>我们喂给编码器的 NV12 是 <b>全范围</b>（<c>ScreenCapture.BgraToNv12</c>，Y 不加 16 偏移）+ BT.709 矩阵。</item>
    /// <item>微软的 H.264 编码器 MFT <b>不接受</b>媒体类型上的色彩属性，也不支持
    ///       <c>CODECAPI_AVEncVideoNominalRange / ColorMatrix</c>（返回 <c>E_NOTIMPL</c>），
    ///       它永远往 SPS 里写 <c>video_full_range_flag=0</c>（有限范围）且不声明矩阵。</item>
    /// <item>解码端（安卓 MediaCodec → SurfaceFlinger）大多以<b>码流 VUI</b> 为准：
    ///       把 0~255 的数据当成 16~235 还原 → 黑不黑、白不白，看起来像蒙了一层雾。</item>
    /// </list>
    ///
    /// <para><b>做法</b>：解析 SPS 到 VUI 的 <c>video_signal_type_present_flag</c> 之后，把
    /// <c>video_full_range_flag</c> 置 1，并补上 <c>colour_description</c>
    /// （primaries=1 / transfer=5 / matrix=1，都是 BT.709）。SPS 会变长 3 字节左右，
    /// 其后的位整体后移，最后重新补齐字节对齐和防竞争码（emulation prevention）。</para>
    ///
    /// <para>幂等：已经是目标值的 SPS 原样返回。</para>
    /// </summary>
    public static class SpsVuiPatcher
    {
        /// <summary>
        /// 处理一个 Annex-B 访问单元：把其中（最多一个）SPS NAL 的 VUI 修正，
        /// 其它 NAL 原样保留。不含 SPS或已修正过 → 返回原数组（零分配）。
        /// </summary>
        public static byte[] PatchAccessUnit(byte[] au)
        {
            if (au.Length < 5) return au;

            int spsStart = -1, spsLen = 0, scLen = 0;
            int i = 0;
            while (i + 3 <= au.Length)
            {
                if (au[i] == 0 && au[i + 1] == 0 && (au[i + 2] == 1 || (au[i + 2] == 0 && i + 4 <= au.Length && au[i + 3] == 1)))
                {
                    int sc = au[i + 2] == 1 ? 3 : 4;
                    int nalStart = i + sc;
                    if (nalStart < au.Length && (au[nalStart] & 0x1F) == 7)
                    {
                        int nalEnd = FindNextStartCode(au, nalStart);
                        spsStart = nalStart;
                        spsLen = nalEnd - nalStart;
                        scLen = sc;
                        break;
                    }
                    i = nalStart;
                    continue;
                }
                i++;
            }

            if (spsStart < 0) return au;

            var nal = new byte[spsLen];
            Buffer.BlockCopy(au, spsStart, nal, 0, spsLen);
            byte[]? patched = PatchSpsNal(nal);
            if (patched is null || ReferenceEquals(patched, nal)) return au;

            // 变长 → 重新拼 AU
            var outAu = new byte[au.Length - spsLen + patched.Length];
            Buffer.BlockCopy(au, 0, outAu, 0, spsStart);
            Buffer.BlockCopy(patched, 0, outAu, spsStart, patched.Length);
            Buffer.BlockCopy(au, spsStart + spsLen, outAu, spsStart + patched.Length, au.Length - spsStart - spsLen);
            return outAu;
        }

        private static int FindNextStartCode(byte[] data, int from)
        {
            for (int i = from + 1; i + 2 < data.Length; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0 && (data[i + 2] == 1 || data[i + 2] == 0))
                {
                    // 00 00 01 是起点；00 00 00 也可能是四字节起始码的前缀
                    if (data[i + 2] == 1 || (i + 3 < data.Length && data[i + 3] == 1)) return i;
                }
            }
            return data.Length;
        }

        /// <summary>修正单个 SPS NAL（不含起始码）。已是目标值 → 返回 null。</summary>
        public static byte[]? PatchSpsNal(byte[] nal)
        {
            if (nal is null || nal.Length < 4 || (nal[0] & 0x1F) != 7) return null;
            byte[] rbsp = Unescape(nal);
            var r = new BitReader(rbsp);
            try
            {
                r.U(8);
                int profile = r.U(8);
                r.U(8);
                r.U(8);
                r.Ue();
                int chromaFormat = 1;
                if (IsHighProfile(profile))
                {
                    chromaFormat = r.Ue();
                    if (chromaFormat == 3) r.U(1);
                    r.Ue(); r.Ue(); r.U(1);
                    if (r.U(1) != 0)
                    {
                        int lists = chromaFormat != 3 ? 8 : 12;
                        for (int i = 0; i < lists; i++)
                        {
                            if (r.U(1) == 0) continue;
                            int size = i < 6 ? 16 : 64, last = 8, next = 8;
                            for (int j = 0; j < size; j++)
                            {
                                if (next != 0) next = (last + r.Se() + 256) & 0xFF;
                                last = next == 0 ? last : next;
                            }
                        }
                    }
                }
                r.Ue();                       // log2_max_frame_num_minus4
                int pocType = r.Ue();
                if (pocType == 0) r.Ue();
                else if (pocType == 1)
                {
                    r.U(1); r.Se(); r.Se();
                    int n = r.Ue();
                    for (int k = 0; k < n; k++) r.Se();
                }
                r.Ue(); r.U(1); r.Ue(); r.Ue();
                int frameMbsOnly = r.U(1);
                if (frameMbsOnly == 0) r.U(1);
                r.U(1);
                if (r.U(1) != 0) { r.Ue(); r.Ue(); r.Ue(); r.Ue(); }
                if (r.U(1) == 0) return null;   // 无 VUI
                if (r.U(1) != 0) { if (r.Ue() == 255) { r.U(32); r.U(32); } }
                if (r.U(1) != 0) r.U(1);
                if (r.U(1) == 0) return null;   // 无 video_signal_type
                r.U(3);                          // video_format
                int fullRangePos = r.Pos;
                int fullRange = r.U(1);
                int colourDescPos = r.Pos;
                int colourDesc = r.U(1);
                int primaries = 0, transfer = 0, matrix = 0;
                if (colourDesc != 0) { primaries = r.U(8); transfer = r.U(8); matrix = r.U(8); }
                int afterPos = r.Pos;

                // 已经是目标值 → 不动
                if (fullRange == 1 && colourDesc == 1 && matrix == 6 && primaries == 1 && transfer == 5)
                    return null;

                var bits = new List<int>(rbsp.Length * 8 + 32);
                for (int b = 0; b < rbsp.Length * 8; b++)
                    bits.Add((rbsp[b >> 3] >> (7 - (b & 7))) & 1);

                bits[fullRangePos] = 1;
                if (colourDesc == 0)
                {
                    // 在 colourDescPos 之后插入 24 位 colour_description
                    bits.InsertRange(colourDescPos + 1, new[] {
                        0,0,0,0,0,0,0,1,   // colour_primaries = 1 (BT.709)
                        0,0,0,0,0,1,0,1,   // transfer_characteristics = 5 (BT.709)
                        0,0,0,0,0,0,1,6,   // matrix_coefficients = 6 (BT.601)
                    });
                    bits[colourDescPos] = 1;
                }
                else
                {
                    // 已有描述但值不对 → 原位覆盖（位宽不变）
                    // ⚠️ matrix 必须是 **6（BT.601）** —— 和上面插入分支写的一致，
                    //    否则"编码器自己写了 colour_description"的那条路上会退回 BT.709。
                    int p = afterPos - 24;
                    Write8(bits, p, 1); Write8(bits, p + 8, 5); Write8(bits, p + 16, 6);
                }

                while (bits.Count % 8 != 0) bits.Add(0);
                var nb = new byte[bits.Count / 8];
                for (int b = 0; b < bits.Count; b++)
                    nb[b >> 3] |= (byte)(bits[b] << (7 - (b & 7)));
                return Escape(nb);
            }
            catch (Exception)
            {
                // 解析不了就别动码流（宁可色彩不完美，也不能发出坏 SPS）
                return null;
            }
        }

        private static void Write8(List<int> bits, int pos, int value)
        {
            for (int i = 0; i < 8; i++) bits[pos + i] = (value >> (7 - i)) & 1;
        }

        private static bool IsHighProfile(int p) => p is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135;

        private static byte[] Unescape(byte[] nal)
        {
            var o = new List<byte>(nal.Length);
            for (int i = 0; i < nal.Length; i++)
            {
                if (i + 2 < nal.Length && nal[i] == 0 && nal[i + 1] == 0 && nal[i + 2] == 3)
                {
                    o.Add(0); o.Add(0); i += 2;
                }
                else o.Add(nal[i]);
            }
            return o.ToArray();
        }

        private static byte[] Escape(byte[] rbsp)
        {
            var o = new List<byte>(rbsp.Length + 4);
            int zeros = 0;
            foreach (byte b in rbsp)
            {
                if (zeros >= 2 && b <= 3) { o.Add(3); zeros = 0; }
                o.Add(b);
                zeros = b == 0 ? zeros + 1 : 0;
            }
            return o.ToArray();
        }

        private sealed class BitReader
        {
            private readonly byte[] _d;
            public int Pos;
            public BitReader(byte[] d) { _d = d; }
            public int U(int n)
            {
                int v = 0;
                for (int i = 0; i < n; i++)
                {
                    if (Pos >> 3 >= _d.Length) throw new InvalidOperationException("SPS 越界");
                    v = (v << 1) | ((_d[Pos >> 3] >> (7 - (Pos & 7))) & 1);
                    Pos++;
                }
                return v;
            }
            public int Ue()
            {
                int z = 0;
                while (U(1) == 0) { if (++z > 31) throw new InvalidOperationException("SPS ue 越界"); }
                return (1 << z) - 1 + (z > 0 ? U(z) : 0);
            }
            public int Se()
            {
                int k = Ue();
                return (k % 2 == 1) ? (k + 1) / 2 : -(k / 2);
            }
        }
    }
}
