package com.screenlink.android.codec

import android.media.MediaCodec
import android.media.MediaCodecList
import android.media.MediaFormat
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer
import java.util.ArrayDeque
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

/**
 * H.264 (Annex-B) 硬解码器封装。
 *
 * 设计要点：
 * 1. 所有 MediaCodec 调用都在独立的解码线程里完成（MediaCodec 非线程安全）；
 *    外部（socket 读线程 / UI 线程）通过命令队列投递状态变更。
 * 2. 码流以 Annex-B 访问单元整包送入解码器（不要转成 AVCC 长度前缀格式）。
 * 3. csd-0 = SPS（带 4 字节起始码），csd-1 = PPS（带 4 字节起始码），
 *    从码流里扫描 NAL type 7 / 8 得到。
 * 4. 分辨率变化时（StreamConfig 与当前不一致）释放并重建 MediaCodec，
 *    等待新的 SPS/PPS 到达后再创建（协议保证每个 IDR 前都带 SPS+PPS）。
 * 5. 输出通过 releaseOutputBuffer(index, true) 直接渲染到 Surface。
 */
class H264Decoder(
    private val listener: Listener,
    /** 日志标签（哪一路），多实例时用来分辨 [#1] / [#2]。 */
    private val tag: String = "",
) {

    interface Listener {
        /** 解码器创建成功（已拿到 SPS/PPS 与尺寸） */
        fun onDecoderCreated(width: Int, height: Int)

        /** 解码器实际输出格式变化（以解码器为准，可能与 StreamConfig 略有出入） */
        fun onOutputFormatChanged(width: Int, height: Int)

        /** 解码出一帧（totalFrames 为累计帧数，latencyMs 为本帧从入队到输出的延迟） */
        fun onDecodedFrame(totalFrames: Long, latencyMs: Float)

        /** 解码器异常（detail 是原始异常文本，语言无关） */
        fun onDecoderError(detail: String)

        /** 创建解码器失败（detail 是原始异常文本，语言无关） */
        fun onDecoderCreateFailed(detail: String)

        /**
         * 解码线程卡死（长时间没有任何进展）。
         *
         * 典型原因：Surface 的 BufferQueue 满了，`releaseOutputBuffer(index, true)`
         * 一直阻塞（平板息屏 / 应用退到后台时 SurfaceView 停止消费）。
         *
         * @param idleMs 解码线程多久没有进展（毫秒）
         */
        fun onDecoderStalled(idleMs: Long)
    }

    /** 控制命令 */
    private sealed class Cmd {
        data class SetSurface(val surface: Surface?) : Cmd()
        data class SetConfig(val width: Int, val height: Int, val fps: Int) : Cmd()
        data class SetCps(val csd0: ByteArray?, val csd1: ByteArray?) : Cmd()
        object Reset : Cmd()
        object Stop : Cmd()
    }

    private val cmdQ = LinkedBlockingQueue<Cmd>(64)
    private val frameQ = LinkedBlockingQueue<ByteArray>(4)

    private var thread: Thread? = null
    @Volatile private var running = false

    // ---- 以下字段仅在解码线程内访问 ----
    private var codec: MediaCodec? = null
    private var surface: Surface? = null
    private var cfgWidth = 0
    private var cfgHeight = 0
    private var cfgFps = 30
    private var csd0: ByteArray? = null      // 带 4 字节起始码的 SPS
    private var csd1: ByteArray? = null      // 带 4 字节起始码的 PPS
    private var activeCsd0: ByteArray? = null // 当前 codec 使用的 CSD（用于判断是否需要重建）
    private var activeCsd1: ByteArray? = null
    private var outWidth = 0
    private var outHeight = 0
    private val bufferInfo = MediaCodec.BufferInfo()

    /** 帧时间戳队列：保留最近若干帧的入队时刻（诊断用）。 */
    private val tsQueue = ArrayDeque<Long>()

    /** 累计解码帧数 */
    val decodedFrames = AtomicLong(0)

    /** 累计喂给解码器的帧数 */
    val submittedFrames = AtomicLong(0)

    /**
     * 在途帧数：已经喂给解码器、但还没输出显示的帧数。
     *
     * 这是最可靠的"发送端是不是太快"的信号：
     * Windows 端看它来决定要不要放慢（pending 多了就慢一点）。
     * 比用延迟毫秒数可靠 —— 后者在解码器空闲时会一直是陈旧值。
     */
    @Volatile var pendingFrames: Int = 0
        private set

    /**
     * 在途帧计数（喂进去 +1，输出 -1）。
     *
     * ⚠️ 以前 pendingFrames 是用"时间戳队列的长度"算的，但那个队列被限制成最多 16 个元素：
     *   - 在途真的超过 16 帧时读数被**卡在 16**，Windows 端以为严重积压 → 一直放慢；
     *   - 解码器重建时队列被清空，读数瞬间归零 → Windows 端以为你饿着了 → 猛发。
     * 两头都不准。现在直接用计数器，没有上限也不会跳变。
     */
    private val pendingCounter = AtomicInteger(0)

    /** 最近一帧的解码延迟（毫秒） */
    @Volatile var lastDecodeMs: Float = 0f

    /** 当前用的解码器名（诊断用：到底是硬解还是软解）。 */
    @Volatile private var decoderName: String = ""
        private set

    /**
     * 允许的最大"帧年龄"（毫秒）。
     *
     * 超过这个时间的帧只解码、不显示 —— 避免显示队列堆积导致延迟越滚越大。
     * 注意这个阈值必须大于帧间隔，否则低帧率时会把每一帧都丢掉（画面卡住）。
     */
    @Volatile var maxRenderLatencyMs: Float = 900f

    /** 因太旧而丢弃（不显示）的帧数。 */
    @Volatile var droppedFrames: Long = 0
        private set

    /** 连续丢弃（太旧）的帧数。超过上限就改为照常显示，避免画面永久冻结。 */
    private var consecutiveDrops = 0

    // ------------------------------------------------------------------
    // 看门狗
    // ------------------------------------------------------------------

    /** 最后一次把帧喂给解码器的时刻（nanos）。 */
    @Volatile private var lastSubmitNanos = System.nanoTime()

    /** 最后一次从解码器拿到输出的时刻（nanos）。 */
    @Volatile private var lastOutputNanos = System.nanoTime()

    /** 解码循环每转一圈就更新（nanos）—— 用来发现"解码线程卡死"。 */
    @Volatile private var lastLoopTickNanos = System.nanoTime()

    /** 解码线程卡死时回调（一次）。 */
    @Volatile private var stallReported = false

    // ------------------------------------------------------------------
    // 解码器"猝死"的处理
    // ------------------------------------------------------------------

    /**
     * 连续失败次数。
     *
     * MediaCodec 会因为**码流本身不被支持**（比如 High 4:4:4）或驱动内部错误
     * 直接进 ERROR → Released 状态：`queueInputBuffer` / `dequeueOutputBuffer`
     * 从此全部抛 `IllegalStateException`。
     *
     * 这种时候 `codec` 字段还是非空的，但如果只管往里喂帧，
     * 就变成"永久黑屏 + 每秒几百条异常日志"——用户看到的是画面再也不出来。
     * 所以一旦发现异常就当作"解码器已死"，重建它。
     */
    private var consecutiveFailures = 0

    /**
     * 下次允许创建解码器的最早时刻（nanos）。
     *
     * 码流真解不了的时候（4:4:4 / 10bit / 不支持的 profile），重建多少次都不会成功。
     * 没有退避就是**每秒重建 30 次**（每帧一次），既刷屏又费电。
     */
    private var nextCreateAllowedNanos = 0L

    /** 上一次成功创建解码器的时刻（用来判断"刚建好就挂了"）。 */
    private var codecStartedNanos = 0L

    /**
     * 解码器卡死检测线程。
     *
     * 为什么需要它：解码线程可能被 `releaseOutputBuffer(index, true)` **阻塞**——
     * 这个调用在 Surface 的 BufferQueue 满了时会一直等。
     * 平板息屏 / 应用退到后台时 SurfaceView 可能不再消费缓冲区，
     * 于是解码线程就永久卡在那里：画面定格、fps 变 0，
     * 而 Windows 端看起来一切正常（TCP 还在收，只是没有新帧）。
     *
     * 这个线程只**读**状态，不碰 MediaCodec（MediaCodec 非线程安全，
     * 从别的线程 release 正在使用的 codec 会崩）。它只负责**报告**卡死，
     * 由上层决定怎么恢复（重新建解码器 / 重连）。
     */
    private var watchdogThread: Thread? = null

    // ------------------------------------------------------------------
    // 对外接口（任意线程可调用）
    // ------------------------------------------------------------------

    fun start() {
        if (running) return
        running = true
        lastSubmitNanos = System.nanoTime()
        lastOutputNanos = System.nanoTime()
        lastLoopTickNanos = System.nanoTime()
        stallReported = false
        thread = Thread({ decodeLoop() }, "screenlink-decoder").apply {
            isDaemon = true
            start()
        }
        startWatchdog()
    }

    /** 停止并释放解码器（阻塞等待解码线程退出） */
    fun stop() {
        if (!running && thread == null) return
        running = false
        cmdQ.offer(Cmd.Stop)
        watchdogThread?.interrupt()
        thread?.let {
            it.interrupt()
            try {
                it.join(2000)
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
            }
        }
        thread = null
        watchdogThread = null
    }

    /** 设置渲染目标 Surface（null 表示暂时不渲染，但仍可解码） */
    fun setSurface(s: Surface?) {
        cmdQ.offer(Cmd.SetSurface(s))
    }

    /** 来自 StreamConfig 的分辨率/帧率 */
    fun updateConfig(width: Int, height: Int, fps: Int) {
        cmdQ.offer(Cmd.SetConfig(width, height, fps))
    }

    /** 直接注入 CSD（备用，正常情况下由码流自动提取） */
    fun updateCsd(sps: ByteArray?, pps: ByteArray?) {
        cmdQ.offer(Cmd.SetCps(sps, pps))
    }

    /** 重置解码状态（重连后调用，等待新的 SPS/PPS） */
    fun reset() {
        cmdQ.offer(Cmd.Reset)
    }

    /**
     * 提交一个 Annex-B 访问单元。
     * 队列满时按关键帧安全策略淘汰旧帧：
     *   - 若新帧是 IDR/SPS 关键帧，清空积压的旧 P 帧立刻入队最新关键帧；
     *   - 若新帧是普通 P 帧，优先淘汰队列里的旧非关键帧，绝不误丢在途的关键帧导致后续 2 秒花屏。
     */
    fun submitFrame(accessUnit: ByteArray) {
        if (!running) return
        if (isKeyOrConfigFrame(accessUnit)) {
            if (!frameQ.offer(accessUnit)) {
                frameQ.clear()
                frameQ.offer(accessUnit)
            }
            return
        }
        if (!frameQ.offer(accessUnit)) {
            val head = frameQ.peek()
            if (head != null && isKeyOrConfigFrame(head)) {
                // 队头是关键帧，宁可丢弃当前非关键帧也不能丢关键帧
                return
            }
            frameQ.poll()
            frameQ.offer(accessUnit)
        }
    }

    /** 快速扫描 Annex-B 起始码，判断是否含 SPS(7)/PPS(8)/IDR(5)。 */
    private fun isKeyOrConfigFrame(au: ByteArray): Boolean {
        val len = au.size
        var i = 0
        while (i + 4 < len) {
            if (au[i] == 0.toByte() && au[i + 1] == 0.toByte()) {
                val nalStart = when {
                    au[i + 2] == 1.toByte() -> i + 3
                    au[i + 2] == 0.toByte() && au[i + 3] == 1.toByte() -> i + 4
                    else -> -1
                }
                if (nalStart in 0 until len) {
                    val nalType = au[nalStart].toInt() and 0x1F
                    if (nalType == 5 || nalType == 7) return true
                    i = nalStart + 1
                    continue
                }
            }
            i++
        }
        return false
    }

    // ------------------------------------------------------------------
    // 解码线程
    // ------------------------------------------------------------------

    private fun decodeLoop() {
        try {
            try {
                android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_DISPLAY)
            } catch (ignored: Throwable) {
            }
            while (running) {
                lastLoopTickNanos = System.nanoTime()
                applyCommands()
                val pollMs = if (pendingCounter.get() > 0) 8L else 30L
                val au = frameQ.poll(pollMs, TimeUnit.MILLISECONDS)
                if (au != null) {
                    processAccessUnit(au)
                } else {
                    // 空闲时也要排空输出：
                    // 输出缓冲不释放，解码器就会卡住不再消费输入，
                    // 下一帧来的时候 dequeueInputBuffer 会一直等。
                    drainOutput(render = true)
                }
                checkDecoderStall()
            }
        } catch (e: InterruptedException) {
            Thread.currentThread().interrupt()
        } catch (e: Exception) {
            Log.e(TAG, "${tag}解码线程异常", e)
            listener.onDecoderError(e.message ?: e.toString())
        } finally {
            releaseCodec()
            frameQ.clear()
        }
    }

    /**
     * 解码器"喂了帧却不出画面"的看门狗。
     *
     * 现象：MediaCodec 还活着（不报错），但 `dequeueOutputBuffer` 一直返回
     * TRY_AGAIN_LATER —— 画面停在最后一帧，平板 fps 显示 0。
     * 这时重建解码器就能恢复（新的 SPS/PPS 会随下一个 IDR 到来）。
     */
    private fun checkDecoderStall() {
        if (codec == null) return
        val now = System.nanoTime()

        // 判据：最后喂进去的那一帧**还没有产生任何输出**。
        //
        // 只看"多久没喂帧"会误判：Windows 端暂时没有画面时本来就不发帧，
        // 那时解码器是健康的（上一帧早就输出过了），不该重建。
        //
        // `lastSubmitNanos > lastOutputNanos` 表示"有帧进去了但没出来" ——
        // 这才是真的卡住了。
        if (lastSubmitNanos <= lastOutputNanos) return

        // 卡住超过阈值 → 重建解码器
        if (now - lastSubmitNanos < DECODER_STALL_MS * 1_000_000L) return

        Log.w(TAG, "${tag}解码器 ${(now - lastOutputNanos) / 1_000_000}ms 没有输出，重建解码器")
        lastOutputNanos = now
        lastSubmitNanos = now
        releaseCodec()
        // CSD 还在，下一帧到达时 processAccessUnit 会重新建解码器
    }

    /** 启动"解码线程卡死"检测线程。 */
    private fun startWatchdog() {
        watchdogThread = Thread({
            while (running) {
                try {
                    Thread.sleep(1000)
                } catch (e: InterruptedException) {
                    Thread.currentThread().interrupt()
                    break
                }
                if (!running) break

                val idleMs = (System.nanoTime() - lastLoopTickNanos) / 1_000_000L
                if (idleMs > DECODER_STALL_MS && !stallReported) {
                    stallReported = true
                    Log.e(TAG, "${tag}解码线程已 ${idleMs}ms 没有推进（可能被 releaseOutputBuffer 阻塞）")
                    listener.onDecoderStalled(idleMs)
                } else if (idleMs <= DECODER_STALL_MS) {
                    stallReported = false
                }
            }
        }, "screenlink-decoder-watchdog").apply {
            isDaemon = true
            start()
        }
    }

    private fun applyCommands() {
        while (true) {
            val cmd = cmdQ.poll() ?: return
            when (cmd) {
                is Cmd.SetSurface -> {
                    if (cmd.surface !== surface) {
                        surface = cmd.surface
                        // 已有 codec 时，切换输出 Surface（Android 5.0+ / API 23+）
                        val c = codec
                        if (c != null) {
                            try {
                                if (cmd.surface != null && cmd.surface.isValid) {
                                    // 先丢弃输出缓冲，避免渲染到旧 Surface
                                    drainOutput(render = false)
                                    c.setOutputSurface(cmd.surface)
                                } else {
                                    // Surface 已被销毁（旋转 / Activity 重建）：
                                    // 继续把 buffer 提交给已失效的 Surface 会让 MediaCodec 进入 ERROR 状态，
                                    // 因此直接释放解码器；CSD 会保留，拿到新 Surface 后自动重建。
                                    //
                                    // ⚠️ `isValid` 也要判：SurfaceView 被隐藏后
                                    //    `holder.surface` 仍返回那个对象，但原生 Surface 已经释放，
                                    //    `setOutputSurface` 会抛
                                    //    "IllegalArgumentException: The surface has been released"。
                                    Log.i(TAG, "${tag}Surface 已失效，释放解码器，等待新的 Surface")
                                    releaseCodec()
                                }
                            } catch (e: Exception) {
                                Log.e(TAG, "${tag}setOutputSurface 失败，重建解码器", e)
                                releaseCodec()
                            }
                        }
                        // 解码器还没建起来（例如 Surface 晚于码流到达）时立刻尝试创建
                        if (codec == null && csd0 != null && csd1 != null) {
                            createCodecIfPossible()
                        }
                    }
                }

                is Cmd.SetConfig -> {
                    val sizeChanged = cmd.width != cfgWidth || cmd.height != cfgHeight
                    cfgWidth = cmd.width
                    cfgHeight = cmd.height
                    if (cmd.fps > 0) cfgFps = cmd.fps
                    if (sizeChanged) {
                        // ⚠️ 不能无条件重建。
                        //
                        // 时序上 `SetSurface` 通常**早于** `SetConfig` 到达：Surface 一到，
                        // 解码器就按 SPS 里的尺寸（`cfgWidth` 还是 0 → 用 SPS 兜底）建好了。
                        // 紧接着 SetConfig 发现"0 → 1920 变了"，就把刚建好的解码器释放掉。
                        // 而读线程此时可能正在 `feed()` 同一个 MediaCodec → 满屏
                        // `Invalid to call at Released state`，画面全黑。
                        //
                        // 所以只在"新尺寸与现有解码器真的不一致"时才重建。
                        val c = codec
                        if (c != null && cmd.width > 0 && cmd.height > 0 &&
                            outWidth == cmd.width && outHeight == cmd.height
                        ) {
                            Log.i(TAG, "${tag}尺寸与现有解码器一致（${cmd.width}x${cmd.height}），保留解码器")
                        } else {
                            Log.i(TAG, "${tag}分辨率变化: ${cmd.width}x${cmd.height}，重建解码器")
                            // 旧的 SPS 描述的是旧分辨率，必须丢弃，等待新的 SPS/PPS
                            csd0 = null
                            csd1 = null
                            releaseCodec()
                        }
                    }
                }

                is Cmd.SetCps -> {
                    csd0 = cmd.csd0
                    csd1 = cmd.csd1
                }

                Cmd.Reset -> {
                    Log.i(TAG, "${tag}重置解码器状态")
                    csd0 = null
                    csd1 = null
                    releaseCodec()
                    frameQ.clear()
                }

                Cmd.Stop -> {
                    releaseCodec()
                    return
                }
            }
        }
    }

    /**
     * 处理一个 Annex-B 访问单元：
     * 1. 扫描 SPS/PPS；
     * 2. 必要时重建 MediaCodec；
     * 3. 送入解码器并取输出渲染到 Surface。
     */
    private fun processAccessUnit(au: ByteArray) {
        val nals = try {
            AnnexB.split(au)
        } catch (e: Exception) {
            Log.w(TAG, "${tag}解析 Annex-B 失败", e)
            return
        }

        // 提取 SPS / PPS（csd 必须带 4 字节起始码）
        var spsChanged = false
        for (nal in nals) {
            when (nal.type) {
                7 -> {
                    val csd = AnnexB.toCsd(nal.payload)
                    if (!csd.contentEquals(csd0)) {
                        csd0 = csd
                        spsChanged = true
                    }
                }

                8 -> {
                    val csd = AnnexB.toCsd(nal.payload)
                    if (!csd.contentEquals(csd1)) {
                        csd1 = csd
                        spsChanged = true
                    }
                }
            }
        }

        // CSD 变化或分辨率变化都需要重建解码器
        val c = codec
        if (c != null) {
            val sameCsd = csd0 != null && csd1 != null &&
                    csd0.contentEquals(activeCsd0) && csd1.contentEquals(activeCsd1)
            if (!sameCsd && spsChanged) {
                releaseCodec()
            }
        }
        if (codec == null) {
            createCodecIfPossible()
        }
        if (codec == null) {
            // 还没拿到 SPS/PPS 或没有 Surface，先丢弃这一帧
            return
        }

        val submitNanos = System.nanoTime()
        if (!feed(au, submitNanos)) return
        drainOutput(render = true)
    }

    /**
     * 创建解码器（需要 SPS + PPS + 尺寸 + Surface）。
     */
    private fun createCodecIfPossible() {
        val s = csd0 ?: return
        val p = csd1 ?: return
        val surf = surface
        if (surf == null) {
            Log.d(TAG, "${tag}尚未收到 Surface，等待中")
            return
        }
        // 退避期内不重建（码流解不了时别每秒重建 30 次）
        val now = System.nanoTime()
        if (now < nextCreateAllowedNanos) return

        var w = cfgWidth
        var h = cfgHeight
        if (w <= 0 || h <= 0) {
            // StreamConfig 还没到，用 SPS 解析出的尺寸兜底
            val spsNal = AnnexB.split(s).firstOrNull { it.type == 7 }?.payload
            val dims = spsNal?.let { SpsParser.parseWidthHeight(it) }
            if (dims == null) {
                Log.d(TAG, "${tag}尺寸未知，等待 StreamConfig")
                return
            }
            w = dims[0]
            h = dims[1]
        } else {
            // 校验 SPS 与 StreamConfig 的一致性（协议要求分辨率必须与 StreamConfig 一致）
            val spsNal = AnnexB.split(s).firstOrNull { it.type == 7 }?.payload
            val dims = spsNal?.let { SpsParser.parseWidthHeight(it) }
            if (dims != null && (dims[0] != w || dims[1] != h)) {
                Log.w(TAG, "${tag}SPS 尺寸 ${dims[0]}x${dims[1]} 与 StreamConfig ${w}x$h 不一致，以 StreamConfig 为准")
            }
        }

        try {
            val baseFormat = buildBaseFormat(w, h, s, p)
            val tunedFormat = buildBaseFormat(w, h, s, p).apply {
                // 实时优先级 + 最高工作频率 + 低延迟模式 + 全范围 BT.709 色彩：
                // 消除高通/联发科解码器降频与内部参考帧重排缓冲，并保持文字黑白色阶锐利
                setInteger(MediaFormat.KEY_PRIORITY, 0)
                setInteger(MediaFormat.KEY_OPERATING_RATE, Short.MAX_VALUE.toInt())
                if (android.os.Build.VERSION.SDK_INT >= 30) {
                    setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
                if (android.os.Build.VERSION.SDK_INT >= 24) {
                    // 与 Windows 端 SPS VUI 保持一致（SpsVuiPatcher 写的是
                    // full_range=1 / primaries=1 / transfer=5 / **matrix=6（BT.601）**）。
                    //
                    // ⚠️⚠️ 为什么是 BT.601 而不是 BT.709（2026-12-25 实测）：
                    //    解码端**根本不按码流 VUI 里的 matrix 解** —— 实测：
                    //    · 我们的数据按 BT.709 解 = 精确还原（ffmpeg 强制 bt709 → 254,0,0 ✓）
                    //    · 我们的数据按 BT.601 解 = 偏色（ffmpeg 默认 → 232,0,2；
                    //      平板实测 233,51,35）—— 红变暗、绿变黄，正是"发灰"的观感
                    //    · 平板的灰阶完全正确 → 它认得了 full_range，**只是没认 matrix**
                    //    ⇒ 送 BT.601 数据，认不认 VUI 的解码器都能解对。
                    //    这里也必须写 BT.601：认**容器声明**的解码器（比认 VUI 的多）
                    //    要和数据一致，否则解出来是错的。
                    setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_FULL)
                    // ⚠️ Android 里没有 COLOR_STANDARD_BT601，只有 _NTSC / _PAL 两个。
                    //    我们用的是 BT.601 的 **NTSC 亮度权重**（0.299/0.587/0.114），对应 NTSC 那个。
                    setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT601_NTSC)
                    setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
                }
            }

            val mc = createAndStartDecoder(tunedFormat, baseFormat, surf)
            codec = mc
            activeCsd0 = s
            activeCsd1 = p
            outWidth = w
            outHeight = h
            codecStartedNanos = System.nanoTime()
            consecutiveFailures = 0
            Log.i(TAG, "${tag}解码器已启动: ${w}x$h @${cfgFps}fps (${decoderName})")
            listener.onDecoderCreated(w, h)
        } catch (e: Exception) {
            Log.e(TAG, "${tag}创建解码器失败", e)
            listener.onDecoderCreateFailed(e.message ?: e.toString())
            try {
                codec?.release()
            } catch (ignored: Exception) {
            }
            codec = null
            // 连创建都失败（解码器不支持这个 profile / 分辨率）→ 同样要退避
            consecutiveFailures++
            nextCreateAllowedNanos =
                System.nanoTime() + minOf(8_000L, 1_000L shl minOf(consecutiveFailures - 1, 3)) * 1_000_000L
            val now2 = System.nanoTime()
            lastSubmitNanos = now2
            lastOutputNanos = now2
        }
    }

    /**
     * 选一个**延迟最低**的解码器。
     *
     * 为什么不用 `createDecoderByType("video/avc")` 就完事：
     *   它按系统的默认顺序挑，**可能挑到软解码**（`c2.android.avc.decoder`）。
     *   软解 1080p 一帧要几十毫秒 → 直接变成"延迟高 + 掉帧"。
     *   而厂商都额外提供一个 **low_latency 变体**（高通/联发科都有），
     *   内部参考帧缓冲更小 → 端到端延迟明显更低。
     *
     * 优先级：
     *   1. 名字里带 low_latency 的硬解码器（c2.qti.avc.decoder.low_latency 之类）
     *   2. 其它硬件解码器（isHardwareAccelerated，API 29+；更老的按厂商前缀猜）
     *   3. 系统默认（createDecoderByType）
     *
     * 挑错了也不要紧：configure 失败会自动退回下一个候选（见 createDecoder）。
     */
    private fun buildBaseFormat(w: Int, h: Int, s: ByteArray, p: ByteArray): MediaFormat {
        return MediaFormat.createVideoFormat("video/avc", w, h).apply {
            setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, maxOf(w * h * 2, 512 * 1024))
            setInteger(MediaFormat.KEY_FRAME_RATE, cfgFps)
            setByteBuffer("csd-0", ByteBuffer.wrap(s))
            setByteBuffer("csd-1", ByteBuffer.wrap(p))
        }
    }

    /**
     * 按低延迟优先依次尝试候选解码器：优先用全量低延迟/高频率/色彩参数配置，
     * 若某款 OEM 解码器拒绝扩展键则自动回退到基础 format，再不行换下一个候选解码器。
     */
    private fun createAndStartDecoder(
        tunedFormat: MediaFormat,
        baseFormat: MediaFormat,
        surf: Surface,
    ): MediaCodec {
        val candidates = decoderCandidates()
        var lastErr: Exception? = null
        for (name in candidates) {
            for (fmt in arrayOf(tunedFormat, baseFormat)) {
                var mc: MediaCodec? = null
                try {
                    mc = MediaCodec.createByCodecName(name)
                    mc.configure(fmt, surf, null, 0)
                    mc.start()
                    decoderName = if (fmt === tunedFormat) "$name (low-latency)" else name
                    Log.i(TAG, "${tag}选用解码器: $decoderName")
                    return mc
                } catch (e: Exception) {
                    lastErr = e
                    try { mc?.release() } catch (ignored: Exception) {}
                }
            }
        }
        val mc = MediaCodec.createDecoderByType("video/avc")
        try {
            mc.configure(tunedFormat, surf, null, 0)
            mc.start()
            decoderName = "默认(video/avc, low-latency)"
            return mc
        } catch (e: Exception) {
            try { mc.reset() } catch (ignored: Exception) {}
            try {
                mc.configure(baseFormat, surf, null, 0)
                mc.start()
                decoderName = "默认(video/avc)"
                return mc
            } catch (e2: Exception) {
                try { mc.release() } catch (ignored: Exception) {}
                throw lastErr ?: e2
            }
        }
    }

    /** 按"低延迟优先"的顺序列出候选解码器名。 */
    private fun decoderCandidates(): List<String> {
        val all = mutableListOf<String>()
        try {
            val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
            for (info in list.codecInfos) {
                if (info.isEncoder) continue
                if (info.supportedTypes.none { it.equals("video/avc", true) }) continue
                all += info.name
            }
        } catch (e: Exception) {
            Log.w(TAG, "${tag}枚举解码器失败: ${e.message}")
        }
        if (all.isEmpty()) return emptyList()

        val hardware = if (android.os.Build.VERSION.SDK_INT >= 29) {
            { n: String ->
                try {
                    val info = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.firstOrNull { it.name == n }
                    info?.isHardwareAccelerated == true
                } catch (e: Exception) { false }
            }
        } else {
            { n: String ->
                // 老系统没有 isHardwareAccelerated，按厂商前缀猜
                n.startsWith("c2.qti") || n.startsWith("OMX.qcom") ||
                        n.startsWith("c2.mtk") || n.startsWith("c2.exynos") ||
                        n.startsWith("OMX.Exynos") || n.startsWith("c2.android.hardware")
            }
        }

        val lowLatency = all.filter { it.contains("low_latency", true) }
        val hw = all.filter { !it.contains("low_latency", true) && hardware(it) }
        val rest = all.filter { !lowLatency.contains(it) && !hw.contains(it) }
        return lowLatency + hw + rest
    }

    /**
     * 把访问单元写入解码器输入缓冲。
     */
    private fun feed(accessUnit: ByteArray, submitNanos: Long): Boolean {
        val c = codec ?: return false
        var index = -1
        var buffer: ByteBuffer? = null
        var attempt = 0
        var dead: Exception? = null
        while (attempt < 10) {
            attempt++
            try {
                index = c.dequeueInputBuffer(10_000)
            } catch (e: Exception) {
                // MediaCodec 已死（ERROR / Released）—— 重试没有意义，直接丢弃重建
                Log.e(TAG, "${tag}dequeueInputBuffer 失败", e)
                dead = e
                break
            }
            if (index >= 0) {
                buffer = c.getInputBuffer(index)
                if (buffer != null) break
            }
            // 没有空闲输入缓冲：先排空输出
            drainOutput(render = true)
        }
        if (dead != null) {
            markCodecDead("dequeueInputBuffer", dead)
            return false
        }
        if (index < 0 || buffer == null) {
            Log.w(TAG, "${tag}没有可用的输入缓冲，丢弃该帧")
            return false
        }
        try {
            buffer.clear()
            if (buffer.capacity() < accessUnit.size) {
                Log.e(TAG, "${tag}输入缓冲过小: ${buffer.capacity()} < ${accessUnit.size}")
                return false
            }
            buffer.put(accessUnit)
            // PTS 使用单调递增的微秒时间戳
            val ptsUs = System.nanoTime() / 1000L
            c.queueInputBuffer(index, 0, accessUnit.size, ptsUs, 0)
            submittedFrames.incrementAndGet()
            pendingFrames = pendingCounter.incrementAndGet()
            lastSubmitNanos = System.nanoTime()
            synchronized(tsQueue) {
                tsQueue.addLast(submitNanos)
                while (tsQueue.size > 64) tsQueue.removeFirst()
            }
            return true
        } catch (e: Exception) {
            // 典型：`CodecException`（组件内部报错，随后被系统置为 Released）
            Log.e(TAG, "${tag}queueInputBuffer 失败", e)
            markCodecDead("queueInputBuffer", e)
            return false
        }
    }

    /**
     * 取出解码输出并渲染到 Surface。
     */
    private fun drainOutput(render: Boolean) {
        val c = codec ?: return
        val info = bufferInfo
        try {
            while (true) {
                val index = c.dequeueOutputBuffer(info, 0)
                when {
                    index == MediaCodec.INFO_TRY_AGAIN_LATER -> return
                    index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        val fmt = c.outputFormat
                        val w = fmt.getInteger(MediaFormat.KEY_WIDTH)
                        val h = fmt.getInteger(MediaFormat.KEY_HEIGHT)
                        outWidth = w
                        outHeight = h
                        Log.i(TAG, "${tag}输出格式变化: ${w}x$h")
                        listener.onOutputFormatChanged(w, h)
                    }

                    index >= 0 -> {
                        // 帧在解码管线里的年龄。
                        //
                        // 只用 PTS 算：它是"这一帧被喂进来"的时刻。
                        // 早前还用 tsQueue 的时间戳一起算，但 tsQueue 在解码器重建 /
                        // 丢帧时会有陈旧条目，混进来会让年龄变成几秒，
                        // 结果每一帧都被当成"过期"丢掉 —— 表现为画面全黑。
                        val nowUs = System.nanoTime() / 1000L
                        val ageMs = (nowUs - info.presentationTimeUs) / 1000f

                        pendingFrames = pendingCounter.decrementAndGet().coerceAtLeast(0)
                        lastOutputNanos = System.nanoTime()
                        synchronized(tsQueue) { tsQueue.pollFirst() }

                        try {
                            // 直接渲染到 Surface；没有 Surface 时丢弃
                            //
                            // 关键：画面太旧就**只解码不显示**。
                            // SurfaceView 的 BufferQueue 消费速度跟不上时，
                            // 渲染出去的帧会堆在显示队列里，端到端延迟越滚越大
                            // （logcat 里表现为 "SF-BufferCheck: setBuffer delayed"）。
                            // 在显示这一层丢帧是安全的 —— 解码器的参考链不受影响，
                            // 下一帧照样能正常显示。
                            //
                            // 另外 releaseOutputBuffer(render=true) 在 BufferQueue 满时会**阻塞**，
                            // 阻塞住解码线程会让整条链路卡死，所以这里必须及时丢弃过期帧。
                            //
                            // ⚠️ 但不能**一直**丢：如果每一帧都"太旧"（比如平板天生慢，
                            // 管线延迟长期超过阈值），就会变成"一帧都不显示"——
                            // 画面冻结在最后一帧、fps 显示 0，看起来跟断链一模一样。
                            // 所以连续丢掉太多帧之后改为**照常显示**：
                            // 宁可画面旧一点，也不能没有画面。
                            val tooOld = ageMs > maxRenderLatencyMs && consecutiveDrops < MAX_CONSECUTIVE_DROPS
                            if (tooOld) {
                                droppedFrames++
                                consecutiveDrops++
                            } else {
                                consecutiveDrops = 0
                            }
                            c.releaseOutputBuffer(index, render && surface != null && !tooOld)
                        } catch (e: Exception) {
                            Log.w(TAG, "${tag}releaseOutputBuffer 失败", e)
                        }
                        val total = decodedFrames.incrementAndGet()
                        lastDecodeMs = ageMs
                        listener.onDecodedFrame(total, ageMs)
                    }
                }
            }
        } catch (e: Exception) {
            // `IllegalStateException: Invalid to call at Released state` 说明
            // MediaCodec 已经死了（组件内部报错后被系统置为 Released）。
            // 以前这里只记一条日志就继续用，结果每帧都抛一次、画面永久黑屏。
            val dead = e is IllegalStateException ||
                    e is android.media.MediaCodec.CodecException
            if (dead) {
                markCodecDead("drainOutput", e)
            } else {
                Log.e(TAG, "${tag}drainOutput 失败", e)
            }
        }
    }

    private fun releaseCodec() {
        val c = codec ?: return
        codec = null
        activeCsd0 = null
        activeCsd1 = null
        // 解码器重建后，之前提交但不会再有输出的帧要从队列里清掉，
        // 否则在途帧数会一直虚高（Windows 端会因此误判成积压而放慢发送）。
        synchronized(tsQueue) {
            tsQueue.clear()
        }
        pendingCounter.set(0)
        pendingFrames = 0
        try {
            c.stop()
        } catch (e: Exception) {
            Log.w(TAG, "${tag}stop 解码器失败", e)
        }
        try {
            c.release()
        } catch (e: Exception) {
            Log.w(TAG, "${tag}release 解码器失败", e)
        }
    }

    /**
     * 解码器"猝死"后的处理：丢掉它，并按退避策略决定什么时候再建。
     *
     * 触发场景（实测）：码流是 High 4:4:4（`yuv444p`）时，
     * 硬件解码器 `c2.qti.avc.decoder.low_latency` 直接回
     * `Component returned error: 0xffffffff` → MediaCodec 自己进 ERROR → Released。
     * 之后 `dequeueInputBuffer` / `queueInputBuffer` 全部抛
     * `Invalid to call at Released state`。
     *
     * 以前遇到这种情况会**一直重试**：画面永久黑屏，日志每秒几百条。
     * 现在至少做到两点：
     *   1. 立刻丢掉这个已死的 codec（否则后面每一帧都要抛一次异常）；
     *   2. 退避：刚建好就挂 → 下一次等 1s，再挂等 2s、4s…最多 8s。
     *      避免"解不了的码流"把 CPU 和日志吃光。
     */
    private fun markCodecDead(reason: String, e: Exception?) {
        if (codec == null) return
        consecutiveFailures++
        // 刚建好不到 2 秒就挂 = 码流/解码器本身不兼容，退避拉长
        val livedMs = (System.nanoTime() - codecStartedNanos) / 1_000_000L
        val backoffMs = when {
            consecutiveFailures <= 1 -> 500L
            livedMs > 5_000 -> 500L      // 活得够久，当偶发错误，快速重试
            else -> minOf(8_000L, 1_000L shl minOf(consecutiveFailures - 1, 3))
        }
        nextCreateAllowedNanos = System.nanoTime() + backoffMs * 1_000_000L
        Log.w(TAG, "${tag}解码器已失效（$reason），丢弃并退避 ${backoffMs}ms 后重建")
        if (e != null) Log.w(TAG, "${tag}触发原因: ${e.message}")
        releaseCodec()
        listener.onDecoderError(reason)
        // 卡死判据的时间戳也一起推平，否则 checkDecoderStall 立刻又会判"没输出"
        val now = System.nanoTime()
        lastSubmitNanos = now
        lastOutputNanos = now
    }

    /** 当前实际输出尺寸 */
    fun outputSize(): IntArray = intArrayOf(outWidth, outHeight)

    companion object {
        private const val TAG = "H264Decoder"

        /**
         * 判定"解码器卡死"的阈值（毫秒）。
         *
         * 喂了帧但这么久都没输出，就认为解码器（或渲染）卡住了。
         */
        private const val DECODER_STALL_MS = 3000L

        /**
         * 连续丢帧上限。
         *
         * 超过这个数就改为照常显示 —— 宁可画面旧，也不能没有画面。
         */
        private const val MAX_CONSECUTIVE_DROPS = 10
    }
}
