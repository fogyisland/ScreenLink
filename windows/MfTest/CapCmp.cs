using System.Drawing;
using System.Drawing.Imaging;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 同一窗口三种抓法的并排对比，用于确认 PrintWindow(flags=0) 拿到的是
/// 当前画面而不是黑图/残图。
///
/// 用法: dotnet run -- capcmp [窗口标题子串]
/// </summary>
internal static class CapCmp
{
    public static int Run(string? titleFilter)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 必须 Per-Monitor V2 感知：否则窗口 DC 会被 DPI 虚拟化，
        // BitBlt 出来的内容是缩放过的（尺寸对不上）。
        Win32.EnablePerMonitorDpi();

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
        int w = client.Width, h = client.Height;
        Console.WriteLine($"窗口: {target.Title}  {w}x{h}");

        string dir = Path.Combine(AppContext.BaseDirectory, "capcmp");
        Directory.CreateDirectory(dir);

        // 抓三种：RENDERFULLCONTENT、flags=0、窗口DC BitBlt
        var a = Grab(target.Handle, w, h, Win32.PW_RENDERFULLCONTENT);
        var b = Grab(target.Handle, w, h, 0);
        var c = GrabBitBlt(target.Handle, w, h);

        Console.WriteLine($"RENDERFULLCONTENT: ok={a != null} 平均亮度={Brightness(a):F1}");
        Console.WriteLine($"flags=0          : ok={b != null} 平均亮度={Brightness(b):F1}");
        Console.WriteLine($"BitBlt(窗口DC)   : ok={c != null} 平均亮度={Brightness(c):F1}");

        if (a is not null) Save(a.Value, w, h, Path.Combine(dir, "a-renderfullcontent.png"));
        if (b is not null) Save(b.Value, w, h, Path.Combine(dir, "b-flags0.png"));
        if (c is not null) Save(c.Value, w, h, Path.Combine(dir, "c-bitblt-windowdc.png"));

        // 75% 尺寸的 PrintWindow（看是否是等比缩放而非重新排版）
        int w75 = (int)(w * 0.75) & ~1, h75 = (int)(h * 0.75) & ~1;
        var d = Grab(target.Handle, w75, h75, Win32.PW_RENDERFULLCONTENT);
        if (d is not null)
        {
            Save(d.Value, w75, h75, Path.Combine(dir, "d-printwindow-75pct.png"));
            Console.WriteLine($"PrintWindow 75%   : ok=True 平均亮度={Brightness(d):F1} ({w75}x{h75})");
        }

        // 再抓一次 flags=0，隔 1 秒后抓第二次，看内容有没有变化（验证不是残图）
        System.Threading.Thread.Sleep(1000);
        var b2 = Grab(target.Handle, w, h, 0);
        bool differs = b is not null && b2 is not null && !b.Value.Data.AsSpan().SequenceEqual(b2.Value.Data);
        Console.WriteLine($"flags=0 两次抓取内容是否不同: {differs}  (相同 = 可能是残图)");

        Console.WriteLine($"已保存到 {dir}");
        return 0;
    }

    private static (byte[] Data, int Width, int Height)? Grab(IntPtr hwnd, int w, int h, uint flags)
    {
        IntPtr screen = Win32.GetDC(IntPtr.Zero);
        IntPtr mem = Win32.CreateCompatibleDC(screen);
        IntPtr bmp = Win32.CreateCompatibleBitmap(screen, w, h);
        IntPtr old = Win32.SelectObject(mem, bmp);
        var buf = new byte[w * h * 4];
        try
        {
            if (!Win32.PrintWindow(hwnd, mem, flags)) return null;

            var info = new Win32.BITMAPINFO
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            int lines = Win32.GetDIBits(mem, bmp, 0, (uint)h, buf, ref info, Win32.DIB_RGB_COLORS);
            if (lines == 0) return null;
            return (buf, w, h);
        }
        finally
        {
            Win32.SelectObject(mem, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(mem);
            Win32.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static (byte[] Data, int Width, int Height)? GrabBitBlt(IntPtr hwnd, int w, int h)
    {
        IntPtr hdc = Win32.GetDC(hwnd);
        IntPtr mem = Win32.CreateCompatibleDC(hdc);
        IntPtr bmp = Win32.CreateCompatibleBitmap(hdc, w, h);
        IntPtr old = Win32.SelectObject(mem, bmp);
        var buf = new byte[w * h * 4];
        try
        {
            if (!Win32.BitBlt(mem, 0, 0, w, h, hdc, 0, 0, Win32.SRCCOPY | Win32.CAPTUREBLT))
                return null;

            var info = new Win32.BITMAPINFO
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            int lines = Win32.GetDIBits(mem, bmp, 0, (uint)h, buf, ref info, Win32.DIB_RGB_COLORS);
            if (lines == 0) return null;
            return (buf, w, h);
        }
        finally
        {
            Win32.SelectObject(mem, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(mem);
            Win32.ReleaseDC(hwnd, hdc);
        }
    }

    private static double Brightness((byte[] Data, int Width, int Height)? img)
    {
        if (img is null) return 0;
        var d = img.Value.Data;
        double sum = 0;
        int n = 0;
        for (int i = 0; i < d.Length; i += 4 * 37)   // 采样即可
        {
            sum += d[i] + d[i + 1] + d[i + 2];
            n += 3;
        }
        return n > 0 ? sum / n : 0;
    }

    private static void Save((byte[] Data, int Width, int Height) img, int w, int h, string path)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        System.Runtime.InteropServices.Marshal.Copy(img.Data, 0, data.Scan0, img.Data.Length);
        bmp.UnlockBits(data);
        bmp.Save(path, ImageFormat.Png);
    }
}
