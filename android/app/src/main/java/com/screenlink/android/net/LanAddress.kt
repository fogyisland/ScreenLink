package com.screenlink.android.net

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties

/**
 * 平板在局域网里的地址。
 *
 * 为什么要单独写一个
 * ------------------
 * 设置面板要显示「Windows 端应该填哪个 IP」，但直接枚举 `NetworkInterface`
 * 会把 VPN、移动数据、虚拟网卡全列出来，用户根本分不清哪个是自己的 WiFi。
 * 只有 `ConnectivityManager` 知道**系统当前默认走的是哪条网络**，
 * 它给的地址才是 Windows 真能连过来的那个。
 *
 * 兜底策略：默认网络拿不到地址时（比如 MIUI 把信息藏起来了），
 * 再退回去枚举网卡，挑第一个 192.168/10./172.16-31 的私网地址。
 */
object LanAddress {

    /** 一个可用的局域网地址。 */
    data class Info(
        /** 形如 "192.168.31.103"。 */
        val ip: String,
        /** 网卡名（"wlan0" / "eth0"），给用户看，方便确认走的是 WiFi 还是有线。 */
        val interfaceName: String,
    )

    /**
     * 取当前的局域网地址；没有就返回 null（Wi-Fi 关闭 / 只有移动数据）。
     */
    fun current(context: Context): Info? {
        fromConnectivityManager(context)?.let { return it }
        return fromNetworkInterfaces()
    }

    /**
     * 首选：问系统的默认网络。
     *
     * `activeNetwork` 指向的就是"上网走的那个网络"——
     * 插着 USB 网卡、开着 VPN 的时候它也不会搞错。
     */
    private fun fromConnectivityManager(context: Context): Info? {
        try {
            val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE)
                as? ConnectivityManager ?: return null

            val network = cm.activeNetwork ?: return null
            val props: LinkProperties = cm.getLinkProperties(network) ?: return null

            // 网卡名："wlan0" / "eth0" / "rmnet_data0"（移动数据，要排除）
            val ifName = props.interfaceName ?: ""

            // 移动数据（rmnet*/ccmni*）不是局域网，Windows 连不到
            if (ifName.startsWith("rmnet") || ifName.startsWith("ccmni")) return null

            for (addr in props.linkAddresses) {
                val ip = addr.address
                // 只认 IPv4 私网地址（公网 IPv6 在这套协议里没用上）
                if (ip is java.net.Inet4Address && ip.isSiteLocalAddress) {
                    return Info(ip.hostAddress ?: return null, ifName)
                }
            }
        } catch (e: Exception) {
            // 某些定制 ROM 会抛 SecurityException / NullPointerException
        }
        return null
    }

    /**
     * 兜底：直接枚举网卡。
     *
     * 只挑私网 IPv4（10./172.16-31./192.168.），
     * 并且跳过回环和常见的虚拟网卡。
     */
    private fun fromNetworkInterfaces(): Info? {
        try {
            var p2pFallback: Info? = null
            for (nic in java.net.NetworkInterface.getNetworkInterfaces()) {
                if (!nic.isUp || nic.isLoopback) continue

                val name = nic.name ?: ""
                // 跳过纯虚拟隧道/移动数据网卡（VPN、蓝牙、dummy、蜂窝）
                if (name.startsWith("tun") || name.startsWith("ppp") ||
                    name.startsWith("bt-") || name.startsWith("dummy") ||
                    name.startsWith("rmnet") || name.startsWith("ccmni")
                ) continue

                for (addr in nic.inetAddresses) {
                    val ip = addr
                    if (ip is java.net.Inet4Address && ip.isSiteLocalAddress &&
                        !ip.isLoopbackAddress
                    ) {
                        val host = ip.hostAddress ?: continue
                        // 部分平板（如小米 HyperOS / Wi-Fi Direct / 热点组网）局域网 IP 挂在 p2p0 上：
                        // 优先返回 wlan/eth 等常规网卡，若没有则回退到 p2p*
                        if (name.startsWith("p2p")) {
                            if (p2pFallback == null) p2pFallback = Info(host, name)
                        } else {
                            return Info(host, name)
                        }
                    }
                }
            }
            return p2pFallback
        } catch (e: Exception) {
        }
        return null
    }
}