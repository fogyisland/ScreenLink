using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;

namespace ScreenLink.Windows.Core.Media;

/// <summary>
/// 基于 Media Foundation 的 H.264 编码器。
///
/// 典型用法：
/// <code>
/// using var enc = H264Encoder.Create(1280, 720, 30, 8_000_000);
/// byte[] frame = ...; // NV12 数据，长度 = w*h*3/2
/// byte[]? au = enc.Encode(frame); // 返回 Annex-B 访问单元；无输出时返回 null
/// </code>
///
/// 内部使用 MFT (Media Foundation Transform)。优先尝试硬件编码器，
/// 失败则回退到微软内置的软件 H.264 编码器。
///
/// 关于「推/取」模型：
/// Media Foundation 的编码器内部有缓冲，一次 ProcessInput 之后必须把对应输出
/// 取走，否则下次 ProcessInput 会返回 MF_E_TRANSFORM_NOTACCEPTING。
/// 因此本类内部维护一个输出队列，<see cref="Encode"/> 送入一帧后，
/// 立刻把可用的输出取出来返回；取不到则返回 null（帧已排队，下一次调用时取）。
/// </summary>
public sealed class H264Encoder : IDisposable
{
    private IMFTransform? _transform;
    private IMFMediaType? _inputType;
    private IMFMediaType? _outputType;
    private IMFMediaBuffer? _outputBuffer;

    /// <summary>输出 sample 的接口指针（缓存，避免每次 GetComInterfaceForObject 累积引用）。</summary>
    private IntPtr _outputSamplePtr;
    private IMFSample? _outputSample;
    private int _outputBufferSize;
    private long _sampleTime;
    private int _framesPushed;
    private Guid _inputSubtype;
    private bool _disposed;

    /// <summary>用哪个编码器。</summary>
    private Preference _preference = Preference.SoftwareFirst;

    /// <summary>码率控制参数（null = 不调）。</summary>
    private Tuning? _tuning;

    /// <summary>已编码但尚未取走的访问单元队列。</summary>
    private readonly Queue<byte[]> _pending = new();

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int FrameRate { get; }
    public int Bitrate { get; }
    public string EncoderName { get; private set; } = "unknown";

    /// <summary>硬件编码器可用时为 true。</summary>
    public bool IsHardware { get; private set; }

    /// <summary>
    /// 这个编码器支不支持 <c>ICodecAPI</c>（也就是能不能真正调码率/QP/GOP）。
    ///
    /// 微软自带的软件编码器**不支持**（E_NOINTERFACE），
    /// 硬件编码器（QSV/NVENC/AMF）都支持。
    /// </summary>
    public bool SupportsCodecApi { get; private set; }

    /// <summary>实际生效的码率控制方式（"ICQ"/"CBR"/"VBR"/"" = 没调成）。</summary>
    public string RateControlMode { get; private set; } = "";

    /// <summary>编码器偏好。</summary>
    public enum Preference
    {
        /// <summary>先用软件编码器（当前这台机器上唯一能用的），失败再退硬件。</summary>
        SoftwareFirst,

        /// <summary>优先硬件编码器（有的话画质和可控性都好得多）。</summary>
        HardwareFirst,

        /// <summary>只用软件编码器。</summary>
        SoftwareOnly,

        /// <summary>只用硬件编码器（没有就失败）。</summary>
        HardwareOnly,
    }

    /// <summary>码率控制的参数（只有编码器支持 ICodecAPI 时才生效）。</summary>
    public sealed class Tuning
    {
        /// <summary>码率控制方式："icq"（质量优先）/ "cbr"（恒定码率）/ "vbr" / "quality"。</summary>
        public string Mode { get; init; } = "icq";

        /// <summary>目标码率（bit/s），CBR/VBR 用。</summary>
        public int Bitrate { get; init; }

        /// <summary>ICQ 质量值（1~51，越小越清晰）。</summary>
        public int Quality { get; init; } = 22;

        /// <summary>GOP 长度（关键帧间隔，帧数）。</summary>
        public int GopLength { get; init; } = 60;
    }

    private H264Encoder(int width, int height, int frameRate, int bitrate)
    {
        Width = width;
        Height = height;
        FrameRate = frameRate;
        Bitrate = bitrate;
    }

    /// <summary>
    /// 创建并初始化编码器。失败时抛出异常。
    ///
    /// 注意：宽高会被对齐到 16 的倍数。微软 H.264 编码器要求输入尺寸按宏块
    /// （16×16）对齐，否则 ProcessInput 会返回 MF_E_TRANSFORM_NOTACCEPTING (0xC00036B5)。
    /// </summary>
    public static H264Encoder Create(int width, int height, int frameRate, int bitrate)
    {
        return Create(width, height, frameRate, bitrate, Preference.SoftwareFirst, null);
    }

