package com.screenlink.android.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 配对密钥派生 + MAC 的**跨语言一致性**测试。
 *
 * 这里的期望值全部来自 Windows 端的 `MfTest.exe auth -hex`（`Protocol/LinkAuth.cs`），
 * 并且已经用 Python 的 `hashlib.pbkdf2_hmac` / `hmac` 独立算过一遍 ——
 * 所以它验证的不是"我自己和自己一致"，而是"两端算出来的字节真的相同"。
 *
 * ⚠️ 改了 salt / 前缀 / 拼接顺序，这里必须同时改，Windows 端也要改。
 *    只改一边的症状是"平时都好好的，突然某台电脑连不上"。
 */
class LinkAuthTest {

    // 与 MfTest.exe auth -hex 完全一致的一组输入
    private val deviceIdHex = "112233445566778899AABBCCDDEEFF00"
    private val nonceHex = "A0A1A2A3A4A5A6A7A8A9AAABACADAEAF"
    private val keyHex = "197FAA8E1BA82E1BDD16064FDE33BD86E72D967CFFEDC6F595EB14348C4C98CE"
    private val macWindowsHex = "AEDEFC73A08C53417704B7943B7E741D6281B9895310FC4FD2BD3426BF39A139"
    private val macTabletHex = "4ED6FF4EC62F2942DE52D1569F58652B573670900B5DC53B90F6A517FE551A8F"

    /** MfTest 那组输入用的配对码。 */
    private val code = "123456"

    private fun hex(s: String) = LinkAuth.fromHex(s)!!

    private fun toHex(b: ByteArray) = LinkAuth.toHex(b).uppercase()

    // ------------------------------------------------------------------
    // 密钥派生
    // ------------------------------------------------------------------

    @Test
    fun deriveKeyMatchesWindows() {
        val key = LinkAuth.deriveKey(code, hex(deviceIdHex))
        assertNotNull("PBKDF2WithHmacSHA256 不可用？", key)
        assertEquals(32, key!!.size)
        assertEquals(keyHex, toHex(key))
    }

    @Test
    fun deriveKeyIgnoresSpacesAndDashes() {
        val want = LinkAuth.deriveKey("123456", hex(deviceIdHex))
        assertEquals(toHex(want!!), toHex(LinkAuth.deriveKey("123 456", hex(deviceIdHex))!!))
        assertEquals(toHex(want), toHex(LinkAuth.deriveKey("123-456", hex(deviceIdHex))!!))
    }

    @Test
    fun deriveKeyDiffersPerDeviceId() {
        // 同一串配对码在不同电脑上必须派生出不同密钥 ——
        // 否则一台电脑的码泄露就等于所有电脑都被配对上了。
        val a = LinkAuth.deriveKey(code, hex(deviceIdHex))!!
        val other = hex("FFEEDDCCBBAA99887766554433221100")
        val b = LinkAuth.deriveKey(code, other)!!
        assertFalse(toHex(a) == toHex(b))
    }

    @Test
    fun deriveKeyRejectsBadInput() {
        assertNull(LinkAuth.deriveKey("", hex(deviceIdHex)))
        assertNull(LinkAuth.deriveKey(code, ByteArray(15)))   // deviceId 长度不对
    }

    // ------------------------------------------------------------------
    // MAC
    // ------------------------------------------------------------------

    @Test
    fun macsMatchWindows() {
        val key = hex(keyHex)
        val deviceId = hex(deviceIdHex)
        val nonce = hex(nonceHex)

        assertEquals(
            macWindowsHex,
            toHex(LinkAuth.computeWindowsMac(key, deviceId, nonce))
        )
        assertEquals(
            macTabletHex,
            toHex(LinkAuth.computeTabletMac(key, deviceId, nonce))
        )
    }

    @Test
    fun macsAreDirectionSeparated() {
        // 两个方向的 MAC 必须不同，否则对端把收到的 MAC 原样回发就能骗过。
        val key = hex(keyHex)
        val deviceId = hex(deviceIdHex)
        val nonce = hex(nonceHex)
        assertFalse(
            LinkAuth.macEquals(
                LinkAuth.computeWindowsMac(key, deviceId, nonce),
                LinkAuth.computeTabletMac(key, deviceId, nonce)
            )
        )
    }

    @Test
    fun macChangesWithNonce() {
        // 每次连接 nonce 都不同 → 抓到的握手包重放无效。
        val key = hex(keyHex)
        val deviceId = hex(deviceIdHex)
        val n1 = hex(nonceHex)
        val n2 = ByteArray(16) { (it + 1).toByte() }
        assertFalse(
            LinkAuth.macEquals(
                LinkAuth.computeWindowsMac(key, deviceId, n1),
                LinkAuth.computeWindowsMac(key, deviceId, n2)
            )
        )
    }

    // ------------------------------------------------------------------
    // 配对码格式 / 工具函数
    // ------------------------------------------------------------------

    @Test
    fun validCodeIsSixDigits() {
        assertTrue(LinkAuth.isValidCode("123456"))
        assertTrue(LinkAuth.isValidCode("123 456"))
        assertTrue(LinkAuth.isValidCode("123-456"))
        assertFalse(LinkAuth.isValidCode("12345"))
        assertFalse(LinkAuth.isValidCode("1234567"))
        assertFalse(LinkAuth.isValidCode("12345a"))
        assertFalse(LinkAuth.isValidCode(""))
    }

    @Test
    fun normalizeKeepsBadChars() {
        // 非数字**不静默改写**：用户输错了就该报错，别"修正"成一个能用的码。
        assertEquals("12345a", LinkAuth.normalizeCode("123 45a"))
        assertEquals("123456", LinkAuth.normalizeCode(" 123 456 "))
    }

    @Test
    fun formatCodeGroupsByThree() {
        assertEquals("123 456", LinkAuth.formatCode("123456"))
        assertEquals("1234", LinkAuth.formatCode("1234"))
    }

    @Test
    fun hexRoundTrip() {
        val bytes = byteArrayOf(0x00, 0x0F, 0x7F, 0xFF.toByte())
        assertEquals("000f7fff", LinkAuth.toHex(bytes))
        assertTrue(bytes.contentEquals(LinkAuth.fromHex("000F7FFF")))
        assertNull(LinkAuth.fromHex("abc"))     // 奇数长度
        assertNull(LinkAuth.fromHex("zz"))      // 非十六进制
    }

    @Test
    fun nonceAndDeviceIdHaveRightSizes() {
        assertEquals(16, LinkAuth.newNonce().size)
        assertEquals(16, LinkAuth.newDeviceId().size)
        // 两次不能相同（SecureRandom 万一退化成常量就麻烦了）
        assertFalse(LinkAuth.newNonce().contentEquals(LinkAuth.newNonce()))
    }

    @Test
    fun macEqualsIsFalseForNullAndWrongSize() {
        val mac = ByteArray(32)
        assertFalse(LinkAuth.macEquals(null, mac))
        assertFalse(LinkAuth.macEquals(mac, null))
        assertFalse(LinkAuth.macEquals(mac, ByteArray(31)))
        assertTrue(LinkAuth.macEquals(mac, ByteArray(32)))
    }
}
