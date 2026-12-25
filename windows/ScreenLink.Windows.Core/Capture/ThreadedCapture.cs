using System.Collections.Concurrent;
using System.Diagnostics;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// 多线程采集引擎 —— 解决「读屏太慢，帧率上不去」。
///
/// 为什么需要它
/// ------------
/// 实测（`--capbench`，在真正采集的那个会话里量，1920×1080）：
///
///   BitBlt 整屏（单线程）          : 33.8 ms   ← 一帧的周期就是它 → 29 fps
///   BitBlt 小区域 480×270          : 16.9 ms   ← 面积减到 1/16，时间只减一半
///   BitBlt 到 16 位 DIB            : 34.0 ms   ← 不是位深的问题
///   GetDIBits 直接取屏幕 DC        : 取不到
///   **两线程并行 BitBlt（每帧摊到）: 17.1 ms** ← **并行有效！**
///
/// 也就是说：**读屏这份开销是可以并行的**（不是被显卡串行化）。
/// 那就用多个线程错开时间各读各的：
///
///   线程 A：  BitBlt ──34ms──► 帧(t=0)
///   线程 B：       BitBlt ──34ms──► 帧(t=17)
///   线程 A：            BitBlt ──34ms──► 帧(t=34)
///
/// 两个线程**错开半个帧间隔**，所以拿到的是**不同时刻**的画面（不是同一帧复制两份），
/// 帧率直接翻倍。
///
/// 三段流水线
/// ----------
///   采集线程 ×N ──► 队列 ──► 转换线程 ──► 队列 ──► 调用方（编码+发送）
///   （BitBlt 34ms）      （NV12 转换 + 锐化 ~11ms）
///
/// 转换和抓屏完全并行 → 帧周期 = 抓屏时间 / 线程数。
///
/// 缓冲区所有权
/// ------------
/// BGRA / NV12 缓冲都从**池**里取用，用完还回池子 ——
/// 每帧 new 一个 3 MB 数组是 LOH 分配，会把帧率打到 8 fps（实测踩过）。
/// </summary>
internal sealed class ThreadedCapture : IDisposable
{
    /// <summary>一帧在流水线里的数据。</summary>
    private sealed class Frame
    {
        public byte[] Bgra = Array.Empty<byte>();
        public byte[]? Nv12;
        public int SrcW, SrcH, OutW, OutH;
        public double Sharpen;

        /// <summary>
        /// 采集序号 —— 多个转换线程会**乱序**完成帧，
        /// 交付时必须按序号排好，否则画面会"倒带"（看起来就是闪）。
        /// </summary>
        public long Seq;
    }

    /// <summary>暂停采集（没人看的时候别读屏）。</summary>
    public volatile bool Paused;

    /// <summary>采集线程数（错开时间各读各的）。</summary>
    public int ThreadCount
    {
        get => _threadCount;
        set
        {
            int v = Math.Clamp(value, 1, 4);
            if (v == _threadCount) return;
            _threadCount = v;
            lock (_lock) { _paramVersion++; }
            // 线程数变了要真的重建：多的线程自己会退出，少的补上来。
            EnsureStarted();
        }
    }
    private int _threadCount = 2;

    /// <summary>目标帧率（所有线程加起来）。</summary>
    public int TargetFps { get; set; } = 30;

    /// <summary>采集区域左上角 X（虚拟桌面坐标）。</summary>
    public int X { get; set; }

    /// <summary>
    /// 采集区域左上角 **Y**（虚拟桌面坐标）。
    ///
    /// ⚠️ 以前这个值**被静默丢弃**（方法签名收了 y 却不用，BitBlt 也写死 0），
    ///    于是：
    ///      * 「一块区域」的 Y≠0 → 抓错垂直带；
    ///      * **选副屏**（副屏在主屏上方/下方时 Y≠0）→ 抓的是主屏那块地方。
    ///    现在真的用它了。
    /// </summary>
    public int Y { get; set; }

    /// <summary>采集区域宽。</summary>
    public int Width { get; set; } = 1920;

    /// <summary>采集区域高。</summary>
    public int Height { get; set; } = 1080;

    /// <summary>输出尺寸（NV12）。</summary>
    public int OutWidth { get; set; } = 1920;

    /// <summary>输出高度（NV12）。</summary>
    public int OutHeight { get; set; } = 1072;

    /// <summary>预锐化强度。</summary>
    public double Sharpen { get; set; }

    /// <summary>最近一次采集失败的原因。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>最近一次 BitBlt 的耗时（毫秒，诊断用）。</summary>
    public double LastBitBltMs { get; private set; }

    /// <summary>最近一次转换的耗时（毫秒，诊断用）。</summary>
    public double LastConvertMs { get; private set; }

    // ---------------------------------------------------------------------
    // DXGI 桌面复制（快路径）
    // ---------------------------------------------------------------------
    //
    // GDI 的 BitBlt 从屏幕 DC 取画面要 34 ms/帧（1920×1080），是整条链路的瓶颈。
    // DXGI 桌面复制是 GPU 内部操作，快两个数量级。
    //
    // 但它**只能在普通桌面上用**（安全桌面没有 DWM），
    // 所以建不起来就自动退回 GDI（两条路都留着）。
    private DxgiCapture? _dxgi;
    private DateTime _lastDxgiProbe = DateTime.MinValue;
    /// <summary>记录被判定为"跨多显示器无法用单一 DXGI 输出"的 _paramVersion，避免每 2 秒无效重建一次。</summary>
    private int _dxgiSkippedVersion = -1;