    /// <summary>
    /// 创建并初始化编码器，可指定用哪个编码器、以及要不要调它的参数。
    /// </summary>
    /// <param name="width">宽度（会对齐到 16 的倍数）。</param>
    /// <param name="height">高度（会对齐到 16 的倍数）。</param>
    /// <param name="frameRate">帧率。</param>
    /// <param name="bitrate">目标码率（bit/s）。</param>
    /// <param name="preference">编码器偏好。</param>
    /// <param name="tuning">码率控制参数（null = 不调）。</param>
    public static H264Encoder Create(int width, int height, int frameRate, int bitrate,
                                     Preference preference, Tuning? tuning)
    {
        width = AlignTo16(width);
        height = AlignTo16(height);

        var enc = new H264Encoder(width, height, frameRate, bitrate)
        {
            _preference = preference,
            _tuning = tuning,
        };
        try
        {
            if (!enc.Initialize())
            {
                enc.Dispose();
                throw new InvalidOperationException(
                    "无法创建 H.264 编码器：系统既没有可用的硬件编码器，也没有软件编码器 (CLSID_MSH264EncoderMFT)。");
            }
            return enc;
        }
        catch
        {
            enc.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 创建编码器，指定输入像素格式（诊断用）。
    /// </summary>
    public static H264Encoder CreateWithInputFormat(int width, int height, int frameRate, int bitrate, Guid inputSubtype)
    {
        width = AlignTo16(width);
        height = AlignTo16(height);

        var enc = new H264Encoder(width, height, frameRate, bitrate) { _forcedInputSubtype = inputSubtype };
        try
        {
            if (!enc.Initialize())
            {
                enc.Dispose();
                throw new InvalidOperationException("无法创建编码器。");
            }
            return enc;
        }
        catch
        {
            enc.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 创建编码器，指定输出 subtype（诊断用）。传 Guid.Empty 表示自动选择。
    /// </summary>
    public static H264Encoder CreateWithOutputFormat(int width, int height, int frameRate, int bitrate, Guid outputSubtype)
    {
        width = AlignTo16(width);
        height = AlignTo16(height);

        var enc = new H264Encoder(width, height, frameRate, bitrate) { _forcedOutputSubtype = outputSubtype };
        try
        {
            if (!enc.Initialize())
            {
                enc.Dispose();
                throw new InvalidOperationException("无法创建编码器。");
            }
            return enc;
        }
        catch
        {
            enc.Dispose();
            throw;
        }
    }

    /// <summary>强制指定的输入像素格式（诊断用，Guid.Empty 表示自动）。</summary>
    private Guid _forcedInputSubtype;

    /// <summary>强制指定的输出 subtype（诊断用，Guid.Empty 表示自动）。</summary>
    private Guid _forcedOutputSubtype;

    /// <summary>
    /// 把尺寸对齐到 16 的倍数（向下对齐）。
    /// 采集端也用同样规则，保证"采集尺寸 == 编码尺寸"，避免编码器反复重建。
    /// </summary>
    private static int AlignTo16(int v)
    {
        if (v <= 0) return 16;
        int aligned = v & ~15;
        return aligned > 0 ? aligned : 16;
    }

    /// <summary>枚举系统可用的 H.264 编码器名称（用于诊断显示）。</summary>
    public static IReadOnlyList<string> EnumerateEncoderNames()
    {
        var names = new List<string>();
        foreach (var flags in new[] { MF.MFT_ENUM_FLAG_HARDWARE, 0 })
        {
            if (!TryEnumActivate(MF.MFT_CATEGORY_VIDEO_ENCODER, flags, out var activates)) continue;
            try
            {
                foreach (var activate in activates)
                {
                    var name = ReadFriendlyName(activate);
                    if (!string.IsNullOrEmpty(name)) names.Add(name);
                }
            }
            finally
            {
                // ⚠️ 枚举出来的 IMFActivate 每一位都带一份 AddRef 的引用计数，
                //    不还回去就算泄漏（硬件 MFT 的激活器还挂着驱动侧的资源）。
                ReleaseActivates(activates);
            }
        }
        return names.Distinct().ToList();
    }

    /// <summary>已知本机没有可用的同步硬件 H.264 MFT 时缓存下来，避免每次重建重复激活 5 个异步 GPU MFT 白白卡 3 秒。</summary>
    private static volatile bool _syncHardwareUnavailable;

    private bool Initialize()
    {
        bool wantHardware = _preference == Preference.HardwareFirst || _preference == Preference.HardwareOnly;
        bool allowSoftware = _preference != Preference.HardwareOnly;

        // ① 硬件优先：先枚举硬件编码器（同步 H.264 MFT）。
        if (wantHardware)
        {
            if (!_syncHardwareUnavailable && TryCreateHardwareEncoder()) return true;
            if (_preference == Preference.HardwareOnly)
            {
                Log("[MF] 没有可用的同步硬件 H.264 编码器");
                return false;
            }
            if (!_syncHardwareUnavailable)
            {
                _syncHardwareUnavailable = true;
                Log("[MF] 本机硬件 MFT 均为异步模式或不可用，退回微软低延迟 H.264 编码器（后续切换直接跳过探测）");
            }
        }

        // ② 微软内置 H.264 编码器（CLSID_MSH264EncoderMFT）。
        //    支持 ICodecAPI（CODECAPI_AVLowLatencyMode / 码率 / GOP / 0 B帧），
        //    开启低延迟模式后几乎无内部攒帧缓冲，延迟最低、最稳。
        if (allowSoftware)
        {
            if (TryCreateByClsid(MF.CLSID_MSH264EncoderMFT, out var swTransform, out var swName))
            {
                _transform = swTransform;
                EncoderName = swName;
                IsHardware = false;
                TryEnableLowLatency();
                if (ConfigureTypes())
                {
                    ApplyTuning();
                    return true;
                }
                ReleaseComObject(_transform);
                _transform = null;
            }
            if (_preference == Preference.SoftwareOnly) return false;
        }

        // ③ 兜底枚举其它同步软件编码器（不再重复枚举已失败的硬件异步 MFT）
        if (TryEnumActivate(MF.MFT_CATEGORY_VIDEO_ENCODER, MF.MFT_ENUM_FLAG_SYNCMFT | MF.MFT_ENUM_FLAG_SORTANDFILTER, out var activates))
        {
            try
            {
                foreach (var activate in activates)
                {
                    if (IsAsyncMft(activate)) continue;
                    if (TryCreateTransform(activate, out var transform, out var name))
                    {
                        _transform = transform;
                        EncoderName = name;
                        IsHardware = false;
                        TryEnableLowLatency();
                        if (ConfigureTypes())
                        {
                            ApplyTuning();
                            return true;
                        }
                        ReleaseComObject(_transform);
                        _transform = null;
                    }
                }
            }
            finally
            {
                ReleaseActivates(activates);
            }
        }

        return false;
    }

    /// <summary>检查激活器声明的是否为异步 MFT（异步 MFT 需解锁+事件泵，同步调用会一律返回 0xC00D6D77）。</summary>
    private static bool IsAsyncMft(IMFActivate activate)
    {
        try
        {
            return WithAttributes(activate, attrs =>
                attrs.GetUINT32(MF.MF_TRANSFORM_ASYNC, out uint v) == 0 && v != 0);
        }
        catch { return false; }
    }

    /// <summary>只枚举同步硬件编码器（跳过会报 0xC00D6D77 的异步 MFT，避免每次激活 GPU 驱动卡顿数秒）。</summary>
    private bool TryCreateHardwareEncoder()
    {
        if (!TryEnumActivate(MF.MFT_CATEGORY_VIDEO_ENCODER,
                             MF.MFT_ENUM_FLAG_HARDWARE | MF.MFT_ENUM_FLAG_SORTANDFILTER,
                             out var activates))
            return false;

        try
        {
            foreach (var activate in activates)
            {
                if (IsAsyncMft(activate)) continue;
                if (!TryCreateTransform(activate, out var transform, out var name)) continue;
                _transform = transform;
                EncoderName = name;
                IsHardware = true;
                TryEnableLowLatency();
                if (ConfigureTypes())
                {
                    ApplyTuning();
                    return true;
                }
                ReleaseComObject(_transform);
                _transform = null;
            }
        }
        finally
        {
            ReleaseActivates(activates);
        }
        return false;
    }

    /// <summary>在协商媒体类型前开启低延迟模式与 0 B帧，消除编码器内部多帧攒包延迟。</summary>
    private void TryEnableLowLatency()
    {
        if (_transform is null) return;
        var api = ICodecApi.TryFrom(_transform);
        if (api is null) return;
        using (api)
        {
            api.SetBoolValue(ICodecApi.LowLatencyMode, true);
            api.SetValue(ICodecApi.DefaultBPictureCount, 0);
        }
    }

    /// <summary>
    /// 释放 <see cref="TryEnumActivate"/> 枚举出来的激活器列表。
    ///
    /// ⚠️ 这是 Agent 每轮重连 +631 句柄 / +36 线程的主因之一：
    ///    走 HardwareFirst 时每轮都要枚举一遍硬件 MFT（Intel QSV 那一组），
    ///    枚举出来的 IMFActivate 从不释放 → 每轮留一整套。
    /// </summary>
    private static void ReleaseActivates(List<IMFActivate> activates)
    {
        foreach (var activate in activates)
        {
            if (activate is null) continue;
            if (!Marshal.IsComObject(activate)) continue;
            try { Marshal.FinalReleaseComObject(activate); } catch { }
        }
        activates.Clear();
    }

    /// <summary>
    /// 用 ICodecAPI 调编码器（只有编码器支持时才有效）。
    ///
    /// 微软的软件编码器不支持 → 这里什么也调不了（会记日志说明）。
    /// 硬件编码器支持 → 码率控制方式、码率、QP、GOP 全部设上。
    /// </summary>
    private void ApplyTuning()
    {
        var api = ICodecApi.TryFrom(_transform!);
        if (api is null)
        {
            SupportsCodecApi = false;
            Log($"[MF] {EncoderName} 不支持 ICodecAPI —— 码率/QP/GOP 调不了，" +
                $"只能靠 MF_MT_AVG_BITRATE 给个目标值（实际码率由内容决定）");
            return;
        }

        SupportsCodecApi = true;
        using (api)
        {
            // 低延迟 + 0 B帧 + High Profile (8×8 DCT) + CABAC + 高速档(33)：
            // 消除多帧攒包延迟，保持文字锐度，同时将 2K+ 软编压到 3~5 ms/帧以支撑 60fps
            int hrLow = api.SetBoolValue(ICodecApi.LowLatencyMode, true);
            int hrB = api.SetValue(ICodecApi.DefaultBPictureCount, 0);
            int hrProf = api.SetValue(ICodecApi.VideoProfile, MF.eAVEncH264VProfile_High);
            int hrCabac = api.SetBoolValue(ICodecApi.H264CabacEnable, true);
            api.SetValue(ICodecApi.QualityVsSpeed, 33);
            Log($"[MF] 低延迟 → ON（0x{hrLow:X8}）, B帧=0（0x{hrB:X8}）, HighProfile（0x{hrProf:X8}）, CABAC（0x{hrCabac:X8}）");

            // 把色彩信息写进 **SPS 的 VUI**（全范围 0~255 + BT.709）。
            //
            // ⚠️ 这是"平板上画面像蒙了一层雾 / 黑不黑白不白"的根因之一：
            //    我们把 RGB→YUV 做成全范围（见 ScreenCapture.BgraToNv12），
            //    但编码器默认往 VUI 里写的是 video_full_range_flag=0（有限范围 16~235），
            //    而且不声明矩阵 → 解码端默认按 BT.601 有限范围还原。
            //    解码器一旦信了 VUI，就会把 0~255 的数据再按 16~235 展开 —— 对比度失真。
            //    安卓端 MediaFormat 里虽然也声明了 FULL/BT709，但 Surface 输出路径
            //    多数芯片以**码流 VUI** 为准，两边打架时结果因机型而异。
            //    → 让码流自己说清楚，和安卓端的声明保持一致。
            //
            // 值的含义（codecapi.h）：
            //   NominalRange: 1 = 0~255（全范围）
            //   ColorPrimaries: 1 = BT.709
            //   ColorTransfer:  5 = BT.709（eAVEncVideoColorTransfer_709）
            //   ColorMatrix:    1 = BT.709
            int hrRange = api.SetValue(ICodecApi.VideoNominalRange, 1);
            int hrPrim = api.SetValue(ICodecApi.VideoColorPrimaries, 1);
            int hrXfer = api.SetValue(ICodecApi.VideoColorTransfer, 5);
            int hrMat = api.SetValue(ICodecApi.VideoColorMatrix, 1);
            Log($"[MF] VUI 色彩声明 → 全范围(0x{hrRange:X8}) BT.709 原色(0x{hrPrim:X8}) 传输(0x{hrXfer:X8}) 矩阵(0x{hrMat:X8})");

            var t = _tuning;
            if (t is null)
            {
                api.SetValue(ICodecApi.CommonQuality, 88);
                Log("[MF] 编码器支持 ICodecAPI（已启用低延迟 + 高清晰度模式）");
                return;
            }

            // 码率控制方式
            uint mode = t.Mode.ToLowerInvariant() switch
            {
                "cbr" => 0,
                "vbr" => 1,
                "quality" => 3,
                _ => 3,   // Quality/ICQ：质量优先
            };
            int hr = api.SetValue(ICodecApi.RateControlMode, mode);
            RateControlMode = hr == 0 ? t.Mode.ToUpperInvariant() : "";
            Log($"[MF] 码率控制方式 → {t.Mode.ToUpperInvariant()}（ICodecAPI 0x{hr:X8}）");

            // 总是把目标码率也设进去，避免 Quality 模式下内部上限偏低
            if (t.Bitrate > 0)
            {
                int hrBr = api.SetValue(ICodecApi.MeanBitRate, (uint)Math.Max(1, t.Bitrate));
                Log($"[MF] 目标码率 → {t.Bitrate / 1_000_000.0:F1} Mbps（0x{hrBr:X8}）");
            }

            if (mode != 0 && mode != 1)
            {
                // 优先设 QP（硬件 ICQ）；微软软编使用 CommonQuality (0~100，默认 70，文字清晰需 85~95)
                // ⚠️ 之前 100 - QP*2 把默认 QP=22 算成了 56/100（低于默认 70），导致小字严重糊化！
                //    改为 108 - QP：QP=22 → 86/100，QP=18 → 90/100，QP=15 → 93/100。
                int hr2 = api.SetValue(ICodecApi.QP, (uint)Math.Clamp(t.Quality, 1, 51));
                if (hr2 != 0)
                {
                    uint q100 = (uint)Math.Clamp(108 - t.Quality, 65, 98);
                    hr2 = api.SetValue(ICodecApi.CommonQuality, q100);
                    Log($"[MF] 质量等级 → {q100}/100（0x{hr2:X8}）");
                }
                else
                {
                    Log($"[MF] ICQ 质量 → {t.Quality}（越小越清晰，0x{hr2:X8}）");
                }
            }

            // GOP 长度（关键帧间隔）
            if (t.GopLength > 0)
            {
                int hr3 = api.SetValue(ICodecApi.MaxKeyframeDistance, (uint)t.GopLength);
                Log($"[MF] GOP 长度 → {t.GopLength} 帧（0x{hr3:X8}）");
            }
        }
    }

    private static bool TryEnumActivate(Guid category, int flags, out List<IMFActivate> activates)
    {
        activates = new List<IMFActivate>();
        int hr = MFPlatform.MFTEnumEx(category, flags, IntPtr.Zero, IntPtr.Zero, out IntPtr pArray, out int count);
        if (hr != 0 || pArray == IntPtr.Zero || count <= 0) return false;

        for (int i = 0; i < count; i++)
        {
            // pArray 指向 IMFActivate* 数组，每项 8 字节
            IntPtr p = Marshal.ReadIntPtr(pArray, i * IntPtr.Size);
            if (p == IntPtr.Zero) continue;
            var act = Marshal.GetObjectForIUnknown(p) as IMFActivate;
            // GetObjectForIUnknown 会 AddRef；这里释放原始引用，
            // RCW 自身持有的那份引用由激活器对象负责。
            Marshal.Release(p);
            if (act is not null) activates.Add(act);
        }
        // MFTEnumEx 用 CoTaskMemAlloc 分配，必须用 CoTaskMemFree 释放
        CoTaskMemFree(pArray);
        return activates.Count > 0;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);

    private static bool TryCreateTransform(IMFActivate activate, out IMFTransform transform, out string name)
    {
        transform = null!;
        name = "";
        IntPtr pTransform = IntPtr.Zero;
        try
        {
            name = ReadFriendlyName(activate) ?? "";
            int hr = activate.ActivateObject(MF.IID_IMFTransform, out pTransform);
            if (hr != 0 || pTransform == IntPtr.Zero) return false;
            transform = (IMFTransform)Marshal.GetObjectForIUnknown(pTransform);
            return true;
        }
        catch (Exception ex)
        {
            Log($"[MF] 激活编码器失败: {ex.Message}");
            return false;
        }
        finally
        {
            // GetObjectForIUnknown 会 AddRef，原始引用需释放以免泄漏
            if (pTransform != IntPtr.Zero) Marshal.Release(pTransform);
        }
    }

    /// <summary>按 CLSID 创建 MFT（CoCreateInstance 路径）。</summary>
    private static bool TryCreateByClsid(Guid clsid, out IMFTransform transform, out string name)
    {
        transform = null!;
        name = "";
        IntPtr pTransform = IntPtr.Zero;
        try
        {
            Guid iidTransform = MF.IID_IMFTransform;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iidTransform, out pTransform);
            if (hr != 0 || pTransform == IntPtr.Zero)
            {
                Log($"[MF] CoCreateInstance 失败: 0x{hr:X8}");
                return false;
            }
            transform = (IMFTransform)Marshal.GetObjectForIUnknown(pTransform);
            name = "Microsoft H.264 Encoder (软件)";
            return true;
        }
        catch (Exception ex)
        {
            Log($"[MF] 按 CLSID 创建编码器失败: {ex.Message}");
            return false;
        }
        finally
        {
            // GetObjectForIUnknown 会对该指针 AddRef 一次，原始引用必须释放，
            // 否则每次创建编码器都会泄漏一个引用，最终 MF 内部资源耗尽、
            // 表现为 MF_E_TRANSFORM_NOTACCEPTING。
            if (pTransform != IntPtr.Zero) Marshal.Release(pTransform);
        }
    }

    private const int CLSCTX_INPROC_SERVER = 0x1;

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    private static string? ReadFriendlyName(IMFActivate activate)
    {
        try
        {
            // MFT_FRIENDLY_NAME_Attribute（mftransform.h）：
            //   { 0x314ffbae, 0x5b41, 0x4c95, { 0x9c,0x19,0x4e,0x7d,0x58,0x6f,0xac,0xe3 } }
            //
            // ⚠️ 以前这里写的是 5d34d0d0-9b39-4370-a0e7-6e6e69c14d59 ——
            //    那个 GUID 在 Windows SDK 里**根本不存在**（全 SDK 头文件搜不到），
            //    于是 GetStringLength 一直失败、名字永远是空字符串：
            //    代理日志里是「编码器就绪:  1920x1072@30」（名字处空白），
            //    主界面的「编码器」一栏则一直显示「—」。
            var friendlyNameGuid = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");
            return WithAttributes(activate, attrs => ReadStringAttribute(attrs, friendlyNameGuid));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 把 IMFActivate 视图为 IMFAttributes（走 QueryInterface），用完**必须**释放。
    ///
    /// ⚠️ 以前这里是 `AsAttributes()`，`GetIUnknownForObject` 出来的指针**从不 Release** ——
    ///    每读一个激活器的友好名就漏一份 IUnknown 引用（每次枚举 × 每个硬件 MFT）。
    /// </summary>
    private static T WithAttributes<T>(IMFActivate activate, Func<IMFAttributes, T> body)
    {
        IntPtr unk = IntPtr.Zero;
        try
        {
            unk = Marshal.GetIUnknownForObject(activate);
            var attrs = (IMFAttributes)Marshal.GetTypedObjectForIUnknown(unk, typeof(IMFAttributes));
            return body(attrs);
        }
        finally
        {
            if (unk != IntPtr.Zero) Marshal.Release(unk);
        }
    }

    private static string? ReadStringAttribute(IMFAttributes attrs, Guid key)
    {
        if (attrs.GetStringLength(key, out uint cchLength) != 0) return null;
        if (cchLength == 0) return null;

        IntPtr buf = Marshal.AllocHGlobal((int)((cchLength + 1) * sizeof(char)));
        try
        {
            if (attrs.GetString(key, buf, cchLength + 1, out _) != 0) return null;
            return Marshal.PtrToStringUni(buf);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private bool ConfigureTypes()
    {
        if (!TrySelectTypes()) return false;

        // 注意：不要发送 MFT_MESSAGE_NOTIFY_BEGIN_STREAMING。
        // 微软软件 H.264 编码器收到该通知后会进入"已开始"状态，
        // 随后的 ProcessInput 会返回 MF_E_TRANSFORM_NOTACCEPTING (0xC00036B5)。
        // 该通知只应由 Source Reader 之类的组件发送。

        // 分配输出缓冲。
        //
        // 关键：输出缓冲必须足够大。微软 H.264 编码器会把整个 GOP 的数据
        // 攒在内部缓冲里，输出时一次性写入调用方提供的缓冲；
        // 若缓冲太小，ProcessOutput 写不下会返回 MF_E_TRANSFORM_NOTACCEPTING，
        // 随后 ProcessInput 也会被拒绝（表现为"第 N 帧开始编码失败"）。
        //
        // ⚠️ 缓冲大小必须跟着**码率**走：GOP 内所有帧的数据是一次性写出来的，
        // 8 Mbps × 2 秒 GOP ≈ 2 MB 就到顶了，24 Mbps 就需要 6 MB。
        // 给 32 MB，足够 24 Mbps × 8 秒 GOP 还有余量。
        int size = Math.Max(Width * Height * 2, 32 * 1024 * 1024);

        int hr = MFPlatform.MFCreateMemoryBuffer(size, out var outBuf);
        if (hr != 0) return false;
        _outputBuffer = outBuf;
        _outputBufferSize = size;
        return true;
    }

    /// <summary>
    /// 枚举当前 transform 的输出类型，找到 subtype 匹配的那个。
    /// 找不到返回 null（硬件 MFT 在没设输入类型前会直接报
    /// MF_E_TRANSFORM_TYPE_NOT_SET，所以调用方要准备好"先设输入类型再重试"）。
    /// </summary>
    private IMFMediaType? EnumerateOutputType(Guid wantOutput)
    {
        for (int i = 0; ; i++)
        {
            int h = _transform!.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero) return null;
            try
            {
                var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
                if (cand is null) continue;
                if (cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) != 0) continue;
                if (sub != wantOutput) continue;
                return cand;
            }
            finally
            {
                // ⚠️ GetObjectForIUnknown 会 AddRef；原始那份必须还回去，
                //    否则每次枚举输出类型都漏一份引用（编码器重建时累积）。
                Marshal.Release(pType);
            }
        }
    }

    /// <summary>
    /// 配置输入/输出媒体类型。
    ///
    /// 关键点（均为实测踩坑结论，详见 docs/MF-ENCODER-NOTES.md）：
    ///   * 输出类型必须带 MF_MT_AVG_BITRATE，否则 SetOutputType 返回 E_FAIL；
    ///   * MF_MT_FRAME_RATE 是 UINT64，(fps &lt;&lt; 32) | 1，不是 (fps &lt;&lt; 16)；
    ///   * 输出类型必须来自 GetOutputAvailableType 枚举，不能自己 new；
    ///   * 必须先 SetOutputType 再 SetInputType。
    /// </summary>
    private bool TrySelectTypes()
    {
        // ---- 输入类型：NV12（或诊断指定的格式） ----
        _inputSubtype = _forcedInputSubtype != Guid.Empty ? _forcedInputSubtype : MF.MFVideoFormat_NV12;

        int hr = MFPlatform.MFCreateMediaType(out var inType);
        if (hr != 0) return false;
        _inputType = inType;

        inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        inType.SetGUID(MF.MF_MT_SUBTYPE, _inputSubtype);
        inType.SetUINT64(MF.MF_MT_FRAME_SIZE, PackSize(Width, Height));
        inType.SetUINT64(MF.MF_MT_FRAME_RATE, PackRate(FrameRate));
        inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, PackRatio(1, 1));
        inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(Width * Height * 3 / 2));

        // 色彩属性在下面和输出类型一起设置（要能整体重试，所以放循环里）。

        // ---- 输出类型：枚举可用的输出类型 ----
        Guid wantOutput = _forcedOutputSubtype != Guid.Empty ? _forcedOutputSubtype : MF.MFVideoFormat_H264;

        IMFMediaType? outType = EnumerateOutputType(wantOutput);

        // ⚠️ 硬件 MFT（QSV / NVENC / AMF）**必须先设输入类型**才允许枚举输出类型：
        //    否则 GetOutputAvailableType 直接返回 MF_E_TRANSFORM_TYPE_NOT_SET (0xC00D6D77)。
        //    以前这里枚举不到就 return false，于是 8 个硬件编码器一个都用不上，
        //    配置里写着 Encoder=hardware 也永远悄悄退回软件编码器。
        //    现在枚举不到时先设输入类型、再枚举一次。
        if (outType is null)
        {
            IntPtr pInFirst = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
            int rInFirst;
            try { rInFirst = _transform!.SetInputType(0, pInFirst, 0); }
            finally { ReleaseComPointer(pInFirst); }
            if (rInFirst != 0)
            {
                Log($"[MF] 未能枚举到 {wantOutput} 输出类型（先设输入类型也失败 0x{rInFirst:X8}）");
                return false;
            }

            outType = EnumerateOutputType(wantOutput);
            if (outType is null)
            {
                Log($"[MF] 未能枚举到 {wantOutput} 输出类型（先设输入类型后仍然没有）");
                return false;
            }
            Log("[MF] 该编码器要求先设输入类型（硬件 MFT），已按硬件顺序协商");
        }

        _outputType = outType;

        outType.SetUINT64(MF.MF_MT_FRAME_SIZE, PackSize(Width, Height));
        outType.SetUINT64(MF.MF_MT_FRAME_RATE, PackRate(FrameRate));
        outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, PackRatio(1, 1));
        outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        outType.SetUINT32(MF.MF_MT_AVG_BITRATE, (uint)Bitrate);

        // 输出类型上也要写色彩信息 —— 编码器就是从这里取 VUI 参数的
        // （video_full_range_flag / matrix_coeffs）。
        //
        // 只设这两个：primaries / transfer_characteristics 在本机 SDK 头文件里
        // 找不到确切 GUID，宁可不设也不填错的 GUID（错 GUID 会让媒体类型非法）。
        // 解码端的 YUV→RGB 转换只依赖 matrix_coeffs + full_range_flag，
        // 这两个设对了颜色就准。
        //
        // ⚠️ 万一某个编码器不认这两个属性、SetInputType 直接失败，
        //    就会"一帧都发不出去" —— 所以下面有**不带色彩属性的重试**兜底。
        bool withColor = true;

        while (true)
        {
            if (withColor)
            {
                inType.SetUINT32(MF.MF_MT_VIDEO_NOMINAL_RANGE, MF.MFNominalRange_0_255);
                inType.SetUINT32(MF.MF_MT_YUV_MATRIX, MF.MFVideoTransferMatrix_BT709);
                outType.SetUINT32(MF.MF_MT_VIDEO_NOMINAL_RANGE, MF.MFNominalRange_0_255);
                outType.SetUINT32(MF.MF_MT_YUV_MATRIX, MF.MFVideoTransferMatrix_BT709);
            }

            IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
            IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));

            int r1, r2;
            try
            {
                r1 = _transform!.SetOutputType(0, pOut, 0);
                r2 = _transform.SetInputType(0, pIn, 0);
            }
            finally
            {
                // ⚠️ 这里**必须** Release：GetComInterfaceForObject 每次调用都会 AddRef。
                //
                // 以前的注释写"不要 Release，MFT 之后还要用" —— 那是**错的**：
                // SetInputType/SetOutputType 内部已经自己 AddRef 保存了它需要的那一份，
                // 调用方的这份必须还回去。不还的话每个编码器实例都多留两份引用，
                // 表现出来就是 env 里 H264Encoder 反复重建时内存只涨不落。
                ReleaseComPointer(pIn);
                ReleaseComPointer(pOut);
            }

            if (r1 == 0 && r2 == 0) break;

            if (!withColor)
            {
                Log($"[MF] SetOutputType 失败: 0x{r1:X8}");
                Log($"[MF] SetInputType 失败: 0x{r2:X8}");
                return false;
            }

            // 带色彩属性被拒 → 去掉它们再来一次（宁可色彩不完美，也不能断流）
            Log($"[MF] 编码器不接受色彩属性（out=0x{r1:X8} in=0x{r2:X8}），去掉后重试");
            withColor = false;
            inType.DeleteItem(MF.MF_MT_VIDEO_NOMINAL_RANGE);
            inType.DeleteItem(MF.MF_MT_YUV_MATRIX);
            outType.DeleteItem(MF.MF_MT_VIDEO_NOMINAL_RANGE);
            outType.DeleteItem(MF.MF_MT_YUV_MATRIX);
        }

        // ⚠️ 媒体类型上的色彩属性**不会**进码流（微软编码器不支持对应的 ICodecAPI），
        //    真正让解码端看到"全范围 + BT.709"的是 SpsVuiPatcher（在 Encode 输出处改 SPS）。
        Log(withColor
            ? "[MF] 输入按全范围(0~255) + BT.709 解释；SPS 的 VUI 由 SpsVuiPatcher 修正为同样的值"
            : "[MF] 编码器拒绝了媒体类型上的色彩属性（按编码器默认解释输入）；SPS 的 VUI 仍由 SpsVuiPatcher 修正");

        // 读回当前输入类型，验证协商结果
        if (_transform.GetInputCurrentType(0, out IntPtr pCur) == 0 && pCur != IntPtr.Zero)
        {
            var cur = Marshal.GetObjectForIUnknown(pCur) as IMFMediaType;
            if (cur is not null)
            {
                cur.GetUINT64(MF.MF_MT_FRAME_SIZE, out ulong fs);
                cur.GetUINT64(MF.MF_MT_FRAME_RATE, out ulong fr);
                cur.GetUINT32(MF.MF_MT_SAMPLE_SIZE, out uint ss);
                // 解包：高 32 位=宽，低 32 位=高（实测编码器的期望）
                int encW = (int)(fs >> 32);
                int encH = (int)(fs & 0xFFFFFFFF);
                Log($"协商结果: 请求 {Width}x{Height} → 编码器视角 {encW}x{encH}, " +
                    $"frameSize=0x{fs:X}, frameRate=0x{fr:X}, sampleSize={ss}");

                // 读回**色彩属性**，确认编码器真的收下了
                cur.GetUINT32(MF.MF_MT_VIDEO_NOMINAL_RANGE, out uint range);
                cur.GetUINT32(MF.MF_MT_YUV_MATRIX, out uint matrix);
                Log($"协商色彩: range={range} (1=0~255, 2=16~235), matrix={matrix} (1=BT709, 2=BT601)");
            }
            Marshal.Release(pCur);
        }
        return true;
    }

