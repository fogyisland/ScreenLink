package com.screenlink.android.net

import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec
import javax.crypto.spec.SecretKeySpec

/**
 * 网络链路配对的密码学原语（纯 Kotlin，无 Android 依赖 → 可在 JVM 单测里直接测）。
 *
 * 设计见 `docs/PAIRING-PLAN.md`。要点：
 *
 * * **配对码只有 6 位数字（约 20 bit）**，所以要靠 [PBKDF2_ITERATIONS] 的慢派生
 *   抬高离线穷举成本，并靠 [LinkAuthThrottle] 限制在线尝试。
 * * **配对码只在首次配对时跑一次 KDF**；配对成功后两端各自持久化派生出来的
 *   [KEY_SIZE] 字节密钥，之后每次连接只做 HMAC（微秒级，不影响连接速度）。
 * * **每次连接都不一样**：平板在 `Ready` 里给一个 [NONCE_SIZE] 字节的随机数，
 *   两端用它算 MAC，所以抓到的握手包重放没用。
 *
 * ⚠️ 这份实现必须与 Windows 侧 `windows/ScreenLink.Windows.Core/Protocol/LinkAuth.cs`
 *    逐字节一致（salt 常量、MAC 前缀、拼接顺序）。改任何一处都要两端同时改，
 *    并用 `MfTest.exe auth` 导出的十六进制做交叉验证（见 `LinkAuthCrossLangTest`）。
 */
object LinkAuth {

    /** 随机数长度（字节）。 */
    const val NONCE_SIZE = 16

    /** MAC 长度（HMAC-SHA256）。 */
    const val MAC_SIZE = 32

    /** 电脑标识长度（字节）。 */
    const val DEVICE_ID_SIZE = 16

    /** 派生密钥长度。 */
    const val KEY_SIZE = 32

    /**
     * PBKDF2 迭代次数。
     *
     * 实测（这台机器的平板）：60 万轮约 200~400ms。只在首次配对时跑，
     * 用户输完配对码等这半秒是能接受的；而攻击者每猜一次要付同样的代价，
     * 配合在线退避后单个 IP 每秒试不到 2 次。
     */
    const val PBKDF2_ITERATIONS = 600_000

    /** 派生用的 salt 后缀 —— 换版本时改这里，等于让所有旧密钥失效。 */
    private const val SALT_SUFFIX = "ScreenLink-Pair-v1"

    /** MAC 的域分隔前缀：两个方向用不同前缀，免得把对方的 MAC 原样回放。 */
    private const val MAC_PREFIX_WINDOWS = "SCREENLINK-AUTH/W"
    private const val MAC_PREFIX_TABLET = "SCREENLINK-AUTH/A"

    private val random = SecureRandom()

    /**
     * 由配对码 + 电脑标识派生密钥。
     *
     * @param pairingCode 用户输入的 6 位数字（允许带空格/连字符，内部会剥掉）。
     * @param deviceId 这台**电脑**的标识（16 字节）。进 salt 的作用是：
     *   同一串配对码在不同电脑上派生出**不同**的密钥，
     *   一台电脑的配对码泄露不会连累其它电脑。
     * @return 32 字节密钥；配对码为空时返回 null（调用方应提示"还没配对"）。
     */
    fun deriveKey(pairingCode: String, deviceId: ByteArray): ByteArray? {
        val code = normalizeCode(pairingCode)
        if (code.isEmpty() || deviceId.size != DEVICE_ID_SIZE) return null

        // salt = deviceId ‖ "ScreenLink-Pair-v1"
        val suffix = SALT_SUFFIX.toByteArray(Charsets.US_ASCII)
        val salt = ByteArray(deviceId.size + suffix.size)
        deviceId.copyInto(salt, 0)
        suffix.copyInto(salt, deviceId.size)

        val spec = PBEKeySpec(code.toCharArray(), salt, PBKDF2_ITERATIONS, KEY_SIZE * 8)
        return try {
            SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
        } catch (e: Exception) {
            // 极老的平台没有 PBKDF2WithHmacSHA256（API 26+ 一定有），
            // 退回 PBKDF2WithHmacSHA1 也能用 —— 但两端密钥会不一致，
            // 所以这里明确失败而不是静默降级（宁可连不上也不要出现"有时能连"的怪状态）。
            null
        } finally {
            spec.clearPassword()
        }
    }

