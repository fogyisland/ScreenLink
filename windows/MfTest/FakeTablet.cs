using System.Net;
using System.Net.Sockets;
using System.Text;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 假的平板端：用来验证**广播（多平板）**这条链路。
///
/// 为什么需要它：真机只有一台平板，没法验证"同时给多台平板推流"。
/// 这个假平板做两件事，模拟 Android 端的行为：
///   1. UDP 应答发现探测包（和 `LanDiscoveryResponder` 一样：谁问回谁）；
///   2. TCP 监听，接收 Windows 连过来的视频帧。
///
/// 它能证明的事：
///   * Windows 能**同时发现多台**平板（`DiscoverAllAsync` 收齐了）；
///   * 副屏平板真的收到了**流参数 + 视频帧**；
///   * 副屏连不上/掉线**不会影响**主平板。
///
/// 用法：`MfTest.exe faketablet [udpPort] [tcpPort] [秒数]`
/// </summary>
internal static class FakeTablet
{
    public static async Task<int> RunAsync(int udpPort = 5001, int tcpPort = 5010, int seconds = 30)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        int videoFrames = 0;
        int streamConfigs = 0;
        byte[]? lastFrame = null;
        int filesReceived = 0;
        string fileName = "";
        long fileSize = 0;
        long fileBytes = 0;

        // ---------- TCP 端：接收视频帧 ----------
        var listener = new TcpListener(IPAddress.Any, tcpPort);
        listener.Start();
        Console.WriteLine($"[假平板] TCP 监听 {tcpPort}");

        // 广播副屏是**网络链路**，Windows 一定要求配对认证 ——
        // 所以假平板必须拿真实配置里的配对码派生密钥，否则握手必然失败。
        var pairing = TestPairing.TryFromOptions();
        if (pairing is null)
            Console.WriteLine("[假平板] ⚠️ 读不到本机配对码/deviceId（配置没初始化？）—— 握手会失败");
        else
            Console.WriteLine($"[假平板] 已从本机配置加载配对密钥（配对码 {ScreenLink.Windows.Core.Protocol.LinkAuth.FormatCode(
                ScreenLink.Windows.Core.Configuration.OptionsStore.Load().PairingCode)}）");

        var tcpTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                client.NoDelay = true;
                Console.WriteLine("[假平板] Windows 已连进来");

                var stream = client.GetStream();

                // 协议 v2 握手：平板先发 Ready（带 nonce），然后收 Hello、回 HelloAck。
                if (pairing is not null)
                {
                    byte[]? devId = await TestPeerIo.RunTabletHandshakeAsync(stream, pairing.Value.Key,
                                                                            pairing.Value.Context.DeviceId);
                    if (devId is null)
                    {
                        Console.WriteLine("[假平板] 握手失败（配对码不一致？）");
                        return;
                    }
                }

                var header = new byte[5];
                while (true)
                {
                    if (!await ReadExactlyAsync(stream, header)) break;
                    var type = (MessageType)header[0];
                    int len = (int)BitConverter.ToUInt32(header, 1);
                    byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                    if (len > 0 && !await ReadExactlyAsync(stream, payload)) break;

                    switch (type)
                    {
                        case MessageType.Hello:
                            Console.WriteLine("[假平板] 收到 Hello（握手）");
                            break;
                        case MessageType.StreamConfig:
                            streamConfigs++;
                            Console.WriteLine($"[假平板] 收到 StreamConfig（{streamConfigs} 次）");
                            break;
                        case MessageType.VideoParams:
                            Console.WriteLine("[假平板] 收到 VideoParams");
                            break;
                        case MessageType.VideoFrame:
                            videoFrames++;
                            lastFrame = payload;
                            if (videoFrames % 30 == 0)
                                Console.WriteLine($"[假平板] 已收到 {videoFrames} 帧");
                            break;
                        case MessageType.SessionList:
                            Console.WriteLine("[假平板] 收到会话列表");
                            break;
                        case MessageType.DisplayList:
                            Console.WriteLine("[假平板] 收到显示器列表");
                            break;
                        case MessageType.FileBegin:
                        {
                            // 文件传输：记下名字和大小，开始收
                            int nameLen = payload[0] | (payload[1] << 8);
                            string fname = Encoding.UTF8.GetString(payload, 2, nameLen);
                            fileName = fname;
                            fileSize = 0;
                            fileBytes = 0;
                            for (int i = 0; i < 4; i++) fileSize |= payload[2 + nameLen + i] << (8 * i);
                            Console.WriteLine($"[假平板] 收到文件开始: {fname}（{fileSize} 字节）");
                            break;
                        }
                        case MessageType.FileChunk:
                            fileBytes += payload.Length;
                            break;
                        case MessageType.FileEnd:
                            Console.WriteLine($"[假平板] 文件收完: {fileName}（{fileBytes} 字节）");
                            filesReceived++;
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[假平板] TCP 结束: " + ex.Message);
            }
        });

        // ---------- UDP 端：应答发现探测 ----------
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, udpPort));
        udp.EnableBroadcast = true;
        Console.WriteLine($"[假平板] UDP 应答监听 {udpPort}（应答里说自己的端口是 {tcpPort}）");

        var reply = Encoding.UTF8.GetBytes(
            $"SCREENLINK-HERE/1\nname=假平板\nscreenlink={tcpPort}\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult r = await udp.ReceiveAsync(cts.Token);
                string text = Encoding.UTF8.GetString(r.Buffer);
                if (!text.Trim().StartsWith("SCREENLINK-DISCOVER/1")) continue;

                // 单播回源地址（和 Android 端一样）
                await udp.SendAsync(reply, r.RemoteEndPoint);
                Console.WriteLine($"[假平板] 收到探测包，已回应 {r.RemoteEndPoint}");
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }

        listener.Stop();
        try { await tcpTask; } catch { }

        Console.WriteLine($"\n=== 结果 ===");
        Console.WriteLine($"收到视频帧: {videoFrames}");
        Console.WriteLine($"收到流参数: {streamConfigs} 次");
        Console.WriteLine($"收到文件: {filesReceived} 个");
        Console.WriteLine($"最后一帧大小: {lastFrame?.Length ?? 0} 字节");

        bool ok = videoFrames > 0 && streamConfigs > 0;
        Console.WriteLine(ok ? "成功：副屏平板收到了画面。" : "失败：没收到画面。");
        return ok ? 0 : 1;
    }

    private static async Task<bool> ReadExactlyAsync(NetworkStream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset));
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }
}