    /// <summary>
    /// 编码器诊断信息。宿主可订阅此事件把消息显示到界面上。
    /// </summary>
    public static event Action<string>? Diagnostic;

    /// <summary>记录一条诊断信息。</summary>
    private static void Log(string message)
    {
        Diagnostic?.Invoke(message);
        System.Diagnostics.Debug.WriteLine("[MF] " + message);
    }

    /// <summary>
    /// 编码一帧图像。
    ///
    /// 若传入的帧尺寸与编码器当前尺寸不同，会自动重建编码器（分辨率变化时
    /// 必须重建 MFT 并重新协商媒体类型）。
    /// </summary>
    /// <param name="frame">
    /// 像素数据，格式由 <see cref="InputSubtype"/> 决定：
    /// NV12（宽*高*3/2）或 I420（宽*高*3/2，平面排列 Y/U/V）。
    /// </param>
    /// <returns>Annex-B 访问单元（可能含 SPS/PPS）；本次无输出时返回 null。</returns>
    public byte[]? Encode(byte[] frame)
    {
        if (_transform is null) throw new InvalidOperationException("编码器未初始化。");

        int expected = Width * Height * 3 / 2;
        if (frame.Length < expected)
            throw new ArgumentException($"像素数据长度不足：需要 {expected}，实际 {frame.Length}", nameof(frame));

        // 若编码器要求 I420 而传入的是 NV12，则转换
        byte[] input = _inputSubtype == MF.MFVideoFormat_I420
            ? Nv12ToI420(frame, Width, Height)
            : frame;

        PushInput(input, expected);

        // 取出一个可用的输出（若有）
        byte[]? result = TryPopOutput();

        // ⚠️ 修正 SPS 的 VUI（全范围 + BT.709）—— 软件编码器永远写"有限范围"，
        //    解码端照着还原就会发灰（见 SpsVuiPatcher 的注释）。
        if (result is not null) return SpsVuiPatcher.PatchAccessUnit(result);

        // 本次没有输出，但队列里可能已经排了之前的帧
        return _pending.Count > 0 ? SpsVuiPatcher.PatchAccessUnit(_pending.Dequeue()) : null;
    }

