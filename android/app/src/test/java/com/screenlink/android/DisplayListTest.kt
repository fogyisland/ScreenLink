package com.screenlink.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 显示器列表（主屏 / 副屏）的协议编解码自检。
 *
 * 这条链路横跨两端：C# 端编码 → 网络 → Kotlin 端解码，
 * 字段顺序错一个字节就全乱，所以两边必须对得上。
 */
class DisplayListTest {

    @Test
    fun `解析空列表`() {
        val payload = PayloadWriter(4).u32(0).toByteArray()
        assertEquals(emptyList<DisplayEntry>(), parseDisplayList(payload))
    }

    @Test
    fun `解析载荷太短时返回空列表`() {
        assertEquals(emptyList<DisplayEntry>(), parseDisplayList(ByteArray(0)))
        assertEquals(emptyList<DisplayEntry>(), parseDisplayList(byteArrayOf(1, 2, 3)))
    }

    @Test
    fun `解析一个显示器`() {
        val name = "\\\\.\\DISPLAY1"
        val payload = PayloadWriter(64)
            .u32(1)                 // count
            .u32(0)                 // index
            .i32(0)                 // left
            .i32(0)                 // top
            .u32(1920)              // width
            .u32(1080)              // height
            .u8(1)                  // flags: isPrimary
            .u16(name.length)
            .bytes(name.toByteArray(Charsets.UTF_8))
            .toByteArray()

        val list = parseDisplayList(payload)
        assertEquals(1, list.size)
        val d = list[0]
        assertEquals(0, d.index)
        assertEquals(0, d.left)
        assertEquals(0, d.top)
        assertEquals(1920, d.width)
        assertEquals(1080, d.height)
        assertTrue(d.isPrimary)
        assertEquals(name, d.deviceName)
        // display() 是**语言无关**的日志串（界面文案在 MainActivity 里用资源拼）
        assertEquals("primary · 1920×1080", d.display())
    }

    @Test
    fun `解析主屏加副屏`() {
        fun displayItem(
            index: Int, left: Int, top: Int, w: Int, h: Int, primary: Boolean, name: String
        ): ByteArray = PayloadWriter(64)
            .u32(index.toLong()).i32(left).i32(top).u32(w.toLong()).u32(h.toLong())
            .u8(if (primary) 1 else 0)
            .u16(name.toByteArray(Charsets.UTF_8).size)
            .bytes(name.toByteArray(Charsets.UTF_8))
            .toByteArray()

        val payload = PayloadWriter(128)
            .u32(2)
            .bytes(displayItem(0, 0, 0, 1920, 1080, true, "\\\\.\\DISPLAY1"))
            .bytes(displayItem(1, 1920, -200, 2560, 1440, false, "\\\\.\\DISPLAY2"))
            .toByteArray()

        val list = parseDisplayList(payload)
        assertEquals(2, list.size)
        assertTrue(list[0].isPrimary)
        assertEquals("primary · 1920×1080", list[0].display())
        assertTrue(!list[1].isPrimary)
        assertEquals("secondary · 2560×1440", list[1].display())
        assertEquals(1920, list[1].left)
        assertEquals(-200, list[1].top)
        assertEquals("\\\\.\\DISPLAY2", list[1].deviceName)
    }

    @Test
    fun `构造 SelectDisplay 负载`() {
        // 普通显示器
        val p = buildSelectDisplay(1)
        assertEquals(4, p.size)
        assertEquals(1L, PayloadReader(p).u32())

        // -1 = 整个虚拟桌面
        val all = buildSelectDisplay(-1)
        assertEquals(0xFFFFFFFFL, PayloadReader(all).u32())
    }
}
