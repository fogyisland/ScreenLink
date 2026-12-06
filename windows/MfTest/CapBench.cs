using System.Diagnostics;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 量一下采集链路里各步的 CPU 开销（用合成缓冲，不依赖真实屏幕）。
///
/// 用法：MfTest.exe capbench
///
/// 为什么关心这个：
///   日志里「采集 47~62 ms」而「编码 1.5 ms、发送 0.2 ms」——
///   **瓶颈根本不在带宽上**（USB 几十 Gbps，实际只用了 4.5 Mbps），
///   而是在 Windows 这一侧的采集 + 颜色转换。
/// </summary>
internal static class CapBench
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        const int w = 1920, h = 1072;
        var bgra = new byte[w * h * 4];
        var nv12 = new byte[w * h * 3 / 2];

        // 填一点有变化的图案（别全是 0，那样分支预测太乐观）
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 0] = (byte)(i & 0xFF);
            bgra[i + 1] = (byte)((i >> 3) & 0xFF);
            bgra[i + 2] = (byte)((i >> 5) & 0xFF);
        }

        Console.WriteLine($"缓冲: BGRA {w}x{h} ({bgra.Length / 1024 / 1024} MB) / NV12 ({nv12.Length / 1024 / 1024} MB)");

        // 预热（JIT）
        ScreenCapture.BgraToNv12(bgra, nv12, w, h);
        ScreenCapture.SharpenLuma(nv12, w, h, 0.6);

        const int rounds = 10;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < rounds; i++) ScreenCapture.BgraToNv12(bgra, nv12, w, h);
        sw.Stop();
        double conv = sw.Elapsed.TotalMilliseconds / rounds;

        sw.Restart();
        for (int i = 0; i < rounds; i++) ScreenCapture.SharpenLuma(nv12, w, h, 0.6);
        sw.Stop();
        double sharp = sw.Elapsed.TotalMilliseconds / rounds;

        Console.WriteLine($"BGRA → NV12   : {conv:F1} ms/帧");
        Console.WriteLine($"预锐化        : {sharp:F1} ms/帧");
        Console.WriteLine($"合计          : {conv + sharp:F1} ms/帧  → 理论上限 {1000 / (conv + sharp):F0} fps");
        Console.WriteLine();
        Console.WriteLine("（BitBlt + GetDIBits 那部分要看真实屏幕，"
                        + "在 MfTest 里抓不到锁屏的桌面；日志里的「采集」是这三段之和）");
        return 0;
    }
}
