using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// NV12 转换的**颜色往返自检**。
///
/// 用法：MfTest.exe nv12test
///
/// 做什么：
///   1. 造一张已知颜色的图（纯红/纯绿/纯蓝/白/黑/灰阶）；
///   2. BGRA → NV12（走真实的生产代码 ScreenCapture.BgraToNv12）；
///   3. NV12 → RGB（用 BT.709 全范围的逆变换）；
///   4. 和原图逐像素比。
///
/// 为什么必须有这个测试：
///   踩过一次**整个画面发绿**的坑 —— 色度的 +128 中心偏移被误写到
///   移位里面（(... + 128) >> 8 而不是 ((...) >> 8) + 128），
///   Cb 变成 ~1 而不是 ~129。这种错误在日志里看不出来、
///   在画面上一眼就能看见，但只有"和已知颜色逐像素比"才能自动抓到。
///
/// 通过标准：色块的最大误差 ≤ 6（8bit 定点舍入 + 色度 2×2 平均的正常损失）。
/// </summary>
internal static class Nv12Test
{
    public static int Run()
    {
        const int w = 64;
        const int h = 64;

        // 色块：纯红、纯绿、纯蓝、白、黑、50% 灰、25% 灰、75% 灰
        (byte r, byte g, byte b, string name)[] colors =
        {
            (255, 0, 0, "纯红"),
            (0, 255, 0, "纯绿"),
            (0, 0, 255, "纯蓝"),
            (255, 255, 255, "白"),
            (0, 0, 0, "黑"),
            (128, 128, 128, "50%灰"),
            (64, 64, 64, "25%灰"),
            (191, 191, 191, "75%灰"),
            (200, 100, 50, "橙棕"),
            (50, 100, 200, "蓝紫"),
        };

        var bgra = new byte[w * h * 4];
        var expect = new byte[w * h * 3];

        for (int i = 0; i < colors.Length; i++)
        {
            var (r, g, b, _) = colors[i];
            // 每个色块 64×64 的一半大小，摆成一行
            int bx = (i % 5) * 12;
            int by = (i / 5) * 32;
            for (int y = by; y < by + 32 && y < h; y++)
            {
                for (int x = bx; x < bx + 12 && x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    bgra[o + 0] = b;   // BGRA
                    bgra[o + 1] = g;
                    bgra[o + 2] = r;
                    bgra[o + 3] = 255;

                    int e = (y * w + x) * 3;
                    expect[e] = r;
                    expect[e + 1] = g;
                    expect[e + 2] = b;
                }
            }
        }

        var nv12 = new byte[w * h * 3 / 2];
        ScreenCapture.BgraToNv12(bgra, nv12, w, h);

        // NV12 → RGB（BT.709 全范围逆变换）
        var actual = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double Y = nv12[y * w + x];
                int ci = (y / 2) * w + (x / 2) * 2;
                double Cb = nv12[w * h + ci] - 128.0;
                double Cr = nv12[w * h + ci + 1] - 128.0;

                double R = Y + 1.5748 * Cr;
                double G = Y - 0.1873 * Cb - 0.4681 * Cr;
                double B = Y + 1.8556 * Cb;

                int o = (y * w + x) * 3;
                actual[o] = Clamp(R);
                actual[o + 1] = Clamp(G);
                actual[o + 2] = Clamp(B);
            }
        }

        Console.WriteLine("  色块往返误差（BT.709 全范围）：");
        int fail = 0;
        for (int i = 0; i < colors.Length; i++)
        {
            var (r, g, b, name) = colors[i];
            int bx = (i % 5) * 12;
            int by = (i / 5) * 32;

            int maxErr = 0;
            long sumErr = 0;
            int n = 0;
            for (int y = by; y < by + 32 && y < h; y++)
            {
                for (int x = bx; x < bx + 12 && x < w; x++)
                {
                    int o = (y * w + x) * 3;
                    int e = Math.Abs(actual[o] - r)
                          + Math.Abs(actual[o + 1] - g)
                          + Math.Abs(actual[o + 2] - b);
                    if (e > maxErr) maxErr = e;
                    sumErr += e;
                    n++;
                }
            }

            double avg = sumErr / (double)n;
            bool ok = maxErr <= 6;
            if (!ok) fail++;
            Console.WriteLine($"    {(ok ? "✅" : "❌")} {name,-6} 最大误差 {maxErr,3}  平均 {avg,6:F2}");
        }

        Console.WriteLine();
        if (fail == 0)
        {
            Console.WriteLine("  ✅ 颜色往返正常（色度中心偏移、矩阵系数都对）");
            return 0;
        }

        Console.WriteLine($"  ❌ 有 {fail} 个色块误差过大 —— 颜色转换公式有问题（画面会偏色/发绿）");
        return 1;
    }

    private static byte Clamp(double v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
