package com.screenlink.android

import com.screenlink.android.protocol.FrameReader
import com.screenlink.android.protocol.InputKind
import com.screenlink.android.protocol.MsgType
import com.screenlink.android.protocol.PayloadReader
import com.screenlink.android.protocol.PayloadWriter
import com.screenlink.android.protocol.PROTOCOL_VERSION
import com.screenlink.android.protocol.buildFileAck
import com.screenlink.android.protocol.buildFileBegin
import com.screenlink.android.protocol.buildFrame
import com.screenlink.android.protocol.parsePingId
import com.screenlink.android.protocol.parseSessionList
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream

/**
 * 协议编解码单元测试：逐字节核对 docs/PROTOCOL.md 里定义的布局。
 */
class ProtocolTest {

    @Test
    fun `帧头是 type 加小端 length`() {
        val frame = buildFrame(MsgType.PING, ByteArray(3) { 0x11 })
        assertEquals(5 + 3, frame.size)
        assertEquals(MsgType.PING, frame[0].toInt() and 0xFF)
        // length = 3, u32 LE
        assertEquals(3, frame[1].toInt() and 0xFF)
        assertEquals(0, frame[2].toInt() and 0xFF)
        assertEquals(0, frame[3].toInt() and 0xFF)
        assertEquals(0, frame[4].toInt() and 0xFF)
        assertEquals(0x11, frame[5].toInt() and 0xFF)
    }

    @Test
    fun `帧可以往返读取`() {
        val payload = PayloadWriter().u32(0xDEADBEEFL).bytes(byteArrayOf(1, 2, 3)).toByteArray()
        val buf = ByteArrayOutputStream()
        buf.write(buildFrame(MsgType.VIDEO_PARAMS, payload))
        buf.write(buildFrame(MsgType.BYE, ByteArray(0)))

        val reader = FrameReader(ByteArrayInputStream(buf.toByteArray()))
        val f1 = reader.readFrame()!!
        assertEquals(MsgType.VIDEO_PARAMS, f1.type)
        val r = PayloadReader(f1.payload)
        assertEquals(0xDEADBEEFL, r.u32())
        assertArrayEquals(byteArrayOf(1, 2, 3), r.bytes(3))
        assertEquals(0, r.remaining)

        val f2 = reader.readFrame()!!
        assertEquals(MsgType.BYE, f2.type)
        assertEquals(0, f2.payload.size)
        // EOF
        assertNull(reader.readFrame())
    }

    @Test
    fun `Hello 的 payload 是 version 加 flags`() {
        val p = PayloadWriter().u32(1).u32(1).toByteArray()
        assertEquals(8, p.size)
        val r = PayloadReader(p)
        assertEquals(1L, r.u32())
        assertEquals(1L, r.u32())
    }

    @Test
    fun `FileBegin 的 payload 是 nameLen utf8 name 加 totalSize`() {
        // C# ProtocolCodec.BuildFileBegin: nameLen:u16 + utf8(name) + totalSize:u32（小端，无填充）
        val p = buildFileBegin("test.txt", 9)
        assertEquals(2 + 8 + 4, p.size)

        val r = PayloadReader(p)
        assertEquals(8, r.u16())
        assertEquals("test.txt", r.utf8(8))
        assertEquals(9L, r.u32())
        assertEquals(0, r.remaining)
    }

    @Test
    fun `FileAck 的 payload 是 savedPathLen 加 utf8 savedPath`() {
        val p = buildFileAck("t.txt")
        assertEquals(2 + 5, p.size)

        val r = PayloadReader(p)
        assertEquals(5, r.u16())
        assertEquals("t.txt", r.utf8(5))
        assertEquals(0, r.remaining)
    }

    @Test
    fun `FileBegin 的 payload 与 C# 端 BuildFileBegin 逐字节一致`() {
        // C# BuildFileBegin("test.txt", 9) 的真实输出：
        //   nameLen=8 (u16 LE) + "test.txt" utf8 + totalSize=9 (u32 LE)
        // = "0800" + "746573742e747874" + "09000000"
        val expected = hexToBytes("0800746573742e74787409000000")
        assertArrayEquals(expected, buildFileBegin("test.txt", 9))
    }

    @Test
    fun `FileAck 的 payload 与 C# 端 BuildFileAck 逐字节一致`() {
        // C# BuildFileAck("t.txt") = savedPathLen=5 (u16 LE) + "t.txt" utf8
        // = "0500" + "742e747874"
        val expected = hexToBytes("0500742e747874")
        assertArrayEquals(expected, buildFileAck("t.txt"))
    }

