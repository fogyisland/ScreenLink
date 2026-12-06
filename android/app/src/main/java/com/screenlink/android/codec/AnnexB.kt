package com.screenlink.android.codec

/**
 * H.264 Annex-B 字节流解析工具。
 *
 * Annex-B 使用 00 00 01 (3 字节) 或 00 00 00 01 (4 字节) 起始码分隔 NAL 单元。
 * 一个 VideoFrame 消息 = 一个访问单元 = 若干个 NAL 单元（可能包含 SPS/PPS）。
 */
object AnnexB {

    /** 4 字节起始码，csd-0 / csd-1 需要带这个前缀 */
    val START_CODE_4 = byteArrayOf(0x00, 0x00, 0x00, 0x01)

    /** 一个 NAL 单元 */
    class Nal(val type: Int, val payload: ByteArray) {
        override fun toString(): String = "NAL(type=$type, size=${payload.size})"
    }

    /**
     * 把一个 Annex-B 访问单元拆分为 NAL 列表。
     * payload 中不含起始码，但包含 NAL 头字节（低 5 位为 nal_unit_type）。
     */
    fun split(data: ByteArray): List<Nal> {
        val starts = ArrayList<Int>()   // 起始码起始位置
        val lengths = ArrayList<Int>()  // 起始码长度

        var i = 0
        val n = data.size
        while (i + 2 < n) {
            // 先匹配 4 字节起始码，避免把 00 00 00 01 误判成 3 字节起始码
            if (i + 3 < n && data[i] == 0.toByte() && data[i + 1] == 0.toByte() &&
                data[i + 2] == 0.toByte() && data[i + 3] == 1.toByte()
            ) {
                starts.add(i); lengths.add(4); i += 4
            } else if (data[i] == 0.toByte() && data[i + 1] == 0.toByte() && data[i + 2] == 1.toByte()) {
                starts.add(i); lengths.add(3); i += 3
            } else {
                i++
            }
        }
        if (starts.isEmpty()) return emptyList()

        val result = ArrayList<Nal>(starts.size)
        for (k in starts.indices) {
            val nalStart = starts[k] + lengths[k]
            val nalEnd = if (k + 1 < starts.size) starts[k + 1] else n
            // 去掉尾部填充的 0 字节
            var end = nalEnd
            while (end > nalStart && data[end - 1] == 0.toByte()) end--
            if (end <= nalStart) continue
            val payload = data.copyOfRange(nalStart, end)
            val type = payload[0].toInt() and 0x1F
            result.add(Nal(type, payload))
        }
        return result
    }

    /**
     * 取出指定类型的 NAL（不含起始码）。
     */
    fun findNal(data: ByteArray, type: Int): ByteArray? =
        split(data).firstOrNull { it.type == type }?.payload

    /**
     * 构造带 4 字节起始码的 CSD 数据（csd-0 = SPS，csd-1 = PPS）。
     */
    fun toCsd(nalPayload: ByteArray): ByteArray {
        val out = ByteArray(START_CODE_4.size + nalPayload.size)
        START_CODE_4.copyInto(out, 0)
        nalPayload.copyInto(out, START_CODE_4.size)
        return out
    }
}
