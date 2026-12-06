package com.screenlink.android

import com.screenlink.android.codec.AnnexB
import com.screenlink.android.codec.SpsParser
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

/**
 * Annex-B 解析与 SPS 解析单元测试。
 */
class AnnexBTest {

    private fun hex(s: String): ByteArray {
        val clean = s.replace(" ", "")
        val out = ByteArray(clean.length / 2)
        for (i in out.indices) {
            out[i] = clean.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
        return out
    }

    @Test
    fun `按起始码拆分访问单元`() {
        val au = hex(
            "00 00 00 01 67 42 00 1e " +   // SPS
                    "00 00 00 01 68 ce 3c 80 " +   // PPS
                    "00 00 00 01 65 88 84 00"      // IDR
        )
        val nals = AnnexB.split(au)
        assertEquals(3, nals.size)
        assertEquals(7, nals[0].type)
        assertEquals(8, nals[1].type)
        assertEquals(5, nals[2].type)
    }

    @Test
    fun `兼容 3 字节起始码`() {
        val au = hex("00 00 01 67 42 00 1e 00 00 01 68 ce")
        val nals = AnnexB.split(au)
        assertEquals(2, nals.size)
        assertEquals(7, nals[0].type)
        assertEquals(8, nals[1].type)
    }

    @Test
    fun `csd 带 4 字节起始码`() {
        val au = hex("00 00 00 01 67 42 00 1e 00 00 00 01 68 ce 3c 80")
        val nals = AnnexB.split(au)
        val csd0 = AnnexB.toCsd(nals[0].payload)
        assertArrayEquals(hex("00 00 00 01 67 42 00 1e"), csd0)
        val csd1 = AnnexB.toCsd(nals[1].payload)
        assertArrayEquals(hex("00 00 00 01 68 ce 3c 80"), csd1)
    }

    @Test
    fun `尾部零字节会被裁掉`() {
        val au = hex("00 00 00 01 67 42 00 1e 00 00")
        val nals = AnnexB.split(au)
        assertEquals(1, nals.size)
        assertArrayEquals(hex("67 42 00 1e"), nals[0].payload)
    }

    @Test
    fun `没有起始码时返回空`() {
        assertEquals(0, AnnexB.split(hex("67 42 00 1e")).size)
    }

    // ------------------------------------------------------------------
    // SPS 解析
    // ------------------------------------------------------------------

    /** 构造一个符合 H.264 规范的 SPS RBSP（不含起始码，含 NAL 头） */
    private fun buildSps(
        width: Int,
        height: Int,
        profileIdc: Int = 100,
        levelIdc: Int = 40
    ): ByteArray {
        val w = BitWriter()
        w.u(8, 0x67)                     // NAL 头: forbidden_zero=0, nal_ref_idc=3, type=7
        w.u(8, profileIdc)
        w.u(8, 0x00)                     // constraint flags
        w.u(8, levelIdc)
        w.ue(0)                          // seq_parameter_set_id
        if (profileIdc == 100) {
            w.ue(1)                      // chroma_format_idc = 4:2:0
            w.ue(0)                      // bit_depth_luma_minus8
            w.ue(0)                      // bit_depth_chroma_minus8
            w.u(1, 0)                    // qpprime_y_zero_transform_bypass_flag
            w.u(1, 0)                    // seq_scaling_matrix_present_flag
        }
        w.ue(0)                          // log2_max_frame_num_minus4
        w.ue(0)                          // pic_order_cnt_type = 0
        w.ue(2)                          // log2_max_pic_order_cnt_lsb_minus4
        w.ue(1)                          // max_num_ref_frames
        w.u(1, 0)                        // gaps_in_frame_num_value_allowed_flag
        val mbsW = (width + 15) / 16
        val mapUnitsH = (height + 15) / 16
        w.ue(mbsW - 1)                   // pic_width_in_mbs_minus1
        w.ue(mapUnitsH - 1)              // pic_height_in_map_units_minus1
        w.u(1, 1)                        // frame_mbs_only_flag = 1
        w.u(1, 1)                        // direct_8x8_inference_flag
        // 4:2:0 且 frame_mbs_only=1 时，裁剪单位为 2 行
        val cropUnitY = 2
        val cropBottom = (mapUnitsH * 16 - height + cropUnitY - 1) / cropUnitY
        w.u(1, if (cropBottom > 0) 1 else 0) // frame_cropping_flag
        if (cropBottom > 0) {
            w.ue(0)                      // crop_left
            w.ue(0)                      // crop_right
            w.ue(0)                      // crop_top
            w.ue(cropBottom)            // crop_bottom
        }
        w.u(1, 1)                        // vui_parameters_present_flag
        return w.bytes()
    }

    @Test
    fun `解析 1920x1080 的 SPS`() {
        val dims = SpsParser.parseWidthHeight(buildSps(1920, 1080))
        assertNotNull(dims)
        assertEquals(1920, dims!![0])
        assertEquals(1080, dims[1])
    }

    @Test
    fun `解析 1280x720 的 SPS`() {
        val dims = SpsParser.parseWidthHeight(buildSps(1280, 720))
        assertNotNull(dims)
        assertEquals(1280, dims!![0])
        assertEquals(720, dims[1])
    }

    @Test
    fun `解析 baseline profile 的 SPS`() {
        val dims = SpsParser.parseWidthHeight(buildSps(640, 480, profileIdc = 66, levelIdc = 30))
        assertNotNull(dims)
        assertEquals(640, dims!![0])
        assertEquals(480, dims[1])
    }

    @Test
    fun `非法数据返回 null`() {
        assertNull(SpsParser.parseWidthHeight(byteArrayOf(0x67)))
    }

    /** 测试用的位写入器 */
    private class BitWriter {
        private val buf = ArrayList<Byte>()
        private var current = 0
        private var bitsInCurrent = 0

        fun u(n: Int, value: Int) {
            for (i in n - 1 downTo 0) {
                current = (current shl 1) or ((value shr i) and 1)
                bitsInCurrent++
                if (bitsInCurrent == 8) {
                    buf.add(current.toByte())
                    current = 0
                    bitsInCurrent = 0
                }
            }
        }

        fun ue(value: Int) {
            val v = value + 1
            var len = 0
            while ((v shr len) > 1) len++
            u(len, 0)
            u(len + 1, v)
        }

        fun bytes(): ByteArray {
            if (bitsInCurrent > 0) {
                buf.add((current shl (8 - bitsInCurrent)).toByte())
                current = 0
                bitsInCurrent = 0
            }
            return buf.toByteArray()
        }
    }
}
