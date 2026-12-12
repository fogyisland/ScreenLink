using System.Net.Sockets;
using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 自动连接逻辑验证：
///   1. 模拟"平板端"在 5000 端口监听；
///   2. 启动会话（等价于程序启动即进入自动连接）；
///   3. 确认会自动建立连接并完成握手；
///   4. 断开"平板端"，确认会话进入重连等待而非崩溃。
/// </summary>
internal static class AutoConnectTest
{
    public static async Task<int> Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var pairing = TestPairing.Create();

        // 模拟平板端：接受连接 → 协议 v2 握手 → 保持连接
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 5097);
        listener.Start();
        Console.WriteLine("模拟平板端已监听 127.0.0.1:5097");

        var tabletTask = Task.Run(async () =>
        {
            try
            {
                using TcpClient c = await listener.AcceptTcpClientAsync();
                NetworkStream s = c.GetStream();

                byte[]? devId = await TestPeerIo.RunTabletHandshakeAsync(s, pairing.Key,
                                                                        pairing.Context.DeviceId);
                if (devId is null) { Console.WriteLine("平板端: 握手失败"); return; }
                Console.WriteLine($"平板端: 握手完成，Windows deviceId={Convert.ToHexString(devId)[..8]}…");

                // 保持连接一小段时间后主动断开，模拟拔线
                await Task.Delay(1500);
                c.Close();
                Console.WriteLine("平板端已断开（模拟拔线）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"平板端异常: {ex.Message}");
            }
        });

        // Windows 端：模拟 LinkSession 的自动连接
        int connectCount = 0;
        var states = new List<LinkState>();

        await using var link = TestPairing.NewLink();
        link.TouchReturnEnabled = true;
        link.StateChanged += s => { states.Add(s); Console.WriteLine($"  → 状态: {s}"); };

        bool connected = false;
        try
        {
            await link.ConnectAsync(5097);
            connectCount++;
            connected = true;
            Console.WriteLine("Windows 端已连接");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"连接失败: {ex.Message}");
        }

        await Task.Delay(2500);

        // 连接被平板端断开后，LinkSession 的接收循环应能感知
        Console.WriteLine($"\n状态序列: {string.Join(" → ", states)}");

        bool ok = connected && states.Contains(LinkState.Connected)
                          && states.Contains(LinkState.Disconnected);
        Console.WriteLine(ok
            ? "\n成功：自动连接建立，断开可感知。"
            : "\n失败：自动连接状态流转不符合预期。");

        listener.Stop();
        await tabletTask;
        return ok ? 0 : 1;
    }
}
