package com.screenlink.android.session

import android.content.Context
import android.content.SharedPreferences
import android.util.Log

/**
 * 一对「已配对的电脑」。
 *
 * **密钥 [key] 是派生出来的 32 字节，不是配对码本身** ——
 * 配对码只用来跑一次 PBKDF2（约 200~400ms），算完就丢。
 * 这样以后每次连接只做 HMAC（微秒级），而且 prefs 里也不该留着一个
 * 能反推密钥的短密码（虽然它本来也只有 20 bit）。
 *
 * @param deviceIdHex 电脑的 16 字节标识（十六进制）。它是这台电脑的**身份**，
 *   同一台电脑换 IP 也还是同一个 deviceId。
 * @param keyHex 32 字节密钥（十六进制）。
 * @param name 电脑报上来的名字（仅显示用）。
 * @param address 最后一次连上它的地址（`host:port`，方便界面显示/重连）。
 * @param pairedAt 配对时间（毫秒），仅显示用。
 */
data class PairedPeer(
    val deviceIdHex: String,
    val keyHex: String,
    val name: String = "",
    val address: String = "",
    val pairedAt: Long = 0L,
) {
    /** 显示用名字：优先电脑报的名字，退回去用地址，再退回 id 前 8 位。 */
    fun display(): String = when {
        name.isNotEmpty() -> name
        address.isNotEmpty() -> address
        deviceIdHex.isNotEmpty() -> deviceIdHex.take(8)
        else -> "?"
    }
}

/**
 * 已配对电脑的**编解码**（纯 Kotlin，可 JVM 单测）。
 *
 * 为什么不写进 `ConnectionHistory`：历史记录是"连过哪些地址"（可能很多、
 * 会过期），配对是"信任哪些电脑"（少而久）。混在一起的话，
 * 用户清历史就等于把所有电脑的配对也删了 —— 那不是他要的效果。
 *
 * 格式（制表符分隔，每行一对）：
 * ```
 * deviceIdHex \t keyHex \t name \t address \t pairedAt
 * ```
 * 字段里的 `\t` / `\n` / `\` 都转义（名字是电脑自己报的，不可信）。
 */
object PairedPeersCodec {

    /** 最多记多少台（用户不太可能配对上几十台，多了也没意义）。 */
    const val MAX_PEERS = 20

    private const val SEP = '\t'
    private const val ESC = '\\'

    fun encode(peers: List<PairedPeer>): String {
        if (peers.isEmpty()) return ""
        val sb = StringBuilder()
        for (p in peers.take(MAX_PEERS)) {
            sb.append(p.deviceIdHex).append(SEP)   // 十六进制，不含需转义的字符
            sb.append(p.keyHex).append(SEP)
            sb.append(escape(p.name)).append(SEP)
            sb.append(escape(p.address)).append(SEP)
            sb.append(p.pairedAt)
            sb.append('\n')
        }
        return sb.toString()
    }

    /**
     * 解析 [encode] 的输出。
     *
     * 坏行直接跳过 —— prefs 里的东西可能是旧版本写的、也可能被截断，
     * 一条脏记录不该让整台平板"再也连不上任何电脑"。
     */
    fun decode(text: String?): List<PairedPeer> {
        if (text.isNullOrEmpty()) return emptyList()
        val out = ArrayList<PairedPeer>()
        for (line in text.split('\n')) {
            if (line.isEmpty()) continue
            val parts = splitEscaped(line)
            if (parts.size < 2) continue
            val deviceId = parts[0]
            val key = parts[1]
            // 长度必须正好是 16 / 32 字节的十六进制，否则这条记录没用
            if (deviceId.length != 32 || key.length != 64) continue
            if (!deviceId.all { isHex(it) } || !key.all { isHex(it) }) continue
            val name = if (parts.size >= 3) unescape(parts[2]) else ""
            val addr = if (parts.size >= 4) unescape(parts[3]) else ""
            val at = if (parts.size >= 5) parts[4].toLongOrNull() ?: 0L else 0L
            out.add(PairedPeer(deviceId.lowercase(), key.lowercase(), name, addr, at))
        }
        return out
    }

