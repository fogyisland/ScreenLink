/*
 * build-icons —— 从一张"纯色/渐变底"的源图生成各平台需要的图标资源。
 *
 * 用法:
 *     dotnet run --project assets/IconForge -- <源图> <输出目录>
 *
 * 为什么需要这个：
 *   * 图像模型给回来的图是 **JPG**（没有 alpha 通道），
 *     背景是实打实的像素 —— 直接当图标用会带一圈底色。
 *   * 而且背景未必是**纯色**（模型可能给个渐变/暗角）。
 *   * 所以这里做真正的"抠图"：
 *       1. 先把图缩到 1024（顺便把 JPEG 噪点抹平）；
 *       2. 估计**背景场** B(x,y)（背景是平滑的，用归一化卷积外推）；
 *       3. 估计**前景场** F(x,y)（边缘附近的前景颜色）；
 *       4. 用 C = a*F + (1-a)*B 反解出每个像素的 alpha 和真实颜色。
 *   * 然后按各平台要求导出：
 *       - Windows: .ico（16/24/32/48/64/256 多尺寸）+ .png
 *       - Android:  自适应图标 foreground + 各级密度 png + 背景色
 *       - 通知栏:  单色剪影（矢量另写，这里出 png 参考）
 */

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace IconForge;

internal static class Program
{
    private const int Work = 1024;   // 工作分辨率

