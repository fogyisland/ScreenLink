using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// **DXGI 桌面复制（Desktop Duplication）** —— 快的读屏路径。
///
/// 为什么需要它
/// ------------
/// GDI 的 <c>BitBlt</c> 从屏幕 DC 取画面慢得离谱。实测（Intel N150，1920×1080，
/// 物理控制台的安全桌面）：
///
///   BitBlt 整屏              : 34 ms
///   BitBlt 一半宽             : 17 ms
///   BitBlt 320×240 小区域     : 17 ms   ← 跟半屏一样久！
///   DIB 内存 → 托管数组（拷贝）: 0.85 ms ← 同样的 8 MB，拷贝只要 0.85 ms
///
/// 也就是说慢的不是"拷贝"，是**从屏幕 DC 取内容**这条路径本身 —— 它走显示驱动的
/// 软件路径，比内存拷贝慢 40 倍。这不是能靠多线程绕过去的（实测两个线程并行
/// 也只到 26 fps，再加线程反而更慢）。
///
/// 真正的远程桌面软件（Parsec / Moonlight / Steam Link）都不用 GDI，
/// 它们用 **DXGI 桌面复制**：画面本来就在显存里，复制是 GPU 内部操作，微秒级。
///
/// 限制
/// ----
/// * 只能在**普通桌面**上用 —— 安全桌面（登录界面 / UAC）没有 DWM，DXGI 用不了。
///   所以这条路径失败时会自动退回 GDI（见 <see cref="ThreadedCapture"/>）。
/// * 只能拿到**单个输出**（一块显示器）。多显示器跨屏的场景要退回 GDI。
/// </summary>
public sealed class DxgiCapture : IDisposable
{
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;
    private int _texWidth, _texHeight;
    private bool _frameOpen;
    private readonly object _lock = new();

    /// <summary>输出（显示器）的宽（像素）。</summary>
    public int Width { get; private set; }

    /// <summary>输出（显示器）的高（像素）。</summary>
    public int Height { get; private set; }

    /// <summary>输出在虚拟桌面里的位置（左）。</summary>
    public int Left { get; private set; }

    /// <summary>输出在虚拟桌面里的位置（上）。</summary>
    public int Top { get; private set; }

    /// <summary>最近一次出错的说明（空串 = 一切正常）。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>最近一帧的采集耗时（毫秒，诊断用）。</summary>
    public double LastGrabMs { get; private set; }

    /// <summary>一共成功取了多少帧（诊断用）。</summary>
    public long FramesGrabbed { get; private set; }

    /// <summary>设备是不是被重置了（要重建整个对象）。</summary>
    public bool DeviceLost { get; private set; }

    /// <summary>上次 <see cref="TryBeginFrame"/> 是否仅为画面无变化超时（DXGI_ERROR_WAIT_TIMEOUT）。</summary>
    public bool TimedOut { get; private set; }

    /// <summary>上次 <see cref="TryBeginFrame"/> 是否仅为鼠标指针移动而桌面像素未更新。</summary>
    public bool PointerOnlyUpdate { get; private set; }

    private DxgiCapture() { }

    /// <summary>
    /// 试着建一个 DXGI 桌面复制（默认匹配第一块可用输出）。失败返回 null（调用方退回 GDI）。
    /// </summary>
    public static DxgiCapture? TryCreate() => TryCreate(0, 0, 0, 0);

