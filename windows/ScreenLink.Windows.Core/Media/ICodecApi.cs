using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;

namespace ScreenLink.Windows.Core.Media;

/// <summary>
/// Media Foundation 的 <c>ICodecAPI</c> 封装 —— 用来**真正调节编码器**。
///
/// 为什么需要它
/// ------------
/// 编码器的很多关键参数（码率控制方式、QP、关键帧间隔、Profile）
/// 只能通过 <c>ICodecAPI</c> 设置：
///
/// | 属性 | 作用 |
/// |---|---|
/// | <c>CODECAPI_AVEncCommonRateControlMode</c> | 码率控制方式：CBR / VBR / **ICQ** |
/// | <c>CODECAPI_AVEncCommonMeanBitRate</c> | 目标码率 |
/// | <c>CODECAPI_AVEncVideoForceKeyFrame</c> | 强制下一帧为关键帧 |
/// | <c>CODECAPI_AVEncVideoMaxKeyframeDistance</c> | GOP 长度（关键帧间隔） |
/// | <c>CODECAPI_AVEncVideoProfile</c> | Profile（Baseline/Main/High） |
///
/// ⚠️ **微软自带的软件编码器（mfh264enc.dll）不实现 ICodecAPI**
///    （实测 QueryInterface 返回 0x80004002 E_NOINTERFACE）——
///    所以在它上面，码率只能通过媒体类型的 MF_MT_AVG_BITRATE 给个"目标值"，
///    而实际码率是**内容驱动**的（24 Mbps 的设定只换来 4.5 Mbps 实测）。
///
///    硬件编码器（Intel QSV / NVIDIA NVENC / AMD AMF 的 H.264 MFT）
///    **都实现 ICodecAPI** —— 换过去就能真正控制画质了。
///
/// 实现说明（⚠️ 这里曾经有一个致命的 bug，2026-12-04 修掉）
/// --------------------------------------------------------
/// 以前这里是**手搓 vtable**：<c>SetValue</c> 读 slot 3、<c>GetValue</c> 读 slot 4，
/// 注释写着"IUnknown(3) + SetValue"。**这是错的** —— ICodecAPI 的方法顺序是
/// <c>IsSupported / IsModifiable / GetParameterRange / GetParameterValues /
/// GetDefaultValue / GetValue / SetValue / …</c>，加上 IUnknown 的 3 个之后：
///
/// | vtable slot | 实际方法 | 以前被当成 |
/// |---|---|---|
/// | 3 | <c>IsSupported</c> | <c>SetValue</c> ❌ |
/// | 4 | <c>IsModifiable</c> | <c>GetValue</c> ❌ |
/// | 8 | <c>GetValue</c> | — |
/// | 9 | <c>SetValue</c> | — |
///
/// 后果：<c>SetValue</c> 实际调的是 <c>IsSupported(GUID)</c> —— 只要属性受支持就返回
/// S_OK，于是**码率控制方式 / 码率 / QP / GOP 一个都没设进去，日志却一直报"成功"**。
/// （<c>GetValue</c> 调的是 <c>IsModifiable</c>，参数个数刚好对得上，所以没崩，
///   只是永远读不到值。）
///
/// 另外参数类型也不对：<c>SetValue</c> 的第二个参数是 <c>VARIANT*</c>，
/// 以前直接传了一个 <c>uint</c> 当指针用 —— 就算槽位对了也会被编码器当成野指针。
///
/// 现在改用 <see cref="Interop.ICodecAPI"/>（那份声明取自官方 win32metadata，
/// 方法顺序和 <c>[MarshalAs(LPStruct)] Guid</c> 都是对的），值用一个真 VARIANT 传。
/// </summary>
internal sealed class ICodecApi : IDisposable
{
    /// <summary>ICodecAPI 的 IID（来自 Windows SDK strmif.h / icodecapi.h）。</summary>
    public static readonly Guid IID = new Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    // ---- codecapi.h 里的属性 GUID ----

    /// <summary>码率控制方式（0=CBR 1=Peak/VBR 2=Unconstrained/VBR 3=Quality/ICQ 4=LowDelayVBR）。</summary>
    public static readonly Guid RateControlMode = new Guid("1c0608e9-370c-4710-8a58-cb6181c42423");

