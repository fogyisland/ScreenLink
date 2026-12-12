package com.screenlink.android.net

/**
 * 在线尝试次数限制（防暴力猜配对码）。
 *
 * 配对码只有 6 位数字（约 20 bit），如果对手能一直试，几小时就穷举完了。
 * 所以同一个电脑标识（`deviceId`）连续失败时**逐次拉长间隔**，
 * 超过 [HARD_LOCK_AFTER] 次直接锁 [HARD_LOCK_MS]。
 *
 * ⚠️ 这是**纯逻辑**，不碰时钟也不起定时器 —— 时间来源由构造参数注入，
 *    这样 JVM 单测能精确控制"过了多久"，不用 sleep。
 *
 * ⚠️ 必须与 Windows 侧 `LinkAuthThrottle.cs` 的**语义**一致（间隔序列、阈值）；
 *    两端各限各的，不共享状态。
 */
class LinkAuthThrottle(
    private val now: () -> Long = { System.currentTimeMillis() },
) {

    /** 第 n 次连续失败后要等多久才能再试（n 从 1 开始）。 */
    private fun delayForFailure(n: Int): Long = when {
        n <= 0 -> 0L
        n <= DELAY_STEPS.size -> DELAY_STEPS[n - 1]
        else -> DELAY_STEPS.last()
    }

    private class Record(
        var consecutiveFailures: Int = 0,
        /** 下一次允许尝试的时间点。 */
        var allowedAt: Long = 0L,
        /** 硬锁到期时间点（0 = 没锁）。 */
        var lockedUntil: Long = 0L,
    )

    private val records = HashMap<String, Record>()

    /** 这台电脑现在被锁着吗（且锁还没到期）。 */
    fun isLocked(deviceId: String): Boolean {
        val r = synchronized(records) { records[deviceId] } ?: return false
        val t = now()
        if (r.lockedUntil > t) return true
        if (r.lockedUntil != 0L && r.lockedUntil <= t) {
            // 硬锁过期 → 清零重新开始（而不是让对手马上又有 8 次机会：
            // 保留 1 次失败计数，下一次失败立刻重新进入退避）
            synchronized(records) {
                r.lockedUntil = 0L
                r.consecutiveFailures = 1
                r.allowedAt = t + delayForFailure(1)
            }
        }
        return false
    }

    /** 还要等多久才能再试（毫秒，0 = 现在就可以）。 */
    fun waitMs(deviceId: String): Long {
        val r = synchronized(records) { records[deviceId] } ?: return 0L
        val t = now()
        if (r.lockedUntil > t) return r.lockedUntil - t
        return (r.allowedAt - t).coerceAtLeast(0L)
    }

    /** 记一次失败。 */
    fun recordFailure(deviceId: String) {
        val t = now()
        synchronized(records) {
            val r = records.getOrPut(deviceId) { Record() }
            r.consecutiveFailures++
            if (r.consecutiveFailures >= HARD_LOCK_AFTER) {
                r.lockedUntil = t + HARD_LOCK_MS
            } else {
                r.allowedAt = t + delayForFailure(r.consecutiveFailures)
            }
        }
    }

    /** 记一次成功 → 全部清零。 */
    fun recordSuccess(deviceId: String) {
        synchronized(records) { records.remove(deviceId) }
    }

    /** 清掉所有状态（切连接方式 / 用户手动重试时用）。 */
    fun clear() {
        synchronized(records) { records.clear() }
    }

    private companion object {
        /**
         * 连续失败 1..7 次后的等待时间（毫秒）：1s, 2s, 4s, 8s, 16s, 30s, 30s。
         *
         * 前几次短，是因为用户手输错了要能立刻改（打错一位很常见）；
         * 到第 6 次开始封顶 30s —— 再长就变成"用户以为程序坏了"。
         */
        val DELAY_STEPS = longArrayOf(1_000, 2_000, 4_000, 8_000, 16_000, 30_000, 30_000)

        /** 连续失败到这个次数 → 硬锁。 */
        const val HARD_LOCK_AFTER = 8

        /** 硬锁时长（15 分钟）。 */
        const val HARD_LOCK_MS = 15L * 60L * 1_000L
    }
}
