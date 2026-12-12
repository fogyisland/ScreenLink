package com.screenlink.android.protocol

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * 文件传输（FileBegin / FileChunk / FileEnd / FileAck）与 C# 端
 * （windows/ScreenLink.Windows.Core/Protocol/Protocol.cs）逐字节对齐的验证。
 *
 * 和 [DisplayListCrossLangTest] 同一套逻辑：这里的十六进制是 C# 端
 * `ProtocolCodec.BuildFileBegin` / `BuildFileAck` 的**真实输出**，
 * 不是手写的 —— 手写的字节证明不了任何事。
 */
class FileTransferCrossLangTest {

    private fun hexToBytes(hex: String): ByteArray {
        val clean = hex.replace(" ", "")
        require(clean.length % 2 == 0) { "hex 长度必须是偶数" }
        return ByteArray(clean.length / 2) { i ->
            clean.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
    }

    /** C# ProtocolCodec.BuildFileBegin("test.txt", 9) 的真实输出。 */
    private val csharpFileBegin =
        "0800" +   // nameLen = 8（u16 LE）
        "746573742e747874" + // "test.txt" 的 UTF-8
        "09000000" // totalSize = 9（u32 LE）

    /** C# ProtocolCodec.BuildFileAck("") 的真实输出 —— 也用来表示「没保存成功」。 */
    private val csharpFileAckEmpty = "0000" // savedPathLen = 0（u16 LE）

    /** C# ProtocolCodec.BuildFileAck("t.txt") 的真实输出。 */
    private val csharpFileAck = "0500" + "742e747874" // savedPathLen=5（u16 LE）+ "t.txt"

    @Test
    fun `空路径的 FileAck 两端字节一致（失败语义）`() {
        // 协议里没有专门的 NACK —— 「savedPath 为空」就是"没收下"（磁盘满 /
        // 写失败 / 名字被拒）。两端都必须能构造 + 解析出这个空串，否则
        // 失败态根本传不回去（平板会一直等到 120 秒超时）。
        assertArrayEquals(hexToBytes(csharpFileAckEmpty), buildFileAck(""))

        val parsed = parseFileAck(hexToBytes(csharpFileAckEmpty))
        assertEquals("空路径必须解析成空串（而不是 null / 崩掉）", "", parsed?.savedPath)
        assertEquals("", parsed?.reqId)
    }

    @Test
    fun `带 reqId 的空路径 Ack 也能解析`() {
        // PC 请求下载失败时：savedPath="" + reqId 非空 —— 平板要靠 reqId 配对
        val payload = buildFileAck("", "pcf123")
        val parsed = parseFileAck(payload)
        assertEquals("", parsed?.savedPath)
        assertEquals("pcf123", parsed?.reqId)
    }

    @Test
    fun `C# BuildFileBegin 的字节能被 Kotlin buildFileBegin 一致产出`() {
        assertArrayEquals(hexToBytes(csharpFileBegin), buildFileBegin("test.txt", 9))
    }

    @Test
    fun `C# BuildFileAck 的字节能被 Kotlin buildFileAck 一致产出`() {
        assertArrayEquals(hexToBytes(csharpFileAck), buildFileAck("t.txt"))
    }

    @Test
    fun `File 消息走完整帧往返`() {
        // Begin -> Chunk -> End -> Ack：每条消息都带 type + length + payload
        val begin = buildFrame(MsgType.FILE_BEGIN, buildFileBegin("a.png", 4))
        assertEquals(MsgType.FILE_BEGIN, begin[0].toInt() and 0xFF)
        assertEquals(5 + buildFileBegin("a.png", 4).size, begin.size)

        val chunkPayload = ByteArray(3) { it.toByte() }
        val chunk = buildFrame(MsgType.FILE_CHUNK, chunkPayload)
        assertEquals(MsgType.FILE_CHUNK, chunk[0].toInt() and 0xFF)

        val end = buildFrame(MsgType.FILE_END, ByteArray(0))
        assertEquals(MsgType.FILE_END, end[0].toInt() and 0xFF)
        assertEquals(5, end.size)

        val ackPayload = buildFileAck("/sdcard/Download/x.bin")
        val ack = buildFrame(MsgType.FILE_ACK, ackPayload)
        assertEquals(MsgType.FILE_ACK, ack[0].toInt() and 0xFF)
    }
}