    /// <summary>目标码率（bit/s）。</summary>
    public static readonly Guid MeanBitRate = new Guid("f7222374-2144-4815-b550-a37f8e12ee52");

    /// <summary>强制下一帧为关键帧（写 1 生效，编码器会清零）。</summary>
    public static readonly Guid ForceKeyFrame = new Guid("398c1b98-8353-475a-9ef2-8f265d260345");

    /// <summary>GOP 长度（关键帧间隔，帧数）。</summary>
    public static readonly Guid MaxKeyframeDistance = new Guid("2987123a-ba93-4704-b489-ec1e5f25292c");

    /// <summary>Profile：66=Baseline 77=Main 100=High。</summary>
    public static readonly Guid VideoProfile = new Guid("a809b66a-f416-44ec-9119-fd4c2684b85d");

    /// <summary>码率控制的 QP 值（ICQ 模式下是 ICQ 质量值，越小越清晰）。</summary>
    public static readonly Guid QP = new Guid("9c62ee2b-f1cd-4f70-9e2b-a32b2c8b3e2a");

    /// <summary>低延迟模式（CODECAPI_AVLowLatencyMode，VT_BOOL）：关闭内部多帧攒包缓冲，每输入 1 帧立刻吐出 1 帧。</summary>
    public static readonly Guid LowLatencyMode = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    /// <summary>默认 B 帧数量（CODECAPI_AVEncMPVDefaultBPictureCount，VT_UI4）：设为 0 消除重排延迟。</summary>
    public static readonly Guid DefaultBPictureCount = new Guid("8d390aac-dc5c-4200-b57f-814d04babab2");

    /// <summary>质量等级（CODECAPI_AVEncCommonQuality，VT_UI4，0~100，越大越清晰）。</summary>
    public static readonly Guid CommonQuality = new Guid("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");

    /// <summary>H.264 CABAC 熵编码开关（CODECAPI_AVEncH264CABACEnable，VT_BOOL）：显著提升文字边缘清晰度与压缩效率。</summary>
    public static readonly Guid H264CabacEnable = new Guid("ee6cad62-d305-4248-a50e-e1b255f7caf8");

    /// <summary>质量与速度权衡（CODECAPI_AVEncCommonQualityVsSpeed，VT_UI4，0=最快 100=最高画质）。</summary>
    public static readonly Guid QualityVsSpeed = new Guid("98332df8-03cd-476b-89fa-3f9e442dec9f");

    // ---- 色彩信息（写进 H.264 SPS 的 VUI）----
    //
    // ⚠️ 为什么必须用 ICodecAPI 设，而不是只设媒体类型：
    //    MF_MT_VIDEO_NOMINAL_RANGE / MF_MT_YUV_MATRIX 只是**描述输入输出媒体**，
    //    微软的 H.264 编码器**不会**把它们翻译成码流里的 VUI
    //    （实测：媒体类型写 0~255 + BT.709，编出来的 SPS 仍是 video_full_range_flag=0、
    //      colour_description_present=0 —— 解码端按默认规则还原就会发灰/偏色）。
    //    解码端（安卓 MediaCodec / SurfaceFlinger）认的是**码流里的 VUI**。
    public static readonly Guid VideoNominalRange = new Guid("c00d2bb2-704c-4cde-9f63-a4ee04a26d6e");   // CODECAPI_AVEncVideoNominalRange
    public static readonly Guid VideoColorPrimaries = new Guid("96c00fde-9bcd-40bb-929b-d00cb6a88df4"); // CODECAPI_AVEncVideoColorPrimaries
    public static readonly Guid VideoColorTransfer = new Guid("91208577-dc4c-4371-b9e6-bcc6d0cbfc53");  // CODECAPI_AVEncVideoColorTransfer
    public static readonly Guid VideoColorMatrix = new Guid("9e897133-217d-4eae-a027-5f9c960ce85e");     // CODECAPI_AVEncVideoColorMatrix

