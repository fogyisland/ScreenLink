package com.screenlink.android.session

import android.content.Context
import android.content.SharedPreferences
import android.util.Log

/**
 * 「连过的电脑」历史记录。
 *
 * 存在**平板本地的 SharedPreferences** 里（不是 Windows 端）——
 * 这是"这台平板常用哪几台电脑"的信息，跟着平板走才对。
 *
 * 用的是**独立的一份 prefs 文件**（`screenlink_history`），不跟
 * `screenlink`（服务配置）混在一起：
 * 两个用途不同的东西各写各的文件，就不会互相覆盖
 * （服务重启时会重写 `screenlink`，历史上被抹掉这种事很冤）。
 */
class ConnectionHistory(context: Context) {

    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    /** 读出全部历史（最近用的在前）。 */
    fun list(): List<HistoryEntry> {
        val raw = try {
            prefs.getString(KEY_ENTRIES, null)
        } catch (e: Exception) {
            Log.w(TAG, "读取历史失败: ${e.message}")
            null
        }
        return HistoryCodec.decode(raw)
    }

    /** 记一条（连上了就记），返回合并后的完整列表。 */
    fun remember(entry: HistoryEntry): List<HistoryEntry> {
        val merged = HistoryCodec.merge(list(), entry)
        persist(merged)
        return merged
    }

    /** 删掉一条。 */
    fun remove(host: String, port: Int): List<HistoryEntry> {
        val left = HistoryCodec.remove(list(), host, port)
        persist(left)
        return left
    }

    /** 全部清掉。 */
    fun clear() {
        try {
            prefs.edit().remove(KEY_ENTRIES).apply()
        } catch (e: Exception) {
            Log.w(TAG, "清空历史失败: ${e.message}")
        }
    }

    private fun persist(entries: List<HistoryEntry>) {
        try {
            prefs.edit().putString(KEY_ENTRIES, HistoryCodec.encode(entries)).apply()
        } catch (e: Exception) {
            Log.w(TAG, "保存历史失败: ${e.message}")
        }
    }

    private companion object {
        const val TAG = "ConnectionHistory"
        const val PREFS_NAME = "screenlink_history"
        const val KEY_ENTRIES = "entries"
    }
}
