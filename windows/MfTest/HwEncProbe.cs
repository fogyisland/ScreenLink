using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 硬件编码器（QSV / NVENC / AMF）为什么用不了 —— 一步步试出它到底要什么。
///
/// 背景（2026-12-04）：
///   * 配置里写着 <c>Encoder: hardware</c>，但代理日志显示 8 个硬件编码器
///     全部 "未能枚举到 H.264 输出类型"，最后静默退回软件编码器。
///   * <c>GetOutputAvailableType</c> 返回 0xC00D6D77（MF_E_TRANSFORM_TYPE_NOT_SET）
///     —— 硬件 MFT 要求**先设输入类型**。
///   * 但我们手工构造的 NV12 输入类型 <c>SetInputType</c> 同样被拒。
///
/// 所以这个探针把"硬件 MFT 到底要什么"逐步打出来：
///   ① 枚举它自己支持的输入类型（连同关键属性）；
///   ② 用**它自己的**输入类型当底稿，只改分辨率/帧率，再 SetInputType；
///   ③ 这时再枚举输出类型；
///   ④ 取 H.264 输出类型，SetOutputType。
///
/// 用法：MfTest.exe hwenc
/// </summary>
internal static class HwEncProbe
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        int hrEnum = MFPlatform.MFTEnumEx(MF.MFT_CATEGORY_VIDEO_ENCODER, MF.MFT_ENUM_FLAG_HARDWARE,
                                         IntPtr.Zero, IntPtr.Zero, out IntPtr pArray, out int count);
        if (hrEnum != 0)
        {
            Console.WriteLine($"枚举硬件编码器失败 0x{hrEnum:X8}");
            return 1;
        }

        Console.WriteLine($"硬件编码器 {count} 个");

        for (int i = 0; i < count; i++)
        {
            IntPtr p = Marshal.ReadIntPtr(pArray, i * IntPtr.Size);
            if (p == IntPtr.Zero) continue;
            var act = Marshal.GetObjectForIUnknown(p) as IMFActivate;
            if (act is null) continue;

            string name = ReadFriendly(act);
            Probe(act, name);
        }

        CoTaskMemFree(pArray);
        return 0;
    }

    private static void Probe(IMFActivate act, string name)
    {
        Console.WriteLine();
        Console.WriteLine($"=== {name} ===");

        int hr = act.ActivateObject(MF.IID_IMFTransform, out IntPtr pT);
        if (hr != 0 || pT == IntPtr.Zero)
        {
            Console.WriteLine($"  ActivateObject 失败 0x{hr:X8}");
            return;
        }
        var t = (IMFTransform)Marshal.GetObjectForIUnknown(pT);

        // ① 先解锁：Intel 的 MFT 是**异步 MFT**，刚激活时命令队列是锁着的，
        //    所有类型协商调用（GetInputAvailableType / SetInputType / …）
        //    一律返回 MF_E_TRANSFORM_ASYNC_LOCKED (0xC00D6D77)。
        //    发一条 MFT_MESSAGE_COMMAND_FLUSH (= 0) 解锁。
        //
        //    ⚠️ 别发 MFT_MESSAGE_NOTIFY_BEGIN_STREAMING —— 微软软件编码器收到它会
        //    进入"已开始"状态，之后 ProcessInput 返回 MF_E_TRANSFORM_NOTACCEPTING。
        int hFlush = t.ProcessMessage(0 /* MFT_MESSAGE_COMMAND_FLUSH */, 0);
        Console.WriteLine($"  ProcessMessage(COMMAND_FLUSH) = 0x{hFlush:X8}");

        // ① 它自己支持哪些输入类型
        Console.WriteLine("  -- 输入类型（GetInputAvailableType）--");
        var inputTypes = new List<(IntPtr Ptr, Guid Sub)>();
        for (int i = 0; ; i++)
        {
            int h = t.GetInputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero)
            {
                if (i == 0) Console.WriteLine($"     第一个就失败 0x{h:X8}");
                break;
            }
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            inputTypes.Add((pType, sub));
            if (inputTypes.Count <= 4)
            {
                mt.GetUINT64(MF.MF_MT_FRAME_SIZE, out ulong fs);
                mt.GetUINT32(MF.MF_MT_YUV_MATRIX, out uint yuv);
                mt.GetUINT32(MF.MF_MT_VIDEO_NOMINAL_RANGE, out uint range);
                mt.GetUINT64(MF.MF_MT_FRAME_RATE, out ulong fr);
                Console.WriteLine($"     [{i}] {sub} frameSize=0x{fs:X} frameRate=0x{fr:X} " +
                                  $"yuv={yuv} range={range}");
            }
        }
        if (inputTypes.Count == 0)
        {
            Console.WriteLine("     （没有可用输入类型）");
        }

        // ② 用它自己的输入类型当底稿，只改尺寸/帧率
        IntPtr pIn = IntPtr.Zero;
        if (inputTypes.Count > 0)
        {
            var baseMt = Marshal.GetObjectForIUnknown(inputTypes[0].Ptr) as IMFMediaType;
            if (baseMt is not null)
            {
                baseMt.SetUINT64(MF.MF_MT_FRAME_SIZE, PackSize(1920, 1080));
                baseMt.SetUINT64(MF.MF_MT_FRAME_RATE, PackRate(30));
                pIn = Marshal.GetComInterfaceForObject(baseMt, typeof(IMFMediaType));
                int h = t.SetInputType(0, pIn, 0);
                Console.WriteLine($"  SetInputType(用它自己的类型) = 0x{h:X8}");
            }
        }

        // ②' 我们手工构造的 NV12 类型（对照）
        int hrManual = MFPlatform.MFCreateMediaType(out var manual);
        if (hrManual == 0)
        {
            manual.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
            manual.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
            manual.SetUINT64(MF.MF_MT_FRAME_SIZE, PackSize(1920, 1080));
            manual.SetUINT64(MF.MF_MT_FRAME_RATE, PackRate(30));
            manual.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, PackRatio(1, 1));
            manual.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
            manual.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(1920 * 1080 * 3 / 2));
            manual.SetUINT32(MF.MF_MT_VIDEO_NOMINAL_RANGE, MF.MFNominalRange_0_255);
            manual.SetUINT32(MF.MF_MT_YUV_MATRIX, MF.MFVideoTransferMatrix_BT709);

            IntPtr pManual = Marshal.GetComInterfaceForObject(manual, typeof(IMFMediaType));
            int h = t.SetInputType(0, pManual, 0);
            Console.WriteLine($"  SetInputType(手工 NV12)      = 0x{h:X8}");
        }

        // ③ 现在枚举输出类型
        Console.WriteLine("  -- 输出类型（GetOutputAvailableType）--");
        bool hasH264 = false;
        for (int i = 0; ; i++)
        {
            int h = t.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero)
            {
                if (i == 0) Console.WriteLine($"     第一个就失败 0x{h:X8}");
                break;
            }
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            if (sub == MF.MFVideoFormat_H264) hasH264 = true;
            if (i < 5)
            {
                mt.GetUINT64(MF.MF_MT_FRAME_SIZE, out ulong fs);
                mt.GetUINT32(MF.MF_MT_AVG_BITRATE, out uint br);
                Console.WriteLine($"     [{i}] {sub} frameSize=0x{fs:X} bitrate={br}");
            }
        }

        if (!hasH264)
        {
            Console.WriteLine("  没有 H.264 输出类型");
            return;
        }

        // ④ 取 H.264 输出类型并设置
        for (int i = 0; ; i++)
        {
            int h = t.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            if (sub != MF.MFVideoFormat_H264) continue;

            mt.SetUINT64(MF.MF_MT_FRAME_SIZE, PackSize(1920, 1080));
            mt.SetUINT64(MF.MF_MT_FRAME_RATE, PackRate(30));
            mt.SetUINT32(MF.MF_MT_AVG_BITRATE, 6_000_000);
            mt.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
            IntPtr pOut = Marshal.GetComInterfaceForObject(mt, typeof(IMFMediaType));
            int hOut = t.SetOutputType(0, pOut, 0);
            Console.WriteLine($"  SetOutputType(H.264) = 0x{hOut:X8}");

            int hIn2 = t.SetInputType(0, pIn, 0);
            Console.WriteLine($"  SetInputType(再设一次) = 0x{hIn2:X8}");
            break;
        }

        Marshal.Release(pT);
    }

    private static string ReadFriendly(IMFActivate act)
    {
        try
        {
            var g = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");
            if (act is not IMFAttributes attrs) return "(无名)";
            if (attrs.GetStringLength(g, out uint len) != 0 || len == 0) return "(无名)";
            IntPtr buf = Marshal.AllocHGlobal((int)((len + 1) * 2));
            try
            {
                if (attrs.GetString(g, buf, len + 1, out _) != 0) return "(无名)";
                return Marshal.PtrToStringUni(buf) ?? "(无名)";
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return "(无名)"; }
    }

    private static ulong PackSize(int w, int h) => ((ulong)(uint)h << 32) | (uint)w;
    private static ulong PackRate(int fps) => ((ulong)(uint)fps << 32) | 1;
    private static ulong PackRatio(int n, int d) => ((ulong)(uint)d << 32) | (uint)n;

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);
}
