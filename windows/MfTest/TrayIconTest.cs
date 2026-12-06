using System.Drawing;
using System.Drawing.Imaging;
using ScreenLink.Windows.Core.Ui;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 把托盘图标渲染出来存成 PNG（肉眼看一眼对不对）。
///
/// 用法：MfTest.exe trayicon &lt;输出png&gt;
///
/// 图标是**嵌在 ScreenLink.Windows.Core 程序集里**的多尺寸 .ico，
/// 这里把托盘实际用的那一帧（16×16）渲染出来，方便确认"到底长什么样"。
/// </summary>
internal static class TrayIconTest
{
    public static int Run(string[] args)
    {
        string outPath = args.Length > 0
            ? args[0]
            : "tray-icon.png";

        // 嵌入资源在不在
        var asm = typeof(TrayIconImage).Assembly;
        var names = asm.GetManifestResourceNames();
        bool hasIco = names.Any(n => n.EndsWith("screenlink.ico", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine($"  程序集           : {asm.GetName().Name}");
        Console.WriteLine($"  嵌入的 .ico      : {(hasIco ? "有" : "❌ 没有 —— 会退化成默认图标")}");
        Console.WriteLine($"  磁盘上的图标文件 : {(TrayIconImage.FindPngPath() ?? "（没有，靠嵌入资源）")}");

        using Icon icon = TrayIconImage.Load();

        // Icon → Bitmap
        using var bmp = icon.ToBitmap();
        bmp.Save(outPath, ImageFormat.Png);

        Console.WriteLine($"  图标尺寸         : {bmp.Width}x{bmp.Height}");
        Console.WriteLine($"  已保存           : {Path.GetFullPath(outPath)}");

        // 检查是不是真的画了东西（不是全透明）
        int opaque = 0;
        for (int y = 0; y < bmp.Height; y++)
            for (int x = 0; x < bmp.Width; x++)
                if (bmp.GetPixel(x, y).A > 16) opaque++;

        Console.WriteLine($"  非透明像素       : {opaque}/{bmp.Width * bmp.Height}");
        if (opaque < bmp.Width * bmp.Height / 20)
        {
            Console.WriteLine("  ❌ 图标几乎是空的 —— 嵌入资源可能没加载成功");
            return 1;
        }
        Console.WriteLine("  ✅ 图标有内容");
        return 0;
    }
}
