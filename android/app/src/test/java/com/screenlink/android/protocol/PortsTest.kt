package com.screenlink.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * 端口常量的**契约**测试。
 *
 * 为什么要专门测一个常量
 * ----------------------
 * `ProtocolPorts.TCP` / `DISCOVERY` 不是"随便挑的数字"，它们必须和 Windows 端
 * `ScreenLink.Windows.Core.Configuration.ServiceOptions` 的
 * `WifiPort` / `DiscoveryPort` 默认值**完全一致**。两端没有共享代码，
 * 一旦有人改了其中一边（或者觉得"5000 太常见了换一个"），
 * 表现是「USB 能连、WiFi 连不上」或者「自动发现永远收不到应答」——
 * 排查起来极费时间，因为它看起来像网络问题。
 *
 * 这条测试把数字钉死。真要改端口，必须两边同时改、同时改这里。
 */
class PortsTest {

    /** USB 模式 `adb forward` 转出来的本地端口，也是 WiFi 模式的默认目标端口。 */
    @Test
    fun tcpPort_matchesWindowsSide() {
        assertEquals(5000, ProtocolPorts.TCP)
    }

    /** 局域网自动发现（Windows 广播探测）的 UDP 端口。 */
    @Test
    fun discoveryPort_matchesWindowsSide() {
        assertEquals(5001, ProtocolPorts.DISCOVERY)
    }
}
