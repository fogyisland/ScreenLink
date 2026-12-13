package com.screenlink.android.record

/**
 * 录制画面的尺寸 / 码率换算（**纯函数**，可以直接单测）。
 *
 * 为什么不按平板的原始分辨率录：
 *   平板是 3048×2032，原样编码一小时的 mp4 能到好几个 GB，
 *   而这里录的是"别人在电脑上干了什么" —— 看得清文字就够，
 *   不需要 1:1 的原始像素。把长边压到 1920 后，同样时长只有原来
 *   约 40% 的体积，回看、拷到电脑都轻松得多。
 *
 * ⚠️ MediaCodec / VirtualDisplay 都要求宽高是**偶数**（H.264 的 4:2:0 采样），
 *    奇数会直接 configure 失败，所以这里统一向下取偶。
 */
object RecorderSizing {

    /**
     * 长边上限（像素）。
     *
     * 为什么是 1280 而不是 1920：
     *   平板是 3048×2032，1920 长边一帧要转换 246 万像素，
     *   实测只能跑 10fps（目标 15fps），而且文件 22 秒就到 2.1 MB。
     *   1280 长边一帧 109 万像素 → 转换耗时降到 45%，能跑满 15fps，
     *   文字在 1280 宽下依然清楚（回看"别人点了什么"完全够用）。
     *   分辨率再高只是让 mp4 更大、更难拷走，对回看没有帮助。
     */
    const val MAX_LONG_SIDE = 1280

    /** 目标帧率。 */
    const val FPS = 30

    /** 每像素每帧多少 bit（0.08 大致对应"屏幕内容"的良好观感）。 */
    private const val BITS_PER_PIXEL = 0.08f

    private const val MIN_BITRATE = 2_000_000
    private const val MAX_BITRATE = 12_000_000

    /** 向下取偶（且至少 2）。 */
    fun even(v: Int): Int {
        val n = if (v < 2) 2 else v
        return n - (n and 1)
    }

    /**
     * 按屏幕尺寸算出录制尺寸（长边不超过 [MAX_LONG_SIDE]）。
     *
     * @return `intArrayOf(width, height)`，永远是偶数、且比例保持。
     */
    fun fit(screenW: Int, screenH: Int, maxLongSide: Int = MAX_LONG_SIDE): IntArray {
        val w = if (screenW < 2) 2 else screenW
        val h = if (screenH < 2) 2 else screenH
        val longSide = maxOf(w, h)
        if (longSide <= maxLongSide) return intArrayOf(even(w), even(h))

        val scale = maxLongSide.toFloat() / longSide
        val outW = even((w * scale).toInt())
        val outH = even((h * scale).toInt())
        return intArrayOf(outW, outH)
    }

    /** 按尺寸算码率（bps），夹在 2~12 Mbps 之间。 */
    fun bitrate(width: Int, height: Int, fps: Int = FPS): Int {
        val raw = (width.toFloat() * height.toFloat() * fps.toFloat() * BITS_PER_PIXEL).toInt()
        return raw.coerceIn(MIN_BITRATE, MAX_BITRATE)
    }

    /**
     * 录制文件名的默认前缀（带开始时刻）。
     *
     * 用 `yyyyMMdd_HHmmss` 而不是 epoch：用户在文件管理器里一眼知道是哪天的。
     */
    fun baseName(year: Int, month: Int, day: Int, hour: Int, minute: Int, second: Int): String =
        String.format(
            java.util.Locale.US,
            "ScreenLink_%04d%02d%02d_%02d%02d%02d",
            year, month, day, hour, minute, second
        )
}
