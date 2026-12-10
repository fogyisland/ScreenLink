package com.screenlink.android

/**
 * 文件名净化：把**对端给的**文件名变成一个能安全落盘的名字。
 *
 * ⚠️ 为什么必须净化（这不是"洁癖"，有真实后果）：
 *
 * 对端的 FileBegin 里带一个 name，我们拿去落盘。只靠 `File(name).name`
 * 挡路径分隔符是不够的：
 *
 * | 名字      | `File(name).name` 之后 | 后果
 * |-----------|------------------------|------
 * | `..`      | `..`（没变！）          | 写进接收目录的**上一层**
 * | 含 `\n`   | 原样                    | **日志伪造** + UI 文本伪造
 * | 超长名    | 原样                    | 落盘抛异常 → 文件永远停在 .part
 * | `.` / 空  | 原样                    | 各种怪结果
 *
 * ⚠️ Windows 端有一份等价实现（`SafeFileName.cs`）——
 *    **两边的规则必须一致**，否则同一个文件在两端落出来的名字不一样，
 *    用户会觉得"文件名被改了"。
 *
 * 注：Android/Linux 上**没有** Windows 那套保留设备名（NUL/CON/…），
 *    但为了两端一致，这里也照样处理。
 */
object SafeFileName {

    /** 名字最长多少字符（不含路径）。 */
    const val MAX_LENGTH = 128

    /** Windows 保留设备名（Android 上无害，但保持两端一致）。 */
    private val RESERVED = setOf(
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    )

    /** 非法字符：路径分隔符 + NTFS 保留字符 + 控制字符。 */
    private fun isIllegal(c: Char): Boolean =
        c < ' ' || c == '<' || c == '>' || c == ':' || c == '"' ||
            c == '/' || c == '\\' || c == '|' || c == '?' || c == '*'

    /**
     * 净化文件名。**永远返回一个非空、只含安全字符的名字**。
     *
     * @param raw 对端给的名字（不可信）
     * @param fallback 净化后为空时用的兜底名
     */
    fun sanitize(raw: String?, fallback: String = "file"): String {
        if (raw.isNullOrBlank()) return fallback

        // ① 只取最后一段（挡掉目录分隔符）。
        //    注意 `File("..").name` 会**原样返回 ".."**，所以还得继续往下走。
        var leaf = raw
        val cut = leaf.lastIndexOfAny(charArrayOf('/', '\\', ':'))
        if (cut >= 0) leaf = leaf.substring(cut + 1)

        // ② 去掉非法字符（控制字符含 \n \r \t —— 会伪造日志）
        val sb = StringBuilder(leaf.length)
        for (c in leaf) if (!isIllegal(c)) sb.append(c)
        var name = sb.toString().trim()

        // ③ 去掉结尾的点和空格
        name = name.trimEnd('.', ' ')

        // ④ 挡掉 "." / ".."（上跳）
        if (name.isEmpty() || name == "." || name == "..") return fallback

        // ⑤ 保留设备名 → 在设备名部分后面插下划线（"NUL.txt" → "NUL_.txt"）
        val dot = name.indexOf('.')
        val stem = if (dot < 0) name else name.substring(0, dot)
        if (stem.uppercase() in RESERVED) {
            name = if (dot < 0) name + "_" else stem + "_" + name.substring(dot)
        }

        // ⑥ 太长 → 截断（保留扩展名）
        if (name.length > MAX_LENGTH) {
            val extIdx = name.lastIndexOf('.')
            var ext = if (extIdx >= 0) name.substring(extIdx) else ""
            if (ext.length > 16) ext = ""
            var keep = MAX_LENGTH - ext.length
            if (keep < 1) keep = 1
            name = name.substring(0, keep) + ext
        }

        return if (name.isEmpty()) fallback else name
    }
}