    /// <summary>
    /// 试着为指定目标桌面区域建一个 DXGI 桌面复制。
    ///
    /// ⚠️ 以前写死了 <c>EnumAdapters1(0)</c> + <c>EnumOutputs(0)</c>（永远只抓主屏）：
    ///    选择副屏或虚拟显示器（IddCx 往往挂在第二块独立适配器上）时，
    ///    永远只能建出主屏的复制器 → 区域检查不匹配 → 释放 → 2 秒后再试，陷入死循环。
    ///
    /// 现在枚举**所有显卡适配器 × 所有输出**，找到覆盖 <c>(targetX, targetY, targetWidth, targetHeight)</c>
    /// 的那一块显示器（传全 0 则回退到第一块已附着的输出）。
    /// </summary>
    public static DxgiCapture? TryCreate(int targetX, int targetY, int targetWidth, int targetHeight)
    {
        // ⚠️ 应急开关：SCREENLINK_NO_DXGI=1 → **完全不用 DXGI**（上层退回 GDI BitBlt）。
        //
        // 为什么需要：机器上**挂了 IddCx 虚拟显示器**时，某些适配器一被 DXGI 访问
        // 就**原生崩溃**（Vortice 的 AccessViolationException，.NET Core 抓不住 →
        // 代理进程直接死，退出码 0xC0000005；服务重启 5 次就放弃 → 平板黑屏）。
        // 绕开"含虚拟显示器的适配器"仍不够 —— 崩在别的适配器上也有可能。
        // 而 GDI 在虚拟屏上实测**反而更快**（60 fps vs DXGI 40~42 fps）。
        if (Environment.GetEnvironmentVariable("SCREENLINK_NO_DXGI") == "1")
        {
            Trace?.Invoke("DXGI: 被 SCREENLINK_NO_DXGI=1 禁用（改走 GDI）");
            return null;
        }

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIOutputDuplication? dup = null;
        OutputDescription desc = default;
        bool wantSpecificRect = targetWidth > 0 && targetHeight > 0;
        string lastSkipReason = "";

        // ⚠️ 混合 DPI 多屏（如主屏 2880×1800@175% + 虚拟副屏 1920×1080@100%）下，
        //    调用 DuplicateOutput / DuplicateOutput1 的线程必须是 Per-Monitor V2 DPI Aware，
        //    否则系统直接返回 E_INVALIDARG (0x80070057)！
        IntPtr prevDpiCtx = IntPtr.Zero;
        try { prevDpiCtx = Win32.SetThreadDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }

        try
        {
            // ⚠️⚠️ 本机**挂了虚拟显示器（IddCx）**时 → **整块不用 DXGI**（直接退回 GDI）。
            //
            // 为什么不能只"跳过挂虚拟屏的那个适配器"：
            //    实测（2026-12-25）那样**照样原生崩溃**（0xC0000005）——
            //    崩在**别的适配器**上（这台机器有 AMD + NVIDIA 两块，虚拟屏挂其中一块）。
            //    .NET Core 抓不住原生 AV → 代理进程直接死 → 服务重启 5 次就放弃 → 平板黑屏。
            //
            //    而 GDI BitBlt 在虚拟屏上实测**反而更快**（60 fps vs DXGI 40~42 fps，
            //    见 AGENTS.md 第九节）—— 所以这里不是"退而求其次"，是更优解。
            //
            //    代价：有虚拟屏的机器上，**物理屏**也跟着走 GDI（实测 ~17 ms/帧，
            //    1080p 约 58 fps，够用）。宁可慢一点也不崩。
            //
            // ⚠️ **这个检查必须放在建 DXGI 工厂 / 枚举适配器之前**：
            //    采集线程每 2 秒探测一次 DXGI，而枚举适配器 + 读 OutputDescription
            //    在双显卡机器上不便宜（还会刷两条日志）。
            //    放在前面 = 每 2 秒只花一次 EnumDisplayDevices 的钱。
            List<DisplayInfo> knownDisplays = SafeListDisplays();
            foreach (DisplayInfo d in knownDisplays)
            {
                // ⚠️⚠️ **这里不能要求 IsAttached**（2026-12-30 修）——
                //
                //    原来的判据是「IsAttached && 是虚拟屏」，可虚拟屏**当前没接在桌面上**
                //    时（0×0 未连接）IsAttached 就是 false → 守卫**不生效** →
                //    于是照样在「挂着 IddCx 输出的那块适配器」上建桌面复制 →
                //    **原生崩溃 0xC0000005**（coreclr.dll 偏移 0x1d45dc）→
                //    代理进程直接死 → 服务 5/10/15 秒一轮地重启它 →
                //    每次重启都重新连平板 → 用户看到「连接时反复弹提示」。
                //
                //    本机只要**装了** IddCx 虚拟显示器（接不接在桌面上都一样）
                //    就整块不用 DXGI —— 与 AGENTS.md 4.10 的结论一致。
                if (DisplayTopologyManager.IsVirtualDisplayDevice(d))
                {
                    LastCreateError = "本机有虚拟显示器（原生崩溃风险，整块不走 DXGI）";
                    Trace?.Invoke("DXGI: 本机有虚拟显示器 → 整块不走 DXGI（原生崩溃风险；GDI 反而更快）");
                    return null;
                }
            }

            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

            // ⚠️⚠️ **第一遍：先把"挂着虚拟显示器"的适配器标出来**。
            //
            //    为什么要在建复制**之前**就知道：
            //    在 IddCx（虚拟显示器）适配器上建桌面复制会**原生崩溃**
            //    （Vortice 的 AccessViolationException，.NET Core 抓不住 →
            //      代理进程直接死，服务不停重启，退出码 0xC0000005）。
            //
            //    ⚠️ **不只是虚拟屏自己会崩** —— 同一块适配器上的**物理输出**一样崩
            //    （EventLog 栈：DuplicateOutput1 → DxgiCapture.TryCreate →
            //      ThreadedCapture.CaptureLoop；实测把采集目标改成虚拟屏之后照样崩，
            //      崩的还是物理输出 DISPLAY1）。
            //    → 凡是枚举出虚拟显示器的适配器，**整块不走 DXGI**，
            //      让上层退回 GDI BitBlt（慢一点，但绝不崩）。
            //
            //    GDI 在虚拟屏上实测反而更快（60 fps vs DXGI 40~42 fps，
            //    见 AGENTS.md 第九节）。
            HashSet<uint> adaptersWithVirtualOutput = FindAdaptersWithVirtualOutput(factory, knownDisplays);

            for (uint ai = 0; factory.EnumAdapters1(ai, out IDXGIAdapter1 adapter).Success; ai++)
            {
                if (adaptersWithVirtualOutput.Contains(ai))
                {
                    lastSkipReason = $"适配器#{ai} 挂着虚拟显示器（整块不走 DXGI，避免原生崩溃）";
                    Trace?.Invoke($"DXGI: 跳过适配器#{ai}（上面挂着虚拟显示器 → 走 GDI）");
                    continue;
                }

                using (adapter)
                {
                    for (uint oi = 0; adapter.EnumOutputs(oi, out IDXGIOutput output).Success; oi++)
                    {
                        if (output is null) continue;
                        using (output)
                        {
                            var cand = output.Description;
                            if (!cand.AttachedToDesktop) continue;

                            int left = cand.DesktopCoordinates.Left;
                            int top = cand.DesktopCoordinates.Top;
                            int width = cand.DesktopCoordinates.Right - left;
                            int height = cand.DesktopCoordinates.Bottom - top;
                            if (width <= 0 || height <= 0) continue;

                            // ⚠️⚠️ **虚拟显示器（IddCx）一律不走 DXGI**：
                            //    在它上面新建桌面复制会**原生崩溃**
                            //    （Vortice 的 AccessViolationException，.NET Core 抓不住 →
                            //      代理进程直接死，服务反复重启，退出码 0xC0000005）。
                            //    实测跟**模式**有关：默认的 1920×1080 偶尔崩，
                            //    非默认模式（3048×2032 等）必崩 —— 与用哪个 API 无关。
                            //    → 直接跳过这个输出，让上层退回 GDI BitBlt：
                            //      慢一点（实测 2.07 MPix 约 17 ms/帧，两线程并行），
                            //      但**绝不崩**。
                            if (IsVirtualDisplayOutput(cand.DeviceName, knownDisplays))
                            {
                                lastSkipReason = $"输出 {cand.DeviceName} 是虚拟显示器（不走 DXGI，避免原生崩溃）";
                                Trace?.Invoke($"DXGI: 跳过虚拟显示器输出 {cand.DeviceName}（{left},{top} {width}x{height}）");
                                if (wantSpecificRect) break;
                                continue;
                            }

                            if (wantSpecificRect)
                            {
                                bool contains =
                                    targetX >= left &&
                                    targetY >= top &&
                                    targetX + targetWidth <= left + width &&
                                    targetY + targetHeight <= top + height;
                                if (!contains) continue;
                            }

                            // 输出被旋转过（显示设置里改了方向）→ 画面是转过来的，不能直接用
                            if (cand.Rotation != ModeRotation.Identity && cand.Rotation != ModeRotation.Unspecified)
                            {
                                lastSkipReason = $"输出 {cand.DeviceName} 被旋转了（{cand.Rotation}）";
                                if (wantSpecificRect) break;
                                continue;
                            }

                            // ⚠️ featureLevels **不能传 null**（Vortice 会传空数组过去 → E_INVALIDARG）
                            // ⚠️ DriverType 也**不能**用 Hardware（部分核显/虚拟显示驱动会直接
                            //    返回 E_INVALIDARG）；用 Unknown + 显式指定适配器最稳。
                            var dr = D3D11.D3D11CreateDevice(
                                adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 },
                                out device, out context);
                            if (dr.Failure)
                            {
                                dr = D3D11.D3D11CreateDevice(
                                    adapter, DriverType.Unknown, DeviceCreationFlags.None,
                                    new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
                                    out device, out context);
                            }
                            if (dr.Failure)
                            {
                                lastSkipReason = $"适配器#{ai} 创建 D3D11 设备失败：{dr}";
                                try { context?.Dispose(); } catch { }
                                try { device?.Dispose(); } catch { }
                                device = null;
                                context = null;
                                if (wantSpecificRect) break;
                                continue;
                            }

                            // 优先用 IDXGIOutput5::DuplicateOutput1 显式声明 BGRA8 格式。
                            //
                            // ⚠️ 虚拟显示器已经在上面被**整个跳过**了（它上面建复制会原生崩溃），
                            //    所以这里只处理物理显示器 —— DuplicateOutput1 在它们上一直没问题。
                            Exception? dupEx = null;

                            // ⚠️ 这行日志是"崩溃定位"的唯一线索（原生 AV 之后什么都不会留下）
                            Trace?.Invoke($"DXGI: 正在复制输出 {cand.DeviceName}（{left},{top} {width}x{height}）" +
                                          $"{(wantSpecificRect ? $"目标 {targetX},{targetY} {targetWidth}x{targetHeight}" : "目标未知")}");

                            try
                            {
                                using IDXGIOutput5? output5 = output.QueryInterfaceOrNull<IDXGIOutput5>();
                                if (output5 is not null)
                                {
                                    dup = output5.DuplicateOutput1(
                                        device, 0,
                                        new[] { Format.B8G8R8A8_UNorm });
                                }
                            }
                            catch (Exception ex5)
                            {
                                dupEx = ex5;
                                dup = null;
                            }

                            if (dup is null)
                            {
                                try
                                {
                                    using IDXGIOutput1 output1 = output.QueryInterface<IDXGIOutput1>();
                                    dup = output1.DuplicateOutput(device);
                                }
                                catch (Exception ex1)
                                {
                                    dupEx = ex1;
                                    dup = null;
                                }
                            }

                            if (dup is null)
                            {
                                lastSkipReason = $"输出 {cand.DeviceName} DuplicateOutput 失败：{dupEx?.Message}";
                                LastCreateDetail = dupEx?.ToString() ?? "";
                                try { context?.Dispose(); } catch { }
                                try { device?.Dispose(); } catch { }
                                device = null;
                                context = null;
                                if (wantSpecificRect) break;
                                continue;
                            }

                            desc = cand;
                            break;
                        }
                    }
                }

                if (dup is not null) break;
            }

            if (dup is null)
            {
                LastCreateError = lastSkipReason.Length > 0
                    ? lastSkipReason
                    : wantSpecificRect
                        ? $"未找到覆盖区域 ({targetX},{targetY} {targetWidth}×{targetHeight}) 的单一 DXGI 显示输出（跨屏将使用 GDI）"
                        : "枚举不到可用的显卡显示输出";
                return null;
            }

            var cap = new DxgiCapture
            {
                _device = device,
                _context = context,
                _duplication = dup,
                Width = desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left,
                Height = desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top,
                Left = desc.DesktopCoordinates.Left,
                Top = desc.DesktopCoordinates.Top,
                DeviceName = desc.DeviceName ?? "",
            };

            if (cap.Width <= 0 || cap.Height <= 0)
            {
                cap.Dispose();
                LastCreateError = "显示器尺寸异常";
                return null;
            }

            LastCreateError = "";
            return cap;
        }
        catch (Exception ex)
        {
            LastCreateError = "建 DXGI 桌面复制时出错: " + ex.Message;
            LastCreateDetail = ex.ToString();
            return null;
        }
        finally
        {
            if (prevDpiCtx != IntPtr.Zero)
            {
                try { Win32.SetThreadDpiAwarenessContext(prevDpiCtx); } catch { }
            }
            // ⚠️ **失败时一定要把已经建好的对象放掉** ——
            //    D3D11 设备不释放会一直占着显卡资源，
            //    重试几次之后连正常的创建都会失败（E_INVALIDARG）。
            if (dup is null)
            {
                try { context?.Dispose(); } catch { }
                try { device?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>当前 DXGI 输出的设备名（如 \\.\DISPLAY2）。</summary>
    public string DeviceName { get; private set; } = "";

    /// <summary>判断目标区域是否完整落在当前 DXGI 输出内。</summary>
    public bool Covers(int x, int y, int width, int height) =>
        x >= Left && y >= Top && x + width <= Left + Width && y + height <= Top + Height;
    /// <summary>
    /// 诊断回调（谁在用它就把日志接过去）。
    ///
    /// ⚠️ 存在的理由：DXGI 复制失败是**原生崩溃**（AV），进程直接死，
    ///    日志里什么都不会留下 —— 只能靠"崩之前的最后一行"定位是哪个输出。
    /// </summary>
    public static Action<string>? Trace { get; set; }

    /// <summary>
    /// 这个 DXGI 输出是不是**虚拟显示器**（IddCx 间接显示）。
    ///
    /// ⚠️ 为什么要专门判：**虚拟屏上不能调 DuplicateOutput1** ——
    ///    实测会原生崩溃（Vortice 的 AV，.NET Core 抓不住 → 进程直接死）。
    ///    判出来之后就不走 DXGI，改用 GDI BitBlt。
    ///
    /// 判定方式：DXGI 的 <c>Description.DeviceName</c>（形如 <c>\\.\DISPLAY11</c>）
    /// 和 <see cref="ScreenCapture.ListDisplays"/> 的结果对上，再看那块屏是不是虚拟的
    /// （DeviceId 形如 <c>Root\MttVDD</c>）。
    ///
    /// ⚠️ **判不出来时一律按"是虚拟屏"处理**（fail-safe）：
    ///    名字对不上，通常意味着 EnumDisplayDevices 和 DXGI 的枚举结果此刻不一致
    ///    （虚拟屏的设备节点刚重启过 —— 每次重启名字都会变，见 AGENTS.md 第十节）。
    ///    这种时候宁可退回 GDI（慢），也不要建那个可能**原生崩溃**的桌面复制。
    /// </summary>
    private static bool IsVirtualDisplayOutput(string? dxgiDeviceName, List<DisplayInfo>? known = null)
    {
        if (string.IsNullOrWhiteSpace(dxgiDeviceName)) return true;

        List<DisplayInfo> displays;
        try
        {
            displays = known is not null ? known : SafeListDisplays();
        }
        catch
        {
            // 枚举失败 → 判不准 → 保守当虚拟屏
            return true;
        }

        foreach (DisplayInfo d in displays)
        {
            if (!string.Equals(d.DeviceName, dxgiDeviceName, StringComparison.OrdinalIgnoreCase))
                continue;

            return DisplayTopologyManager.IsVirtualDisplayDevice(d);
        }

        // 名字对不上 → 判不准 → 按虚拟屏处理（宁可慢，不要崩）
        Trace?.Invoke($"DXGI: 输出 {dxgiDeviceName} 在显示列表里找不到 → 按虚拟屏处理（退回 GDI）");
        return true;
    }

    /// <summary>列出显示设备；失败返回空表（调用方按"判不准"处理）。</summary>
    private static List<DisplayInfo> SafeListDisplays()
    {
        try { return ScreenCapture.ListDisplays(); }
        catch { return new List<DisplayInfo>(); }
    }

    /// <summary>
    /// 找出"上面挂着虚拟显示器输出"的适配器下标。
    ///
    /// ⚠️ 为什么要整块适配器都跳过：在 IddCx 适配器上建桌面复制会**原生崩溃**，
    ///    而且**不只虚拟屏自己会崩** —— 同一块适配器上的**物理输出**也一样崩。
    ///    → 凡是枚举出虚拟显示器的适配器，整个不走 DXGI（退回 GDI BitBlt）。
    /// </summary>
    private static HashSet<uint> FindAdaptersWithVirtualOutput(IDXGIFactory1 factory, List<DisplayInfo> known)
    {
        var result = new HashSet<uint>();

        for (uint ai = 0; factory.EnumAdapters1(ai, out IDXGIAdapter1 probe).Success; ai++)
        {
            using (probe)
            {
                for (uint oi = 0; probe.EnumOutputs(oi, out IDXGIOutput pout).Success; oi++)
                {
                    if (pout is null) continue;
                    using (pout)
                    {
                        var d = pout.Description;
                        if (!d.AttachedToDesktop) continue;
                        if (!IsVirtualDisplayOutput(d.DeviceName, known)) continue;

                        result.Add(ai);
                        Trace?.Invoke($"DXGI: 适配器#{ai} 挂着虚拟显示器 {d.DeviceName} → 整块不走 DXGI");
                        break;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>最近一次创建失败的说明（空串 = 上次成功）。</summary>
    public static string LastCreateError { get; private set; } = "";

    /// <summary>最近一次创建失败的完整异常（诊断用）。</summary>
    public static string LastCreateDetail { get; private set; } = "";

    /// <summary>
    /// 取一帧，并且**保持映射状态**（这样颜色转换可以直接读显存，
    /// 不用先拷到托管数组 —— 省掉 8 MB 的拷贝）。
    ///
    /// 用完**必须**调 <see cref="EndFrame"/>。
    /// </summary>
    /// <param name="timeoutMs">等新画面的超时（毫秒）。</param>
    /// <param name="data">映射后的像素指针（BGRA，自上而下）。</param>
    /// <param name="rowPitch">一行的字节数（可能比 宽*4 大 —— 显存里会对齐）。</param>
    /// <returns>成功返回 true。</returns>
    public bool TryBeginFrame(int timeoutMs, out IntPtr data, out int rowPitch)
    {
        data = IntPtr.Zero;
        rowPitch = 0;

        lock (_lock)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (_duplication is null || _device is null || _context is null)
                {
                    LastError = "DXGI 还没初始化";
                    return false;
                }

                TimedOut = false;
                PointerOnlyUpdate = false;
                var r = _duplication.AcquireNextFrame((uint)timeoutMs, out OutduplFrameInfo frameInfo, out IDXGIResource resource);
                if (r.Failure)
                {
                    // DXGI_ERROR_WAIT_TIMEOUT：桌面画面未变化，不是错误
                    if (r.Code == unchecked((int)0x887A0027))
                    {
                        TimedOut = true;
                        LastError = "";
                        return false;
                    }
                    // DXGI_ERROR_ACCESS_LOST：设备被重置（显卡驱动重启 / 桌面切换 / 扩展屏变更）
                    if (r.Code == unchecked((int)0x887A0006))
                        DeviceLost = true;
                    LastError = "没有新画面（画面没变化，或者设备被重置）";
                    return false;
                }

                // 仅鼠标移动/形态变化且无新桌面合成帧（AccumulatedFrames == 0 且已经取过至少一帧）：
                // 避免在虚拟显示器驱动上复制未刷新的表面导致偶发黑块，直接交由上层复用缓存并重绘新光标位置！
                if (FramesGrabbed > 0 && frameInfo.AccumulatedFrames == 0 && frameInfo.LastPresentTime == 0)
                {
                    try { resource.Dispose(); } catch { }
                    try { _duplication.ReleaseFrame(); } catch { }
                    PointerOnlyUpdate = true;
                    LastError = "";
                    return false;
                }

                _frameOpen = true;

                // ⚠️ resource 必须 Dispose —— 否则每帧泄漏一个 IDXGIResource COM 引用
                using (resource)
                using (ID3D11Texture2D screen = resource.QueryInterface<ID3D11Texture2D>())
                {
                    // 拷到 CPU 能读的那份（staging）
                    EnsureStaging(_device, screen);
                    _context.CopyResource(_staging, screen);
                }

                MappedSubresource mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                data = mapped.DataPointer;
                rowPitch = (int)mapped.RowPitch;

                LastError = "";
                LastGrabMs = sw.Elapsed.TotalMilliseconds;
                FramesGrabbed++;
                return true;
            }
            catch (Exception ex)
            {
                LastError = "DXGI 采集出错: " + ex.Message;
                _frameOpen = false;
                return false;
            }
        }
    }

    /// <summary>结束当前帧（解除映射 + 交还帧）。跟 <see cref="TryBeginFrame"/> 配对。</summary>
    public void EndFrame()
    {
        lock (_lock)
        {
            if (!_frameOpen) return;
            _frameOpen = false;
            try { _context?.Unmap(_staging, 0); } catch { }
            try { _duplication?.ReleaseFrame(); } catch { }
        }
    }

    private void EnsureStaging(ID3D11Device device, ID3D11Texture2D screen)
    {
        var sd = screen.Description;
        if (_staging is not null && _texWidth == (int)sd.Width && _texHeight == (int)sd.Height)
            return;

        _staging?.Dispose();
        var desc = new Texture2DDescription
        {
            Width = sd.Width,
            Height = sd.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = sd.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        _staging = device.CreateTexture2D(desc);

        _texWidth = (int)sd.Width;
        _texHeight = (int)sd.Height;
    }

    /// <summary>
    /// 从映射好的画面里裁一块出来（放到托管数组）。
    ///
    /// 只有在"要缩放"或"采集区域不是整块显示器"时才用得上 ——
    /// 常见情况直接零拷贝转 NV12，不用走这里。
    /// </summary>
    public static unsafe void CopyRegion(IntPtr src, int srcRowPitch, byte[] dst,
                                         int dstWidth, int dstHeight,
                                         int srcX, int srcY, int srcWidth, int srcHeight)
    {
        fixed (byte* d = dst)
        {
            byte* s = (byte*)src;
            int rowBytes = dstWidth * 4;
            for (int y = 0; y < dstHeight; y++)
            {
                byte* row = s + (long)(srcY + y) * srcRowPitch + (long)srcX * 4;
                System.Buffer.MemoryCopy(row, d + (long)y * rowBytes, rowBytes, rowBytes);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _frameOpen = false;
            try { _staging?.Dispose(); } catch { }
            _staging = null;
            try { _duplication?.Dispose(); } catch { }
            _duplication = null;
            try { _context?.Dispose(); } catch { }
            _context = null;
            try { _device?.Dispose(); } catch { }
            _device = null;
        }
    }
}