    /** 按 deviceId 找一台（大小写不敏感）。 */
    fun find(peers: List<PairedPeer>, deviceIdHex: String): PairedPeer? {
        val want = deviceIdHex.lowercase()
        return peers.firstOrNull { it.deviceIdHex == want }
    }

    /**
     * 插入或更新一台（同一个 deviceId 只留一条）。
     *
     * 更新时**换成新的密钥**：电脑那边重新生成过配对码，旧密钥就作废了。
     */
    fun upsert(peers: List<PairedPeer>, peer: PairedPeer): List<PairedPeer> {
        val want = peer.deviceIdHex.lowercase()
        val out = ArrayList<PairedPeer>(peers.size + 1)
        out.add(peer)
        out.addAll(peers.filter { it.deviceIdHex.lowercase() != want })
        return if (out.size > MAX_PEERS) out.subList(0, MAX_PEERS).toList() else out
    }

    /** 删掉一台（用户点「忘记这台电脑」）。 */
    fun remove(peers: List<PairedPeer>, deviceIdHex: String): List<PairedPeer> {
        val want = deviceIdHex.lowercase()
        return peers.filter { it.deviceIdHex.lowercase() != want }
    }

    private fun isHex(c: Char): Boolean =
        c in '0'..'9' || c in 'a'..'f' || c in 'A'..'F'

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
                sb.append(ch); i += 1
            }
        }
        return sb.toString()
    }

    private fun splitEscaped(line: String): List<String> {
        val out = ArrayList<String>(6)
        val cur = StringBuilder()
        var i = 0
        while (i < line.length) {
            val ch = line[i]
            if (ch == ESC && i + 1 < line.length) {
                cur.append(ch).append(line[i + 1]); i += 2; continue
            }
            if (ch == SEP) { out.add(cur.toString()); cur.setLength(0); i += 1; continue }
            cur.append(ch); i += 1
        }
        out.add(cur.toString())
        return out
    }
}

/**
 * 已配对电脑的持久化（独立 prefs 文件 `screenlink_pairing`）。
 *
 * 为什么不跟 `screenlink` 混：那份是服务配置，服务重启 / 切换语言时会整份重写，
 * 里面的字段可能被覆盖（`ConnectionHistory` 已经因为这个教训单独用了一份）。
 *
 * ⚠️ 密钥是**明文**存在 prefs 里的。Android 上没有任何"应用私有存储之外"
 *    的读取途径（非 root 设备上别的 App 读不到 `/data/data/<pkg>/shared_prefs/`），
 *    所以这里不额外加密 —— 再套一层用同一份密钥加密的加密，等于没加密。
 */
class PairedPeerStore(context: Context) {

    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    fun list(): List<PairedPeer> {
        val raw = try {
            prefs.getString(KEY_PEERS, null)
        } catch (e: Exception) {
            Log.w(TAG, "读取配对记录失败: ${e.message}")
            null
        }
        return PairedPeersCodec.decode(raw)
    }

    /** 记一台（配对成功后调用）。 */
    fun remember(peer: PairedPeer): List<PairedPeer> {
        val merged = PairedPeersCodec.upsert(list(), peer)
        persist(merged)
        return merged
    }

    /** 按 deviceId 找一台。 */
    fun find(deviceIdHex: String): PairedPeer? =
        PairedPeersCodec.find(list(), deviceIdHex)

    /** 忘掉一台（电脑重新生成配对码之后，旧密钥必须清掉）。 */
    fun forget(deviceIdHex: String): List<PairedPeer> {
        val left = PairedPeersCodec.remove(list(), deviceIdHex)
        persist(left)
        return left
    }

    fun clear() {
        try {
            prefs.edit().remove(KEY_PEERS).apply()
        } catch (e: Exception) {
            Log.w(TAG, "清空配对记录失败: ${e.message}")
        }
    }

    private fun persist(peers: List<PairedPeer>) {
        try {
            prefs.edit().putString(KEY_PEERS, PairedPeersCodec.encode(peers)).apply()
        } catch (e: Exception) {
            Log.w(TAG, "保存配对记录失败: ${e.message}")
        }
    }

    private companion object {
        const val TAG = "PairedPeerStore"
        const val PREFS_NAME = "screenlink_pairing"
        const val KEY_PEERS = "peers"
    }
}