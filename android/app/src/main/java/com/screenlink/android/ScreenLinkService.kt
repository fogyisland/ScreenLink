package com.screenlink.android

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.Uri
import android.os.Binder
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.util.Log
import android.view.Surface
import com.screenlink.android.codec.H264Decoder
import com.screenlink.android.session.ConnectionHistory
import com.screenlink.android.session.HistoryEntry
import com.screenlink.android.session.SessionSummary
import com.screenlink.android.session.TabletSession
import com.screenlink.android.protocol.FrameReader
import com.screenlink.android.protocol.MsgType
import com.screenlink.android.protocol.PROTOCOL_VERSION
import com.screenlink.android.protocol.PayloadReader
import com.screenlink.android.protocol.PayloadWriter
import com.screenlink.android.protocol.SessionEntry
import com.screenlink.android.protocol.DisplayEntry
import com.screenlink.android.protocol.buildFileAck
import com.screenlink.android.protocol.buildFileBegin
import com.screenlink.android.protocol.buildFileListResp
import com.screenlink.android.protocol.buildFrame
import com.screenlink.android.protocol.buildKeyEvent
import com.screenlink.android.protocol.buildSelectDisplay
import com.screenlink.android.protocol.buildBrowseRequest
import com.screenlink.android.protocol.parseBrowseRequest
import com.screenlink.android.protocol.parseFileAck
import com.screenlink.android.protocol.parseFileBegin
import com.screenlink.android.protocol.BrowseRoot
import com.screenlink.android.protocol.BrowseEntry
import com.screenlink.android.protocol.buildRemoteLogonPayload
import com.screenlink.android.protocol.parseDisplayList
import com.screenlink.android.protocol.parsePingId
import com.screenlink.android.protocol.parseSessionList
import com.screenlink.android.ui.LinkState
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

/**
 * ScreenLink 前台服务：
 * - 持有 TCP **服务端**（0.0.0.0:5000），Windows 端通过 adb forward 连进来；
 * - 持有 H.264 解码器（MediaCodec），把码流解码后渲染到 Surface；
 * - 通过回调把状态（分辨率、FPS、延迟等）通知给 Activity。
 *
 * 线程模型：
 * - accept 线程：accept -> 读协议帧 -> 分发处理
 * - writer 线程：把 A->W 的消息排队写出（避免多线程交叉写坏帧）；
 * - decoder 线程：MediaCodec 的所有调用都在这里完成。
 */
class ScreenLinkService : Service() {

