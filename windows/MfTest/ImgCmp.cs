using System.Drawing;
using System.Drawing.Imaging;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 逐像素对比「Windows 端的源画面」和「平板上显示出来的画面」。
///
/// 用法：MfTest.exe imgcmp &lt;源.png&gt; &lt;平板截图.png&gt; &lt;padX&gt; &lt;padY&gt; &lt;scale&gt; &lt;x&gt; &lt;y&gt; &lt;宽&gt; &lt;高&gt;
///
/// 说明：
/// * 源图是**编码前**的原始画面（采集到的 BGRA）；
/// * 平板截图是**解码显示后**的画面，中间过了 H.264 编码 + 平板放大；
/// * padX/padY = 平板上视频区域的左上角，scale = 平板像素 / 源像素；
/// * 源图高 1080 而码流高 1072（16 对齐），所以源图要**按顶部裁到码流高度**再比。
///
/// 输出里最关键的两个数：
/// * **PSNR** —— 总体损失（压缩 + 放大的综合效果）；
/// * **有符号偏差** —— 系统性的色彩/亮度偏移。
///   如果 R/G/B 三个通道的偏差**符号一致且幅度大**（比如都是 +25），
///   就是"色阶被整体拉开/压扁"（典型的 limited/full range 不匹配）；
///   如果三个通道**幅度差别很大**，就是色彩矩阵（BT.601/709）对不上。
/// </summary>
internal static class ImgCmp
{
    public static int Run(string[] args)
    {
        if (args.Length < 9)
        {
            Console.WriteLine("用法: MfTest.exe imgcmp <源.png> <平板截图.png> <padX> <padY> <scale> <x> <y> <宽> <高>");
            return 1;
        }

        string srcPath = args[0];
        string padPath = args[1];
        int padX = int.Parse(args[2]);
        int padY = int.Parse(args[3]);
        double scale = double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture);
        int x = int.Parse(args[5]);
        int y = int.Parse(args[6]);
        int w = int.Parse(args[7]);
        int h = int.Parse(args[8]);

        using var src = new Bitmap(srcPath);
        using var pad = new Bitmap(padPath);

        Console.WriteLine($"  源 PNG    : {src.Width}x{src.Height}");
        Console.WriteLine($"  平板截图  : {pad.Width}x{pad.Height}");
        Console.WriteLine($"  平板视频区: ({padX},{padY}) 缩放 {scale:F4}×");
        Console.WriteLine($"  对比区域  : 源({x},{y}) {w}x{h}");

        // 源图按码流高度裁剪（16 对齐：1080 → 1072，裁顶部）
        int streamH = src.Height;
        if (h > src.Height) h = src.Height;

        // 平板上对应的区域（浮点 → 取整）
        int pxx = padX + (int)Math.Round(x * scale);
        int pyy = padY + (int)Math.Round(y * scale);
        int pw = (int)Math.Round(w * scale);
        int ph = (int)Math.Round(h * scale);

        if (pxx < 0) { w -= (int)Math.Ceiling(-pxx / scale); pxx = 0; }
        if (pyy < 0) { h -= (int)Math.Ceiling(-pyy / scale); pyy = 0; }
        if (pxx + pw > pad.Width) pw = pad.Width - pxx;
        if (pyy + ph > pad.Height) ph = pad.Height - pyy;
        if (w <= 0 || h <= 0 || pw <= 0 || ph <= 0)
        {
            Console.WriteLine("  区域无效");
            return 1;
        }

        // 把平板那块缩回源尺寸（box filter，和采集端的缩放同一套算法）
        byte[] padRgb = Downscale(pad, pxx, pyy, pw, ph, w, h);
        byte[] srcRgb = Crop(src, x, y, w, h);

        double sumSq = 0;
        long sumAbs = 0;
        long dR = 0, dG = 0, dB = 0;
        long maxAbs = 0;
        long n = 0;
        // 梯度区域（暗部）的单独统计：色阶问题在暗部最明显
        double darkSq = 0;
        long darkN = 0;

        for (int i = 0; i < w * h; i++)
        {
            int sr = srcRgb[i * 3], sg = srcRgb[i * 3 + 1], sb = srcRgb[i * 3 + 2];
            int pr = padRgb[i * 3], pg = padRgb[i * 3 + 1], pb = padRgb[i * 3 + 2];

            int dr = pr - sr, dg = pg - sg, db = pb - sb;
            dR += dr; dG += dg; dB += db;
            int a = Math.Abs(dr) + Math.Abs(dg) + Math.Abs(db);
            sumAbs += a;
            if (a > maxAbs) maxAbs = a;
            sumSq += (double)dr * dr + (double)dg * dg + (double)db * db;
            n++;

            // 源亮度 < 96 的算暗部
            int lum = (sr * 299 + sg * 587 + sb * 114) / 1000;
            if (lum < 96)
            {
                darkSq += (double)dr * dr + (double)dg * dg + (double)db * db;
                darkN++;
            }
        }

