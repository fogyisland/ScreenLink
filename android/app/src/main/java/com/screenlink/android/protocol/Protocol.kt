package com.screenlink.android.protocol
import android.view.KeyEvent

import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets

/**
 * ScreenLink 传输协议 v1 的编解码实现。
 *
 * 帧格式（见 docs/PROTOCOL.md）：
 * ```
 * +--------+------------------+------------------+
 * | type   | length (u32 LE)  | payload          |
 * | 1 byte | 4 bytes          | length bytes     |
 * +--------+------------------+------------------+
 * ```
 * payload 内部多字节整数一律小端，浮点为 IEEE754 小端，字符串为 UTF-8（u16 长度前缀）。
 */
object MsgType {
    // Windows -> Android
    const val HELLO = 0x01
    const val STREAM_CONFIG = 0x02
    const val VIDEO_FRAME = 0x03
    const val VIDEO_PARAMS = 0x04
    const val PING = 0x05
    const val BYE = 0x06

    // Android -> Windows
    const val READY = 0x11
    const val INPUT = 0x12
    const val PONG = 0x13
    const val STATS = 0x14
    const val HELLO_ACK = 0x15

    /** Android -> Windows：平板端更新选项（触摸回传开关） */
    const val SET_OPTIONS = 0x16

    /** Windows -> Android：可投屏的 Windows 会话列表 */
    const val SESSION_LIST = 0x17

    /** Windows -> Android：平板端请求切换到某个 Windows 会话 */
    const val SELECT_SESSION = 0x18

    /** Windows -> Android：运行状态（能否注入输入等） */
    const val STATUS = 0x19

    /** Android -> Windows：键盘事件 */
    const val KEY_EVENT = 0x1A

    /**
     * 双向：认证失败通知（0x27）。
     *
     * payload: `result:u8, msgLen:u16, msg:utf8`
     *
     * 为什么需要这条：`HelloAck` 是 A->W 方向，**Windows 没法用它回话**。
     * Windows 验不过平板发来的 MAC 时就得单独发一条 —— 否则平板只能干等到
     * 超时，用户看到的是"一直转圈"，不是"配对码不对"。
     */
    const val AUTH_FAIL = 0x27

    /**
     * Android -> Windows：远程登录（用户在平板上输入用户名/密码）。
     *
     * payload: userLen:u16, user:utf8, pwdLen:u16, pwd:utf8
     */
    const val REMOTE_LOGON = 0x1C

    /** Android -> Windows：发送 Ctrl+Alt+Del（安全注意序列），无 payload */
    const val CTRL_ALT_DEL = 0x1B

    /**
     * Windows -> Android：可投屏的**显示器列表**（主屏 / 副屏）。
     *
     * payload: count:u32，然后每项
     * { index:u32, left:i32, top:i32, width:u32, height:u32,
     *   flags:u8(bit0=isPrimary), nameLen:u16, name:utf8 }
     */
    const val DISPLAY_LIST = 0x1D

    /**
     * Android -> Windows：平板端选择投**哪个显示器**。
     *
     * payload: index:u32（0xFFFFFFFF = 整个虚拟桌面）
     */
    const val SELECT_DISPLAY = 0x1E

    /**
     * 文件传输：发起方开始传文件（文件开始）。
     *
     * payload: nameLen:u16, name:utf8, totalSize:u32 [, reqIdLen:u16, reqId:utf8]
     *
     * reqId 是可选尾巴（见 [buildFileBegin]）：
     *   * 用户在平板上自己点发送 → 空串；
     *   * Windows 请求下载（[FILE_GET_REQ]）→ 回带同一个 id，这样 PC 端能把
     *     "这个文件是我刚请求的"和用户手动发的区分开。
     * 老版本 Windows 只读前三段，多出来的那段它自然忽略。
     */
    const val FILE_BEGIN = 0x1F

    /**
     * 文件传输：文件数据块，payload 就是原始文件字节。
     */
    const val FILE_CHUNK = 0x20

    /**
     * 文件传输：文件传输结束（接收方写盘后回 FileAck）。
     * payload: 无
     */
    const val FILE_END = 0x21

    /**
     * 文件传输：接收方确认已把文件落盘（回复 FileEnd）。
     * payload: savedPathLen:u16, savedPath:utf8 [, reqIdLen:u16, reqId:utf8]
     */
    const val FILE_ACK = 0x22

    /**
     * Windows -> Android：列一个目录。
     *
     * payload: reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8
     *
     * `relPath` 是**相对路径**（相对平板的可浏览根，用 `/` 分隔，"" 表示根）。
     * 平板自己把相对路径映射到真实文件 / SAF document id，
     * Windows 端不需要（也不应该）知道 `/storage/emulated/0/...` 这种绝对路径。
     */
    const val FILE_LIST_REQ = 0x23

    /**
     * Android -> Windows：目录列表结果。
     *
     * payload: reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8,
     *          rootCount:u8, { rootIdLen:u16, rootId:utf8, rootNameLen:u16, rootName:utf8 }*,
     *          count:u32, { nameLen:u16, name:utf8, size:u32, flags:u8, mtime:u64 }*
     *   flags: bit0 = 是目录
     *
     * `rootCount` 只在 `relPath` 为空（列根）时有内容 —— PC 端用它展示
     * 「接收目录」「手机上的（SAF）」几个根，让用户选进哪个。
     */
    const val FILE_LIST_RESP = 0x24

    /**
     * Windows -> Android：请把某个文件发给我（平板作为发起方回传）。
     *
     * payload: reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8
     *
     * 平板收到后立刻用 FILE_BEGIN/CHUNK/END 回传，并在 FILE_BEGIN 里
     * 带回同一个 reqId。
     */
    const val FILE_GET_REQ = 0x25