    /// <summary>
    /// alpha 的两个阈值（像素与背景场的距离）。
    ///
    /// 背景场经过插值填充后非常准（残差 &lt; 10），
    /// 前景（海军蓝/青绿/白）与背景的色差都在 100 以上，
    /// 所以这个窗口卡在中间很安全。
    /// </summary>
    private const float LoT = 14f;
    private const float HiT = 55f;

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: IconForge <源图> <输出目录>");
            return 1;
        }

        string src = args[0];
        string outDir = args[1];
        Directory.CreateDirectory(outDir);

        Console.WriteLine($"读取 {src}");
        using Bitmap raw = new Bitmap(src);
        Console.WriteLine($"原图 {raw.Width}x{raw.Height}");

        // 0. 先缩到工作分辨率（抹平 JPEG 噪点，也快）
        using Bitmap small = Scale(raw, Work, Work);

        // 0.5 先把画面**裁到 logo 附近**。
        //
        //     模型给的"纯色背景"其实带暗角：四角被洗白（洗白的范围能到
        //     图宽的 1/8）。那一块和正中间的背景色差上百，
        //     局部背景场估不准，抠完会剩一圈矩形边。
        //
        //     所以先找出"明显是前景"的像素（色相远离粉色 / 近白色），
        //     按它的包围盒裁掉一圈 —— 暗角自然被排除在外。
        using Bitmap croppedSrc = CropAroundLogo(small);
        Console.WriteLine($"裁到 logo 附近：{croppedSrc.Width}x{croppedSrc.Height}");

        // 1. 抠掉背景
        using Bitmap keyed = KeyOut(croppedSrc);
        Console.WriteLine($"抠图完成");

        // 2. 裁到内容边界 + 留白
        using Bitmap cropped = Trim(keyed, 0.05f);
        Console.WriteLine($"裁边后 {cropped.Width}x{cropped.Height}");

        // 3. 导出
        ExportWindows(cropped, outDir);
        ExportAndroid(cropped, outDir);
        ExportMono(cropped, outDir);

        // 4. 出一张"检查图"，肉眼确认抠得干不干净
        ExportPreview(cropped, outDir);

        Console.WriteLine("完成。");
        return 0;
    }

    // ==================================================================
    // 先裁到 logo 附近
    // ==================================================================
    // 找出"明显是前景"的像素，取包围盒，再往外留一圈边。
    //
    // 前景 = 色相远离粉色区间（深海军蓝 ~210 / 青绿 ~185），
    //        或者近白色（无色相）。
    //
    private static Bitmap CropAroundLogo(Bitmap src)
    {
        int minX = src.Width, minY = src.Height, maxX = -1, maxY = -1;

        for (int y = 0; y < src.Height; y += 2)
        {
            for (int x = 0; x < src.Width; x += 2)
            {
                if (IsClearlyForeground(src.GetPixel(x, y)))
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < 0) return new Bitmap(src);   // 没找到，原样返回

        Console.WriteLine($"  logo 包围盒: x {minX}..{maxX}  y {minY}..{maxY}  (图 {src.Width}x{src.Height})");

        // 往外留 12% 的边（至少 16px），保证 logo 边缘的抗锯齿像素还在
        int side = Math.Max(maxX - minX, maxY - minY) + 1;
        int pad = Math.Max(16, (int)(side * 0.12));

        int x0 = Math.Max(0, minX - pad);
        int y0 = Math.Max(0, minY - pad);
        int x1 = Math.Min(src.Width, maxX + pad + 1);
        int y1 = Math.Min(src.Height, maxY + pad + 1);

        Bitmap dst = new Bitmap(x1 - x0, y1 - y0, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(dst);
        g.Clear(Color.Transparent);
        g.DrawImage(src, new Rectangle(0, 0, dst.Width, dst.Height),
                    new Rectangle(x0, y0, dst.Width, dst.Height), GraphicsUnit.Pixel);
        return dst;
    }

    /// <summary>这个像素明显是 logo 的一部分（不是粉色背景）。</summary>
    private static bool IsClearlyForeground(Color c)
    {
        float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
        float mx = Math.Max(r, Math.Max(g, b));
        float mn = Math.Min(r, Math.Min(g, b));
        float d = mx - mn;
        if (mx <= 0.0001f) return false;

        float sat = d / mx;
        if (sat < 0.03f) return true;     // 近白/近灰 -> 前景（无线信号的白色弧线）

        float hue;
        if (mx == r) hue = 60f * (((g - b) / d) % 6f + 6f) % 6f;
        else if (mx == g) hue = 60f * (((b - r) / d) + 2f);
        else hue = 60f * (((r - g) / d) + 4f);

        // 粉色区间 295~355 之外的都是前景
        float dh = Math.Abs(hue - 325f);
        if (dh > 180f) dh = 360f - dh;
        return dh > 45f;
    }

    // ==================================================================
    // 抠图
    // ==================================================================
    // 思路：
    //   1) 判断每个像素"像不像背景"（粉色系 + 饱和度）；
    //   2) 用归一化盒式滤波估计背景场 B（只用背景像素，空洞用邻域归一化外推）；
    //   3) 用小半径归一化滤波估计前景场 F（只用前景像素）；
    //   4) 解 C = a*F + (1-a)*B：
    //        a = dot(C-B, F-B) / dot(F-B, F-B)
    //        真实颜色 = (C - (1-a)*B) / a
    //
    private static Bitmap KeyOut(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        float[] cr = new float[w * h], cg = new float[w * h], cb = new float[w * h];
        float[] bgw = new float[w * h];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color c = src.GetPixel(x, y);
                int i = y * w + x;
                cr[i] = c.R; cg[i] = c.G; cb[i] = c.B;
                bgw[i] = Backgroundness(c);
            }
        }

        // 背景场 B(x,y)：逐像素估计背景色。
        //
        // 难点：背景是"渐变 + 暗角"，不是常数色；而 logo **内部**（比如屏幕
        // 那一大块青色）周围根本没有背景像素，局部估计在那里是无解的 ——
        // 早期版本直接用原像素兜底，结果屏幕中间被抠成了**透明洞**。
        //
        // 做法：
        //   1) 只用确定是背景的像素做一次小半径归一化滤波（拿到初始估计）；
        //   2) 把"没有背景样本"的像素标成未知；
        //   3) 对未知区域做扩散填充（相当于解拉普拉斯方程 = 插值），
        //      值从四周已知的背景慢慢渗进来 —— 背景本来就平滑，插值很准。
        float[] bgr = EstimateBackgroundField(cr, bgw, w, h);
        float[] bgg = EstimateBackgroundField(cg, bgw, w, h);
        float[] bgb = EstimateBackgroundField(cb, bgw, w, h);

        // 前景调色板：只取"明确是前景"的像素的颜色
        float[][] palette = BuildPalette(cr, cg, cb, bgw, w, h);
        Console.WriteLine($"  前景调色板: {palette.Length} 色");

        Bitmap dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        BitmapData bd = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        unsafe
        {
            byte* p = (byte*)bd.Scan0;
            int stride = bd.Stride;
            for (int y = 0; y < h; y++)
            {
                byte* row = p + (long)y * stride;
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;

                    //
                    // 关键：把像素当成"前景色盖在背景上"来解：
                    //     C = a*F + (1-a)*B
                    // F 从调色板里挑（挑残差最小的那个），a 由最小二乘解出。
                    //
                    // ⚠️ 单纯按"离背景多远"来定 alpha 是不够的：
                    //    白色弧线压在品红背景上，50% 混合后的颜色离品红很远，
                    //    按距离算会当成"完全不透明"，边缘就留下一圈粉边。
                    //    用调色板反解才能把混合比例正确解出来。
                    //
                    float bestA = 0f;
                    float bestErr = float.MaxValue;
                    float bestR = 0f, bestG = 0f, bestB = 0f;

                    for (int pi = 0; pi < palette.Length; pi++)
                    {
                        float fr = palette[pi][0], fg = palette[pi][1], fb = palette[pi][2];
                        float er = fr - bgr[i], eg = fg - bgg[i], eb = fb - bgb[i];
                        float ee = er * er + eg * eg + eb * eb;
                        if (ee < 1e-3f) continue;

                        float dr = cr[i] - bgr[i], dg = cg[i] - bgg[i], db = cb[i] - bgb[i];
                        float a = (dr * er + dg * eg + db * eb) / ee;
                        if (a < 0f) a = 0f;
                        if (a > 1f) a = 1f;

                        // 残差：解出来的 a 能不能解释这个像素
                        float pr = a * fr + (1f - a) * bgr[i];
                        float pg = a * fg + (1f - a) * bgg[i];
                        float pb = a * fb + (1f - a) * bgb[i];
                        float err = (pr - cr[i]) * (pr - cr[i])
                                  + (pg - cg[i]) * (pg - cg[i])
                                  + (pb - cb[i]) * (pb - cb[i]);

                        if (err < bestErr)
                        {
                            bestErr = err;
                            bestA = a;
                            bestR = fr; bestG = fg; bestB = fb;
                        }
                    }

                    float a2 = bestA;
                    if (a2 <= 0.002f) a2 = 0f;
                    if (a2 > 1f) a2 = 1f;

                    byte rr, gg, bb;
                    if (a2 <= 0f)
                    {
                        rr = gg = bb = 0;
                    }
                    else if (a2 >= 0.998f)
                    {
                        // 完全不透明：直接用原像素（最准）
                        rr = (byte)Math.Round(cr[i]);
                        gg = (byte)Math.Round(cg[i]);
                        bb = (byte)Math.Round(cb[i]);
                    }
                    else
                    {
                        // 半透明：反解出真实颜色（去掉 (1-a) 那份背景色）
                        float inv = 1f - a2;
                        rr = Clamp((cr[i] - inv * bgr[i]) / a2);
                        gg = Clamp((cg[i] - inv * bgg[i]) / a2);
                        bb = Clamp((cb[i] - inv * bgb[i]) / a2);
                    }

                    row[x * 4 + 0] = bb;
                    row[x * 4 + 1] = gg;
                    row[x * 4 + 2] = rr;
                    row[x * 4 + 3] = (byte)Math.Round(a2 * 255f);
                }
            }
        }
        dst.UnlockBits(bd);
        return dst;
    }

    /// <summary>
    /// 这个像素"有多像背景"（0 = 完全不是背景，1 = 完全是背景）。
    ///
    /// 背景是粉色系：色相落在 ~295~355 度之间。
    /// 前景是深海军蓝（色相 ~210）、青绿渐变（~185）、纯白（无色相）——
    /// 三者都不会落进粉色区间。
    ///
    /// ⚠️ 判据主要靠**色相**，不能靠饱和度：
    ///    模型给的底色带暗角，角落被"洗白"成 (255,215,242)，
    ///    饱和度只有 0.16 —— 用饱和度当门槛会把角落漏成前景。
    ///    饱和度只用来排除**无彩色**（纯白/纯灰）的前景像素。
    /// </summary>
    private static float Backgroundness(Color c)
    {
        float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
        float mx = Math.Max(r, Math.Max(g, b));
        float mn = Math.Min(r, Math.Min(g, b));
        float d = mx - mn;
        if (mx <= 0.0001f) return 1f;

        float sat = d / mx;
        if (sat < 0.02f) return 0f;      // 纯白/纯灰 -> 前景

        float hue;
        if (mx == r) hue = 60f * (((g - b) / d) % 6f + 6f) % 6f;
        else if (mx == g) hue = 60f * (((b - r) / d) + 2f);
        else hue = 60f * (((r - g) / d) + 4f);

        // 色相离 325 度越近越像背景（295~355 之间算背景）
        float dh = Math.Abs(hue - 325f);
        if (dh > 180f) dh = 360f - dh;
        return 1f - Smooth(25f, 60f, dh);   // 0..1
    }

    private static float Smooth(float edge0, float edge1, float x)
    {
        if (edge1 <= edge0) return x < edge0 ? 0f : 1f;
        float t = (x - edge0) / (edge1 - edge0);
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// 从"明确是前景"的像素里抽出一组代表色（调色板）。
    ///
    /// logo 是扁平矢量风：深海军蓝、青绿渐变、纯白。
    /// 渐变会产生很多相近的颜色，所以用 5bit 量化（每通道 32 级）做直方图，
    /// 取像素最多的若干个桶，每个桶再求平均当代表色。
    ///
    /// </summary>
    private static float[][] BuildPalette(float[] cr, float[] cg, float[] cb, float[] bgw, int w, int h)
    {
        const int Levels = 32;      // 每通道 5bit
        var count = new int[Levels * Levels * Levels];
        var sumR = new double[Levels * Levels * Levels];
        var sumG = new double[Levels * Levels * Levels];
        var sumB = new double[Levels * Levels * Levels];

        for (int i = 0; i < cr.Length; i++)
        {
            if (bgw[i] > 0.35f) continue;      // 太像背景的不要

            int ri = Math.Min(Levels - 1, (int)(cr[i] / 255f * Levels));
            int gi = Math.Min(Levels - 1, (int)(cg[i] / 255f * Levels));
            int bi = Math.Min(Levels - 1, (int)(cb[i] / 255f * Levels));
            int idx = (ri * Levels + gi) * Levels + bi;

            count[idx]++;
            sumR[idx] += cr[i];
            sumG[idx] += cg[i];
            sumB[idx] += cb[i];
        }

        // 取像素最多的桶
        var order = new int[count.Length];
        for (int i = 0; i < count.Length; i++) order[i] = i;
        Array.Sort(order, (x, y) => count[y].CompareTo(count[x]));

        var palette = new List<float[]>();
        const int MaxColors = 48;
        foreach (int idx in order)
        {
            if (palette.Count >= MaxColors) break;
            if (count[idx] < 12) break;          // 太少样本的不用

            palette.Add(new float[]
            {
                (float)(sumR[idx] / count[idx]),
                (float)(sumG[idx] / count[idx]),
                (float)(sumB[idx] / count[idx]),
            });
        }

        return palette.ToArray();
    }

    /// <summary>
    /// 估计背景色场 B(x,y)。
    ///
    /// 1) 用半径 24 的归一化滤波，在**有背景样本**的地方得到初始估计；
    /// 2) 没有背景样本的地方（logo 内部，比如那一大块屏幕）标成未知；
    /// 3) 对未知区域做扩散填充：反复用四邻域的已知值取平均，
    ///    相当于解拉普拉斯方程 —— 背景是平滑渐变，插值结果很准。
    ///
    /// 没有这一步的话，logo 内部会因为"求不出背景"而被当成背景抠掉，
    /// 屏幕上出现一个透明洞。
    /// </summary>
    private static float[] EstimateBackgroundField(float[] val, float[] bgw, int w, int h)
    {
        const int Radius = 24;
        const float MinSupport = 4f;    // 少于这么多样本就算"未知"

        float[] tmp = new float[w * h];
        float[] tmpW = new float[w * h];

        // 横向（先归一化）
        for (int y = 0; y < h; y++)
        {
            int rowBase = y * w;
            for (int x = 0; x < w; x++)
            {
                float s = 0, sw = 0;
                int x0 = Math.Max(0, x - Radius), x1 = Math.Min(w - 1, x + Radius);
                for (int k = x0; k <= x1; k++)
                {
                    float ww = bgw[rowBase + k];
                    s += val[rowBase + k] * ww;
                    sw += ww;
                }
                tmpW[rowBase + x] = sw;
                tmp[rowBase + x] = sw > 1e-5f ? s / sw : val[rowBase + x];
            }
        }

        // 纵向
        float[] field = new float[w * h];
        bool[] known = new bool[w * h];
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++)
            {
                int idx = y * w + x;
                float s = 0, sw = 0;
                int y0 = Math.Max(0, y - Radius), y1 = Math.Min(h - 1, y + Radius);
                for (int k = y0; k <= y1; k++)
                {
                    int j = k * w + x;
                    s += tmp[j] * tmpW[j];
                    sw += tmpW[j];
                }
                if (sw >= MinSupport)
                {
                    field[idx] = s / sw;
                    known[idx] = true;
                }
            }
        }

        // 扩散填充未知区域
        // 用队列做多源 BFS，比反复全图扫描快得多。
        var queue = new Queue<int>();
        for (int i = 0; i < known.Length; i++)
            if (!known[i]) queue.Enqueue(i);

        // 为了让填充从外向内均匀推进，用"轮次"标记而不是简单 FIFO：
        // FIFO 也能收敛，但轮次更接近距离扩散，结果更平滑。
        int[] round = new int[known.Length];
        for (int i = 0; i < known.Length; i++) round[i] = 0;

        int guard = 0;
        int maxRounds = w + h;
        while (queue.Count > 0 && guard++ < 4_000_000)
        {
            int count = queue.Count;
            for (int n = 0; n < count; n++)
            {
                int idx = queue.Dequeue();
                int x = idx % w, y = idx / w;

                float sum = 0;
                int cnt = 0;
                if (x > 0 && known[idx - 1]) { sum += field[idx - 1]; cnt++; }
                if (x < w - 1 && known[idx + 1]) { sum += field[idx + 1]; cnt++; }
                if (y > 0 && known[idx - w]) { sum += field[idx - w]; cnt++; }
                if (y < h - 1 && known[idx + w]) { sum += field[idx + w]; cnt++; }

                if (cnt == 0) continue;   // 还是没邻居（理论上不会发生）

                field[idx] = sum / cnt;
                known[idx] = true;
                round[idx] = round[idx];
            }
        }

        // 极端情况下（整个图都没有背景样本）退回原值
        for (int i = 0; i < field.Length; i++)
            if (!known[i]) field[i] = val[i];

        return field;
    }

    private static byte Clamp(float v)
    {
        if (v < 0f) return 0;
        if (v > 255f) return 255;
        return (byte)Math.Round(v);
    }

    // ==================================================================
    // 裁边
    // ==================================================================
    private static Bitmap Trim(Bitmap src, float padRatio)
    {
        Rectangle bounds = ContentBounds(src);
        if (bounds.Width <= 0 || bounds.Height <= 0) return new Bitmap(src);

        int side = Math.Max(bounds.Width, bounds.Height);
        int pad = (int)(side * padRatio);
        int size = side + pad * 2;

        Bitmap dst = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(dst);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int dx = (size - bounds.Width) / 2 - bounds.X;
        int dy = (size - bounds.Height) / 2 - bounds.Y;
        g.DrawImage(src, new Rectangle(dx, dy, bounds.Width, bounds.Height),
                    bounds, GraphicsUnit.Pixel);
        return dst;
    }

    private static Rectangle ContentBounds(Bitmap bmp)
    {
        int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                                     ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        unsafe
        {
            byte* p = (byte*)bd.Scan0;
            int stride = bd.Stride;
            for (int y = 0; y < bmp.Height; y++)
            {
                byte* row = p + (long)y * stride;
                for (int x = 0; x < bmp.Width; x++)
                {
                    if (row[x * 4 + 3] > 8)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
        }
        bmp.UnlockBits(bd);
        if (maxX < 0) return Rectangle.Empty;
        return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    // ==================================================================
    // Windows
    // ==================================================================
    private static void ExportWindows(Bitmap logo, string outDir)
    {
        string winDir = Path.Combine(outDir, "windows");
        Directory.CreateDirectory(winDir);

        // 多尺寸 ico：托盘 16、标题栏 24/32、资源管理器 48/64、缩略图 256
        int[] sizes = { 16, 24, 32, 48, 64, 256 };
        var frames = new List<byte[]>();
        foreach (int s in sizes)
        {
            using Bitmap b = Scale(logo, s, s);
            frames.Add(ToBmp(b));
        }
        WriteIco(Path.Combine(winDir, "screenlink.ico"), sizes, frames);

        using (Bitmap p = Scale(logo, 256, 256))
            p.Save(Path.Combine(winDir, "screenlink.png"), ImageFormat.Png);

        using (Bitmap p = Scale(logo, 512, 512))
            p.Save(Path.Combine(winDir, "screenlink-512.png"), ImageFormat.Png);

        Console.WriteLine($"Windows : screenlink.ico ({string.Join("/", sizes)}) + screenlink.png");
    }

    /// <summary>Bitmap -> ICO 里的 DIB（BITMAPINFOHEADER + BGRA + AND 掩码）。</summary>
    private static byte[] ToBmp(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        int xorSize = w * h * 4;
        int andRow = ((w + 31) / 32) * 4;
        int andSize = andRow * h;
        int headerSize = 40;
        byte[] outBytes = new byte[headerSize + xorSize + andSize];

        using (BinaryWriter wtr = new BinaryWriter(new MemoryStream(outBytes)))
        {
            wtr.Write(headerSize);
            wtr.Write(w);
            wtr.Write(h * 2);          // 高度翻倍 = XOR + AND
            wtr.Write((ushort)1);
            wtr.Write((ushort)32);
            wtr.Write(0);
            wtr.Write(xorSize + andSize);
            wtr.Write(0); wtr.Write(0); wtr.Write(0); wtr.Write(0);
        }

        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        unsafe
        {
            byte* src = (byte*)bd.Scan0;
            int stride = bd.Stride;
            fixed (byte* dstBase = outBytes)
            {
                byte* dst = dstBase + headerSize;
                for (int y = h - 1; y >= 0; y--)
                {
                    byte* row = src + (long)y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        *dst++ = row[x * 4 + 0];  // B
                        *dst++ = row[x * 4 + 1];  // G
                        *dst++ = row[x * 4 + 2];  // R
                        *dst++ = row[x * 4 + 3];  // A
                    }
                }
            }
        }
        bmp.UnlockBits(bd);
        return outBytes;
    }

    private static void WriteIco(string path, int[] sizes, List<byte[]> frames)
    {
        using FileStream fs = File.Create(path);
        using BinaryWriter w = new BinaryWriter(fs);

        w.Write((ushort)0);
        w.Write((ushort)1);
        w.Write((ushort)sizes.Length);

        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            int s = sizes[i];
            w.Write((byte)(s >= 256 ? 0 : s));
            w.Write((byte)(s >= 256 ? 0 : s));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((ushort)1);
            w.Write((ushort)32);
            w.Write(frames[i].Length);
            w.Write(offset);
            offset += frames[i].Length;
        }
        foreach (var f in frames) w.Write(f);
    }

    // ==================================================================
    // Android
    // ==================================================================
    private static void ExportAndroid(Bitmap logo, string outDir)
    {
        string resDir = Path.Combine(outDir, "android");

        // 自适应图标 foreground：108dp 画布，只有中间 72dp 是安全区
        var foregroundDensities = new (string Dir, int Px)[]
        {
            ("mipmap-mdpi", 108),
            ("mipmap-hdpi", 162),
            ("mipmap-xhdpi", 216),
            ("mipmap-xxhdpi", 324),
            ("mipmap-xxxhdpi", 432),
        };
        foreach (var (dir, px) in foregroundDensities)
        {
            string d = Path.Combine(resDir, dir);
            Directory.CreateDirectory(d);
            using Bitmap fg = ComposeAdaptiveForeground(logo, px);
            fg.Save(Path.Combine(d, "ic_launcher_foreground.png"), ImageFormat.Png);
        }

        // 传统图标（圆角方形 / 圆形）
        var legacyDensities = new (string Dir, int Px)[]
        {
            ("mipmap-mdpi", 48),
            ("mipmap-hdpi", 72),
            ("mipmap-xhdpi", 96),
            ("mipmap-xxhdpi", 144),
            ("mipmap-xxxhdpi", 192),
        };
        foreach (var (dir, px) in legacyDensities)
        {
            string d = Path.Combine(resDir, dir);
            Directory.CreateDirectory(d);
            using Bitmap lg = ComposeLegacy(logo, px);
            lg.Save(Path.Combine(d, "ic_launcher.png"), ImageFormat.Png);
            using Bitmap rd = ComposeRound(logo, px);
            rd.Save(Path.Combine(d, "ic_launcher_round.png"), ImageFormat.Png);
        }

        Console.WriteLine("Android : adaptive foreground + 各级密度 ic_launcher/ic_launcher_round");
    }

    private static Bitmap ComposeAdaptiveForeground(Bitmap logo, int canvasPx)
    {
        Bitmap dst = new Bitmap(canvasPx, canvasPx, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(dst);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int safe = (int)Math.Round(canvasPx * 72.0 / 108.0);
        using Bitmap inner = Scale(logo, safe, safe);
        g.DrawImage(inner, new Rectangle((canvasPx - safe) / 2, (canvasPx - safe) / 2, safe, safe));
        return dst;
    }

    private static Bitmap ComposeLegacy(Bitmap logo, int px)
    {
        Bitmap dst = new Bitmap(px, px, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(dst);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float r = px * 0.22f;
        using (GraphicsPath path = RoundedRect(new Rectangle(0, 0, px, px), r))
        using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 22, 50, 79)))
            g.FillPath(bg, path);

        int inner = (int)Math.Round(px * 0.74);
        using Bitmap lg = Scale(logo, inner, inner);
        g.DrawImage(lg, new Rectangle((px - inner) / 2, (px - inner) / 2, inner, inner));
        return dst;
    }

    private static Bitmap ComposeRound(Bitmap logo, int px)
    {
        Bitmap dst = new Bitmap(px, px, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(dst);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 22, 50, 79)))
            g.FillEllipse(bg, 0, 0, px, px);

        int inner = (int)Math.Round(px * 0.62);
        using Bitmap lg = Scale(logo, inner, inner);
        g.DrawImage(lg, new Rectangle((px - inner) / 2, (px - inner) / 2, inner, inner));
        return dst;
    }

    // ==================================================================
    // 通知栏单色剪影（参考用；实际用矢量）
    // ==================================================================
    private static void ExportMono(Bitmap logo, string outDir)
    {
        string d = Path.Combine(outDir, "android", "reference");
        Directory.CreateDirectory(d);

        const int S = 192;
        Bitmap dst = new Bitmap(S, S, PixelFormat.Format32bppArgb);
        using (Bitmap lg = Scale(logo, 168, 168))
        using (Bitmap mask = new Bitmap(S, S, PixelFormat.Format32bppArgb))
        {
            using (Graphics gm = Graphics.FromImage(mask))
            {
                gm.Clear(Color.Black);
                gm.DrawImage(lg, new Rectangle(12, 12, 168, 168));
            }

            BitmapData sd = mask.LockBits(new Rectangle(0, 0, S, S), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData dd = dst.LockBits(new Rectangle(0, 0, S, S), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            unsafe
            {
                for (int y = 0; y < S; y++)
                {
                    byte* s = (byte*)sd.Scan0 + (long)y * sd.Stride;
                    byte* t = (byte*)dd.Scan0 + (long)y * dd.Stride;
                    for (int x = 0; x < S; x++)
                    {
                        t[x * 4 + 0] = 255; t[x * 4 + 1] = 255; t[x * 4 + 2] = 255;
                        t[x * 4 + 3] = s[x * 4 + 3];
                    }
                }
            }
            mask.UnlockBits(sd);
            dst.UnlockBits(dd);
        }
        dst.Save(Path.Combine(d, "ic_notification.png"), ImageFormat.Png);
        Console.WriteLine("Android : reference/ic_notification.png（单色剪影）");
    }

    // ==================================================================
    // 检查图：把 512 / 64 / 32 / 16 拼在一起，方便肉眼确认
    // ==================================================================
    private static void ExportPreview(Bitmap logo, string outDir)
    {
        int[] sizes = { 512, 128, 64, 32, 16 };
        int pad = 24;
        int totalH = 0, maxW = 0;
        foreach (int s in sizes) { totalH += s + pad; maxW = Math.Max(maxW, s); }

        Bitmap sheet = new Bitmap(maxW + pad * 2, totalH + pad, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(sheet);
        g.Clear(Color.FromArgb(255, 40, 44, 52));
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        int y = pad;
        foreach (int s in sizes)
        {
            using Bitmap b = Scale(logo, s, s);
            g.DrawImage(b, new Rectangle((sheet.Width - s) / 2, y, s, s));
            y += s + pad;
        }
        sheet.Save(Path.Combine(outDir, "preview.png"), ImageFormat.Png);
        Console.WriteLine("检查图 : out/preview.png");
    }

    // ==================================================================
    // 工具
    // ==================================================================
    private static Bitmap Scale(Bitmap src, int w, int h)
    {
        Bitmap dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(dst);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.DrawImage(src, new Rectangle(0, 0, w, h));
        return dst;
    }

    private static GraphicsPath RoundedRect(Rectangle r, float radius)
    {
        GraphicsPath p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
