using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 编码器穷举诊断：遍历所有视频编码器 MFT，尝试各种输入/输出类型组合，
/// 找出真正能产出 H.264 的组合，并打印每个 MFT 的名字与 CLSID。
/// </summary>
internal static class EncoderProbe
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var friendlyNameAttr = new Guid("5d34d0d0-9b39-4370-a0e7-6e6e69c14d59");
        var transformClsidAttr = new Guid("6c6f1d2c-5cdd-4e60-ba2b-6b1a1b1d0b0e");

        var activations = new List<IMFActivate>();
        foreach (var flags in new[] { MF.MFT_ENUM_FLAG_HARDWARE | MF.MFT_ENUM_FLAG_SORTANDFILTER, MF.MFT_ENUM_FLAG_SORTANDFILTER, 0 })
        {
            if (!EnumActivate(MF.MFT_CATEGORY_VIDEO_ENCODER, flags, activations)) continue;
        }

        Console.WriteLine($"枚举到 {activations.Count} 个编码器 MFT\n");

        int idx = 0;
        foreach (var act in activations)
        {
            idx++;
            string name = ReadName(act, friendlyNameAttr) ?? "(无名)";
            string clsid = ReadClsid(act, transformClsidAttr);

            Console.WriteLine($"[{idx}] {name}");
            if (!string.IsNullOrEmpty(clsid)) Console.WriteLine($"     CLSID={clsid}");

            try
            {
                if (act.ActivateObject(MF.IID_IMFTransform, out IntPtr pTransform) != 0 || pTransform == IntPtr.Zero)
                {
                    Console.WriteLine("     激活失败");
                    continue;
                }
                var transform = Marshal.GetObjectForIUnknown(pTransform) as IMFTransform;
                if (transform is null) { Console.WriteLine("     转型失败"); continue; }

                DumpTypes("     输入类型:", (i) =>
                {
                    int hr = transform.GetInputAvailableType(0, i, out IntPtr p);
                    return hr == 0 ? p : IntPtr.Zero;
                });
                DumpTypes("     输出类型:", (i) =>
                {
                    int hr = transform.GetOutputAvailableType(0, i, out IntPtr p);
                    return hr == 0 ? p : IntPtr.Zero;
                });

                // 尝试用常见组合配置，看哪个能成功
                foreach (var inFmt in new[] { MF.MFVideoFormat_NV12, MF.MFVideoFormat_I420 })
                {
                    foreach (var outFmt in new[] { MF.MFVideoFormat_H264 })
                    {
                        if (TryConfigure(transform, inFmt, outFmt))
                        {
                            Console.WriteLine($"     >>> 可用组合: 输入={Fourcc(inFmt)} 输出={Fourcc(outFmt)}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"     异常: {ex.GetType().Name}: {ex.Message}");
            }
            Console.WriteLine();
        }
    }

    private static void DumpTypes(string label, Func<int, IntPtr> getter)
    {
        var list = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            IntPtr p;
            try
            {
                p = getter(i);
            }
            catch { break; }
            if (p == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(p) as IMFMediaType;
            if (mt is null) continue;
            mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            list.Add(Fourcc(sub));
        }
        Console.WriteLine($"{label} {string.Join(", ", list)}");
    }

    /// <summary>尝试用指定输入/输出格式配置 MFT（先输出后输入，再试先输入后输出）。</summary>
    private static bool TryConfigure(IMFTransform transform, Guid inFmt, Guid outFmt)
    {
        // 顺序 1：先输出后输入
        if (Configure(transform, inFmt, outFmt, outputFirst: true)) return true;
        // 顺序 2：先输入后输出
        return Configure(transform, inFmt, outFmt, outputFirst: false);
    }

    private static bool Configure(IMFTransform transform, Guid inFmt, Guid outFmt, bool outputFirst)
    {
        int hr = MFCreateType(inFmt, out IntPtr pIn);
        if (hr != 0) return false;
        int hr2 = MFCreateType(outFmt, out IntPtr pOut);
        if (hr2 != 0) return false;

        try
        {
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
            return r1 == 0 && r2 == 0;
        }
        finally
        {
            Marshal.Release(pIn);
            Marshal.Release(pOut);
        }
    }

    private static int MFCreateType(Guid subtype, out IntPtr ppType)
    {
        int hr = MFPlatform.MFCreateMediaType(out var mt);
        if (hr != 0) { ppType = IntPtr.Zero; return hr; }
        mt.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
        mt.SetGUID(MF.MF_MT_SUBTYPE, subtype);
        mt.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)640 << 32) | 480);
        mt.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)30 << 16) | 1);
        mt.SetUINT64(MF.MF_MT_PIXEL_ASPECT_RATIO, ((ulong)(uint)1 << 32) | 1);
        mt.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);
        ppType = Marshal.GetComInterfaceForObject(mt, typeof(IMFMediaType));
        return 0;
    }

    private static bool EnumActivate(Guid category, int flags, List<IMFActivate> into)
    {
        int hr = MFPlatform.MFTEnumEx(category, flags, IntPtr.Zero, IntPtr.Zero, out IntPtr pArray, out int count);
        if (hr != 0 || pArray == IntPtr.Zero) return false;
        for (int i = 0; i < count; i++)
        {
            IntPtr p = Marshal.ReadIntPtr(pArray, i * IntPtr.Size);
            if (p == IntPtr.Zero) continue;
            var act = Marshal.GetObjectForIUnknown(p) as IMFActivate;
            if (act is null) continue;
            // 去重（同一 MFT 可能被多次枚举）
            bool dup = into.Any(a => string.Equals(ReadClsid(a, new Guid("6c6f1d2c-5cdd-4e60-ba2b-6b1a1b1d0b0e")),
                                                ReadClsid(act, new Guid("6c6f1d2c-5cdd-4e60-ba2b-6b1a1b1d0b0e")), StringComparison.OrdinalIgnoreCase)
                                && ReadClsid(a, new Guid("6c6f1d2c-5cdd-4e60-ba2b-6b1a1b1d0b0e")) is not null);
            if (!dup) into.Add(act);
        }
        CoTaskMemFree(pArray);
        return true;
    }

    private static string? ReadName(IMFActivate act, Guid attr)
    {
        if (act.GetStringLength(attr, out uint len) != 0 || len == 0) return null;
        IntPtr buf = Marshal.AllocHGlobal((int)((len + 1) * 2));
        try
        {
            if (act.GetString(attr, buf, len + 1, out _) != 0) return null;
            return Marshal.PtrToStringUni(buf);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static string? ReadClsid(IMFActivate act, Guid attr)
    {
        if (act.GetGUID(attr, out Guid g) != 0) return null;
        return g.ToString();
    }

    private static string Fourcc(Guid g)
    {
        byte[] b = g.ToByteArray();
        uint d1 = BinaryPrimitives.ReadUInt32LittleEndian(b);
        return $"{(char)(d1 & 0xff)}{(char)((d1 >> 8) & 0xff)}{(char)((d1 >> 16) & 0xff)}{(char)((d1 >> 24) & 0xff)}({g.ToString().Substring(0, 8)})";
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);
}
