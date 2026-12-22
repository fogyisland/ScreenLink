using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// 将 Windows 实时硬件光标（箭头 / I-beam 文本光标 / 手型 / 缩放箭头等）
/// 直接合成到输出 NV12 帧中。
///
/// 为什么必须独立绘制光标：
///   1. GDI BitBlt 与 DXGI Desktop Duplication 默认都不包含硬件光标层，
///      在扩展虚拟副屏（IddCx / MttVDD）上鼠标移过去后平板端完全看不见光标；
///   2. 直接合成到每帧副本的 NV12 上（仅 ~32×32 像素，耗时 &lt; 0.03 ms），
///      不污染静止帧缓存，鼠标在静止桌面上移动也能 60fps 丝滑跟随且无残影；
///   3. 按 hCursor 句柄缓存解析后的位图（仅切换光标形态时重新读取 GDI），
///      同时完整支持 32 位 ARGB 透明光标、带掩码彩色光标与单色反相光标（如 I-beam）。
/// </summary>
internal static class CursorOverlay
{
    private sealed class CachedCursor
    {
        public IntPtr Handle;
        public int Width;
        public int Height;
        public int HotX;
        public int HotY;
        /// <summary>每像素 4 字节：B, G, R, A；当 Mode==1 时 A==255 表示反相像素。</summary>
        public byte[] Pixels = Array.Empty<byte>();
        /// <summary>每像素模式：0=跳过(透明)，1=正常 Alpha 混合，2=反相(XOR，如白色背景上的黑色 I-beam / 黑色背景上的白色 I-beam)。</summary>
        public byte[] Modes = Array.Empty<byte>();
    }

    private static readonly object CacheLock = new();
    private static CachedCursor? _cached;

