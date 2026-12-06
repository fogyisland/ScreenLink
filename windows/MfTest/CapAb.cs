using System.Diagnostics;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 采集策略 A/B 对比（交替执行，消除 RDP 会话负载漂移的影响）。
///
/// A：PrintWindow 直接渲染到目标尺寸的位图（DWM 用 GPU 缩放）
/// B：PrintWindow 渲染到原生尺寸的位图，再由 CPU 双线性缩放到目标尺寸
///
/// 之前分别测到过 A 更快、B 更快 —— 必须在同一进程里交替测才有意义。
///
/// 用法: dotnet run -- capab [窗口标题子串] [目标宽]
/// </summary>
internal static class CapAb
{
    public static int Run(string? titleFilter, int targetWidth)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        using var capture = new ScreenCapture();
        List<WindowInfo> windows = ScreenCapture.ListWindows();

        WindowInfo? target;
        if (!string.IsNullOrWhiteSpace(titleFilter))
        {
            target = windows.FirstOrDefault(w =>
                w.Title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            IntPtr fg = Win32.GetForegroundWindow();
            target = windows.FirstOrDefault(w => w.Handle == fg);
            target ??= windows.OrderByDescending(w => (long)w.Width * w.Height).FirstOrDefault();
        }

        if (target is null) { Console.WriteLine("找不到目标窗口"); return 1; }

        Win32.GetClientRect(target.Handle, out var client);
        int nativeW = client.Width, nativeH = client.Height;

        var (outW, outH) = ScreenCapture.ComputeOutputSize(nativeW, nativeH, targetWidth, 0);
        Console.WriteLine($"窗口: {target.Title}");
        Console.WriteLine($"原生 {nativeW}x{nativeH}  →  目标 {outW}x{outH}");
        Console.WriteLine();

        const int rounds = 10;
        double sumA = 0, sumB = 0;

        for (int i = 0; i < rounds; i++)
        {
            var sw = Stopwatch.StartNew();
            GrabA(target.Handle, outW, outH);
            sw.Stop();
            sumA += sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            GrabB(target.Handle, nativeW, nativeH, outW, outH);
            sw.Stop();
            sumB += sw.Elapsed.TotalMilliseconds;
        }

        Console.WriteLine($"A 直接渲染到目标尺寸 : 平均 {sumA / rounds,7:F1} ms");
        Console.WriteLine($"B 原生尺寸抓取+CPU缩放: 平均 {sumB / rounds,7:F1} ms");
        Console.WriteLine($"→ {(sumA < sumB ? "A 更快" : "B 更快")}（相差 {Math.Abs(sumA - sumB) / rounds:F1} ms）");

        return 0;
    }

    /// <summary>A：PrintWindow 直接渲染到目标尺寸（DWM 缩放）。</summary>
    private static void GrabA(IntPtr hwnd, int w, int h)
    {
        IntPtr screen = Win32.GetDC(IntPtr.Zero);
        IntPtr mem = Win32.CreateCompatibleDC(screen);
        IntPtr bmp = Win32.CreateCompatibleBitmap(screen, w, h);
        IntPtr old = Win32.SelectObject(mem, bmp);
        var buf = new byte[w * h * 4];
        try
        {
            Win32.PrintWindow(hwnd, mem, Win32.PW_RENDERFULLCONTENT);
            var info = new Win32.BITMAPINFO
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            Win32.GetDIBits(mem, bmp, 0, (uint)h, buf, ref info, Win32.DIB_RGB_COLORS);
        }
        finally
        {
            Win32.SelectObject(mem, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(mem);
            Win32.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>B：原生尺寸抓取，再 CPU 缩放（用最朴素的最近邻，只为计时）。</summary>
    private static void GrabB(IntPtr hwnd, int nw, int nh, int ow, int oh)
    {
        IntPtr screen = Win32.GetDC(IntPtr.Zero);
        IntPtr mem = Win32.CreateCompatibleDC(screen);
        IntPtr bmp = Win32.CreateCompatibleBitmap(screen, nw, nh);
        IntPtr old = Win32.SelectObject(mem, bmp);
        var buf = new byte[nw * nh * 4];
        var small = new byte[ow * oh * 4];
        try
        {
            Win32.PrintWindow(hwnd, mem, Win32.PW_RENDERFULLCONTENT);
            var info = new Win32.BITMAPINFO
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = nw,
                biHeight = -nh,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            Win32.GetDIBits(mem, bmp, 0, (uint)nh, buf, ref info, Win32.DIB_RGB_COLORS);

            for (int y = 0; y < oh; y++)
            {
                int sy = y * nh / oh;
                for (int x = 0; x < ow; x++)
                {
                    int sx = x * nw / ow;
                    int si = (sy * nw + sx) * 4;
                    int di = (y * ow + x) * 4;
                    small[di] = buf[si];
                    small[di + 1] = buf[si + 1];
                    small[di + 2] = buf[si + 2];
                    small[di + 3] = 255;
                }
            }
        }
        finally
        {
            Win32.SelectObject(mem, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(mem);
            Win32.ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
