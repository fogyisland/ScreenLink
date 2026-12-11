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
}
