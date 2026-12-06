using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>编码器实例生命周期排查：验证前一个实例是否影响后一个实例。</summary>
internal static class SizeProbe
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 1) 用不同输出 subtype 尝试
        Console.WriteLine("=== 尝试不同输出 subtype ===");
        foreach (var outFmt in new[] { Guid.Empty, H264, Avc1 })
        {
            Console.Write($"  输出 subtype={Describe(outFmt)}: ");
            TryWithOutputFormat(320, 240, outFmt);
        }

        // 2) 用 I420 输入
        Console.WriteLine("\n=== 尝试 I420 输入 (320x240) ===");
        TryWithI420(320, 240);

        // 3) 尺寸扫描（每次用独立进程验证）
        Console.WriteLine("\n=== 尺寸扫描 ===");
        foreach (var (w, h) in new[] { (320, 240), (336, 240), (352, 240), (368, 240), (384, 240), (400, 240), (416, 240) })
        {
            Console.Write($"  [{w}x{h}] ");
            Test(w, h);
        }
    }

    private static readonly Guid H264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid Avc1 = new Guid("31435641-0000-0010-8000-00aa00389b71");

    private static string Describe(Guid g) =>
        g == Guid.Empty ? "(默认)" : g.ToString().Substring(0, 8);

    private static void TryWithOutputFormat(int w, int h, Guid outFmt)
    {
        try
        {
            using var enc = H264Encoder.CreateWithOutputFormat(w, h, 30, 4_000_000, outFmt);
            var frame = new byte[enc.Width * enc.Height * 3 / 2];
            Array.Fill(frame, (byte)128);
            int ok = 0; string? err = null;
            for (int i = 0; i < 20; i++)
            {
                try { if (enc.Encode(frame) != null) ok++; }
                catch (Exception ex) { err = ex.Message; break; }
            }
            Console.WriteLine($"输出 {ok}/20" + (err is null ? " ✓" : $" ✗ ({err})"));
        }
        catch (Exception ex) { Console.WriteLine("失败: " + ex.Message); }
    }

    private static void TryWithI420(int w, int h)
    {
        try
        {
            using var enc = H264Encoder.CreateWithInputFormat(w, h, 30, 4_000_000, ScreenLink.Windows.Core.Interop.MF.MFVideoFormat_I420);
            var frame = new byte[enc.Width * enc.Height * 3 / 2];
            Array.Fill(frame, (byte)128);
            int ok = 0; string? err = null;
            for (int i = 0; i < 20; i++)
            {
                try { if (enc.Encode(frame) != null) ok++; }
                catch (Exception ex) { err = ex.Message; break; }
            }
            Console.WriteLine($"  I420 输入: 输出 {ok}/20" + (err is null ? " ✓" : $" ✗ ({err})"));
        }
        catch (Exception ex) { Console.WriteLine("  失败: " + ex.Message); }
    }

    private static void Test(int w, int h)
    {
        try
        {
            using var enc = H264Encoder.Create(w, h, 30, 4_000_000);
            var frame = new byte[enc.Width * enc.Height * 3 / 2];
            Array.Fill(frame, (byte)128);

            int ok = 0;
            string? err = null;
            for (int i = 0; i < 20; i++)
            {
                try { if (enc.Encode(frame) != null) ok++; }
                catch (Exception ex) { err = ex.Message; break; }
            }
            Console.WriteLine($"输出 {ok}/20" + (err is null ? " ✓" : $" ✗ ({err})"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"创建失败: {ex.Message}");
        }
    }
}