    // ---- VARIANT（VARTYPE 枚举值）----
    private const short VT_I4 = 3;
    private const short VT_BOOL = 11;
    private const short VT_UI4 = 19;
    private const short VT_I8 = 20;
    private const short VT_UI8 = 21;

    /// <summary>
    /// VARIANT 的字节数：<c>vt</c>(2) + 3 个保留的 ushort(6) + 8 字节联合体 = 16。
    /// x86 和 x64 都是 16。
    /// </summary>
    private const int VariantSize = 16;

    /// <summary>联合体在 VARIANT 里的偏移（8 字节对齐之后）。</summary>
    private const int ValueOffset = 8;

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr pv);

    private readonly Interop.ICodecAPI _api;
    private bool _disposed;

    private ICodecApi(Interop.ICodecAPI api)
    {
        _api = api;
    }

    /// <summary>
    /// 从一个 transform 上取 ICodecAPI。
    /// </summary>
    /// <remarks>
    /// ⚠️ 不能对共享的 RCW 调 <c>Marshal.FinalReleaseComObject</c>：
    ///    在 .NET COM Interop 里，同一底层 COM 对象的所有接口共享同一个 RCW，
    ///    调 FinalReleaseComObject 会直接把外层 <c>_transform</c> 一起拆毁，
    ///    报 "COM object that has been separated from its underlying RCW"。
    ///    生命周期统一由 <see cref="H264Encoder"/> 释放 <c>_transform</c> 负责。
    /// </remarks>
    /// <returns>取不到返回 null（说明这个编码器不支持 ICodecAPI）。</returns>
    public static ICodecApi? TryFrom(object transform)
    {
        try
        {
            if (transform is Interop.ICodecAPI api)
                return new ICodecApi(api);
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>设置一个 uint 属性，返回 HRESULT（0 = 成功）。</summary>
    public int SetValue(Guid id, uint value)
    {
        if (_disposed) return -1;

        IntPtr p = Marshal.AllocHGlobal(VariantSize);
        try
        {
            Zero(p);
            Marshal.WriteInt16(p, 0, VT_UI4);
            Marshal.WriteInt32(p, ValueOffset, unchecked((int)value));
            return _api.SetValue(id, p);
        }
        catch
        {
            return -1;
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>设置一个 VARIANT_BOOL 属性（如 <see cref="LowLatencyMode"/>），返回 HRESULT（0 = 成功）。</summary>
    public int SetBoolValue(Guid id, bool value)
    {
        if (_disposed) return -1;

        IntPtr p = Marshal.AllocHGlobal(VariantSize);
        try
        {
            Zero(p);
            Marshal.WriteInt16(p, 0, VT_BOOL);
            Marshal.WriteInt16(p, ValueOffset, value ? (short)-1 : (short)0);
            return _api.SetValue(id, p);
        }
        catch
        {
            return -1;
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>读取一个 uint 属性。</summary>
    public int GetValue(Guid id, out uint value)
    {
        value = 0;
        if (_disposed) return -1;

        IntPtr p = Marshal.AllocHGlobal(VariantSize);
        try
        {
            Zero(p);
            int hr = _api.GetValue(id, p);
            if (hr != 0) return hr;

            short vt = Marshal.ReadInt16(p, 0);
            value = vt switch
            {
                VT_UI4 => unchecked((uint)Marshal.ReadInt32(p, ValueOffset)),
                VT_I4 => unchecked((uint)Marshal.ReadInt32(p, ValueOffset)),
                VT_UI8 => unchecked((uint)Marshal.ReadInt64(p, ValueOffset)),
                VT_I8 => unchecked((uint)Marshal.ReadInt64(p, ValueOffset)),
                // 别的类型（BSTR / 数组等）这里不解析，但**必须** VariantClear，
                // 否则编码器分配的那块内存就漏了。
                _ => 0,
            };
            if (vt is not (VT_UI4 or VT_I4 or VT_UI8 or VT_I8)) VariantClear(p);
            return hr;
        }
        catch
        {
            return -1;
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }

    /// <summary>把 VARIANT 清成全 0（等价于 VariantInit）。</summary>
    private static void Zero(IntPtr p)
    {
        for (int i = 0; i < VariantSize; i++) Marshal.WriteByte(p, i, 0);
    }
}