    /**
     * 按保存的语言偏好包装 Context（中文 / English / 跟随系统）。
     *
     * 和 MainActivity 一样走 [LocaleHelper]。
     */
    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(LocaleHelper.wrap(newBase))
    }

    interface Listener {
        /** 状态变化（主线程回调） */
        fun onLinkState(state: LinkState)

        /** 可投屏的 Windows 会话列表变化（主线程回调） */
        fun onSessionsChanged(sessions: List<SessionEntry>) {}

        /** 可投屏的**显示器列表**变化（主屏 / 副屏，主线程回调） */
        fun onDisplaysChanged(displays: List<DisplayEntry>) {}

        /**
         * Windows 报来的"当前投的是哪块屏"变了（主线程回调）。
         *
         * Windows 可能保存着"投某块屏"的配置，或者界面那边换了采集目标 ——
         * 界面据此把勾选挪到对应的那一项，否则显示的和实际投的对不上。
         *
         * @param index 显示器序号，-1 = 整个虚拟桌面
         */
        fun onDisplaySelectionChanged(index: Int) {}

        /**
         * 收到一个文件传输（Windows -> 平板，我们是接收方，已落盘到 [savedPath]）。
         *
         * 注意：只有接收方会触发；发起方（平板 -> PC）会走 [onFileSent]。
         */
        fun onFileReceived(fileName: String, fileSize: Long, savedPath: String) {}

        /**
         * 我们向 Windows 发出的文件传输已确认（平板 -> PC，Windows 落盘了）。
         */
        fun onFileSent(fileName: String, savedPath: String) {}

        /**
         * 电脑回了目录列表（平板浏览电脑文件，回复 [ScreenLinkService.requestPcList]）。
         *
         * 参数：reqId、列的是哪个相对路径（空 = 根）、可浏览的根（只有列根时非空）、条目。
         */
        fun onPcList(
            reqId: String,
            relPath: String,
            roots: List<com.screenlink.android.protocol.BrowseRoot>,
            entries: List<com.screenlink.android.protocol.BrowseEntry>
        ) {}
    }

    inner class LocalBinder : Binder() {
        val service: ScreenLinkService get() = this@ScreenLinkService
    }

    private val binder = LocalBinder()
    private val mainHandler = Handler(Looper.getMainLooper())

    /**
     * 当前语言对应的 Context（缓存）。
     *
     * 为什么不用 `getString()` 直接读：服务**不会**因为语言切换而重建，
     * [attachBaseContext] 包装出来的资源在运行时就固定了。所以所有界面文案都走
     * [l10n]，它按**当前**偏好重新包装 —— 用户在设置面板里换了语言，
     * 下一次状态消息 / 通知刷新就是新语言。
     */
    @Volatile private var l10nCtx: Context? = null
    @Volatile private var l10nLang: String = ""

    private fun l10n(): Context {
        val lang = LocaleHelper.savedLanguage(this)
        val cached = l10nCtx
        if (cached != null && l10nLang == lang) return cached
        val fresh = LocaleHelper.wrap(this)
        l10nCtx = fresh
        l10nLang = lang
        return fresh
    }

    private fun str(resId: Int, vararg args: Any): String =
        if (args.isEmpty()) l10n().getString(resId) else l10n().getString(resId, *args)

    @Volatile
    private var listener: Listener? = null

    // ---------------- 服务端 ----------------
    @Volatile
    private var serverRunning = false

    /** 统计线程是否在跑（跟服务生命周期走，与是否监听"无关）。 */
    @Volatile
    private var statsRunning = false
    private var serverSocket: ServerSocket? = null
    private var acceptThread: Thread? = null

    /** 局域网自动发现（UDP 5001）。WiFi 模式下 Windows 靠它找到平板。 */
    private val discovery = com.screenlink.android.net.LanDiscoveryResponder(
        PORT,
        { deviceName },
        // Wi-Fi 驱动默认丢弃广播包，必须持有 MulticastLock 才收得到探测。
        // MIUI/部分 ROM 上 createMulticastLock 可能返回不支持 ->
        // 用 runCatching 兜住，实在拿不到就退化成"Wi-Fi 自动发现不可用，
        // 需要在 Windows 端手填 IP"（USB 模式完全不受影响）。
        runCatching {
            (applicationContext.getSystemService(Context.WIFI_SERVICE) as? android.net.wifi.WifiManager)
                ?.createMulticastLock("screenlink-discovery")
                ?.also { it.setReferenceCounted(false) }
        }.getOrNull()
    )

    /**
     * **当前聚焦的那一路**（界面正在看/正在操作的那条链路）。
     *
     * M2 的语义：第一条连进来的链路占这个位置，界面只显示它；
     * 之后再连进来的链路在 [links] 里**静默跑**。
     *
     * M3（四宫格）起：界面同时显示**多路**，每一路有自己的 Surface。
     * 但"触摸/按键发给谁""顶栏显示谁的分辨率"仍然需要有一个**焦点**，
     * 就是这里指的这一路。
     */
    @Volatile
    private var session: LinkSession? = null

    /** 所有活跃链路（含聚焦的那一路）。读写都要持 [sessionLock]。 */
    private val links = ArrayList<LinkSession>()

    /**
     * 每一路各自绑定的 Surface（四宫格：每个格子一个）。
     *
     * key = [TabletSession.id]。
     *
     * ⚠️ 为什么不能共用一块 Surface：多个解码器渲染到同一个 Surface
     *    会互相覆盖（画面在两台电脑之间乱闪）。MediaCodec 也不能同时
     *    输出到两个 Surface（`setOutputSurface` 只能有一个）。
     *    所以**每路一块**，这是硬约束。
     */
    private val sessionSurfaces = HashMap<Int, Surface>()

    /**
     * 一条连接都没有时，界面读到的状态从这里来（全 0 / 空列表）。
     *
     * 为什么要这个占位：界面在 `onCreate` 之后、第一台 Windows 连进来之前
     * 就会读 `streamWidth` / `fpsEstimate` / `decoder.lastDecodeMs`（拼通知、
     * 发状态）。没有占位就得在每处判空，而漏一处就是空指针崩溃。
     */
    private val idleState = TabletSession(id = 0)

    /**
     * 显示中的那一路的状态容器（没有连接时 = [idleState]）。
     *
     * ⚠️ 下面那一堆 `streamWidth` / `fpsEstimate` / `secureDesktopState`… 都是
     *    **转发到这里的**兼容访问器。M1 把字段搬进 `TabletSession` 时保留它们，
     *    是为了不动 148 处引用；现在它们自动跟着"显示中的那一路"走 ——
     *    M3 做四宫格时，界面按 session id 直接读各自的状态，这些访问器只剩
     *    "当前显示那一路"这一种含义。
     */
    private val link: TabletSession
        get() = session?.state ?: idleState

    /** 兼容访问器：`decoder` 现在是 `link.decoder`（没有连接时为 null）。 */
    private val decoder: H264Decoder?
        get() = link.decoder

    /**
     * 界面那一块 Surface（Activity 传进来的）。
     *
     * ⚠️ 必须和"某一路的 Surface"分开存：链路断开 / 切换显示的那一路时，
     *    界面这块 Surface 还在，得能把它重新挂到新的那一路解码器上。
     */
    @Volatile
    private var uiSurface: Surface? = null

    // ---------------- 状态 ----------------
    private var deviceName: String = "Android"

    private var streamWidth: Int
        get() = link.streamWidth
        set(v) { link.streamWidth = v }

    private var streamHeight: Int
        get() = link.streamHeight
        set(v) { link.streamHeight = v }

    private var videoBitrate: Int
        get() = link.videoBitrate
        set(v) { link.videoBitrate = v }

    private var videoGop: Int
        get() = link.videoGop
        set(v) { link.videoGop = v }

    private var sourceTitle: String
        get() = link.sourceTitle
        set(v) { link.sourceTitle = v }

    private var regionW: Int
        get() = link.regionW
        set(v) { link.regionW = v }

    private var regionH: Int
        get() = link.regionH
        set(v) { link.regionH = v }

    /**
     * 当前连进来的 Windows 端地址（如 "192.168.31.193:54321"；空 = 没人连）。
     *
     * 读发生在 UI 线程，写发生在 accept 线程。设置面板打开时要能看到最新的值。
     */
    var remoteAddress: String
        get() = link.remoteAddress
        private set(v) { link.remoteAddress = v }

    private var fpsEstimate: Int
        get() = link.fpsEstimate
        set(v) { link.fpsEstimate = v }

    private var lastStatFrames: Long
        get() = link.lastStatFrames
        set(v) { link.lastStatFrames = v }

    /** Windows 端可投屏的会话列表（由 SessionList 消息更新）。 */
    var availableSessions: List<SessionEntry>
        get() = link.availableSessions
        private set(v) { link.availableSessions = v }

    /** Windows 端可投屏的显示器列表（由 DisplayList 消息更新，主屏 / 副屏）。 */
    var availableDisplays: List<DisplayEntry>
        get() = link.availableDisplays
        private set(v) { link.availableDisplays = v }

    /** 当前选中的显示器序号（-1 = 整个虚拟桌面）。 */
    var selectedDisplayIndex: Int
        get() = link.selectedDisplayIndex
        private set(v) { link.selectedDisplayIndex = v }

    /** 当前正在投屏的 Windows 会话 id（0 = 未知）。 */
    var currentSessionId: Int
        get() = link.currentSessionId
        private set(v) { link.currentSessionId = v }

    /**
     * Windows 端当前无法注入输入（RDP 会话断开等）。
     * 这时平板上的点击不会有任何反应，界面要明确告诉用户。
     */
    var inputUnavailable: Boolean
        get() = link.inputUnavailable
        private set(v) { link.inputUnavailable = v }

    /**
     * Windows 端**采集不到画面**（物理控制台会话没人登录时就是这个状态）。
     *
     * 这时链路是通的，但没有帧可发 —— 界面要明确告诉用户，
     * 否则用户只能对着黑屏猜是不是程序坏了。
     */
    var noPictureState: Boolean
        get() = link.noPictureState
        private set(v) { link.noPictureState = v }

    /** 最近一次收到「已发送 Ctrl+Alt+Del」通知的时间戳（0 = 没有）。 */
    var cadEvent: Long
        get() = link.cadEvent
        private set(v) { link.cadEvent = v }

    /** 最近一次 CAD 是否发送失败（目标会话没有登录用户）。 */
    var cadFailedState: Boolean
        get() = link.cadFailedState
        private set(v) { link.cadFailedState = v }

    /**
     * Windows 端停在登录界面（安全桌面）。
     *
     * 这时 Windows 禁止注入输入，平板上的点击按键都不会生效。
     */
    var secureDesktopState: Boolean
        get() = link.secureDesktopState
        private set(v) { link.secureDesktopState = v }

    // ---------------- 文件传输（协议 FileBegin / FileChunk / FileEnd / FileAck） ----------------
    //
    // ⚠️ 每一条链路的接收字段/临时文件/锁都在 [TabletSession] 里 ——
    //    协议没有传输 id，两路共用一个 .part 会把彼此的 Chunk 写进同一个文件
    //    （两个坏文件，双方还都以为成功）。这里只保留"显示中那一路"的转发访问器。

    /** 文件传输是否在进行（接收方等数据 / 发起方等确认）。 */
    val fileTransferActive: Boolean
        get() = link.fileTransferActive

    /**
     * 请求切换到某一个 Windows 会话。
     *
     * Windows 端收到后会重新在目标会话里拉起采集代理，
     * 因此这个请求是异步生效的，界面会短暂断开。
     */
    fun requestSession(sessionId: Int): Boolean {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法切换会话")
            return false
        }
        Log.i(TAG, "请求切换到会话 $sessionId")
        s.sendFrame(MsgType.SELECT_SESSION, PayloadWriter(4).u32(sessionId.toLong()).toByteArray())
        return true
    }

    /**
     * 请求切换投**哪个显示器**（主屏 / 副屏）。
     *
     * @param index 显示器在 [availableDisplays] 里的序号，-1 表示整个虚拟桌面。
     *
     * Windows 端会换采集目标并重发流参数（分辨率可能变），
     * 平板端据此重建解码器。
     *
     * ⚠️ **幂等**：目标就是当前这块屏时直接返回。
     *    否则每次刷新列表（收到 DisplayList → renderDisplayList →
     *    group.check() 触发 onCheckedChanged）都会重发一条 SelectDisplay，
     *    Windows 那边就要白切一次采集目标 + 重发流参数，
     *    平板重建解码器、画面黑一下（点「扫描」能稳定复现）。
     */
    fun requestDisplay(index: Int): Boolean {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法切换显示器")
            return false
        }
        if (index == selectedDisplayIndex) {
            Log.i(TAG, "已经在显示器 $index 上，无需切换")
            return true
        }
        selectedDisplayIndex = index
        Log.i(TAG, "请求切换到显示器 $index")
        s.sendFrame(MsgType.SELECT_DISPLAY, buildSelectDisplay(index))
        return true
    }

    /**
     * 请求 Windows **重新扫描**显示器（用户插拔了显示器 / 改了扩展屏设置）。
     *
     * Windows 重新枚举后会回一个 DISPLAY_LIST，界面据此刷新列表。
     */
    fun requestDisplayScan(): Boolean {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法扫描显示器")
            return false
        }
        Log.i(TAG, "请求 Windows 重新扫描显示器")
        s.sendFrame(MsgType.REQUEST_DISPLAY_LIST, ByteArray(0))
        return true
    }

    override fun onCreate() {
        super.onCreate()
        deviceName = buildDeviceName()

        // 读回上次选的连接方式（默认 USB —— 插线即用，也更安全）
        try {
            networkMode = getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                .getBoolean(KEY_NETWORK_MODE, false)
        } catch (e: Exception) {
            networkMode = false
        }
        Log.i(TAG, "连接方式: ${if (networkMode) "网络（WiFi）" else "USB 线"}")

        // ⚠️ 这里**不再预先创建全局解码器**：解码器是"一路一个"，
        //    在 handleSession 里随连接建立（M2）。M1 之前这里是全局一个，
        //    多实例下会变成两路画面喂进同一个 MediaCodec（花屏/互踩）。
        startServer()

        // 局域网自动发现只在网络模式下开；
        // USB 模式下局域网根本连不进来，开着只会白耗电。
        if (networkMode) {
            try { discovery.start(DISCOVERY_PORT) }
            catch (e: Exception) { Log.w(TAG, "启动局域网发现失败: ${e.message}") }
        }

        startStatsTimer()
        publishState(phase = LinkState.Phase.LISTENING, message = waitingMessage())
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // 通知栏点了「退出」→ 直接关掉，别再把服务拉起来
        if (intent?.action == ACTION_EXIT) {
            Log.i(TAG, "通知栏退出指令")
            shutdown()
            return START_NOT_STICKY
        }

        // 立刻进入前台，避免 5 秒内有 startForeground 被系统杀掉
        startForegroundCompat()
        if (!serverRunning) startServer()
        return START_STICKY
    }

    override fun onBind(intent: Intent?): IBinder = binder

    override fun onDestroy() {
        serverRunning = false
        statsRunning = false
        try {
            discovery.stop()
        } catch (ignored: Exception) {
        }
        try {
            serverSocket?.close()
        } catch (ignored: Exception) {
        }
        closeAllLinks("服务销毁")
        super.onDestroy()
    }

    /**
     * 彻底关闭（平板上点「退出程序」时调用）。
     *
     * 除了停服务，还要**撤掉前台通知** ——
     * 否则通知栏里一直挂着一个"正在监听"的常驻通知，
     * 用户会以为程序还在跑。
     */
    fun shutdown() {
        Log.i(TAG, "收到退出指令，停止服务")
        serverRunning = false
        statsRunning = false
        try {
            discovery.stop()
        } catch (ignored: Exception) {
        }
        try {
            serverSocket?.close()
        } catch (ignored: Exception) {
        }
        closeAllLinks("退出程序")
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                stopForeground(STOP_FOREGROUND_REMOVE)
            } else {
                @Suppress("DEPRECATION")
                stopForeground(true)
            }
        } catch (e: Exception) {
            Log.w(TAG, "撤下前台通知失败", e)
        }
        stopSelf()
    }

    /** 关掉所有链路（解码器 / socket / 进行中的文件传输一并清掉）。 */
    private fun closeAllLinks(reason: String) {
        val snapshot = synchronized(sessionLock) {
            val copy = links.toList()
            links.clear()
            session = null
            copy
        }
        for (ls in snapshot) {
            Log.i(TAG, "关闭链路${ls.state.tag}（$reason）")
            ls.state.clearTransferOnDisconnect()
            try {
                ls.state.decoder?.stop()
            } catch (e: Exception) {
                Log.w(TAG, "停止解码器异常${ls.state.tag}", e)
            }
            ls.state.decoder = null
            ls.close()
        }
    }

    // ------------------------------------------------------------------
    // 对外接口（Activity 调用）
    // ------------------------------------------------------------------

    fun setListener(l: Listener?) {
        listener = l
        lastState?.let { st -> mainHandler.post { listener?.onLinkState(st) } }
    }

    /**
     * 当前状态（供 Activity 主动拉取）。
     *
     * 为什么需要：MIUI 的小窗"模式会重建 Activity，
     * 旧实例的 onDestroy 会把 listener 清空，
     * 如果新实例的回调没接上，界面就会一直停在初始状态。
     * Activity 定期拉一次当前状态，界面就能自愈。
     */
    fun currentState(): LinkState =
        lastState ?: LinkState(phase = currentPhase(), deviceName = deviceName)

    /**
     * Activity 的 Surface 创建后调用。
     *
     * @param sessionId 这一块 Surface 是给**哪一路**的。
     *   0 = "还没定给谁" —— 界面随后会调 [applyDisplayMode] 重新分配。
     *
     * ⚠️ 四宫格（M3）起，界面有**多块** Surface（每个格子一块），
     *    每块都要绑定到**自己那一路**的解码器上。
     *    共用一块会让两台电脑的画面互相覆盖（乱闪）。
     */
    fun attachSurface(surface: Surface, sessionId: Int = 0) {
        if (sessionId <= 0) {
            // 还没分配到具体某路：先记着，等界面知道该给谁时再绑定
            uiSurface = surface
            return
        }
        synchronized(sessionLock) {
            sessionSurfaces[sessionId] = surface
        }
        val ls = findLink(sessionId)
        if (ls != null) {
            ls.state.surface = surface
            ls.state.displayed = true
            ls.state.decoder?.setSurface(surface)
        }
    }

    /**
     * Activity 的 Surface 销毁后调用（等待新的 Surface）。
     *
     * ⚠️ 只摘**正在用这一块的那一路** —— 别的路还在正常显示，
     *    一起摘掉会凭空黑屏（2026-12-11 实测踩过）。
     */
    fun detachSurface(surface: Surface, sessionId: Int = 0) {
        // 找出到底是谁在用这块 Surface（Surface 重建后旧的那块会迟到，
        // 所以不能只看"传进来的 sessionId 对不对"）
        val owner: Int? = synchronized(sessionLock) {
            val found = if (sessionId > 0 && sessionSurfaces[sessionId] === surface) {
                sessionId
            } else {
                sessionSurfaces.entries.firstOrNull { it.value === surface }?.key
            }
            if (found != null) sessionSurfaces.remove(found)
            found
        }
        if (uiSurface === surface) uiSurface = null
        if (owner == null) return
        val ls = findLink(owner)
        if (ls != null) {
            ls.state.surface = null
            ls.state.displayed = false
            // Surface 已经销毁了，再渲染会进 MediaCodec ERROR 状态 → 必须先摘掉
            ls.state.decoder?.setSurface(null)
        }
    }

    /** 按会话序号找链路（找不到返回 null）。 */
    private fun findLink(sessionId: Int): LinkSession? =
        synchronized(sessionLock) { links.firstOrNull { it.state.id == sessionId } }

    /**
     * 当前所有链路的快照（界面用它渲染四宫格）。
     *
     * ⚠️ 返回的是**副本**：里面的字段都是 [TabletSession] 上的可变状态，
     *    直接把对象暴露给界面，界面一不小心就能改坏服务的状态。
     */
    fun sessionSummaries(): List<SessionSummary> {
        val snapshot = synchronized(sessionLock) { links.toList() }
        val focus = session
        return snapshot.map { ls ->
            val st = ls.state
            SessionSummary(
                id = st.id,
                host = st.host,
                port = st.port,
                title = st.sourceTitle,
                width = st.streamWidth,
                height = st.streamHeight,
                fps = st.fpsEstimate,
                connected = ls.helloAckSent,
                focused = focus === ls,
            )
        }
    }

    /**
     * 把焦点切到某一路（触摸/按键/文件传输都发给它）。
     *
     * @return 是否切成功（那一路不存在就返回 false）。
     */
    fun focusSession(sessionId: Int): Boolean {
        val ls = findLink(sessionId) ?: return false
        session = ls
        publishState(phase = currentPhase())
        return true
    }

    /**
     * 界面重新分配 Surface 时调用：**格子序号 → 会话序号**的映射。
     *
     * @param mapping 位置 i（第 i 个格子）对应哪个会话（[SessionSummary.id]）。
     *
     * ⚠️ 为什么要有这个"映射"：
     *    服务里的会话序号是**动态分配**的（断了会复用空闲编号），
     *    而界面上的格子是**固定 4 个**（位置不能动 —— 移动 SurfaceView
     *    会重建 Surface，画面会黑一下）。
     *    所以两边要有一张对照表。
     *
     * @param singleSurface 单画面模式下用的那块 Surface（可空）。
     */
    fun bindGridSurfaces(mapping: List<Int>, singleSurface: Surface?) {
        synchronized(sessionLock) {
            // 先把没被映射到的会话摘掉（别让解码器往看不见的 Surface 上画）
            val used = mapping.toSet()
            for (ls in links) {
                if (!used.contains(ls.state.id)) {
                    sessionSurfaces.remove(ls.state.id)
                    ls.state.surface = null
                    ls.state.displayed = false
                    ls.state.decoder?.setSurface(null)
                }
            }
        }
        // 逐个绑定：格子序号 → 会话序号
        mapping.forEachIndexed { index, sessionId ->
            val surf = gridSurfaceOf(index) ?: return@forEachIndexed
            bindSessionSurface(sessionId, surf)
        }
        // 单画面模式：焦点那一路用大 Surface
        if (mapping.size <= 1) {
            val focus = session
            if (focus != null && singleSurface != null) {
                bindSessionSurface(focus.state.id, singleSurface)
            }
        }
    }

    /**
     * 界面提供的第 index 个格子的 Surface（由 Activity 存好后问服务要）。
     *
     * 放在服务这边是为了让 [bindGridSurfaces] 能一次拿到全部。
     */
    @Volatile
    private var gridSurfacesProvider: ((Int) -> Surface?)? = null

    /** 登记"第 index 个格子的 Surface 是哪个"的查询方式。 */
    fun setGridSurfacesProvider(provider: ((Int) -> Surface?)?) {
        gridSurfacesProvider = provider
    }

    private fun gridSurfaceOf(index: Int): Surface? = gridSurfacesProvider?.invoke(index)

    /**
     * 发送键盘事件到 Windows（协议 0x1A KeyEvent）。
     *
     * @param vkCode Windows 虚拟键码（0 表示没有）
     * @param unicodeChar 字符码点（0 表示没有）
     * @param down true = 按下
     */
    /**
     * 发一个按键事件。
     *
     * @param modifiers 修饰键位掩码（MOD_CTRL / MOD_ALT / MOD_SHIFT / MOD_WIN 的按位或）。
     *   平板软键盘上的「Ctrl」「Alt」是**粘滞**的：点一下 → 下一个按键带上这个修饰键 →
     *   自动清空（和 Windows 上按住 Ctrl 再按一下的效果一致，只是更省事）。
     */
    fun sendKey(vkCode: Int, unicodeChar: Int, down: Boolean, modifiers: Int = 0) {
        val s = session ?: return
        if (!s.helloAckSent) return
        if (!touchReturnEnabled) return

        // **去重**：软键盘的 `commitText` 和按键事件是**两条独立路径**，
        // 很多输入法两条都会发 → 同一个字符被发两遍（屏幕上出现"aabb"）。
        //
        // 注意：按下和抬起是*同一个字符*的两个事件，所以不能只按字符去重 ——
        // 否则抬起事件会被吃掉，字符就卡住不动了。
        // 正确做法：按下去重时，同时把随后的抬起也标记为要丢弃。
        if (unicodeChar > 0 && down) {
            val now = android.os.SystemClock.elapsedRealtime()
            if (unicodeChar == lastChar && now - lastCharAt < 150) {
                Log.i(TAG, "跳过重复字符: $unicodeChar")
                suppressNextUp = true
                return
            }
            lastChar = unicodeChar
            lastCharAt = now
        }

        if (!down && suppressNextUp) {
            suppressNextUp = false
            return
        }

        val payload = buildKeyEvent(vkCode, unicodeChar, down, modifiers)
        s.sendFrame(MsgType.KEY_EVENT, payload)
    }

    /** 上一个发出去的字符（用于去重）。 */
    private var lastChar: Int = 0

    /** 上一个字符发出的时刻（用于去重）。 */
    private var lastCharAt: Long = 0

    /** 下一个抬起事件要丢弃（去重时标记）。 */
    private var suppressNextUp: Boolean = false

    /**
     * 发送一段文本（逐字符作为键盘事件）。
     * Windows 端用 KEYEVENTF_UNICODE 注入，不依赖键盘布局。
     */
    fun sendText(text: String) {
        Log.i(TAG, "sendText: ${text.length} 个字符")
        for (ch in text) {
            val code = ch.code
            when {
                ch == '\n' || ch == '\r' -> {
                    sendKey(0x0D, 0, true)
                    sendKey(0x0D, 0, false)
                }
                ch == '\t' -> {
                    sendKey(0x09, 0, true)
                    sendKey(0x09, 0, false)
                }
                code in 0x20..0xFFFD -> {
                    sendKey(0, code, true)
                    sendKey(0, code, false)
                }
            }
        }
    }

    /**
     * 发送 Ctrl+Alt+Del 到 Windows（协议 0x1B）。
     *
     * Windows 端走 `sas.dll!SendSAS`：
     *   * 代理先在自己所在的会话里发（SendSAS(TRUE)）；
     *   * 发不出去就交给 Session 0 的服务用 SendSAS(FALSE) 发到物理控制台会话
     *     （只有 Session 0 的 SYSTEM 进程能这么用）。
     */
    fun sendCtrlAltDel() {
        val s = session ?: return
        if (!s.helloAckSent) return
        s.sendFrame(MsgType.CTRL_ALT_DEL, ByteArray(0))
    }

    /**
     * 远程登录：把平板上输入的用户名 / 密码发给 Windows 端。
     *
     * Windows 端会写自动登录配置 + 注销会话，让 Windows 自己完成登录
     * （安全桌面上没法注入输入，登录界面是 XAML 的也点不动）。
     */
    fun remoteLogon(user: String, password: String): Boolean {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法远程登录")
            return false
        }
        if (!s.helloAckSent) {
            Log.w(TAG, "握手未完成，无法远程登录")
            return false
        }
        // payload 布局统一走 Protocol 里的函数（和 C# 端逐字节对齐，
        // 有跨语言断言守着；别在这里手写一份）
        val payload = buildRemoteLogonPayload(user, password)

        s.sendFrame(MsgType.REMOTE_LOGON, payload)
        Log.i(TAG, "已发送远程登录请求")
        return true
    }

    /**
     * 回传触摸事件（协议 0x12 Input）。
     * 坐标必须是相对"视频内容区域"归一化后的 [0,1]。
     */
    fun sendInput(kind: Int, x: Float, y: Float, pressure: Float) {
        val s = session ?: return
        sendInputTo(s.state.id, kind, x, y, pressure)
    }

    /**
     * 把触摸事件发给**指定的那一路**（四宫格用）。
     *
     * ⚠️ 四宫格里每格是一台**不同的**电脑：在 A 那格点一下，
     *    必须打到 A，不能打到"当前焦点那一路"。
     *    否则用户看着 A 的画面、点下去却操控了 B —— 这种错位非常难察觉。
     *
     * @param sessionId 目标会话序号。
     */
    fun sendInputTo(sessionId: Int, kind: Int, x: Float, y: Float, pressure: Float) {
        val s = findLink(sessionId) ?: return
        if (!s.helloAckSent) return  // 协议要求：必须在 HelloAck 之后才发送 Input
        if (!touchReturnEnabled) return // 用户已在平板端关闭触摸回传
        val payload = PayloadWriter(13)
            .u8(kind)
            .f32(x)
            .f32(y)
            .f32(pressure)
            .toByteArray()
        s.sendFrame(MsgType.INPUT, payload)
    }

    // ------------------------------------------------------------------
    // 文件传输（协议 FileBegin / FileChunk / FileEnd / FileAck）
    // ------------------------------------------------------------------

    /**
     * 从 [uri] 读取文件内容，通过协议发给 Windows（平板 -> PC）。
     *
     * 走完整流程：FileBegin(name, totalSize) -> 若干 FileChunk -> FileEnd，
     * 收到 Windows 的 FileAck 后会回调 [Listener.onFileSent]。
     *
     * @param contentResolver 读取内容用的 ContentResolver（Activity 传 applicationContext 的）。
     * @param uri 要发送的内容 [Uri]（ACTION_GET_CONTENT / SAF 等）。
     * @param fileName 显示名（用于协议里的 name）。
     * @return 是否已开始发送（同步发了 Begin/Chunk/End，结果异步确认）。
     */
    fun sendFileToWindows(contentResolver: android.content.ContentResolver, uri: Uri, fileName: String): Boolean {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法发送文件")
            return false
        }
        if (!s.helloAckSent) {
            Log.w(TAG, "握手未完成，无法发送文件")
            return false
        }

        // 大小从 SAF 元数据取（读不到就 0 = 对端不校验总长，只看 FileEnd）
        val total = try {
            contentResolver.openAssetFileDescriptor(uri, "r")?.use { it.length }
        } catch (e: Exception) { null } ?: -1L

        val input = try {
            contentResolver.openInputStream(uri) ?: return false
        } catch (e: Exception) {
            Log.w(TAG, "打开文件失败: ${e.message}")
            return false
        }

        return streamToWindows(s, File(fileName).name, input, total)
    }

    /**
     * 发一个**平板上已有的本地文件**给 Windows（平板 -> PC）。
     *
     * 文件面板里「从电脑接收到的文件」「手机上的文件」都走这里，不用再经过 SAF。
     */
    fun sendLocalFileToWindows(file: File): Boolean {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法发送文件")
            return false
        }
        if (!s.helloAckSent) {
            Log.w(TAG, "握手未完成，无法发送文件")
            return false
        }
        if (!file.isFile) {
            Log.w(TAG, "要发送的文件不存在: ${file.absolutePath}")
            return false
        }

        val input = try {
            file.inputStream()
        } catch (e: Exception) {
            Log.w(TAG, "读取本地文件失败: ${e.message}")
            return false
        }
        return streamToWindows(s, file.name, input, file.length())
    }

    /**
     * 请电脑列一个目录（**平板浏览电脑文件**，PC → 平板方向的浏览）。
     *
     * @param relPath 相对路径：空串 = 列根（电脑返回它的共享目录列表）；
     *                `share0/电影` 这种 = 进到某个共享目录里。
     * @return 请求 id（要非空，用来配对回包）；null = 没有连接（发不出去）。
     *
     * 结果通过 [Listener.onPcList] 回来。
     */
    fun requestPcList(relPath: String): String? {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法浏览电脑文件")
            return null
        }
        if (!s.helloAckSent) {
            Log.w(TAG, "握手未完成，无法浏览电脑文件")
            return null
        }
        val reqId = "pc" + System.nanoTime()
        return try {
            if (s.sendFrameBlocking(
                    MsgType.FILE_LIST_REQ,
                    buildBrowseRequest(reqId, relPath)
                )
            ) reqId else null
        } catch (e: Exception) {
            Log.w(TAG, "发送浏览请求失败: ${e.message}")
            null
        }
    }

    /**
     * 请电脑把某个文件发过来（平板浏览电脑文件的下载）。
     *
     * 电脑会用 FileBegin/Chunk/End 回传，带同一个 reqId —— 落盘走
     * [MsgType.FILE_BEGIN] 那条既有链路（落进接收目录，然后 onFileReceived）。
     *
     * @return 是否已发出请求。
     */
    fun requestPcFile(relPath: String): Boolean {
        val s = session ?: run {
            Log.w(TAG, "尚未连接，无法下载电脑文件")
            return false
        }
        if (!s.helloAckSent) {
            Log.w(TAG, "握手未完成，无法下载电脑文件")
            return false
        }
        val reqId = "pcf" + System.nanoTime()
        return try {
            s.sendFrameBlocking(MsgType.FILE_GET_REQ, buildBrowseRequest(reqId, relPath))
        } catch (e: Exception) {
            Log.w(TAG, "发送下载请求失败: ${e.message}")
            false
        }
    }

    /**
     * Begin -> 若干 Chunk -> End 的真正发送流程（三个入口共用）。
     *
     * ⚠️ **边读边发**，不把整个文件读进内存 —— 平板传个 1GB 视频，
     *    整读会直接 OOM（之前 FileTransferCrossLangTest 时代只有小文件的场景）。
     * ⚠️ 用 [LinkSession.sendFrameBlocking]：普通 sendFrame 队列满了会丢帧，
     *    那对视频只是闪一下，对文件就是坏文件。
     *
     * @param reqId 非空 = 这是 PC 端请求的下载（见 FILE_GET_REQ），
     *              回带在 FileBegin 里让 PC 端配对；用户手动发文件时为空。
     */
    private fun streamToWindows(
        s: LinkSession,
        name: String,
        input: java.io.InputStream,
        totalBytes: Long,
        reqId: String = ""
    ): Boolean {
        val st = s.state
        // ⚠️ 同一时刻每路只允许一个文件传输。
        //
        // 协议没有"传输 id"，两个方向的传输一旦**在同一路上**交叉，两边的 Chunk
        // 会互相串到对方的文件里 —— 结果就是两个坏文件，而且双方都以为成功了。
        // 所以这里直接拒绝并发（用户可以等一下再发）。
        //
        // ⚠️ 但判断必须**按路**：全局一个标志会变成"连 A 时不能给 B 发文件"，
        //    而两路之间本来就各有各的 socket，根本不会串。
        synchronized(st.fileTransferLock) {
            if (st.fileTransferActive) {
                Log.w(TAG, "已有文件传输在进行中${st.tag}，拒绝并发发送: $name")
                try { input.close() } catch (ignored: Exception) { }
                return false
            }
            st.fileTransferActive = true
        }
        // 只有「用户自己点的发送」才在这里登记名字（收到 Ack 时界面要提示"已发送"）。
        // PC 端请求的下载不用提示，也不该顶掉用户正在发的那个名字。
        if (reqId.isEmpty()) st.pendingSentFileName = name
        try {
            // totalBytes < 0 表示未知；协议里 0 = 未知（对端只按 FileEnd 收尾）
            s.sendFrameBlocking(
                MsgType.FILE_BEGIN,
                buildFileBegin(name, if (totalBytes > 0) totalBytes else 0L, reqId)
            )

            var sent = 0L
            input.use { stream ->
                val buffer = ByteArray(FILE_TRANSFER_CHUNK_SIZE)
                var n = stream.read(buffer)
                while (n != -1) {
                    if (n > 0) {
                        val chunk = if (n == buffer.size) buffer else buffer.copyOf(n)
                        if (!s.sendFrameBlocking(MsgType.FILE_CHUNK, chunk)) {
                            Log.w(TAG, "发送队列长时间阻塞${st.tag}，放弃发送: $name")
                            st.fileTransferActive = false
                            return false
                        }
                        sent += n
                    }
                    n = stream.read(buffer)
                }
            }

            s.sendFrameBlocking(MsgType.FILE_END, PayloadWriter(0).toByteArray())
            Log.i(TAG, "已向 Windows 发送文件${st.tag}: $name（$sent 字节）")

            // 等 Windows 的 FileAck。对方一直不回（链路断了 / 旧版本不认这条消息）
            // 就别把 fileTransferActive 永远卡在 true —— 那样文件面板再也发不出东西。
            mainHandler.postDelayed({
                if (reqId.isEmpty() && st.fileTransferActive && st.pendingSentFileName == name) {
                    Log.w(TAG, "等 FileAck 超时${st.tag}，复位传输状态: $name")
                    st.fileTransferActive = false
                    st.pendingSentFileName = null
                }
            }, FILE_ACK_TIMEOUT_MS)
            return true
        } catch (e: Exception) {
            Log.w(TAG, "发送文件失败${st.tag}: ${e.message}")
            st.fileTransferActive = false
            return false
        }
    }

    // ------------------------------------------------------------------
    // 选项（触摸回传开关）
    // ------------------------------------------------------------------

    /** 当前是否回传触摸。切换时会通知 Windows 端。 */
    @Volatile
    var touchReturnEnabled: Boolean = true
        private set

    /**
     * 设置触摸回传开关，并通知 Windows 端（协议 0x16 SetOptions）。
     * 未连接时只记录状态，下次握手时通过 Hello flags 同步。
     */
    fun setTouchReturn(enabled: Boolean) {
        if (touchReturnEnabled == enabled) return
        touchReturnEnabled = enabled
        Log.i(TAG, "触摸回传开关: $enabled")

        val s = session
        if (s != null && s.helloAckSent) {
            val flags = if (enabled) MsgType.OPTION_TOUCH_RETURN.toLong() else 0L
            s.sendFrame(MsgType.SET_OPTIONS, PayloadWriter(4).u32(flags).toByteArray())
        }
        publishState(phase = currentPhase())
    }

    // ------------------------------------------------------------------
    // 连接方式：USB（默认）/ 网络
    // ------------------------------------------------------------------

    /**
     * 是否处于**网络模式**（false = USB 模式，默认）。
     *
     * 两个模式唯一的区别是**服务端 bind 在哪**：
     *   * USB 模式（默认）→ `127.0.0.1:5000`
     *       局域网里**没有任何设备能连进来**，只有 adb forward 能进。
     *       这是默认项，因为把一个能远程操控 Windows 的端口暴露在
     *       公共 WiFi 上是实打实的安全隐患（咖啡厅/酒店 WiFi 尤其）。
     *   * 网络模式 → `0.0.0.0:5000` + 开启 UDP 自动发现
     *       Windows 可以直接从 WiFi 连过来，不用插线。
     *
     * 协议本身完全一样，所以切换模式不需要重新握手，也不会丢配置。
     */
    @Volatile
    var networkMode: Boolean = false
        private set

    /** 切换连接方式（设置面板里的开关）。 */
    fun setNetworkMode(enabled: Boolean) {
        if (networkMode == enabled) return
        networkMode = enabled

        // 记住选择：重启 App / 平板重启后还是这个模式。
        //
        // ⚠️ 必须用 commit() 而不是 apply()：apply() 是异步落盘，
        //    服务进程要是紧接着被系统重建（切模式时会关 socket，容易触发），
        //    那次写入就丢了 —— 重启后读回旧值，模式会莫名其妙跳回去。
        try {
            getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                .edit().putBoolean(KEY_NETWORK_MODE, enabled).commit()
        } catch (e: Exception) {
            Log.w(TAG, "保存连接方式失败: ${e.message}")
        }

        Log.i(TAG, "连接方式: ${if (enabled) "网络（WiFi）" else "USB 线"}")

        // 两种模式的 bind 地址不同 → 必须让 accept 循环重新 bind。
        //
        // ⚠️ 只 close(serverSocket) 不够：accept() 早就返回了，
        //    线程正卡在 handleSession 里读码流，close 的是**监听 socket**，
        //    对已建立的连接没有任何影响。
        //    所以必须把**所有**链路也掐掉 —— handleSession 返回后
        //    while 循环才会走到下一轮，按新模式重新 bind。
        //    （USB 模式的监听只绑 127.0.0.1，切过去以后原来从 WiFi 连进来的
        //     那几路其实已经不通了，留着只会让界面显示"已连接"却收不到帧。）
        rebindRequested = true
        try {
            serverSocket?.close()
        } catch (ignored: Exception) {
        }
        closeAllLinks("切换连接方式")

        // 自动发现只在网络模式下有意义（USB 模式下局域网里根本连不进来，
        // 开着只会白白耗电 —— MulticastLock 会让 WiFi 保持高功耗收广播）。
        if (enabled) {
            try { discovery.start(DISCOVERY_PORT) } catch (e: Exception) {
                Log.w(TAG, "启动局域网发现失败: ${e.message}")
            }
        } else {
            try { discovery.stop() } catch (ignored: Exception) {
            }
        }

        publishState(phase = LinkState.Phase.LISTENING, message = waitingMessage())
    }

    /** 是否要求过重新 bind（切换连接方式时置位，accept 循环消费）。 */
    @Volatile
    private var rebindRequested = false

    // ------------------------------------------------------------------
    // 手动连接：平板主动连 Windows（平板当客户端）
    // ------------------------------------------------------------------

    /**
     * 主动连接 Windows。
     *
     * 正常情况下是 Windows 主动连平板（平板在 5000 端口 listen），
     * 但有些网络里这条路走不通：路由器开了「客户端隔离」、平板在 NAT 后面，
     * 或者广播被拦 —— 这时**平板往外拨**几乎总是能通，
     * 因为出站连接比入站宽松得多。
     *
     * 所以这里提供反向通道：Windows 在同端口 listen，
     * 平板填 Windows 的 IP 后直接连过去。协议完全一样。
     *
     * 多实例（M2 起）：已经连着别的电脑时**不再拒绝**，直接再开一路
     * （上限 [maxLinks]）。界面暂时只显示第一路，其余静默跑。
     *
     * @return true = 已开始连接；false = 已达连接上限 / 地址不合法
     */
    fun connectToWindows(host: String, port: Int = PORT): Boolean {
        val h = host.trim()
        if (h.isEmpty()) return false

        // 地址允许写成 `host:port` —— 跨网段做端口转发时目标端口不是 5000。
        // 规则和 Windows 端 HostPort.cs 一致。
        val parsed = com.screenlink.android.net.HostPort.parse(h, port)
            ?: return false
        val hostOnly = parsed.first
        val portOnly = parsed.second

        synchronized(sessionLock) {
            if (links.size >= maxLinks) {
                Log.w(TAG, "已达连接上限（$maxLinks 路），不再发起新连接: $hostOnly:$portOnly")
                return false
            }
            // 同一个 host:port **已经手动连过**就别重复连。
            //
            // ⚠️ 只比"手动连接"的条目（`port != 0`）：由 Windows 主动连进来的那一路
            //    `host` 是对端 IP，但 `port` 未知（记 0）—— 拿它做比较会导致
            //    "对方连进来之后，用户再手动连它同一个端口"被误判成重复。
            if (links.any { it.state.port != 0 && it.state.host == hostOnly && it.state.port == portOnly }) {
                Log.i(TAG, "已经连着 $hostOnly:$portOnly，跳过")
                return false
            }
        }

        Log.i(TAG, "手动连接 Windows: $hostOnly:$portOnly")
        publishState(phase = LinkState.Phase.CONNECTING, message = str(R.string.svc_connecting, hostOnly, portOnly))

        Thread({
            var socket: Socket? = null
            try {
                socket = Socket()
                socket.tcpNoDelay = true
                socket.connect(InetSocketAddress(hostOnly, portOnly), CONNECT_TIMEOUT_MS)
                // 把目标地址/端口带进会话（日志和界面要用）
                handleSession(socket, hostOnly, portOnly)
            } catch (e: Exception) {
                Log.e(TAG, "手动连接失败: ${e.message}")
                publishState(
                    phase = LinkState.Phase.ERROR,
                    message = str(R.string.svc_connect_failed, hostOnly, portOnly)
                )
                try { socket?.close() } catch (ignored: Exception) {}
            }
        }, "screenlink-manual-connect").apply { isDaemon = true }.start()

        return true
    }

    // ------------------------------------------------------------------
    // 连接历史（"连过的电脑"）
    // ------------------------------------------------------------------

    /**
     * 「连过的电脑」历史。
     *
     * 只记**平板主动拨出去**的连接 —— 反方向（Windows 连进来）
     * 我们不知道"下次该拨哪个端口"，记下来也没用。
     */
    private val history: ConnectionHistory by lazy { ConnectionHistory(this) }

    /** 读出历史连接列表（最近用的在前）。 */
    fun historyList(): List<HistoryEntry> = history.list()

    /**
     * 记一条历史（在**握手成功**时调用）。
     *
     * ⚠️ 一定要等握手成功再记 —— 连不上的地址记进去，
     *    用户下次点了又连不上，反而以为程序坏了。
     */
    private fun rememberHistory(entry: HistoryEntry) {
        try {
            history.remember(entry)
            Log.i(TAG, "已记入历史: ${entry.display()}")
        } catch (e: Exception) {
            Log.w(TAG, "记历史失败: ${e.message}")
        }
    }

    /** 删掉一条历史（用户不想再看到这台机器）。 */
    fun removeHistory(host: String, port: Int) {
        history.remove(host, port)
    }

    /** 清空全部历史。 */
    fun clearHistory() {
        history.clear()
    }

    /**
     * 断开**显示中的那一路**，并**暂停接受新连接**。
     *
     * 为什么要暂停：Windows 端发现连不上会自动重连（比 1~5 秒一次）。
     * 只关 socket 的话，一两秒后画面又回来了 —— 用户点「断开」等于没点。
     * 所以断开后把监听 socket 也收掉，直到用户点「恢复等待」。
     *
     * 暂停期间**手动连接仍然可用**（它是平板主动往外拨号，不依赖监听）。
     *
     * @return true = 原本有连接；false = 本来就没有（但同样会暂停接受连接）
     */
    fun disconnectSession(): Boolean {
        val s = synchronized(sessionLock) { session }

        Log.i(TAG, "用户手动断开连接，暂停接受新连接")
        serverRunning = false
        // 暂停是用户明确意图，别让残留的"重绑请求"把监听又拉起来
        rebindRequested = false
        try {
            serverSocket?.close()   // 让阻塞在 accept() 的线程立刻返回
        } catch (ignored: Exception) {
        }

        if (s != null) {
            try {
                s.close()
            } catch (e: Exception) {
                Log.w(TAG, "断开失败: ${e.message}")
            }
        }

        // 立刻清掉显示用的来源地址，别让界面停在旧值上
        // （handleSession 的 finally 稍后才会跑到）
        link.remoteAddress = ""

        publishState(phase = LinkState.Phase.IDLE, message = str(R.string.svc_paused))
        return s != null
    }

    /** 恢复接受新连接（监听 socket 重新起来）。 */
    fun resumeListening() {
        if (serverRunning) return
        Log.i(TAG, "已恢复等待连接")
        // ⚠️ 不要在这里先置 serverRunning = true ——
        //    startServer() 靠这个标志判断"要不要起线程"，先置了它就直接 return，
        //    结果监听根本没起来（2026-12-04 实测：点「恢复等待」后连不上）。
        startServer()
        // 已经有链路时不报"等待连接"（会让界面把 videoView 隐藏 → Surface 销毁 → 画面黑）
        val hasLinks = synchronized(sessionLock) { links.isNotEmpty() }
        if (!hasLinks) {
            publishState(phase = LinkState.Phase.LISTENING, message = waitingMessage())
        }
    }

    /** 是否已暂停接受连接。 */
    val isPaused: Boolean
        get() = !serverRunning

    /** 当前是否已连上 Windows。 */
    val isConnected: Boolean
        get() = synchronized(sessionLock) { session != null }

    /** 保护 session 的读写：accept 线程与手动连接线程都可能碰它。 */
    private val sessionLock = Any()

    /** 等 Windows 连进来时显示的提示（随连接方式变化）。 */
    private fun waitingMessage(): String =
        if (networkMode) {
            val addr = com.screenlink.android.net.LanAddress.current(this)
            if (addr != null) str(R.string.svc_wait_net_addr, addr.ip, PORT)
            else str(R.string.svc_wait_net_noaddr)
        } else {
            str(R.string.svc_wait_usb)
        }

    // ------------------------------------------------------------------
    // TCP 服务端
    // ------------------------------------------------------------------

    private fun startServer() {
        // 用代数"让旧线程自己退出"：
        // 「断开 → 恢复等待」时旧线程可能还卡在 sleep/finally 里，
        // 新旧两个线程同时 bind 会互相踩（一个报端口占用，
        // 还会把对方的 serverSocket 引用抹掉）。
        val gen = ++acceptGeneration
        serverRunning = true
        acceptThread = Thread({ acceptLoop(gen) }, "screenlink-accept").apply {
            isDaemon = true
            start()
        }
    }

    /** accept 线程代数：每次 startServer +1，旧线程看到代数变了就退出。 */
    @Volatile
    private var acceptGeneration = 0

    private fun acceptLoop(gen: Int) {
        while (serverRunning && gen == acceptGeneration) {
            var server: ServerSocket? = null
            try {
                server = ServerSocket()
                server.reuseAddress = true

                // 关键区别：
                //   USB 模式  → 127.0.0.1（adb forward 走的就是设备本机回环，
                //               局域网里的设备**连不进来**）
                //   网络模式  → 0.0.0.0（Windows 可以从 WiFi 直连）
                val bindHost = if (networkMode) "0.0.0.0" else "127.0.0.1"
                server.bind(InetSocketAddress(bindHost, PORT))
                serverSocket = server
                rebindRequested = false
                Log.i(TAG, "TCP 服务端已就绪: $bindHost:$PORT")
                // ⚠️ 只有**没有任何链路**时才报告"等待连接"。
                //
                // 每 accept 一条新连接都会回到这里重新 bind，如果无条件发 LISTENING，
                // 界面（MainActivity.applyWaitingHint）会认为"在等待连接" →
                // 把 videoView 设成 INVISIBLE → **Surface 被销毁** →
                // 正在解码的那一路当场报
                // `rendering to non-initialized(obsolete) surface`，画面全黑。
                // 实测：第二路连上的瞬间第一路的画面就没了。
                val hasLinks = synchronized(sessionLock) { links.isNotEmpty() }
                if (!hasLinks) {
                    publishState(phase = LinkState.Phase.LISTENING, message = waitingMessage())
                }

                val socket = server.accept()
                // ⚠️ 必须**给每条连接起独立线程**，不能在这里直接 handleSession()。
                //
                // handleSession 里是阻塞读循环（一直跑到连接断开才返回）。内联调用的话
                // accept 循环就被这一条连接占住了 → 第二台 Windows 连进来时，
                // 它的三次握手由内核完成（所以对端看起来"连上了"），
                // 但我们的 accept 永远不会返回、也永远不会读它的数据 ——
                // 对端只能干等到超时。多实例（M2）全靠这一点才成立。
                val conn = socket
                Thread({ handleSession(conn) }, "screenlink-session").apply {
                    isDaemon = true
                    start()
                }
            } catch (e: Throwable) {
                // ⚠️ 必须是 **Throwable** 而不是 Exception！
                //
                // OutOfMemoryError（畸形帧声明了超大 count 时）**不是 Exception**，
                // `catch (e: Exception)` 抓不到 → 异常穿透 acceptLoop，
                // 线程直接终止。而 serverRunning 标志还是 true，
                // 于是 startServer() / resumeListening() 都认为"一切正常"而不重启
                // —— 一条畸形帧就能让投屏功能永久失效，只能杀进程。
                //
                // 抓 Throwable 保证循环能继续（下一轮重新 bind）。
                if (e is OutOfMemoryError) {
                    // OOM 时 JVM 状态可能已经不可靠，尽量少干活：
                    // 不发状态、不打堆栈（打堆栈也要分配内存），只记一行。
                    Log.e(TAG, "accept 循环内存不足，已重启监听")
                    try { System.gc() } catch (ignored: Throwable) { }
                    sleepQuietly(1000)
                    continue
                }
                val ex = e as? Exception
                if (serverRunning && !rebindRequested) {
                    Log.e(TAG, "accept 循环异常: ${ex?.message ?: e.javaClass.simpleName}")
                    publishState(
                        phase = LinkState.Phase.ERROR,
                        message = str(R.string.svc_error, ex?.message ?: "")
                    )
                }
                sleepQuietly(if (rebindRequested) 150 else 1000)
            } finally {
                try {
                    server?.close()
                } catch (ignored: Exception) {
                }
                // ⚠️ 只能关**自己**那个 socket：
                //    「断开 → 恢复等待」时旧线程可能还没退出，新线程已经 bind 好了，
                //    旧线程无条件置 null 会把对方 socket 的引用抹掉，
                //    之后 close() 就关不到它（监听会一直留着）。
                if (serverSocket === server) serverSocket = null
            }
        }
        publishState(phase = LinkState.Phase.IDLE)
    }

    /**
     * 处理一条 TCP 连接：发送 Ready -> 读协议帧 -> 分发。
     * 连接断开后回到 accept 状态，等待 Windows 重连。
     *
     * ⚠️ 这个方法会被**两个线程**调用：accept 线程（派生的连接线程，见 acceptLoop）
     * 和手动连接线程（平板主动连出去）。所以占位必须加锁。
     *
     * 多实例（M2 起）：每条连接**各有一份 [TabletSession] 状态 + 自己的解码器**，
     * 互不覆盖。界面只显示其中一路（[session]），其余静默跑 —— 四宫格是 M3。
     */
    private fun handleSession(socket: Socket, host: String = "", port: Int = 0) {
        val remote = try {
            socket.remoteSocketAddress?.toString() ?: "-"
        } catch (e: Exception) {
            "-"
        }

        // 占位：最多 [maxLinks] 路，满了就明确拒绝（回 Bye 让对端知道是被拒，
        // 不是网络故障 —— 否则 Windows 会当成断线一直重连）。
        val claimed = synchronized(sessionLock) {
            if (links.size >= maxLinks) null else {
                val st = TabletSession(
                    id = nextSessionId(),
                    host = host.ifEmpty {
                        try {
                            (socket.inetAddress?.hostAddress ?: "").removePrefix("/")
                        } catch (e: Exception) { "" }
                    },
                    port = port
                )
                st.remoteAddress = remote
                val ls = LinkSession(socket, st)
                links.add(ls)
                if (session == null) session = ls
                ls
            }
        }
        if (claimed == null) {
            Log.w(TAG, "已达连接上限（$maxLinks 路），拒绝新连接: $remote")
            try {
                val s = LinkSession(socket, TabletSession(id = 0))
                s.sendFrame(MsgType.BYE, ByteArray(0))
                Thread.sleep(50)   // 给写线程一点时间把 Bye 发出去
                s.close()
            } catch (ignored: Exception) {
            }
            return
        }

        val s = claimed
        val st = s.state

        try {
            socket.tcpNoDelay = true
            socket.receiveBufferSize = 1 shl 20
            socket.sendBufferSize = 1 shl 16
        } catch (ignored: Exception) {
        }

        val isShown = synchronized(sessionLock) { session === s }
        Log.i(TAG, "Windows 端已连接${st.tag}: $remote（${links.size}/$maxLinks 路" +
                (if (isShown) "，显示中）" else "，静默）"))

        // ⚠️ "是不是显示中"要**每次都重新问**，不能把上面那个 isShown 当常量：
        //    显示中的那一路断开时，另一路会**顶上来**（见 finally），
        //    而它所在的读循环还在跑 —— 如果这里捕获的是旧值，
        //    顶上来的那一路就永远不会往界面推状态（画面在动但顶栏全是旧数字）。
        fun shown(): Boolean = session === s

        // ⚠️ 解码器**跟着"有没有 Surface"走**，不跟着连接走。
        //
        // 没有 Surface 的链路建了解码器也渲染不出来，
        // 只会反复打「尚未收到 Surface」并空转（实测每秒刷几百行日志）。
        // 四宫格里每一格都有 Surface，所以每一路都会有自己的解码器。
        ensureDecoder(s)

        if (shown()) {
            publishState(phase = LinkState.Phase.CONNECTED,
                message = str(R.string.svc_connected_wait_hello))
        }

        // 服务端连接建立后主动发送 Ready
        s.sendReady(deviceName)

        var helloReceived = false
        var streaming = false
        try {
            val reader = FrameReader(socket.getInputStream())

            // ⚠️ 这里**不能**用 serverRunning 当条件！
            //
            // serverRunning 表示"还在不在监听新连接"，用户点「断开」会把它置 false，
            // 但手动连接是**已经建立**的会话 —— 暂停监听不应该把正在进行的
            // 投屏掐掉（否则用户"断开 → 手动连接"永远连不上）：
            // 一连上读循环就因为 serverRunning=false 立刻退出并关掉 socket。
            // 会话的结束由 socket 关闭 / 主动 close() 决定。
            while (!socket.isClosed) {
                // 协议要求：
                //  - accept 后 10 秒内没收到 Hello -> 主动断开
                //  - 视频流阶段 5 秒没有任何数据视为异常
                socket.soTimeout = when {
                    !helloReceived -> HELLO_TIMEOUT_MS
                    streaming -> STREAM_TIMEOUT_MS
                    else -> STREAM_TIMEOUT_MS * 2
                }
                val frame = reader.readFrame() ?: break
                when (frame.type) {
                    MsgType.HELLO -> {
                        val r = PayloadReader(frame.payload)
                        val version = r.u32()
                        val flags = r.u32()
                        helloReceived = true
                        Log.i(TAG, "收到 Hello${st.tag}: version=$version flags=$flags")
                        // 回 HelloAck（version = 1）
                        s.sendFrame(
                            MsgType.HELLO_ACK,
                            PayloadWriter(4).u32(PROTOCOL_VERSION.toLong()).toByteArray()
                        )
                        s.helloAckSent = true
                        // 握手成功 → 记进"连过的电脑"（只记平板主动拨出去的那种）
                        if (st.port != 0) {
                            rememberHistory(
                                HistoryEntry(
                                    host = st.host,
                                    port = st.port,
                                    lastUsedAt = System.currentTimeMillis(),
                                    title = st.sourceTitle,
                                )
                            )
                        }
                        // Windows 端在 Hello.flags bit0 中告知它当前的触摸回传状态，
                        // 平板端据此同步开关（以平板端为准，收到后仅在 Windows
                        // 开启而平板关闭时保持平板的设置）。
                        val winTouch = (flags.toInt() and MsgType.OPTION_TOUCH_RETURN) != 0
                        if (winTouch && !touchReturnEnabled) {
                            // Windows 想开、平板想关：保持平板的选择，并回一条 SetOptions 告知
                            s.sendFrame(
                                MsgType.SET_OPTIONS,
                                PayloadWriter(4)
                                    .u32(if (touchReturnEnabled) MsgType.OPTION_TOUCH_RETURN.toLong() else 0L)
                                    .toByteArray()
                            )
                        }
                        if (shown()) {
                            publishState(phase = LinkState.Phase.CONNECTED,
                                message = str(R.string.svc_handshake_done))
                        }
                    }

                    MsgType.STREAM_CONFIG -> {
                        handleStreamConfig(st, frame.payload, shown())
                        streaming = false
                    }

                    MsgType.VIDEO_PARAMS -> {
                        val r = PayloadReader(frame.payload)
                        st.videoBitrate = r.u32().toInt()
                        val cfgFps = r.u32().toInt()
                        val gop = r.u32().toInt()
                        st.videoGop = gop
                        Log.i(TAG, "VideoParams${st.tag}: bitrate=${st.videoBitrate} fps=$cfgFps gop=$gop")
                        if (shown()) publishState(phase = currentPhase())
                    }

                    MsgType.VIDEO_FRAME -> {
                        // Annex-B 访问单元整包送入解码器
                        //
                        // ⚠️ 必须送**这一路自己的**解码器（`st.decoder`），
                        //    不能走转发属性 `decoder` —— 那个指向"聚焦的那一路"。
                        //    两路画面送进同一个 MediaCodec 就是花屏 + SPS/PPS 互踩。
                        //
                        // ⚠️ 这里**不能**在解码器缺失时反复重建：
                        //    界面还没给这一路分配 Surface 时（或者刚被撤走），
                        //    每帧都重建一次 = 日志刷屏 + 画面全黑。
                        //    解码器由 [bindSessionSurface] 在拿到 Surface 时建。
                        st.decoder?.submitFrame(frame.payload)
                        streaming = true
                    }

                    MsgType.PING -> {
                        // ⚠️ 协议没约定 Ping 的 payload 长度（只写了 id:u32）。
                        //    payload 不足 4 字节时**绝不能抛** ——
                        //    PayloadReader.need() 抛的 IOException 会被下面的兜底
                        //    catch (e: Exception) 捕获 → 整个会话直接断开。
                        //    所以走 parsePingId（长度不够就回 id=0 的 Pong）。
                        if (frame.payload.size < 4) {
                            Log.w(
                                TAG,
                                "Ping 的 payload 只有 ${frame.payload.size} 字节（协议未约定长度），" +
                                        "回 id=0 的 Pong"
                            )
                        }
                        val id = parsePingId(frame.payload)
                        // 回显 id
                        s.sendFrame(MsgType.PONG, PayloadWriter(4).u32(id).toByteArray())
                    }

                    MsgType.BYE -> {
                        Log.i(TAG, "收到 Bye，关闭连接")
                        break
                    }

                    MsgType.SESSION_LIST -> {
                        val (current, list) = parseSessionList(frame.payload)
                        Log.i(TAG, "收到会话列表${st.tag}: current=$current ${list.joinToString { it.display() }}")
                        st.availableSessions = list
                        st.currentSessionId = current
                        if (shown()) {
                            mainHandler.post { listener?.onSessionsChanged(list) }
                        }
                    }

                    MsgType.DISPLAY_LIST -> {
                        // Windows 的显示器列表（主屏 / 副屏）——
                        // 平板端据此显示"投主屏还是副屏"的选择器
                        val list = parseDisplayList(frame.payload)
                        Log.i(TAG, "收到显示器列表${st.tag}: ${list.joinToString { it.display() }}")
                        st.availableDisplays = list
                        if (shown()) {
                            mainHandler.post { listener?.onDisplaysChanged(list) }
                        }
                    }

                    MsgType.STATUS -> {
                        // Windows 端告诉我当前能不能注入输入
                        // （RDP 会话断开时 Windows 会拒绝 SendInput）
                        val flags = if (frame.payload.size >= 4) {
                            PayloadReader(frame.payload).u32().toInt()
                        } else 0
                        val unavailable = (flags and MsgType.STATUS_INPUT_UNAVAILABLE) != 0
                        val noPicture = (flags and MsgType.STATUS_NO_PICTURE) != 0
                        val cadSent = (flags and MsgType.STATUS_CTRL_ALT_DEL) != 0
                        val cadFailed = (flags and MsgType.STATUS_CTRL_ALT_DEL_FAILED) != 0
                        val secure = (flags and MsgType.STATUS_SECURE_DESKTOP) != 0

                        if (unavailable != st.inputUnavailable) {
                            st.inputUnavailable = unavailable
                            Log.i(TAG, "Windows 端状态${st.tag}: 触摸回传${if (unavailable) "不可用" else "可用"}")
                        }
                        if (noPicture != st.noPictureState) {
                            st.noPictureState = noPicture
                            Log.i(TAG, "Windows 端状态${st.tag}: ${if (noPicture) "采集不到画面" else "采集正常"}")
                            if (shown()) publishState(phase = currentPhase())
                        }
                        if (cadSent || cadFailed) {
                            Log.i(TAG, "Windows 端${st.tag} " +
                                    if (cadFailed) "发送 Ctrl+Alt+Del 失败" else "已发送 Ctrl+Alt+Del")
                            st.cadEvent = System.currentTimeMillis()
                            st.cadFailedState = cadFailed
                            if (shown()) publishState(phase = currentPhase())
                        }
                        if (secure != st.secureDesktopState) {
                            st.secureDesktopState = secure
                            Log.i(TAG, "Windows 端状态${st.tag}: " +
                                    if (secure) "停在登录界面（安全桌面，输入注入会被系统拒绝）" else "正常桌面")
                            if (shown()) publishState(phase = currentPhase())
                        }
                    }

                    MsgType.FILE_BEGIN -> {
                        // 接收方：建一个 **.part 临时文件**边收边写（Windows -> 平板方向）
                        //
                        // ⚠️ 不直接写最终文件名：中途断线会在接收目录里留下半截文件，
                        //    用户看到的是一个打不开的坏文件。收完再 rename，原子且干净。
                        //
                        // ⚠️ 每路一套接收状态（在 [st] 里）—— 两路共用一个 .part 的话，
                        //    两台 Windows 同时发文件时 Chunk 会写进同一个文件。
                        val begin = parseFileBegin(frame.payload)
                        val fileName = begin?.name ?: ""
                        val totalSize = begin?.totalSize ?: 0L
                        val reqId = begin?.reqId ?: ""
                        synchronized(st.fileTransferLock) {
                            // 上一条没收完的（异常断开）先关掉
                            try { st.receivingFileOutput?.close() } catch (ignored: Exception) { }
                            // ⚠️ **还要把上一轮的 .part 删掉**。
                            //
                            // 以前只 close 了流、没删文件，`receivingFilePath` 随后
                            // 被新路径覆盖 → 旧 .part **永远不会被删**（连断线时的
                            // finally 清理都救不回来，它只删"当前"那个路径）。
                            //
                            // 后果：
                            //  · 丢数据：对端发 100MB 再发第二个 FileBegin（不发 End），
                            //    第一份数据彻底消失，而对端可能还以为在正常传输；
                            //  · 磁盘垃圾：这些 .recv-*.part 被列表逻辑**主动隐藏**
                            //    （FileBrowser / MainActivity 都过滤了它们），
                            //    用户在 App 里看不到也删不掉 → 反复触发即可无感占满存储。
                            st.receivingFilePath?.let { p -> try { File(p).delete() } catch (ignored: Exception) { } }

                            st.receivingFileName = fileName
                            st.receivingFileSize = totalSize
                            st.receivingFileBytes = 0
                            st.receivingReqId = reqId
                            val dir = getExternalFilesDir(null)
                            if (dir == null) {
                                Log.w(TAG, "没有可用接收目录，拒绝接收文件")
                                st.receivingFileOutput = null
                                st.receivingFilePath = null
                            } else {
                                val part = File(dir, ".recv-${System.nanoTime()}.part")
                                val out = FileOutputStream(part)
                                st.receivingFileOutput = out
                                st.receivingFilePath = part.absolutePath
                            }
                        }
                        Log.i(TAG, "收到文件传输${st.tag}: $fileName（${totalSize} 字节）")
                        st.fileTransferActive = true
                    }

                    MsgType.FILE_CHUNK -> {
                        // 接收方：追加写入
                        //
                        // ⚠️ 必须有**大小上限**：
                        //   以前 receivingFileSize（对端声明的总大小）只存不用，
                        //   落盘时既不校验累计字节、也不看剩余空间 ——
                        //   对端声明 1 字节然后发 100GB，就能把平板存储写满
                        //   （此时平板正在投屏，属于不可用状态）。
                        val out = synchronized(st.fileTransferLock) { st.receivingFileOutput }
                        if (out != null) {
                            val declared = synchronized(st.fileTransferLock) { st.receivingFileSize }
                            val received = synchronized(st.fileTransferLock) { st.receivingFileBytes }

                            val overDeclared = declared > 0 && received + frame.payload.size > declared
                            val overLimit = received + frame.payload.size > MAX_RECEIVE_BYTES
                            val noSpace = try {
                                val dir = getExternalFilesDir(null)
                                dir != null && dir.usableSpace < frame.payload.size + 16L * 1024 * 1024
                            } catch (ignored: Exception) { false }

                            if (overDeclared || overLimit || noSpace) {
                                val why = when {
                                    overDeclared -> "超出对端声明的大小（$declared 字节）"
                                    overLimit -> "超出单次传输上限（$MAX_RECEIVE_BYTES 字节）"
                                    else -> "接收目录剩余空间不足"
                                }
                                Log.w(TAG, "中止接收${st.tag}：$why")
                                synchronized(st.fileTransferLock) {
                                    try { st.receivingFileOutput?.close() } catch (ignored: Exception) { }
                                    st.receivingFilePath?.let { p -> try { File(p).delete() } catch (ignored: Exception) { } }
                                    st.receivingFileOutput = null
                                    st.receivingFilePath = null
                                    st.receivingFileBytes = 0
                                }
                                st.fileTransferActive = false
                            } else {
                                try {
                                    out.write(frame.payload)
                                    synchronized(st.fileTransferLock) { st.receivingFileBytes += frame.payload.size }
                                } catch (e: Exception) {
                                    // 磁盘满等 —— 别让后面拿残文件回 Ack
                                    Log.w(TAG, "写接收文件失败${st.tag}: ${e.message}")
                                    synchronized(st.fileTransferLock) {
                                        try { st.receivingFileOutput?.close() } catch (ignored: Exception) { }
                                        st.receivingFilePath?.let { p -> try { File(p).delete() } catch (ignored: Exception) { } }
                                        st.receivingFileOutput = null
                                        st.receivingFilePath = null
                                    }
                                }
                            }
                        }
                    }

                    MsgType.FILE_END -> {
                        // 接收方收尾：关流 -> 把 .part 改成最终名（重名加 (1)）-> 回 FileAck
                        val out = synchronized(st.fileTransferLock) { st.receivingFileOutput }
                        val partPath = synchronized(st.fileTransferLock) { st.receivingFilePath }
                        val name = synchronized(st.fileTransferLock) { st.receivingFileName }
                        val size = synchronized(st.fileTransferLock) { st.receivingFileBytes }
                        val reqId = synchronized(st.fileTransferLock) { st.receivingReqId }
                        synchronized(st.fileTransferLock) {
                            st.receivingFileOutput = null
                            st.receivingFileName = null
                            st.receivingFilePath = null
                            st.receivingFileBytes = 0
                            st.receivingReqId = ""
                        }
                        if (out != null && partPath != null && name != null) {
                            try { out.flush(); out.close() } catch (e: Exception) { Log.w(TAG, "关接收文件输出流失败", e) }

                            val dir = getExternalFilesDir(null)
                            val finalFile = uniqueReceiveTarget(dir, name)
                            var savedPath: String? = null
                            if (finalFile != null) {
                                try {
                                    if (!File(partPath).renameTo(finalFile)) {
                                        // 极少数情况 rename 失败（跨卷/被占用）→ 退回复制
                                        File(partPath).copyTo(finalFile, overwrite = true)
                                        try { File(partPath).delete() } catch (ignored: Exception) { }
                                    }
                                    savedPath = finalFile.absolutePath
                                } catch (e: Exception) {
                                    Log.w(TAG, "接收文件改名失败: ${e.message}")
                                }
                            }
                            if (savedPath == null) {
                                // 改名失败就退回「就在 .part 位置」—— 至少数据还在
                                savedPath = partPath
                            }

                            // 回 FileAck：告诉 Windows 端「我已经把文件写到这个路径了」
                            // reqId 原样带回去（PC 端靠它配对「这个文件是我请求的」）
                            s.sendFrame(MsgType.FILE_ACK, buildFileAck(savedPath, reqId))
                            st.fileTransferActive = false
                            Log.i(TAG, "文件已保存到本地${st.tag}: $savedPath（${size} 字节）")
                            mainHandler.post { listener?.onFileReceived(name, size, savedPath) }
                        }
                    }

                    MsgType.FILE_ACK -> {
                        // 我们是发起方（平板 -> PC）：Windows 确认收到并保存了
                        val ack = parseFileAck(frame.payload)
                        val savedPath = ack?.savedPath ?: ""
                        Log.i(TAG, "Windows 已保存文件${st.tag}: $savedPath")
                        mainHandler.post {
                            st.pendingSentFileName?.let { n -> listener?.onFileSent(n, savedPath) }
                            st.pendingSentFileName = null
                        }
                        st.fileTransferActive = false
                    }

                    MsgType.FILE_LIST_REQ -> {
                        // PC 端要看平板上的文件：列目录。SAF 查询可能很慢，
                        // 放到后台线程做完再回（别把接收循环卡住 —— 视频流还在往里灌）。
                        val req = parseBrowseRequest(frame.payload)
                        if (req != null) {
                            val s2 = s
                            Thread {
                                val browser = FileBrowser(this)
                                val roots = if (browser.splitPath(req.relPath)?.isEmpty() == true)
                                    browser.roots() else emptyList()
                                val entries = browser.list(req.relPath) ?: emptyList()
                                val payloadOut = buildFileListResp(
                                    req.reqId,
                                    req.relPath,
                                    roots.map { BrowseRoot(it.id, it.name) },
                                    entries.map { BrowseEntry(it.name, it.size, it.isDir, it.mtime) }
                                )
                                s2.sendFrameBlocking(MsgType.FILE_LIST_RESP, payloadOut)
                            }.apply { isDaemon = true }.start()
                        }
                    }

                    MsgType.FILE_GET_REQ -> {
                        // PC 端要下载某个文件：平板作为发起方回传，FileBegin 里带回 reqId。
                        val req = parseBrowseRequest(frame.payload)
                        if (req != null) {
                            val s2 = s
                            Thread {
                                val opened = FileBrowser(this).open(req.relPath)
                                if (opened == null) {
                                    Log.w(TAG, "PC 请求的文件打不开: ${req.relPath}")
                                } else {
                                    streamToWindows(s2, opened.name, opened.stream,
                                                    opened.size, req.reqId)
                                }
                            }.apply { isDaemon = true }.start()
                        }
                    }

                    MsgType.FILE_LIST_RESP -> {
                        // **电脑回给我们的目录列表**（平板浏览电脑文件）。
                        //
                        // 以前只发不收：这条消息以前只有平板 → 电脑的方向有意义
                        //（电脑问平板要列表）。现在平板也能看电脑的文件，所以要读回包。
                        val resp = com.screenlink.android.protocol.parseFileListResp(frame.payload)
                        if (resp == null) {
                            Log.w(TAG, "电脑回的目录列表解析失败（格式不对）")
                        } else {
                            Log.i(TAG, "电脑目录 ${resp.relPath}: ${resp.entries.size} 项")
                            mainHandler.post {
                                listener?.onPcList(resp.reqId, resp.relPath, resp.roots, resp.entries)
                            }
                        }
                    }

                    else -> {
                        Log.w(TAG, "忽略未知消息类型: ${MsgType.name(frame.type)}")
                    }
                }
            }
        } catch (e: SocketTimeoutException) {
            Log.w(TAG, "接收超时${st.tag}，断开连接")
            if (shown()) publishState(phase = currentPhase(), message = str(R.string.svc_timeout))
        } catch (e: IOException) {
            Log.i(TAG, "连接断开${st.tag}: ${e.message}")
        } catch (e: Exception) {
            Log.e(TAG, "会话异常${st.tag}", e)
        } finally {
            // 会话不管走哪种结束（正常 break / catch / 异常）都清掉这一路的
            // 文件传输状态。传到一半断线时，那个 .part 是残文件 —— 一并删掉，
            // 别让它留在接收目录里（列表逻辑会隐藏它，用户看不到也删不掉）。
            st.clearTransferOnDisconnect()
            s.close()
            // 加锁移除：手动连接线程可能刚好占上了新会话，不能把它误清掉
            val stillShown = synchronized(sessionLock) {
                links.remove(s)
                // 这一路占着的格子要释放出来（否则新来的连接会抢到同一个格子）
                sessionSurfaces.remove(st.id)
                if (session === s) {
                    // 聚焦的那一路断了 → 有别的路就顶上（界面不至于突然全黑）
                    session = links.firstOrNull()
                    true
                } else false
            }
            // 断开后解码器重置，等待下一次握手带来的 SPS/PPS
            st.decoder?.reset()
            st.decoder?.stop()
            st.decoder = null
            if (stillShown) {
                // 顶上来的那一路要拿到 Surface 并开始解码
                session?.let { ensureDecoder(it) }
                publishState(phase = currentPhase(), message = waitingMessage())
            }
        }
    }

    /**
     * 确保 [ls] 有一个可用的解码器（没有就建一个）。
     *
     * ⚠️ **没有 Surface 就不建解码器**。
     *
     * 原因（2026-12-11 实测踩到）：
     * 建了没地方渲染的解码器 = 每收到一帧就白跑一次解码，
     * 而且 `Cmd.SetConfig` 会因为"分辨率从 0 变成 1920"而反复
     * "重建解码器" —— 日志里每秒刷几百条，画面全黑。
     *
     * 所以解码器的生命周期**跟着 Surface 走**：
     * 界面把 Surface 绑过来（[bindSessionSurface]）时才建，
     * Surface 被撤走时才停。
     */
    private fun ensureDecoder(ls: LinkSession) {
        val st = ls.state
        if (st.decoder != null) {
            attachDecoderSurface(ls)
            return
        }
        // 没有 Surface = 没有地方显示 → 不建解码器
        val surf = synchronized(sessionLock) { sessionSurfaces[st.id] }
        if (surf == null || !surf.isValid) return
        try {
            val d = H264Decoder(DecoderListener(ls), tag = st.tag)
            st.decoder = d
            d.start()
            // 已经有声道参数了（重连/顶上来的情况），补一次配置
            if (st.streamWidth > 0 && st.streamHeight > 0) {
                d.updateConfig(st.streamWidth, st.streamHeight, 30)
            }
            st.surface = surf
            st.displayed = true
            d.setSurface(surf)
            Log.i(TAG, "已为链路${st.tag}创建解码器")
        } catch (e: Exception) {
            Log.e(TAG, "创建解码器失败${st.tag}", e)
            st.decoder = null
        }
    }

    /**
     * 把 [ls] 自己那一块 Surface 挂到它的解码器上。
     *
     * ⚠️ 每路一块 Surface，互不干扰（四宫格的前提）。
     *    没有 Surface 的那一路就摘掉（`setSurface(null)` 会释放解码器核心，
     *    等有 Surface 了再重建 —— 反正没地方显示）。
     */
    private fun attachDecoderSurface(ls: LinkSession) {
        val st = ls.state
        val surf = synchronized(sessionLock) { sessionSurfaces[st.id] }
        // ⚠️ Surface 已经失效（SurfaceView 被销毁）就别再挂上去了 ——
        //    setOutputSurface 会抛 "The surface has been released"。
        val usable = if (surf != null && surf.isValid) surf else null
        st.surface = usable
        st.displayed = usable != null
        st.decoder?.setSurface(usable)
    }

    /**
     * 把某一路绑定到一块 Surface 上（并按需建解码器）。
     *
     * 这是**唯一**该建解码器的地方 —— 界面每次重新分配 Surface 都走这里。
     *
     * ⚠️ 必须检查 [Surface.isValid]：SurfaceView 被隐藏/销毁后，
     *    `holder.surface` 仍然返回那个对象，但原生 Surface 已经释放了。
     *    拿它去 `setOutputSurface` 会抛
     *    `IllegalArgumentException: The surface has been released`。
     */
    private fun bindSessionSurface(sessionId: Int, surf: Surface) {
        if (!surf.isValid) {
            Log.w(TAG, "忽略失效的 Surface（会话 $sessionId）")
            return
        }
        val ls = findLink(sessionId) ?: return
        synchronized(sessionLock) { sessionSurfaces[sessionId] = surf }
        ls.state.surface = surf
        ls.state.displayed = true
        ensureDecoder(ls)
        ls.state.decoder?.setSurface(surf)
    }

    /** 分配一个会话序号（1..[maxLinks]，复用已断开的编号）。 */
    private fun nextSessionId(): Int {
        val used = links.map { it.state.id }.toSet()
        for (i in 1..maxLinks) if (i !in used) return i
        return links.size + 1
    }

    /**
     * 接收目录里给 [name] 找一个不冲突的落点（重名时加 ` (1)`、` (2)`…）。
     *
     * 别直接覆盖：用户可能在接收目录里放了同名文件（或上次收到的同名文件），
     * 悄悄覆盖等于无声丢数据。具体命名规则见 [com.screenlink.android.ui.UniqueName]。
     */
    private fun uniqueReceiveTarget(dir: File?, name: String): File? {
        if (dir == null) return null
        // ⚠️ 必须净化（对端给的名字不可信）：
        //   ".."  → File(name).name 挡不住 → 写进接收目录的**上一层**
        //   含换行 → **日志伪造** + UI 文本伪造
        //   超长名 → 落盘抛异常 → 文件永远停在 .part
        // 两端规则必须一致（Windows 端是 SafeFileName.cs）。
        val safe = SafeFileName.sanitize(name)
        val picked = com.screenlink.android.ui.UniqueName.pick(safe) { n ->
            File(dir, n).exists()
        }
        return File(dir, picked)
    }

    private fun handleStreamConfig(st: TabletSession, payload: ByteArray, isShown: Boolean) {
        try {
            val r = PayloadReader(payload)
            val width = r.u32().toInt()
            val height = r.u32().toInt()
            val fps = r.u32().toInt()
            val sourceKind = r.u8()
            val originX = r.i32()
            val originY = r.i32()
            st.regionW = r.u32().toInt()
            st.regionH = r.u32().toInt()
            val titleLen = r.u16()
            val title = r.utf8(titleLen)

            Log.i(
                TAG,
                "StreamConfig${st.tag}: ${width}x$height@$fps sourceKind=$sourceKind " +
                        "origin=($originX,$originY) region=${st.regionW}x${st.regionH} title=$title"
            )

            st.streamWidth = width
            st.streamHeight = height
            st.sourceTitle = title

            // displayIndex 在 payload **末尾**（title 之后）。
            // 老版本 Windows 没这段 → remaining 不足，保持原值即可。
            if (r.remaining >= 4) {
                val reported = r.i32()
                if (reported != st.selectedDisplayIndex) {
                    Log.i(TAG, "StreamConfig 纠正当前显示器${st.tag}: ${st.selectedDisplayIndex} -> $reported")
                    st.selectedDisplayIndex = reported
                    // 界面上的勾选也要跟着变（不然显示的和实际投的对不上）
                    if (isShown) mainHandler.post { listener?.onDisplaySelectionChanged(reported) }
                }
            }

            // 通知解码器：分辨率变化时重建 MediaCodec
            st.decoder?.updateConfig(width, height, if (fps > 0) fps else 30)
            if (isShown) publishState(phase = currentPhase())
        } catch (e: Exception) {
            Log.e(TAG, "解析 StreamConfig 失败", e)
        }
    }

    // ------------------------------------------------------------------
    // 统计（每 1 秒发一次 Stats，并刷新界面状态）
    // ------------------------------------------------------------------

    private fun startStatsTimer() {
        // ⚠️ 统计线程的生命周期跟"服务"走，不能跟 serverRunning 绑 ——
        // 用户点「断开」会把 serverRunning 置 false，统计线程就退出了，
        // 之后点「恢复等待」也没人重启它，界面上的帧率/延迟就永远不刷新。
        statsRunning = true
        val timer = Thread(Runnable {
            while (statsRunning) {
                try {
                    Thread.sleep(1000)
                } catch (e: InterruptedException) {
                    Thread.currentThread().interrupt()
                    break
                }
                try {
                    // ⚠️ 每一路**各自算 fps / 各自上报 Stats** ——
                    //    Windows 端靠 Stats 里的 pendingFrames 判断"平板是不是吃不下"，
                    //    用别的路的数字会让它误判（一路卡 → 另一路被降码率）。
                    val snapshot = synchronized(sessionLock) { links.toList() }
                    for (ls in snapshot) {
                        val d = ls.state.decoder ?: continue
                        val st = ls.state
                        val total = d.decodedFrames.get()
                        st.fpsEstimate = (total - st.lastStatFrames).toInt().coerceAtLeast(0)
                        st.lastStatFrames = total

                        if (ls.helloAckSent) {
                            // fps, decodeMs, pendingFrames
                            //
                            // pendingFrames = 已经喂给解码器但还没输出的帧数（= 在途帧数）。
                            // Windows 端靠它判断我们是不是发太快了，
                            // 用它比用"延迟毫秒数"可靠得多 —— 后者在解码器空闲时是陈旧值，
                            // 会让两端互相等待。
                            val payload = PayloadWriter(12)
                                .u32(st.fpsEstimate.toLong())
                                .f32(d.lastDecodeMs)
                                .u32(d.pendingFrames.toLong())
                                .toByteArray()
                            ls.sendFrame(MsgType.STATS, payload)
                        }
                    }
                    publishState(phase = currentPhase())
                } catch (e: Exception) {
                    Log.w(TAG, "发送 Stats 失败", e)
                }
            }
        }, "screenlink-stats")
        timer.isDaemon = true
        timer.start()
    }

    // ------------------------------------------------------------------
    // 内部工具
    // ------------------------------------------------------------------

    private fun currentPhase(): LinkState.Phase {
        val s = session
        return when {
            s == null -> LinkState.Phase.LISTENING
            s.helloAckSent -> LinkState.Phase.STREAMING
            else -> LinkState.Phase.CONNECTED
        }
    }

    private fun currentMessage(): String {
        val s = session
        return when {
            s == null -> waitingMessage()
            s.helloAckSent -> str(R.string.phase_streaming)
            else -> str(R.string.svc_connected_wait_hello)
        }
    }

    @Volatile
    private var lastState: LinkState? = null

    /**
     * 上一条状态的消息是不是**显式**传进来的（不是 `currentMessage()` 按阶段派生的）。
     *
     * 切换语言时要靠它决定能不能重发：按阶段派生的消息可以重新按新语言生成，
     * 显式消息（连接失败、编解码器错误之类）已经在旧语言下拼好了，重发只会丢掉详情。
     */
    @Volatile
    private var lastMessageExplicit = false

    private fun publishState(
        phase: LinkState.Phase,
        message: String? = null,
        remote: String? = null,
        width: Int? = null,
        height: Int? = null
    ) {
        lastMessageExplicit = message != null
        val d = decoder
        val state = LinkState(
            phase = phase,
            deviceName = deviceName,
            remote = remote ?: remoteAddress,
            width = width ?: streamWidth,
            height = height ?: streamHeight,
            fps = fpsEstimate,
            latencyMs = d?.lastDecodeMs ?: 0f,
            decodeMs = d?.lastDecodeMs ?: 0f,
            bitrate = videoBitrate,
            gopSeconds = videoGop,
            title = sourceTitle,
            message = message ?: currentMessage(),
            inputUnavailable = inputUnavailable,
            noPicture = noPictureState,
            secureDesktop = secureDesktopState,
            upscale = currentUpscale()
        )
        lastState = state
        mainHandler.post { listener?.onLinkState(state) }
    }

    /**
     * 视频被放大的倍数。
     *
     * 源分辨率小于屏幕时（比如 1280×720 的桌面投到 3048 宽的平板），
     * 画面会被拉伸放大而发虚 —— 这个倍数就是清晰度的直接指标。
     */
    private fun currentUpscale(): Float {
        val w = streamWidth
        val h = streamHeight
        if (w <= 0 || h <= 0) return 1f
        val dm = resources.displayMetrics
        val screenW = dm.widthPixels
        val screenH = dm.heightPixels
        if (screenW <= 0 || screenH <= 0) return 1f
        val scale = maxOf(screenW.toFloat() / w, screenH.toFloat() / h)
        return if (scale > 0f) scale else 1f
    }

    /**
     * 平板的名字（Windows 端会显示它，方便确认连的是哪台）。
     *
     * 优先级：
     * 1. 系统里的**设备名称**（设置 → 关于本机 → 设备名称）——
     *    用户自己起的名，最有意义（"工位机平板"、"会议室平板"…）
     * 2. 出厂商品名（ro.product.marketname），如 "Xiaomi Pad 6S Pro 12.4"
     * 3. Build.MODEL + 厂商，如 "24018RPACC Xiaomi"
     *
     * ⚠️ 别只用 Build.MODEL —— 小米上它是型号代码（"24018RPACC"），
     *    用户根本认不出来。
     */
    private fun buildDeviceName(): String {
        // 1. 用户设置的设备名称
        try {
            val userName = android.provider.Settings.Global.getString(
                contentResolver, android.provider.Settings.Global.DEVICE_NAME
            )
            if (!userName.isNullOrBlank() && !userName.equals("null", ignoreCase = true)) {
                return userName.trim()
            }
        } catch (e: Exception) { /* 取不到就往下走 */ }

        // 2. 出厂商品名
        try {
            val market = runCatching {
                ProcessBuilder("getprop", "ro.product.marketname").redirectErrorStream(true).start()
                    .inputStream.bufferedReader().readText().trim()
            }.getOrDefault("")
            if (market.isNotEmpty() && !market.equals("null", ignoreCase = true)) return market
        } catch (e: Exception) { /* 取不到就往下走 */ }

        // 3. 型号 + 厂商
        val model = Build.MODEL ?: "Android"
        val manufacturer = Build.MANUFACTURER
        return if (!manufacturer.isNullOrEmpty() && !model.startsWith(manufacturer, ignoreCase = true)) {
            "$model $manufacturer"
        } else {
            model
        }
    }

    private fun sleepQuietly(ms: Long) {
        try {
            Thread.sleep(ms)
        } catch (e: InterruptedException) {
            Thread.currentThread().interrupt()
        }
    }

    private fun startForegroundCompat() {
        val notification = buildNotification()
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                // Android 10+ 需要显式指定前台服务类型（dataSync）
                startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
            } else {
                startForeground(NOTIFICATION_ID, notification)
            }
        } catch (e: Exception) {
            Log.e(TAG, "startForeground 失败", e)
        }
    }

    /**
     * 按当前语言重发一次前台通知（设置面板里切换语言后由 Activity 调用）。
     *
     * `createNotificationChannel` 对**已存在**的渠道并不是空操作 —— 渠道名/描述会被更新
     * （实测：中文下建的渠道，切到 English 后 `mName` 变成 `Casting service`）。
     * 只有用户手动改过的项（重要程度、声音等）才锁住。
     *
     * 顺手把**状态**也重发一次：状态消息（底部第二行）是按语言生成的，
     * 不重发的话界面要等下一次状态更新才跟上（监听状态下可能要等很久）。
     */
    fun refreshNotification() {
        Log.i(TAG, "按当前语言刷新前台通知")
        startForegroundCompat()
        // ⚠️ 只在上一条消息是「按阶段派生」时重发 —— 显式传进来的消息（错误详情之类）
        //    已经在旧语言下生成，重发会被阶段消息覆盖、丢掉详情。
        if (!lastMessageExplicit) publishState(phase = currentPhase())
    }

    private fun buildNotification(): Notification {
        val manager = getSystemService(NotificationManager::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                str(R.string.notif_channel_name),
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = str(R.string.notif_channel_desc)
                setShowBadge(false)
            }
            manager.createNotificationChannel(channel)
        }
        val pendingIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        // 通知栏里的「退出」按钮 —— 不用打开 App 就能彻底关掉。
        val exitIntent = PendingIntent.getService(
            this,
            1,
            Intent(this, ScreenLinkService::class.java).setAction(ACTION_EXIT),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val builder = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            Notification.Builder(this, CHANNEL_ID)
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this)
        }
        builder.setContentTitle(str(R.string.notif_title))
            .setContentText(str(R.string.notif_text))
            .setSmallIcon(R.drawable.ic_notification)
            .setContentIntent(pendingIntent)
            .setOngoing(true)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.KITKAT_WATCH) {
            builder.addAction(
                Notification.Action.Builder(
                    null as android.graphics.drawable.Icon?,
                    str(R.string.notif_action_exit),
                    exitIntent
                ).build()
            )
        }

        return builder.build()
    }

    // ------------------------------------------------------------------
    // 连接对象
    // ------------------------------------------------------------------

    /**
     * 一条 TCP 连接：负责写线程与发送队列，外加**这条链路自己的状态**
     * （[state]）。
     *
     * 状态挂在连接对象上而不是单独存一份映射，好处是"连接没了状态也一起没了"
     * —— 不会有孤儿状态留在列表里被界面读到。
     */
    private inner class LinkSession(
        val socket: Socket,
        /** 这一路的状态容器（解码器、分辨率、显示器列表、文件传输…都在里面）。 */
        val state: TabletSession,
    ) {
        private val outQ = LinkedBlockingQueue<ByteArray>(256)

        /** 是否已经回过 HelloAck（协议：之后才允许发送 Input）。 */
        @Volatile
        var helloAckSent = false

        @Volatile
        private var closed = false

        private val writerThread = Thread({
            try {
                val out = socket.getOutputStream()
                while (!closed) {
                    val msg = outQ.poll(200, TimeUnit.MILLISECONDS) ?: continue
                    out.write(msg)
                    out.flush()
                }
            } catch (e: Exception) {
                Log.i(TAG, "写线程结束: ${e.message}")
            }
        }, "screenlink-writer").apply {
            isDaemon = true
            start()
        }

        fun sendFrame(type: Int, payload: ByteArray) {
            if (closed) return
            val frame = buildFrame(type, payload)
            if (!outQ.offer(frame)) {
                // 队列满：丢弃最旧的一条，保证最新的状态能发出去
                outQ.poll()
                outQ.offer(frame)
            }
        }

        /**
         * 阻塞式发送：队列满就等（最多 [timeoutMs]），**绝不丢帧**。
         *
         * 文件传输必须用它 —— [sendFrame] 在队列满时会把最旧的丢掉，
         * 视频掉一帧只是闪一下，文件掉一块就是坏文件（而且对方还回"收到"）。
         */
        fun sendFrameBlocking(type: Int, payload: ByteArray, timeoutMs: Long = 10_000): Boolean {
            if (closed) return false
            val frame = buildFrame(type, payload)
            return try {
                outQ.offer(frame, timeoutMs, TimeUnit.MILLISECONDS)
            } catch (e: InterruptedException) {
                false
            }
        }

        /** Ready(0x11): version + nameLen + name + screenW + screenH */
        fun sendReady(name: String) {
            // 报告平板的原生分辨率，Windows 端据此把视频调到 1:1 像素，避免拉伸发虚
            val metrics = this@ScreenLinkService.resources.displayMetrics
            val payload = PayloadWriter(32)
                .u32(PROTOCOL_VERSION.toLong())
                .utf8(name)
                .u32(metrics.widthPixels.toLong())
                .u32(metrics.heightPixels.toLong())
                .toByteArray()
            sendFrame(MsgType.READY, payload)
        }

        fun close() {
            closed = true
            try {
                writerThread.interrupt()
            } catch (ignored: Exception) {
            }
            try {
                socket.close()
            } catch (ignored: Exception) {
            }
            outQ.clear()
        }
    }

    // ------------------------------------------------------------------
    // 解码器回调
    // ------------------------------------------------------------------

    private inner class DecoderListener(private val ls: LinkSession) : H264Decoder.Listener {
        private val st: TabletSession get() = ls.state

        /** 这条链路是不是界面正在显示的那一路。 */
        private fun shown(): Boolean = session === ls

        override fun onDecoderCreated(width: Int, height: Int) {
            Log.i(TAG, "解码器就绪${st.tag} ${width}x$height")
            if (st.streamWidth == 0) {
                st.streamWidth = width
                st.streamHeight = height
            }
            if (shown()) publishState(phase = currentPhase())
        }

        override fun onOutputFormatChanged(width: Int, height: Int) {
            // 以解码器实际输出尺寸为准（画面就是这样显示的）
            if (width > 0 && height > 0) {
                st.streamWidth = width
                st.streamHeight = height
            }
            if (shown()) publishState(phase = currentPhase())
        }

        override fun onDecodedFrame(totalFrames: Long, latencyMs: Float) {
            // 实时刷新延迟显示（每秒最多更新若干次，由 publishState 节流）
            if (shown()) lastState = lastState?.copy(latencyMs = latencyMs, decodeMs = latencyMs)
        }

        override fun onDecoderError(detail: String) {
            Log.e(TAG, "解码器错误${st.tag}: $detail")
            if (shown()) {
                publishState(phase = currentPhase(), message = str(R.string.svc_decoder_error, detail))
            }
        }

        /** 创建解码器失败（[detail] 是原始异常文本，语言无关）。 */
        override fun onDecoderCreateFailed(detail: String) {
            Log.e(TAG, "创建解码器失败${st.tag}: $detail")
            if (shown()) {
                publishState(phase = currentPhase(),
                    message = str(R.string.svc_decoder_create_failed, detail))
            }
        }

        /**
         * 解码线程卡死。
         *
         * 卡死的解码线程没法自己恢复（它正阻塞在 `releaseOutputBuffer` 里），
         * 而且它还占着 MediaCodec —— 从别的线程去 release 它会崩。
         *
         * 所以只能*整个重建**：换一个新的解码器实例，
         * 把 Surface 交给它，等 Windows 端下一个 IDR 到来就能恢复画面。
         */
        override fun onDecoderStalled(idleMs: Long) {
            Log.e(TAG, "解码器卡死${st.tag}: ${idleMs}ms 无进展，开始重建")
            if (shown()) {
                publishState(phase = currentPhase(), message = str(R.string.svc_decoder_stalled, idleMs))
            }
            rebuildDecoder(ls)
        }
    }

    /**
     * 重建某一链路的解码器（解码线程卡死时的兜底）。
     *
     * ⚠️ 必须**只**重建 [ls] 自己的解码器。以前是全局一个解码器，
     *    多实例后重建错了对象会把别的路的画面搞黑。
     *
     * 旧解码器如果正阻塞在 `releaseOutputBuffer` 里，`stop()` 是等不出来的
     * （join 超时），但它是个守护线程，泄漏掉也比整个 App 卡死强。
     */
    private fun rebuildDecoder(ls: LinkSession) {
        val st = ls.state
        val old = st.decoder
        val surf = st.surface
        try {
            old?.stop()
        } catch (e: Exception) {
            Log.w(TAG, "停止旧解码器异常${st.tag}", e)
        }
        try {
            val fresh = H264Decoder(DecoderListener(ls), tag = st.tag)
            st.decoder = fresh
            fresh.start()
            // 已有的码流参数补一次，否则新解码器要等下一个 StreamConfig 才知道尺寸
            if (st.streamWidth > 0 && st.streamHeight > 0) {
                fresh.updateConfig(st.streamWidth, st.streamHeight, 30)
            }
            fresh.setSurface(surf)
        } catch (e: Exception) {
            Log.e(TAG, "重建解码器失败${st.tag}", e)
            if (session === ls) {
                publishState(
                    phase = currentPhase(),
                    message = str(R.string.svc_decoder_rebuild_failed, e.message ?: "")
                )
            }
        }
    }

    companion object {
        private const val TAG = "ScreenLinkService"

        /** 协议约定的服务端端口 */
        const val PORT = 5000

        /**
         * 局域网自动发现的 UDP 端口（Windows 广播探测，平板回应）。
         *
         * 必须和 Windows 端 ScreenLink.Windows.Core 里
         * ServiceOptions.DiscoveryPort 的默认值一致。
         */
        const val DISCOVERY_PORT = 5001

        /** accept 后 20 秒内没收到 Hello 就断开 */
        private const val HELLO_TIMEOUT_MS = 20_000

        /** 手动连接 Windows 的超时（局域网内 5 秒足够）。 */
        private const val CONNECT_TIMEOUT_MS = 5_000

        /**
         * 视频流阶段多久没收到数据算异常。
         *
         * 原来是 5 秒 —— 太短了：Windows 端在"采集目标没有画面"时
         * 连一帧都发不出来（只能靠 2 秒一次的心跳保活），
         * 5 秒就会超时断开，变成连上→断开→重连的死循环。
         *
         * 心跳是 2 秒一次，这里给 15 秒余量足够宽裕，
         * 又不会让真正掉线的连接挂太久。
         */
        private const val STREAM_TIMEOUT_MS = 15_000

        /** 文件传输单块大小（与 Windows 端 FileChunkSize 一致：256KB）。 */
        private const val FILE_TRANSFER_CHUNK_SIZE = 256 * 1024

        /**
         * 等对端 FileAck 的超时。
         *
         * 发完 FileEnd 后对端要写盘再回 Ack，大文件在慢存储上可能要几秒；
         * 但一直不回就说明链路断了/对端是老版本，不能让 `fileTransferActive`
         * 永远停在 true —— 那样文件面板会一直提示「传输中」，再也发不出东西。
         */
        private const val FILE_ACK_TIMEOUT_MS = 120_000L

        /**
         * 单次接收的大小上限（字节）。
         *
         * ⚠️ 以前接收端**完全不限制**大小：对端声明 1 字节然后一直发，
         * 平板的存储会被写满（此时正在投屏，系统开始杀进程 → 不可用状态）。
         * 4GB 足够传任何视频/文档了。
         */
        private const val MAX_RECEIVE_BYTES = 4L * 1024 * 1024 * 1024

        private const val CHANNEL_ID = "screenlink_service"

        /** 存设置用的 SharedPreferences 名（与 MainActivity 共用）。 */
        const val PREFS = "screenlink"

        /** 「连接方式」是否网络模式的键（false = USB，默认）。 */
        const val KEY_NETWORK_MODE = "network_mode"

        /** 通知栏「退出」按钮用的 action。 */
        private const val ACTION_EXIT = "com.screenlink.android.action.EXIT"
        private const val NOTIFICATION_ID = 0x5C1EE

        /** 网络模式下手持锁时的 MulticastLock 标签。 */
        private const val MULTICAST_LOCK_TAG = "screenlink-discovery"

        /**
         * 同时最多连几台电脑。
         *
         * 4 = 四宫格的格数（1 台平板同时看 4 台 Windows）。
         *
         * ⚠️ WiFi 带宽是真瓶颈：每路 6 Mbps，4 路 24 Mbps 在拥塞的 2.4G 上会抖。
         *    界面上的四宫格是"每格降码率"（M4 的 Thumbnail 选项）才能真正用起来；
         *    现在是全速推，USB 模式没问题，WiFi 模式下 4 路可能卡。
         */
        private const val maxLinks = 4
    }
}
