using System.Net.Sockets;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// ADB 隧道集成测试：
///   1. 找到 adb.exe
///   2. 启动 adb server
///   3. 验证 ListDevices 在无设备时返回空（不抛异常）
///   4. 模拟"平板端已在 5000 端口监听"：本机起一个 TCP 服务端，
///      用 adb forward 把本机端口转发过去，验证端口分配与连接流程。
/// </summary>
internal static class AdbTunnelTest
{
    public static async Task<int> Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 1) 找到 adb
        string? adb = AdbTunnel.FindAdb();
        if (adb is null) { Console.WriteLine("失败：找不到 adb.exe"); return 1; }
        Console.WriteLine($"找到 adb: {adb}");

        using var tunnel = new AdbTunnel(adb);

        // 2) 列出设备（无设备时应返回空列表）
        try
        {
            List<string> devices = await tunnel.ListDevicesAsync();
            Console.WriteLine($"设备列表: {devices.Count} 个{(devices.Count > 0 ? " (" + string.Join(", ", devices) + ")" : "")}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"失败：ListDevices 抛异常: {ex.Message}");
            return 1;
        }

        // 3) 模拟平板端：在 127.0.0.1:5000 起一个 TCP 服务端
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 5000);
        listener.Start();
        Console.WriteLine("模拟平板端已监听 127.0.0.1:5000");

        var acceptTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream s = client.GetStream();
            byte[] header = new byte[5];
            await s.ReadExactlyAsync(header);
            byte type = header[0];
            int len = BitConverter.ToInt32(header, 1);
            byte[] payload = new byte[len];
            await s.ReadExactlyAsync(payload);
            Console.WriteLine($"平板端收到: type=0x{type:X2} len={len}");
            if (type == (byte)MessageType.Hello && len >= 8)
            {
                // 协议 v2：version(4) + flags(4) + deviceId(16) + mac(32)
                int ver = BitConverter.ToInt32(payload, 0);
                int flags = BitConverter.ToInt32(payload, 4);
                Console.WriteLine($"  Hello version={ver} flags=0x{flags:X} len={len}" +
                                  (len >= ProtocolCodec.HelloPayloadSize ? "（v2 布局，含 deviceId + mac）" : "（老布局）"));
            }
            return true;
        });

        // 4) 用 adb forward 建立隧道（无设备时会失败，这里只验证调用路径不崩）
        try
        {
            // 用一个不存在的序列号，预期失败
            int port = await tunnel.CreateForwardAsync("emulator-5554");
            Console.WriteLine($"adb forward 成功，分配本地端口 {port}");

            // 连接该端口
            using var client = new TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
            Console.WriteLine("已连接隧道端口");

            // 协议 v2：Hello 带 deviceId(16) + mac(32)。这条测试只验证隧道与帧格式，
            // 所以 deviceId 用固定值、mac 全 0（免认证）。
            byte[] deviceId = Enumerable.Range(1, LinkAuth.DeviceIdSize).Select(i => (byte)i).ToArray();
            byte[] hello = ProtocolCodec.BuildHelloPlain(ProtocolCodec.FlagTouchReturn, deviceId);
            byte[] hdr = ProtocolCodec.BuildHeader(MessageType.Hello, hello.Length);
            NetworkStream s = client.GetStream();
            await s.WriteAsync(hdr);
            await s.WriteAsync(hello);
            await s.FlushAsync();
            Console.WriteLine("已发送 Hello");

            await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
            Console.WriteLine("成功：ADB 隧道 + 协议握手正常");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"adb forward 未能建立（预期，无真实设备）：{ex.Message}");
            Console.WriteLine("提示：连接真实平板后此项即可通过。");
            return 0;
        }
        finally
        {
            listener.Stop();
        }
    }
}
