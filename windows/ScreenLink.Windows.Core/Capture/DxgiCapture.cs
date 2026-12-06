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

    private DxgiCapture() { }

    /// <summary>
    /// 试着建一个 DXGI 桌面复制。失败返回 null（调用方退回 GDI）。
    /// </summary>
    public static DxgiCapture? TryCreate()
    {
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIOutputDuplication? dup = null;
        OutputDescription desc = default;

        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            if (factory.EnumAdapters1(0, out IDXGIAdapter1 adapter).Failure)
            {
                LastCreateError = "枚举不到显卡适配器";
                return null;
            }

            using (adapter)
            {
                // ⚠️ featureLevels **不能传 null**（Vortice 会传空数组过去 → E_INVALIDARG）
                // ⚠️ DriverType 也**不能**用 Hardware（这台机器上 Intel 驱动会直接
                //    返回 E_INVALIDARG）；用 Unknown + 显式指定适配器最稳。
                var dr = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None,
                                                 new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
                                                 out device, out context);
                if (dr.Failure)
                {
                    LastCreateError = $"创建 D3D11 设备失败：{dr}";
                    return null;
                }

                if (adapter.EnumOutputs(0, out IDXGIOutput output).Failure || output is null)
                {
                    LastCreateError = "这块显卡没有输出（没接显示器？）";
                    return null;
                }

                using (output)
                {
                    desc = output.Description;

                    // 输出被旋转过（显示设置里改了方向）→ 画面是转过来的，不能直接用
                    if (desc.Rotation != ModeRotation.Identity && desc.Rotation != ModeRotation.Unspecified)
                    {
                        LastCreateError = $"输出被旋转了（{desc.Rotation}）";
                        return null;
                    }

                    using IDXGIOutput1 output1 = output.QueryInterface<IDXGIOutput1>();
                    dup = output1.DuplicateOutput(device);
                }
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

                var r = _duplication.AcquireNextFrame((uint)timeoutMs, out _, out IDXGIResource resource);
                if (r.Failure)
                {
                    // DXGI_ERROR_ACCESS_LOST：设备被重置（显卡驱动重启 / 桌面切换）
                    if (r.Code == unchecked((int)0x887A0006))
                        DeviceLost = true;
                    LastError = "没有新画面（画面没变化，或者设备被重置）";
                    return false;
                }

                _frameOpen = true;

                using ID3D11Texture2D screen = resource.QueryInterface<ID3D11Texture2D>();

                // 拷到 CPU 能读的那份（staging）
                EnsureStaging(_device, screen);
                _context.CopyResource(_staging, screen);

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
