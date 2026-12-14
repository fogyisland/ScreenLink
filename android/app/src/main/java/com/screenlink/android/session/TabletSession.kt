package com.screenlink.android.session

import android.view.Surface
import com.screenlink.android.codec.H264Decoder
import com.screenlink.android.protocol.DisplayEntry
import com.screenlink.android.protocol.SessionEntry
import java.io.FileOutputStream

/**
 * **一条**到 Windows 的链路。
 *
 * 为什么需要这个类
 * ----------------
 * 早先所有链路状态（分辨率、标题、显示器列表、解码器、Surface…）都直接挂在
 * [com.screenlink.android.ScreenLinkService] 上 —— 那个类同时扮演"服务生命周期"
 * 和"一条连接的状态"两个角色，所以**天生只能有一条链路**。
 *
 * 这个类把"一条连接"的所有权抽出来：一条 TCP 连接 = 一个 `TabletSession`。
 *
 * ⚠️ 这里**不要**引用 `ScreenLinkService` —— 它是内嵌类的宿主，互相引用会绕成环。
 *    这个类保持纯粹的"状态容器"，才好在单测里造出来。
 */
class TabletSession(
    /** 会话序号（1..4），只用于界面显示和日志。 */
    val id: Int,

    /** 这条链路连的是哪台 Windows（显示用）。空 = 由 Windows 连进来（未知）。 */
    val host: String = "",

    /** 目标端口（跨网段时可能不是默认端口，见 ProtocolPorts.TCP）。 */
    val port: Int = 0,
) {
    /** 日志里用的标签，如 `[#2 192.168.31.193]`。 */
    val tag: String
        get() = if (host.isEmpty()) "[#$id]" else "[#$id $host]"

    // ---------------- 解码 / 渲染 ----------------

    /**
     * 这一路的解码器（连接建立时由服务创建并赋值）。
     *
     * 可空而不是 `lateinit`：界面在**没有连接**时也会读状态（拼通知、发初始状态），
     * 那时 [com.screenlink.android.ScreenLinkService] 用的是一条全 0 的占位
     * `TabletSession`，里面没有解码器。用可空 + `?.` 比在十几处调用点各判一次
     * "有没有连接"更不容易漏。
     *
     * ⚠️ 解码器**每路一个**：4 路共用一个是行不通的（MediaCodec 非线程安全，
     *    而且一路的 SPS/PPS 会把另一路的冲掉 → 画面互串/花屏）。
     *    实测平板硬解并发上限 16，够用。
     */
    @Volatile var decoder: H264Decoder? = null

    /** 这路当前的渲染目标（只有界面正在显示的那一路才有）。 */
    @Volatile var surface: Surface? = null

    /** 是否正在界面上显示（M2 只有第一路显示，其余静默跑）。 */
    @Volatile var displayed: Boolean = false

    // ---------------- 文件传输（协议 FileBegin / FileChunk / FileEnd / FileAck） ----------------

    /**
     * 这一路是否有文件传输在进行（接收方等数据 / 发起方等确认）。
     *
     * ⚠️ 协议**没有传输 id**，两个方向交叉时 Chunk 会串台 →
     *    必须**每路独立**一个标志 + 一套接收缓冲，而不是全局一套。
     *    全局的话：连 A 时不能给 B 发文件；更糟的是两路同时收文件会把
     *    彼此的 Chunk 写进同一个 .part（两个坏文件，双方还以为成功）。
     */
    @Volatile var fileTransferActive: Boolean = false

    /** 正在接收的文件名 / 声明的总大小。 */
    @Volatile var receivingFileName: String? = null
    @Volatile var receivingFileSize: Long = 0
    @Volatile var receivingFileBytes: Long = 0
    @Volatile var receivingFilePath: String? = null

    /** 正在接收的这轮传输的 reqId（PC 端请求下载时非空，用于回 FileAck 配对）。 */
    @Volatile var receivingReqId: String = ""

    /**
     * 这一轮接收**为什么失败**（0 = 没失败，值是 `R.string.file_err_*`）。
     *
     * 为什么要有这个字段：以前写盘失败 / 存储不可用时只是把 [receivingFileOutput]
     * 置空，`FILE_END` 走到 `if (out != null)` 为假就什么都不做 ——
     * 既不给对端回执、也不复位 [fileTransferActive]，于是文件面板永久卡在
     * 「传输中」，只能断线重连才恢复。现在把原因记下来，`FILE_END` 据此
     * 回一条**失败回执**（`FileAck` 带空路径）并提示用户。
     */
    @Volatile var receivingFailed: Int = 0

    /** 保护上面这几个接收字段 + 输出流。 */
    val fileTransferLock = Any()

    /** 接收中的临时文件输出流（`.recv-*.part`）。 */
    var receivingFileOutput: FileOutputStream? = null

    /** 平板 -> PC 方向：正在发送的待确认文件名（收到对端 FileAck 后清零）。 */
    @Volatile var pendingSentFileName: String? = null

    /**
     * 发送序号：每次 [ScreenLinkService.streamToWindows] 开始时自增，用来做**归属校验**。
     *
     * 为什么需要：等 `FileAck` 的超时是 `postDelayed` 挂上去的，120 秒后才会跑。
     * 如果这中间用户又发了一个文件、或者正在**接收**电脑发来的文件
     * （同一时刻只允许一个传输，`fileTransferActive` 是共用的），
     * 旧定时器一到就会把**新**传输的状态清掉。
     * 带上序号就只清自己那一轮。
     */
    @Volatile var pendingSendSeq: Long = 0

    // ---------------- 流参数（来自 StreamConfig） ----------------

    @Volatile var streamWidth = 0
    @Volatile var streamHeight = 0
    @Volatile var videoBitrate = 0
    @Volatile var videoGop = 0

    /** 采集源标题（Windows 报来的，界面用来显示"现在投的是哪个窗口/屏幕"）。 */
    @Volatile var sourceTitle = ""

    /** 采集区域宽高（桌面像素，触摸坐标映射用）。 */
    @Volatile var regionW = 0
    @Volatile var regionH = 0

    // ---------------- 连接与统计 ----------------

    /** 对端地址（如 `192.168.31.193:54321`）。 */
    @Volatile var remoteAddress = ""

    // ---------------- 网络链路配对认证（见 docs/PAIRING-PLAN.md） ----------------

    /**
     * 这条链路是否需要认证。
     *
     * ⚠️ 判据是**对端地址 + 拨号方向**，不是配置里的 `LinkMode`：
     *    * USB（`adb forward`）→ Windows 拨进来，对端是回环地址、`port == 0`；
     *    * 网络 → 对端是真实 LAN IP，或平板自己拨出去的。
     *    `LinkMode = auto` 时实际走哪条链路，配置里根本看不出来。
     */
    @Volatile var requiresAuth = false

    /** 认证是否已通过（未通过时**一律不转发输入**，也不推画面）。 */
    @Volatile var authenticated = false

    /** 这次握手用的 nonce（平板生成，随 Ready 发出）。 */
    @Volatile var authNonce: ByteArray = ByteArray(0)

    /** 对端（电脑）的 deviceId；认证通过后有值，用来记住"这是哪台电脑"。 */
    @Volatile var peerDeviceId: String = ""

    /** 认证失败原因（给界面弹窗用；空 = 没失败）。 */
    @Volatile var authFailure: Int = 0

    /** 实测帧率（1 秒窗口）。 */
    @Volatile var fpsEstimate = 0

    /** 上一次统计时的累计帧数（算 fps 用）。 */
    var lastStatFrames = 0L

    // ---------------- Windows 端状态 ----------------

    /** Windows 端可投屏的会话列表。 */
    @Volatile var availableSessions: List<SessionEntry> = emptyList()

    /** Windows 端可投屏的显示器列表。 */
    @Volatile var availableDisplays: List<DisplayEntry> = emptyList()

    /** 当前选中的显示器序号（-1 = 整个虚拟桌面）。 */
    @Volatile var selectedDisplayIndex = -1

    /** 当前正在投屏的 Windows 会话 id（0 = 未知）。 */
    @Volatile var currentSessionId = 0

    /** Windows 端当前无法注入输入（RDP 会话断开等）。 */
    @Volatile var inputUnavailable = false

    /** Windows 端采集不到画面（控制台会话没人登录）。 */
    @Volatile var noPictureState = false

    /** Windows 端停在登录界面（安全桌面）。 */
    @Volatile var secureDesktopState = false

    /** 最近一次收到「已发送 Ctrl+Alt+Del」的时间戳（0 = 没有）。 */
    @Volatile var cadEvent = 0L

    /** 最近一次 CAD 是否失败。 */
    @Volatile var cadFailedState = false

    /**
     * 新连接建立时清掉上一条链路留下的残留。
     *
     * ⚠️ `selectedDisplayIndex` 必须归零：它是**进程级**字段（服务不随连接重建），
     *    上一条链路选的 "主屏" 对这台新连进来的 Windows 未必存在 ——
     *    残留值会让 `requestDisplay(0)` 被幂等判断吃掉，用户勾了「主屏」却没反应。
     *    之后由 Windows 的 `StreamConfig.displayIndex` 纠偏。
     */
    fun resetForNewConnection() {
        selectedDisplayIndex = -1
        availableDisplays = emptyList()
        availableSessions = emptyList()
        currentSessionId = 0
        fpsEstimate = 0
        lastStatFrames = 0
        inputUnavailable = false
        noPictureState = false
        secureDesktopState = false
        cadEvent = 0
        cadFailedState = false
    }

    /**
     * 链路断开时清理这条链路的残留（尤其是进行中的文件传输）。
     *
     * 传到一半断线时那个 `.part` 是残文件 —— 必须删掉，否则它会一直占着
     * 接收目录，而列表逻辑又主动隐藏 `.recv-*.part`（用户看不到也删不掉）。
     */
    fun clearTransferOnDisconnect() {
        synchronized(fileTransferLock) {
            try { receivingFileOutput?.close() } catch (ignored: Exception) { }
            receivingFilePath?.let { p -> try { java.io.File(p).delete() } catch (ignored: Exception) { } }
            receivingFileOutput = null
            receivingFileName = null
            receivingFilePath = null
            receivingFileBytes = 0
            receivingReqId = ""
            receivingFailed = 0
            // 发送侧也在这把锁里复位：接收循环的 finally 调这里时，
            // `streamToWindows` 所在的发送线程可能正好在检查 / 写这些字段。
            fileTransferActive = false
            pendingSentFileName = null
            pendingSendSeq = 0
        }
    }
}