    /**
     * Android -> Windows：请求**重新扫描**显示器。
     *
     * payload: 无
     *
     * 用户插拔了显示器 / 改了 Windows 的扩展屏设置后，平板上这份列表就旧了
     * （Windows 只在连接时主动推一次 DisplayList）。点「扫描」发这条，
     * Windows 重新枚举一遍再回一个 DisplayList。
     *
     * ⚠️ 老版本 Windows 收到会走 default 分支忽略 —— 不破坏兼容。
     */
    const val REQUEST_DISPLAY_LIST = 0x26

    /** SelectDisplay 里表示"整个虚拟桌面"的值 */
    const val DISPLAY_INDEX_ALL = 0xFFFFFFFFL

    /** KeyEvent.modifiers 的位标记 */
    const val MOD_CTRL = 1
    const val MOD_ALT = 2
    const val MOD_SHIFT = 4
    const val MOD_WIN = 8

    /** Status.flags 的 bit0：当前无法注入输入（Windows 会话已断开） */
    const val STATUS_INPUT_UNAVAILABLE = 0x1

    /** Windows -> Android：采集目标没有画面（控制台会话没人登录等） */
    const val STATUS_NO_PICTURE = 0x2

    /** Windows -> Android：刚刚发送了 Ctrl+Alt+Del */
    const val STATUS_CTRL_ALT_DEL = 0x4

    /** Windows -> Android：Ctrl+Alt+Del 没能送达（目标会话没有登录用户） */
    const val STATUS_CTRL_ALT_DEL_FAILED = 0x8

    /**
     * Windows -> Android：当前停在 Windows 登录界面（安全桌面）。
     *
     * 这时 Windows 禁止任何程序注入键盘/鼠标（SendInput → ACCESS_DENIED），
     * 平板上的点击和按键都不会生效 —— 必须明确告诉用户。
     */
    const val STATUS_SECURE_DESKTOP = 0x10

    /** SetOptions.flags 的 bit0：请求开启触摸回传 */
    const val OPTION_TOUCH_RETURN = 0x1

    fun name(type: Int): String = when (type) {
        HELLO -> "Hello"
        STREAM_CONFIG -> "StreamConfig"
        VIDEO_FRAME -> "VideoFrame"
        VIDEO_PARAMS -> "VideoParams"
        PING -> "Ping"
        BYE -> "Bye"
        READY -> "Ready"
        INPUT -> "Input"
        PONG -> "Pong"
        STATS -> "Stats"
        HELLO_ACK -> "HelloAck"
        SET_OPTIONS -> "SetOptions"
        SESSION_LIST -> "SessionList"
        SELECT_SESSION -> "SelectSession"
        STATUS -> "Status"
        KEY_EVENT -> "KeyEvent"
        CTRL_ALT_DEL -> "CtrlAltDel"
        REMOTE_LOGON -> "RemoteLogon"
        DISPLAY_LIST -> "DisplayList"
        SELECT_DISPLAY -> "SelectDisplay"
        FILE_BEGIN -> "FileBegin"
        FILE_CHUNK -> "FileChunk"
        FILE_END -> "FileEnd"
        FILE_ACK -> "FileAck"
        FILE_LIST_REQ -> "FileListReq"
        FILE_LIST_RESP -> "FileListResp"
        FILE_GET_REQ -> "FileGetReq"
        REQUEST_DISPLAY_LIST -> "RequestDisplayList"
        AUTH_FAIL -> "AuthFail"
        else -> "Unknown(0x" + Integer.toHexString(type) + ")"
    }
}

/**
 * 一个可投屏的 Windows 会话。
 *
 * @param id        Windows 会话号
 * @param userName  登录用户名
 * @param isConsole 是否物理控制台会话（RDP/网络会话为 false）
 */
data class SessionEntry(
    val id: Int,
    val userName: String,
    val isConsole: Boolean
) {
    /**
     * 简短描述（**语言无关，仅用于日志/调试**），例如 `session 4 · Administrator (console)`。
     *
     * ⚠️ **不要拿它当界面文字** —— 界面文案必须跟着语言走，由 UI 层用资源拼
     * （`R.string.session_item` / `R.string.session_console_suffix`），
     * 否则应用内切换语言时这一行不会变。
     */
    fun display(): String = "session $id · $userName${if (isConsole) " (console)" else ""}"
}

/**
 * 构造 KeyEvent 的负载。
 *
 * @param vkCode Windows 虚拟键码（0 表示没有）
 * @param unicodeChar 字符的 Unicode 码点（0 表示没有）
 * @param down true = 按下
 * @param modifiers 修饰键位掩码（MOD_* ）
 */
fun buildKeyEvent(vkCode: Int, unicodeChar: Int, down: Boolean, modifiers: Int): ByteArray =
    PayloadWriter(16)
        .u32(vkCode.toLong())
        .u32(unicodeChar.toLong())
        .u8(if (down) 1 else 0)
        .u8(modifiers)
        .toByteArray()

/**
 * Android KeyEvent → Windows 虚拟键码（VK_*）的映射表。
 *
 * 只覆盖常用的按键；字母和数字按 VK 码表直接对应
 * （A-Z = 0x41..0x5A，0-9 = 0x30..0x39）。
 */
