package com.screenlink.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 相对路径的安全解析（[BrowsePath]）。
 *
 * 这是**跨端输入**：路径是对方（PC 或平板）发过来的，必须当不可信处理。
 * `..` / 斜杠 / 空段任何一个漏放，对端就能顺着 App 目录爬到别的应用的数据里。
 *
 * 以前这段逻辑藏在 `FileBrowser` 的 companion object 里，而 `FileBrowser`
 * 需要 `Context` → JVM 单测里构造不出来 → **最关键的安全规则一直没有测试**。
 */
class BrowsePathTest {

    @Test
    fun `根路径与空串都解析成空列表`() {
        assertEquals(emptyList<String>(), BrowsePath.split(""))
        assertEquals(emptyList<String>(), BrowsePath.split("/"))
        assertEquals(emptyList<String>(), BrowsePath.split("///"))
        assertEquals(emptyList<String>(), BrowsePath.split("  "))
    }

    @Test
    fun `正常路径按斜杠切开`() {
        assertEquals(listOf("share0", "子目录", "a.bin"), BrowsePath.split("share0/子目录/a.bin"))
        // 首尾多余的斜杠会被去掉（界面拼路径时容易多带一个）
        assertEquals(listOf("share0", "movie"), BrowsePath.split("/share0/movie/"))
    }

    @Test
    fun `上跳符号一律拒掉`() {
        assertNull(BrowsePath.split(".."))
        assertNull(BrowsePath.split("../etc"))
        assertNull(BrowsePath.split("recv/../../../data/data/com.other.app"))
        assertNull(BrowsePath.split("share0/../share1"))
        assertNull(BrowsePath.split("a/./b"))
    }

    @Test
    fun `段里带斜杠或反斜杠一律拒掉`() {
        // 反斜杠在 Windows 上也是分隔符 —— 对端可能发过来
        assertNull(BrowsePath.split("recv\\..\\.."))
        assertNull(BrowsePath.split("a\\b"))
        assertNull(BrowsePath.split("a/b\\c"))
    }

    @Test
    fun `NUL 字节拒掉`() {
        assertNull(BrowsePath.split("recv/a\u0000.bin"))
    }

    @Test
    fun `空段拒掉`() {
        // "a//b" 切出来有个空段 → 整条拒掉（不能把空段当成"当前目录"放过去）
        assertNull(BrowsePath.split("a//b"))
    }

    @Test
    fun `isSafeSegment 与 split 的判断一致`() {
        assertTrue(BrowsePath.isSafeSegment("movie"))
        assertTrue(BrowsePath.isSafeSegment("中文目录"))
        assertTrue(BrowsePath.isSafeSegment("..hidden"))   // 只有**恰好**是 .. 才算越界
        assertFalse(BrowsePath.isSafeSegment(".."))
        assertFalse(BrowsePath.isSafeSegment("."))
        assertFalse(BrowsePath.isSafeSegment(""))
        assertFalse(BrowsePath.isSafeSegment("a/b"))
    }
}
