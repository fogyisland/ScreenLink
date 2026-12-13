package com.screenlink.android.record

/**
 * 操作日志的**全局出口**。
 *
 * 为什么要有这个东西：操作日志的写入点全在 [com.screenlink.android.ScreenLinkService]
 * （触摸 / 按键 / 文本 / CAD / 远程登录都在那儿发），
 * 而录制必须绑在 Activity 上（应用内录屏要抓 Activity 的窗口，服务没有窗口）。
 * 两边都得拿到同一个 [RecorderLog]，又不想让它们互相持有引用
 * （Activity 会被重建、服务活得比它久），所以在这里放一个只读的槽位。
 *
 * 没在录制时 [log] 是 null → [write] 是**空操作**。
 * 触摸 Move 一秒几十条，这个判断必须便宜。
 */
object RecordSink {

    @Volatile
    var log: RecorderLog? = null

    fun write(kind: String, detail: String) {
        log?.write(kind, detail)
    }

    val active: Boolean get() = log != null
}
