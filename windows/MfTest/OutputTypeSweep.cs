using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 软件 H.264 编码器输出类型的穷举扫描。
/// 变量：输出类型来源 / 帧尺寸打包 / 帧率打包 / 码率属性 / 设置顺序。
/// 一次运行给出全部组合结果，避免反复猜测。
/// </summary>
internal static class OutputTypeSweep
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iidTransform = MF.IID_IMFTransform;

        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iidTransform, out IntPtr pTransform);
        if (hr != 0) { Console.WriteLine($"CoCreateInstance -> 0x{hr:X8}"); return; }

        var transform = Marshal.GetObjectForIUnknown(pTransform) as IMFTransform;
        if (transform is null) { Console.WriteLine("转型失败"); return; }

        const int W = 320, H = 240, FPS = 30;

        int ok = 0, total = 0;
        foreach (bool outFromEnum in new[] { true, false })
        foreach (int sizePack in new[] { 0, 1 })      // 0=规范(h<<32|w) 1=MAKELONG(w,h)
        foreach (int ratePack in new[] { 0, 1 })      // 0=规范(num<<32|den) 1=MAKELONG(fps,1)
        foreach (bool withBitrate in new[] { false, true })
        foreach (bool outputFirst in new[] { true, false })
        {
            total++;
            var result = Try(transform, W, H, FPS, outFromEnum, sizePack, ratePack, withBitrate, outputFirst);
            if (result == 0)
            {
                ok++;
                Console.WriteLine($"*** 成功 *** outFromEnum={outFromEnum} sizePack={sizePack} ratePack={ratePack} bitrate={withBitrate} outputFirst={outputFirst}");
            }
        }

        Console.WriteLine($"\n成功 {ok} / {total} 种组合");
    }

    /// <summary>返回 0 表示成功，否则返回第一个失败的 HRESULT。</summary>
    private static int Try(IMFTransform transform, int w, int h, int fps,
                           bool outFromEnum, int sizePack, int ratePack,
                           bool withBitrate, bool outputFirst)
    {
        // 输入类型
        int hr = MFPlatform.MFCreateMediaType(out var inType);
        if (hr != 0) return hr;
        inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        inType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
        inType.SetUINT64(MF.MF_MT_FRAME_SIZE, sizePack == 0 ? ((ulong)(uint)h << 32) | (uint)w : (ulong)((w & 0xFFFF) | (h << 16)));
        inType.SetUINT64(MF.MF_MT_FRAME_RATE, ratePack == 0 ? ((ulong)(uint)fps << 32) | 1 : (ulong)((fps & 0xFFFF) | (1 << 16)));
        inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(w * h * 3 / 2));
        inType.SetUINT32(MF.MF_MT_FIXED_SIZE_SAMPLES, 1u);

        // 输出类型
        IMFMediaType? outType = null;
        if (outFromEnum)
        {
            for (int i = 0; ; i++)
            {
                int h2 = transform.GetOutputAvailableType(0, i, out IntPtr pType);
                if (h2 != 0 || pType == IntPtr.Zero) break;
                var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
                if (cand is null) continue;
                cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
                if (sub == MF.MFVideoFormat_H264) { outType = cand; break; }
            }
            if (outType is null) return unchecked((int)0x80004001);
        }
        else
        {
            int h3 = MFPlatform.MFCreateMediaType(out var nt);
            if (h3 != 0) return h3;
            outType = nt;
            outType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
            outType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_H264);
        }

        outType.SetUINT64(MF.MF_MT_FRAME_SIZE, sizePack == 0 ? ((ulong)(uint)h << 32) | (uint)w : (ulong)((w & 0xFFFF) | (h << 16)));
        outType.SetUINT64(MF.MF_MT_FRAME_RATE, ratePack == 0 ? ((ulong)(uint)fps << 32) | 1 : (ulong)((fps & 0xFFFF) | (1 << 16)));
        outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        if (withBitrate) outType.SetUINT32(MF.MF_MT_AVG_BITRATE, 2_000_000);

        IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));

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

        Marshal.Release(pIn);
        Marshal.Release(pOut);

        if (r1 == 0 && r2 == 0) return 0;
        return r1 != 0 ? r1 : r2;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