object KeyMap {
    /** 特殊键的映射（Android keyCode → Windows VK）。 */
    private val SPECIAL = mapOf(
        KeyEvent.KEYCODE_ENTER to 0x0D,          // VK_RETURN
        KeyEvent.KEYCODE_TAB to 0x09,            // VK_TAB
        KeyEvent.KEYCODE_DEL to 0x08,            // VK_BACK（Android 的 DEL 键就是退格）
        KeyEvent.KEYCODE_FORWARD_DEL to 0x2E,    // VK_DELETE（向前删除）
        KeyEvent.KEYCODE_ESCAPE to 0x1B,         // VK_ESCAPE
        KeyEvent.KEYCODE_SPACE to 0x20,          // VK_SPACE
        KeyEvent.KEYCODE_INSERT to 0x2D,         // VK_INSERT
        KeyEvent.KEYCODE_HOME to 0x24,           // VK_HOME
        KeyEvent.KEYCODE_MOVE_END to 0x23,       // VK_END
        KeyEvent.KEYCODE_PAGE_UP to 0x21,        // VK_PRIOR
        KeyEvent.KEYCODE_PAGE_DOWN to 0x22,      // VK_NEXT
        KeyEvent.KEYCODE_DPAD_LEFT to 0x25,       // VK_LEFT
        KeyEvent.KEYCODE_DPAD_RIGHT to 0x27,      // VK_RIGHT
        KeyEvent.KEYCODE_DPAD_UP to 0x26,         // VK_UP
        KeyEvent.KEYCODE_DPAD_DOWN to 0x28,       // VK_DOWN
        KeyEvent.KEYCODE_MOVE_HOME to 0x24,
        KeyEvent.KEYCODE_FORWARD_DEL to 0x2E,
        KeyEvent.KEYCODE_CTRL_LEFT to 0x11,       // VK_CONTROL
        KeyEvent.KEYCODE_CTRL_RIGHT to 0x11,
        KeyEvent.KEYCODE_ALT_LEFT to 0x12,        // VK_MENU
        KeyEvent.KEYCODE_ALT_RIGHT to 0x12,
        KeyEvent.KEYCODE_SHIFT_LEFT to 0x10,      // VK_SHIFT
        KeyEvent.KEYCODE_SHIFT_RIGHT to 0x10,
        KeyEvent.KEYCODE_META_LEFT to 0x5B,       // VK_LWIN
        KeyEvent.KEYCODE_META_RIGHT to 0x5C,      // VK_RWIN
        KeyEvent.KEYCODE_F1 to 0x70,
        KeyEvent.KEYCODE_F2 to 0x71,
        KeyEvent.KEYCODE_F3 to 0x72,
        KeyEvent.KEYCODE_F4 to 0x73,
        KeyEvent.KEYCODE_F5 to 0x74,
        KeyEvent.KEYCODE_F6 to 0x75,
        KeyEvent.KEYCODE_F7 to 0x76,
        KeyEvent.KEYCODE_F8 to 0x77,
        KeyEvent.KEYCODE_F9 to 0x78,
        KeyEvent.KEYCODE_F10 to 0x79,
        KeyEvent.KEYCODE_F11 to 0x7A,
        KeyEvent.KEYCODE_F12 to 0x7B,
        KeyEvent.KEYCODE_PLUS to 0xBB,            // VK_OEM_PLUS
        KeyEvent.KEYCODE_MINUS to 0xBD,           // VK_OEM_MINUS
        KeyEvent.KEYCODE_EQUALS to 0xBB,
        KeyEvent.KEYCODE_LEFT_BRACKET to 0xDB,    // VK_OEM_4
        KeyEvent.KEYCODE_RIGHT_BRACKET to 0xDD,   // VK_OEM_6
        KeyEvent.KEYCODE_BACKSLASH to 0xDC,      // VK_OEM_5
        KeyEvent.KEYCODE_SEMICOLON to 0xBA,       // VK_OEM_1
        KeyEvent.KEYCODE_APOSTROPHE to 0xDE,     // VK_OEM_7
        KeyEvent.KEYCODE_GRAVE to 0xC0,          // VK_OEM_3
        KeyEvent.KEYCODE_COMMA to 0xBC,           // VK_OEM_COMMA
        KeyEvent.KEYCODE_PERIOD to 0xBE,          // VK_OEM_PERIOD
        KeyEvent.KEYCODE_SLASH to 0xBF,           // VK_OEM_2
    )

    /** 把 Android keyCode 转成 Windows 虚拟键码；没有映射时返回 0。 */
    fun toVk(androidKeyCode: Int): Int = when {
        // 注意：Android 的 keycode 不是 ASCII 码（KEYCODE_A=29，而 'A'=0x41），
        // 必须显式加上 ASCII 偏移，不能直接用 keycode。
        androidKeyCode in KeyEvent.KEYCODE_A..KeyEvent.KEYCODE_Z ->
            0x41 + (androidKeyCode - KeyEvent.KEYCODE_A)
        androidKeyCode in KeyEvent.KEYCODE_0..KeyEvent.KEYCODE_9 ->
            0x30 + (androidKeyCode - KeyEvent.KEYCODE_0)
        else -> SPECIAL[androidKeyCode] ?: 0
    }
}

/**
 * 解析 Ping(0x05) 负载里的 id。
 *
 * ⚠️ **payload 长度不足 4 字节时不能抛**。
 *
 * 协议（docs/PROTOCOL.md）只写了 Ping 的 payload 是 `id:u32`，
 * **没有约定 payload 长度**。Windows 端现在总是发 4 字节，所以一直没事；
 * 但只要对端发一个空 payload 的 Ping，`PayloadReader.u32()` 里的
 * `need(4)` 就会抛 `IOException`，而会话的兜底 `catch (e: Exception)`
 * 会把它当成"连接坏了" → **整条会话直接断开**。
 *
 * 所以这里做长度检查：不够 4 字节就返回 0（调用方据此回一个 id=0 的 Pong），
 * 绝不能因为一条心跳把会话搞掉。
 *
 * @return payload 够 4 字节时是真实的 id；不足时返回 0。
 */
fun parsePingId(payload: ByteArray): Long =
    if (payload.size >= 4) PayloadReader(payload).u32() else 0L