    /// <summary>现在走的是哪条路（诊断用）。</summary>
    public string CapturePath => _dxgi != null ? "DXGI 桌面复制" : "GDI BitBlt";

    /// <summary>DXGI 不可用时的原因（空串 = 还没试 / 正常）。</summary>
    public string DxgiError { get; private set; } = "";

    /// <summary>
    /// GDI 抓屏器 —— 一个线程自己拥有一份 DIB 和屏幕 DC。
    ///
    /// 抽出来是因为 DXGI 那条路也需要它做**兜底**：
    /// DXGI 只在"画面变了"的时候给新帧，屏幕静止时会一直超时
    /// （实测登录界面 3 秒只给 2 帧）。这时候要靠 GDI 兜住，
    /// 否则平板上看到的是一张冻住的画面。
    /// </summary>
    private sealed class GdiGrabber : IDisposable
    {
        private IntPtr _memDC, _dib, _bits, _screenDC;
        private int _w, _h;

        /// <summary>准备位图（尺寸变了会重建）。</summary>
        public bool Ensure(int w, int h)
        {
            if (_dib != IntPtr.Zero && _w == w && _h == h) return true;

            if (_dib != IntPtr.Zero) { Win32.DeleteObject(_dib); Win32.DeleteDC(_memDC); }
            _dib = IntPtr.Zero;
            _memDC = IntPtr.Zero;

            IntPtr dcSetup = Win32.GetDC(IntPtr.Zero);
            if (dcSetup == IntPtr.Zero) return false;

            _memDC = Win32.CreateCompatibleDC(dcSetup);
            var info = new Win32.BITMAPINFO
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                biWidth = w,
                biHeight = -h,     // 负数 = 自上而下
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };
            _dib = Win32.CreateDIBSection(dcSetup, ref info, Win32.DIB_RGB_COLORS,
                                          out _bits, IntPtr.Zero, 0);
            Win32.SelectObject(_memDC, _dib);
            Win32.ReleaseDC(IntPtr.Zero, dcSetup);

            _w = w; _h = h;
            return _dib != IntPtr.Zero;
        }

        /// <summary>抓一帧到 DIB 里（成功返回 true）。</summary>
        public bool Grab(int x, int y, int w, int h, bool captureLayered = false)
        {
            if (_dib == IntPtr.Zero) return false;

            // 屏幕 DC **缓存起来**（每帧 GetDC(NULL) + ReleaseDC 很贵）。
            // ⚠️ GetDC(IntPtr.Zero) 是整个虚拟桌面的 DC，支持任意多显示器正/负坐标。
            if (_screenDC == IntPtr.Zero)
            {
                _screenDC = Win32.GetDC(IntPtr.Zero);
                if (_screenDC == IntPtr.Zero) return false;
            }

            // ⚠️ 在 Windows 10/11 普通 DWM 桌面上不要加 CAPTUREBLT：
            //    DWM 已经合成好分层窗口；额外加 CAPTUREBLT 会在虚拟显示器(IddCx)/硬件加速窗口上
            //    触发严重的黑块与闪烁！仅在安全桌面等无 DWM 环境按需开启。
            int rop = captureLayered ? (Win32.SRCCOPY | Win32.CAPTUREBLT) : Win32.SRCCOPY;
            if (!Win32.BitBlt(_memDC, 0, 0, w, h, _screenDC, x, y, rop))
            {
                // DC 可能失效了（桌面切换）→ 重新获取再来一次
                try { Win32.ReleaseDC(IntPtr.Zero, _screenDC); } catch { }
                _screenDC = IntPtr.Zero;
                return false;
            }
            return true;
        }

        /// <summary>DIB 的像素内存指针（零拷贝转换用）。</summary>
        public IntPtr Bits => _bits;

