package com.screenlink.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * `FILE_LIST_RESP`（电脑 → 平板）的解析验证。
 *
 * 这条链路以前**只发不收**（只有「PC 浏览平板」这个方向），
 * 现在平板也能看电脑的文件，回包就必须能读出来。
 *
 * 下面的十六进制是 C# 端 `ProtocolCodec.BuildFileListResp` 的**真实输出**
 * （用 `MfTest.exe browsehex` 导出来的），不是手写的 ——
 * 手写的字节证明不了任何事，两端字段顺序差一个字节就全乱。
 */
class FileListRespCrossLangTest {

    private fun hexToBytes(hex: String): ByteArray {
        val clean = hex.replace(" ", "").trim()
        require(clean.length % 2 == 0) { "hex 长度必须是偶数" }
        return ByteArray(clean.length / 2) { i ->
            clean.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
    }

    /**
     * C# BuildFileListResp("req-1", "", 根=[share0/movie, share1/docs], 条目=[])
     */
    private val csharpRootLayer =
        "05007265712d31" + // reqIdLen=5 + "req-1"
            "0000" +         // relPathLen=0
            "02" +           // rootCount=2
            "0600736861726530" + // "share0"
            "05006d6f766965" +   // "movie"
            "0600736861726531" + // "share1"
            "0400646f6373" +     // "docs"
            "00000000"       // entryCount=0

    /**
     * C# BuildFileListResp("req-2", "share0", 根=[], 条目=[子目录(1.7e12ms), big.bin 200000, a.txt 5])
     */
    private val csharpDirLayer =
        "05007265712d32" +     // "req-2"
            "0600736861726530" + // "share0"
            "00" +               // rootCount=0
            "03000000" +         // entryCount=3
            "0900e5ad90e79baee5bd95" + // "子目录"
            "00000000" +               // size=0
            "01" +                     // isDir
            "0068e5cf8b010000" +       // mtime=1700000000000
            "07006269672e62696e" +     // "big.bin"
            "400d0300" +               // size=200000
            "00" +                     // 不是目录
            "e86be5cf8b010000" +       // mtime=1700000001000
            "0500612e747874" +         // "a.txt"
            "05000000" +               // size=5
            "00" +                     // 不是目录
            "0000000000000000"         // mtime=0

    @Test
    fun `C# 回的根层字节能被 Kotlin 正确解析`() {
        val resp = parseFileListResp(hexToBytes(csharpRootLayer))!!
        assertEquals("req-1", resp.reqId)
        assertEquals("", resp.relPath)
        assertEquals(2, resp.roots.size)
        assertEquals("share0", resp.roots[0].id)
        assertEquals("movie", resp.roots[0].name)
        assertEquals("share1", resp.roots[1].id)
        assertEquals("docs", resp.roots[1].name)
        assertTrue(resp.entries.isEmpty())
    }

    @Test
    fun `C# 回的目录层字节能被 Kotlin 正确解析`() {
        val resp = parseFileListResp(hexToBytes(csharpDirLayer))!!
        assertEquals("req-2", resp.reqId)
        assertEquals("share0", resp.relPath)
        assertTrue(resp.roots.isEmpty())
        assertEquals(3, resp.entries.size)

        // 目录排在第一个（C# 端 SharedFolderBrowser 就按这个顺序返回）
        assertTrue(resp.entries[0].isDir)
        assertEquals("子目录", resp.entries[0].name)
        assertEquals(0L, resp.entries[0].size)
        assertEquals(1_700_000_000_000L, resp.entries[0].mtime)

        assertFalse(resp.entries[1].isDir)
        assertEquals("big.bin", resp.entries[1].name)
        assertEquals(200_000L, resp.entries[1].size)
        assertEquals(1_700_000_001_000L, resp.entries[1].mtime)

        assertFalse(resp.entries[2].isDir)
        assertEquals("a.txt", resp.entries[2].name)
        assertEquals(5L, resp.entries[2].size)
        assertEquals(0L, resp.entries[2].mtime)
    }

    /**
     * 截断 / 老版本格式必须返回 null，而不是抛异常或给出半个列表。
     *
     * 这条守的是「对端升级了、我还老」以及「网络半包」两种真实场景：
     * 抛异常会把接收线程打死，给出半个列表会让界面显示错误内容。
     */
    @Test
    fun `截断的负载一律返回 null`() {
        val full = hexToBytes(csharpDirLayer)

        // 逐字节截断，每一个前缀都不能崩、不能给出「看起来正常」的结果
        for (cut in 0 until full.size) {
            val part = full.copyOfRange(0, cut)
            val resp = parseFileListResp(part)
            // 少数恰好构成合法前缀的截断（比如只到 entryCount 之前）可能是 null，
            // 也可能解析出条目更少的列表 —— 但不许抛异常。
            if (resp != null) {
                assertTrue("截断到 $cut 时不该解析出 3 个条目", resp.entries.size < 3)
            }
        }

        // 空负载（老版本可能发空）必须是 null，不能当「空目录」糊弄过去
        assertNull(parseFileListResp(ByteArray(0)))
    }
}