/**
 * 解析 SessionList(0x17) 的负载。
 *
 * 格式：current:u32, count:u32，然后每项 { id:u32, kind:u8, userLen:u16, user:utf8 }
 *
 * @return (当前正在投屏的会话 id, 会话列表)
 */
fun parseSessionList(payload: ByteArray): Pair<Int, List<SessionEntry>> {
    if (payload.size < 8) return 0 to emptyList()
    val r = PayloadReader(payload)
    val current = r.u32().toInt()
    val count = r.u32().toInt()
    // ⚠️ count 来自对端，必须限幅 —— 见 MAX_LIST_ENTRIES 的注释。
    //    超了直接按空列表处理（截断的畸形数据没有恢复价值）。
    if (count < 0 || count > MAX_LIST_ENTRIES) return current to emptyList()
    val result = ArrayList<SessionEntry>(count)
    repeat(count) {
        if (r.remaining < 7) return current to result
        val id = r.u32().toInt()
        val kind = r.u8()
        val nameLen = r.u16()
        if (r.remaining < nameLen) return current to result
        val user = r.utf8(nameLen)
        result.add(SessionEntry(id, user, kind == 0))
    }
    return current to result
}

/**
 * 一个可投到平板上的显示器（Windows 那边的主屏 / 副屏）。
 */
data class DisplayEntry(
    val index: Int,
    val deviceName: String,
    val left: Int,
    val top: Int,
    val width: Int,
    val height: Int,
    val isPrimary: Boolean,
    /**
     * 是不是**虚拟显示器**（协议 flags 的 bit1，2026-12-25 新增）。
     *
     * 用来认出"我们的副屏"：Windows 那边有多块屏时，光靠"第一个非主显示器"
     * 会挑到另一块物理屏 → 平板收到的流分辨率就错了。
     */
    val isVirtual: Boolean = false
) {
    /**
     * 简短描述（**语言无关，仅用于日志/调试**），例如 `primary · 1920×1080`。
     *
     * ⚠️ **不要拿它当界面文字** —— 界面上的「主屏 / 副屏」由 UI 层用资源拼
     * （`R.string.display_primary` / `display_secondary` / `display_item`）。
     */
    fun display(): String {
        val kind = if (isPrimary) "primary" else "secondary"
        return "$kind · ${width}×$height"
    }
}

/**
 * 解析 DisplayList 的负载。
 *
 * 格式：count:u32，然后每项
 * { index:u32, left:i32, top:i32, width:u32, height:u32,
 *   flags:u8(bit0=isPrimary), nameLen:u16, name:utf8 }
 */
fun parseDisplayList(payload: ByteArray): List<DisplayEntry> {
    if (payload.size < 4) return emptyList()
    val r = PayloadReader(payload)
    val count = r.u32().toInt()
    // ⚠️ count 来自对端，必须限幅 —— 见 MAX_LIST_ENTRIES 的注释。
    if (count < 0 || count > MAX_LIST_ENTRIES) return emptyList()
    val result = ArrayList<DisplayEntry>(count)
    repeat(count) {
        if (r.remaining < 21) return result
        val index = r.u32().toInt()
        val left = r.i32()
        val top = r.i32()
        val width = r.u32().toInt()
        val height = r.u32().toInt()
        val flags = r.u8()
        val nameLen = r.u16()
        if (r.remaining < nameLen) return result
        val name = r.utf8(nameLen)
        result.add(
            DisplayEntry(
                index, name, left, top, width, height,
                (flags and 1) != 0,
                // bit1 = isVirtual（2026-12-25 新增，老 Windows 端发 0 → 兼容）
                (flags and 2) != 0
            )
        )
    }
    return result
}

/**
 * 构造 SelectDisplay 的负载。
 *
 * @param index 显示器在列表里的序号；[MsgType.DISPLAY_INDEX_ALL] 表示整个虚拟桌面。
 */
fun buildSelectDisplay(index: Int): ByteArray =
    PayloadWriter(4).u32(if (index < 0) MsgType.DISPLAY_INDEX_ALL else index.toLong()).toByteArray()

/**
 * 构造 RemoteLogon 的负载。
 *
 * 格式：**u16 长度 + 紧跟数据，不做对齐填充**
 *     userLen:u16, user:utf8, pwdLen:u16, pwd:utf8
 *
 * ⚠️ 别加对齐填充 —— C# 端（`ProtocolCodec.ParseRemoteLogon`）也是
 *    按"无填充"解析的。加了填充用户名/密码就会被读错，
 *    而且报错走 Console.WriteLine（Agent 没有控制台）→ 一点痕迹都留不下。
 */
fun buildRemoteLogonPayload(user: String, password: String): ByteArray {
    val u = user.toByteArray(Charsets.UTF_8)
    val p = password.toByteArray(Charsets.UTF_8)
    val payload = ByteArray(2 + u.size + 2 + p.size)
    payload[0] = (u.size and 0xFF).toByte()
    payload[1] = ((u.size shr 8) and 0xFF).toByte()
    u.copyInto(payload, 2)
    val off = 2 + u.size
    payload[off] = (p.size and 0xFF).toByte()
    payload[off + 1] = ((p.size shr 8) and 0xFF).toByte()
    p.copyInto(payload, off + 2)
    return payload
}

/**
 * 构造 FileBegin 的负载。
 *
 * 格式：nameLen:u16, name:utf8, totalSize:u32 [, reqIdLen:u16, reqId:utf8]
 *
 * ⚠️ 和 C# 端 `ProtocolCodec.BuildFileBegin` 必须逐字节对齐（无填充）。
 * [reqId] 为空时**只写前三段**（老格式）—— 老版本 Windows 只认这个长度，
 * 多写一段会让它按老布局解析出垃圾。
 */
