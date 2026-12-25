package com.screenlink.android.codec

import android.content.Context
import android.media.MediaFormat

/**
 * 色彩模式（2026-12-25 加）。
 *
 * **为什么需要**：实测这台平板**不认码流 VUI 里的 matrix**，
 * 也不认 MediaFormat 的 KEY_COLOR_STANDARD —— 送 BT.709 和送 BT.601 结果几乎一样，
 * 疑似显示管线固定按"BT.601 + 有限范围"还原 ⇒ 饱和色被拉灰（红发橙、绿发黄）。
 *
 * 这个枚举让用户**逐个试**，用实测找出哪种声明能解对。
 *
 * ⚠️ 改完要**重建解码器**才生效（服务那边重连即可）。
 */
enum class ColorMode(val key: String) {
    /** 跟随码流：BT.709 + 全范围（Windows 端现在送的就是这个）。 */
    FollowStream("auto"),

    /** BT.601 + 全范围。 */
    Bt601Full("bt601_full"),

    /** BT.709 + 有限范围（16~235）。 */
    Bt709Limited("bt709_limited"),

    /** BT.601 + 有限范围（16~235）—— 很多设备的默认。 */
    Bt601Limited("bt601_limited"),

    /** 什么都不声明，交给解码端/显示管线自己的默认。 */
    Unspecified("unspecified");

    companion object {
        private const val PREFS = "screenlink_color_mode"
        private const val KEY = "mode"

        fun current(ctx: Context): ColorMode {
            val v = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                .getString(KEY, FollowStream.key) ?: FollowStream.key
            return entries.firstOrNull { it.key == v } ?: FollowStream
        }

        fun set(ctx: Context, mode: ColorMode) {
            ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
                .putString(KEY, mode.key).apply()
        }

        /**
         * 把色彩声明写进 MediaFormat。
         *
         * [Unspecified] 会把三个 KEY_COLOR_* 全删掉 → 解码端/显示管线用自己的默认。
         */
        fun apply(format: MediaFormat, mode: ColorMode) {
            when (mode) {
                FollowStream -> {
                    format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_FULL)
                    format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
                    format.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
                }
                Bt601Full -> {
                    format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_FULL)
                    format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT601_NTSC)
                    format.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
                }
                Bt709Limited -> {
                    format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
                    format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
                    format.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
                }
                Bt601Limited -> {
                    format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
                    format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT601_NTSC)
                    format.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
                }
                // 不声明：MediaFormat 新建时根本没设过这三个键
                // → 解码端/显示管线用自己的默认（往往就是 BT.601 + 有限范围）。
                Unspecified -> Unit
            }
        }
    }
}
