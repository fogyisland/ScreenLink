package com.screenlink.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 与 C# 端（windows/ScreenLink.Windows.Core/Protocol/Protocol.cs）的
 * 显示器列表编码**逐字节对齐**的验证。
 *
 * 这里的十六进制是 C# 端 `ProtocolCodec.BuildDisplayList` 的**真实输出**
 * （用 `MfTest.exe displayhex` 导出来的），不是手写的 ——
 * 手写的字节证明不了任何事。
 *
 * 这条链路是 C# 编码 → 网络 → Kotlin 解码，跨进程跨语言，
 * 两端分开开发、编译时互相看不见，字段顺序错一个字节就全乱。
 */
class DisplayListCrossLangTest {

    private fun hexToBytes(hex: String): ByteArray {
        val clean = hex.replace(" ", "")
        require(clean.length % 2 == 0) { "hex 长度必须是偶数" }
        return ByteArray(clean.length / 2) { i ->
            clean.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
    }

    /** C# BuildDisplayList：1 个主屏 1920x1080 @ (0,0)，设备名 \\.\DISPLAY1 */
    private val csharpSingle =
        "010000000000000000000000000000008007000038040000010c00" +
        "5c5c2e5c444953504c415931"

    /** C# BuildDisplayList：主屏 1920x1080 + 副屏 2560x1440 @ (1920,-200) */
    private val csharpTwo =
        "020000000000000000000000000000008007000038040000010c00" +
        "5c5c2e5c444953504c415931" +
        "010000008007000038ffffff000a0000a0050000000c00" +
        "5c5c2e5c444953504c415932"

    @Test
    fun `C# 编码的单显示器字节能被 Kotlin 正确解析`() {
        val list = parseDisplayList(hexToBytes(csharpSingle))
        assertEquals(1, list.size)
        val d = list[0]
        assertEquals(0, d.index)
        assertEquals(0, d.left)
        assertEquals(0, d.top)
        assertEquals(1920, d.width)
        assertEquals(1080, d.height)
        assertTrue(d.isPrimary)
        assertEquals("\\\\.\\DISPLAY1", d.deviceName)
    }

    @Test
    fun `C# 编码的主屏加副屏字节能被 Kotlin 正确解析`() {
        val list = parseDisplayList(hexToBytes(csharpTwo))
        assertEquals(2, list.size)

        assertTrue(list[0].isPrimary)
        assertEquals(0, list[0].index)
        assertEquals(1920, list[0].width)
        assertEquals(1080, list[0].height)
        assertEquals("\\\\.\\DISPLAY1", list[0].deviceName)

        assertTrue(!list[1].isPrimary)
        assertEquals(1, list[1].index)
        assertEquals(1920, list[1].left)
        // top 是有符号的 —— C# 端写的是 i32，-200 不能被当成无符号
        assertEquals(-200, list[1].top)
        assertEquals(2560, list[1].width)
        assertEquals(1440, list[1].height)
        assertEquals("\\\\.\\DISPLAY2", list[1].deviceName)
    }

    @Test
    fun `SelectDisplay 的字节与 C# 端一致`() {
        fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }
        // C# BuildSelectDisplay(1) -> 01000000
        assertEquals("01000000", hex(buildSelectDisplay(1)))
        // C# BuildSelectDisplay(-1) -> ffffffff
        assertEquals("ffffffff", hex(buildSelectDisplay(-1)))
    }

    /**
     * RemoteLogon 的字节布局。
     *
     * ⚠️ 这条链路以前是**坏的**：C# 端多写了 2 字节对齐填充，
     *    Android 端按协议文档不写 —— 结果 Windows 把 Android 发的用户名
     *    读成"用户名尾部 2 字节 + pwdLen"，密码长度也被读错，
     *    远程登录拿到的凭据必然是垃圾，而且**报错走 Console.WriteLine
     *    （Agent 没有控制台）→ 一点痕迹都留不下**。
     *
     * 这里的字节是 C# 端 `ProtocolCodec.BuildRemoteLogon` 的真实输出
     * （`MfTest.exe displayhex` 导出来的）。
     */
    @Test
    fun `RemoteLogon 的字节布局与 C# 端一致`() {
        fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }

        // C# BuildRemoteLogon("admin", "pw123")
        //   05 00 | 61 64 6d 69 6e | 05 00 | 70 77 31 32 33
        val expected = "050061646d696e05007077313233"

        // Android 端自己的编码（buildRemoteLogonPayload）
        assertEquals(expected, hex(buildRemoteLogonPayload("admin", "pw123")))

        // 而且这个布局必须能被 C# 端解析出来（长度字段位置不能有填充）
        val payload = buildRemoteLogonPayload("admin", "pw123")
        val userLen = (payload[0].toInt() and 0xFF) or ((payload[1].toInt() and 0xFF) shl 8)
        val user = String(payload, 2, userLen, Charsets.UTF_8)
        val off = 2 + userLen
        val pwdLen = (payload[off].toInt() and 0xFF) or ((payload[off + 1].toInt() and 0xFF) shl 8)
        val pwd = String(payload, off + 2, pwdLen, Charsets.UTF_8)

        assertEquals("admin", user)
        assertEquals("pw123", pwd)
    }
}
