using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenLink.Windows;

/// <summary>
/// WPF 侧的图标加载。
///
/// WPF 的 <c>Window.Icon</c> 要的是 <see cref="BitmapSource"/>，
/// 而不是 <c>System.Drawing.Icon</c> —— 所以这里单独做一份。
///
/// 图标来自 <c>ScreenLink.Windows.Core</c> 嵌入的 <c>screenlink.png</c>，
/// 不再依赖"在磁盘上找 android.png"（换发布目录就找不到的老问题）。
/// </summary>
internal static class WindowIconSource
{
    private const string PngResourceName = "ScreenLink.Windows.Core.Assets.screenlink.png";

    private static BitmapSource? _cached;

    /// <summary>载入图标位图（找不到返回 null）。</summary>
    public static BitmapSource? Load()
    {
        if (_cached is not null) return _cached;
        try
        {
            Assembly asm = typeof(ScreenLink.Windows.Core.Ui.TrayIconImage).Assembly;
            using Stream? s = asm.GetManifestResourceStream(PngResourceName);
            if (s is null) return null;

            // BitmapImage 不能直接接 Stream，要用 BitmapDecoder 转一下
            var decoder = BitmapDecoder.Create(
                s,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            var img = decoder.Frames[0];
            img.Freeze();     // 冻结后才能跨线程用

            _cached = img;
            return img;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("载入窗口图标失败: " + ex.Message);
            return null;
        }
    }
}
