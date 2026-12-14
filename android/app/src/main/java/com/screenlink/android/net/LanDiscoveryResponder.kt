package com.screenlink.android.net

import android.util.Log
import com.screenlink.android.protocol.ProtocolPorts
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.SocketException

/**
 * 局域网自动发现的服务端（平板这一侧）。
 *
 * 为什么需要
 * ----------
 * WiFi 模式下 **Windows 是客户端、平板是服务端**（平板在 [ProtocolPorts.TCP] 端口 listen）。
 * 但 Windows 得先知道平板的 IP —— 而平板的 IP 是 DHCP 发的，
 * 重启一次就可能从 192.168.31.103 变成 .117。
 * 让用户每次去平板上抄 IP 是不现实的，所以平板要能"喊一声我在哪"。
 *
 * 协议
 * ----
 *   Windows → 广播 255.255.255.255:[ProtocolPorts.DISCOVERY]（以及每块网卡的定向广播）
 *       负载：`SCREENLINK-DISCOVER/1\n`
 *
 *   平板 → 单播回 Windows 的源地址
 *       负载：`SCREENLINK-HERE/1\nname=<设备名>\nscreenlink=<TCP 端口>\n`
 *
 * 用纯文本是为了能直接用抓包工具看懂 —— 这层出问题时，
 * 二进制包会让人多花一小时。
 *
 * 为什么不用 NsdManager
 * --------------------
 * MIUI 的「网络助手」会把 NsdManager 注册的服务压掉不广播，
 * 而且 `.local` 在部分路由器上要解析 5 秒以上。
 * 一个自建的 UDP 包 200 ms 就一个来回，代码还只有几十行。
 */
class LanDiscoveryResponder(
    private val tcpPort: Int,
    private val deviceNameProvider: () -> String,
    /**
     * 创建一次即可的 MulticastLock（由调用方用 `WifiManager` 建好）。
     *
     * ⚠️ 必须**同一个对象** acquire/release —— `createMulticastLock()`
     * 每次调用都返回新实例，锁不是同一个就 release 不掉。
     */
    private val multicastLock: android.net.wifi.WifiManager.MulticastLock? = null,
) {
    companion object {
        private const val TAG = "LanDiscovery"

        /** Windows 发来的探测包内容。 */
        const val PROBE_TEXT = "SCREENLINK-DISCOVER/1"

        /** 应答包前缀。 */
        const val REPLY_PREFIX = "SCREENLINK-HERE/1"
    }

    @Volatile
    private var running = false

    private var socket: DatagramSocket? = null
    private var thread: Thread? = null

    /** 启动监听（幂等）。 */
    fun start(port: Int) {
        if (running) return
        running = true

        // 必须先拿到 MulticastLock 再收包：Wi-Fi 驱动默认丢弃
        // 广播/组播，没有锁的话下面的 receive() 永远不会返回。
        try {
            multicastLock?.acquire()
        } catch (e: Exception) {
            Log.w(TAG, "获取 MulticastLock 失败: ${e.message}")
        }

        thread = Thread({ loop(port) }, "screenlink-lan-discovery").apply {
            isDaemon = true
            start()
        }
    }

    fun stop() {
        running = false
        try {
            socket?.close()
        } catch (ignored: Exception) {
        }
        socket = null
        try {
            thread?.interrupt()
        } catch (ignored: Exception) {
        }
        thread = null

        // 锁必须成对释放：不释放会一直耗电（驱动保持接收广播的模式）
        try {
            multicastLock?.let { if (it.isHeld) it.release() }
        } catch (e: Exception) {
            Log.w(TAG, "释放 MulticastLock 失败: ${e.message}")
        }
    }

    private fun loop(port: Int) {
        var s: DatagramSocket? = null
        try {
            s = DatagramSocket(null).apply {
                // reuseAddress：应用被重建（MIUI 小窗）时旧 socket 可能还没释放，
                // 不加这个会 bind 失败，发现就永远起不来。
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(port))
            }
            socket = s
            Log.i(TAG, "局域网发现已监听 UDP $port")

            val buf = ByteArray(512)
            while (running) {
                val packet = DatagramPacket(buf, buf.size)
                try {
                    s.receive(packet)
                } catch (e: SocketException) {
                    if (!running) break
                    throw e
                }

                val text = String(packet.data, 0, packet.length, Charsets.UTF_8)
                if (!text.trim().startsWith(PROBE_TEXT)) {
                    // 不是我们的协议包（别的程序在这个端口上乱发）→ 忽略
                    continue
                }

                // 单播回源地址：广播的应答可能被路由器丢掉，
                // 而"谁问我我就回谁"这种单播一定能到。
                val reply = buildString {
                    append(REPLY_PREFIX).append('\n')
                    append("name=").append(deviceNameProvider()).append('\n')
                    append("screenlink=").append(tcpPort).append('\n')
                }.toByteArray(Charsets.UTF_8)

                try {
                    s.send(DatagramPacket(reply, reply.size, packet.address, packet.port))
                    Log.i(TAG, "回应发现请求: ${packet.address.hostAddress}:${packet.port}")
                } catch (e: Exception) {
                    Log.w(TAG, "回应发现请求失败: ${e.message}")
                }
            }
        } catch (e: Exception) {
            if (running) Log.e(TAG, "局域网发现异常: ${e.message}", e)
        } finally {
            try {
                s?.close()
            } catch (ignored: Exception) {
            }
            if (socket === s) socket = null
            Log.i(TAG, "局域网发现已停止")
        }
    }
}