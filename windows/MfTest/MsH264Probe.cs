using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 专门诊断微软软件 H.264 编码器 (CLSID_MSH264EncoderMFT)：
/// 找出它接受的输出类型属性组合。
/// </summary>
internal static class MsH264Probe
{
    private static void Main2()
    {
    }

    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iid = MF.IID_IMFTransform;

        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pTransform);
        Console.WriteLine($"CoCreateInstance -> 0x{hr:X8}");
        if (hr != 0) return;

        var transform = Marshal.GetObjectForIUnknown(pTransform) as IMFTransform;
        if (transform is null) { Console.WriteLine("转型失败"); return; }

        DumpAll("输入", i => { int h = transform.GetInputAvailableType(0, i, out IntPtr p); return h == 0 ? p : IntPtr.Zero; });
        DumpAll("输出", i => { int h = transform.GetOutputAvailableType(0, i, out IntPtr p); return h == 0 ? p : IntPtr.Zero; });

        Console.WriteLine("\n--- 尝试配置组合 ---");
        Guid nv12 = MF.MFVideoFormat_NV12;
        Guid i420 = MF.MFVideoFormat_I420;
        Guid h264 = MF.MFVideoFormat_H264;

        Try(transform, "NV12->H264  输出先", nv12, h264, true, false, false);
        Try(transform, "NV12->H264  输入先", nv12, h264, false, false, false);
        Try(transform, "NV12->H264  +码率", nv12, h264, true, false, true);
        Try(transform, "NV12->H264  +码率 输入先", nv12, h264, false, false, true);
        Try(transform, "NV12->H264  +SampleDesc", nv12, h264, true, true, false);
        Try(transform, "NV12->H264  +SampleDesc 输入先", nv12, h264, false, true, false);
        Try(transform, "NV12->H264  +SampleDesc+码率", nv12, h264, true, true, true);
        Try(transform, "NV12->H264  +SampleDesc+码率 输入先", nv12, h264, false, true, true);
        Try(transform, "I420->H264  输出先", i420, h264, true, false, false);
        Try(transform, "I420->H264  输入先", i420, h264, false, false, false);
        Try(transform, "I420->H264  +SampleDesc", i420, h264, true, true, false);
        Try(transform, "I420->H264  +SampleDesc 输入先", i420, h264, false, true, false);

        // 对照组：完全不改枚举出来的输出类型，直接设置
        TryRaw(transform, "对照: 原样设置枚举出的输出类型");
        TryRaw(transform, "对照: 原样设置 + 只改码率");
    }

    /// <summary>对照组：不修改枚举出的媒体类型，直接 SetOutputType/SetInputType。</summary>
    private static void TryRaw(IMFTransform transform, string label)
    {
        IMFMediaType? outType = null;
        for (int i = 0; ; i++)
        {
            int h = transform.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero) break;
            var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (cand is null) continue;
            cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            if (sub == MF.MFVideoFormat_H264) { outType = cand; break; }
        }
        if (outType is null) { Console.WriteLine($"  {label}: 无输出类型"); return; }

        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
        int r = transform.SetOutputType(0, pOut, 0);
        Console.WriteLine($"  {label,-34} SetOutputType=0x{r:X8}");
        Marshal.Release(pOut);
    }

    private static void DumpAll(string label, Func<int, IntPtr> getter)
    {
        var list = new List<string>();
        for (int i = 0; i < 16; i++)
        {
            IntPtr p;
            try { p = getter(i); } catch { break; }
            if (p == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(p) as IMFMediaType;
            if (mt is null) continue;
            mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            list.Add(Fourcc(sub));
        }
        Console.WriteLine($"{label}类型: {string.Join(", ", list)}");
    }

    private static void Try(IMFTransform transform, string label, Guid inFmt, Guid outFmt,
                            bool outputFirst, bool sampleDescription, bool avgBitrate)
    {
        int hr = MFPlatform.MFCreateMediaType(out var inType);
        if (hr != 0) return;

        // 关键：输出类型必须来自 GetOutputAvailableType 枚举（保留编码器私有属性），
        // 不能自己 new，否则会丢掉 codec 需要的属性从而 E_FAIL。
        IMFMediaType? outType = null;
        for (int i = 0; ; i++)
        {
            int h = transform.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero) break;
            var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (cand is null) continue;
            cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            if (sub == outFmt) { outType = cand; break; }
        }
        if (outType is null)
        {
            Console.WriteLine($"  {label,-34} 找不到枚举到的输出类型");
            return;
        }

        inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        inType.SetGUID(MF.MF_MT_SUBTYPE, inFmt);
        inType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)640 << 32) | 480);
        inType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)30 << 16) | 1);
        inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(640 * 480 * 3 / 2));

        IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));

        // 不修改枚举出的输出类型的任何属性——微软软件编码器会校验其完整性，
        // 任何改动都会让它返回 E_FAIL。
        int r1, r2;
        if (outputFirst)
        {
            r1 = transform.SetOutputType(0, pOut, 0);
            r2 = transform.SetInputType(0, pIn, 0);
        }
        else
        {
            r1 = transform.SetInputType(0, pIn, 0);
            r2 = transform.SetOutputType(0, pOut, 0);
        }

        string verdict = (r1 == 0 && r2 == 0) ? "*** 成功 ***" : $"失败 (out=0x{r1:X8}, in=0x{r2:X8})";
        Console.WriteLine($"  {label,-34} {verdict}");

        Marshal.Release(pIn);
        Marshal.Release(pOut);
    }

    private static string Fourcc(Guid g)
    {
        byte[] b = g.ToByteArray();
        uint d1 = b[0] | ((uint)b[1] << 8) | ((uint)b[2] << 16) | ((uint)b[3] << 24);
        return $"{(char)(d1 & 0xff)}{(char)((d1 >> 8) & 0xff)}{(char)((d1 >> 16) & 0xff)}{(char)((d1 >> 24) & 0xff)}";
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
