package com.screenlink.android.session

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 「连过的电脑」历史记录的编解码测试。
 *
 * 为什么单独测：这段逻辑是**纯函数**（不碰 Android API），
 * 所以能在 JVM 上直接跑 —— 不用真机、不用 Robolectric。
 */
class HistoryCodecTest {

    @Test
    fun `空文本解析出空列表`() {
        assertEquals(emptyList<HistoryEntry>(), HistoryCodec.decode(null))
        assertEquals(emptyList<HistoryEntry>(), HistoryCodec.decode(""))
    }

    @Test
    fun `编解码往返`() {
        val list = listOf(
            HistoryEntry("192.168.31.193", 5000, 1700000000000L, "书房主机"),
            HistoryEntry("192.168.31.210", 6000, 1700000001000L, "办公机"),
        )
        val decoded = HistoryCodec.decode(HistoryCodec.encode(list))
        assertEquals(list, decoded)
    }

    @Test
    fun `标题里的制表符和换行不会把一条拆成两条`() {
        val list = listOf(
            HistoryEntry("h1", 5000, 1L, "标题\t带\t制表符"),
            HistoryEntry("h2", 5000, 2L, "标题\n带\n换行"),
        )
        val decoded = HistoryCodec.decode(HistoryCodec.encode(list))
        assertEquals(2, decoded.size)
        assertEquals("标题\t带\t制表符", decoded[0].title)
        assertEquals("标题\n带\n换行", decoded[1].title)
    }

    @Test
    fun `反斜杠能正确往返`() {
        val list = listOf(HistoryEntry("h1", 5000, 1L, "路径 C:\\Windows"))
        val decoded = HistoryCodec.decode(HistoryCodec.encode(list))
        assertEquals("路径 C:\\Windows", decoded[0].title)
    }

    @Test
    fun `坏数据被跳过而不是整个列表崩掉`() {
        val text = "h1\t5000\t100\n" +      // 正常
                "坏行没有制表符\n" +            // 字段不够
                "h2\t不是数字\t200\n" +         // 端口不是数字
                "h3\t99999\t300\n" +            // 端口越界
                "\t5000\t400\n" +               // 主机名为空
                "h4\t5000\t500\t标题\n"         // 正常（带标题）
        val decoded = HistoryCodec.decode(text)
        assertEquals(2, decoded.size)
        assertEquals("h1", decoded[0].host)
        assertEquals("h4", decoded[1].host)
        assertEquals("标题", decoded[1].title)
    }

    @Test
    fun `合并新记录会顶到最前并去掉旧的同一条`() {
        var list = listOf(
            HistoryEntry("a", 5000, 1L, "A"),
            HistoryEntry("b", 5000, 2L, "B"),
        )
        list = HistoryCodec.merge(list, HistoryEntry("a", 5000, 3L, "A2"))
        assertEquals(2, list.size)
        assertEquals("a", list[0].host)
        assertEquals("A2", list[0].title)
        assertEquals("b", list[1].host)
    }

    @Test
    fun `合并时主机名大小写不敏感`() {
        var list = listOf(HistoryEntry("PC-Study", 5000, 1L, "旧"))
        list = HistoryCodec.merge(list, HistoryEntry("pc-study", 5000, 2L, "新"))
        assertEquals(1, list.size)
        assertEquals("新", list[0].title)
    }

    @Test
    fun `端口不同算两条`() {
        var list = listOf(HistoryEntry("h", 5000, 1L, ""))
        list = HistoryCodec.merge(list, HistoryEntry("h", 6000, 2L, ""))
        assertEquals(2, list.size)
    }

    @Test
    fun `超过上限时截掉最老的`() {
        var list = emptyList<HistoryEntry>()
        for (i in 1..(HistoryCodec.MAX_ENTRIES + 10)) {
            list = HistoryCodec.merge(list, HistoryEntry("h$i", 5000, i.toLong(), ""))
        }
        assertEquals(HistoryCodec.MAX_ENTRIES, list.size)
        // 最新的在最前
        assertEquals("h${HistoryCodec.MAX_ENTRIES + 10}", list[0].host)
    }

    @Test
    fun `删除指定条目`() {
        val list = listOf(
            HistoryEntry("a", 5000, 1L, ""),
            HistoryEntry("b", 6000, 2L, ""),
        )
        val left = HistoryCodec.remove(list, "a", 5000)
        assertEquals(1, left.size)
        assertEquals("b", left[0].host)
    }

    @Test
    fun `显示地址在默认端口时不重复写端口`() {
        // 默认端口现在是 50000（见 ProtocolPorts.TCP）—— 用默认端口时只显示主机名
        assertEquals("192.168.1.5", HistoryEntry("192.168.1.5", 50000, 0L).display())
        assertEquals("192.168.1.5:6000", HistoryEntry("192.168.1.5", 6000, 0L).display())
    }
}