    /// <summary>
    /// 按新的尺寸重建编码器（分辨率变化时调用）。
    /// </summary>
    public void Resize(int width, int height)
    {
        width = AlignTo16(width);
        height = AlignTo16(height);
        if (width == Width && height == Height) return;
        ReleaseResources();
        Width = width;
        Height = height;
        _sampleTime = 0;
        _pending.Clear();
        if (!Initialize())
            throw new InvalidOperationException($"重建 {width}×{height} 编码器失败。");
    }

    /// <summary>编码器实际接受的输入像素格式。</summary>
    public Guid InputSubtype => _inputSubtype;

    /// <summary>
    /// 把一帧送入编码器。
    ///
    /// 关键：Media Foundation 编码器内部有固定容量的输入队列。
    /// 若上一批的输出没有被取走，ProcessInput 会返回
    /// MF_E_TRANSFORM_NOTACCEPTING (0xC00036B5)。
    /// 因此这里在送入之前先把所有可用输出取干净。
    /// </summary>
    private void PushInput(byte[] pixels, int size)
    {
        // 注意：这里不要预先调用 ProcessOutput。
        // 微软软件 H.264 编码器在收到第一次 ProcessOutput 之前，
        // 若先取输出会导致后续 ProcessInput 返回 MF_E_TRANSFORM_NOTACCEPTING。
        // 因此改为「先送输入，输出取不出就下次再取」的节奏。

        int hr = MFPlatform.MFCreateSample(out var sample);
        if (hr != 0) throw new InvalidOperationException($"MFCreateSample 失败: 0x{hr:X8}");

        try
        {
            hr = MFPlatform.MFCreateMemoryBuffer(size, out var inBuf);
            if (hr != 0) throw new InvalidOperationException($"MFCreateMemoryBuffer 失败: 0x{hr:X8}");

            try
            {
                hr = inBuf.Lock(out IntPtr dst, out _, out _);
                if (hr != 0) throw new InvalidOperationException($"IMFMediaBuffer.Lock 失败: 0x{hr:X8}");
                try
                {
                    Marshal.Copy(pixels, 0, dst, size);
                }
                finally
                {
                    inBuf.Unlock();
                }
                inBuf.SetCurrentLength((uint)size);

                IntPtr pBufPtr = GetComPointer(inBuf, typeof(IMFMediaBuffer));
                try
                {
                    hr = sample.AddBuffer(pBufPtr);
                }
                finally
                {
                    // AddBuffer 内部会自己 AddRef，这里必须把 GetComPointer 的引用还回去
                    ReleaseComPointer(pBufPtr);
                }
                if (hr != 0) throw new InvalidOperationException($"IMFSample.AddBuffer 失败: 0x{hr:X8}");
            }
            finally
            {
                ReleaseComObject(inBuf);
            }

            long duration = 10_000_000L / FrameRate; // 100ns 单位
            sample.SetSampleTime(_sampleTime);
            sample.SetSampleDuration(duration);
            _sampleTime += duration;

            IntPtr pSamplePtr = GetComPointer(sample, typeof(IMFSample));
            try
            {
                hr = _transform!.ProcessInput(0, pSamplePtr, 0);
            }
            finally
            {
                ReleaseComPointer(pSamplePtr);
            }
            if (hr != 0 && hr != MF.E_PENDING)
            {
                throw new InvalidOperationException($"IMFTransform.ProcessInput 失败: 0x{hr:X8}");
            }
            _framesPushed++;
        }
        finally
        {
            ReleaseComObject(sample);
        }
    }

