using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 单尺寸编码测试（每个尺寸在独立进程中跑，排除进程内状态干扰）。
/// 用法: dotnet run -- sizeprobe1 <w> <h>
/// </summary>
internal static class SizeProbeOne
{
    public static int Run(int w, int h)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        try
        {
            using var enc = H264Encoder.Create(w, h, 30, 4_000_000);
            var frame = new byte[enc.Width * enc.Height * 3 / 2];
            Array.Fill(frame, (byte)128);

            int ok = 0, total = 0;
            string? err = null;
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    byte[]? au = enc.Encode(frame);
                    if (au != null) { ok++; total += au.Length; }
                }
                catch (Exception ex) { err = ex.Message; break; }
            }

            Console.WriteLine($"{enc.Width}x{enc.Height}: 输出 {ok}/20, {total} 字节" +
                (err is null ? " OK" : $" FAIL ({err})"));
            return ok > 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{w}x{h}: 创建失败 {ex.Message}");
            return 1;
        }
    }
}