        double mse = sumSq / (n * 3);
        double psnr = mse > 0 ? 10 * Math.Log10(255.0 * 255.0 / mse) : 99;
        double mae = sumAbs / (double)n;
        double darkPsnr = darkN > 0 ? 10 * Math.Log10(255.0 * 255.0 / (darkSq / (darkN * 3))) : 0;

        Console.WriteLine();
        Console.WriteLine($"  比较像素数 : {n}");
        Console.WriteLine($"  PSNR       : {psnr:F2} dB   (>40 基本无损，30~40 肉眼可见，<28 明显糊)");
        Console.WriteLine($"  暗部 PSNR  : {darkPsnr:F2} dB   (暗部最考验色阶)");
        Console.WriteLine($"  平均误差   : {mae:F2} (0~255)");
        Console.WriteLine($"  最大误差   : {maxAbs}");
        Console.WriteLine($"  有符号偏差 : R {dR / (double)n:F2}  G {dG / (double)n:F2}  B {dB / (double)n:F2}");

        double br = dR / (double)n, bg = dG / (double)n, bb = dB / (double)n;
        double maxAbsBias = Math.Max(Math.Abs(br), Math.Max(Math.Abs(bg), Math.Abs(bb)));
        double spread = maxAbsBias - Math.Min(Math.Abs(br), Math.Min(Math.Abs(bg), Math.Abs(bb)));

        Console.WriteLine();
        if (maxAbsBias > 8 && spread < maxAbsBias * 0.45)
            Console.WriteLine("  ⚠️ 三个通道**同向**偏移 → 色阶被整体拉开/压扁（limited↔full range 不匹配）。");
        else if (spread > 6)
            Console.WriteLine("  ⚠️ 三个通道偏移**不一致** → 色彩矩阵（BT.601/709）对不上，画面会偏色。");
        else
            Console.WriteLine("  ✅ 偏差小且对称 → 色彩与色阶都对，损失来自压缩/缩放。");

        return 0;
    }

    /// <summary>从源图裁一块（BGRA → RGB）。</summary>
    private static byte[] Crop(Bitmap bmp, int x, int y, int w, int h)
    {
        var outBytes = new byte[w * h * 3];
        var data = bmp.LockBits(new Rectangle(x, y, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        unsafe
        {
            byte* p = (byte*)data.Scan0;
            int stride = data.Stride;
            for (int row = 0; row < h; row++)
            {
                byte* s = p + (long)row * stride;
                for (int col = 0; col < w; col++)
                {
                    int o = (row * w + col) * 3;
                    outBytes[o] = s[col * 4 + 2];
                    outBytes[o + 1] = s[col * 4 + 1];
                    outBytes[o + 2] = s[col * 4 + 0];
                }
            }
        }
        bmp.UnlockBits(data);
        return outBytes;
    }

    /// <summary>把平板上的一块 box filter 缩小到 (dstW, dstH)，输出 RGB。</summary>
    private static byte[] Downscale(Bitmap bmp, int x, int y, int w, int h, int dstW, int dstH)
    {
        var outBytes = new byte[dstW * dstH * 3];
        var data = bmp.LockBits(new Rectangle(x, y, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        unsafe
        {
            byte* p = (byte*)data.Scan0;
            int stride = data.Stride;
            for (int dy = 0; dy < dstH; dy++)
            {
                int sy0 = (int)((long)dy * h / dstH);
                int sy1 = (int)((long)(dy + 1) * h / dstH);
                if (sy1 <= sy0) sy1 = sy0 + 1;
                if (sy1 > h) sy1 = h;
                for (int dx = 0; dx < dstW; dx++)
                {
                    int sx0 = (int)((long)dx * w / dstW);
                    int sx1 = (int)((long)(dx + 1) * w / dstW);
                    if (sx1 <= sx0) sx1 = sx0 + 1;
                    if (sx1 > w) sx1 = w;

                    long sr = 0, sg = 0, sb = 0, cnt = 0;
                    for (int yy = sy0; yy < sy1; yy++)
                    {
                        byte* row = p + (long)yy * stride;
                        for (int xx = sx0; xx < sx1; xx++)
                        {
                            sr += row[xx * 4 + 2];
                            sg += row[xx * 4 + 1];
                            sb += row[xx * 4 + 0];
                            cnt++;
                        }
                    }
                    int o = (dy * dstW + dx) * 3;
                    outBytes[o] = (byte)(sr / cnt);
                    outBytes[o + 1] = (byte)(sg / cnt);
                    outBytes[o + 2] = (byte)(sb / cnt);
                }
            }
        }
        bmp.UnlockBits(data);
        return outBytes;
    }
}