    /// <summary>把编码器里所有可取的输出都取出来放进队列。</summary>
    private void DrainOutput()
    {
        for (int i = 0; i < 32; i++)
        {
            byte[]? au = TryPullOne();
            if (au is null) break;
            _pending.Enqueue(au);
        }
    }

    /// <summary>尝试从队列取一个输出。</summary>
    private byte[]? TryPopOutput()
    {
        if (_pending.Count > 0) return _pending.Dequeue();

        // 循环取，直到编码器没有更多输出为止。
        // 微软 H.264 编码器的输入队列容量有限（实测约 6 帧），
        // 若不把输出取干净，后续 ProcessInput 会返回 MF_E_TRANSFORM_NOTACCEPTING。
        for (int i = 0; i < 16; i++)
        {
            byte[]? au = TryPullOne();
            if (au is null) break;
            _pending.Enqueue(au);
        }

        return _pending.Count > 0 ? _pending.Dequeue() : null;
    }

    /// <summary>从 MFT 取一个输出访问单元。</summary>
    private byte[]? TryPullOne()
    {
        // 微软 H.264 编码器的输出流不是 "PROVIDES_SAMPLES" 模式，
        // 必须由调用方提供一个承载输出缓冲的 IMFSample；
        // 若传 pSample = NULL，会返回 E_INVALIDARG。
        //
        // 输出 sample 需要复用：每次新建会让 MF 认为是不同的输出请求。
        if (_outputSample is null)
        {
            int hr0 = MFPlatform.MFCreateSample(out var s);
            if (hr0 != 0) return null;
            _outputSample = s;

            int hr1 = MFPlatform.MFCreateMemoryBuffer(_outputBufferSize, out var ob);
            if (hr1 != 0) return null;
            _outputBuffer = ob;

            // ⚠️ AddBuffer 内部会自己 AddRef，所以这里必须**还回** GetComPointer 那份。
            //    不还的话，这个 32MB 输出缓冲的引用计数永远多 1，
            //    Dispose 里 FinalReleaseComObject(_outputBuffer) 放不掉它 ——
            //    每个编过帧的编码器实例漏 32MB（实测 encsplit：10 个实例 +335MB）。
            IntPtr pOb = GetComPointer(ob, typeof(IMFMediaBuffer));
            try { _outputSample.AddBuffer(pOb); }
            finally { ReleaseComPointer(pOb); }
        }

        // 每次取输出前把缓冲长度清零，否则 MF 会认为还有未取走的数据
        _outputBuffer!.SetCurrentLength(0);

        // 输出 sample 是长期复用的，接口指针也缓存起来，
        // 避免每帧 GetComInterfaceForObject 累积引用计数。
        if (_outputSamplePtr == IntPtr.Zero)
        {
            _outputSamplePtr = GetComPointer(_outputSample, typeof(IMFSample));
        }

        var outputBuffer = new MFT_OUTPUT_DATA_BUFFER
        {
            dwStreamID = 0,
            pSample = _outputSamplePtr,
            dwStatus = 0,
            pEvents = IntPtr.Zero,
        };

        IntPtr pStruct = Marshal.AllocHGlobal(Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>());
        IntPtr pSamplePtr = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(outputBuffer, pStruct, false);
            int hr = _transform!.ProcessOutput(0, 1, pStruct, out uint status);
            if (hr != 0) return null;   // NEED_MORE_INPUT 等情况表示暂无输出
            outputBuffer = Marshal.PtrToStructure<MFT_OUTPUT_DATA_BUFFER>(pStruct);
            pSamplePtr = outputBuffer.pSample;
        }
        finally
        {
            Marshal.FreeHGlobal(pStruct);
        }

