package com.screenlink.android.record

import android.os.SystemClock
import java.io.File
import java.io.FileOutputStream
import java.io.OutputStreamWriter
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * 操作日志的**纯格式**（不碰文件 / 时钟，可以在 JVM 单测里断言）。
 *
 * 为什么要单独抽出来：日志是给"回看别人干了什么"用的，
 * 时间戳和转义一旦写错，读起来就是灾难 ——
 * 换行没转义会让**一条操作变成两行**（甚至伪造出"登录密码: xxx"这种假记录），
 * 时间戳格式不一致则没法对着视频拖进度条。
 */
object RecorderLogFormat {

    /**
     * 相对时间戳：`mm:ss.SSS`（超过 1 小时变成 `H:mm:ss.SSS`）。
     *
     * 用**相对录制开始**的时间，而不是绝对钟点：
     * 视频播放器显示的也是相对时间，两者能直接对上，回看时不用心算。
     */
    fun stamp(elapsedMs: Long): String {
        val ms = if (elapsedMs < 0) 0 else elapsedMs
        val totalSec = ms / 1000
        val milli = ms % 1000
        val sec = totalSec % 60
        val min = (totalSec / 60) % 60
        val hour = totalSec / 3600
        return if (hour > 0) {
            String.format(Locale.US, "%d:%02d:%02d.%03d", hour, min, sec, milli)
        } else {
            String.format(Locale.US, "%02d:%02d.%03d", min, sec, milli)
        }
    }

    /**
     * 一段任意文本 → 单行可读安全的形式。
     *
     * 换行 / 回车 / 制表符一律转成可见的 `\n` `\r` `\t`，
     * 其余控制字符（<0x20）转成 `\xNN`。
     * 这样对端注入的文本永远不会把日志**劈成多条**。
     */
    fun escape(text: String): String {
        val sb = StringBuilder(text.length + 8)
        for (ch in text) {
            when {
                ch == '\n' -> sb.append("\\n")
                ch == '\r' -> sb.append("\\r")
                ch == '\t' -> sb.append("\\t")
                ch.code < 0x20 -> sb.append(String.format(Locale.US, "\\x%02X", ch.code))
                else -> sb.append(ch)
            }
        }
        return sb.toString()
    }

    /** 一行日志：`[mm:ss.SSS] KIND detail`。 */
    fun line(elapsedMs: Long, kind: String, detail: String): String =
        "[" + stamp(elapsedMs) + "] " + kind + (if (detail.isEmpty()) "" else " " + detail)
}

/**
 * 与录制视频同名的操作日志（`.log`）。
 *
 * 线程安全：采集线程 / UI 线程 / 服务线程都可能写，内部加锁。
 * 写盘失败**只记一条 Android 日志**，绝不让录制本身因为日志失败而中断。
 */
class RecorderLog(
    private val file: File,
    private val videoName: String,
    private val onError: (String) -> Unit = {},
) {
    private val lock = Any()
    private var writer: OutputStreamWriter? = null
    private var startAt = 0L
    private var closed = false

    /** 已写入的条数（界面 / 收尾日志用）。 */
    var count: Int = 0
        private set

    val path: String get() = file.absolutePath

    /**
     * 建档并写文件头。
     *
     * @param elapsedBase 计时基准（[SystemClock.elapsedRealtime]），
     *   和视频里第一帧的时刻对齐（两者都是"开始录制"那一刻起算）。
     */
    fun open(elapsedBase: Long) {
        synchronized(lock) {
            startAt = elapsedBase
            try {
                writer = OutputStreamWriter(FileOutputStream(file, false), Charsets.UTF_8)
                val now = SimpleDateFormat("yyyy-MM-dd HH:mm:ss", Locale.US).format(Date())
                writer?.let { w ->
                    w.write("# ScreenLink 操作日志\n")
                    w.write("# 开始时间: $now\n")
                    w.write("# 视频文件: $videoName\n")
                    w.write("# 时间戳 = 距录制开始的时间（和视频进度对齐）\n")
                    w.write("# 坐标 = 相对视频画面内容的归一化值（0~1）；SCROLL 例外，y 是滚轮格数（负=向上）\n")
                    w.write("# 时间戳格式 mm:ss.SSS，超过 1 小时为 H:mm:ss.SSS\n")
                    w.flush()
                }
            } catch (e: Exception) {
                writer = null
                onError("创建操作日志失败: ${e.message}")
            }
        }
    }

    /** 现在距录制开始多少毫秒。 */
    fun elapsed(): Long = if (startAt == 0L) 0 else SystemClock.elapsedRealtime() - startAt

    /** 追加一条操作记录。 */
    fun write(kind: String, detail: String) {
        synchronized(lock) {
            if (closed) return
            val w = writer ?: return
            try {
                w.write(RecorderLogFormat.line(elapsed(), kind, detail))
                w.write("\n")
                w.flush()
                count++
            } catch (e: Exception) {
                onError("写操作日志失败: ${e.message}")
                // 出错就别再反复尝试 —— 磁盘满时每帧一条错误日志会淹掉真正的日志
                writer = null
            }
        }
    }

    /** 收尾（写一条结束语并关文件）。幂等。 */
    fun close(reason: String) {
        synchronized(lock) {
            if (closed) return
            val w = writer
            if (w != null) {
                try {
                    w.write(RecorderLogFormat.line(elapsed(), "REC", "停止录制${if (reason.isEmpty()) "" else "（$reason）"}，共 $count 条操作"))
                    w.write("\n")
                    w.flush()
                } catch (ignored: Exception) {
                }
            }
            closed = true
            writer = null
            try { w?.close() } catch (ignored: Exception) { }
        }
    }
}