    private fun hexToBytes(hex: String): ByteArray {
        val clean = hex.replace(" ", "")
        require(clean.length % 2 == 0) { "hex 长度必须是偶数" }
        return ByteArray(clean.length / 2) { i ->
            clean.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
    }

    @Test
    fun `StreamConfig 的 payload 布局与协议一致`() {
        val title = "屏幕 1"
        val p = PayloadWriter()
            .u32(1920).u32(1080).u32(30)
            .u8(2)          // sourceKind
            .i32(-100).i32(50)  // originX/originY
            .u32(1920).u32(1080) // regionW/regionH
            .utf8(title)
            .toByteArray()

        val r = PayloadReader(p)
        assertEquals(1920L, r.u32())
        assertEquals(1080L, r.u32())
        assertEquals(30L, r.u32())
        assertEquals(2, r.u8())
        assertEquals(-100, r.i32())
        assertEquals(50, r.i32())
        assertEquals(1920L, r.u32())
        assertEquals(1080L, r.u32())
        // 长度前缀是 UTF-8 字节数，不是字符数
        assertEquals(title.toByteArray(Charsets.UTF_8).size, r.u16())
        assertEquals(title, r.utf8(title.toByteArray(Charsets.UTF_8).size))
        assertEquals(0, r.remaining)
    }

    @Test
    fun `Input 的 payload 是 kind 加三个 float`() {
        val p = PayloadWriter().u8(InputKind.DOWN).f32(0.25f).f32(0.5f).f32(1f).toByteArray()
        assertEquals(13, p.size)
        val r = PayloadReader(p)
        assertEquals(InputKind.DOWN, r.u8())
        assertEquals(0.25f, r.f32(), 1e-6f)
        assertEquals(0.5f, r.f32(), 1e-6f)
        assertEquals(1f, r.f32(), 1e-6f)
    }

    @Test
    fun `Ready 的 payload 是 version 加 nameLen 加 name`() {
        val name = "Pixel Tablet"
        val p = PayloadWriter().u32(PROTOCOL_VERSION.toLong()).utf8(name).toByteArray()
        val r = PayloadReader(p)
        // ⚠️ 别把版本号硬编码成字面量：v2 起这行会失败，而它测的是
        //    "Ready 第一段是 version"，不是"version 等于几"。
        assertEquals(PROTOCOL_VERSION.toLong(), r.u32())
        assertEquals(name.toByteArray(Charsets.UTF_8).size, r.u16())
        assertEquals(name, r.utf8(name.length))
    }

    @Test
    fun `Stats 的 payload 是 fps 加 decodeMs`() {
        val p = PayloadWriter().u32(30).f32(2.5f).toByteArray()
        val r = PayloadReader(p)
        assertEquals(30L, r.u32())
        assertEquals(2.5f, r.f32(), 1e-6f)
    }

    @Test
    fun `浮点是小端 IEEE754`() {
        val p = PayloadWriter().f32(1.0f).toByteArray()
        assertArrayEquals(byteArrayOf(0x00, 0x00, 0x80.toByte(), 0x3F), p)
    }

    @Test
    fun `SetOptions 的 payload 是 flags u32 且触摸回传位正确`() {
        // 开启触摸回传
        val on = PayloadWriter().u32(MsgType.OPTION_TOUCH_RETURN.toLong()).toByteArray()
        assertEquals(4, on.size)
        assertEquals(1L, PayloadReader(on).u32())
        assertTrue((PayloadReader(on).u32().toInt() and MsgType.OPTION_TOUCH_RETURN) != 0)

        // 关闭触摸回传
        val off = PayloadWriter().u32(0L).toByteArray()
        assertEquals(4, off.size)
        assertEquals(0L, PayloadReader(off).u32())
        assertTrue((PayloadReader(off).u32().toInt() and MsgType.OPTION_TOUCH_RETURN) == 0)
    }

    @Test
    fun `SetOptions 的消息类型是 0x16`() {
        assertEquals(0x16, MsgType.SET_OPTIONS)
    }

    @Test
    fun `Ready 的 payload 末尾带平板原生分辨率`() {
        val name = "Xiaomi Pad 6S Pro"
        val p = PayloadWriter()
            .u32(PROTOCOL_VERSION.toLong())
            .utf8(name)
            .u32(2032).u32(3048)
            .toByteArray()
        val r = PayloadReader(p)
        assertEquals(PROTOCOL_VERSION.toLong(), r.u32())
        assertEquals(name.toByteArray(Charsets.UTF_8).size, r.u16())
        assertEquals(name, r.utf8(name.length))
        assertEquals(2032L, r.u32())
        assertEquals(3048L, r.u32())
        assertEquals(0, r.remaining)
    }

    @Test
    fun `SessionList 的 payload 布局与协议一致`() {
        // current:u32, count:u32, 然后每项 { id:u32, kind:u8, userLen:u16, user:utf8 }
        val p = PayloadWriter()
            .u32(4)          // current
            .u32(2)          // count
            .u32(3).u8(0).utf8("")            // 控制台会话，用户名为空
            .u32(4).u8(1).utf8("Administrator") // RDP 会话
            .toByteArray()

        val (current, sessions) = parseSessionList(p)
        assertEquals(4, current)
        assertEquals(2, sessions.size)

        assertEquals(3, sessions[0].id)
        assertTrue(sessions[0].isConsole)
        assertEquals("", sessions[0].userName)

        assertEquals(4, sessions[1].id)
        assertTrue(!sessions[1].isConsole)
        assertEquals("Administrator", sessions[1].userName)
    }

    @Test
    fun `SessionList 空列表也能解析`() {
        val p = PayloadWriter().u32(0).u32(0).toByteArray()
        val (current, sessions) = parseSessionList(p)
        assertEquals(0, current)
        assertTrue(sessions.isEmpty())
    }

    @Test
    fun `会话相关消息类型编号正确`() {
        assertEquals(0x17, MsgType.SESSION_LIST)
        assertEquals(0x18, MsgType.SELECT_SESSION)
    }

    @Test
    fun `MsgType name 覆盖全部消息类型`() {
        // 0x1A~0x1E 这几个是后加的消息类型，以前 name() 的 when 没覆盖到，
        // 日志里全是 Unknown(0x1a) —— 新功能的日志全丢。
        assertEquals("KeyEvent", MsgType.name(MsgType.KEY_EVENT))
        assertEquals("CtrlAltDel", MsgType.name(MsgType.CTRL_ALT_DEL))
        assertEquals("RemoteLogon", MsgType.name(MsgType.REMOTE_LOGON))
        assertEquals("DisplayList", MsgType.name(MsgType.DISPLAY_LIST))
        assertEquals("SelectDisplay", MsgType.name(MsgType.SELECT_DISPLAY))

        // 编号本身也得对（name() 和常量必须一起对）
        assertEquals(0x1A, MsgType.KEY_EVENT)
        assertEquals(0x1B, MsgType.CTRL_ALT_DEL)
        assertEquals(0x1C, MsgType.REMOTE_LOGON)
        assertEquals(0x1D, MsgType.DISPLAY_LIST)
        assertEquals(0x1E, MsgType.SELECT_DISPLAY)

        // 这 5 个都**不能**是 Unknown
        for (t in listOf(
            MsgType.KEY_EVENT, MsgType.CTRL_ALT_DEL, MsgType.REMOTE_LOGON,
            MsgType.DISPLAY_LIST, MsgType.SELECT_DISPLAY
        )) {
            assertFalse(
                "MsgType.name(0x${Integer.toHexString(t)}) 不该是 Unknown",
                MsgType.name(t).startsWith("Unknown")
            )
        }

        // 真正未知的类型还是 Unknown（别把兜底分支弄丢）
        assertEquals("Unknown(0x7f)", MsgType.name(0x7F))
    }

    @Test
    fun `Ping 的 payload 不足 4 字节时不抛异常`() {
        // 协议没约定 Ping 的 payload 长度。空 payload 以前会走
        // PayloadReader.u32() → need(4) 抛 IOException → 会话兜底 catch → 整条连接断开。
        assertEquals(0L, parsePingId(ByteArray(0)))
        assertEquals(0L, parsePingId(byteArrayOf(1)))
        assertEquals(0L, parsePingId(byteArrayOf(1, 2)))
        assertEquals(0L, parsePingId(byteArrayOf(1, 2, 3)))
    }

    @Test
    fun `Ping 的 payload 够 4 字节时回显真实 id`() {
        assertEquals(77L, parsePingId(PayloadWriter(4).u32(77).toByteArray()))
        assertEquals(0xDEADBEEFL, parsePingId(PayloadWriter(4).u32(0xDEADBEEFL).toByteArray()))
        // 多余的字节不影响读前 4 字节
        assertEquals(5L, parsePingId(PayloadWriter(8).u32(5).u32(9).toByteArray()))
    }
}
