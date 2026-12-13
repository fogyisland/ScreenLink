package com.screenlink.android.record

import android.app.Activity
import android.os.Handler
import android.os.Looper
import android.util.Log
import java.io.File

/**
 * 录制总控：抓帧（[WindowRecorder]）→ 编码（[VideoEncoder]）+ 操作日志（[RecorderLog]）。
 *
 * **应用内录屏**：录的是本 App 自己的窗口，不需要任何系统权限。
 *
 * 线程模型（这块最容易出错）：
 *   * 抓帧循环跑在 **UI 线程**（PixelCopy 只接受 UI 线程调用），
 *     但它只是"发一个拷贝请求 + 立刻返回"，真正的像素处理在 `onFrame` 里
 *     —— 那个回调在抓帧线程上，所以 `submitFrame` 是 CPU 密集但不卡界面。
 *   * 编码器排空在**独立线程**。
 *   * 操作日志由投屏链路（服务）直接写，走它自己的锁。
 */
class RecordingController(
    private val activity: Activity,
    private val outputDir: File,
    private val onError: (String) -> Unit,
) {
    private companion object {
        const val TAG = "RecordingController"

        /**
         * 目标帧率。
         *
         * 15 而不是 30：PixelCopy + CPU 转换 + 编码在 1920 宽下每帧 40~70ms，
         * 强行 30fps 只会不停丢帧，反而更抖。录屏看的是"做了什么"，
         * 15fps 的鼠标轨迹完全看得清。
         */
        const val TARGET_FPS = 15

        /**
         * 实测帧率的统计窗口（秒）。
         *
         * 每 30 秒打一条日志，用来发现"录久了帧率掉下去"——
         * 实测过 19 分钟只录到 6fps 的情况（当时是全屏 + 长时间运行），
         * 没有这个日志就只能靠 ffprobe 事后猜。
         */
        const val FPS_LOG_SECONDS = 30
    }

    private var windowRecorder: WindowRecorder? = null
    private var encoder: VideoEncoder? = null
    private var log: RecorderLog? = null

    private val ui = Handler(Looper.getMainLooper())

    private var videoFile: File? = null
    private var startAtElapsed = 0L
    private var outWidth = 0
    private var outHeight = 0

    /** 抓帧循环是否还在跑（停止时置 false）。 */
    @Volatile
    private var running = false

    /** 帧数统计（每 [FPS_LOG_WINDOW] 帧打一条日志，用来发现"帧率莫名掉下去"）。 */
    private var framesInWindow = 0
    private var windowStartElapsed = 0L

    @Volatile
    private var active = false

    val isActive: Boolean get() = active

    /** 当前状态快照（界面用）。 */
    fun videoPath(): String = videoFile?.absolutePath ?: ""

    fun logPath(): String = log?.path ?: ""

    fun sizeText(): String = if (outWidth > 0) "${outWidth}x$outHeight" else ""

    fun startedAt(): Long = startAtElapsed

    /** 操作日志句柄（投屏链路的输入事件往这里写）。 */
    val operationLog: RecorderLog? get() = log

    /**
     * 开始录制。
     *
     * @param nameHint 文件名前缀（不带扩展名）
     * @return 失败原因；null = 成功
     */
    fun start(nameHint: String): String? {
        if (active) return "已经在录制中"

        try {
            if (!outputDir.exists() && !outputDir.mkdirs()) {
                return "无法创建录制目录: ${outputDir.absolutePath}"
            }

            startAtElapsed = android.os.SystemClock.elapsedRealtime()

            // 录**窗口的实际像素尺寸**（不是 displayMetrics）：
            // 分屏 / 小窗模式下两者不一样，按全屏尺寸抓会抓到黑边。
            val decor = activity.window?.decorView
            val wpx = decor?.width?.takeIf { it > 0 } ?: activity.resources.displayMetrics.widthPixels
            val hpx = decor?.height?.takeIf { it > 0 } ?: activity.resources.displayMetrics.heightPixels
            val size = RecorderSizing.fit(wpx, hpx)
            outWidth = size[0]
            outHeight = size[1]

            val video = File(outputDir, "$nameHint.mp4")
            val logFile = File(outputDir, "$nameHint.log")
            videoFile = video

            // ① 日志先建（录制一开就可能有输入进来）
            val l = RecorderLog(logFile, video.name) { msg -> Log.w(TAG, msg) }
            l.open(startAtElapsed)
            log = l

            // ② 编码器
            val enc = VideoEncoder(video, outWidth, outHeight, TARGET_FPS) { msg ->
                onError(msg)
            }
            val err = enc.start()
            if (err != null) {
                l.close(err)
                releaseAll()
                return err
            }
            encoder = enc

            // ③ 抓帧器
            val wr = WindowRecorder(activity, outWidth, outHeight) { msg ->
                // 抓帧出错不是致命的（窗口正在切换时会失败几帧），记日志继续
                Log.w(TAG, msg)
            }
            windowRecorder = wr

            active = true
            running = true
            framesInWindow = 0
            windowStartElapsed = 0L
            l.write("REC", "开始录制 ${outWidth}x$outHeight @${TARGET_FPS}fps（应用内录屏）")
            requestFrame()
            Log.i(TAG, "开始录制: $video ($outWidth x $outHeight)")
            return null
        } catch (e: Exception) {
            val msg = "开始录制失败: ${e.javaClass.simpleName}: ${e.message}"
            Log.e(TAG, msg, e)
            releaseAll()
            return msg
        }
    }

    /**
     * 停止录制（幂等）。**任意线程**都能调 —— 内部会切到 UI 线程排队。
     */
    fun stop(reason: String) {
        if (Looper.myLooper() != Looper.getMainLooper()) {
            ui.post { stopOnUi(reason) }
            return
        }
        stopOnUi(reason)
    }

    private fun stopOnUi(reason: String) {
        if (!active && !running) return
        val wasActive = active
        active = false
        running = false
        ui.removeCallbacksAndMessages(null)

        log?.close(reason)
        // 顺序：先停抓帧（它持有 Bitmap，且 PixelCopy 回调还在飞），
        // 再停编码器（转换线程要把手上那帧处理完、再等排空线程写 moov）。
        // 反过来会让编码器在抓帧线程还提交帧时被释放 → IllegalStateException。
        windowRecorder?.release()
        windowRecorder = null
        encoder?.stop()
        encoder = null
        log = null

        if (wasActive) {
            Log.i(TAG, "停止录制: ${videoFile?.name}（$reason）")
        }
    }

    // ------------------------------------------------------------------

    /** 排下一帧。 */
    private fun requestFrame() {
        if (!running) return
        val wr = windowRecorder ?: return
        val enc = encoder ?: return

        // 从编码器的池子取一块空闲缓冲；没有空闲说明上一帧还在转换 → 跳过这拍
        val buffer = enc.acquireBuffer() ?: run {
            ui.postDelayed({ requestFrame() }, 1000L / TARGET_FPS)
            return
        }

        val frameStart = android.os.SystemClock.elapsedRealtime()
        try {
            wr.captureOnce(buffer) { pixels ->
                if (!running) return@captureOnce
                // 所有权交给编码器（它转换完会还回池子）
                enc.submitFrame(pixels)
                countFrame()
                // ⚠️ 帧间隔要按**抓帧开始**到现在算：抓帧本身（PixelCopy + 取像素）
                //    已经花了 30~60ms，按"上一帧结束"算的话 elapsed 恒为 0，
                //    永远补不上 delay，帧率就变成"抓多快算多快"（实测只有 6fps）。
                val used = android.os.SystemClock.elapsedRealtime() - frameStart
                val minInterval = 1000L / TARGET_FPS
                val delay = (minInterval - used).coerceAtLeast(0)
                ui.postDelayed({ requestFrame() }, delay)
            }
        } catch (e: Exception) {
            Log.w(TAG, "抓帧失败: ${e.javaClass.simpleName}: ${e.message}")
            // 失败也别停：窗口切换 / Surface 重建时会失败几帧，下一帧继续
            if (running) ui.postDelayed({ requestFrame() }, 200)
        }
    }

    /** 实测帧率统计（每 [FPS_LOG_SECONDS] 秒一条日志）。 */
    private fun countFrame() {
        framesInWindow++
        val now = android.os.SystemClock.elapsedRealtime()
        if (windowStartElapsed == 0L) {
            windowStartElapsed = now
            return
        }
        val elapsed = now - windowStartElapsed
        if (elapsed < FPS_LOG_SECONDS * 1000L) return
        val fps = framesInWindow * 1000.0 / elapsed
        Log.i(TAG, "实测抓帧率: %.1f fps（%d 帧 / %d ms）".format(fps, framesInWindow, elapsed))
        framesInWindow = 0
        windowStartElapsed = now
    }

    private fun releaseAll() {
        running = false
        active = false
        try {
            windowRecorder?.release()
        } catch (ignored: Exception) {
        }
        windowRecorder = null
        try {
            encoder?.stop()
        } catch (ignored: Exception) {
        }
        encoder = null
        try {
            log?.close("异常终止")
        } catch (ignored: Exception) {
        }
        log = null
    }
}
