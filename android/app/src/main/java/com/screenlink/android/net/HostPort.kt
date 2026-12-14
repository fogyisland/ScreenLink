package com.screenlink.android.net

import com.screenlink.android.protocol.ProtocolPorts

/**
 * 解析用户手填的「地址」，允许带端口。
 *
 * 为什么需要
 * ----------
 * 跨网段时常常做端口转发（路由器 / 跳板机 / 云主机安全组），转发后的目标端口
 * **不是** [ProtocolPorts.TCP]。以前只认 IP、端口写死，用户明明转发对了也连不上。
 *
 * 支持的写法
 * ----------
 * | 输入 | 主机 | 端口 |
 * |---|---|---|
 * | `192.168.1.5` | 192.168.1.5 | 默认值 |
 * | `192.168.1.5:6000` | 192.168.1.5 | 6000 |
 * | `myhost.lan:6000` | myhost.lan | 6000 |
 * | `[fe80::1]:6000` | fe80::1 | 6000（IPv6 必须带方括号） |
 * | `fe80::1` | fe80::1 | 默认值（裸 IPv6 里的冒号不是端口分隔符） |
 *
 * 端口非法（0 / >65535 / 非数字）时**整条按主机处理**，端口用默认值 ——
 * 不静默截断成某个莫名其妙的端口（那样更难排查）。
 *
 * ⚠️ 规则必须和 Windows 端 `Transport/HostPort.cs` **一致** ——
 *    两端用户填同一个地址，解析结果不能不一样。
 */
object HostPort {

    /** 解析地址。[input] 为空时返回 null。 */
    fun parse(input: String?, defaultPort: Int): Pair<String, Int>? {
        val s = input?.trim() ?: ""
        if (s.isEmpty()) return null

        // 默认端口不合法时退回协议端口（唯一出处 ProtocolPorts.TCP）。
        val fallback = if (defaultPort in 1..65535) defaultPort else ProtocolPorts.TCP

        // IPv6 带方括号：[::1]:6000 或 [::1]
        if (s.startsWith("[")) {
            val close = s.indexOf(']')
            if (close > 0) {
                val v6 = s.substring(1, close)
                if (v6.isEmpty()) return null

                val rest = s.substring(close + 1).trim()
                if (rest.isEmpty()) return v6 to fallback
                if (!rest.startsWith(":")) return s to fallback    // 写歪了 → 整条当主机
                val p = tryParsePort(rest.substring(1))
                return if (p != null) v6 to p else v6 to fallback
            }
            return s to fallback
        }

        // 裸 IPv6（多个冒号）→ 没有端口这一说
        val firstColon = s.indexOf(':')
        if (firstColon < 0) return s to fallback
        if (s.indexOf(':', firstColon + 1) >= 0) return s to fallback

        // host:port
        val host = s.substring(0, firstColon).trim()
        if (host.isEmpty()) return null

        val p = tryParsePort(s.substring(firstColon + 1).trim())
        return if (p != null) host to p else s to fallback
    }

    /** 显示用：把主机和端口拼回用户可以再编辑的样子。 */
    fun format(host: String, port: Int, defaultPort: Int): String {
        if (host.isEmpty()) return ""
        val v6 = host.contains(':') && !host.startsWith("[")
        val h = if (v6) "[$host]" else host
        return if (port == defaultPort) h else "$h:$port"
    }

    private fun tryParsePort(text: String): Int? {
        if (text.isEmpty() || text.length > 5) return null
        if (!text.all { it in '0'..'9' }) return null
        val p = text.toIntOrNull() ?: return null
        return if (p in 1..65535) p else null
    }
}