fun buildFileBegin(fileName: String, totalSize: Long, reqId: String = ""): ByteArray {
    val name = fileName.toByteArray(Charsets.UTF_8)
    val len = name.size
    val id = reqId.toByteArray(Charsets.UTF_8)
    val extra = if (id.isNotEmpty()) 2 + id.size else 0
    val payload = ByteArray(2 + len + 4 + extra)
    payload[0] = (len and 0xFF).toByte()
    payload[1] = ((len shr 8) and 0xFF).toByte()
    name.copyInto(payload, 2)
    var p = 2 + len
    payload[p] = (totalSize and 0xFF).toByte()
    payload[p + 1] = ((totalSize shr 8) and 0xFF).toByte()
    payload[p + 2] = ((totalSize shr 16) and 0xFF).toByte()
    payload[p + 3] = ((totalSize shr 24) and 0xFF).toByte()
    if (id.isNotEmpty()) {
        val q = p + 4
        payload[q] = (id.size and 0xFF).toByte()
        payload[q + 1] = ((id.size shr 8) and 0xFF).toByte()
        id.copyInto(payload, q + 2)
    }
    return payload
}

/**
 * 解析 FileBegin 的负载：文件名 + 总大小（+ 可选的 reqId）。
 *
 * 老格式（没有 reqId 尾巴）也能解析，[reqId] 返回空串。
 */
class FileBeginInfo(val name: String, val totalSize: Long, val reqId: String)

fun parseFileBegin(payload: ByteArray): FileBeginInfo? {
    if (payload.size < 2) return null
    val nameLen = (payload[0].toInt() and 0xFF) or ((payload[1].toInt() and 0xFF) shl 8)
    if (payload.size < 2 + nameLen + 4) return null
    val name = String(payload, 2, nameLen, Charsets.UTF_8)
    var p = 2 + nameLen
    val total = (payload[p].toLong() and 0xFF) or
        ((payload[p + 1].toLong() and 0xFF) shl 8) or
        ((payload[p + 2].toLong() and 0xFF) shl 16) or
        ((payload[p + 3].toLong() and 0xFF) shl 24)
    p += 4
    var reqId = ""
    if (payload.size >= p + 2) {
        val idLen = (payload[p].toInt() and 0xFF) or ((payload[p + 1].toInt() and 0xFF) shl 8)
        if (payload.size >= p + 2 + idLen) {
            reqId = String(payload, p + 2, idLen, Charsets.UTF_8)
        }
    }
    return FileBeginInfo(name, total, reqId)
}

/**
 * 构造 FileAck 的负载：接收方确认已保存。
 *
 * 格式：savedPathLen:u16, savedPath:utf8 [, reqIdLen:u16, reqId:utf8]
 *
 * ⚠️ reqId 必须放**尾部** —— 老版本 Windows 按 `路径` 解析，
 *    放前面会被当成路径长度读出乱码。
 */
fun buildFileAck(savedPath: String, reqId: String = ""): ByteArray {
    val p = savedPath.toByteArray(Charsets.UTF_8)
    val id = reqId.toByteArray(Charsets.UTF_8)
    val extra = if (id.isNotEmpty()) 2 + id.size else 0
    val payload = ByteArray(2 + p.size + extra)
    payload[0] = (p.size and 0xFF).toByte()
    payload[1] = ((p.size shr 8) and 0xFF).toByte()
    p.copyInto(payload, 2)
    if (id.isNotEmpty()) {
        val q = 2 + p.size
        payload[q] = (id.size and 0xFF).toByte()
        payload[q + 1] = ((id.size shr 8) and 0xFF).toByte()
        id.copyInto(payload, q + 2)
    }
    return payload
}

/**
 * 解析 FileAck 的负载：对方保存的路径（+ 可选的 reqId）。
 */
class FileAckInfo(val savedPath: String, val reqId: String)

fun parseFileAck(payload: ByteArray): FileAckInfo? {
    if (payload.size < 2) return null
    val pathLen = (payload[0].toInt() and 0xFF) or ((payload[1].toInt() and 0xFF) shl 8)
    if (payload.size < 2 + pathLen) return null
    val path = String(payload, 2, pathLen, Charsets.UTF_8)
    var reqId = ""
    val tail = 2 + pathLen
    if (payload.size >= tail + 2) {
        val idLen = (payload[tail].toInt() and 0xFF) or ((payload[tail + 1].toInt() and 0xFF) shl 8)
        if (payload.size >= tail + 2 + idLen) {
            reqId = String(payload, tail + 2, idLen, Charsets.UTF_8)
        }
    }
    return FileAckInfo(path, reqId)
}

// ------------------------------------------------------------------
// 平板文件浏览（FILE_LIST_REQ / FILE_LIST_RESP / FILE_GET_REQ）
// ------------------------------------------------------------------

/** 一个可浏览的根（App 接收目录 / 用户授权的 SAF 文件夹）。 */
class BrowseRoot(val id: String, val name: String)

/** 目录里的一个条目。 */
class BrowseEntry(val name: String, val size: Long, val isDir: Boolean, val mtime: Long)

class BrowseRequest(val reqId: String, val relPath: String)

/**
 * 构造 FILE_LIST_REQ / FILE_GET_REQ 的负载
 * （两个消息布局完全一样，只是语义不同）。
 */
fun buildBrowseRequest(reqId: String, relPath: String): ByteArray {
    val id = reqId.toByteArray(Charsets.UTF_8)
    val path = relPath.toByteArray(Charsets.UTF_8)
    val payload = ByteArray(2 + id.size + 2 + path.size)
    payload[0] = (id.size and 0xFF).toByte()
    payload[1] = ((id.size shr 8) and 0xFF).toByte()
    id.copyInto(payload, 2)
    var p = 2 + id.size
    payload[p] = (path.size and 0xFF).toByte()
    payload[p + 1] = ((path.size shr 8) and 0xFF).toByte()
    path.copyInto(payload, p + 2)
    return payload
}

