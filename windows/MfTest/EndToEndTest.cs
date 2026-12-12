using System.Diagnostics;
using ScreenLink.Windows.Core;
using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Media;
using ScreenLink.Windows.Core.Protocol;
using ScreenLink.Windows.Core.Transport;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 端到端链路自测：采集真实屏幕 → H.264 编码 → 通过 TCP 发送给模拟安卓端。
///
/// 验证内容：
///   1. GDI 采集是否拿到非空画面；
///   2. 编码器是否产出 Annex-B（含 SPS/PPS/IDR）；
///   3. 协议握手与帧格式是否正确（模拟端会打印收到的参数）。
/// </summary>
internal static class EndToEndTest
{
    public static async Task<int> RunAsync(string host, int port, int frames = 60)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
        Console.WriteLine($"虚拟桌面: {vw}×{vh} @ ({vx},{vy})\n");

        Console.WriteLine($"=== 连接模拟安卓端 {host}:{port} ===");
        var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(host, port);
        Console.WriteLine("已连接\n");

        using var capture = new ScreenCapture();
        var windows = ScreenCapture.ListWindows();
        IntPtr testWindow = windows.Count > 0 ? windows[0].Handle : IntPtr.Zero;
        Console.WriteLine(testWindow != IntPtr.Zero
            ? $"使用窗口采集: {windows[0].Title}\n"
            : "没有可用窗口，改用屏幕采集\n");

        // 先采集一次拿到真实尺寸，再按该尺寸创建编码器
        byte[]? firstFrame = testWindow != IntPtr.Zero
            ? capture.CaptureWindow(testWindow, out int fw, out int fh, maxWidth: 640, maxHeight: 480)
            : capture.CaptureRegion(vx, vy, vw, vh, out fw, out fh, maxWidth: 640, maxHeight: 480);
        if (firstFrame is null) { Console.WriteLine("首次采集失败"); return 1; }

        var encoder = H264Encoder.Create(fw, fh, 30, 4_000_000);
        Console.WriteLine($"编码器: {encoder.EncoderName}  {fw}×{fh}\n");

        // 协议握手（协议 v2：Hello 要带 deviceId + mac）
        var stream = client.GetStream();
        byte[] devId = Enumerable.Range(1, LinkAuth.DeviceIdSize).Select(i => (byte)i).ToArray();
        await SendAsync(stream, MessageType.Hello,
                        ProtocolCodec.BuildHelloPlain(ProtocolCodec.FlagTouchReturn, devId));
        Console.WriteLine("已发送 Hello（v2 布局，免认证）");

        // 采集并编码
        int sent = 0, gotBytes = 0;
        bool sawSps = false, sawPps = false, sawIdr = false;
        var sw = Stopwatch.StartNew();

        // 锁定首次采集到的尺寸，避免窗口尺寸抖动导致编码器反复重建
        int fixedW = fw, fixedH = fh;

        for (int i = 0; i < frames; i++)
        {
            byte[]? nv12;
            int cw, ch;
            if (testWindow != IntPtr.Zero)
            {
                nv12 = capture.CaptureWindow(testWindow, out cw, out ch, maxWidth: fixedW, maxHeight: fixedH);
            }
            else
            {
                nv12 = capture.CaptureRegion(vx, vy, vw, vh, out cw, out ch, maxWidth: fixedW, maxHeight: fixedH);
            }
            if (nv12 is null) { Console.WriteLine("采集失败"); continue; }

            if (cw != encoder.Width || ch != encoder.Height)
            {
                encoder.Resize(cw, ch);
                Console.WriteLine($"尺寸变化，编码器调整为 {cw}×{ch}");
            }

            byte[]? au = encoder.Encode(nv12);
            if (au is null) continue;

            sawSps |= HasNal(au, 7);
            sawPps |= HasNal(au, 8);
            sawIdr |= HasNal(au, 5);

            await SendAsync(stream, MessageType.VideoFrame, au);
            sent++;
            gotBytes += au.Length;

            // 限速到 ~30fps
            int target = (int)(i * 1000 / 30);
            int actual = (int)sw.ElapsedMilliseconds;
            if (actual < target) await Task.Delay(target - actual);
        }

        Console.WriteLine($"\n=== 结果 ===");
        Console.WriteLine($"发送帧数: {sent}");
        Console.WriteLine($"发送字节: {gotBytes} ({gotBytes / 1024.0:F1} KB)");
        Console.WriteLine($"平均帧大小: {(sent > 0 ? gotBytes / sent : 0)} 字节");
        Console.WriteLine($"耗时: {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"含 SPS={sawSps} PPS={sawPps} IDR={sawIdr}");

        bool ok = sent > 0 && sawSps && sawPps && sawIdr;
        Console.WriteLine(ok ? "\n成功：端到端链路正常。" : "\n失败：链路或编码输出不符合预期。");
        return ok ? 0 : 1;
    }

    private static async Task SendAsync(System.Net.Sockets.NetworkStream stream, MessageType type, byte[] payload)
    {
        byte[] header = ProtocolCodec.BuildHeader(type, payload.Length);
        await stream.WriteAsync(header);
        if (payload.Length > 0) await stream.WriteAsync(payload);
        await stream.FlushAsync();
    }

    private static bool HasNal(byte[] data, int nalType)
    {
        int i = 0;
        while (i + 3 < data.Length)
        {
            int start = -1, scLen = 0;
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) { start = i; scLen = 3; }
            else if (i + 4 < data.Length && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) { start = i; scLen = 4; }
            if (start < 0) { i++; continue; }
            int nalStart = start + scLen;
            if (nalStart < data.Length && (data[nalStart] & 0x1F) == nalType) return true;
            i = nalStart + 1;
        }
        return false;
    }
}
