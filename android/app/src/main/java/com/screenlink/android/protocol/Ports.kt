package com.screenlink.android.protocol

/**
 * 网络端口的**唯一出处**。
 *
 * 为什么单独抽出来
 * ---------------
 * 以前 `5000` 这个数字散落在 4 个地方（服务端监听、手填地址的默认端口、
 * 历史记录显示、会话地址显示），`5001` 又在 `ScreenLinkService` 里另写一份。
 * 改端口时只要漏掉一处，就会出现"连得上但界面上显示另一个端口"
 * 或者"端口转发填对了却连到 5000"这种极难排查的问题 —— 数字必须只有一处。
 *
 * ⚠️ `TCP` **必须**和 Windows 端
 *    `ScreenLink.Windows.Core.Configuration.ServiceOptions.Port` 一致；
 *    `DISCOVERY` 必须和 `ServiceOptions.DiscoveryPort` 一致。
 *    两端没有共享代码，这条一致性只能靠这份注释 + 两边的常量名对齐来守。
 *
 * ⚠️ 为什么是 50000 而不是 5000：5000 是最常见的"随便挑一个"端口，
 *    平板上跑着别的软件（本地调试服务、模拟器…）占用它的概率不低，
 *    占用之后的现象是**连不上**。50000 这种高位端口几乎不会撞车。
 *    （电脑端可以在设置界面里改，两端必须一致。）
 *
 * ⚠️ 本文件**故意不 import 任何东西**（尤其不碰 android.*）：
 *    `session/HistoryEntry.kt`、`session/SessionSummary.kt`、`net/HostPort.kt`
 *    都要引它，而那些文件在 JVM 单元测试里要能直接跑。
 */
object ProtocolPorts {

    /**
     * 平板 TCP 监听端口，也是平板主动连 Windows 时的**默认**目标端口。
     *
     * USB 模式 = `adb forward` 转出来的本地端口（目标端口是这个）；
     * WiFi 模式 = 局域网直连。
     *
     * ⚠️ 2026-12-24 从 5000 改成 **50000**（5000 太容易和别的软件撞车）。
     */
    const val TCP = 50000

    /**
     * 局域网自动发现的 UDP 端口（Windows 广播探测，平板回应）。
     *
     * 只在 WiFi 模式下用；USB 模式完全不走这条链路。
     *
     * ⚠️ 2026-12-24 从 5001 改成 **50001**（跟着 TCP 端口一起挪，避免撞车）。
     */
    const val DISCOVERY = 50001
}
