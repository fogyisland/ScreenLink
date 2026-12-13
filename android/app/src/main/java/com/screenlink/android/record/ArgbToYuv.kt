package com.screenlink.android.record

import android.media.Image
import java.nio.ByteBuffer

/**
 * ARGB_8888 → I420（YUV420P，BT.601 有限范围）。
 *
 * 为什么需要它：录屏走的是"软件内录屏"（PixelCopy 抓本应用窗口），
 * 抓到的是 RGB 像素；而 H.264 编码器吃的是 YUV420。中间必须有一次转换。
 *
 * 为什么不走 OpenGL（那条路能让 GPU 直接喂编码器的 input surface）：
 *   本项目**没有 androidx、也没有 GL 基础设施**，为录屏引一套 EGL + 着色器
 *   要写 200 多行样板代码，出错的点还都在 native 边界上（纹理格式、EGL 上下文丢失）。
 *   这里的转换跑在 CPU 上，1280~1920 宽一帧 10~25ms，15fps 完全够用 ——
 *   录屏是"回看别人做了什么"，不是玩游戏，帧率不是瓶颈。
 *
 * 为什么用 BT.601 **有限范围**（16~235 / 16~240）而不是全范围：
 *   这是 H.264 的默认约定。写全范围而编码器按有限范围解释，画面会发灰、发白。
 */
object ArgbToYuv {

    /**
     * 把 ARGB 像素转成三块平面数据。
     *
     * @param argb 长度至少 `width * height`（行优先，`Bitmap.getPixels` 的格式）
     * @param y 亮度平面，长度至少 `width * height`
     * @param u / @param v 色度平面，长度至少 `(width/2) * (height/2)`
     *
     * ⚠️ `width` / `height` 必须是偶数（调用方保证，见 [RecorderSizing.fit]）：
     *    奇数时最后一个像素块的色度没有归属，强行算会**越界写**。
     *
     * 性能：1920×1280 一帧在这台平板上约 40~60ms（纯 Kotlin on ART）。
     * 这决定了录制的实际上限帧率 —— 15fps 需要 67ms/帧，勉强够；
     * 想更高就得换 RenderScript / 原生。对"回看别人做了什么"够用。
     */
    fun toI420(argb: IntArray, width: Int, height: Int, y: ByteArray, u: ByteArray, v: ByteArray) {
        require(width % 2 == 0 && height % 2 == 0) { "尺寸必须为偶数: ${width}x$height" }
        require(argb.size >= width * height) { "argb 太小: ${argb.size} < ${width * height}" }
        require(y.size >= width * height) { "Y 平面太小: ${y.size} < ${width * height}" }

        val cw = width / 2
        val ch = height / 2
        require(u.size >= cw * ch) { "U 平面太小: ${u.size} < ${cw * ch}" }
        require(v.size >= cw * ch) { "V 平面太小: ${v.size} < ${cw * ch}" }

        // Y 与色度**一起算**：色度需要同一个 2x2 块的四个像素，
        // 分两遍扫会让每个像素取两次 argb，缓存命中率也差。
        var uvPos = 0
        for (row in 0 until height) {
            val rowBase = row * width
            val yRow = row * width
            val isEvenRow = (row and 1) == 0

            if (!isEvenRow) {
                // 奇数行只算 Y（色度在上面的偶数行已经算过整个 2x2 块）
                for (col in 0 until width) {
                    val c = argb[rowBase + col]
                    val r = (c shr 16) and 0xFF
                    val g = (c shr 8) and 0xFF
                    val b = c and 0xFF
                    y[yRow + col] = (((66 * r + 129 * g + 25 * b + 128) shr 8) + 16).toByte()
                }
                continue
            }

            var col = 0
            while (col < width) {
                val i0 = rowBase + col
                val i1 = i0 + 1
                val i2 = i0 + width
                val i3 = i2 + 1

                val c0 = argb[i0]
                val c1 = argb[i1]
                val c2 = argb[i2]
                val c3 = argb[i3]

                val r0 = (c0 shr 16) and 0xFF
                val g0 = (c0 shr 8) and 0xFF
                val b0 = c0 and 0xFF
                val r1 = (c1 shr 16) and 0xFF
                val g1 = (c1 shr 8) and 0xFF
                val b1 = c1 and 0xFF
                val r2 = (c2 shr 16) and 0xFF
                val g2 = (c2 shr 8) and 0xFF
                val b2 = c2 and 0xFF
                val r3 = (c3 shr 16) and 0xFF
                val g3 = (c3 shr 8) and 0xFF
                val b3 = c3 and 0xFF

                y[yRow + col] = (((66 * r0 + 129 * g0 + 25 * b0 + 128) shr 8) + 16).toByte()
                y[yRow + col + 1] = (((66 * r1 + 129 * g1 + 25 * b1 + 128) shr 8) + 16).toByte()
                y[yRow + width + col] = (((66 * r2 + 129 * g2 + 25 * b2 + 128) shr 8) + 16).toByte()
                y[yRow + width + col + 1] =
                    (((66 * r3 + 129 * g3 + 25 * b3 + 128) shr 8) + 16).toByte()

                // 4 个像素求和后套定点式（系数已乘 4，见 /1024）
                val rSum = r0 + r1 + r2 + r3
                val gSum = g0 + g1 + g2 + g3
                val bSum = b0 + b1 + b2 + b3
                u[uvPos] = (((-38 * rSum - 74 * gSum + 112 * bSum + 512) shr 10) + 128).toByte()
                v[uvPos] = (((112 * rSum - 94 * gSum - 18 * bSum + 512) shr 10) + 128).toByte()
                uvPos++

                col += 2
            }
        }
    }

    /**
     * 把一块平面数据按编码器要求的 stride 写进 [Image.Plane]。
     *
     * 为什么要处理 stride：`rowStride` 常比宽度大（硬件对齐），
     * `pixelStride` 对半交错的 NV12/NV21 会是 2。
     * 按 `row * width + col` 直接顺序写会**整体错位**，画面变成斜的条纹。
     */
    fun fillPlane(plane: Image.Plane, src: ByteArray, width: Int, height: Int) {
        copyPlane(plane.buffer, plane.rowStride, plane.pixelStride, src, width, height)
    }

    /**
     * [fillPlane] 的实现体（抽出来是为了能单测 —— [Image.Plane] 在 JVM 里造不出来）。
     */
    fun copyPlane(
        dst: ByteBuffer,
        rowStride: Int,
        pixelStride: Int,
        src: ByteArray,
        width: Int,
        height: Int,
    ) {
        var srcPos = 0
        for (row in 0 until height) {
            var pos = row * rowStride
            for (col in 0 until width) {
                dst.put(pos, src[srcPos++])
                pos += pixelStride
            }
        }
    }

    /**
     * 一帧 ARGB → 编码器的输入 Image。
     *
     * 三块平面分别转换再写进 Image 的 planes（顺序固定：0=Y，1=U，2=V）。
     */
    fun fillImage(
        image: Image,
        argb: IntArray,
        width: Int,
        height: Int,
        y: ByteArray,
        u: ByteArray,
        v: ByteArray,
    ) {
        toI420(argb, width, height, y, u, v)
        val planes = image.planes
        fillPlane(planes[0], y, width, height)
        fillPlane(planes[1], u, width / 2, height / 2)
        fillPlane(planes[2], v, width / 2, height / 2)
    }
}
