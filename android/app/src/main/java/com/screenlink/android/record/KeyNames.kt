package com.screenlink.android.record

/**
 * Windows 虚拟键码 → 可读名字（**纯函数**，可单测）。
 *
 * 为什么要映射：操作日志里只写 `KEY 65 down` 谁也看不懂，
 * 写成 `KEY A down` 才能"搜一下用户到底敲了什么"——
 * 这正是回看别人操作时最常用的手段（搜密码框里输的用户名、搜某一串命令）。
 *
 * 只覆盖常用的那些键；不认识的仍然写十六进制（`VK_0xXX`），
 * 至少能对着 Windows 的键码表反查。
 */
object KeyNames {

    private val NAMED = HashMap<Int, String>().apply {
        // 控制
        put(0x08, "Backspace")
        put(0x09, "Tab")
        put(0x0D, "Enter")
        put(0x1B, "Esc")
        put(0x20, "Space")
        put(0x2E, "Delete")
        put(0x2D, "Insert")
        put(0x24, "Home")
        put(0x23, "End")
        put(0x21, "PageUp")
        put(0x22, "PageDown")
        put(0x25, "Left")
        put(0x26, "Up")
        put(0x27, "Right")
        put(0x28, "Down")
        put(0x14, "CapsLock")
        put(0x90, "NumLock")
        put(0x91, "ScrollLock")
        put(0x2C, "PrintScreen")
        put(0x13, "Pause")
        // 修饰键
        put(0x10, "Shift")
        put(0x11, "Ctrl")
        put(0x12, "Alt")
        put(0x5B, "Win")
        put(0x5C, "Win")
        put(0xA0, "LShift")
        put(0xA1, "RShift")
        put(0xA2, "LCtrl")
        put(0xA3, "RCtrl")
        put(0xA4, "LAlt")
        put(0xA5, "RAlt")
        // 功能键
        for (i in 0..23) put(0x70 + i, "F${i + 1}")
        // 小键盘
        for (i in 0..9) put(0x60 + i, "Num$i")
        put(0x6A, "Num*")
        put(0x6B, "Num+")
        put(0x6D, "Num-")
        put(0x6E, "Num.")
        put(0x6F, "Num/")
    }

    /** 可打印 ASCII → 名字（字母 A-Z / 0-9 / 标点直接给字符）。 */
    fun name(vk: Int): String {
        NAMED[vk]?.let { return it }
        // VK_A..VK_Z = 0x41..0x5A
        if (vk in 0x41..0x5A) return vk.toChar().toString()
        // VK_0..VK_9 = 0x30..0x39
        if (vk in 0x30..0x39) return vk.toChar().toString()
        return String.format(java.util.Locale.US, "VK_0x%02X", vk)
    }

    /**
     * 一个字符 → 日志里怎么显示。
     *
     * 可打印字符原样给（`a`、`1`、`!`），
     * 其余给 `U+XXXX`（避免日志里出现看不见的控制字符）。
     */
    fun char(codePoint: Int): String {
        if (codePoint in 0x20..0x7E) return codePoint.toChar().toString()
        return String.format(java.util.Locale.US, "U+%04X", codePoint)
    }

    /** 修饰键位掩码 → 可读前缀（`Ctrl+Shift+`）。 */
    fun modifiers(mask: Int, modCtrl: Int, modAlt: Int, modShift: Int, modWin: Int): String {
        val sb = StringBuilder()
        if (mask and modCtrl != 0) sb.append("Ctrl+")
        if (mask and modAlt != 0) sb.append("Alt+")
        if (mask and modShift != 0) sb.append("Shift+")
        if (mask and modWin != 0) sb.append("Win+")
        return sb.toString()
    }
}
