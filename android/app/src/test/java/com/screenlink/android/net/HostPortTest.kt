package com.screenlink.android.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/**
 * 手填地址的解析（跨网段 / 端口转发）。
 *
 * ⚠️ 这些用例必须和 Windows 端 `HostPort.cs` 的行为**逐条一致** ——
 *    两端对同一个输入解析出不同的主机/端口，用户会看到"一端能连一端不能"。
 */
class HostPortTest {

    private fun p(input: String?, def: Int = 5000) = HostPort.parse(input, def)

    @Test
    fun plainIpUsesDefaultPort() {
        assertEquals("192.168.1.5" to 5000, p("192.168.1.5"))
    }

    @Test
    fun ipWithPort() {
        assertEquals("192.168.1.5" to 6000, p("192.168.1.5:6000"))
    }

    @Test
    fun hostnameWithPort() {
        assertEquals("myhost.lan" to 7000, p("myhost.lan:7000"))
    }

    @Test
    fun defaultPortRespected() {
        assertEquals("192.168.1.5" to 1234, p("192.168.1.5", 1234))
        assertEquals("192.168.1.5" to 6000, p("192.168.1.5:6000", 1234))
    }

    @Test
    fun bracketsIpv6WithPort() {
        assertEquals("fe80::1" to 6000, p("[fe80::1]:6000"))
    }

    @Test
    fun bracketsIpv6WithoutPort() {
        assertEquals("fe80::1" to 5000, p("[fe80::1]"))
    }

    @Test
    fun bareIpv6HasNoPort() {
        // 裸 IPv6 里的冒号不是端口分隔符，整条当主机
        assertEquals("fe80::1" to 5000, p("fe80::1"))
    }

    @Test
    fun emptyIsNull() {
        assertNull(p(""))
        assertNull(p("   "))
        assertNull(p(null))
    }

    @Test
    fun badPortFallsBackToWholeString() {
        // 端口非法 → 整条按主机处理（不静默截断成莫名其妙的端口）
        assertEquals("192.168.1.5:0" to 5000, p("192.168.1.5:0"))
        assertEquals("192.168.1.5:70000" to 5000, p("192.168.1.5:70000"))
        assertEquals("192.168.1.5:abc" to 5000, p("192.168.1.5:abc"))
        assertEquals("192.168.1.5:" to 5000, p("192.168.1.5:"))
    }

    @Test
    fun leadingColonRejected() {
        assertNull(p(":6000"))
    }

    @Test
    fun formatRoundTrip() {
        assertEquals("192.168.1.5", HostPort.format("192.168.1.5", 5000, 5000))
        assertEquals("192.168.1.5:6000", HostPort.format("192.168.1.5", 6000, 5000))
        assertEquals("[fe80::1]:6000", HostPort.format("fe80::1", 6000, 5000))
        assertEquals("", HostPort.format("", 5000, 5000))
    }
}
