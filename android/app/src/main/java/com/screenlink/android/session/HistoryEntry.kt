package com.screenlink.android.session

import com.screenlink.android.protocol.ProtocolPorts

/**
 * 一条"历史连接"记录。
 *
 * 平板端可以主动连多台 Windows（见 [com.screenlink.android.ScreenLinkService.connectToWindows]），
 * 用户经常会反复连同一台 —— 所以把连过的地址存下来，下次一点就连。
 *
 * ⚠️ 这里**只记平板主动拨出去**的连接（host/port 都已知）。
 *    反方向（Windows 连进平板）拿不到"平板要拨哪个端口"，
 *    记下来只会是些没用的条目。
 */
data class HistoryEntry(
    /** 主机名或 IP。 */
    val host: String,

    /** 端口（跨网段做了端口转发时可能不是 [ProtocolPorts.TCP]）。 */
    val port: Int,

    /** 最后一次连接成功的时间戳（毫秒）。 */
    val lastUsedAt: Long,

    /** 对端报的标题（Windows 的会话名 / 窗口标题），只用于显示。 */
    val title: String = "",
) {
    /** 显示用：主机 + 端口（端口是默认端口时就不重复写出来）。 */
    fun display(defaultPort: Int = ProtocolPorts.TCP): String =
        if (port == defaultPort) host else "$host:$port"
}

/**
 * 历史记录的**编解码**（纯 Kotlin，可以单测）。
 *
 * 为什么自己写而不用 JSON：
 * - `org.json` 在 JVM 单元测试里是"未实现"的桩（调用直接抛异常），
 *   放在纯逻辑层就没法测了；
 * - 数据结构极简（一行一条、字段用制表符分隔），不值得引第三方库。
 *
 * 格式（每行一条）：
 * ```
 * host \t port \t lastUsedAt \t title
 * ```
 * 字段里的 `\t` / `\n` / `\` 都要转义，否则一行会被拆成两条。
 */
object HistoryCodec {

    /** 最多保留多少条历史（再多用户也不会去翻）。 */
    const val MAX_ENTRIES = 30

    private const val SEP = '\t'
    private const val ESC = '\\'

    /** 把历史列表编码成一段可以塞进 SharedPreferences 的文本。 */
    fun encode(entries: List<HistoryEntry>): String {
        if (entries.isEmpty()) return ""
        val sb = StringBuilder()
        for (e in entries.take(MAX_ENTRIES)) {
            sb.append(escape(e.host)).append(SEP)
            sb.append(e.port).append(SEP)
            sb.append(e.lastUsedAt).append(SEP)
            sb.append(escape(e.title))
            sb.append('\n')
        }
        return sb.toString()
    }

    /** 解析 [encode] 出来的文本；坏数据直接跳过，不让一条脏记录毁掉整个列表。 */
    fun decode(text: String?): List<HistoryEntry> {
        if (text.isNullOrEmpty()) return emptyList()
        val out = ArrayList<HistoryEntry>()
        for (line in text.split('\n')) {
            if (line.isEmpty()) continue
            val parts = splitEscaped(line)
            if (parts.size < 3) continue
            val host = unescape(parts[0])
            if (host.isEmpty()) continue
            val port = parts[1].toIntOrNull() ?: continue
            if (port !in 1..65535) continue
            val at = parts[2].toLongOrNull() ?: continue
            val title = if (parts.size >= 4) unescape(parts[3]) else ""
            out.add(HistoryEntry(host, port, at, title))
        }
        return out
    }

    /**
     * 把一条新记录并进历史列表。
     *
     * 规则：
     * - 同一个 `host:port` 只留一条（**主机名大小写不敏感**），
     *   并把它挪到最前面（最近用的排最前）；
     * - 保留旧记录的 `lastUsedAt`？不 —— 用新的（这次连接更近）。
     * - 超过 [MAX_ENTRIES] 截掉最老的。
     */
    fun merge(entries: List<HistoryEntry>, entry: HistoryEntry): List<HistoryEntry> {
        val key = entry.host.lowercase() + ":" + entry.port
        val rest = entries.filter { (it.host.lowercase() + ":" + it.port) != key }
        val out = ArrayList<HistoryEntry>(entries.size + 1)
        out.add(entry)
        out.addAll(rest)
        return if (out.size > MAX_ENTRIES) out.subList(0, MAX_ENTRIES).toList() else out
    }

    /** 删掉一条历史（用户不想再看到这台机器）。 */
    fun remove(entries: List<HistoryEntry>, host: String, port: Int): List<HistoryEntry> {
        val key = host.lowercase() + ":" + port
        return entries.filter { (it.host.lowercase() + ":" + it.port) != key }
    }

    // ---------------- 内部：转义 ----------------

    private fun escape(s: String): String {
        val sb = StringBuilder(s.length + 8)
        for (ch in s) {
            when (ch) {
                ESC -> sb.append(ESC).append(ESC)
                '\t' -> sb.append(ESC).append('t')
                '\n' -> sb.append(ESC).append('n')
                '\r' -> sb.append(ESC).append('r')
                else -> sb.append(ch)
            }
        }
        return sb.toString()
    }

    private fun unescape(s: String): String {
        if (!s.contains(ESC)) return s
        val sb = StringBuilder(s.length)
        var i = 0
        while (i < s.length) {
            val ch = s[i]
            if (ch == ESC && i + 1 < s.length) {
                when (val n = s[i + 1]) {
                    ESC -> { sb.append(ESC); i += 2 }
                    't' -> { sb.append('\t'); i += 2 }
                    'n' -> { sb.append('\n'); i += 2 }
                    'r' -> { sb.append('\r'); i += 2 }
                    else -> { sb.append(ch); i += 1 }
                }
            } else {
                sb.append(ch)
                i += 1
            }
        }
        return sb.toString()
    }

    /** 按**未转义**的制表符切分（转义过的 `\t` 是一个普通字符，不能切）。 */
    private fun splitEscaped(line: String): List<String> {
        val out = ArrayList<String>(4)
        val cur = StringBuilder()
        var i = 0
        while (i < line.length) {
            val ch = line[i]
            if (ch == ESC && i + 1 < line.length) {
                cur.append(ch).append(line[i + 1])
                i += 2
                continue
            }
            if (ch == SEP) {
                out.add(cur.toString())
                cur.setLength(0)
                i++
                continue
            }
            cur.append(ch)
            i++
        }
        out.add(cur.toString())
        return out
    }
}