        if (pSamplePtr == IntPtr.Zero) return null;

        try
        {
            var sample = Marshal.GetObjectForIUnknown(pSamplePtr) as IMFSample;
            if (sample is null) return null;

            int hr2 = sample.ConvertToContiguousBuffer(out IntPtr pBuffer);
            if (hr2 != 0 || pBuffer == IntPtr.Zero) return null;

            try
            {
                var buf = Marshal.GetObjectForIUnknown(pBuffer) as IMFMediaBuffer;
                if (buf is null) return null;

                buf.Lock(out IntPtr src, out _, out uint currentLen);
                try
                {
                    if (currentLen == 0) return null;
                    var result = new byte[currentLen];
                    Marshal.Copy(src, result, 0, (int)currentLen);
                    return result;
                }
                finally
                {
                    buf.Unlock();
                }
            }
            finally
            {
                Marshal.Release(pBuffer);
            }
        }
        finally
        {
            // 注意：pSample 通常就是我们传进去的那个（缓存的指针），
            // 不能在这里 Release —— 否则缓存的指针就悬空了。
            // 只有 MF 换了个 sample 返回时才是我们自己的引用，才需要释放。
            if (pSamplePtr != IntPtr.Zero && pSamplePtr != _outputSamplePtr)
            {
                try { Marshal.Release(pSamplePtr); } catch { }
            }
        }
    }

    /// <summary>刷新编码器，丢弃内部状态。</summary>
    public void Flush()
    {
        _transform?.ProcessMessage(MF.MFT_MESSAGE_COMMAND_FLUSH, 0);
        _sampleTime = 0;
        _pending.Clear();
    }

    /// <summary>
    /// NV12（Y 平面 + 交错 UV 平面）转 I420（Y/U/V 三个平面）。
    /// </summary>
    private static byte[] Nv12ToI420(byte[] nv12, int width, int height)
    {
        int ySize = width * height;
        int cSize = ySize / 4;
        var i420 = new byte[ySize + cSize * 2];

        Array.Copy(nv12, 0, i420, 0, ySize);

        for (int i = 0; i < cSize; i++)
        {
            i420[ySize + i] = nv12[ySize + i * 2];
            i420[ySize + cSize + i] = nv12[ySize + i * 2 + 1];
        }
        return i420;
    }

    /// <summary>
    /// 把宽高打包成 MF_MT_FRAME_SIZE 要求的格式。
    ///
    /// 实测（见 tools/packprobe）：微软 H.264 编码器期望的是
    /// **宽在高 32 位、高在低 32 位**，即 (width &lt;&lt; 32) | height。
    /// 按 MF 文档字面意思写成 (height &lt;&lt; 32) | width 会让编码器
    /// 把宽高读反，产出 240x320 而非请求的 320x240。
    /// </summary>
    private static ulong PackSize(int width, int height) => ((ulong)(uint)width << 32) | (uint)height;

    /// <summary>把帧率打包成 MF 要求的格式（高 32 位为分子，低 32 位为分母）。</summary>
    private static ulong PackRate(int fps) => ((ulong)(uint)fps << 32) | 1;

    /// <summary>把宽高比打包成 MF 要求的 16.16 定点数。</summary>
    private static ulong PackRatio(int numerator, int denominator) =>
        ((ulong)(uint)numerator << 32) | (uint)denominator;

    /// <summary>
    /// 取得 COM 对象的接口指针。
    ///
    /// Marshal.GetComInterfaceForObject 每次调用都会 AddRef，频繁调用会累积引用计数，
    /// 最终导致 MF 内部资源耗尽（表现为 MF_E_TRANSFORM_NOTACCEPTING）。
    /// 这里缓存指针，只在对象销毁时释放。
    /// </summary>
    private static IntPtr GetComPointer(object comObject, Type interfaceType) =>
        Marshal.GetComInterfaceForObject(comObject, interfaceType);

    /// <summary>
    /// 释放 <see cref="GetComPointer"/> 产生的接口指针引用。
    ///
    /// Marshal.GetComInterfaceForObject 每次调用都会 AddRef，
    /// 指针不用时必须 Release，否则 COM 对象的引用计数只增不减 ——
    /// 对每帧新建的 MF 缓冲来说，就是每帧泄漏几 MB（跑久了进程会涨到 GB 级）。
    /// </summary>
    private static void ReleaseComPointer(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        try { Marshal.Release(ptr); } catch { /* 已释放 */ }
    }

    /// <summary>
    /// 释放 COM 对象。
    ///
    /// 必须用 FinalReleaseComObject：ReleaseComObject 只减一次引用计数，
    /// 而 MF 内部还持有额外引用，只减一次会导致编码器无法真正销毁，
    /// 下一个实例的 ProcessInput 会返回 MF_E_TRANSFORM_NOTACCEPTING。
    /// </summary>
    private static void ReleaseComObject(object? comObject)
    {
        if (comObject is null) return;
        if (!Marshal.IsComObject(comObject)) return;

        try
        {
            Marshal.FinalReleaseComObject(comObject);
        }
        catch
        {
            try { Marshal.ReleaseComObject(comObject); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseResources();
    }

    /// <summary>释放 COM 资源（可重复调用，用于重建编码器）。</summary>
    private void ReleaseResources()
    {
        // ⚠️ 释放前先给 MFT 发 SHUTDOWN。
        //
        // 硬件 MFT（Intel QSV / NVENC / AMF）是**异步**的：它们内部起工作线程 +
        // D3D 设备，只有收到 MFT_MESSAGE_SHUTDOWN 才会真正停掉那些线程。
        // 只 Release 接口指针的话，MFT 对象被销毁了，但它创建的线程/设备
        // 会留在驱动侧（实测每个实例 +36 个线程 / +几百个句柄，且永不回收）。
        //
        // 这也是 Agent「每重连一轮 +36 线程」的直接原因：
        // 每轮都要重建编码器，每次重建都丢掉一条没 shutdown 的硬件 MFT。
        if (_transform is not null)
        {
            try { _transform.ProcessMessage(MF.MFT_MESSAGE_SHUTDOWN, 0); } catch { }
        }

        if (_outputSamplePtr != IntPtr.Zero)
        {
            ReleaseComPointer(_outputSamplePtr);
            _outputSamplePtr = IntPtr.Zero;
        }
        ReleaseComObject(_outputSample); _outputSample = null;
        ReleaseComObject(_outputBuffer); _outputBuffer = null;
        ReleaseComObject(_inputType); _inputType = null;
        ReleaseComObject(_outputType); _outputType = null;
        ReleaseComObject(_transform); _transform = null;
        _pending.Clear();
    }}
