package com.screenlink.android.session

import com.screenlink.android.codec.H264Decoder
import com.screenlink.android.protocol.DisplayEntry
import com.screenlink.android.protocol.SessionEntry
import android.view.Surface

/**
 * **一条**到 Windows 的链路。
 *
 * 为什么需要这个类
 * ----------------
 * 早先所有链路状态（分辨率、标题、显示器列表、解码器、Surface…）都直接挂在
 * [com.screenlink.android.ScreenLinkService] 上 —— 那个类同时扮演"服务生命周期"
 * 和"一条连接的状态"两个角色，所以**天生只能有一条链路**。
 *
 * 这个类把"一条连接"的那部分状态抽出来。M1 阶段 `sessions` 里仍然只有 1 个，
 * 行为与拆分前完全一致（纯重构）；M2 之后才会真的装下多个。
 *
 * ⚠️ 这里**不要**引用 `ScreenLinkService` —— 它是内嵌类的宿主，互相引用会绕成环。
 *    这个类保持纯粹的"状态容器"，才好在单测里造出来。
 */
class TabletSession(
    /** 会话序号（1..4），只用于界面显示和日志。 */
    val id: Int,

    /** 这条链路连的是哪台 Windows（显示用）。空 = 还在等/由 Windows 连进来。 */
    val host: String = "",

    /** 目标端口（跨网段时可能不是 5000）。 */
    val port: Int = 0,
) {
    // ---------------- 解码 / 渲染 ----------------

    /**
     * 这一路的解码器。
     *
     * `lateinit` 而不是构造参数：解码器的 Listener 要回调到服务里更新状态，
     * 在 `TabletSession` 内部 new 会把两者绑死。M1 仍由服务的 `rebuildDecoder()`
     * 赋值（重连时整块换掉）。
     */
    lateinit var decoder: H264Decoder

    /** 这路当前的渲染目标。 */
    @Volatile var surface: Surface? = null

    // ---------------- 文件传输 ----------------

    /**
     * 这一路是否有文件传输在进行（接收方等数据 / 发起方等确认）。
     *
     * ⚠️ 协议没有传输 id，两个方向交叉时 Chunk 会串台 → **每路独立**一个标志，
     *    而不是全局一个（多实例下全局会变成"连 A 时不能给 B 发文件"）。
     */
    @Volatile var fileTransferActive: Boolean = false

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
}