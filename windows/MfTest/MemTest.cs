using System.Diagnostics;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 编码器内存泄漏测试。
///
/// 背景：agent 跑到 7GB 内存。根因是 COM 接口指针的引用计数只增不减
/// （Marshal.GetComInterfaceForObject 每次都 AddRef），
/// 每帧新建的 MF 输入缓冲（几 MB）因此永远不释放。
///
/// 这个测试连续编码大量帧，打印内存变化 —— 修复后应该基本持平。
///
/// 用法: dotnet run -- memtest [帧数] [宽] [高]
/// </summary>
internal static class MemTest
{
    public static int Run(int frames, int w, int h)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        using var enc = H264Encoder.Create(w, h, 30, 8_000_000);
        var frame = new byte[enc.Width * enc.Height * 3 / 2];
        Array.Fill(frame, (byte)128);

        long baseMem = GC.GetTotalMemory(false);
        Console.WriteLine($"编码器 {enc.Width}x{enc.Height}，共 {frames} 帧");
        Console.WriteLine($"起始: 托管 {baseMem / 1024 / 1024} MB, 进程 {Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024} MB");

        int done = 0;
        for (int i = 0; i < frames; i++)
        {
            frame[0] = (byte)i;
            byte[]? au = enc.Encode(frame);
            if (au is not null) done++;

            if (i % 200 == 199)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                long mem = GC.GetTotalMemory(false);
                Console.WriteLine($"  {i + 1,6} 帧: 托管 {mem / 1024 / 1024,5} MB, " +
                                  $"进程 {Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024,5} MB");
            }
        }

        Console.WriteLine($"完成 {done} 帧");
        return done > 0 ? 0 : 1;
    }
}
