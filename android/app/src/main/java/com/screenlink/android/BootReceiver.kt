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
        // ⚠️ 只认 BOOT_COMPLETED。
        //
        // 以前还认 QUICKBOOT_POWERON / com.htc.intent.action.QUICKBOOT_POWERON，
        // 但那两个**不是系统保护广播** —— 任意 App 都能显式发给本 Receiver，
        // 于是能在用户不知情时把服务拉起来（网络模式下 = 把 0.0.0.0:5000 打开）。
        // 它们已经从 manifest 里删掉了，这里也一并去掉（小米平板本来就不发）。
        if (intent.action != Intent.ACTION_BOOT_COMPLETED) {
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