    /** 电脑端（Windows）发给平板的 MAC。 */
    fun computeWindowsMac(key: ByteArray, deviceId: ByteArray, nonce: ByteArray): ByteArray =
        hmac(key, MAC_PREFIX_WINDOWS, deviceId, nonce)

    /** 平板发给电脑的 MAC。 */
    fun computeTabletMac(key: ByteArray, deviceId: ByteArray, nonce: ByteArray): ByteArray =
        hmac(key, MAC_PREFIX_TABLET, deviceId, nonce)

    /** 生成一个随机 nonce。 */
    fun newNonce(): ByteArray = ByteArray(NONCE_SIZE).also { random.nextBytes(it) }

    /** 生成一个新的电脑标识。 */
    fun newDeviceId(): ByteArray = ByteArray(DEVICE_ID_SIZE).also { random.nextBytes(it) }

    /**
     * 定长时间比较（避免按字节提前返回泄露"前几位猜对了"）。
     *
     * `MessageDigest.isEqual` 在 Android 上就是定长的，但长度不同会立刻返回 false ——
     * 长度本身不是秘密，可以接受。
     */
    fun macEquals(a: ByteArray?, b: ByteArray?): Boolean {
        if (a == null || b == null) return false
        if (a.size != b.size) return false
        return MessageDigest.isEqual(a, b)
    }

    /** 剥掉空格 / 连字符，只留数字。非数字字符原样保留（不静默改写成"看起来对"的码）。 */
    fun normalizeCode(raw: String): String =
        raw.filter { it != ' ' && it != '-' && it != '\t' }

    /** 是不是合法的 6 位配对码。 */
    fun isValidCode(raw: String): Boolean {
        val c = normalizeCode(raw)
        return c.length == 6 && c.all { it in '0'..'9' }
    }

    /** 按 `123 456` 的样式分组显示（便于用户抄写/核对）。 */
    fun formatCode(raw: String): String {
        val c = normalizeCode(raw)
        return if (c.length == 6) c.substring(0, 3) + " " + c.substring(3) else c
    }

    /** 十六进制工具（存 prefs / 日志用）。 */
    fun toHex(bytes: ByteArray): String {
        val sb = StringBuilder(bytes.size * 2)
        for (b in bytes) {
            val v = b.toInt() and 0xFF
            sb.append(HEX[v ushr 4]).append(HEX[v and 0x0F])
        }
        return sb.toString()
    }

    /** 解析十六进制；长度不对返回 null（不抛异常，坏数据当"没有"处理）。 */
    fun fromHex(hex: String?): ByteArray? {
        if (hex == null || hex.length % 2 != 0) return null
        val out = ByteArray(hex.length / 2)
        for (i in out.indices) {
            val hi = hexDigit(hex[i * 2])
            val lo = hexDigit(hex[i * 2 + 1])
            if (hi < 0 || lo < 0) return null
            out[i] = ((hi shl 4) or lo).toByte()
        }
        return out
    }

    private const val HEX = "0123456789abcdef"

    private fun hexDigit(c: Char): Int = when (c) {
        in '0'..'9' -> c - '0'
        in 'a'..'f' -> c - 'a' + 10
        in 'A'..'F' -> c - 'A' + 10
        else -> -1
    }

    /**
     * HMAC-SHA256(key, prefix ‖ deviceId ‖ nonce)。
     *
     * 三段都要包含：
     * * `deviceId` —— 把 MAC 绑死在这台电脑上，同一密钥换台机器就不匹配；
     * * `nonce` —— 一次一密，重放无效；
     * * 方向前缀 —— 两个方向的 MAC 不能互换（否则对端把收到的 MAC 原样发回来就能骗过）。
     */
    private fun hmac(key: ByteArray, prefix: String, deviceId: ByteArray, nonce: ByteArray): ByteArray {
        val p = prefix.toByteArray(Charsets.US_ASCII)
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        mac.update(p)
        mac.update(deviceId)
        mac.update(nonce)
        return mac.doFinal()
    }
}
