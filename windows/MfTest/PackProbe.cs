using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;

namespace ScreenLink.Windows.Test;

/// <summary>
/// MF_MT_FRAME_SIZE 打包方式实测。
///
/// 现象：编码器请求 320x240，实际 SPS 却报 240x320（宽高互换）。
/// 说明打包方式与编码器的期望不一致。
/// 本探针用三种打包方式各编一帧，用 ffprobe 对比结果，确定正确写法。
/// </summary>
internal static class PackProbe
{
    /// <summary>
    /// 独立变量测试：只改变帧率的打包方式，帧宽高固定为已验证正确的 (width &lt;&lt; 32) | height。
    /// </summary>
    private enum Pack
    {
        /// <summary>帧率 (fps &lt;&lt; 32) | 1</summary>
        RateFpsHigh,

        /// <summary>帧率 (1 &lt;&lt; 32) | fps</summary>
        RateOneHigh,

        /// <summary>帧率 MAKELONG(fps, 1) = (1 &lt;&lt; 16) | fps</summary>
        RateMakeLong,
    }

    public static int Run(string outDir)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        const int W = 320, H = 240;
        Directory.CreateDirectory(outDir);

        foreach (Pack pack in new[] { Pack.RateFpsHigh, Pack.RateOneHigh, Pack.RateMakeLong })
        {
            string file = Path.Combine(outDir, $"pack-{pack}.h264");
            byte[]? data = EncodeWith(pack, W, H, frames: 12);
            if (data is null)
            {
                Console.WriteLine($"{pack,-12} 编码失败");
                continue;
            }
            File.WriteAllBytes(file, data);
            Console.WriteLine($"{pack,-12} → {file} ({data.Length} 字节)");
        }

        Console.WriteLine("\n请用 ffprobe 对比上面三个文件的 width/height。");
        return 0;
    }

    /// <summary>帧宽高打包：已实测确定为 (width &lt;&lt; 32) | height。</summary>
    private static ulong PackSize(Pack pack, int w, int h) => ((ulong)(uint)w << 32) | (uint)h;

    /// <summary>帧率打包：分子/分母的位置需要实测。</summary>
    private static ulong PackRate(Pack pack) => pack switch
    {
        Pack.RateFpsHigh => ((ulong)(uint)30 << 32) | 1,
        Pack.RateOneHigh => ((ulong)(uint)1 << 32) | 30,
        Pack.RateMakeLong => (ulong)((1 << 16) | 30),
        _ => 0,
    };

    /// <summary>像素宽高比打包 1:1。</summary>
    private static ulong PackRatio(Pack pack) => ((ulong)(uint)1 << 32) | 1;

    private static byte[]? EncodeWith(Pack pack, int w, int h, int frames)
    {
        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iid = MF.IID_IMFTransform;
        if (CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pTransform) != 0) return null;
        var transform = (IMFTransform)Marshal.GetObjectForIUnknown(pTransform);

        // 输入类型：NV12
        ScreenLink.Windows.Core.Media.MFPlatform.MFCreateMediaType(out var inType);
        inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        inType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
        inType.SetUINT64(MF.MF_MT_FRAME_SIZE, PackSize(pack, w, h));
        inType.SetUINT64(MF.MF_MT_FRAME_RATE, PackRate(pack));
        inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, PackRatio(pack));
        inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(w * h * 3 / 2));

        // 输出类型：H264
        IMFMediaType? outType = null;
        for (int i = 0; ; i++)
        {
            int hh = transform.GetOutputAvailableType(0, i, out IntPtr pType);
            if (hh != 0 || pType == IntPtr.Zero) break;
            var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (cand is null) continue;
            if (cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) != 0) continue;
            if (sub != MF.MFVideoFormat_H264) continue;
            outType = cand;
            break;
        }
        if (outType is null) return null;

        outType.SetUINT64(MF.MF_MT_FRAME_SIZE, PackSize(pack, w, h));
        outType.SetUINT64(MF.MF_MT_FRAME_RATE, PackRate(pack));
        outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, PackRatio(pack));
        outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        outType.SetUINT32(MF.MF_MT_AVG_BITRATE, 1_000_000);

        IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
        if (transform.SetOutputType(0, pOut, 0) != 0) return null;
        if (transform.SetInputType(0, pIn, 0) != 0) return null;

        int size = w * h * 3 / 2;
        var frame = new byte[size];
        Array.Fill(frame, (byte)128);

        ScreenLink.Windows.Core.Media.MFPlatform.MFCreateMemoryBuffer(16 * 1024 * 1024, out var outBuf);
        ScreenLink.Windows.Core.Media.MFPlatform.MFCreateSample(out var outSample);
        outSample.AddBuffer(Marshal.GetComInterfaceForObject(outBuf, typeof(IMFMediaBuffer)));

        var result = new List<byte>();

        for (int f = 0; f < frames; f++)
        {
            ScreenLink.Windows.Core.Media.MFPlatform.MFCreateSample(out var sample);
            ScreenLink.Windows.Core.Media.MFPlatform.MFCreateMemoryBuffer(size, out var inBuf);
            inBuf.Lock(out IntPtr dst, out _, out _);
            Marshal.Copy(frame, 0, dst, size);
            inBuf.Unlock();
            inBuf.SetCurrentLength((uint)size);
            sample.AddBuffer(Marshal.GetComInterfaceForObject(inBuf, typeof(IMFMediaBuffer)));
            sample.SetSampleTime(f * 33333);
            sample.SetSampleDuration(33333);

            IntPtr pS = Marshal.GetComInterfaceForObject(sample, typeof(IMFSample));
            int hr = transform.ProcessInput(0, pS, 0);
            Marshal.Release(pS);
            if (hr != 0) break;

            // 取输出
            for (int k = 0; k < 4; k++)
            {
                outBuf.SetCurrentLength(0);
                var ob = new MFT_OUTPUT_DATA_BUFFER
                {
                    dwStreamID = 0,
                    pSample = Marshal.GetComInterfaceForObject(outSample, typeof(IMFSample)),
                    dwStatus = 0,
                    pEvents = IntPtr.Zero,
                };
                IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>());
                Marshal.StructureToPtr(ob, p, false);
                int hrOut = transform.ProcessOutput(0, 1, p, out uint status);
                Marshal.FreeHGlobal(p);
                if (hrOut != 0) break;

                if (outSample.ConvertToContiguousBuffer(out IntPtr pb) == 0)
                {
                    var b = Marshal.GetObjectForIUnknown(pb) as IMFMediaBuffer;
                    b!.Lock(out IntPtr src, out _, out uint len);
                    if (len > 0)
                    {
                        var chunk = new byte[len];
                        Marshal.Copy(src, chunk, 0, (int)len);
                        result.AddRange(chunk);
                    }
                    b.Unlock();
                    Marshal.Release(pb);
                }
            }
        }

        return result.Count > 0 ? result.ToArray() : null;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
