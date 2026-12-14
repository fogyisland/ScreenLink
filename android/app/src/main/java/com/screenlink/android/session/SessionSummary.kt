package com.screenlink.android.session

import com.screenlink.android.protocol.ProtocolPorts

/**
 * 一路连接的**对外快照**（给界面渲染列表用）。
 *
 * 为什么不让界面直接读 [TabletSession]：
 * - `TabletSession` 里有解码器、文件传输的输出流这些东西，
 *   暴露给界面等于把服务内部状态摊开，界面一不小心就能改坏；
 * - 界面只需要"名字、地址、分辨率、连上没有"这几项。
 */
data class SessionSummary(
    /** 会话序号（1..4）。 */
    val id: Int,

    /** 连的是哪台 Windows（IP 或主机名）。空 = 由 Windows 连进来的。 */
    val host: String = "",

    /** 目标端口（跨网段转发时可能不是 [ProtocolPorts.TCP]）。0 = 未知（Windows 连进来的）。 */
    val port: Int = 0,

    /** 采集源标题（Windows 报来的窗口/会话名）。 */
    val title: String = "",

    /** 画面分辨率。 */
    val width: Int = 0,

    /** 画面分辨率。 */
    val height: Int = 0,

    /** 实测帧率。 */
    val fps: Int = 0,

    /** 握手是否完成（收到过 HelloAck）。 */
    val connected: Boolean = false,

    /** 这一路是不是当前"聚焦"的（触摸/按键发给它）。 */
    val focused: Boolean = false,
) {
    /** 显示用地址：`host:port`；端口未知时只显示 host。 */
    val address: String
        get() = when {
            host.isEmpty() -> ""
            port <= 0 -> host
            port == ProtocolPorts.TCP -> host
            else -> "$host:$port"
        }
}
