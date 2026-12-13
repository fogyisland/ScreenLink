package com.screenlink.android.record

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.ByteBuffer

/**
 * ARGB → I420 的转换测试。
 *
 * 这些断言守的是"画面颜色对不对"：
 *   公式写错时画面不会崩，只会**发绿 / 发紫 / 发灰** ——
 *   这种 bug 只有真看一眼视频才发现，可一旦发版就得等用户报障。
 *   所以这里用几组"输入 RGB 已知"的纯色，反推 Y/U/V 必须落在哪个区间。
 */
class ArgbToYuvTest {

    private fun argb(r: Int, g: Int, b: Int): Int =
        (0xFF shl 24) or (r shl 16) or (g shl 8) or b

    private fun convert(w: Int, h: Int, pixels: IntArray): Triple<ByteArray, ByteArray, ByteArray> {
        val y = ByteArray(w * h)
        val u = ByteArray((w / 2) * (h / 2))
        val v = ByteArray((w / 2) * (h / 2))
        ArgbToYuv.toI420(pixels, w, h, y, u, v)
        return Triple(y, u, v)
    }

    private fun u8(b: Byte): Int = b.toInt() and 0xFF

    @Test
    fun pureBlackIsY16AndNeutralChroma() {
        val px = IntArray(4 * 4) { argb(0, 0, 0) }
        val (y, u, v) = convert(4, 4, px)
        assertEquals("黑色的 Y 应是 16", 16, u8(y[0]))
        assertEquals("黑色的 U 应是 128", 128, u8(u[0]))
        assertEquals("黑色的 V 应是 128", 128, u8(v[0]))
    }

    @Test
    fun pureWhiteIsY235AndNeutralChroma() {
        val px = IntArray(4 * 4) { argb(255, 255, 255) }
        val (y, u, v) = convert(4, 4, px)
        assertEquals("白色的 Y 应是 235", 235, u8(y[0]))
        // 白是"无色"，色度必须居中；偏一点画面就会发色
        assertTrue("白色的 U 应接近 128: ${u8(u[0])}", kotlin.math.abs(u8(u[0]) - 128) <= 1)
        assertTrue("白色的 V 应接近 128: ${u8(v[0])}", kotlin.math.abs(u8(v[0]) - 128) <= 1)
    }

    @Test
    fun pureRedHasLowUAndHighV() {
        val px = IntArray(4 * 4) { argb(255, 0, 0) }
        val (_, u, v) = convert(4, 4, px)
        // 红：Cr(V) 高、Cb(U) 低 —— 写反了画面就是青的
        assertTrue("红色的 U 应明显低于 128: ${u8(u[0])}", u8(u[0]) < 110)
        assertTrue("红色的 V 应明显高于 128: ${u8(v[0])}", u8(v[0]) > 150)
    }

    @Test
    fun pureBlueHasHighUAndLowV() {
        val px = IntArray(4 * 4) { argb(0, 0, 255) }
        val (_, u, v) = convert(4, 4, px)
        assertTrue("蓝色的 U 应明显高于 128: ${u8(u[0])}", u8(u[0]) > 150)
        // 定点系数有取整误差，纯蓝的 V 落在 110 附近，不能卡死写成 < 110
        assertTrue("蓝色的 V 应明显低于 128: ${u8(v[0])}", u8(v[0]) < 118)
    }

    @Test
    fun pureGreenIsBrightestInLuma() {
        // BT.601 里绿的权重（0.587）最大 → 绿的 Y 比红/蓝都高
        val g = convert(4, 4, IntArray(16) { argb(0, 255, 0) }).first
        val r = convert(4, 4, IntArray(16) { argb(255, 0, 0) }).first
        val b = convert(4, 4, IntArray(16) { argb(0, 0, 255) }).first
        assertTrue("绿应比红亮: G=${u8(g[0])} R=${u8(r[0])}", u8(g[0]) > u8(r[0]))
        assertTrue("绿应比蓝亮: G=${u8(g[0])} B=${u8(b[0])}", u8(g[0]) > u8(b[0]))
    }

    @Test
    fun chromaIsAveragedOverTwoByTwoBlock() {
        // 左上红、右上红、左下蓝、右下蓝 → 2x2 块的色度应是红蓝的平均（约等于紫）
        val w = 2
        val h = 2
        val px = IntArray(4)
        px[0] = argb(255, 0, 0)
        px[1] = argb(255, 0, 0)
        px[2] = argb(0, 0, 255)
        px[3] = argb(0, 0, 255)
        val (_, u, v) = convert(w, h, px)
        // 红 U≈90 V≈240；蓝 U≈240 V≈110 → 平均后 U、V 都应落在中间偏两端
        assertTrue("混合色的 U 应在红蓝之间: ${u8(u[0])}", u8(u[0]) in 120..210)
        assertTrue("混合色的 V 应在红蓝之间: ${u8(v[0])}", u8(v[0]) in 120..210)
    }

    @Test
    fun planeSizesAreChecked() {
        val px = IntArray(4 * 4) { argb(0, 0, 0) }
        try {
            ArgbToYuv.toI420(px, 4, 4, ByteArray(1), ByteArray(4), ByteArray(4))
            throw AssertionError("Y 平面太小应当抛异常")
        } catch (expected: IllegalArgumentException) {
        }
    }

    @Test
    fun oddDimensionsAreRejected() {
        val px = IntArray(3 * 3) { argb(0, 0, 0) }
        try {
            ArgbToYuv.toI420(px, 3, 3, ByteArray(9), ByteArray(1), ByteArray(1))
            throw AssertionError("奇数尺寸应当抛异常")
        } catch (expected: IllegalArgumentException) {
        }
    }

    @Test
    fun copyPlaneHandlesRowStridePadding() {
        // 宽 2、高 2，但 rowStride = 4（每行尾部有 2 字节填充）
        val src = byteArrayOf(1, 2, 3, 4)
        val dst = ByteBuffer.allocate(8)
        ArgbToYuv.copyPlane(dst, rowStride = 4, pixelStride = 1, src = src, width = 2, height = 2)
        // ⚠️ dst.get() 是 Byte，直接和 Int 断言会走 Any 比较而永远不等（Kotlin 重载）
        assertEquals(1, dst.get(0).toInt())
        assertEquals(2, dst.get(1).toInt())
        assertEquals(0, dst.get(2).toInt())  // 第一行填充保持 0
        assertEquals(3, dst.get(4).toInt())
        assertEquals(4, dst.get(5).toInt())
    }

    @Test
    fun copyPlaneHandlesPixelStrideTwo() {
        // 半交错平面（NV12/NV21 的 UV 交织）：pixelStride = 2
        val src = byteArrayOf(1, 2)
        val dst = ByteBuffer.allocate(4)
        ArgbToYuv.copyPlane(dst, rowStride = 4, pixelStride = 2, src = src, width = 2, height = 1)
        assertEquals(1, dst.get(0).toInt())
        assertEquals(2, dst.get(2).toInt())
    }
}
