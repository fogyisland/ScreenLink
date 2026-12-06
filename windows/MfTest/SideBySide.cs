using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 最小复现：在同一个进程里先用"裸代码"路径编 640x480（已知可行），
/// 再用 H264Encoder 路径编 640x480（已知失败），对比两者差异。
/// </summary>
internal static class SideBySide
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        const int W = 640, H = 480;

        Console.WriteLine("=== A. 裸代码路径 ===");
        BarePath(W, H);

        Console.WriteLine("\n=== B. H264Encoder 路径 ===");
        EncoderPath(W, H);
    }

    private static void BarePath(int w, int h)
    {
        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iid = MF.IID_IMFTransform;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pTransform);
        Console.WriteLine($"  CoCreateInstance -> 0x{hr:X8}");
        var transform = (IMFTransform)Marshal.GetObjectForIUnknown(pTransform);

        MFPlatform.MFCreateMediaType(out var inType);
        inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        inType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
        inType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
        inType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)30 << 32) | 1);
        inType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        inType.SetUINT32(MF.MF_MT_SAMPLE_SIZE, (uint)(w * h * 3 / 2));

        IMFMediaType? outType = null;
        for (int i = 0; ; i++)
        {
            int hh = transform.GetOutputAvailableType(0, i, out IntPtr pType);
            if (hh != 0 || pType == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            if (mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) != 0) continue;
            if (sub != MF.MFVideoFormat_H264) continue;
            outType = mt;
            break;
        }
        if (outType is null) { Console.WriteLine("  无 H.264 输出类型"); return; }

        outType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
        outType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)30 << 32) | 1);
        outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        outType.SetUINT32(MF.MF_MT_AVG_BITRATE, 4_000_000);

        IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
        int r1 = transform.SetOutputType(0, pOut, 0);
        int r2 = transform.SetInputType(0, pIn, 0);
        Console.WriteLine($"  SetOutputType=0x{r1:X8} SetInputType=0x{r2:X8}");

        int size = w * h * 3 / 2;
        for (int f = 0; f < 3; f++)
        {
            MFPlatform.MFCreateSample(out var sample);
            MFPlatform.MFCreateMemoryBuffer(size, out var buf);
            buf.Lock(out IntPtr dst, out _, out _);
            unsafe { byte* pb = (byte*)dst; for (int i = 0; i < size; i++) pb[i] = 128; }
            buf.Unlock();
            buf.SetCurrentLength((uint)size);
            sample.AddBuffer(Marshal.GetComInterfaceForObject(buf, typeof(IMFMediaBuffer)));
            sample.SetSampleTime(f * 33333);
            sample.SetSampleDuration(33333);

            IntPtr pS = Marshal.GetComInterfaceForObject(sample, typeof(IMFSample));
            int hrIn = transform.ProcessInput(0, pS, 0);
            Marshal.Release(pS);
            Console.WriteLine($"  帧{f}: ProcessInput -> 0x{hrIn:X8}");
            if (hrIn != 0) break;
        }
    }

    private static void EncoderPath(int w, int h)
    {
        try
        {
            using var enc = ScreenLink.Windows.Core.Media.H264Encoder.Create(w, h, 30, 4_000_000);
            var frame = new byte[enc.Width * enc.Height * 3 / 2];
            Array.Fill(frame, (byte)128);
            for (int f = 0; f < 3; f++)
            {
                try
                {
                    byte[]? au = enc.Encode(frame);
                    Console.WriteLine($"  帧{f}: {(au is null ? "无输出" : au.Length + " 字节")}");
                }
                catch (Exception ex) { Console.WriteLine($"  帧{f}: 异常 {ex.Message}"); break; }
            }
        }
        catch (Exception ex) { Console.WriteLine("  创建失败: " + ex.Message); }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