/** 解析 FILE_LIST_REQ / FILE_GET_REQ 的负载。 */
fun parseBrowseRequest(payload: ByteArray): BrowseRequest? {
    if (payload.size < 2) return null
    val idLen = (payload[0].toInt() and 0xFF) or ((payload[1].toInt() and 0xFF) shl 8)
    if (payload.size < 2 + idLen + 2) return null
    val reqId = String(payload, 2, idLen, Charsets.UTF_8)
    var p = 2 + idLen
    val pathLen = (payload[p].toInt() and 0xFF) or ((payload[p + 1].toInt() and 0xFF) shl 8)
    if (payload.size < p + 2 + pathLen) return null
    val relPath = String(payload, p + 2, pathLen, Charsets.UTF_8)
    return BrowseRequest(reqId, relPath)
}

/** 构造 FILE_LIST_RESP 的负载。 */
fun buildFileListResp(    reqId: String,
    relPath: String,
    roots: List<BrowseRoot>,
    entries: List<BrowseEntry>
): ByteArray {
    val w = PayloadWriter(256)
    w.utf8(reqId)
    w.utf8(relPath)
    w.u8(roots.size.coerceAtMost(255))
    for (r in roots.take(255)) {
        w.utf8(r.id)
        w.utf8(r.name)
    }
    w.u32(entries.size.toLong())
    for (e in entries) {
        w.utf8(e.name)
        w.u32(e.size.coerceAtLeast(0))
        w.u8(if (e.isDir) 1 else 0)
        w.u64(e.mtime)
    }
    return w.toByteArray()
}

/**
 * 解析 FILE_LIST_RESP 的负载（**电脑回给我们的**目录列表）。
 *
 * ⚠️ 以前只发不收 —— 因为只有「PC 浏览平板」这个方向。
 *    现在平板也能看电脑的文件，所以要把电脑的回包读出来。
 *
 * 任何长度对不上（截断 / 老版本格式）都返回 null，调用方当作「读不到」处理。
 */
fun parseFileListResp(payload: ByteArray): BrowseListResp? {
    var p = 0

    fun readStr(): String? {
        if (payload.size < p + 2) return null
        val len = (payload[p].toInt() and 0xFF) or ((payload[p + 1].toInt() and 0xFF) shl 8)
        p += 2
        if (payload.size < p + len) return null
        val s = String(payload, p, len, Charsets.UTF_8)
        p += len
        return s
    }

    val reqId = readStr() ?: return null
    val relPath = readStr() ?: return null

    if (payload.size < p + 1) return null
    val rootCount = payload[p].toInt() and 0xFF
    p += 1
    val roots = ArrayList<BrowseRoot>(rootCount)
    repeat(rootCount) {
        val id = readStr() ?: return null
        val name = readStr() ?: return null
        roots.add(BrowseRoot(id, name))
    }

    if (payload.size < p + 4) return null
    val entryCount = ((payload[p].toLong() and 0xFF) or
        ((payload[p + 1].toLong() and 0xFF) shl 8) or
        ((payload[p + 2].toLong() and 0xFF) shl 16) or
        ((payload[p + 3].toLong() and 0xFF) shl 24)).toInt()
    p += 4
    if (entryCount < 0) return null
    // ⚠️ entryCount 来自对端，必须限幅（见 MAX_LIST_ENTRIES 的注释）。
    //    目录里几万个文件是可能的，所以这里给个比 MAX_LIST_ENTRIES 宽松的上限；
    //    但**绝不能**让对端用一个 u32 撑爆内存或让循环跑几十亿次。
    if (entryCount > MAX_BROWSE_ENTRIES) return null

    val entries = ArrayList<BrowseEntry>(minOf(entryCount, MAX_LIST_ENTRIES))
    repeat(entryCount) {
        val name = readStr() ?: return null
        if (payload.size < p + 4) return null
        val size = ((payload[p].toLong() and 0xFF) or
            ((payload[p + 1].toLong() and 0xFF) shl 8) or
            ((payload[p + 2].toLong() and 0xFF) shl 16) or
            ((payload[p + 3].toLong() and 0xFF) shl 24))
        p += 4
        if (payload.size < p + 1) return null
        val isDir = (payload[p].toInt() and 0xFF) != 0
        p += 1
        if (payload.size < p + 8) return null
        var mtime = 0L
        for (i in 0 until 8) mtime = mtime or ((payload[p + i].toLong() and 0xFF) shl (8 * i))
        p += 8
        entries.add(BrowseEntry(name, size, isDir, mtime))
    }

    return BrowseListResp(reqId, relPath, roots, entries)
}

/** 电脑回的目录列表（FILE_LIST_RESP 的解析结果）。 */
class BrowseListResp(
    val reqId: String,
    val relPath: String,
    val roots: List<BrowseRoot>,
    val entries: List<BrowseEntry>
)
object InputKind {
    const val DOWN = 0
    const val MOVE = 1
    const val UP = 2
    const val CANCEL = 3
    const val SCROLL = 4

    /** 长按产生的右键（协议值与 Windows 端 InputKind.RightClick = 5 对齐）。 */
    const val RIGHT_CLICK = 5
}

/**
 * 协议版本号。
 *
 * v1 -> v2：加网络链路配对认证（见 `docs/PAIRING-PLAN.md`）。
 *
 * ⚠️ **强制升级**：v1 没有身份认证，任何能连上端口的机器都能拿到画面、
 *    注入键鼠、读走输入的密码。所以 v2 的对端**必须**拒绝 v1：
 *    宁可"连不上，提示两端一起升级"，也不能留一个降级就绕过认证的口子。
 */
