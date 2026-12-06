using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 遍历所有视频编码器 MFT，测试各自分辨率能力与输入输出类型，
/// 找出能编码大分辨率（如 1280x720）的编码器。
/// </summary>
internal static class AllEncoderProbe
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 枚举所有编码器
        var activates = new List<IntPtr>();
        int hr = MFPlatform.MFTEnumEx(MF.MFT_CATEGORY_VIDEO_ENCODER, 0,
                                       IntPtr.Zero, IntPtr.Zero, out IntPtr pArray, out int count);
        if (hr != 0 || pArray == IntPtr.Zero) { Console.WriteLine("枚举失败"); return; }

        for (int i = 0; i < count; i++)
        {
            IntPtr p = Marshal.ReadIntPtr(pArray, i * IntPtr.Size);
            if (p != IntPtr.Zero) activates.Add(p);
        }
        CoTaskMemFree(pArray);

        Console.WriteLine($"共 {activates.Count} 个编码器\n");

        foreach (IntPtr p in activates)
        {
            var act = Marshal.GetObjectForIUnknown(p) as IMFActivate;
            if (act is null) continue;

            string name = ReadName(act) ?? "(无名)";

            // 列出它支持的输出类型
            var outTypes = new List<Guid>();
            int h = act.ActivateObject(MF.IID_IMFTransform, out IntPtr pT);
            if (h != 0 || pT == IntPtr.Zero) continue;
            var t = (IMFTransform)Marshal.GetObjectForIUnknown(pT);

            for (int i = 0; ; i++)
            {
                int hh = t.GetOutputAvailableType(0, i, out IntPtr pType);
                if (hh != 0 || pType == IntPtr.Zero) break;
                var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
                if (mt is null) continue;
                if (mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) == 0) outTypes.Add(sub);
            }
            Marshal.Release(pT);

            bool hasH264 = outTypes.Any(g => g == MF.MFVideoFormat_H264);
            if (!hasH264) continue;

            Console.WriteLine($"--- {name} ---");
            Console.WriteLine($"    输出类型: {string.Join(", ", outTypes.Select(g => g.ToString().Substring(0, 8)))}");

            // 逐个分辨率测试
            foreach (var (vw, vh) in new[] { (320, 240), (640, 480), (1280, 720) })
            {
                string res = TryEncode(act, vw, vh);
                Console.WriteLine($"    {vw}x{vh}: {res}");
            }
            Console.WriteLine();
        }
    }

    private static string TryEncode(IMFActivate act, int w, int h)
    {
        try
        {
            int hr = act.ActivateObject(MF.IID_IMFTransform, out IntPtr pT);
            if (hr != 0 || pT == IntPtr.Zero) return "激活失败";
            var t = (IMFTransform)Marshal.GetObjectForIUnknown(pT);

            // 输入 NV12
            MFPlatform.MFCreateMediaType(out var inType);
            inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
            inType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
            inType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
            inType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)30 << 32) | 1);
            inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
            inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
            inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(w * h * 3 / 2));

            // 输出 H264
            IMFMediaType? outType = null;
            for (int i = 0; ; i++)
            {
                int hh = t.GetOutputAvailableType(0, i, out IntPtr pType);
                if (hh != 0 || pType == IntPtr.Zero) break;
                var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
                if (mt is null) continue;
                if (mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) != 0) continue;
                if (sub != MF.MFVideoFormat_H264) continue;
                outType = mt;
                break;
            }
            if (outType is null) { Marshal.Release(pT); return "无 H.264 输出类型"; }

            outType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
            outType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)30 << 32) | 1);
            outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
            outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
            outType.SetUINT32(MF.MF_MT_AVG_BITRATE, 4_000_000);

            IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
            IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
            int r1 = t.SetOutputType(0, pOut, 0);
            int r2 = t.SetInputType(0, pIn, 0);
            Marshal.Release(pIn);
            Marshal.Release(pOut);
            if (r1 != 0) { Marshal.Release(pT); return $"SetOutputType 失败 0x{r1:X8}"; }
            if (r2 != 0) { Marshal.Release(pT); return $"SetInputType 失败 0x{r2:X8}"; }

            // 送一帧
            int size = w * h * 3 / 2;
            MFPlatform.MFCreateSample(out var sample);
            MFPlatform.MFCreateMemoryBuffer(size, out var buf);
            buf.Lock(out IntPtr dst, out _, out _);
            unsafe { byte* pb = (byte*)dst; for (int i = 0; i < size; i++) pb[i] = 128; }
            buf.Unlock();
            buf.SetCurrentLength((uint)size);
            sample.AddBuffer(Marshal.GetComInterfaceForObject(buf, typeof(IMFMediaBuffer)));
            sample.SetSampleTime(0);
            sample.SetSampleDuration(33333);

            IntPtr pS = Marshal.GetComInterfaceForObject(sample, typeof(IMFSample));
            int hrIn = t.ProcessInput(0, pS, 0);
            Marshal.Release(pS);
            Marshal.Release(pT);

            return hrIn == 0 ? "ProcessInput OK" : $"ProcessInput 失败 0x{hrIn:X8}";
        }
        catch (Exception ex)
        {
            return $"异常 {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static string? ReadName(IMFActivate act)
    {
        var g = new Guid("5d34d0d0-9b39-4370-a0e7-6e6e69c14d59");
        try
        {
            IntPtr unk = Marshal.GetIUnknownForObject(act);
            var attrs = (IMFAttributes)Marshal.GetTypedObjectForIUnknown(unk, typeof(IMFAttributes));
            if (attrs.GetStringLength(g, out uint len) != 0 || len == 0) return null;
            IntPtr buf = Marshal.AllocHGlobal((int)((len + 1) * 2));
            try
            {
                if (attrs.GetString(g, buf, len + 1, out _) != 0) return null;
                return Marshal.PtrToStringUni(buf);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return null; }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);
}
