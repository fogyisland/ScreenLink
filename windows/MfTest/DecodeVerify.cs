using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 交叉验证：用 Windows 自带的 H.264 解码器（MFT）解开编码器输出，
/// 确认产出的字节流是真正可解码的 H.264，而不只是"看起来像"。
/// </summary>
internal static class DecodeVerify
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string path = Path.Combine(AppContext.BaseDirectory, "test-output.h264");
        if (!File.Exists(path)) { Console.WriteLine("找不到 test-output.h264，请先运行默认模式"); return; }

        byte[] data = File.ReadAllBytes(path);
        Console.WriteLine($"读取 {data.Length} 字节\n");

        // 1) 解析 SPS 得到真实分辨率（用 MF 解码器的输出格式最可靠）
        Console.WriteLine("=== 用 MF H.264 解码器解码 ===");
        DecodeWithMf(data);
    }

    private static void DecodeWithMf(byte[] data)
    {
        // 创建 H.264 解码器 MFT
        Guid clsid = new Guid("32c21d96-0f5e-4d5f-b3c2-1c1b8f3b0e9f"); // 占位，稍后用 MFTEnum 找
        // 直接用 MFTEnum 找解码器（MFT_CATEGORY_VIDEO_DECODER）
        var activates = new List<IntPtr>();
        var decoderCategory = new Guid("d6c02d4b-6833-45b4-971a-05a4b04bab91");
        int hr = MFPlatform.MFTEnumEx(decoderCategory, 0, IntPtr.Zero, IntPtr.Zero, out IntPtr pArray, out int count);
        if (hr != 0 || pArray == IntPtr.Zero) { Console.WriteLine("枚举解码器失败 0x" + hr.ToString("X8")); return; }

        for (int i = 0; i < count; i++)
        {
            IntPtr p = Marshal.ReadIntPtr(pArray, i * IntPtr.Size);
            if (p != IntPtr.Zero) activates.Add(p);
        }
        CoTaskMemFree(pArray);

        IMFTransform? decoder = null;
        IMFMediaType? inType = null;
        foreach (var act in activates)
        {
            var activate = Marshal.GetObjectForIUnknown(act) as IMFActivate;
            if (activate is null) continue;
            if (activate.ActivateObject(MF.IID_IMFTransform, out IntPtr pT) != 0) continue;
            var t = Marshal.GetObjectForIUnknown(pT) as IMFTransform;
            if (t is null) continue;

            // 找接受 H264 的解码器
            bool found = false;
            for (int i = 0; ; i++)
            {
                int h = t.GetInputAvailableType(0, i, out IntPtr pType);
                if (h != 0 || pType == IntPtr.Zero) break;
                var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
                if (mt is null) continue;
                if (mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) != 0) continue;
                if (sub != MF.MFVideoFormat_H264) continue;

                inType = mt;
                found = true;
                break;
            }
            if (!found) continue;

            // 输出类型：NV12
            MFPlatform.MFCreateMediaType(out var outType);
            outType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
            outType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);

            IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
            IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
            int r1 = t.SetInputType(0, pIn, 0);
            int r2 = t.SetOutputType(0, pOut, 0);
            Marshal.Release(pIn);
            Marshal.Release(pOut);

            if (r1 == 0 && r2 == 0)
            {
                decoder = t;
                break;
            }
        }

        if (decoder is null) { Console.WriteLine("找不到可用的 H.264 解码器"); return; }
        Console.WriteLine("已配置解码器，开始解码...\n");

        // 送入 Annex-B 数据（按访问单元切分）
        var aus = SplitAnnexB(data);
        Console.WriteLine($"切分出 {aus.Count} 个访问单元");

        int decoded = 0;
        foreach (var au in aus)
        {
            MFPlatform.MFCreateSample(out var sample);
            MFPlatform.MFCreateMemoryBuffer(au.Length, out var buf);
            buf.Lock(out IntPtr dst, out _, out _);
            Marshal.Copy(au, 0, dst, au.Length);
            buf.Unlock();
            buf.SetCurrentLength((uint)au.Length);
            sample.AddBuffer(Marshal.GetComInterfaceForObject(buf, typeof(IMFMediaBuffer)));
            sample.SetSampleTime(decoded * 33333);
            sample.SetSampleDuration(33333);

            IntPtr pS = Marshal.GetComInterfaceForObject(sample, typeof(IMFSample));
            int hrIn = decoder.ProcessInput(0, pS, 0);
            Marshal.Release(pS);
            if (hrIn != 0) { Console.WriteLine($"  ProcessInput 失败 0x{hrIn:X8}"); continue; }

            // 取输出
            for (int k = 0; k < 4; k++)
            {
                MFPlatform.MFCreateMemoryBuffer(320 * 240 * 3 / 2, out var outBuf);
                MFPlatform.MFCreateSample(out var outSample);
                outSample.AddBuffer(Marshal.GetComInterfaceForObject(outBuf, typeof(IMFMediaBuffer)));
                var ob = new MFT_OUTPUT_DATA_BUFFER
                {
                    dwStreamID = 0,
                    pSample = Marshal.GetComInterfaceForObject(outSample, typeof(IMFSample)),
                    dwStatus = 0,
                    pEvents = IntPtr.Zero,
                };
                IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>());
                Marshal.StructureToPtr(ob, p, false);
                int hrOut = decoder.ProcessOutput(0, 1, p, out uint status);
                Marshal.FreeHGlobal(p);

                if (hrOut == MF.MF_E_TRANSFORM_NEED_MORE_INPUT || hrOut == MF.MF_E_NOTACCEPTING) break;
                if (hrOut != 0) { Console.WriteLine($"  ProcessOutput 失败 0x{hrOut:X8}"); break; }

                int hr2 = outSample.ConvertToContiguousBuffer(out IntPtr pb);
                if (hr2 == 0)
                {
                    var b = Marshal.GetObjectForIUnknown(pb) as IMFMediaBuffer;
                    b!.Lock(out IntPtr src, out _, out uint len);
                    if (len > 0)
                    {
                        decoded++;
                        if (decoded <= 5)
                            Console.WriteLine($"  解出第 {decoded} 帧: {len} 字节 (NV12 {len * 2 / 3}x{len * 2 / 3})");
                    }
                    b.Unlock();
                    Marshal.Release(pb);
                }
            }
        }

        Console.WriteLine($"\n=== 共解出 {decoded} 帧 ===");
        Console.WriteLine(decoded > 0
            ? "成功：编码器输出是合法可解码的 H.264。"
            : "失败：解码器没能解出任何帧。");
    }

    /// <summary>按起始码把 Annex-B 流切成访问单元（以 AUD 9 为界）。</summary>
    private static List<byte[]> SplitAnnexB(byte[] data)
    {
        var aus = new List<byte[]>();
        int start = -1;
        for (int i = 0; i + 3 < data.Length; i++)
        {
            bool isStartCode = data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1;
            bool isStartCode4 = i + 4 < data.Length && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1;

            if (isStartCode || isStartCode4)
            {
                int scLen = isStartCode4 && !isStartCode ? 4 : 3;
                // 判断下一个 NAL 是否为 AUD(9) -> 新访问单元开始
                int nalStart = i + scLen;
                if (nalStart < data.Length && (data[nalStart] & 0x1F) == 9)
                {
                    if (start >= 0 && i > start) aus.Add(Slice(data, start, i - start));
                    start = i;
                }
                i += scLen;
                continue;
            }
        }
        if (start >= 0 && data.Length > start) aus.Add(Slice(data, start, data.Length - start));
        return aus;
    }

    private static byte[] Slice(byte[] src, int offset, int len)
    {
        var r = new byte[len];
        Array.Copy(src, offset, r, 0, len);
        return r;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);
}
