using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Drawing.Imaging;
using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Core.Tools;

/// <summary>
/// 比较『屏幕 DC』和『显示 DC（按设备名）』读同一块屏幕的速度和内容。
/// </summary>
public static class DisplayDcProbe
{
    public static string Run(string? deviceName)
    {
        var sb = new System.Text.StringBuilder();
        var displays = ScreenCapture.ListDisplays();
        sb.AppendLine("=== 显示器列表 ===");
        foreach (var d in displays)
        {
            sb.AppendLine($"  [{d.Index}] {d.DeviceName,-16} {d.Width}x{d.Height} @ ({d.Left},{d.Top})  {d.DeviceString}");
        }

        DisplayInfo? target = null;
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            foreach (var d in displays)
            {
                if (d.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase)) { target = d; break; }
            }
        }
        target ??= displays.FirstOrDefault(d => d.IsAttached && d.Width >= 1920);
        if (target is null) { sb.AppendLine("找不到目标显示器"); return sb.ToString(); }

        int w = Math.Min(target.Width, 2880);
        int h = Math.Min(target.Height, 1800);
        sb.AppendLine();
        sb.AppendLine($"=== 目标: {target.DeviceName}  读 {w}x{h} @ ({target.Left},{target.Top}) ===");

        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) { sb.AppendLine("GetDC(NULL) 失败"); return sb.ToString(); }

        IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero;
        try
        {
            memDc = Win32.CreateCompatibleDC(screenDc);
            var info = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            dib = Win32.CreateDIBSection(screenDc, ref info, Win32.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            Win32.SelectObject(memDc, dib);

            // ---- 1) 屏幕 DC + BitBlt ----
            int ok = 0;
            double t1 = Time(10, () =>
            {
                if (Win32.BitBlt(memDc, 0, 0, w, h, screenDc, target.Left, target.Top, Win32.SRCCOPY)) ok++;
            });
            sb.AppendLine($"  屏幕 DC BitBlt      : {t1,7:F2} ms  (成功 {ok}/10)");
            var fromScreen = CopyBits(bits, w, h);

            // ---- 2) 显示 DC（按设备名）+ BitBlt（源坐标相对该屏） ----
            IntPtr dispDc = Win32.CreateDCW("DISPLAY", target.DeviceName, IntPtr.Zero, IntPtr.Zero);
            if (dispDc == IntPtr.Zero)
            {
                sb.AppendLine($"  显示 DC 创建失败 err={Marshal.GetLastWin32Error()}（这条路在这台机器上走不通）");
            }
            else
            {
                int ok2 = 0;
                double t2 = Time(10, () =>
                {
                    if (Win32.BitBlt(memDc, 0, 0, w, h, dispDc, 0, 0, Win32.SRCCOPY)) ok2++;
                });
                sb.AppendLine($"  显示 DC BitBlt      : {t2,7:F2} ms  (成功 {ok2}/10)");
                var fromDisplay = CopyBits(bits, w, h);

                // 内容是否一致
                int diff = 0, maxDiff = 0;
                for (int i = 0; i < fromScreen.Length; i += 4)
                {
                    int d = Math.Abs(fromScreen[i] - fromDisplay[i]);
                    if (d > 8) diff++;
                    if (d > maxDiff) maxDiff = d;
                }
                int total = fromScreen.Length / 4;
                sb.AppendLine($"  内容差异           : {diff * 100.0 / total:F1}% 的像素差 > 8（最大差 {maxDiff}）");
                sb.AppendLine($"  → {(diff * 100.0 / total < 2 ? "两者内容基本一致 ✓" : "两者内容明显不同 ⚠ 显示 DC 拿到的不是同一个画面")}");

                // 抽几个点的颜色对比
                sb.AppendLine("  抽样对比（屏幕 DC vs 显示 DC）:");
                foreach (var (px, py) in new[] { (10, 10), (w / 2, h / 2), (w - 20, h - 20) })
                {
                    int i1 = (py * w + px) * 4;
                    sb.AppendLine($"    ({px},{py}): 屏幕DC=({fromScreen[i1]},{fromScreen[i1 + 1]},{fromScreen[i1 + 2]})  显示DC=({fromDisplay[i1]},{fromDisplay[i1 + 1]},{fromDisplay[i1 + 2]})");
                }
                Win32.ReleaseDC(IntPtr.Zero, dispDc);
            }
        }
        finally
        {
            if (dib != IntPtr.Zero) Win32.DeleteObject(dib);
            if (memDc != IntPtr.Zero) Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
        return sb.ToString();
    }

    private static byte[] CopyBits(IntPtr bits, int w, int h)
    {
        var buf = new byte[w * h * 4];
        Marshal.Copy(bits, buf, 0, buf.Length);
        return buf;
    }

    private static double Time(int n, Action a)
    {
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) a();
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds / n;
    }
}
