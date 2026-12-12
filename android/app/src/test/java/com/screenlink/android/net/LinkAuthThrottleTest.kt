package com.screenlink.android.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 在线尝试限速。
 *
 * ⚠️ 语义必须和 Windows 侧 `LinkAuthThrottle.cs` 一致（间隔序列、硬锁阈值）——
 *    两端各限各的，用户在两端的体验应当相同。
 *
 * 时钟是注入的，所以这里不 sleep，直接"把时间拨过去"。
 */
class LinkAuthThrottleTest {

    /** 可随意拨动的假时钟。 */
    private class Clock(var now: Long = 1_000_000L) : () -> Long {
        override fun invoke(): Long = now
        fun advance(ms: Long) { now += ms }
    }

    private val dev = "112233445566778899AABBCCDDEEFF00"
    private val other = "FFEEDDCCBBAA99887766554433221100"

    @Test
    fun freshDeviceIsNotLimited() {
        val t = LinkAuthThrottle(Clock())
        assertFalse(t.isLocked(dev))
        assertEquals(0L, t.waitMs(dev))
    }

    @Test
    fun firstFailureWaitsOneSecond() {
        // 打错一位很常见，第一次失败只等 1 秒 —— 用户能立刻改。
        val clock = Clock()
        val t = LinkAuthThrottle(clock)
        t.recordFailure(dev)
        assertEquals(1_000L, t.waitMs(dev))
        clock.advance(999)
        assertTrue(t.waitMs(dev) > 0)
        clock.advance(1)
        assertEquals(0L, t.waitMs(dev))
        assertFalse(t.isLocked(dev))
    }

    @Test
    fun backoffDoublesThenCapsAtThirtySeconds() {
        // 1s, 2s, 4s, 8s, 16s, 30s, 30s
        val expected = longArrayOf(1_000, 2_000, 4_000, 8_000, 16_000, 30_000, 30_000)
        val clock = Clock()
        val t = LinkAuthThrottle(clock)
        for (i in expected.indices) {
            t.recordFailure(dev)
            assertEquals("第 ${i + 1} 次失败", expected[i], t.waitMs(dev))
            clock.advance(expected[i])   // 等够了再失败下一次
        }
    }

    @Test
    fun eighthFailureHardLocksForFifteenMinutes() {
        val clock = Clock()
        val t = LinkAuthThrottle(clock)
        repeat(7) {
            t.recordFailure(dev)
            clock.advance(31_000)
        }
        assertFalse("7 次还不该硬锁", t.isLocked(dev))

        t.recordFailure(dev)   // 第 8 次
        assertTrue("第 8 次必须硬锁", t.isLocked(dev))
        assertEquals(15 * 60 * 1_000L, t.waitMs(dev))

        // 锁里怎么试都还是锁
        repeat(5) { assertTrue(t.isLocked(dev)) }

        clock.advance(15 * 60 * 1_000L - 1)
        assertTrue(t.isLocked(dev))
        clock.advance(1)
        assertFalse("15 分钟后解锁", t.isLocked(dev))
    }

    @Test
    fun afterHardLockExpiresThrottleResumesAtFirstStep() {
        // 解锁后不该马上又给 7 次机会 —— 保留 1 次失败计数，
        // 下一次失败直接进第 2 档退避（2 秒），而不是"满血复活"。
        val clock = Clock()
        val t = LinkAuthThrottle(clock)
        repeat(8) {
            t.recordFailure(dev)
            clock.advance(31_000)
        }
        clock.advance(15 * 60 * 1_000L)
        assertFalse(t.isLocked(dev))
        assertEquals("解锁后回到第 1 档退避", 1_000L, t.waitMs(dev))

        clock.advance(1_000)
        t.recordFailure(dev)
        assertFalse("只是第 2 次失败，不该硬锁", t.isLocked(dev))
        assertEquals(2_000L, t.waitMs(dev))
    }

    @Test
    fun successClearsEverything() {
        val clock = Clock()
        val t = LinkAuthThrottle(clock)
        repeat(3) {
            t.recordFailure(dev)
            clock.advance(5_000)
        }
        t.recordFailure(dev)          // 第 4 次 → 退避 8 秒
        assertEquals(8_000L, t.waitMs(dev))

        t.recordSuccess(dev)
        assertEquals(0L, t.waitMs(dev))
        assertFalse(t.isLocked(dev))
        // 清干净后再失败应当是"第 1 次"
        t.recordFailure(dev)
        assertEquals(1_000L, t.waitMs(dev))
    }

    @Test
    fun devicesAreIsolated() {
        // A 被锁死不影响 B —— 否则一台坏掉的电脑能把所有配对都堵住。
        val t = LinkAuthThrottle(Clock())
        repeat(8) { t.recordFailure(dev) }
        assertTrue(t.isLocked(dev))
        assertFalse(t.isLocked(other))
        assertEquals(0L, t.waitMs(other))
    }

    @Test
    fun clearResetsAllDevices() {
        val t = LinkAuthThrottle(Clock())
        repeat(8) { t.recordFailure(dev) }
        repeat(8) { t.recordFailure(other) }
        t.clear()
        assertFalse(t.isLocked(dev))
        assertFalse(t.isLocked(other))
    }
}
