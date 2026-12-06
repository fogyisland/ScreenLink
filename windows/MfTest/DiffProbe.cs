using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 把 sweep 中成功的代码路径原样复制过来，确认它在本进程内依然成功。
/// 然后逐步加入 H264Encoder 里额外的步骤，找出差异来源。
/// </summary>
internal static class DiffProbe
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        const int W = 320, H = 240, FPS = 30;

        Console.WriteLine("=== A. sweep 原样（基线，应成功）===");
        Console.WriteLine($"  {TryBaseline(W, H, FPS)}");

        Console.WriteLine("\n=== B. 加上 GetInputAvailableType 调用（在枚举输出类型之前）===");
        Console.WriteLine($"  {TryWithInputProbeFirst(W, H, FPS)}");

        Console.WriteLine("\n=== C. 加上 GetOutputAvailableType 之前的 ICodecAPI 转型尝试 ===");
        Console.WriteLine($"  {TryWithCodecApiTry(W, H, FPS)}");

        Console.WriteLine("\n=== D. 加上 MF_MT_FIXED_SIZE_SAMPLES 与 SAMPLE_SIZE ===");
        Console.WriteLine($"  {TryWithSampleSize(W, H, FPS)}");
    }

    private static string TryBaseline(int w, int h, int fps)
    {
        var transform = CreateTransform(out int hr0);
        if (hr0 != 0) return $"CoCreateInstance 失败 0x{hr0:X8}";

        int hr = MFPlatform.MFCreateMediaType(out var inType);
        inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        inType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
        inType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
        inType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1);
        inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(w * h * 3 / 2));

        IMFMediaType? outType = null;
        for (int i = 0; ; i++)
        {
            int h2 = transform.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h2 != 0 || pType == IntPtr.Zero) break;
            var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (cand is null) continue;
            cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            if (sub == MF.MFVideoFormat_H264) { outType = cand; break; }
        }
        if (outType is null) return "未枚举到 H.264 输出类型";

        outType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
        outType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1);
        outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        outType.SetUINT32(MF.MF_MT_AVG_BITRATE, 2_000_000);

        IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));

        int r1 = transform.SetOutputType(0, pOut, 0);
        int r2 = transform.SetInputType(0, pIn, 0);
        Marshal.Release(pIn);
        Marshal.Release(pOut);
        return (r1 == 0 && r2 == 0) ? "成功" : $"失败 out=0x{r1:X8} in=0x{r2:X8}";
    }

    private static string TryWithInputProbeFirst(int w, int h, int fps)
    {
        var transform = CreateTransform(out int hr0);
        if (hr0 != 0) return $"CoCreateInstance 失败 0x{hr0:X8}";

        // 先调用 GetInputAvailableType（模拟编码器里"输入先枚举"的写法）
        for (int i = 0; i < 8; i++)
        {
            int hh = transform.GetInputAvailableType(0, i, out _);
            if (hh != 0) break;
        }

        return TryBaseline(w, h, fps) == "成功" ? "成功" : "失败";
    }

    private static string TryWithCodecApiTry(int w, int h, int fps)
    {
        var transform = CreateTransform(out int hr0);
        if (hr0 != 0) return $"CoCreateInstance 失败 0x{hr0:X8}";

        try
        {
            IntPtr unk = Marshal.GetIUnknownForObject(transform);
            _ = Marshal.GetTypedObjectForIUnknown(unk, typeof(ICodecAPI));
        }
        catch { }

        return TryBaseline(w, h, fps) == "成功" ? "成功" : "失败";
    }

    private static string TryWithSampleSize(int w, int h, int fps)
    {
        var transform = CreateTransform(out int hr0);
        if (hr0 != 0) return $"CoCreateInstance 失败 0x{hr0:X8}";

        int hr = MFPlatform.MFCreateMediaType(out var inType);
        inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        inType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
        inType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
        inType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1);
        inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(w * h * 3 / 2));
        inType.SetUINT32(MF.MF_MT_FIXED_SIZE_SAMPLES, 1u);

        IMFMediaType? outType = null;
        for (int i = 0; ; i++)
        {
            int h2 = transform.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h2 != 0 || pType == IntPtr.Zero) break;
            var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (cand is null) continue;
            cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            if (sub == MF.MFVideoFormat_H264) { outType = cand; break; }
        }
        if (outType is null) return "未枚举到 H.264 输出类型";

        outType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
        outType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1);
        outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        outType.SetUINT32(MF.MF_MT_AVG_BITRATE, 2_000_000);

        IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
        int r1 = transform.SetOutputType(0, pOut, 0);
        int r2 = transform.SetInputType(0, pIn, 0);
        Marshal.Release(pIn);
        Marshal.Release(pOut);
        return (r1 == 0 && r2 == 0) ? "成功" : $"失败 out=0x{r1:X8} in=0x{r2:X8}";
    }

    private static IMFTransform CreateTransform(out int hr)
    {
        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iid = MF.IID_IMFTransform;
        hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr p);
        if (hr != 0) return null!;
        return (IMFTransform)Marshal.GetObjectForIUnknown(p);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