const val PROTOCOL_VERSION = 2

// ---------------------------------------------------------------------------
// 网络链路配对认证
//
// 时序（详见 docs/PAIRING-PLAN.md）：
//   平板 --- Ready{..., auth:u8, nonce:16} ---> Windows   nonce 永远由平板给
//   平板 <-- Hello{version, flags, deviceId:16, mac:32} ---
//   平板 --- HelloAck{version, result:u8, mac:32} ---> Windows
//
// deviceId 是**电脑**的标识（不是平板的）—— 两端的密钥都用它做 salt，
// 所以同一串配对码在不同电脑上派生出不同的密钥。
// ---------------------------------------------------------------------------

/** `Ready.auth` 的取值：这条链路不需要认证（USB / adb forward）。 */
const val AUTH_KIND_NONE = 0

/** `Ready.auth` 的取值：这条链路必须认证（网络 / WiFi）。 */
const val AUTH_KIND_REQUIRED = 1

/** `HelloAck.result` / `AuthFail.result` 的取值。 */
object AuthResult {
    /** 认证通过。 */
    const val OK = 0

    /** 密钥不匹配（配对码错了，或者电脑那边重新生成过配对码）。 */
    const val KEY_MISMATCH = 1

    /** 平板还没配过这台电脑 —— 界面应弹窗让用户输入配对码。 */
    const val NOT_PAIRED = 2

    /** 协议版本不匹配（老版本对端）。 */
    const val BAD_VERSION = 3

    /** 尝试太频繁，被限速了。 */
    const val THROTTLED = 4
}

/** `Hello` (0x01) 的解析结果。 */
class HelloInfo(
    val version: Long,
    val flags: Int,
    val deviceId: ByteArray,
    val mac: ByteArray,
)

/**
 * 解析 `Hello`（W->A）。
 *
 * ⚠️ v1 的 payload 只有 8 字节（version + flags）。这里**故意**允许解析成功，
 *    然后由调用方按 version 拒绝 —— 这样用户看到的是"协议版本不匹配，请两端
 *    一起升级"，而不是"收到畸形的 Hello"（后者听起来像 bug）。
 */
fun parseHello(payload: ByteArray): HelloInfo? {
    if (payload.size < 8) return null
    val r = PayloadReader(payload)
    val version = r.u32()
    val flags = r.u32().toInt()
    if (r.remaining < 16 + 32) {
        // v1 短包：没有 deviceId / mac
        return HelloInfo(version, flags, ByteArray(0), ByteArray(0))
    }
    return HelloInfo(version, flags, r.bytes(16), r.bytes(32))
}

/** 构造 `Ready`（A->W），带认证参数。 */
fun buildReady(
    version: Int,
    name: String,
    screenW: Int,
    screenH: Int,
    authKind: Int,
    nonce: ByteArray,
): ByteArray {
    require(nonce.size == 16) { "nonce 必须是 16 字节" }
    return PayloadWriter(64)
        .u32(version.toLong())
        .utf8(name)
        .u32(screenW.toLong())
        .u32(screenH.toLong())
        .u8(authKind)
        .bytes(nonce)
        .toByteArray()
}

/** 构造 `HelloAck`（A->W）。 */
fun buildHelloAck(version: Int, result: Int, mac: ByteArray): ByteArray {
    require(mac.size == 32) { "mac 必须是 32 字节" }
    return PayloadWriter(40)
        .u32(version.toLong())
        .u8(result)
        .bytes(mac)
        .toByteArray()
}

/** 构造 `AuthFail`（双向）。 */
fun buildAuthFail(result: Int, message: String): ByteArray =
    PayloadWriter(64)
        .u8(result)
        .utf8(message)
        .toByteArray()

/** 解析 `AuthFail`。 */
fun parseAuthFail(payload: ByteArray): Pair<Int, String>? {
    if (payload.size < 3) return null
    val r = PayloadReader(payload)
    val result = r.u8()
    val len = r.u16()
    if (r.remaining < len) return null
    return result to r.utf8(len)
}

/** 协议帧最大长度，防止异常长度导致 OOM（32MB 足够容纳 4K 关键帧） */
private const val MAX_PAYLOAD = 32 * 1024 * 1024

/**
 * 列表类消息（会话列表 / 显示器列表）的**条目数上限**。
 *
 * ⚠️ 为什么必须限幅：count 是**对端直给的 u32**。
 *    `ArrayList<SessionEntry>(count)` 会**预分配** count 个槽位 ——
 *    count = 0x7FFFFFFF 时直接 OutOfMemoryError。
 *
 *    而且 OOM 是 `Error` 不是 `Exception`：
 *    `catch (e: Exception)` **抓不到** → 异常穿透 accept 线程，
 *    接收循环永久终止；`serverRunning` 标志还是 true，
 *    所以 `startServer()` 和 `resumeListening()` 都认为"一切正常"而不重启
 *    —— 一条畸形帧就能让投屏功能永久失效，只能杀进程。
 *
 * 上限取 4096：会话数和显示器数实际都是个位数，留足余量。
 */
private const val MAX_LIST_ENTRIES = 4096

/**
 * 目录列表（FILE_LIST_RESP）的条目数上限。
 *
 * 比 [MAX_LIST_ENTRIES] 宽松：一个大目录里几万个文件是正常的
 * （Windows 端自己的 `FileListResp` 解析用的是 100000）。
 * 但仍然必须限幅 —— 否则对端一个 u32 就能让平板跑几十亿次循环。
 */
private const val MAX_BROWSE_ENTRIES = 100_000

/** 一条协议消息 */
class Frame(val type: Int, val payload: ByteArray) {
    override fun toString(): String = "${MsgType.name(type)}(len=${payload.size})"
}

