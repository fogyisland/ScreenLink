using System.Net.Sockets;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// SetOptions（0x16）协议往返验证：
/// 模拟一个"平板端"服务端，验证 Windows 端能正确解析并切换触摸回传开关。
/// </summary>
internal static class SetOptionsTest
{
    public static async Task<int> Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var listener = new TcpListener(System.Net.IPAddress.Loopback, 5098);
        listener.Start();
        Console.WriteLine("模拟平板端已监听 127.0.0.1:5098");

        var pairing = TestPairing.Create();

        // 平板端：Ready → 收 Hello → 回 HelloAck → 发 SetOptions(关闭触摸回传)
        var serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream s = client.GetStream();

            // 协议 v2 握手（手写字节，独立解析一遍 Hello 布局）
            byte[]? devId = await TestPeerIo.RunTabletHandshakeAsync(s, pairing.Key,
                                                                    pairing.Context.DeviceId);
            if (devId is null) { Console.WriteLine("平板端: 握手失败"); return; }

            // 发 SetOptions：关闭触摸回传
            byte[] optPayload = BitConverter.GetBytes(0);   // flags = 0 -> 关闭
            await TestPeerIo.WriteFrameAsync(s, MessageType.SetOptions, optPayload);
            Console.WriteLine("平板端已发送 SetOptions(触摸回传=关闭)");

            // 再发一次：开启
            await Task.Delay(300);
            byte[] optPayload2 = BitConverter.GetBytes((int)OptionFlags.TouchReturn);
            await TestPeerIo.WriteFrameAsync(s, MessageType.SetOptions, optPayload2);
            Console.WriteLine("平板端已发送 SetOptions(触摸回传=开启)");

            await Task.Delay(1000);
        });

        // Windows 端：连接并监听选项变化
        await using var link = TestPairing.NewLink();
        bool? last = null;
        int changes = 0;
        link.OptionsChanged += on =>
        {
            last = on;
            changes++;
            Console.WriteLine($"  → Windows 端收到选项变更: 触摸回传={on}");
        };

        await link.ConnectAsync(5098);
        Console.WriteLine("Windows 端已连接");

        await Task.Delay(2000);
        await serverTask;

        Console.WriteLine($"\n结果: 收到 {changes} 次变更, 最后状态={last}");
        bool ok = changes == 2 && last == true;
        Console.WriteLine(ok ? "成功：SetOptions 双向同步正常。" : "失败：选项同步不符合预期。");
        return ok ? 0 : 1;
    }
}
