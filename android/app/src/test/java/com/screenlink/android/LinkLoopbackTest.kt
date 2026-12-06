package com.screenlink.android

import com.screenlink.android.protocol.FrameReader
import com.screenlink.android.protocol.MsgType
import com.screenlink.android.protocol.PayloadReader
import com.screenlink.android.protocol.PayloadWriter
import com.screenlink.android.protocol.buildFrame
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Test
import java.io.OutputStream
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * 通过真实 TCP 回环验证协议帧的读写（模拟 Windows 端 <-> Android 端握手）。
 */
class LinkLoopbackTest {

    @Test
    fun `握手时序与服务端应答`() {
        val server = ServerSocket(0)
        val port = server.localPort
        val serverDone = CountDownLatch(1)
        val readyLatch = CountDownLatch(1)
        val helloAckLatch = CountDownLatch(1)
        val pongLatch = CountDownLatch(1)
        val frameLatch = CountDownLatch(1)

        var receivedWidth = 0
        var receivedHeight = 0
        var receivedFrameSize = 0

        // ---- 服务端线程（模拟 ScreenLinkService 的会话处理）----
        val serverThread = Thread {
            try {
                server.accept().use { socket ->
                    val out = socket.getOutputStream()
                    // 连接建立后先发 Ready
                    out.write(
                        buildFrame(
                            MsgType.READY,
                            PayloadWriter().u32(1).utf8("TestTablet").toByteArray()
                        )
                    )
                    out.flush()
                    readyLatch.countDown()

                    val reader = FrameReader(socket.getInputStream())
                    while (true) {
                        val frame = reader.readFrame() ?: break
                        when (frame.type) {
                            MsgType.HELLO -> {
                                val r = PayloadReader(frame.payload)
                                r.u32(); r.u32() // version / flags
                                out.write(
                                    buildFrame(
                                        MsgType.HELLO_ACK,
                                        PayloadWriter().u32(1).toByteArray()
                                    )
                                )
                                out.flush()
                                helloAckLatch.countDown()
                            }

                            MsgType.STREAM_CONFIG -> {
                                val r = PayloadReader(frame.payload)
                                receivedWidth = r.u32().toInt()
                                receivedHeight = r.u32().toInt()
                            }

                            MsgType.VIDEO_FRAME -> {
                                receivedFrameSize = frame.payload.size
                                frameLatch.countDown()
                            }

                            MsgType.PING -> {
                                val id = PayloadReader(frame.payload).u32()
                                out.write(
                                    buildFrame(MsgType.PONG, PayloadWriter().u32(id).toByteArray())
                                )
                                out.flush()
                                pongLatch.countDown()
                            }

                            MsgType.BYE -> break
                        }
                    }
                }
            } catch (e: Exception) {
                e.printStackTrace()
            } finally {
                serverDone.countDown()
            }
        }
        serverThread.isDaemon = true
        serverThread.start()

        // ---- 客户端线程（模拟 Windows 端）----
        val clientThread = Thread {
            Socket("127.0.0.1", port).use { socket ->
                val out: OutputStream = socket.getOutputStream()
                // 分片写入，验证读端能处理不完整的帧
                val hello = buildFrame(
                    MsgType.HELLO,
                    PayloadWriter().u32(1).u32(1).toByteArray()
                )
                out.write(hello, 0, 3)
                out.flush()
                Thread.sleep(30)
                out.write(hello, 3, hello.size - 3)
                out.flush()

                val streamConfig = buildFrame(
                    MsgType.STREAM_CONFIG,
                    PayloadWriter()
                        .u32(1920).u32(1080).u32(30)
                        .u8(0).i32(0).i32(0)
                        .u32(1920).u32(1080)
                        .utf8("桌面")
                        .toByteArray()
                )
                out.write(streamConfig)
                out.flush()

                val accessUnit = ByteArray(64) { 0x11 }
                out.write(buildFrame(MsgType.VIDEO_FRAME, accessUnit))
                out.flush()

                out.write(buildFrame(MsgType.PING, PayloadWriter().u32(77).toByteArray()))
                out.flush()

                // 读取服务端应答
                val reader = FrameReader(socket.getInputStream())
                var gotPongId = -1L
                while (true) {
                    val f = reader.readFrame() ?: break
                    if (f.type == MsgType.PONG) {
                        gotPongId = PayloadReader(f.payload).u32()
                    }
                    if (gotPongId >= 0) break
                }
                assertEquals(77L, gotPongId)
            }
        }
        clientThread.isDaemon = true
        clientThread.start()

        assertEquals(true, readyLatch.await(5, TimeUnit.SECONDS))
        assertEquals(true, helloAckLatch.await(5, TimeUnit.SECONDS))
        assertEquals(true, frameLatch.await(5, TimeUnit.SECONDS))
        assertEquals(true, pongLatch.await(5, TimeUnit.SECONDS))

        assertEquals(1920, receivedWidth)
        assertEquals(1080, receivedHeight)
        assertEquals(64, receivedFrameSize)

        clientThread.join(5000)
        server.close()
        serverDone.await(2, TimeUnit.SECONDS)
    }
}
