package com.screenlink.android.ui

import java.util.Locale

/**
 * 文件大小的显示格式（文件面板用）。
 *
 * 放在 ui 包而不是 MainActivity 里，是为了能单测 —— 这里的边界很容易写错
 * （1023 B / 1024 B 到底显示 KB 还是 B），单测能盯住。
 *
 * 负数（SAF 拿不到 SIZE / 目录）返回 `null`，交给调用方换成「—」之类的占位符，
 * 这样这个函数保持纯计算、不依赖 Context 取字符串。
 */
object FileSize {

    fun format(bytes: Long): String? {
        if (bytes < 0) return null
        if (bytes < 1024) return "$bytes B"
        if (bytes < 1024 * 1024) return String.format(Locale.US, "%.1f KB", bytes / 1024.0)
        if (bytes < 1024L * 1024 * 1024) {
            return String.format(Locale.US, "%.1f MB", bytes / (1024.0 * 1024))
        }
        return String.format(Locale.US, "%.2f GB", bytes / (1024.0 * 1024 * 1024))
    }
}