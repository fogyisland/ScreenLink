namespace ScreenLink.Windows.Test;

/// <summary>
/// 读屏路径对比 —— 转到 Core 里跑（Core 的版本有全部 8 种路径）。
/// </summary>
internal static class DcBench
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine(ScreenLink.Windows.Core.Capture.DcBench.Run());
        return 0;
    }
}