/**
 * payload 写入器（小端）。
 */
class PayloadWriter(initialCapacity: Int = 64) {
    private var buf = ByteArray(initialCapacity.coerceAtLeast(8))
    private var pos = 0

    private fun ensure(extra: Int) {
        if (pos + extra > buf.size) {
            var newSize = buf.size * 2
            while (newSize < pos + extra) newSize *= 2
            buf = buf.copyOf(newSize)
        }
    }

    fun u8(v: Int): PayloadWriter {
        ensure(1)
        buf[pos++] = (v and 0xFF).toByte()
        return this
    }

    fun u16(v: Int): PayloadWriter {
        ensure(2)
        buf[pos++] = (v and 0xFF).toByte()
        buf[pos++] = ((v shr 8) and 0xFF).toByte()
        return this
    }

    fun u32(v: Long): PayloadWriter {
        ensure(4)
        buf[pos++] = (v and 0xFF).toByte()
        buf[pos++] = ((v shr 8) and 0xFF).toByte()
        buf[pos++] = ((v shr 16) and 0xFF).toByte()
        buf[pos++] = ((v shr 24) and 0xFF).toByte()
        return this
    }

    fun i32(v: Int): PayloadWriter = u32(v.toLong() and 0xFFFFFFFFL)

    fun u64(v: Long): PayloadWriter {
        ensure(8)
        for (i in 0 until 8) buf[pos++] = ((v shr (8 * i)) and 0xFF).toByte()
        return this
    }

    fun f32(v: Float): PayloadWriter {
        val b = ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putFloat(v).array()
        ensure(4)
        b.copyInto(buf, pos)
        pos += 4
        return this
    }

    fun bytes(b: ByteArray): PayloadWriter {
        ensure(b.size)
        b.copyInto(buf, pos)
        pos += b.size
        return this
    }

    /** UTF-8 字符串（u16 长度前缀） */
    fun utf8(s: String): PayloadWriter {
        val b = s.toByteArray(StandardCharsets.UTF_8)
        u16(b.size)
        return bytes(b)
    }

    fun toByteArray(): ByteArray = buf.copyOf(pos)
}

/**
 * payload 读取器（小端）。
 */
class PayloadReader(private val buf: ByteArray) {
    var pos = 0
        private set

    val remaining: Int get() = buf.size - pos

    private fun need(n: Int) {
        if (pos + n > buf.size) {
            throw IOException("payload 越界: 需要 $n 字节, 仅剩 ${buf.size - pos} 字节")
        }
    }

    fun u8(): Int {
        need(1)
        return buf[pos++].toInt() and 0xFF
    }

    fun u16(): Int {
        need(2)
        val v = (buf[pos].toInt() and 0xFF) or ((buf[pos + 1].toInt() and 0xFF) shl 8)
        pos += 2
        return v
    }

    fun u32(): Long {
        need(4)
        val v = (buf[pos].toLong() and 0xFF) or
                ((buf[pos + 1].toLong() and 0xFF) shl 8) or
                ((buf[pos + 2].toLong() and 0xFF) shl 16) or
                ((buf[pos + 3].toLong() and 0xFF) shl 24)
        pos += 4
        return v
    }

    fun i32(): Int = u32().toInt()

    fun u64(): Long {
        need(8)
        var v = 0L
        for (i in 0 until 8) v = v or ((buf[pos + i].toLong() and 0xFF) shl (8 * i))
        pos += 8
        return v
    }

    fun f32(): Float {
        need(4)
        val v = ByteBuffer.wrap(buf, pos, 4).order(ByteOrder.LITTLE_ENDIAN).float
        pos += 4
        return v
    }

    fun bytes(n: Int): ByteArray {
        need(n)
        val r = buf.copyOfRange(pos, pos + n)
        pos += n
        return r
    }

    fun utf8(len: Int): String {
        val b = bytes(len)
        return String(b, StandardCharsets.UTF_8)
    }
}

/**
 * 组装一个完整帧：type(1) + length(4 LE) + payload
 */
fun buildFrame(type: Int, payload: ByteArray): ByteArray {
    val out = ByteArray(5 + payload.size)
    out[0] = (type and 0xFF).toByte()
    out[1] = (payload.size and 0xFF).toByte()
    out[2] = ((payload.size shr 8) and 0xFF).toByte()
    out[3] = ((payload.size shr 16) and 0xFF).toByte()
    out[4] = ((payload.size shr 24) and 0xFF).toByte()
    payload.copyInto(out, 5)
    return out
}

/**
 * 帧读取器：从 socket 输入流中按帧读取。
 * 返回 null 表示对端正常关闭（EOF）。
 */
class FrameReader(private val input: InputStream) {
    private val header = ByteArray(5)

    fun readFrame(): Frame? {
        var got = 0
        while (got < header.size) {
            val n = input.read(header, got, header.size - got)
            if (n < 0) {
                if (got == 0) return null
                throw EOFException("读取消息头时连接被中断 (已读 $got/${header.size} 字节)")
            }
            got += n
        }
        val type = header[0].toInt() and 0xFF
        val len = (header[1].toInt() and 0xFF) or
                ((header[2].toInt() and 0xFF) shl 8) or
                ((header[3].toInt() and 0xFF) shl 16) or
                ((header[4].toInt() and 0xFF) shl 24)
        if (len < 0 || len > MAX_PAYLOAD) {
            throw IOException("非法的消息长度: $len")
        }
        val payload = ByteArray(len)
        var r = 0
        while (r < len) {
            val n = input.read(payload, r, len - r)
            if (n < 0) throw EOFException("读取 payload 时连接被中断")
            r += n
        }
        return Frame(type, payload)
    }
}
