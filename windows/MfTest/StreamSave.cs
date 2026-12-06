using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 编码并落盘，用于用 ffprobe 校验 SPS 里的真实分辨率。
///
/// 背景：之前出现过「SPS 尺寸 800x1280 与 StreamConfig 1280x800 不一致」
/// —— 宽高被写反了（MF_MT_FRAME_SIZE 的打包顺序问题）。
/// 这个探针把码流写到文件，交给 ffprobe 独立验证，
/// 确认输出的 SPS 尺寸确实是 width x height（而不是 height x width）。
///
/// 用法: dotnet run -- streamsave [w] [h]
/// </summary>
internal static class StreamSave
{
    public static int Run(int w, int h)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string outPath = Path.Combine(AppContext.BaseDirectory, $"stream-{w}x{h}.h264");

        try
        {
            using var enc = H264Encoder.Create(w, h, 30, 8_000_000);
            Console.WriteLine($"编码器: {enc.EncoderName}  {enc.Width}x{enc.Height}");

            var frame = new byte[enc.Width * enc.Height * 3 / 2];

            // 造一个横向渐变 + 闪烁块，让编码器产生真实的帧间差异
            for (int y = 0; y < enc.Height; y++)
            {
                int yRow = y * enc.Width;
                int uvRow = enc.Width * enc.Height + (y / 2) * enc.Width;
                for (int x = 0; x < enc.Width; x++)
                {
                    frame[yRow + x] = (byte)(x * 255 / Math.Max(1, enc.Width));
                    if (y % 2 == 0) frame[uvRow + x] = (byte)(128 + (x % 64) - 32);
                }
            }

            using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            int frames = 0, bytes = 0;

            for (int i = 0; i < 30; i++)
            {
                // 每帧加一点变化，避免全静态帧被编码成极小的 skip 帧
                frame[0] = (byte)i;

                byte[]? au = enc.Encode(frame);
                if (au is null || au.Length == 0) continue;

                fs.Write(au, 0, au.Length);
                bytes += au.Length;
                frames++;
            }

            fs.Flush();
            Console.WriteLine($"已写入 {frames} 帧 / {bytes} 字节 → {outPath}");
            Console.WriteLine($"期望分辨率: {enc.Width}x{enc.Height}");
            return frames > 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"失败: {ex.Message}");
            return 1;
        }
    }
}
