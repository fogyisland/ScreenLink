package com.screenlink.android.codec

/**
 * 极简 H.264 SPS 解析器：用于从 SPS(NAL type 7) 中解析出图像宽高，
 * 便于在 StreamConfig 尚未到达或与 SPS 不一致时做校验/兜底。
 *
 * 参考 ITU-T H.264 7.3.2.1.1 序列参数集语法。
 */
object SpsParser {

    /** 高位 profile（需要解析 chroma_format_idc 等扩展字段） */
    private val HIGH_PROFILES = intArrayOf(100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135)

    /**
     * @param nal SPS 的 NAL 单元（含 1 字节 NAL 头，不含起始码）
     * @return [width, height]，解析失败返回 null
     */
    fun parseWidthHeight(nal: ByteArray): IntArray? {
        return try {
            val rbsp = unescapeRbsp(nal)
            val r = BitReader(rbsp)
            r.skip(8) // NAL header
            val profileIdc = r.bits(8)
            r.skip(8) // constraint flags + reserved
            r.skip(8) // level_idc
            r.ue()    // seq_parameter_set_id

            var chromaFormatIdc = 1
            if (HIGH_PROFILES.contains(profileIdc)) {
                chromaFormatIdc = r.ue()
                if (chromaFormatIdc == 3) r.skip(1) // separate_colour_plane_flag
                r.ue() // bit_depth_luma_minus8
                r.ue() // bit_depth_chroma_minus8
                r.skip(1) // qpprime_y_zero_transform_bypass_flag
                if (r.bits(1) == 1) { // seq_scaling_matrix_present_flag
                    val count = if (chromaFormatIdc != 3) 8 else 12
                    for (i in 0 until count) {
                        if (r.bits(1) == 1) {
                            skipScalingList(r, if (i < 6) 16 else 64)
                        }
                    }
                }
            }

            r.ue() // log2_max_frame_num_minus4
            val picOrderCntType = r.ue()
            if (picOrderCntType == 0) {
                r.ue() // log2_max_pic_order_cnt_lsb_minus4
            } else if (picOrderCntType == 1) {
                r.skip(1) // delta_pic_order_always_zero_flag
                r.se()    // offset_for_non_ref_pic
                r.se()    // offset_for_top_to_bottom_field
                val cycle = r.ue()
                for (i in 0 until cycle) r.se()
            }

            r.ue() // max_num_ref_frames
            r.skip(1) // gaps_in_frame_num_value_allowed_flag

            val picWidthInMbsMinus1 = r.ue()
            val picHeightInMapUnitsMinus1 = r.ue()
            val frameMbsOnlyFlag = r.bits(1)
            if (frameMbsOnlyFlag == 0) r.skip(1) // mb_adaptive_frame_field_flag
            r.skip(1) // direct_8x8_inference_flag

            var cropLeft = 0
            var cropRight = 0
            var cropTop = 0
            var cropBottom = 0
            if (r.bits(1) == 1) { // frame_cropping_flag
                cropLeft = r.ue(); cropRight = r.ue(); cropTop = r.ue(); cropBottom = r.ue()
            }

            // 色度格式对应的裁剪单位
            val chromaArrayType = if (chromaFormatIdc == 3) 0 else chromaFormatIdc
            val subWidthC = if (chromaArrayType == 1 || chromaArrayType == 2) 2 else 1
            val subHeightC = if (chromaArrayType == 1) 2 else 1
            val cropUnitX = if (chromaArrayType == 0) 1 else subWidthC
            val cropUnitY = (if (chromaArrayType == 0) 1 else subHeightC) * (2 - frameMbsOnlyFlag)

            val width = (picWidthInMbsMinus1 + 1) * 16 - cropUnitX * (cropLeft + cropRight)
            val height = (2 - frameMbsOnlyFlag) * (picHeightInMapUnitsMinus1 + 1) * 16 -
                    cropUnitY * (cropTop + cropBottom)
            if (width <= 0 || height <= 0) null else intArrayOf(width, height)
        } catch (e: Exception) {
            null
        }
    }

    /**
     * 去除防竞争字节 0x03（RBSP 转义）。
     * 注意：保留 NAL 头字节（由调用方再跳过），这样 RBSP 与原始 NAL 的字节一一对应。
     */
    private fun unescapeRbsp(nal: ByteArray): ByteArray {
        val out = ByteArray(nal.size)
        var o = 0
        var zeros = 0
        for (i in nal.indices) {
            val b = nal[i]
            if (zeros >= 2 && b == 0x03.toByte()) {
                zeros = 0
                continue
            }
            out[o++] = b
            if (b == 0.toByte()) zeros++ else zeros = 0
        }
        return out.copyOf(o)
    }

    private fun skipScalingList(r: BitReader, sizeOfScalingList: Int) {
        var lastScale = 8
        var nextScale = 8
        for (j in 0 until sizeOfScalingList) {
            if (nextScale != 0) {
                val deltaScale = r.se()
                nextScale = (lastScale + deltaScale + 256) % 256
            }
            lastScale = if (nextScale == 0) lastScale else nextScale
        }
    }

    /** 简单的位读取器 */
    private class BitReader(private val data: ByteArray) {
        private var bitPos = 0

        fun bits(n: Int): Int {
            var v = 0
            for (i in 0 until n) {
                val byteIdx = bitPos ushr 3
                if (byteIdx >= data.size) throw IllegalStateException("bitstream 越界")
                val bit = (data[byteIdx].toInt() shr (7 - (bitPos and 7))) and 1
                v = (v shl 1) or bit
                bitPos++
            }
            return v
        }

        fun skip(n: Int) {
            bitPos += n
        }

        /** 无符号指数哥伦布 */
        fun ue(): Int {
            var leadingZeros = 0
            while (true) {
                if (bitPos >= data.size * 8) throw IllegalStateException("bitstream 越界")
                val byteIdx = bitPos ushr 3
                val bit = (data[byteIdx].toInt() shr (7 - (bitPos and 7))) and 1
                bitPos++
                if (bit != 0) break
                leadingZeros++
                if (leadingZeros > 32) throw IllegalStateException("非法指数哥伦布编码")
            }
            if (leadingZeros == 0) return 0
            val rest = bits(leadingZeros)
            return (1 shl leadingZeros) - 1 + rest
        }

        /** 有符号指数哥伦布 */
        fun se(): Int {
            val k = ue()
            val value = (k + 1) / 2
            return if (k % 2 == 0) -value else value
        }
    }
}
