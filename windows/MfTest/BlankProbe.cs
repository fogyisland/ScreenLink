using ScreenLink.Windows.Core.Capture;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 区域亮度探针自测：<c>ScreenCapture.ProbeRegionLuma</c> / <c>IsRegionBlank</c>。
///
/// 用法：
///   <c>MfTest.exe blankprobe</c>            只跑探针 + 非法区域（安全，不会碰 DXGI）
///   <c>MfTest.exe blankprobe --frames</c>   额外对每块屏真实采集一帧，核对帧级判定
///
/// 背景（2026-12-24）：副屏是虚拟显示器，熄屏 / 唤醒之后它可能"还在、但整屏全黑"。
/// 代理的窗口兜底要靠这个探针判断"原来那块屏现在有没有画面"，所以它必须：
///   1. 调**生产代码**（不是这里自己再实现一遍 BitBlt —— 那样测不到真东西）；
///   2. 和帧级判定 <c>ScreenCapture.IsBlank(nv12, w, h)</c> 用**同一个阈值**，
///      否则会出现"探针说有画面、采集循环说全黑"，恢复逻辑就会来回切。
///
/// ⚠️ <c>--frames</c> 默认不开的原因（实测，2026-12-24）：在**第二个进程**里对
/// 虚拟显示器（IddCx / MttVDD）调 <c>IDXGIOutput5.DuplicateOutput1</c> 会在原生层
/// 抛 <c>AccessViolationException</c> —— .NET Core 抓不住，进程直接死。
/// 代理自己那条路目前是好的（它切到副屏后一直用 DXGI 复制），
/// 但工具不该因为一条自测把进程搞崩，所以把它做成显式开关。
/// </summary>
internal static class BlankProbe
{
    public static int Run(string[] args)
    {
        bool withFrames = args.Any(a => a == "--frames");

        Console.WriteLine("=== 区域亮度探针（生产代码 ScreenCapture.ProbeRegionLuma / IsRegionBlank） ===");
        Console.WriteLine($"当前会话: {ScreenCapture.GetCurrentSessionId()}");
        Console.WriteLine();

        List<DisplayInfo> displays = ScreenCapture.ListDisplays();
        List<DisplayInfo> attached = displays.Where(d => d.IsAttached && d.Width > 0 && d.Height > 0).ToList();

        if (attached.Count == 0)
        {
            Console.WriteLine("❌ 当前会话里没有已附着的显示器 —— 在控制台会话里跑才有意义");
            return 1;
        }

        Console.WriteLine("--- 每块已附着的显示器 ---");
        foreach (DisplayInfo d in attached)
        {
            int luma = ScreenCapture.ProbeRegionLuma(d.Left, d.Top, d.Width, d.Height);
            bool blank = ScreenCapture.IsRegionBlank(d.Left, d.Top, d.Width, d.Height);
            Console.WriteLine($"  [{d.Index}] {d.DeviceString} ({d.DeviceName}) " +
                              $"{d.Width}×{d.Height} @ ({d.Left},{d.Top})" +
                              $"{(d.IsPrimary ? " 主屏" : " 副屏")}" +
                              $"  探针亮度={luma,3}  判定={(blank ? "全黑" : "有画面")}");
        }

        int mismatches = 0;

        if (withFrames)
        {
            Console.WriteLine();
            Console.WriteLine("--- 探针 vs 真实采集一帧（结论必须一致）---");
            Console.WriteLine("⚠️ 已知风险：虚拟显示器上 DXGI 复制可能让进程直接崩（见文件头注释）");

            using var capture = new ScreenCapture();

            foreach (DisplayInfo d in attached)
            {
                bool probeBlank = ScreenCapture.IsRegionBlank(d.Left, d.Top, d.Width, d.Height);

                // 真实走一遍采集流水线（DXGI / 多线程），拿一帧再按帧级规则判黑
                byte[]? nv12 = capture.CaptureRegion(d.Left, d.Top, d.Width, d.Height,
                                                     out int w, out int h, targetFps: 30);
                bool frameBlank = nv12 is null || w <= 0 || h <= 0 || ScreenCapture.IsBlank(nv12, w, h);

                // 采集线程是异步流水线：第一帧可能还没产出 → 短暂重试几次再下结论
                for (int attempt = 0; attempt < 20 && nv12 is null; attempt++)
                {
                    Thread.Sleep(100);
                    nv12 = capture.CaptureRegion(d.Left, d.Top, d.Width, d.Height,
                                                 out w, out h, targetFps: 30);
                    frameBlank = nv12 is null || w <= 0 || h <= 0 || ScreenCapture.IsBlank(nv12, w, h);
                }

                bool same = probeBlank == frameBlank;
                if (!same) mismatches++;

                Console.WriteLine($"  [{d.Index}] {d.DeviceName}: 探针={(probeBlank ? "全黑" : "有画面")}" +
                                  $"  帧级={(frameBlank ? "全黑" : "有画面")}" +
                                  (nv12 is null ? "（没采到帧）" : $"（{w}×{h}）") +
                                  (same ? "  ✅" : "  ❌ 不一致"));
            }
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine("（加 --frames 才会对每块屏真实采集一帧来核对帧级判定）");
        }

        Console.WriteLine();
        Console.WriteLine("--- 非法区域必须探不到 ---");

        int bad1 = ScreenCapture.ProbeRegionLuma(0, 0, 0, 0);
        int bad2 = ScreenCapture.ProbeRegionLuma(-100000, -100000, 64, 64);
        bool badBlank1 = ScreenCapture.IsRegionBlank(0, 0, 0, 0);
        bool badBlank2 = ScreenCapture.IsRegionBlank(-100000, -100000, 64, 64);

        Console.WriteLine($"  0×0 区域           : 亮度={bad1}  IsRegionBlank={badBlank1}");
        Console.WriteLine($"  屏幕外 (-100000,-100000): 亮度={bad2}  IsRegionBlank={badBlank2}");

        bool badOk = bad1 == -1 && badBlank1 && badBlank2;
        Console.WriteLine(badOk
            ? "  ✅ 探测失败一律按「没有画面」处理（不会误判成画面恢复了）"
            : "  ❌ 探测失败没有按「没有画面」处理 —— 恢复逻辑可能误切回去");

        Console.WriteLine();
        if (mismatches > 0)
        {
            Console.WriteLine($"❌ 有 {mismatches} 块屏的探针结论与帧级判定不一致");
            return 1;
        }
        if (!badOk)
        {
            Console.WriteLine("❌ 非法区域处理不对");
            return 1;
        }

        Console.WriteLine("✅ 探针工作正常，非法区域处理正确");
        return 0;
    }
}
