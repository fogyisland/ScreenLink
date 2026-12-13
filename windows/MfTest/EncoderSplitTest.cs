using System.Diagnostics;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 把"创建编码器"和"编码帧"两件事分开量，定位 H264Encoder 到底在哪一步漏内存。
///
/// 用法: dotnet run -- encsplit
/// </summary>
internal static class EncoderSplitTest
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        H264Encoder.Diagnostic += _ => { };

        var p = Process.GetCurrentProcess();
        const int W = 1920, H = 1072;

        void Show(string tag)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            p.Refresh();
            Console.WriteLine($"{tag,-26} handles={p.HandleCount,6} threads={p.Threads.Count,4} " +
                              $"WS={p.WorkingSet64 / 1024 / 1024,6} MB priv={p.PrivateMemorySize64 / 1024 / 1024,6} MB");
        }

        Show("0-start");

        // A: 只 Create + Dispose，完全不编码
        for (int i = 0; i < 10; i++)
        {
            using var enc = H264Encoder.Create(W, H, 30, 6_000_000, H264Encoder.Preference.SoftwareOnly, null);
        }
        Show("A: 10x create+dispose");

        // B: 一个编码器，编 100 帧
        using (var enc = H264Encoder.Create(W, H, 30, 6_000_000, H264Encoder.Preference.SoftwareOnly, null))
        {
            var frame = new byte[enc.Width * enc.Height * 3 / 2];
            Array.Fill(frame, (byte)128);
            for (int i = 0; i < 100; i++)
            {
                frame[0] = (byte)i;
                enc.Encode(frame);
            }
        }
        Show("B: 1 enc + 100 frames");

        // C: 10 个编码器，每个边 10 帧
        for (int k = 0; k < 10; k++)
        {
            using var enc = H264Encoder.Create(W, H, 30, 6_000_000, H264Encoder.Preference.SoftwareOnly, null);
            var frame = new byte[enc.Width * enc.Height * 3 / 2];
            Array.Fill(frame, (byte)128);
            for (int i = 0; i < 10; i++)
            {
                frame[0] = (byte)(k * 10 + i);
                enc.Encode(frame);
            }
        }
        Show("C: 10 enc + 10 frames ea");

        return 0;
    }
}
