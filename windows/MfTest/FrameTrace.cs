using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 定位 MF_E_TRANSFORM_NOTACCEPTING 的真正触发条件：
/// 逐帧送入，记录每帧 ProcessInput/ProcessOutput 的返回码。
/// </summary>
internal static class FrameTrace
{
    public static void Run(int w, int h, int bitrate)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iid = MF.IID_IMFTransform;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pTransform);
        Console.WriteLine($"CoCreateInstance 0x{hr:X8}, {w}x{h} @ {bitrate / 1000} kbps");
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
        if (outType is null) { Console.WriteLine("无 H.264 输出类型"); return; }

        outType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)h << 32) | (uint)w);
        outType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)30 << 32) | 1);
        outType.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        outType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        outType.SetUINT32(MF.MF_MT_AVG_BITRATE, (uint)bitrate);

        IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
        IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
        transform.SetOutputType(0, pOut, 0);
        transform.SetInputType(0, pIn, 0);

        // 尝试异步 MFT 流程：取事件生成器，等待 METransformNeedInput 事件
        IntPtr unk = Marshal.GetIUnknownForObject(transform);
        IMFMediaEventGenerator? gen = null;
        try
        {
            gen = (IMFMediaEventGenerator)Marshal.GetTypedObjectForIUnknown(unk, typeof(IMFMediaEventGenerator));
            Console.WriteLine("  支持 IMFMediaEventGenerator（异步 MFT）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  不支持 IMFMediaEventGenerator: {ex.GetType().Name}");
        }

        int size = w * h * 3 / 2;
        // 输出缓冲：给足空间（编码器可能要求远大于单帧的大小）
        int outBufSize = 16 * 1024 * 1024;
        IMFSample? outSample = null;
        IMFMediaBuffer? outBuf = null;

        for (int f = 0; f < 12; f++)
        {
            // 异步 MFT：必须等 METransformNeedInput 事件才能送输入
            if (gen is not null)
            {
                int hrEv = gen.GetEvent(0, out IntPtr pEvent);   // 0 = 不等待
                if (hrEv == 0 && pEvent != IntPtr.Zero)
                {
                    var evt = Marshal.GetObjectForIUnknown(pEvent) as IMFMediaEvent;
                    int evType = -1;
                    evt?.GetType(out evType);
                    Console.Write($"  [事件 {evType}] ");
                    Marshal.Release(pEvent);
                }
            }

            // 送输入
            MFPlatform.MFCreateSample(out var sample);
            MFPlatform.MFCreateMemoryBuffer(size, out var buf);
            buf.Lock(out IntPtr dst, out _, out _);
            unsafe { byte* pb = (byte*)dst; for (int i = 0; i < size; i++) pb[i] = (byte)(i + f); }
            buf.Unlock();
            buf.SetCurrentLength((uint)size);
            sample.AddBuffer(Marshal.GetComInterfaceForObject(buf, typeof(IMFMediaBuffer)));
            sample.SetSampleTime(f * 33333);
            sample.SetSampleDuration(33333);
            IntPtr pS = Marshal.GetComInterfaceForObject(sample, typeof(IMFSample));
            int hrIn = transform.ProcessInput(0, pS, 0);

            // 取输出（尝试多次）
            string outs = "";
            for (int k = 0; k < 4; k++)
            {
                // 复用同一个输出 sample，但每次要重置 CurrentLength
                if (outSample == null)
                {
                    MFPlatform.MFCreateSample(out outSample);
                    MFPlatform.MFCreateMemoryBuffer(outBufSize, out outBuf);
                    outSample.AddBuffer(Marshal.GetComInterfaceForObject(outBuf, typeof(IMFMediaBuffer)));
                }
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
                if (hrOut != 0) { outs += $" [out=0x{hrOut:X8}]"; break; }

                int hr2 = outSample.ConvertToContiguousBuffer(out IntPtr pb);
                if (hr2 == 0)
                {
                    var b = Marshal.GetObjectForIUnknown(pb) as IMFMediaBuffer;
                    b!.Lock(out IntPtr src, out _, out uint len);
                    outs += $" [{len}B]";
                    b.Unlock();
                    Marshal.Release(pb);
                }
            }

            Console.WriteLine($"  帧{f}: in=0x{hrIn:X8}{outs}");
            if (hrIn != 0) break;
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
