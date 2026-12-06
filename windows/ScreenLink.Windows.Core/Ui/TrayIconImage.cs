using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;

namespace ScreenLink.Windows.Core.Ui;

/// <summary>
/// 应用图标的加载。
///
/// # 图标资源
///
/// 主图标是**嵌入在程序集里的** <c>screenlink.ico</c>（多尺寸：
/// 16/24/32/48/64/256），而不是放在 exe 旁边的一张 png。
///
/// 为什么要嵌入资源：
///   * 托盘图标实际只显示 16×16 —— 从大 png 缩过去会糊成一团；
///     真正的 .ico 里每个尺寸都是单独画的，Windows 直接挑对应的那张。
///   * 之前靠"从 exe 目录往上找 5 层找 android.png"，发布目录一变
///     （比如进 Program Files、或者目录层级变了）就找不到，
///     托盘直接退化成默认图标。嵌入资源没这个问题。
///
/// 查找顺序：
///   1. 嵌入资源 <c>ScreenLink.Windows.Core.Assets.screenlink.ico</c>；
///   2. exe 旁边的 <c>screenlink.ico</c>（想换图时不重新编译）；
///   3. 程序目录下的 <c>screenlink.png</c>；
///   4. 都没有 → 代码画一个默认图标（深蓝底 + 白屏幕框）。
/// </summary>
public static class TrayIconImage
{
    /// <summary>图标文件名（.ico / .png 都认）。</summary>
    public const string FileName = "screenlink.ico";

    /// <summary>
    /// 通知区（系统托盘）实际显示的尺寸。
    ///
    /// 100% 缩放是 16×16，125% 是 20×20，150% 是 24×24 ——
    /// .ico 里这几档都有单独画好的帧。
    /// </summary>
    private const int TraySize = 16;

    /// <summary>png 文件名（备用）。</summary>
    public const string PngFileName = "screenlink.png";

    /// <summary>嵌入资源的名字（.ico）。</summary>
    private const string ResourceName = "ScreenLink.Windows.Core.Assets.screenlink.ico";

    private static Icon? _cached;

    /// <summary>
    /// 载入应用图标（永远不返回 null —— 找不到就画一个默认的）。
    ///
    /// 结果会被缓存起来：托盘图标只需要在启动时取一次，
    /// 没必要每次都去翻程序集 / 磁盘。
    ///
    /// ⚠️ 要的是 **16×16** 那一帧：
    ///    通知区实际显示的就是 16×16，如果给 32×32 让系统自己缩，
    ///    细线（显示器边框、无线信号弧）会糊掉。
    ///    .ico 里每一帧都是单独画好的，直接取现成的那一帧最清楚。
    /// </summary>
    public static Icon Load()
    {
        if (_cached is not null) return _cached;

        Icon? icon = null;
        try
        {
            icon = LoadEmbedded();
            if (icon is null) icon = LoadFromDisk();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("载入应用图标失败: " + ex.Message);
        }

        _cached = icon ?? MakeDefaultIcon();
        return _cached;
    }

    /// <summary>从嵌入资源里读 .ico。</summary>
    private static Icon? LoadEmbedded()
    {
        Assembly asm = typeof(TrayIconImage).Assembly;
        using Stream? s = asm.GetManifestResourceStream(ResourceName);
        if (s is null) return null;

        // .ico 里有多个尺寸，用 Icon(Stream, Size) 指定尺寸，
        // 这样拿到的是**对应尺寸的那一帧**（单独画好的），
        // 而不是让系统缩放出来的糊图。
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        ms.Position = 0;
        return new Icon(ms, new Size(TraySize, TraySize));
    }

    /// <summary>从磁盘上找（.ico 优先，其次 .png）。</summary>
    private static Icon? LoadFromDisk()
    {
        string? ico = FindFile(FileName);
        if (ico is not null)
        {
            using var fs = File.OpenRead(ico);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            ms.Position = 0;
            return new Icon(ms, new Size(TraySize, TraySize));
        }

        string? png = FindFile(PngFileName);
        if (png is not null)
        {
            using var src = new Bitmap(png);
            return FromBitmap(src);
        }

        return null;
    }

    /// <summary>
    /// 找图标文件：程序目录 → 当前目录 → 从程序目录往上最多 5 层。
    ///
    /// 找不到返回 null。
    /// </summary>
    public static string? FindFile(string name)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string exeDir = AppContext.BaseDirectory;
        string? p = Probe(exeDir, name);
        if (p is not null) return p;

        p = Probe(Environment.CurrentDirectory, name);
        if (p is not null) return p;

        var dir = new DirectoryInfo(exeDir);
        for (int i = 0; i < 5 && dir is not null; i++)
        {
            p = Probe(dir.FullName, name);
            if (p is not null) return p;
            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>兼容旧调用：找 png 的路径。</summary>
    public static string? FindPngPath() => FindFile(PngFileName) ?? FindFile(FileName);

    private static string? Probe(string? dir, string name)
    {
        if (string.IsNullOrEmpty(dir)) return null;
        string candidate = Path.Combine(dir, name);
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// 把 PNG 缩成一个单尺寸图标（32×32）。
    ///
    /// 只在没找到 .ico 时的降级路径上用 —— 多尺寸 .ico 才是正路。
    /// </summary>
    private static Icon FromBitmap(Bitmap src)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // 等比缩放并居中
            double scale = Math.Min((double)size / src.Width, (double)size / src.Height);
            int dw = Math.Max(1, (int)Math.Round(src.Width * scale));
            int dh = Math.Max(1, (int)Math.Round(src.Height * scale));
            int x = (size - dw) / 2;
            int y = (size - dh) / 2;
            g.DrawImage(src, new Rectangle(x, y, dw, dh));
        }

        // ⚠️ Icon.FromHandle 不会接管这个 HICON 的所有权，
        //    这里必须自己销毁，否则每次调用都漏一个 GDI 句柄。
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>默认图标（深蓝底 + 白色屏幕框）。</summary>
    public static Icon MakeDefaultIcon()
    {
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var body = new SolidBrush(Color.FromArgb(30, 90, 160));
            using var screen = new SolidBrush(Color.FromArgb(235, 242, 250));
            using var border = new Pen(Color.FromArgb(120, 190, 240), 1.5f);
            using var stand = new SolidBrush(Color.FromArgb(150, 200, 240));

            g.FillEllipse(body, 1, 1, 30, 30);
            g.FillRectangle(screen, 7, 8, 18, 12);
            g.DrawRectangle(border, 7, 8, 18, 12);
            g.FillRectangle(stand, 13, 20, 6, 2);
            g.FillRectangle(stand, 10, 22, 12, 2);
        }

        IntPtr h = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(h);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(h);
        }
    }
}