        public void Dispose()
        {
            if (_dib != IntPtr.Zero) { try { Win32.DeleteObject(_dib); } catch { } _dib = IntPtr.Zero; }
            if (_memDC != IntPtr.Zero) { try { Win32.DeleteDC(_memDC); } catch { } _memDC = IntPtr.Zero; }
            if (_screenDC != IntPtr.Zero) { try { Win32.ReleaseDC(IntPtr.Zero, _screenDC); } catch { } _screenDC = IntPtr.Zero; }
        }
    }

    private readonly BlockingCollection<Frame> _captured = new(new ConcurrentQueue<Frame>());
    private readonly BlockingCollection<Frame> _ready = new(new ConcurrentQueue<Frame>());
    private readonly ConcurrentBag<byte[]> _bgraPool = new();
    private readonly ConcurrentBag<byte[]> _nv12Pool = new();

    /// <summary>已转换完成、但还没按序交付的帧（key = 采集序号）。</summary>
    private readonly SortedDictionary<long, Frame> _completed = new();
    private long _seqCounter;

    private readonly object _lock = new();
    private readonly List<Thread> _threads = new();
    private readonly List<Thread> _converters = new();
    private volatile bool _stop;

    /// <summary>采集区域/尺寸变了（线程要重建位图）。</summary>
    private int _paramVersion;

    /// <summary>启动线程（幂等；线程数变了会补齐/让多余的退出）。</summary>
    public void EnsureStarted()
    {
        lock (_lock)
        {
            // 已经 Dispose 了就不能再起线程 —— 否则新线程会去用一个已经释放的引擎
            // （Dispose 之后 TryTakeFrame 仍可能被调用，比如关窗口时的最后几帧）。
            if (_disposed) return;

            int want = Math.Max(1, ThreadCount);

            // 死掉的线程要清掉再补 —— 桌面切换时线程会自己退出（见 CaptureLoop）
            _threads.RemoveAll(t => !t.IsAlive);

            while (_threads.Count < want)
            {
                int index = _threads.Count;
                var t = new Thread(() => CaptureLoop(index))
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = $"ScreenLink 采集 #{index}",
                };
                _threads.Add(t);
                t.Start();
            }

            if (_threads.Count == 0) return;

            _stop = false;
            _paramVersion++;
        }
    }

    /// <summary>采集参数变了 → 让线程重建位图。</summary>
    public void UpdateParameters(int x, int y, int width, int height,
                                 int outWidth, int outHeight, double sharpen)
    {
        lock (_lock)
        {
            if (X == x && Y == y && Width == width && Height == height &&
                OutWidth == outWidth && OutHeight == outHeight && Math.Abs(Sharpen - sharpen) < 0.001)
                return;

            X = x;
            Y = y;
            Width = width;
            Height = height;
            OutWidth = outWidth;
            OutHeight = outHeight;
            Sharpen = sharpen;
            _paramVersion++;
            // 目标区域变更（如主屏 ↔ 副屏切换）时允许立刻重新探测 DXGI，不再白等 2 秒
            _dxgiSkippedVersion = -1;
            _lastDxgiProbe = DateTime.MinValue;
        }
    }

    /// <summary>取一帧已经转好的 NV12（没有就等一会儿）。</summary>
    public (byte[]? Nv12, int Width, int Height) TryTakeFrame(int timeoutMs = 200)
    {
        EnsureStarted();

        // 上一次交给调用方的 NV12 缓冲可以还回来了
        // （调用方在这次调用之前已经把它编码完了）。
        if (_pendingNv12Return is not null)
        {
            _nv12Pool.Add(_pendingNv12Return);
            _pendingNv12Return = null;
        }

        Frame? frame = null;
        try
        {
            // ⚠️ **永远取最新的一帧**，队列里更旧的直接丢掉。
            //
            // 以前这里取的是"最旧的一帧"（按采集序号排队，保证顺序）。
            // 但采集是**独立线程**按目标帧率跑的（2 个线程错开 → 每帧间隔产出 2 帧），
            // 发送端却 40ms 才取一帧 —— 队列里必然积压 1~2 帧旧画面。
            // 取最旧的那帧 = 屏幕上显示的是 40~80ms 前的旧内容，
            // 而这些旧帧**根本没人看**（发出去立刻就被下一帧覆盖）。
            //
            // 投屏/远程控制要的是"最新画面"，不是"完整序列"。
            // 丢帧对 H.264 编码器没有影响（本来就允许丢），
            // 换来的是端到端延迟直接少掉 1~2 帧。
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            lock (_lock)
            {
                while (_completed.Count == 0 && !_stop && !_disposed)
                {
                    int remain = timeoutMs - (int)deadline.ElapsedMilliseconds;
                    if (remain <= 0) break;
                    // 用 Monitor.Wait 替代 Thread.Sleep(2) —— 新帧到达时毫秒内立刻唤醒，
                    // 彻底消除 Windows 默认 15.6 ms 时钟粒度带来的额外轮询延迟。
                    Monitor.Wait(_lock, remain);
                }

                if (_completed.Count > 0)
                {
                    var newest = _completed.Keys.Last();
                    frame = _completed[newest];
                    _completed.Remove(newest);

                    // 更旧的全部作废（缓冲还回池子，别浪费）
                    while (_completed.Count > 0)
                    {
                        var oldest = _completed.Keys.First();
                        if (_completed.TryGetValue(oldest, out var drop))
                        {
                            if (drop.Nv12 is not null) _nv12Pool.Add(drop.Nv12);
                            _completed.Remove(oldest);
                        }
                    }

                    // ⚠️ **必须 Pulse**：采集线程在等"背压解除"（队列里没那么多帧了）。
                    // 不唤醒的话它们只能等 50 ms 超时 → 采集延迟平白多 50 ms。
                    Monitor.PulseAll(_lock);
                }
            }
        }
        catch (InvalidOperationException) { return (null, 0, 0); }

        if (frame is null) return (null, 0, 0);

        byte[] nv12 = frame.Nv12!;
        _pendingNv12Return = nv12;
        return (nv12, frame.OutW, frame.OutH);
    }

    /// <summary>上次取走的 NV12 缓冲（下次取帧时归还池子）。</summary>
    private byte[]? _pendingNv12Return;

    private volatile int _lastBgraW, _lastBgraH;
    private volatile bool _snapshotRequested;
    private byte[]? _snapshot;

    /// <summary>请求保存一帧（存 PNG 用）。下一帧抓完就会留下副本。</summary>
    public void RequestSnapshot() => _snapshotRequested = true;

    /// <summary>取一份最近抓到的 BGRA 拷贝（存 PNG 用）。</summary>
    public byte[]? CopyLastBgra()
    {
        var snap = _snapshot;
        if (snap is null) return null;
        var copy = new byte[_lastFrameSize];
        Array.Copy(snap, copy, Math.Min(copy.Length, snap.Length));
        return copy;
    }

    private int _lastFrameSize;

    /// <summary>最近一帧的宽（存帧/诊断用）。</summary>
    public int LastWidth => _lastBgraW;

    /// <summary>最近一帧的高（存帧/诊断用）。</summary>
    public int LastHeight => _lastBgraH;

    /// <summary>
    /// 走 DXGI 桌面复制取一帧。
    ///
    /// 跟 GDI 路径的差别：
    ///   * 取画面在 GPU 里完成（微秒级），不用等显示驱动把画面读回内存；
    ///   * 颜色转换**直接从显存做**（不用先拷进托管数组）。
    /// </summary>
    private void CaptureDxgiFrame()
    {
        var dxgi = _dxgi;
        if (dxgi is null) return;

        // -----------------------------------------------------------------
        // 背压（同 GDI 路径）：**别去采没人要的帧**。
        //
        // DXGI 这边更明显 —— AcquireNextFrame 最快能按**显示器的刷新率**出帧
        // （虚拟屏是 120 Hz！），而发送端 40 ms 才取一帧。
        // 不挡住的话，120 帧/秒的采集 + 每帧一次锐化 = 白烧好几个核。
        // -----------------------------------------------------------------
        lock (_lock)
        {
            if (_completed.Count >= 2)
            {
                Monitor.Wait(_lock, 50);   // 消费端取走帧时会 Pulse 唤醒
                return;
            }
        }

        int sx, sy, sw, sh, ow, oh, ver;
        double sharpen;
        lock (_lock)
        {
            sx = X; sy = Y; sw = Width; sh = Height; ow = OutWidth; oh = OutHeight; sharpen = Sharpen; ver = _paramVersion;
        }

        // 采集区域必须落在**这一块显示器**里（切换了显示器或跨多屏时释放当前复制器）
        if (!dxgi.Covers(sx, sy, sw, sh))
        {
            // ⚠️ 丢掉之前必须 Dispose：DXGI 的设备/上下文/复制接口都是 COM 对象，
            //    直接 `_dxgi = null` 会让它们活到进程退出（每次切区域漏一整套）。
            try { dxgi.Dispose(); } catch { }
            _dxgi = null;
            // 立刻尝试按新区域重选 DXGI 输出（切到副屏时下一轮就能命中副屏输出）
            _lastDxgiProbe = DateTime.MinValue;
            return;
        }

        int srcX = sx - dxgi.Left;
        int srcY = sy - dxgi.Top;

        var cycle = Stopwatch.StartNew();

        // 目标采集周期略快于发送目标（×0.92），防止与发送端相位拍频导致丢半帧
        double targetIntervalMs = (1000.0 / Math.Max(1, TargetFps)) * 0.92;
        int acquireTimeoutMs = Math.Clamp((int)(targetIntervalMs * 0.5), 4, 12);

        // 等新画面：
        //    - 画面静止时（DXGI_ERROR_WAIT_TIMEOUT），若已缓存上一帧同尺寸的 DXGI NV12，
        //      直接 ~0.2 ms 复用上一帧即可，绝不退回 56 ms 的 GDI BitBlt；
        //    - 仅在首帧尚无缓存、或遇到非超时错误时才退回 GDI 兜底；
        //    - 若遇到 DeviceLost（DXGI_ERROR_ACCESS_LOST），立刻重建 DXGI。
        if (!dxgi.TryBeginFrame(acquireTimeoutMs, out IntPtr data, out int rowPitch))
        {
            if (dxgi.DeviceLost)
            {
                DxgiError = "DXGI 设备已重置（显示配置变化），正在重建";
                try { dxgi.Dispose(); } catch { }
                _dxgi = null;
                _lastDxgiNv12 = null;
                _lastDxgiProbe = DateTime.MinValue;
                return;
            }

            if ((dxgi.TimedOut || dxgi.PointerOnlyUpdate) && _lastDxgiNv12 is not null &&
                _lastDxgiW == ow && _lastDxgiH == oh && _lastDxgiVer == ver)
            {
                int need = ow * oh * 3 / 2;
                if (!_nv12Pool.TryTake(out byte[]? copy) || copy.Length < need)
                    copy = new byte[need];
                Buffer.BlockCopy(_lastDxgiNv12, 0, copy, 0, need);
                // 静止桌面或仅鼠标移动时，在副本上合成最新光标位置（不污染缓存，60fps 丝滑无残影）
                CursorOverlay.DrawOnNv12(copy, ow, oh, sx, sy, sw, sh);
                LastError = "";
                Deliver(copy, sw, sh, ow, oh, sharpen);

                WaitRemainder(cycle, targetIntervalMs);
                return;
            }

            LastError = dxgi.LastError;
            CaptureGdiFallback(sx, sy, sw, sh, ow, oh, sharpen, cycle);
            return;
        }

        try
        {
            LastBitBltMs = dxgi.LastGrabMs;
            var swc = Stopwatch.StartNew();

            byte[] nv12 = ConvertToNv12(data, rowPitch, srcX, srcY, sw, sh, ow, oh);
            if (sharpen > 0)
                ScreenCapture.SharpenLuma(nv12, ow, oh, sharpen);

            // 缓存最近一帧**不含光标**的 DXGI 画面，画面静止或仅鼠标移动时可直接复用并重绘新光标
            int needCache = ow * oh * 3 / 2;
            if (_lastDxgiNv12 is null || _lastDxgiNv12.Length < needCache)
                _lastDxgiNv12 = new byte[needCache];
            Buffer.BlockCopy(nv12, 0, _lastDxgiNv12, 0, needCache);
            _lastDxgiW = ow;
            _lastDxgiH = oh;
            _lastDxgiVer = ver;

            // 在输出帧上合成系统硬件光标（解决 DXGI 桌面复制在扩展虚拟副屏上看不见鼠标的问题）
            CursorOverlay.DrawOnNv12(nv12, ow, oh, sx, sy, sw, sh);

            LastConvertMs = swc.Elapsed.TotalMilliseconds;
            LastError = "";

            Deliver(nv12, sw, sh, ow, oh, sharpen);

            // 精确等待剩余周期（配合 1 ms 定时器，绝不再出现 Thread.Sleep 15.6 ms 向上取整）
            WaitRemainder(cycle, targetIntervalMs);
        }
        finally
        {
            dxgi.EndFrame();
        }
    }

    /// <summary>精确等待当前帧剩余时间（毫秒级睡眠 + 末尾轻量自旋）。</summary>
    private static void WaitRemainder(Stopwatch cycle, double targetMs)
    {
        double remain = targetMs - cycle.Elapsed.TotalMilliseconds;
        if (remain <= 0.5) return;
        int sleepMs = (int)(remain - 1.2);
        if (sleepMs >= 1) Thread.Sleep(sleepMs);
        while (cycle.Elapsed.TotalMilliseconds < targetMs)
            Thread.SpinWait(64);
    }

    /// <summary>最近一帧 DXGI 输出的 NV12 缓存（用于画面静止超时时 0.2 ms 快速复用）。</summary>
    private byte[]? _lastDxgiNv12;
    private int _lastDxgiW, _lastDxgiH, _lastDxgiVer;

    /// <summary>DXGI 线程的 GDI 兜底（屏幕静止 / 安全桌面时用）。</summary>
    private void CaptureGdiFallback(int sx, int sy, int sw, int sh, int ow, int oh, double sharpen, Stopwatch cycle)
    {
        _dxgiGdi ??= new GdiGrabber();
        if (!_dxgiGdi.Ensure(sw, sh))
        {
            LastError = "GDI 兜底：建位图失败";
            Thread.Sleep(20);
            return;
        }

        var sw2 = Stopwatch.StartNew();
        if (!_dxgiGdi.Grab(sx, sy, sw, sh))
        {
            LastError = "GDI 兜底：BitBlt 失败";
            Thread.Sleep(20);
            return;
        }
        LastBitBltMs = sw2.Elapsed.TotalMilliseconds;

        var swc = Stopwatch.StartNew();
        byte[] nv12 = ConvertToNv12(_dxgiGdi.Bits, sw * 4, 0, 0, sw, sh, ow, oh);
        if (sharpen > 0)
            ScreenCapture.SharpenLuma(nv12, ow, oh, sharpen);
        CursorOverlay.DrawOnNv12(nv12, ow, oh, sx, sy, sw, sh);
        LastConvertMs = swc.Elapsed.TotalMilliseconds;

        Deliver(nv12, sw, sh, ow, oh, sharpen);

        WaitRemainder(cycle, (1000.0 / Math.Max(1, TargetFps)) * 0.92);
    }

    /// <summary>DXGI 线程的 GDI 兜底抓屏器。</summary>
    private GdiGrabber? _dxgiGdi;

    /// <summary>
    /// BGRA → NV12。源可以是显存指针（DXGI），也可以是 DIB 的像素内存（GDI）。
    ///
    /// 宽度没变的时候**零拷贝**直接转；变了就先落到托管数组再缩放。
    /// </summary>
    private unsafe byte[] ConvertToNv12(IntPtr src, int stride, int srcX, int srcY,
                                 int sw, int sh, int ow, int oh)
    {
        int needNv12 = ow * oh * 3 / 2;
        if (!_nv12Pool.TryTake(out byte[]? nv12)) nv12 = new byte[needNv12];
        else if (nv12.Length < needNv12) nv12 = new byte[needNv12];

        // 无缩放（或仅 16 对齐底部裁剪）→ 直接零拷贝多线程转 NV12
        if ((ow >= sw && oh >= sh) || (ow == sw && sh >= oh && (sh - oh) < 16))
        {
            IntPtr offsetPtr = (IntPtr)((byte*)src + (long)srcY * stride + (long)srcX * 4);
            ScreenCapture.BgraToNv12(offsetPtr, nv12, ow, oh, stride);
            return nv12;
        }

        // 需要缩小（如 2880×1800 → 1728×1072）→ 融合多线程双线性缩放 + BGRA→NV12（零中间 21MB 拷贝）
        ScreenCapture.ScaleAndBgraToNv12(src, stride, srcX, srcY, sw, sh, nv12, ow, oh);
        return nv12;
    }

    /// <summary>把转好的 NV12 交付出去（按采集序号排队，保证顺序）。</summary>
    private void Deliver(byte[] nv12, int sw, int sh, int ow, int oh, double sharpen)
    {
        var frame = new Frame
        {
            Nv12 = nv12,
            SrcW = sw,
            SrcH = sh,
            OutW = ow,
            OutH = oh,
            Sharpen = sharpen,
            Seq = System.Threading.Interlocked.Increment(ref _seqCounter),
        };

        lock (_lock)
        {
            _completed[frame.Seq] = frame;
            while (_completed.Count > 4)
            {
                // 太多了（消费端跟不上）→ 丢最旧的
                var oldest = _completed.Keys.First();
                if (_completed.TryGetValue(oldest, out var drop))
                {
                    if (drop.Nv12 is not null) _nv12Pool.Add(drop.Nv12);
                    _completed.Remove(oldest);
                }
            }
            Monitor.PulseAll(_lock);
        }
    }
    /// <summary>采集线程主循环。</summary>
    private void CaptureLoop(int index)
    {
        // 每个线程都要自己切到输入桌面（GDI 的桌面是**线程**属性）
        Win32.AttachThreadToDefaultDesktop(out _);

        // ⚠️ **桌面是线程属性，切不回去** ——
        //    SetThreadDesktop 在线程用过 USER32 之后就失败了。
        //    所以会话在"登录界面 ↔ 正常桌面"之间切换时，
        //    这个线程得**整个重建**才能跟上（自己退出 → EnsureStarted 补新的）。
        bool startedOnSecure = Win32.IsSecureDesktop();

        IntPtr memDC = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        IntPtr dibBits = IntPtr.Zero;
        IntPtr cachedDC = IntPtr.Zero;
        int dibW = 0, dibH = 0;
        int seenVersion = -1;

        // 错开启动时间 → 拿到的是**不同时刻**的画面（而不是同一帧复制两份）
        int staggerMs = ThreadCount > 0 ? (1000 / Math.Max(1, TargetFps)) : 0;
        if (index > 0) Thread.Sleep(staggerMs * index);

        try
        {
            while (!_stop)
            {
                // 线程数被调小了 → 这个线程让位（退出）
                if (index >= ThreadCount) break;

                // 桌面状态变了（登录界面 ↔ 正常桌面）→ 这个线程得重建
                if (Win32.IsSecureDesktop() != startedOnSecure) break;

                // 没人看的时候别读屏（省 1.3 个核）
                if (Paused)
                {
                    Thread.Sleep(200);
                    continue;
                }

                // -----------------------------------------------------------------
                // DXGI 探测
                //
                // ⚠️ **只在普通桌面上用 DXGI**：
                //    安全桌面（登录界面 / 锁屏）上 DXGI 桌面复制建不起来
                //    （DuplicateOutput 报 E_INVALIDARG），
                //    而且就算建起来了也只会给一张静止的画面（安全桌面没有 DWM 合成）。
                //    所以安全桌面上老老实实用 GDI。
                //
                // ⚠️ **要定期重试**：显示驱动刚起来的时候也可能建不起来，
                //    而且桌面状态会变（登录 → 桌面）→ 采集线程会重建 → 重新探测。
                // -----------------------------------------------------------------
                bool onSecure = Win32.IsSecureDesktop();
                if (onSecure)
                {
                    if (_dxgi != null)
                    {
                        try { _dxgi.Dispose(); } catch { }
                        _dxgi = null;
                        DxgiError = "安全桌面（登录界面）上用不了 DXGI，改用 GDI";
                    }
                }
                else if (_dxgi == null)
                {
                    bool doProbe = false;
                    int probeX = 0, probeY = 0, probeW = 0, probeH = 0, probeVer = 0;
                    lock (_lock)
                    {
                        probeVer = _paramVersion;
                        if (_dxgi == null &&
                            _dxgiSkippedVersion != probeVer &&
                            (DateTime.UtcNow - _lastDxgiProbe).TotalSeconds >= 2)
                        {
                            _lastDxgiProbe = DateTime.UtcNow;
                            probeX = X; probeY = Y; probeW = Width; probeH = Height;
                            doProbe = true;
                        }
                    }

                    if (doProbe)
                    {
                        try
                        {
                            var created = DxgiCapture.TryCreate(probeX, probeY, probeW, probeH);
                            _dxgi = created;
                            DxgiError = created != null ? "" : DxgiCapture.LastCreateError;
                            // 若当前目标跨多块显示器（任何单一输出都包不住），在参数未变前不再每 2 秒重复试探
                            if (created == null && DxgiError.Contains("跨屏", StringComparison.Ordinal))
                                _dxgiSkippedVersion = probeVer;
                            // ⚠️ 本机挂着虚拟显示器 → DXGI **整块不可用**（原生崩溃风险）。
                            //    这不是"再试一次也许能行"的情况 → 别每 2 秒重试一遍
                            //    （每次都要枚举显示器 + 建 DXGI 工厂，还刷两条日志）。
                            //    等参数变了（切屏/改分辨率）再重新判定。
                            if (created == null && DxgiError.Contains("虚拟显示器", StringComparison.Ordinal))
                            {
                                // 不重试了（原因会通过 DxgiError → LastTimings → 代理日志体现出来）
                                _dxgiSkippedVersion = probeVer;
                            }
                        }
                        catch (Exception ex)
                        {
                            _dxgi = null;
                            DxgiError = ex.Message;
                        }
                    }
                }

                // -----------------------------------------------------------------
                // DXGI 路径
                // -----------------------------------------------------------------
                if (_dxgi != null)
                {
                    // DXGI 自己就按屏幕刷新率限速（AcquireNextFrame 会等新画面），
                    // 所以只需要一个线程，多余的线程歇着。
                    if (index != 0) { Thread.Sleep(100); continue; }
                    CaptureDxgiFrame();
                    continue;
                }

                int version;
                int sx, sy, sw, sh, ow, oh;
                lock (_lock)
                {
                    version = _paramVersion;
                    sx = X; sy = Y; sw = Width; sh = Height; ow = OutWidth; oh = OutHeight;
                }

                // 参数变了 → 重建位图（同时刷新屏幕 DC）
                if (version != seenVersion || dib == IntPtr.Zero || dibW != sw || dibH != sh)
                {
                    if (dib != IntPtr.Zero) { Win32.DeleteObject(dib); Win32.DeleteDC(memDC); }
                    dib = IntPtr.Zero;
                    memDC = IntPtr.Zero;
                    if (cachedDC != IntPtr.Zero) { try { Win32.ReleaseDC(IntPtr.Zero, cachedDC); } catch { } cachedDC = IntPtr.Zero; }

                    IntPtr dcSetup = Win32.GetDC(IntPtr.Zero);
                    memDC = Win32.CreateCompatibleDC(dcSetup);
                    var info = new Win32.BITMAPINFO
                    {
                        biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                        biWidth = sw,
                        biHeight = -sh,     // 负数 = 自上而下
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0,
                    };
                    dib = Win32.CreateDIBSection(dcSetup, ref info, Win32.DIB_RGB_COLORS,
                                                out dibBits, IntPtr.Zero, 0);
                    Win32.SelectObject(memDC, dib);
                    Win32.ReleaseDC(IntPtr.Zero, dcSetup);

                    dibW = sw; dibH = sh;
                    seenVersion = version;
                }


                // 屏幕 DC **缓存起来**（每帧 GetDC(NULL) + ReleaseDC 很贵，
                // 实测能吃掉一帧好几十毫秒）。
                // 桌面变了会导致 DC 失效 → BitBlt 失败时重新获取。
                if (cachedDC == IntPtr.Zero)
                {
                    cachedDC = Win32.GetDC(IntPtr.Zero);
                    if (cachedDC == IntPtr.Zero)
                    {
                        LastError = "GetDC(NULL) 返回 0";
                        Thread.Sleep(200);
                        continue;
                    }
                }

                // -----------------------------------------------------------------
                // 背压：**别去采没人要的帧**
                //
                // 采集线程是独立跑满目标帧率的（2 个线程 → 最高 2×TargetFps），
                // 而发送端 40 ms 才取一帧 —— 中间产出的帧**全被丢掉**
                // （TryTakeFrame 只取最新的一帧，更旧的直接作废）。
                //
                // 以前这些被丢的帧，BitBlt + BGRA→NV12 + 锐化**全白做了**
                // （2880×1792 一帧是 80 ms 级的活）—— 实测白白吃掉 2 个核。
                //
                // 现在：已交付但还没被取走的帧 ≥ 2 就**等**（Monitor.Wait，
                // 消费端取走帧时会 Pulse 唤醒），采集速率自动跟着消费速率走：
                // 消费端慢 → 采集线程歇着 → 不烧 CPU；消费端快 → 立刻满速。
                // -----------------------------------------------------------------
                lock (_lock)
                {
                    if (_completed.Count >= 2)
                    {
                        // Monitor.Wait 会**释放**锁 → 消费端照样能进来取帧。
                        // 超时兜底，防止消费端异常时采集线程永远睡死。
                        Monitor.Wait(_lock, 50);
                        continue;
                    }
                }

                var sw2 = Stopwatch.StartNew();
                var cycle = System.Diagnostics.Stopwatch.StartNew();
                // 普通 DWM 桌面用 SRCCOPY（不加 CAPTUREBLT，避免虚拟副屏/硬件加速窗口出现黑块与闪烁）；
                // 仅安全桌面（无 DWM）保留 CAPTUREBLT。
                int gdiRop = startedOnSecure ? (Win32.SRCCOPY | Win32.CAPTUREBLT) : Win32.SRCCOPY;
                bool ok = Win32.BitBlt(memDC, 0, 0, sw, sh, cachedDC, sx, sy, gdiRop);
                LastBitBltMs = sw2.Elapsed.TotalMilliseconds;

                if (!ok)
                {
                    // DC 可能失效了（桌面切换）→ 重新获取再来一次
                    LastError = $"BitBlt 失败 err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}";
                    try { Win32.ReleaseDC(IntPtr.Zero, cachedDC); } catch { }
                    cachedDC = IntPtr.Zero;
                    Thread.Sleep(100);
                    continue;
                }

                LastError = "";

                // 要存帧？把这一帧留一份副本（平时不留 —— 每帧拷 8 MB 太贵）
                if (_snapshotRequested)
                {
                    _snapshotRequested = false;
                    int snapSize = sw * sh * 4;
                    var snap = new byte[snapSize];
                    var snapInfo = new Win32.BITMAPINFO
                    {
                        biSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFO>(),
                        biWidth = sw,
                        biHeight = -sh,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0,
                    };
                    if (Win32.GetDIBits(memDC, dib, 0, (uint)sh, snap, ref snapInfo, Win32.DIB_RGB_COLORS) > 0)
                    {
                        _snapshot = snap;
                        _lastBgraW = sw;
                        _lastBgraH = sh;
                        _lastFrameSize = snapSize;
                    }
                }

                var frame = new Frame
                {
                    Bgra = Array.Empty<byte>(),
                    SrcW = sw,
                    SrcH = sh,
                    OutW = ow,
                    OutH = oh,
                    Sharpen = Sharpen,
                    Seq = System.Threading.Interlocked.Increment(ref _seqCounter),
                };

                // ----------------------------------------------------------------
                // 颜色转换 + 锐化**就在本线程做**（不另开转换线程）
                // ----------------------------------------------------------------
                //
                // 为什么不在别的线程做：转换要读 8 MB 的 BGRA。
                // 跨线程做 → 数据要从另一个核的缓存里拉过来（还要走队列），
                // 实测转换耗时从 11 ms 涨到 **36 ms**（被两个采集线程挤爆了）。
                // 就在本线程做 → 数据还在自己的缓存里，快得多。
                //
                // 并行度靠**多个采集线程错开时间**来提供（每个线程都是
                // BitBlt + 转换 + 锐化 的完整循环）。
                var swc = Stopwatch.StartNew();

                int needNv12 = ow * oh * 3 / 2;
                if (!_nv12Pool.TryTake(out byte[]? nv12)) nv12 = new byte[needNv12];
                else if (nv12.Length < needNv12) nv12 = new byte[needNv12];

                if (ow == sw)
                {
                    // 常见路径：宽度没变（只是高度差几行的 16 对齐裁剪）→
                    // **直接从 DIB 的像素内存转**，连 GetDIBits 的 8 MB 拷贝都省了。
                    ScreenCapture.BgraToNv12(dibBits, nv12, ow, oh, sw * 4);
                }
                else
                {
                    // 需要缩放 → 直接从 DIB 内存融合多线程缩放转 NV12，省掉 GetDIBits + ScaleBgraBox 两遍拷贝
                    ScreenCapture.ScaleAndBgraToNv12(dibBits, sw * 4, 0, 0, sw, sh, nv12, ow, oh);
                }

                if (Sharpen > 0)
                    ScreenCapture.SharpenLuma(nv12, ow, oh, Sharpen);

                CursorOverlay.DrawOnNv12(nv12, ow, oh, sx, sy, sw, sh);

                LastConvertMs = swc.Elapsed.TotalMilliseconds;


                frame.Nv12 = nv12;

                // 多个采集线程可能乱序完成 → 按序号排好，交付时按序取
                lock (_lock)
                {
                    _completed[frame.Seq] = frame;
                    while (_completed.Count > 4)
                    {
                        // 太多了（消费端跟不上）→ 丢最旧的
                        var oldest = _completed.Keys.First();
                        if (_completed.TryGetValue(oldest, out var drop))
                        {
                            if (drop.Nv12 is not null) _nv12Pool.Add(drop.Nv12);
                            _completed.Remove(oldest);
                        }
                    }
                    Monitor.PulseAll(_lock);
                }

                // 按目标帧率精确限速（每个线程负责 1/N）
                double gdiTargetMs = (1000.0 * ThreadCount / Math.Max(1, TargetFps)) * 0.92;
                WaitRemainder(cycle, gdiTargetMs);
            }
        }
        catch (Exception ex)
        {
            LastError = "采集线程异常: " + ex.Message;
        }
        finally
        {
            if (dib != IntPtr.Zero) { try { Win32.DeleteObject(dib); } catch { } }
            if (memDC != IntPtr.Zero) { try { Win32.DeleteDC(memDC); } catch { } }
            if (cachedDC != IntPtr.Zero) { try { Win32.ReleaseDC(IntPtr.Zero, cachedDC); } catch { } }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _stop = true;
            Monitor.PulseAll(_lock);
        }
        try { _captured.CompleteAdding(); } catch { }
        try { _ready.CompleteAdding(); } catch { }

        // ⚠️ 线程 Join 必须**不设上限地等到真的退出**之前先给一个足够长的窗口：
        //    BitBlt 一帧就要 34 ms，DXGI 的 AcquireNextFrame 最长等 60 ms，
        //    转换线程一次要 11 ms —— 500 ms 里它们能自己看到 _stop 退出。
        //    但**不能只 Join 完就返回**：线程如果还在跑，下面把 _dxgi / 位图释放掉，
        //    它就会拿已释放的指针去 CopyRegion / BitBlt → 访问违例（整进程崩）。
        //    所以这里先等，等不到就把句柄留下来（宁可泄漏一次，也不崩）。
        bool allStopped = true;
        foreach (var t in _threads) { try { if (!t.Join(2000)) allStopped = false; } catch { } }
        _threads.Clear();
        foreach (var t in _converters) { try { if (!t.Join(2000)) allStopped = false; } catch { } }
        _converters.Clear();

        // 还没被消费的帧（含 _completed 里排队的）全部还回池子，
        // 否则这些 3 MB 的 NV12 数组要等 GC 才回收（LOH）。
        lock (_lock)
        {
            if (_pendingNv12Return is not null)
            {
                _nv12Pool.Add(_pendingNv12Return);
                _pendingNv12Return = null;
            }
            foreach (var f in _completed.Values)
            {
                if (f.Nv12 is not null) _nv12Pool.Add(f.Nv12);
            }
            _completed.Clear();
        }

        if (!allStopped)
        {
            // 线程还活着 → 绝不能释放它正在用的原生资源。
            // 采集线程是后台线程，进程退出时会被强杀；泄漏比崩溃好。
            LastError = "释放采集引擎超时：有采集线程没在 2 秒内退出，DXGI/GDI 资源暂不释放";
            return;
        }

        var dxgi = _dxgi;
        _dxgi = null;
        try { dxgi?.Dispose(); } catch { }

        var gdi = _dxgiGdi;
        _dxgiGdi = null;
        try { gdi?.Dispose(); } catch { }
    }

    /// <summary>已经释放过（防止 TryTakeFrame 里的 EnsureStarted 把线程又拉起来）。</summary>
    private bool _disposed;
}
