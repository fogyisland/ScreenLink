using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// ProcessOutput 传参方式的穷举：找出微软 H.264 编码器接受的调用形式。
/// </summary>
internal static class ProcessOutputSweep
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        const int W = 320, H = 240, FPS = 30;

        for (int variant = 0; variant < 6; variant++)
        {
            string label = variant switch
            {
                0 => "4参数 + pSample=NULL (MFT提供sample)",
                1 => "4参数 + pSample=NULL + dwStreamID=0",
                2 => "4参数 + 自备buffer的sample(16MB)",
                3 => "4参数 + flags=MFT_OUTPUT_DATA_BUFFER",
                4 => "4参数 + 自备sample(16MB, 带时间戳)",
                _ => "4参数 + 事件队列模式",
            };

            var transform = CreateTransform();
            if (transform is null) { Console.WriteLine("创建失败"); return; }

            if (!ConfigureTypes(transform, W, H, FPS))
            {
                Console.WriteLine($"[{variant}] {label}: 类型配置失败");
                continue;
            }

            var result = TryEncode(transform, variant, W, H, FPS);
            Console.WriteLine($"[{variant}] {label}: {result}");
        }
    }

    private static bool ConfigureTypes(IMFTransform transform, int w, int h, int fps)
    {
        MFPlatform.MFCreateMediaType(out var inType);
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
            if (cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) != 0) continue;
            if (sub != MF.MFVideoFormat_H264) continue;
            outType = cand;
            break;
        }
        if (outType is null) return false;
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
        return r1 == 0 && r2 == 0;
    }

    private static string TryEncode(IMFTransform transform, int variant, int w, int h, int fps)
    {
        // 送入一帧
        int expected = w * h * 3 / 2;
        MFPlatform.MFCreateSample(out var sample);
        MFPlatform.MFCreateMemoryBuffer(expected, out var inBuf);
        inBuf.Lock(out IntPtr dst, out _, out _);
        unsafe
        {
            byte* p = (byte*)dst;
            for (int i = 0; i < expected; i++) p[i] = 128;
        }
        inBuf.Unlock();
        inBuf.SetCurrentLength((uint)expected);
        sample.AddBuffer(Marshal.GetComInterfaceForObject(inBuf, typeof(IMFMediaBuffer)));
        sample.SetSampleTime(0);
        sample.SetSampleDuration(10_000_000L / fps);

        IntPtr pSample = Marshal.GetComInterfaceForObject(sample, typeof(IMFSample));
        int hrIn = transform.ProcessInput(0, pSample, 0);
        Marshal.Release(pSample);

        if (hrIn != 0) return $"ProcessInput 失败 0x{hrIn:X8}";

        // 按变体取输出
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (variant == 0 || variant == 1 || variant == 3)
            {
                var ob = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = IntPtr.Zero, dwStatus = 0, pEvents = IntPtr.Zero };
                IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>());
                Marshal.StructureToPtr(ob, p, false);
                uint flags = variant == 3 ? 1u : 0u;
                int hr = transform.ProcessOutput(flags, 1, p, out uint status);
                var back = Marshal.PtrToStructure<MFT_OUTPUT_DATA_BUFFER>(p);
                Marshal.FreeHGlobal(p);

                if (hr != 0) return $"ProcessOutput 失败 0x{hr:X8}";
                if (back.pSample != IntPtr.Zero)
                {
                    var s = Marshal.GetObjectForIUnknown(back.pSample) as IMFSample;
                    int hr2 = s!.ConvertToContiguousBuffer(out IntPtr pb);
                    if (hr2 == 0)
                    {
                        var b = Marshal.GetObjectForIUnknown(pb) as IMFMediaBuffer;
                        b!.Lock(out IntPtr src, out _, out uint len);
                        string desc = $"成功 {len} 字节";
                        b.Unlock();
                        Marshal.Release(pb);
                        Marshal.Release(back.pSample);
                        return desc;
                    }
                    Marshal.Release(back.pSample);
                }
                return "无输出样本 (status=0x" + status.ToString("X8") + ")";
            }
            else if (variant == 2)
            {
                // 自备 buffer 的 sample（buffer 足够大）
                MFPlatform.MFCreateMemoryBuffer(16 * 1024 * 1024, out var outBuf);
                MFPlatform.MFCreateSample(out var outSample);
                outSample.AddBuffer(Marshal.GetComInterfaceForObject(outBuf, typeof(IMFMediaBuffer)));
                var ob = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = Marshal.GetComInterfaceForObject(outSample, typeof(IMFSample)), dwStatus = 0, pEvents = IntPtr.Zero };
                IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>());
                Marshal.StructureToPtr(ob, p, false);
                int hr = transform.ProcessOutput(0, 1, p, out uint status);
                Marshal.FreeHGlobal(p);
                if (hr != 0) return $"失败 0x{hr:X8}";

                // 读取内容
                int hr2 = outSample.ConvertToContiguousBuffer(out IntPtr pb);
                if (hr2 != 0) return "ConvertToContiguousBuffer 失败";
                var b = Marshal.GetObjectForIUnknown(pb) as IMFMediaBuffer;
                b!.Lock(out IntPtr src, out _, out uint len);
                string desc = $"成功 {len} 字节";
                b.Unlock();
                return desc;
            }
            else if (variant == 4)
            {
                // 自备 sample，但先把 sample 的 buffer 设为 0 长度
                MFPlatform.MFCreateMemoryBuffer(16 * 1024 * 1024, out var outBuf);
                MFPlatform.MFCreateSample(out var outSample);
                outSample.AddBuffer(Marshal.GetComInterfaceForObject(outBuf, typeof(IMFMediaBuffer)));
                outSample.SetSampleTime(0);
                var ob = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = Marshal.GetComInterfaceForObject(outSample, typeof(IMFSample)), dwStatus = 0, pEvents = IntPtr.Zero };
                IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>());
                Marshal.StructureToPtr(ob, p, false);
                int hr = transform.ProcessOutput(0, 1, p, out uint status);
                Marshal.FreeHGlobal(p);
                return hr == 0 ? $"成功(status=0x{status:X8})" : $"失败 0x{hr:X8}";
            }
            else
            {
                return "未实现";
            }
        }
        return "无输出";
    }

    private static IMFTransform? CreateTransform()
    {
        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iid = MF.IID_IMFTransform;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr p);
        if (hr != 0) return null;
        return (IMFTransform)Marshal.GetObjectForIUnknown(p);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
