package com.screenlink.android.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 恶意/畸形帧的健壮性验证（回归测试）。
 *
 * 这条链路的输入全部来自网络，**完全不可信**。
 * 以前 `parseSessionList` 直接 `ArrayList<SessionEntry>(count)`，
 * count 是对端直给的 u32 → 0x7FFFFFFF 直接 OutOfMemoryError。
 *
 * ⚠️ 而 OOM 是 **Error 不是 Exception**：
 *   `catch (e: Exception)` **抓不到** → 异常穿透 accept 线程，
 *   接收循环永久终止；而 `serverRunning` 标志还是 true，
 *   所以 `startServer()` / `resumeListening()` 都认为"一切正常"而不重启
 *   —— **一条畸形帧就能让投屏功能永久失效，只能杀进程**。
 *
 * 现在两处都修了：
 *   ① 协议层限幅 count（MAX_LIST_ENTRIES / MAX_BROWSE_ENTRIES）；
 *   ② acceptLoop 改 catch (Throwable)。
 * 这个测试守着 ① —— ② 在 ScreenLinkService 里，没有单测覆盖。
 */
class MalformedFrameTest {

    /** count = 0x7FFFFFFF 的会话列表负载。 */
    private fun sessionListWithHugeCount(): ByteArray {
        val w = PayloadWriter(64)
        w.u32(1)                       // current
        w.u32(0x7FFFFFFFu.toLong())    // count = 2147483647
        return w.toByteArray()
    }

    /** count = 0x7FFFFFFF 的显示器列表负载。 */
    private fun displayListWithHugeCount(): ByteArray {
        val w = PayloadWriter(64)
        w.u32(0x7FFFFFFFu.toLong())
        return w.toByteArray()
    }

    @Test
    fun `会话列表的超大 count 不会 OOM`() {
        val payload = sessionListWithHugeCount()
        try {
            val (current, list) = parseSessionList(payload)
            assertTrue("应当安全地返回空列表", list.isEmpty())
            assertEquals(1, current)
        } catch (e: OutOfMemoryError) {
            throw AssertionError("❌ count 未限幅 → OutOfMemoryError（接收线程会被打死且无法恢复）")
        } catch (e: NegativeArraySizeException) {
            throw AssertionError("❌ count 未限幅 → NegativeArraySizeException")
        }
    }

    @Test
    fun `显示器列表的超大 count 不会 OOM`() {
        val payload = displayListWithHugeCount()
        try {
            val list = parseDisplayList(payload)
            assertTrue("应当安全地返回空列表", list.isEmpty())
        } catch (e: OutOfMemoryError) {
            throw AssertionError("❌ count 未限幅 → OutOfMemoryError（接收线程会被打死且无法恢复）")
        } catch (e: NegativeArraySizeException) {
            throw AssertionError("❌ count 未限幅 → NegativeArraySizeException")
        }
    }

    @Test
    fun `负数 count 不会崩`() {
        // u32 的 0xFFFFFFFF 转成 Int 是 -1
        val w = PayloadWriter(64)
        w.u32(0xFFFFFFFFL)
        try {
            assertTrue(parseDisplayList(w.toByteArray()).isEmpty())
        } catch (e: OutOfMemoryError) {
            throw AssertionError("❌ 负 count 未处理 → OutOfMemoryError")
        } catch (e: Exception) {
            // 抛普通异常也比 OOM 好
        }
    }

    @Test
    fun `截断的会话列表不会崩`() {
        val full = sessionListWithHugeCount()
        for (cut in 0 until full.size) {
            try {
                parseSessionList(full.copyOfRange(0, cut))
            } catch (e: OutOfMemoryError) {
                throw AssertionError("❌ 截断到 $cut 字节时 OOM")
            } catch (e: Exception) {
                throw AssertionError("❌ 截断到 $cut 字节时抛了 ${e.javaClass.simpleName}")
            }
        }
    }

    @Test
    fun `截断的目录列表不会崩`() {
        val w = PayloadWriter(64)
        w.u32(3)             // count = 3
        w.utf8("name")
        w.u32(100)
        w.u8(0)
        w.u64(12345)
        val full = w.toByteArray()
        for (cut in 0 until full.size) {
            try {
                parseFileListResp(full.copyOfRange(0, cut))
            } catch (e: OutOfMemoryError) {
                throw AssertionError("❌ 截断到 $cut 字节时 OOM")
            } catch (e: Exception) {
                throw AssertionError("❌ 截断到 $cut 字节时抛了 ${e.javaClass.simpleName}")
            }
        }
    }
}
