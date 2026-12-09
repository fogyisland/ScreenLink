package com.screenlink.android.ui

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/**
 * 文件面板里「大小」这一列的格式。
 *
 * 重点盯边界：1023/1024、1MB-1/1MB 这些位置差一位就会显示成
 * 「1024.0 KB」或者「0.0 KB」这种看着很怪的值。
 */
class FileSizeTest {

    @Test
    fun `小于 1KB 按字节显示`() {
        assertEquals("0 B", FileSize.format(0))
        assertEquals("1 B", FileSize.format(1))
        assertEquals("1023 B", FileSize.format(1023))
    }

    @Test
    fun `1024 起换成 KB`() {
        assertEquals("1.0 KB", FileSize.format(1024))
        assertEquals("1.5 KB", FileSize.format(1536))
        assertEquals("1023.9 KB", FileSize.format(1024L * 1024 - 102))
    }

    @Test
    fun `1MB 起换成 MB`() {
        assertEquals("1.0 MB", FileSize.format(1024L * 1024))
        assertEquals("16.6 MB", FileSize.format(17_400_000))
    }

    @Test
    fun `1GB 起换成 GB`() {
        assertEquals("1.00 GB", FileSize.format(1024L * 1024 * 1024))
        assertEquals("2.50 GB", FileSize.format((2.5 * 1024 * 1024 * 1024).toLong()))
    }

    @Test
    fun `负数（SAF 拿不到大小）返回 null`() {
        assertNull(FileSize.format(-1))
        assertNull(FileSize.format(Long.MIN_VALUE))
    }
}