package com.screenlink.android

import android.content.Context
import android.util.Log
import java.io.File

/**
 * 「用户已手动退出」的标记。
 *
 * ## 为什么需要它
 *
 * Windows 端为了做到"插上 USB 就自动投屏"，每次重连前都会执行
 * `adb shell am start -n com.screenlink.android/.MainActivity`。
 *
 * 于是用户在平板上点「完全退出」之后：
 *   1. App 关掉、服务停掉、通知撤掉；
 *   2. Windows 端发现连接断了 → 重连 → **又把我拉起来了**。
 *
 * 用户看到的现象就是"退出了又自己弹回来"。
 *
 * ## 做法
 *
 * 退出时在**应用专属外部目录**写一个带时间戳的文件；
 * Windows 端在拉起应用前先问一句"用户是不是主动退出的"。
 *
 * * 用 `getExternalFilesDir()` 而不是内部存储 ——
 *   内部存储要用 `run-as` 读（要求 APK 可调试，release 版不行）；
 *   外部专属目录 `adb shell cat` 直接就能读，debug/release 都一样。
 * * 标记里存的是**时间戳**，Windows 端据此判断是否过期
 *   （万一标记删不掉，比如用户清了应用数据，还有个兜底时间）。
 *
 * 标记会在**用户手动打开 App** 时删掉 —— 那就是用户又想看投屏了。
 */
object QuitMarker {

    private const val TAG = "QuitMarker"
    private const val FILE_NAME = "quit.flag"

    /** 标记最长有效时间（毫秒）。超过就当没有标记，重新允许自动拉起。 */
    const val VALID_MS = 6L * 60 * 60 * 1000

    /** 标记文件在设备上的绝对路径（Windows 端要读同一个文件）。 */
    const val DEVICE_PATH = "/sdcard/Android/data/com.screenlink.android/files/$FILE_NAME"

    private fun file(context: Context): File? {
        return try {
            val dir = context.getExternalFilesDir(null) ?: return null
            File(dir, FILE_NAME)
        } catch (e: Exception) {
            Log.w(TAG, "取外部目录失败: ${e.message}")
            null
        }
    }

    /** 标记「用户已手动退出」。 */
    fun markQuit(context: Context) {
        try {
            val f = file(context) ?: return
            f.parentFile?.mkdirs()
            f.writeText(System.currentTimeMillis().toString())
            Log.i(TAG, "已标记「用户手动退出」: ${f.absolutePath}")
        } catch (e: Exception) {
            Log.w(TAG, "写退出标记失败: ${e.message}")
        }
    }

    /** 清掉标记（用户手动打开了 App = 又想看投屏了）。 */
    fun clear(context: Context) {
        try {
            val f = file(context) ?: return
            if (f.exists()) {
                f.delete()
                Log.i(TAG, "已清除「用户手动退出」标记")
            }
        } catch (e: Exception) {
            Log.w(TAG, "清除退出标记失败: ${e.message}")
        }
    }

    /** 标记是否存在且未过期（给本进程自检用；Windows 端是直接读文件）。 */
    fun isQuitRequested(context: Context): Boolean {
        return try {
            val f = file(context) ?: return false
            if (!f.exists()) return false
            val ts = f.readText().trim().toLongOrNull() ?: return false
            System.currentTimeMillis() - ts < VALID_MS
        } catch (e: Exception) {
            false
        }
    }
}
