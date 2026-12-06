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

        // 平板端：接收 Hello -> 回 HelloAck -> 发 SetOptions(关闭触摸回传)
        var serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream s = client.GetStream();

            // 读 Hello
            byte[] header = new byte[5];
            await s.ReadExactlyAsync(header);
            int len = BitConverter.ToInt32(header, 1);
            byte[] payload = new byte[len];
            await s.ReadExactlyAsync(payload);
            int flags = BitConverter.ToInt32(payload, 4);
            Console.WriteLine($"平板端收到 Hello, flags=0x{flags:X}");

            // 回 HelloAck
            byte[] ack = BitConverter.GetBytes(1);
            byte[] ackFrame = new byte[5 + ack.Length];
            ackFrame[0] = (byte)MessageType.HelloAck;
            BitConverter.GetBytes(ack.Length).CopyTo(ackFrame, 1);
            ack.CopyTo(ackFrame, 5);
            await s.WriteAsync(ackFrame);

            // 发 SetOptions：关闭触摸回传
            byte[] optPayload = BitConverter.GetBytes(0);   // flags = 0 -> 关闭
            byte[] optFrame = new byte[5 + optPayload.Length];
            optFrame[0] = (byte)MessageType.SetOptions;
            BitConverter.GetBytes(optPayload.Length).CopyTo(optFrame, 1);
            optPayload.CopyTo(optFrame, 5);
            await s.WriteAsync(optFrame);
            await s.FlushAsync();
            Console.WriteLine("平板端已发送 SetOptions(触摸回传=关闭)");

            // 再发一次：开启
            await Task.Delay(300);
            byte[] optPayload2 = BitConverter.GetBytes((int)OptionFlags.TouchReturn);
            byte[] optFrame2 = new byte[5 + optPayload2.Length];
            optFrame2[0] = (byte)MessageType.SetOptions;
            BitConverter.GetBytes(optPayload2.Length).CopyTo(optFrame2, 1);
            optPayload2.CopyTo(optFrame2, 5);
            await s.WriteAsync(optFrame2);
            await s.FlushAsync();
            Console.WriteLine("平板端已发送 SetOptions(触摸回传=开启)");

            await Task.Delay(1000);
        });

        // Windows 端：连接并监听选项变化
        await using var link = new LinkSession();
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
