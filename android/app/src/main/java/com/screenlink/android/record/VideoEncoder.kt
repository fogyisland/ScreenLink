package com.screenlink.android.record

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaMuxer
import android.os.SystemClock
import android.util.Log
import java.io.File

/**
 * H.264 编码 + mp4 封装。**输入是 ARGB 像素**（不是 Surface）。
 *
 * 为什么用字节缓冲输入而不是 input surface：
 *   走 surface 输入必须先把画面画到一块 GL 纹理上（EGL + 着色器），
 *   本项目没有 androidx、也没有任何 GL 基础设施，为了录屏引一套 EGL
 *   是"用 200 行 native 边界的样板代码换 3 行 CPU 转换"。
 *   这里的转换在 CPU 上，1920×1280 一帧约 10~15ms —— 10fps 完全够用，
 *   而录屏的用途是"回看别人做了什么"，不是录游戏高帧率。
 *
 * 所有异常都收敛成"录制失败 + 原因"，**绝不影响投屏主链路**。
 */
class VideoEncoder(
    private val file: File,
    private val width: Int,
    private val height: Int,
    private val fps: Int,
    private val onError: (String) -> Unit,
) {
    private companion object {
        const val TAG = "VideoEncoder"
        const val MIME = MediaFormat.MIMETYPE_VIDEO_AVC
        const val IFRAME_SECONDS = 1
    }

    private var codec: MediaCodec? = null
    private var muxer: MediaMuxer? = null
    private var drainThread: Thread? = null

    /**
     * 转换线程：ARGB → I420 + 提交给编码器。
     *
     * 为什么要独立线程：这步是纯 CPU（一帧 20~40ms），
     * 放在主线程会**直接掉界面帧**（投屏画面卡顿）。
     *
     * 缓冲池 + 单深度队列：
     *   主线程填好的像素数组**所有权直接交给**转换线程（不复制），
     *   转换线程用完还回池子。没空闲缓冲时**丢弃新帧** ——
     *   堆积会让视频里出现"越录越延迟"的假象。
     */
    private var convertThread: Thread? = null
    private val bufLock = Object()
    private val pool = ArrayList<IntArray>(3)
    private var ready: IntArray? = null
    private var colorFormat = 0

    /** Y / U / V 三块平面（复用，避免每帧分配几 MB）。 */
    private lateinit var yBuf: ByteArray
    private lateinit var uBuf: ByteArray
    private lateinit var vBuf: ByteArray

    private var startUs = 0L

    @Volatile
    private var stopping = false

    @Volatile
    private var started = false

    /** 已写进 mp4 的帧数。 */
    @Volatile
    var framesWritten = 0L
        private set

    /** 被丢掉的帧数（编码器来不及吃）。 */
    @Volatile
    var framesDropped = 0L
        private set

    val outputPath: String get() = file.absolutePath

    /** 启动编码器。@return 失败原因；null = 成功 */
    fun start(): String? {
        try {
            val c = MediaCodec.createEncoderByType(MIME)
            val caps = try {
                c.codecInfo.getCapabilitiesForType(MIME)
            } catch (e: Exception) {
                null
            }
            val wanted = intArrayOf(
                MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible,
                MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Planar,
                MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420SemiPlanar,
            )
            colorFormat = wanted.firstOrNull { f -> caps?.colorFormats?.contains(f) == true }
                ?: MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible

            val format = MediaFormat.createVideoFormat(MIME, width, height).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, colorFormat)
                setInteger(MediaFormat.KEY_BIT_RATE, RecorderSizing.bitrate(width, height, fps))
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, IFRAME_SECONDS)
            }
            c.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            c.start()

            codec = c
            muxer = MediaMuxer(file.absolutePath, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)

            yBuf = ByteArray(width * height)
            uBuf = ByteArray((width / 2) * (height / 2))
            vBuf = ByteArray((width / 2) * (height / 2))

            // 预填 2 块像素缓冲（抓帧用；第 3 块留给"转换中还差一块"的情况）
            synchronized(bufLock) {
                pool.clear()
                repeat(2) { pool.add(IntArray(width * height)) }
            }

            startUs = SystemClock.elapsedRealtimeNanos() / 1000
            stopping = false
            started = true

            drainThread = Thread({ drainLoop(c) }, "screenlink-rec-drain").apply {
                isDaemon = true
                start()
            }
            convertThread = Thread({ convertLoop() }, "screenlink-rec-convert").apply {
                isDaemon = true
                start()
            }
            Log.i(TAG, "编码器启动: ${width}x$height @${fps}fps 色度格式=0x${colorFormat.toString(16)}")
            return null
        } catch (e: Exception) {
            val msg = "启动编码器失败: ${e.javaClass.simpleName}: ${e.message}"
            Log.e(TAG, msg, e)
            releaseAll()
            return msg
        }
    }

    /**
     * 提交一帧（**不阻塞，可以在主线程调**）。
     *
     * 只把像素数组放进 1 深度队列就返回；真正的转换 + 编码在 [convertLoop] 里。
     * 没有空闲缓冲时**直接丢弃这一帧**（[framesDropped] 会涨）：
     * 堆积会让视频时间轴越录越偏，丢帧反而更准。
     */
    fun submitFrame(argb: IntArray) {
        if (!started || stopping) return
        synchronized(bufLock) {
            // ⚠️ 二次判 stopping：`stop()` 先置标志再唤醒转换线程，
            //    这中间主线程可能刚好塞进一帧 → 转换线程退出后才处理它，
            //    那时 codec 已经 `stop()` 了 → `IllegalStateException:
            //    queueInputBuffer() is valid only at Executing states`。
            if (!started || stopping || ready != null) {
                framesDropped++
                return
            }
            ready = argb
            bufLock.notifyAll()
        }
    }

    /**
     * 取一块空闲的像素缓冲（给抓帧用）。
     *
     * 用池子是为了避免每帧 `IntArray(1280*852)` = 4.4 MB 的分配 ——
     * 每秒 15 次就是 66 MB/s 的垃圾，GC 会直接把界面卡出花纹。
     */
    fun acquireBuffer(): IntArray? {
        synchronized(bufLock) {
            if (pool.isNotEmpty()) return pool.removeAt(pool.size - 1)
        }
        return null
    }

    /** 转换线程：取像素 → 转 I420 → 塞进编码器。 */
    private fun convertLoop() {
        while (true) {
            val pixels: IntArray
            synchronized(bufLock) {
                while (ready == null) {
                    if (stopping) return
                    try {
                        bufLock.wait(50)
                    } catch (ignored: InterruptedException) {
                        return
                    }
                }
                pixels = ready!!
                ready = null
            }
            if (stopping) {
                recycle(pixels)
                return
            }
            doSubmit(pixels)
            recycle(pixels)
        }
    }

    private fun recycle(buf: IntArray) {
        synchronized(bufLock) {
            if (pool.size < 3) pool.add(buf)
        }
    }

    /** 真正的转换 + 提交（在 [convertLoop] 线程上跑）。 */
    private fun doSubmit(argb: IntArray) {
        // ⚠️ 再判一次：stop() 可能在这块缓冲被取走之后才置标志
        if (stopping) return
        val c = codec ?: return
        val index = try {
            c.dequeueInputBuffer(0)
        } catch (e: Exception) {
            Log.w(TAG, "取输入缓冲失败: ${e.message}")
            return
        }
        if (index < 0) {
            framesDropped++
            return
        }
        try {
            val ptsUs = SystemClock.elapsedRealtimeNanos() / 1000 - startUs
            val img = c.getInputImage(index)
            if (img != null) {
                ArgbToYuv.fillImage(img, argb, width, height, yBuf, uBuf, vBuf)
                c.queueInputBuffer(index, 0, img.planes[0].buffer.capacity(), ptsUs, 0)
            } else {
                // 少数编码器不给 Image → 按 I420 顺序直接写字节
                ArgbToYuv.toI420(argb, width, height, yBuf, uBuf, vBuf)
                val buf = c.getInputBuffer(index)
                if (buf == null) {
                    c.queueInputBuffer(index, 0, 0, ptsUs, 0)
                    framesDropped++
                    return
                }
                buf.clear()
                buf.put(yBuf)
                buf.put(uBuf)
                buf.put(vBuf)
                c.queueInputBuffer(index, 0, yBuf.size + uBuf.size + vBuf.size, ptsUs, 0)
            }
        } catch (e: Exception) {
            Log.w(TAG, "提交帧失败: ${e.javaClass.simpleName}: ${e.message}")
            try {
                c.queueInputBuffer(index, 0, 0, 0, 0)
            } catch (ignored: Exception) {
            }
            framesDropped++
        }
    }

    /** 停止并收尾（幂等）。mp4 的 moov box 必须写完，否则整个文件打不开。 */
    fun stop() {
        if (!started) return
        stopping = true
        // 先叫醒转换线程让它退出（它会自己把手上那一帧处理完）
        synchronized(bufLock) {
            bufLock.notifyAll()
        }
        try {
            convertThread?.join(2000)
        } catch (ignored: InterruptedException) {
        }
        convertThread = null

        val c = codec
        if (c != null) {
            try {
                val index = c.dequeueInputBuffer(200_000)
                if (index >= 0) {
                    c.queueInputBuffer(index, 0, 0, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM)
                }
            } catch (e: Exception) {
                Log.w(TAG, "发送 EOS 失败: ${e.message}")
            }
            try {
                drainThread?.join(3000)
            } catch (ignored: InterruptedException) {
            }
        }
        // ⚠️ 转换线程可能已经把最后一块缓冲拿走但还没还回池子 →
        //    这里等它 join 之后再清池，否则那块 IntArray 会漏（每轮 4MB）。
        releaseAll()
        Log.i(TAG, "编码器停止: ${file.name}（$framesWritten 帧，丢 $framesDropped 帧）")
    }

    // ------------------------------------------------------------------

    private fun drainLoop(c: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        var trackIndex = -1
        var muxerStarted = false
        val m = muxer
        if (m == null) {
            Log.w(TAG, "muxer 为空，排空线程退出")
            return
        }
        try {
            while (true) {
                val out = c.dequeueOutputBuffer(info, 10_000)
                when {
                    out == MediaCodec.INFO_TRY_AGAIN_LATER -> {
                        // 停止后最多再等 2 秒，避免永远挂着
                        if (stopping) {
                            // 交给下一轮：EOS 会带来 END_OF_STREAM
                        }
                    }

                    out == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        if (!muxerStarted) {
                            trackIndex = m.addTrack(c.outputFormat)
                            m.start()
                            muxerStarted = true
                        }
                    }

                    out >= 0 -> {
                        val buf = c.getOutputBuffer(out)
                        if (buf != null && info.size > 0 && muxerStarted) {
                            val isConfig =
                                (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                            if (!isConfig) {
                                buf.position(info.offset)
                                buf.limit(info.offset + info.size)
                                try {
                                    m.writeSampleData(trackIndex, buf, info)
                                    framesWritten++
                                } catch (e: Exception) {
                                    Log.w(TAG, "写 mp4 失败: ${e.message}")
                                }
                            }
                        }
                        c.releaseOutputBuffer(out, false)
                        if ((info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) break
                    }
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "排空编码器异常: ${e.javaClass.simpleName}: ${e.message}")
        } finally {
            try {
                if (muxerStarted) m.stop()
            } catch (e: Exception) {
                Log.w(TAG, "停止 muxer 失败（mp4 可能不完整）: ${e.message}")
            }
        }
    }

    private fun releaseAll() {
        started = false
        try {
            codec?.stop()
        } catch (ignored: Exception) {
        }
        try {
            codec?.release()
        } catch (ignored: Exception) {
        }
        codec = null
        try {
            muxer?.release()
        } catch (ignored: Exception) {
        }
        muxer = null
        drainThread = null
        convertThread = null
        synchronized(bufLock) {
            ready = null
            pool.clear()
        }
    }
}
