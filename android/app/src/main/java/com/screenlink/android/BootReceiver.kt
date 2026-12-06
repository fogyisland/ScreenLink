package com.screenlink.android

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Build
import android.util.Log

/**
 * 开机自启：平板重启后自动把投屏服务拉起来。
 *
 * 为什么要这个：
 *
 * * 投屏是「插上 USB 就该能用」的场景 —— 平板重启完，
 *   如果没人手动点图标，服务就没起来，Windows 端连不上；
 * * Windows 端虽然会在 USB 接入时用 `adb shell am start` 拉起 App，
 *   但那要等 Windows 端先起来；平板单独用（比如先在平板上敲键盘）时就不行了。
 *
 * ⚠️ MIUI 还有一层「自启动管理」：系统设置 → 应用管理 → 自启动，
 *    默认可能是关的，需要用户手动允许一次（代码里没法绕过）。
 */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED &&
            intent.action != "android.intent.action.QUICKBOOT_POWERON" &&
            intent.action != "com.htc.intent.action.QUICKBOOT_POWERON"
        ) {
            return
        }

        Log.i("BootReceiver", "开机启动 ScreenLink 服务")
        try {
            val svc = Intent(context, ScreenLinkService::class.java)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(svc)
            } else {
                context.startService(svc)
            }
        } catch (e: Throwable) {
            Log.e("BootReceiver", "开机启动失败", e)
        }
    }
}
