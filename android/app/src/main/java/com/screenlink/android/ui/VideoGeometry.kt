package com.screenlink.android.ui

import android.graphics.Matrix

/**
 * 视频内容矩形（纯 Kotlin 实现，方便单元测试）。
 */
data class ContentRect(
    val left: Float,
    val top: Float,
    val right: Float,
    val bottom: Float
) {
    val width: Float get() = right - left
    val height: Float get() = bottom - top
    val centerX: Float get() = (left + right) / 2f
    val centerY: Float get() = (top + bottom) / 2f

    fun contains(x: Float, y: Float): Boolean =
        x >= left && x <= right && y >= top && y <= bottom
}

/**
 * 视频内容区域（letterbox）与触摸坐标换算工具。
 *
 * 投屏画面按视频宽高比等比缩放并居中显示，屏幕上的黑边不属于视频内容。
 * 触摸坐标必须先反算回"视频内容矩形"，再归一化到 [0,1]，
 * 否则触摸位置会与 Windows 端的鼠标注入位置产生偏移。
 */
object VideoGeometry {

    /** 显示模式：自动（源比屏幕小时用 1:1，不放大）。 */
    const val SCALE_AUTO = 0

    /** 显示模式：强制 1:1 原始像素（不放大，文字锐利，四周留黑边）。 */
    const val SCALE_FORCE_NATIVE = 1

    /** 显示模式：强制铺满（源比屏幕小时会被放大 → 文字发虚）。 */
    const val SCALE_FORCE_FIT = 2

    /**
     * 当前**实际生效**的是不是 1:1 原始像素显示。
     *
     * ⚠️ 自动模式的判据是"**会不会被放大**"：
     * 源分辨率比平板屏幕小的时候，铺满就是把画面**放大**（实测 1920×1080 的控制台
     * 投到 3048×2032 的平板上是 1.59 倍），文字必然发虚 ——
     * 这跟码率没关系（实测 24 Mbps 和 8 Mbps 的清晰度几乎一样）。
     * 而 1:1 是像素对像素，**每个源像素正好落到一个屏幕像素**，字是锐的；
     * 代价只是画面没有铺满（四周留黑边）—— 对"当第二块屏"完全可接受。
     *
     * 所以：源比屏幕小 → 自动用 1:1；源比屏幕大（少见）→ 铺满（等比缩小，和 1:1 效果一样）。
     *
     * @param mode [SCALE_AUTO] / [SCALE_FORCE_NATIVE] / [SCALE_FORCE_FIT]
     */
    fun shouldUseNativeScale(
        mode: Int,
        videoW: Int,
        videoH: Int,
        panelW: Int,
        panelH: Int
    ): Boolean = when (mode) {
        SCALE_FORCE_NATIVE -> true
        SCALE_FORCE_FIT -> false
        else -> {
            if (videoW <= 0 || videoH <= 0 || panelW <= 0 || panelH <= 0) {
                // 还不知道视频/屏幕尺寸 → 先按铺满（和以前一致），等尺寸齐了再自动切
                false
            } else {
                // 源比屏幕小 → 铺满会被放大 → 用 1:1
                videoW < panelW || videoH < panelH
            }
        }
    }

    /**
     * 计算视频内容矩形（相对父容器坐标系）。
     *
     * @param containerW 父容器宽度
     * @param containerH 父容器高度
     * @param srcW       视频原始宽度
     * @param srcH       视频原始高度
     * @param native     true = 1:1 原始像素（不放大，文字锐利，但四周留黑边）
     *                    false = 适应屏幕（铺满；源分辨率小于屏幕时会被放大而发虚）
     *
     * ⚠️ 平板是 3:2、Windows 画面是 16:9 —— 宽高比不一致，
     *    等比铺满宽度后上下必然留黑边（各约 8%）。
     *    这是**正确**的行为：另一种做法（按高度铺满、左右裁掉 16%）会切掉
     *    Windows 任务栏右侧的时钟，用户反馈"左右被切掉了"，所以不做。
     */
    fun contentRect(containerW: Int, containerH: Int, srcW: Int, srcH: Int, native: Boolean = false): ContentRect {
        if (containerW <= 0 || containerH <= 0 || srcW <= 0 || srcH <= 0) {
            return ContentRect(0f, 0f, containerW.toFloat(), containerH.toFloat())
        }

        // 1:1 原始像素：按视频的原始像素尺寸居中，只有超出容器才等比缩小
        if (native) {
            var nw = srcW.toFloat()
            var nh = srcH.toFloat()
            if (nw > containerW || nh > containerH) {
                val s = minOf(containerW.toFloat() / nw, containerH.toFloat() / nh)
                nw *= s
                nh *= s
            }
            val nl = (containerW - nw) / 2f
            val nt = (containerH - nh) / 2f
            return ContentRect(nl, nt, nl + nw, nt + nh)
        }

        val srcAspect = srcW.toFloat() / srcH.toFloat()
        val dstAspect = containerW.toFloat() / containerH.toFloat()
        var w = containerW.toFloat()
        var h = containerH.toFloat()
        if (srcAspect > dstAspect) {
            // 视频更宽：按宽度铺满，上下留黑边
            h = containerW / srcAspect
        } else {
            // 视频更高：按高度铺满，左右留黑边
            w = containerH * srcAspect
        }
        val left = (containerW - w) / 2f
        val top = (containerH - h) / 2f
        return ContentRect(left, top, left + w, top + h)
    }

    /**
     * 把父容器坐标系中的点换算为视频内容内的归一化坐标。
     *
     * @return [0,1] 区间的坐标；点落在视频内容之外时返回 null（该点属于黑边，忽略）
     */
    fun normalize(px: Float, py: Float, content: ContentRect): Pair<Float, Float>? {
        if (content.width <= 0f || content.height <= 0f) return null
        if (!content.contains(px, py)) return null
        val nx = ((px - content.left) / content.width).coerceIn(0f, 1f)
        val ny = ((py - content.top) / content.height).coerceIn(0f, 1f)
        return nx to ny
    }

    /**
     * 用逆矩阵把"显示坐标"反变换回"视频内容坐标"。
     *
     * 当 Surface 存在额外变换（例如 TextureView 的 SurfaceTexture 变换、
     * 或 SurfaceHolder 的 buffer 变换）时，原始触摸坐标与视频内容坐标之间
     * 存在一次线性变换，这里用 Matrix.invert 反变换回去。
     *
     * @param inverseMatrix 已经 invert 过的变换矩阵
     * @return 反变换后的点；矩阵不可逆时返回 null
     */
    fun applyInverseMatrix(point: FloatArray, inverseMatrix: Matrix): FloatArray? {
        if (!inverseMatrix.isIdentity && !inverseMatrix.invert(inverseMatrix)) {
            return null
        }
        val values = FloatArray(9)
        inverseMatrix.getValues(values)
        return applyAffine(point, values)
    }

    /**
     * 3x3 仿射矩阵（行优先，与 android.graphics.Matrix.getValues 的布局一致）反变换。
     * 单独抽出来是为了可以在纯 JVM 单元测试里验证。
     */
    fun applyAffine(point: FloatArray, m: FloatArray): FloatArray {
        val x = point[0]
        val y = point[1]
        return floatArrayOf(
            m[0] * x + m[1] * y + m[2],
            m[3] * x + m[4] * y + m[5]
        )
    }
}
