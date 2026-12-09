package com.screenlink.android.ui

import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * 接收文件重名时的改名规则。
 *
 * 这条规则写错的后果是**悄悄覆盖用户已有的文件**（比崩溃更难被发现），
 * 所以边界（无扩展名 / 多个点 / 隐藏文件 / 大小写）都要盯住。
 */
class UniqueNameTest {

    private fun picker(vararg taken: String): (String) -> Boolean {
        val set = taken.toSet()
        return { it in set }
    }

    @Test
    fun `没重名就原样返回`() {
        assertEquals("a.txt", UniqueName.pick("a.txt", picker()))
        assertEquals("a.txt", UniqueName.pick("a.txt", picker("b.txt")))
    }

    @Test
    fun `重名加序号，扩展名留在最后`() {
        assertEquals("a (1).txt", UniqueName.pick("a.txt", picker("a.txt")))
        assertEquals("a (2).txt", UniqueName.pick("a.txt", picker("a.txt", "a (1).txt")))
    }

    @Test
    fun `没有扩展名也能加序号`() {
        assertEquals("README (1)", UniqueName.pick("README", picker("README")))
    }

    @Test
    fun `多个点只认最后一个当扩展名`() {
        assertEquals("a.tar (1).gz", UniqueName.pick("a.tar.gz", picker("a.tar.gz")))
    }

    @Test
    fun `隐藏文件不把开头的点当扩展名`() {
        assertEquals(".bashrc (1)", UniqueName.pick(".bashrc", picker(".bashrc")))
    }

    @Test
    fun `序号从 1 开始递增，跳过已占用的`() {
        val taken = picker("x.jpg", "x (1).jpg", "x (2).jpg", "x (4).jpg")
        assertEquals("x (3).jpg", UniqueName.pick("x.jpg", taken))
    }

    @Test
    fun `中文文件名也能正常追加`() {
        assertEquals("照片 (1).jpg", UniqueName.pick("照片.jpg", picker("照片.jpg")))
    }
}
