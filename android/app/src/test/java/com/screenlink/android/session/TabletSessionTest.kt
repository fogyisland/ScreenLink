package com.screenlink.android.session

import com.screenlink.android.protocol.DisplayEntry
import com.screenlink.android.protocol.SessionEntry
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * [TabletSession] 的状态容器行为。
 *
 * M1 是纯重构（`sessions` 里只有 1 个），所以这里重点守住一条：
 * **新连接必须把上一条链路留下的残留清干净** —— 尤其是 `selectedDisplayIndex`，
 * 它是进程级的，残留会让用户勾「主屏」时被幂等判断吃掉、点了没反应。
 */
class TabletSessionTest {

    @Test
    fun newSessionHasSaneDefaults() {
        val s = TabletSession(id = 1)

        assertEquals(1, s.id)
        assertEquals(-1, s.selectedDisplayIndex)
        assertEquals(0, s.streamWidth)
        assertEquals(0, s.streamHeight)
        assertEquals("", s.sourceTitle)
        assertEquals("", s.remoteAddress)
        assertTrue(s.availableDisplays.isEmpty())
        assertTrue(s.availableSessions.isEmpty())
        assertFalse(s.fileTransferActive)
        assertFalse(s.inputUnavailable)
        assertFalse(s.noPictureState)
        assertFalse(s.secureDesktopState)
        assertNull(s.surface)
    }

    @Test
    fun resetClearsDisplaySelection() {
        val s = TabletSession(id = 2)
        s.selectedDisplayIndex = 0
        s.availableDisplays = listOf(
            DisplayEntry(0, "\\\\.\\DISPLAY1", 0, 0, 1920, 1080, true)
        )

        s.resetForNewConnection()

        assertEquals("新连接必须归零显示器序号（否则幂等判断会吃掉用户的点击）",
            -1, s.selectedDisplayIndex)
        assertTrue("显示器列表也是上一台机器的，必须清空", s.availableDisplays.isEmpty())
    }

    @Test
    fun resetClearsWindowsStateFlags() {
        val s = TabletSession(id = 3)
        s.inputUnavailable = true
        s.noPictureState = true
        s.secureDesktopState = true
        s.cadFailedState = true
        s.cadEvent = 123456L
        s.currentSessionId = 7
        s.availableSessions = listOf(SessionEntry(7, "Console", true))

        s.resetForNewConnection()

        assertFalse("上一台的输入不可用状态不能带过来", s.inputUnavailable)
        assertFalse("上一台的黑屏状态不能带过来", s.noPictureState)
        assertFalse("上一台的安全桌面状态不能带过来", s.secureDesktopState)
        assertFalse(s.cadFailedState)
        assertEquals(0L, s.cadEvent)
        assertEquals("会话 id 是那台机器的，必须归零", 0, s.currentSessionId)
        assertTrue(s.availableSessions.isEmpty())
    }

    @Test
    fun resetDoesNotTouchStreamParams() {
        // 分辨率/码率是 StreamConfig 到了才会重设的，reset 不该越俎代庖 ——
        // 否则重连瞬间界面会先闪一下 0x0（解码器尺寸跳变）。
        val s = TabletSession(id = 4)
        s.streamWidth = 1920
        s.streamHeight = 1080
        s.videoBitrate = 6_000_000
        s.sourceTitle = "整个桌面"

        s.resetForNewConnection()

        assertEquals(1920, s.streamWidth)
        assertEquals(1080, s.streamHeight)
        assertEquals(6_000_000, s.videoBitrate)
        assertEquals("整个桌面", s.sourceTitle)
    }

    @Test
    fun resetKeepsSurfaceAndTransferState() {
        // Surface 是界面管的、文件传输是独立的 —— reset 不该碰。
        val s = TabletSession(id = 5)
        s.fileTransferActive = true

        s.resetForNewConnection()

        assertTrue("reset 不该中断进行中的文件传输", s.fileTransferActive)
    }

    // ------------------------------------------------------------------
    // M2：多链路
    // ------------------------------------------------------------------

    @Test
    fun eachSessionHasItsOwnState() {
        // 两路各自的分辨率/标题/显示器列表互不影响 —— 这是多实例成立的底线。
        // 早先这些都是服务级的字段，两台 Windows 一连上就互相覆盖。
        val a = TabletSession(id = 1, host = "192.168.31.10", port = 5000)
        val b = TabletSession(id = 2, host = "192.168.31.20", port = 5000)

        a.streamWidth = 1920
        a.streamHeight = 1080
        a.sourceTitle = "书房主机"
        a.videoBitrate = 6_000_000
        a.selectedDisplayIndex = 0
        a.secureDesktopState = true

        b.streamWidth = 1280
        b.streamHeight = 720
        b.sourceTitle = "办公机"
        b.videoBitrate = 3_000_000
        b.selectedDisplayIndex = -1
        b.inputUnavailable = true

        assertEquals(1920, a.streamWidth)
        assertEquals(1280, b.streamWidth)
        assertEquals("书房主机", a.sourceTitle)
        assertEquals("办公机", b.sourceTitle)
        assertEquals(0, a.selectedDisplayIndex)
        assertEquals(-1, b.selectedDisplayIndex)
        assertTrue("A 的安全桌面不该污染 B", b.secureDesktopState.not())
        assertTrue("B 的输入不可用不该污染 A", a.inputUnavailable.not())
    }

    @Test
    fun fileTransferIsPerSession() {
        // 协议没有传输 id，两路共用一个 fileTransferActive 会变成
        // "给 A 发文件时 B 也发不了"，更糟的是两路同时收会把 Chunk 写进同一个 .part。
        val a = TabletSession(id = 1)
        val b = TabletSession(id = 2)

        a.fileTransferActive = true

        assertTrue(a.fileTransferActive)
        assertFalse("一路在传文件不该挡住另一路", b.fileTransferActive)
        assertTrue("接收缓冲也要各一份", a.fileTransferLock !== b.fileTransferLock)
    }

    @Test
    fun clearTransferOnDisconnectResetsEverything() {
        val s = TabletSession(id = 1)
        s.fileTransferActive = true
        s.pendingSentFileName = "a.bin"
        s.pendingSendSeq = 7
        s.receivingFileName = "b.bin"
        s.receivingFileBytes = 123
        s.receivingReqId = "req"
        s.receivingFailed = 999   // 随便一个非 0 值（真实值是 R.string.file_err_*）

        s.clearTransferOnDisconnect()

        assertFalse("断线后必须复位传输标志，否则文件面板永远卡在「传输中」", s.fileTransferActive)
        assertNull(s.pendingSentFileName)
        assertEquals("发送序号也要清零（否则旧超时定时器会命中新传输）", 0L, s.pendingSendSeq)
        assertNull(s.receivingFileName)
        assertEquals(0L, s.receivingFileBytes)
        assertEquals("", s.receivingReqId)
        assertEquals(
            "失败原因也要清 —— 否则下一条 FAIL_END 会拿上一轮的旧原因上屏",
            0, s.receivingFailed
        )
    }

    @Test
    fun receivingFailedDefaultsToZero() {
        // 0 = 没失败。FILE_END 靠它区分「按失败回执」和「按成功落盘」。
        assertEquals(0, TabletSession(id = 1).receivingFailed)
    }

    @Test
    fun tagShowsIdAndHost() {
        // 日志里要能一眼分辨是哪一路（有两台机器时，光看地址不够，
        // 序号是界面和日志之间的锚点）
        assertEquals("[#1]", TabletSession(id = 1).tag)
        assertEquals("[#2 192.168.31.20]", TabletSession(id = 2, host = "192.168.31.20").tag)
    }
}
