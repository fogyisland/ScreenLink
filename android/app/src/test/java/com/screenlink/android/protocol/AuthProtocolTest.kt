package com.screenlink.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * v2 握手消息的编解码 + **跨语言字节一致性**。
 *
 * 期望的十六进制来自 Windows 的 `MfTest.exe auth -hex`（真实字节），
 * 所以这里测的是"两端布局真的对得上"，不是"我自己编码自己解"。
 *
 * ⚠️ 改了任何布局都要重新跑 `MfTest.exe auth -hex` 并更新这里。
 */
class AuthProtocolTest {

    private val deviceId = "112233445566778899AABBCCDDEEFF00"
    private val nonce = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF"
    private val macW = "AEDEFC73A08C53417704B7943B7E741D6281B9895310FC4FD2BD3426BF39A139"
    private val macA = "4ED6FF4EC62F2942DE52D1569F58652B573670900B5DC53B90F6A517FE551A8F"

    private fun hex(s: String): ByteArray {
        val out = ByteArray(s.length / 2)
        for (i in out.indices) {
            out[i] = s.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
        return out
    }

    private fun toHex(b: ByteArray): String =
        b.joinToString("") { String.format("%02X", it) }

    // ------------------------------------------------------------------
    // 版本号
    // ------------------------------------------------------------------

    @Test
    fun protocolVersionIsTwo() {
        // v2 = 带身份认证的第一个版本。降回 1 等于把认证关掉。
        assertEquals(2, PROTOCOL_VERSION)
    }

    // ------------------------------------------------------------------
    // Hello（W -> A）
    // ------------------------------------------------------------------

    /** Windows 导出的真实 Hello 字节。 */
    private val helloSample =
        "0200000001000000112233445566778899AABBCCDDEEFF00" +
            "AEDEFC73A08C53417704B7943B7E741D6281B9895310FC4FD2BD3426BF39A139"

    @Test
    fun parseHelloMatchesWindowsBytes() {
        // 真正的验证：把 Windows 的字节喂进来，解析出的字段必须对得上
        val info = parseHello(hex(helloSample))
        assertEquals(2L, info!!.version)
        assertEquals(1, info.flags)                       // bit0 = 触摸回传
        assertEquals(deviceId, toHex(info.deviceId))
        assertEquals(macW, toHex(info.mac))
    }

    @Test
    fun helloPayloadIs56Bytes() {
        // version:u32 + flags:u32 + deviceId:16 + mac:32
        assertEquals(56, hex(helloSample).size)
    }

    @Test
    fun v1ShortHelloParsesButHasNoCrypto() {
        // v1 只有 version + flags。**故意**解析成功：调用方按 version 拒绝时
        // 能给出"请两端一起升级"，比"收到畸形 Hello"好懂得多。
        val v1 = byteArrayOf(1, 0, 0, 0, 0, 0, 0, 0)
        val info = parseHello(v1)!!
        assertEquals(1L, info.version)
        assertEquals(0, info.deviceId.size)
        assertEquals(0, info.mac.size)
    }

    @Test
    fun tooShortHelloReturnsNull() {
        assertNull(parseHello(byteArrayOf(1, 2, 3)))
        assertNull(parseHello(ByteArray(0)))
    }

    @Test
    fun truncatedV2HelloDoesNotPretendToBeV1() {
        // 8 < size < 56：既不是完整 v2 也不是 v1 —— 当 v1 处理会没有 MAC，
        // 所以 parseHello 也只能给空 deviceId/mac，由 version 检查兜住。
        val truncated = hex(helloSample).copyOf(30)
        val info = parseHello(truncated)!!
        assertEquals(2L, info.version)      // 版本还是 2 → 会被当 v2 但 MAC 是空的
        assertEquals(0, info.mac.size)      // 空的 MAC 永远验不过（不会被误判成通过）
    }

    // ------------------------------------------------------------------
    // Ready（A -> W）
    // ------------------------------------------------------------------

    /** Windows 导出的真实 Ready 字节（MfTest 的 BuildReadyPayload 默认参数）。 */
    private val readySample =
        "020000000900E58187E5B9B3E69DBF8007000038040000" +
            "01A0A1A2A3A4A5A6A7A8A9AAABACADAEAF"

    @Test
    fun buildReadyMatchesWindowsBytes() {
        val name = "假平板"   // 9 个 UTF-8 字节（和 MfTest 的 BuildReadyPayload 默认名一样）
        val built = buildReady(
            version = 2,
            name = name,
            screenW = 1920,
            screenH = 1080,
            authKind = AUTH_KIND_REQUIRED,
            nonce = hex(nonce),
        )
        assertEquals(readySample, toHex(built))
    }

    @Test
    fun buildReadyRejectsWrongNonceSize() {
        try {
            buildReady(2, "x", 1, 1, AUTH_KIND_NONE, ByteArray(15))
            throw AssertionError("nonce 长度不对应该抛异常")
        } catch (e: IllegalArgumentException) {
            // 预期
        }
    }

    @Test
    fun authKindConstants() {
        assertEquals(0, AUTH_KIND_NONE)
        assertEquals(1, AUTH_KIND_REQUIRED)
        assertNotEquals(AUTH_KIND_NONE, AUTH_KIND_REQUIRED)
    }

    // ------------------------------------------------------------------
    // HelloAck（A -> W）
    // ------------------------------------------------------------------

    private val ackSample =
        "02000000" + "00" + "4ED6FF4EC62F2942DE52D1569F58652B573670900B5DC53B90F6A517FE551A8F"

    @Test
    fun buildHelloAckMatchesWindowsBytes() {
        val built = buildHelloAck(2, AuthResult.OK, hex(macA))
        assertEquals(ackSample, toHex(built))
        assertEquals(37, built.size)   // version:u32 + result:u8 + mac:32
    }

    @Test
    fun buildHelloAckRejectsWrongMacSize() {
        try {
            buildHelloAck(2, AuthResult.OK, ByteArray(31))
            throw AssertionError("mac 长度不对应该抛异常")
        } catch (e: IllegalArgumentException) {
            // 预期
        }
    }

    @Test
    fun helloAckResultCodes() {
        // 这些值必须和 Windows 的 ProtocolCodec.AuthResult* 一致
        assertEquals(0, AuthResult.OK)
        assertEquals(1, AuthResult.KEY_MISMATCH)
        assertEquals(2, AuthResult.NOT_PAIRED)
        assertEquals(3, AuthResult.BAD_VERSION)
        assertEquals(4, AuthResult.THROTTLED)
    }

    // ------------------------------------------------------------------
    // AuthFail（双向）
    // ------------------------------------------------------------------

    private val authFailSample = "011200E9858DE5AFB9E7A081E4B88DE58CB9E9858D"

    @Test
    fun buildAuthFailMatchesWindowsBytes() {
        // "配对码不匹配" 18 个 UTF-8 字节
        val built = buildAuthFail(AuthResult.KEY_MISMATCH, "配对码不匹配")
        assertEquals(authFailSample, toHex(built))
    }

    @Test
    fun parseAuthFailRoundTrip() {
        val (code, msg) = parseAuthFail(hex(authFailSample))!!
        assertEquals(AuthResult.KEY_MISMATCH, code)
        assertEquals("配对码不匹配", msg)
    }

    @Test
    fun parseAuthFailRejectsShortPayload() {
        assertNull(parseAuthFail(ByteArray(0)))
        assertNull(parseAuthFail(byteArrayOf(1, 0)))
    }

    @Test
    fun parseAuthFailRejectsTruncatedMessage() {
        // 声称 18 字节但只给了 2 字节 —— 不能越界读
        val bad = byteArrayOf(1, 0, 18, 0x41, 0x42)
        assertNull(parseAuthFail(bad))
    }

    @Test
    fun parseAuthFailAcceptsEmptyMessage() {
        val (code, msg) = parseAuthFail(buildAuthFail(AuthResult.NOT_PAIRED, ""))!!
        assertEquals(AuthResult.NOT_PAIRED, code)
        assertTrue(msg.isEmpty())
    }

    // ------------------------------------------------------------------
    // 消息类型号
    // ------------------------------------------------------------------

    @Test
    fun authFailTypeIs0x27() {
        assertEquals(0x27, MsgType.AUTH_FAIL)
        assertEquals("AuthFail", MsgType.name(MsgType.AUTH_FAIL))
    }
}
