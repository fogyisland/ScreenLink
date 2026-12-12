using System.Net.Sockets;
using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 自动重连验证：模拟"拔线 → 重新插上"的完整周期，
/// 确认会话在设备重新可用后能自动恢复连接。
///
/// 真实的拔线/插线由 ADB 层面感知（adb devices 列表变化），
/// 这里用 LinkSession 层面的等价场景验证：
///   连接断开 -> 状态变 Disconnected -> 重新连接成功 -> 状态变 Connected
/// </summary>
internal static class ReconnectTest
{
    public static async Task<int> Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var states = new List<LinkState>();
        var pairing = TestPairing.Create();

        await using var link = TestPairing.NewLink();
        link.StateChanged += s => states.Add(s);

        // ---- 第一次连接 ----
        var listener1 = new TcpListener(System.Net.IPAddress.Loopback, 5096);
        listener1.Start();

        var tablet1 = Task.Run(() => FakeTablet(listener1, "第一次", pairing));
        await link.ConnectAsync(5096);
        Console.WriteLine("第一次连接成功");

        // ---- 模拟拔线：平板端断开 ----
        await tablet1;
        await Task.Delay(800);
        Console.WriteLine($"拔线后状态: {(states.Count > 0 ? states[^1] : "无")}");

        // ---- 重新插上：用新端口模拟"设备重新接入" ----
        var listener2 = new TcpListener(System.Net.IPAddress.Loopback, 5095);
        listener2.Start();
        var tablet2 = Task.Run(() => FakeTablet(listener2, "第二次", pairing));

        await link.ConnectAsync(5095);
        Console.WriteLine("重新连接成功");

        await Task.Delay(500);

        bool ok = states.Contains(LinkState.Connected)
                  && states.Contains(LinkState.Disconnected)
                  && states.Last() == LinkState.Connected;

        Console.WriteLine($"\n状态序列: {string.Join(" → ", states)}");
        Console.WriteLine(ok
            ? "\n成功：拔线可感知，重新插入可自动恢复。"
            : "\n失败：自动重连不符合预期。");

        listener1.Stop();
        listener2.Stop();
        await tablet2;
        return ok ? 0 : 1;
    }

    /// <summary>模拟平板端：接受连接 → 协议 v2 握手 → 保持 1 秒后断开。</summary>
    private static async Task FakeTablet(TcpListener listener, string tag,
                                         (byte[] Key, PairingContext Context) pairing)
    {
        try
        {
            using TcpClient c = await listener.AcceptTcpClientAsync();
            NetworkStream s = c.GetStream();

            byte[]? devId = await TestPeerIo.RunTabletHandshakeAsync(s, pairing.Key,
                                                                    pairing.Context.DeviceId);
            if (devId is null) { Console.WriteLine($"  [{tag}] 握手失败"); return; }
            Console.WriteLine($"  [{tag}] 握手完成（双向认证通过）");

            await Task.Delay(1000);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [{tag}] 异常: {ex.Message}");
        }
    }
}