    /// <summary>
    /// 若当前系统光标可见且落在采集区域 <c>(srcX, srcY, srcW, srcH)</c> 内，
    /// 将其合成到 <paramref name="nv12"/>（BT.709 全范围 0~255）。
    /// </summary>
    public static void DrawOnNv12(
        byte[] nv12, int outW, int outH,
        int srcX, int srcY, int srcW, int srcH)
    {
        if (nv12.Length < outW * outH * 3 / 2 || outW <= 0 || outH <= 0 || srcW <= 0 || srcH <= 0)
            return;

        var ci = new Win32.CURSORINFO { cbSize = Marshal.SizeOf<Win32.CURSORINFO>() };
        if (!Win32.GetCursorInfo(ref ci)) return;
        if ((ci.flags & Win32.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;

        int cx = ci.ptScreenPos.X;
        int cy = ci.ptScreenPos.Y;

        // 快速裁剪：光标不在当前显示器/采集区域附近时直接返回（< 0.002 ms）
        if (cx < srcX - 96 || cx > srcX + srcW + 96 ||
            cy < srcY - 96 || cy > srcY + srcH + 96)
            return;

        CachedCursor? cur = GetOrBuildCursor(ci.hCursor);
        if (cur is null || cur.Width <= 0 || cur.Height <= 0) return;

        // 源桌面坐标 → 输出 NV12 像素坐标
        double scaleX = (double)outW / srcW;
        double scaleY = (double)outH / srcH;

        int drawLeft = (int)Math.Round((cx - cur.HotX - srcX) * scaleX);
        int drawTop = (int)Math.Round((cy - cur.HotY - srcY) * scaleY);
        int drawW = Math.Max(1, (int)Math.Round(cur.Width * scaleX));
        int drawH = Math.Max(1, (int)Math.Round(cur.Height * scaleY));

        int x0 = Math.Max(0, drawLeft);
        int y0 = Math.Max(0, drawTop);
        int x1 = Math.Min(outW, drawLeft + drawW);
        int y1 = Math.Min(outH, drawTop + drawH);
        if (x0 >= x1 || y0 >= y1) return;

        int ySize = outW * outH;
        byte[] pix = cur.Pixels;
        byte[] modes = cur.Modes;
        int cw = cur.Width;
        int ch = cur.Height;

        unsafe
        {
            fixed (byte* dst = nv12)
            {
                for (int dy = y0; dy < y1; dy++)
                {
                    int sy = (int)((long)(dy - drawTop) * ch / drawH);
                    if ((uint)sy >= (uint)ch) continue;
                    int sRow = sy * cw;
                    byte* yRow = dst + (long)dy * outW;
                    byte* uvRow = dst + ySize + (long)(dy >> 1) * outW;

                    for (int dx = x0; dx < x1; dx++)
                    {
                        int sx = (int)((long)(dx - drawLeft) * cw / drawW);
                        if ((uint)sx >= (uint)cw) continue;

                        int sIdx = sRow + sx;
                        byte mode = modes[sIdx];
                        if (mode == 0) continue;

                        if (mode == 2)
                        {
                            // 单色 XOR 反相像素（如 I-beam 文本输入光标）：在白底变黑、黑底变白
                            yRow[dx] = (byte)(255 - yRow[dx]);
                            continue;
                        }

                        int pOff = sIdx * 4;
                        int b = pix[pOff];
                        int g = pix[pOff + 1];
                        int r = pix[pOff + 2];
                        int a = pix[pOff + 3];
                        if (a == 0) continue;

                        // BT.709 全范围（0~255）
                        int curY = (54 * r + 183 * g + 18 * b + 128) >> 8;
                        if (a >= 250)
                        {
                            yRow[dx] = (byte)Math.Clamp(curY, 0, 255);
                            if ((dx & 1) == 0 && (dy & 1) == 0)
                            {
                                int u = ((-29 * r - 99 * g + 128 * b) >> 8) + 128;
                                int v = ((128 * r - 116 * g - 12 * b) >> 8) + 128;
                                uvRow[dx] = (byte)Math.Clamp(u, 0, 255);
                                uvRow[dx + 1] = (byte)Math.Clamp(v, 0, 255);
                            }
                        }
                        else
                        {
                            int invA = 255 - a;
                            int bgY = yRow[dx];
                            yRow[dx] = (byte)((curY * a + bgY * invA + 127) / 255);
                            if ((dx & 1) == 0 && (dy & 1) == 0)
                            {
                                int u = ((-29 * r - 99 * g + 128 * b) >> 8) + 128;
                                int v = ((128 * r - 116 * g - 12 * b) >> 8) + 128;
                                uvRow[dx] = (byte)((u * a + uvRow[dx] * invA + 127) / 255);
                                uvRow[dx + 1] = (byte)((v * a + uvRow[dx + 1] * invA + 127) / 255);
                            }
                        }
                    }
                }
            }
        }
    }

    private static CachedCursor? GetOrBuildCursor(IntPtr hCursor)
    {
        lock (CacheLock)
        {
            if (_cached is not null && _cached.Handle == hCursor)
                return _cached;

            CachedCursor? built = BuildCursor(hCursor);
            if (built is not null)
                _cached = built;
            return built;
        }
    }

    private static CachedCursor? BuildCursor(IntPtr hCursor)
    {
        if (!Win32.GetIconInfo(hCursor, out Win32.ICONINFO ii))
            return null;

        try
        {
            if (ii.hbmColor != IntPtr.Zero)
            {
                return BuildColorCursor(hCursor, ii);
            }
            if (ii.hbmMask != IntPtr.Zero)
            {
                return BuildMonochromeCursor(hCursor, ii);
            }
            return null;
        }
        finally
        {
            if (ii.hbmColor != IntPtr.Zero) Win32.DeleteObject(ii.hbmColor);
            if (ii.hbmMask != IntPtr.Zero) Win32.DeleteObject(ii.hbmMask);
        }
    }

    private static CachedCursor? BuildColorCursor(IntPtr hCursor, Win32.ICONINFO ii)
    {
        if (Win32.GetObjectBitmap(ii.hbmColor, Marshal.SizeOf<Win32.BITMAP>(), out Win32.BITMAP bmp) == 0)
            return null;

        int w = bmp.bmWidth;
        int h = Math.Abs(bmp.bmHeight);
        if (w <= 0 || h <= 0 || w > 256 || h > 256) return null;

        byte[] colorBits = ReadBitmap32(ii.hbmColor, w, h);
        if (colorBits.Length < w * h * 4) return null;

        // 检查是否自带有效 Alpha 通道
        bool hasAlpha = false;
        for (int i = 3; i < colorBits.Length; i += 4)
        {
            if (colorBits[i] != 0) { hasAlpha = true; break; }
        }

        byte[]? maskBits = (!hasAlpha && ii.hbmMask != IntPtr.Zero)
            ? ReadBitmap32(ii.hbmMask, w, h)
            : null;

        var modes = new byte[w * h];
        for (int i = 0; i < w * h; i++)
        {
            int p = i * 4;
            if (hasAlpha)
            {
                byte a = colorBits[p + 3];
                if (a == 0)
                {
                    modes[i] = 0;
                }
                else
                {
                    // Windows 32bpp 光标多为预乘 Alpha，还原直通 RGB 便于标准混合
                    if (a < 255)
                    {
                        colorBits[p] = (byte)Math.Min(255, colorBits[p] * 255 / a);
                        colorBits[p + 1] = (byte)Math.Min(255, colorBits[p + 1] * 255 / a);
                        colorBits[p + 2] = (byte)Math.Min(255, colorBits[p + 2] * 255 / a);
                    }
                    modes[i] = 1;
                }
            }
            else if (maskBits is not null && p + 2 < maskBits.Length)
            {
                bool maskWhite = maskBits[p] > 127;
                bool colorNonBlack = colorBits[p] != 0 || colorBits[p + 1] != 0 || colorBits[p + 2] != 0;
                if (maskWhite && !colorNonBlack)
                {
                    modes[i] = 0; // 透明
                }
                else if (maskWhite && colorNonBlack)
                {
                    modes[i] = 2; // XOR 反相
                }
                else
                {
                    colorBits[p + 3] = 255;
                    modes[i] = 1;
                }
            }
            else
            {
                colorBits[p + 3] = 255;
                modes[i] = 1;
            }
        }

        return new CachedCursor
        {
            Handle = hCursor,
            Width = w,
            Height = h,
            HotX = ii.xHotspot,
            HotY = ii.yHotspot,
            Pixels = colorBits,
            Modes = modes,
        };
    }

    private static CachedCursor? BuildMonochromeCursor(IntPtr hCursor, Win32.ICONINFO ii)
    {
        if (Win32.GetObjectBitmap(ii.hbmMask, Marshal.SizeOf<Win32.BITMAP>(), out Win32.BITMAP bmp) == 0)
            return null;

        int w = bmp.bmWidth;
        int fullH = Math.Abs(bmp.bmHeight);
        int h = fullH / 2; // 单色光标的 hbmMask 上半是 AND 掩码，下半是 XOR 掩码
        if (w <= 0 || h <= 0 || w > 256 || h > 256) return null;

        byte[] maskBits = ReadBitmap32(ii.hbmMask, w, fullH);
        if (maskBits.Length < w * fullH * 4) return null;

        var pixels = new byte[w * h * 4];
        var modes = new byte[w * h];
        int halfBytes = w * h * 4;

        for (int i = 0; i < w * h; i++)
        {
            int p = i * 4;
            bool andBit = maskBits[p] > 127;
            bool xorBit = maskBits[halfBytes + p] > 127;

            if (andBit && !xorBit)
            {
                modes[i] = 0; // 透明
            }
            else if (!andBit && !xorBit)
            {
                // 纯黑
                pixels[p] = 0; pixels[p + 1] = 0; pixels[p + 2] = 0; pixels[p + 3] = 255;
                modes[i] = 1;
            }
            else if (!andBit && xorBit)
            {
                // 纯白
                pixels[p] = 255; pixels[p + 1] = 255; pixels[p + 2] = 255; pixels[p + 3] = 255;
                modes[i] = 1;
            }
            else
            {
                // AND=1, XOR=1：反相（典型 I-beam 文本光标）
                modes[i] = 2;
            }
        }

        return new CachedCursor
        {
            Handle = hCursor,
            Width = w,
            Height = h,
            HotX = ii.xHotspot,
            HotY = ii.yHotspot,
            Pixels = pixels,
            Modes = modes,
        };
    }

    private static byte[] ReadBitmap32(IntPtr hBitmap, int w, int h)
    {
        IntPtr dc = Win32.GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return Array.Empty<byte>();
        try
        {
            var bi = new Win32.BITMAPINFO
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w,
                biHeight = -h, // 自上而下
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            var buf = new byte[w * h * 4];
            int lines = Win32.GetDIBits(dc, hBitmap, 0, (uint)h, buf, ref bi, Win32.DIB_RGB_COLORS);
            return lines > 0 ? buf : Array.Empty<byte>();
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, dc);
        }
    }
}
