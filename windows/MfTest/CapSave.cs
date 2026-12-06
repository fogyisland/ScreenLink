using System.Drawing;
using System.Drawing.Imaging;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 把「采集 → 编码前」的画面存成 PNG，用来和平板上的画面逐像素对比，
/// 判断到底是采集糊了还是编码糊了。
///
/// 用法: dotnet run -- capsave [窗口标题子串]
/// </summary>
internal static class CapSave
{
    public static int Run(string? titleFilter)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        try
        {
            using var capture = new ScreenCapture();

            List<WindowInfo> windows = ScreenCapture.ListWindows();
            WindowInfo? target = null;

            if (titleFilter == "screen")
            {
                // 抓整个虚拟桌面：源像素更多，平板端放大系数更小 → 更清晰
                var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
                Console.WriteLine($"采集源: 整个桌面 {vw}x{vh} @ ({vx},{vy})");

                byte[]? screenNv12 = capture.CaptureRegion(vx, vy, vw, vh, out int sw, out int sh);
                if (screenNv12 is null)
                {
                    Console.WriteLine("  屏幕采集失败（返回空 —— 屏幕 DC 不可用）");
                    return 1;
                }

                // 只看 Y 平面（亮度），别把色度平面算进去
                int ySize = sw * sh;
                double sum = 0; int n = 0;
                for (int i = 0; i < ySize; i += Math.Max(1, ySize / 20000)) { sum += screenNv12[i]; n++; }
                double avg = n > 0 ? sum / n : 0;
                Console.WriteLine($"  输出 {sw}x{sh}, Y 平面平均 {avg:F1} {(avg < 4 ? "  ← 全黑！" : "  ← 有画面")}");

                // 存成 PNG 便于肉眼确认
                string sdir = Path.Combine(AppContext.BaseDirectory, "capsave");
                Directory.CreateDirectory(sdir);
                string path = Path.Combine(sdir, $"screen-{sw}x{sh}.png");
                using (var bmp = new Bitmap(sw, sh, PixelFormat.Format24bppRgb))
                {
                    var data = bmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                    unsafe
                    {
                        byte* dst = (byte*)data.Scan0;
                        int cw = sw / 2, ch = sh / 2;
                        for (int y = 0; y < sh; y++)
                        {
                            for (int x = 0; x < sw; x++)
                            {
                                int yv = screenNv12[y * sw + x];
                                int u = screenNv12[ySize + (y / 2) * cw + (x / 2)] - 128;
                                int v = screenNv12[ySize + cw * ch + (y / 2) * cw + (x / 2)] - 128;
                                int r = Math.Clamp(yv + 1436 * v / 1024, 0, 255);
                                int g = Math.Clamp(yv - 179 * u / 1024 - 40 * v / 1024, 0, 255);
                                int b = Math.Clamp(yv + 1816 * u / 1024, 0, 255);
                                int idx = y * sw + x;
                                dst[idx * 3 + 0] = (byte)b;
                                dst[idx * 3 + 1] = (byte)g;
                                dst[idx * 3 + 2] = (byte)r;
                            }
                        }
                    }
                    bmp.UnlockBits(data);
                    bmp.Save(path, ImageFormat.Png);
                }
                Console.WriteLine($"  已保存: {path}");
                return avg < 4 ? 2 : 0;
            }

            if (!string.IsNullOrWhiteSpace(titleFilter))
            {
                target = windows.FirstOrDefault(w =>
                    w.Title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                IntPtr fg = Win32.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                    target = windows.FirstOrDefault(w => w.Handle == fg);
                target ??= windows.OrderByDescending(w => (long)w.Width * w.Height).FirstOrDefault();
            }

            if (target is null)
            {
                Console.WriteLine("找不到目标窗口");
                return 1;
            }

            // 客户区尺寸（物理像素）
            Win32.GetClientRect(target.Handle, out var client);
            Console.WriteLine($"窗口: {target.Title}");
            Console.WriteLine($"  GetWindowRect : {target.Width}x{target.Height}");
            Console.WriteLine($"  GetClientRect : {client.Width}x{client.Height}");

            // 窗口所在显示器的 DPI
            Console.WriteLine($"  虚拟屏幕     : {string.Join(", ", ScreenCapture.GetVirtualScreen())}");

            // 1) 按采集流程原样抓一帧（BGRA -> NV12 之前的原始尺寸）
            byte[]? bgra = capture.CaptureWindowBgra(target.Handle, out int gw, out int gh);
            if (bgra is null)
            {
                Console.WriteLine("  采集失败");
                return 1;
            }
            Console.WriteLine($"  采集原始尺寸 : {gw}x{gh}");

            // 2) 按采集流程原样抓一帧（经过缩放 + NV12）
            byte[]? nv12 = capture.CaptureWindow(target.Handle, out int ow, out int oh);
            Console.WriteLine($"  采集输出尺寸 : {ow}x{oh}");
            if (nv12 is null) return 1;

            // 3) 存 PNG（用原始 BGRA，这样能看清采集本身清不清楚）
            string dir = Path.Combine(AppContext.BaseDirectory, "capsave");
            Directory.CreateDirectory(dir);

            string rawPath = Path.Combine(dir, $"raw-{gw}x{gh}.png");
            using (var bmp = new Bitmap(gw, gh, PixelFormat.Format32bppArgb))
            {
                var data = bmp.LockBits(new Rectangle(0, 0, gw, gh),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                System.Runtime.InteropServices.Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
                bmp.UnlockBits(data);
                bmp.Save(rawPath, ImageFormat.Png);
            }
            Console.WriteLine($"  已保存原始采集: {rawPath}");

            // 4) 存缩放后的版本（NV12 -> RGB 近似，仅用于目视）
            string scaledPath = Path.Combine(dir, $"scaled-{ow}x{oh}.png");
            using (var bmp = new Bitmap(ow, oh, PixelFormat.Format24bppRgb))
            {
                var data = bmp.LockBits(new Rectangle(0, 0, ow, oh),
                    ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                unsafe
                {
                    byte* dst = (byte*)data.Scan0;
                    int ySize = ow * oh;
                    for (int y = 0; y < oh; y++)
                    {
                        for (int x = 0; x < ow; x++)
                        {
                            int yv = nv12[y * ow + x];
                            int u = nv12[ySize + (y / 2) * ow + x] - 128;
                            int v = nv12[ySize + (y / 2) * ow + ow / 2 + x] - 128;
                            int r = Math.Clamp(yv + 1436 * v / 1024, 0, 255);
                            int g = Math.Clamp(yv - 179 * u / 1024 - 40 * v / 1024, 0, 255);
                            int b = Math.Clamp(yv + 1816 * u / 1024, 0, 255);
                            int idx = y * ow + x;
                            dst[idx * 3 + 0] = (byte)b;
                            dst[idx * 3 + 1] = (byte)g;
                            dst[idx * 3 + 2] = (byte)r;
                        }
                    }
                }
                bmp.UnlockBits(data);
                bmp.Save(scaledPath, ImageFormat.Png);
            }
            Console.WriteLine($"  已保存缩放采集: {scaledPath}");

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"失败: {ex}");
            return 1;
        }
    }
}
