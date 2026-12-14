package com.screenlink.android.ui

/**
 * 服务端状态快照，Activity 用它刷新界面上的状态栏。
 */
data class LinkState(
    /** 阶段 */
    val phase: Phase = Phase.IDLE,
    /** 平板设备名 */
    val deviceName: String = "",
    /** Windows 端地址 */
    val remote: String = "",
    /** 流分辨率（以解码器实际输出为准） */
    val width: Int = 0,
    val height: Int = 0,
    /** 解码帧率 */
    val fps: Int = 0,
    /** 最近一帧的延迟（从收到数据到渲染完成，毫秒） */
    val latencyMs: Float = 0f,
    /** 解码耗时（毫秒） */
    val decodeMs: Float = 0f,
    /** 码率（bps） */
    val bitrate: Int = 0,
    /** GOP 时长（秒） */
    val gopSeconds: Int = 0,
    /** 源窗口/桌面标题 */
    val title: String = "",
    /** 附加提示信息 */
    val message: String = "",
    /**
     * Windows 端当前无法注入输入（RDP 会话断开等）。
     * 这时平板上的点击不会有任何反应，界面必须明确告诉用户原因。
     */
    val inputUnavailable: Boolean = false,
    /**
     * Windows 端采集不到画面（物理控制台会话没人登录时就是这个状态）。
     * 链路是通的，但没有帧可发 —— 必须告诉用户，否则只能对着黑屏猜。
     */
    val noPicture: Boolean = false,
    /**
     * Windows 端停在登录界面（安全桌面）。
     *
     * Windows 禁止向安全桌面注入输入（SendInput → ACCESS_DENIED），
     * 所以平板上的点击和按键都**不会生效** —— 必须明确提示。
     */
    val secureDesktop: Boolean = false,
    /** 视频被放大的倍数（>1 表示源分辨率小于屏幕，会发虚） */
    val upscale: Float = 1f
) {
    enum class Phase {
        /** 未启动 */
        IDLE,

        /** 正在监听协议端口（ProtocolPorts.TCP），等待 Windows 连接 */
        LISTENING,

        /** 平板正在主动连接 Windows（手动连接） */
        CONNECTING,

        /** 已建立 TCP 连接，等待握手 */
        CONNECTED,

        /** 正在接收/解码视频 */
        STREAMING,

        /** 出错 */
        ERROR
    }
}
