using System.Diagnostics;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 采集方式性能对比。
///
/// 目标：30fps → 每帧预算 33ms。
/// 实测 PrintWindow(PW_RENDERFULLCONTENT) 在 RDP 会话里要 ~100ms，只��� 10fps。
/// 这个探针比较几种抓法，看看哪种能进 33ms 预算。
///
/// 用法: dotnet run -- captime [窗口标题子串]
/// </summary>
internal static class CapTime
{
    public static int Run(string? titleFilter)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        try
        {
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
            Console.WriteLine($"窗口: {target.Title}  客户区 {client.Width}x{client.Height}");
            Console.WriteLine();

            // 1) PrintWindow + PW_RENDERFULLCONTENT（当前实现）
            Bench("PrintWindow(RENDERFULLCONTENT)", 8, () =>
            {
                capture.CaptureWindowBgra(target.Handle, out _, out _);
                return true;
            });

            // 2) PrintWindow 不带 flag
            Bench("PrintWindow(flags=0)", 8, () =>
                CaptureWithPrintWindow(target.Handle, client.Width, client.Height, 0));

            // 3) 从窗口 DC 直接 BitBlt（只对可见区域有效，但很快）
            Bench("BitBlt(窗口DC)", 8, () =>
                CaptureWithBitBlt(target.Handle, client.Width, client.Height));

            // 4) 整屏 BitBlt（RDP 下是黑的，但很快）
            var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
            Bench("BitBlt(屏幕DC)", 8, () =>
            {
                capture.CaptureRegion(vx, vy, vw, vh, out _, out _);
                return true;
            });

            // 5) PrintWindow 到更小的 DC —— 看耗时是否随面积缩放
            Console.WriteLine();
            Console.WriteLine("--- PrintWindow 到不同尺寸的 DC（RENDERFULLCONTENT）---");
            foreach (double scale in new[] { 1.0, 0.75, 0.5, 0.35, 0.25 })
            {
                int tw = (int)(client.Width * scale) & ~1;
                int th = (int)(client.Height * scale) & ~1;
                Bench($"  {tw}x{th} ({scale:P0})", 5, () =>
                    CaptureWithPrintWindow(target.Handle, tw, th, Win32.PW_RENDERFULLCONTENT));
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"失败: {ex.Message}");
            return 1;
        }
    }

    private static void Bench(string label, int iterations, Func<bool> action)
    {
        // 预热
        action();

        var sw = Stopwatch.StartNew();
        int ok = 0;
        for (int i = 0; i < iterations; i++)
            if (action()) ok++;

        sw.Stop();
        double avg = sw.Elapsed.TotalMilliseconds / iterations;
        Console.WriteLine($"{label,-32} 平均 {avg,7:F1} ms  → 理论 {1000.0 / Math.Max(avg, 0.01),5:F1} fps  (成功 {ok}/{iterations})");
    }

    private static bool CaptureWithPrintWindow(IntPtr hwnd, int w, int h, uint flags)
    {
        IntPtr screen = Win32.GetDC(IntPtr.Zero);
        IntPtr mem = Win32.CreateCompatibleDC(screen);
        IntPtr bmp = Win32.CreateCompatibleBitmap(screen, w, h);
        IntPtr old = Win32.SelectObject(mem, bmp);
        bool ok;
        try
        {
            ok = Win32.PrintWindow(hwnd, mem, flags);
        }
        finally
        {
            Win32.SelectObject(mem, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(mem);
            Win32.ReleaseDC(IntPtr.Zero, screen);
        }
        return ok;
    }

    private static bool CaptureWithBitBlt(IntPtr hwnd, int w, int h)
    {
        IntPtr hdc = Win32.GetDC(hwnd);
        IntPtr mem = Win32.CreateCompatibleDC(hdc);
        IntPtr bmp = Win32.CreateCompatibleBitmap(hdc, w, h);
        IntPtr old = Win32.SelectObject(mem, bmp);
        bool ok;
        try
        {
            ok = Win32.BitBlt(mem, 0, 0, w, h, hdc, 0, 0, Win32.SRCCOPY | Win32.CAPTUREBLT);
        }
        finally
        {
            Win32.SelectObject(mem, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(mem);
            Win32.ReleaseDC(hwnd, hdc);
        }
        return ok;
    }
}
