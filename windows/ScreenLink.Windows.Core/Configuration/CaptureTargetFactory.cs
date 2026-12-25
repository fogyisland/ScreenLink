using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Configuration;

/// <summary>
/// 依据配置构造采集目标。
///
/// 窗口标题匹配：子串、大小写不敏感。标题为空时取当前前台窗口
/// （"把正在用的窗口投到平板"是最自然的默认行为）。
/// </summary>
public static class CaptureTargetFactory
{
    /// <summary>按配置创建采集目标。</summary>
    public static CaptureTarget Create(ServiceOptions options, Action<string>? log = null)
    {
        return options.Source?.ToLowerInvariant() switch
        {
            "window" => CreateWindowTarget(options, log),
            "display" => CreateDisplayTarget(options, log),
            "region" => new CaptureTarget
            {
                Kind = SourceKind.Region,
                X = options.Region.X,
                Y = options.Region.Y,
                Width = options.Region.Width,
                Height = options.Region.Height,
                Title = $"区域 {options.Region.X},{options.Region.Y} {options.Region.Width}×{options.Region.Height}",
            },
            // 默认：整个桌面（物理机上最快也最清晰）
            _ => CaptureTarget.VirtualScreen(),
        };
    }

    /// <summary>
    /// 采集指定的那块显示器（而不是整个虚拟桌面）。
    ///
    /// 多屏 + 虚拟显示器场景下很有用：
    /// 装了虚拟显示器驱动后，可以只投那块虚拟屏。
    /// </summary>
    private static CaptureTarget CreateDisplayTarget(ServiceOptions options, Action<string>? log)
    {
        var displays = ScreenCapture.ListDisplays();

        if (displays.Count == 0)
        {
            log?.Invoke("当前会话里没有枚举到任何显示设备，回退到整个桌面");
            return CaptureTarget.VirtualScreen();
        }

        foreach (var d in displays)
            log?.Invoke($"显示器[{d.Index}] {d.DeviceString} ({d.DeviceName}) " +
                        $"{d.Width}×{d.Height} @ ({d.Left},{d.Top})" +
                        $"{(d.IsPrimary ? " 主显示器" : "")}{(d.IsAttached ? "" : " 未连接")}");

        DisplayInfo? picked = null;

        // ① 先按**配置里的名字**认 —— 这才是"用户选的那块屏"。
        //
        // ⚠️ 顺序很重要（2026-12-24 修）：以前 DeviceId 排在最前面，
        //    而 DeviceId 是**副屏（虚拟显示器）**的稳定标识 ——
        //    用户在平板上换成主屏后，配置里的 DisplayId 仍指着副屏，
        //    于是"按配置重新解析"每次都解析回副屏 → 用户选的屏被吃掉。
        //    现在名字 / 序号优先，DeviceId 退成兜底
        //    （虚拟屏设备节点重启后名字和序号都会变，只有 DeviceId 稳）。
        if (!string.IsNullOrWhiteSpace(options.DisplayName))
        {
            var byName = displays.Where(d =>
                d.DeviceName.Contains(options.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                d.DeviceString.Contains(options.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                d.DeviceId.Contains(options.DisplayName, StringComparison.OrdinalIgnoreCase)).ToList();

            // 优先"已接桌面 + 尺寸有效"的那块（同名可能留着历史节点）
            picked = byName.FirstOrDefault(d => d.IsAttached && d.Width > 0 && d.Height > 0)
                 ?? byName.FirstOrDefault();

            if (picked is null)
                log?.Invoke($"没找到名字包含「{options.DisplayName}」的显示器，改按序号找");
        }

        if (picked is null && options.DisplayIndex >= 0)
        {
            picked = displays.FirstOrDefault(d => d.Index == options.DisplayIndex);
            if (picked is null)
                log?.Invoke($"没有序号为 {options.DisplayIndex} 的显示器，改按副屏标识找");
        }

        // ② 兜底：副屏（虚拟显示器）的稳定标识。
        //    名字和序号都失效时才用（虚拟屏设备节点重启后 \\.\DISPLAY10 → \\.\DISPLAY11）。
        if (picked is null && !string.IsNullOrWhiteSpace(options.DisplayId))
        {
            picked = DisplayTopologyManager.PickVirtualDisplay(displays, options.DisplayId);
            if (picked is null)
                log?.Invoke($"没找到 ID 包含「{options.DisplayId}」的显示器，回退到第一块已连接的");
        }

        picked ??= displays.FirstOrDefault(d => d.IsAttached && d.Width > 0 && d.Height > 0)
                 ?? displays.FirstOrDefault();

        if (picked is null || picked.Width <= 0 || picked.Height <= 0)
        {
            log?.Invoke("选中的显示器没有有效尺寸，回退到整个桌面");
            return CaptureTarget.VirtualScreen();
        }

        log?.Invoke($"采集目标显示器: {picked.DeviceString} ({picked.Width}×{picked.Height})");
        return new CaptureTarget
        {
            Kind = SourceKind.Monitor,
            X = picked.Left,
            Y = picked.Top,
            Width = picked.Width,
            Height = picked.Height,
            Title = picked.DeviceString,
            DisplayIndex = picked.Index,
        };
    }

    /// <summary>
    /// 这些进程是系统的 UI 外壳（输入法候选框、搜索框、开始菜单等），
    /// 它们的窗口可能铺满全屏但内容是透明的/空的 —— 抓它们等于抓黑屏。
    /// </summary>
    private static readonly string[] HelperProcesses =
    {
        "TextInputHost", "ShellExperienceHost", "SearchHost", "SearchApp",
        "WindowsShellExperienceHost", "ApplicationFrameHost", "SystemInputBox",
        // GPU / 游戏全屏透明覆盖层（PrintWindow 抓出来永远是全黑）
        "NVIDIA Overlay", "NVIDIA Share", "nvsphelper64", "NVIDIA Web Helper",
        "GameBar", "GameOverlayUI", "Overwolf", "RTSS", "RadeonSoftware",
    };

    /// <summary>窗口是不是系统 UI 外壳或透明覆盖层。</summary>
    public static bool IsHelperWindow(WindowInfo w) =>
        HelperProcesses.Contains(w.ProcessName, StringComparer.OrdinalIgnoreCase)
        // 桌面窗口（Program Manager）只画壁纸和图标，
        // 抓它看不到上面盖着的应用窗口 —— 也不值得投。
        || w.Title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)
        || w.Title.Equals("Windows 输入体验", StringComparison.OrdinalIgnoreCase)
        || w.Title.Contains("GeForce Overlay", StringComparison.OrdinalIgnoreCase)
        || w.Title.Contains("NVIDIA Overlay", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 从可见窗口里挑一个值得投的。
    ///
    /// 优先级：前台窗口（够大且不是外壳）→ 最大的真实窗口。
    /// </summary>
    public static WindowInfo? PickBestWindow(List<WindowInfo> windows, IntPtr foreground)
    {
        WindowInfo? fg = windows.FirstOrDefault(x => x.Handle == foreground);

        if (fg is not null && !IsHelperWindow(fg) && fg.Width >= 480 && fg.Height >= 320)
            return fg;

        return windows
            .Where(x => !IsHelperWindow(x) && x.Width >= 480 && x.Height >= 320)
            .OrderByDescending(x => (long)x.Width * x.Height)
            .FirstOrDefault()
            ?? windows.Where(x => !IsHelperWindow(x))
                      .OrderByDescending(x => (long)x.Width * x.Height)
                      .FirstOrDefault();
    }

    private static CaptureTarget CreateWindowTarget(ServiceOptions options, Action<string>? log)
    {
        List<WindowInfo> windows = ScreenCapture.ListWindows();

        WindowInfo? target = null;
        if (!string.IsNullOrWhiteSpace(options.WindowTitle))
        {
            target = windows.FirstOrDefault(w =>
                w.Title.Contains(options.WindowTitle, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                log?.Invoke($"未找到标题包含「{options.WindowTitle}」的窗口，当前可见窗口: " +
                           string.Join(" | ", windows.Take(6).Select(w => w.Title)));
        }
        else
        {
            // 未指定标题：取当前前台窗口
            IntPtr fg = Win32.GetForegroundWindow();

            // 前台窗口可能只是个提示框/小设置窗（几十像素），
            // 投过去什么都看不清 —— 这种情况下改用最大的可见窗口。
            WindowInfo? picked = PickBestWindow(windows, fg);

            if (picked is not null)
            {
                if (picked.Handle != fg)
                    log?.Invoke($"前台窗口不合适，改用: {picked.Title} ({picked.ProcessName})");
                target = picked;
            }
            else
            {
                log?.Invoke("未指定窗口标题，已回退到第一个可见窗口");
                target = windows.FirstOrDefault();
            }
        }

        if (target is null)
        {
            log?.Invoke("没有可用的窗口，回退到整个桌面");
            return CaptureTarget.VirtualScreen();
        }

        log?.Invoke($"采集目标: {target.Title} ({target.ProcessName})");
        return new CaptureTarget
        {
            Kind = SourceKind.Window,
            WindowHandle = target.Handle,
            X = target.Left,
            Y = target.Top,
            Width = target.Width,
            Height = target.Height,
            Title = target.Title,
        };
    }

    /// <summary>有意义的最小窗口宽度（小于此值认为是提示框之类的小窗）。</summary>
    private const int MinUsefulWidth = 480;

    /// <summary>有意义的最小窗口高度。</summary>
    private const int MinUsefulHeight = 320;
}
