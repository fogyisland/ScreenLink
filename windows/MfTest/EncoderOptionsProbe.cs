using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 列出**所有**可用的视频编码器，并逐个测试：
///   1. 是不是硬件编码器；
///   2. 支不支持 <c>ICodecAPI</c>（不支持就调不了码率/QP/GOP）；
///   3. 支持的话，哪些属性能真的设进去（写进去再读回来验证）。
///
/// 用法：MfTest.exe encopts
///
/// 用途：回答"编码器能不能调" —— 每个编码器的能力都不一样，
/// 必须实测，不能靠猜。
/// </summary>
internal static class EncoderOptionsProbe
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // ICodecAPI 的 IID。方法顺序以 ScreenLink.Windows.Core.Interop.ICodecAPI 为准
        // （取自官方 win32metadata），**别再手搓 vtable 下标** —— 以前这里写的
        // "SetValue 是 slot 3 / GetValue 是 slot 4" 是错的（那是 IsSupported / IsModifiable），
        // 于是这个探针一直报告"设成功了"，实际什么都没设。
        var iidCodecApi = new Guid("b4c70001-901d-31ce-a241-85dc8fa0bf41");

        foreach (bool hardware in new[] { true, false })
        {
            var activates = new List<IntPtr>();
            int flags = hardware ? MF.MFT_ENUM_FLAG_HARDWARE : 0;
            int hr = MFPlatform.MFTEnumEx(MF.MFT_CATEGORY_VIDEO_ENCODER, flags,
                                           IntPtr.Zero, IntPtr.Zero, out IntPtr pArray, out int count);
            if (hr != 0 || pArray == IntPtr.Zero) continue;

            for (int i = 0; i < count; i++)
            {
                IntPtr p = Marshal.ReadIntPtr(pArray, i * IntPtr.Size);
                if (p != IntPtr.Zero) activates.Add(p);
            }
            CoTaskMemFree(pArray);

            Console.WriteLine($"=== {(hardware ? "硬件" : "软件")}编码器：{activates.Count} 个 ===");

            foreach (IntPtr p in activates)
            {
                var act = Marshal.GetObjectForIUnknown(p) as IMFActivate;
                if (act is null) continue;

                string name = ReadName(act) ?? "(无名)";

                // 只关心能出 H.264 的
                var (outTypes, activateHr, firstTypeHr) = ListOutputTypes(act);
                if (!outTypes.Contains(MF.MFVideoFormat_H264))
                {
                    string why = outTypes.Count == 0
                        ? $"（ActivateObject 0x{activateHr:X8}，首个输出类型 0x{firstTypeHr:X8}）"
                        : "";
                    Console.WriteLine($"  - {name}：输出 {DescribeTypes(outTypes)}（不含 H.264）{why}");
                    continue;
                }

                ProbeCodecApi(act, name, iidCodecApi);
            }
            Console.WriteLine();
        }

        return 0;
    }

    private static void ProbeCodecApi(IMFActivate act, string name, Guid iidCodecApi)
    {
        int h = act.ActivateObject(MF.IID_IMFTransform, out IntPtr pT);
        if (h != 0 || pT == IntPtr.Zero)
        {
            Console.WriteLine($"  - {name}：激活失败 0x{h:X8}");
            return;
        }

        var t = (IMFTransform)Marshal.GetObjectForIUnknown(pT);

        // 试着拿 ICodecAPI
        IntPtr unk = Marshal.GetIUnknownForObject(t);
        IntPtr pApi = IntPtr.Zero;
        int hrQi = Marshal.QueryInterface(unk, ref iidCodecApi, out pApi);

        if (hrQi != 0 || pApi == IntPtr.Zero)
        {
            Console.WriteLine($"  - {name}");
            Console.WriteLine($"      ❌ 不支持 ICodecAPI（QueryInterface 0x{hrQi:X8}）");
            Console.WriteLine($"      → 只能靠媒体类型上的 MF_MT_AVG_BITRATE 设码率，QP/GOP 调不了");
            Marshal.Release(pT);
            return;
        }

        Console.WriteLine($"  - {name}");
        Console.WriteLine($"      ✅ 支持 ICodecAPI");

        // 用官方的接口声明（方法顺序 / Guid 封送都是对的），值走真 VARIANT
        var api = (ICodecAPI)Marshal.GetObjectForIUnknown(pApi);

        // 试几个关键属性：码率模式 / 码率 / QP / GOP
        // CODECAPI_AVEncCommonRateControlMode = {1c0608e9-370c-4710-8a58-cb6181c42423}
        // CODECAPI_AVEncCommonMeanBitRate     = {f7222374-2144-4815-b550-a37f8e12ee52}
        // CODECAPI_AVEncVideoForceKeyFrame    = {398c1b98-8353-475a-9ef2-8f265d260345}
        // CODECAPI_AVEncVideoMaxKeyframeDistance = {2987123a-ba93-4704-b489-ec1e5f25292c}
        var props = new (Guid Id, string Name, uint Value)[]
        {
            (new Guid("1c0608e9-370c-4710-8a58-cb6181c42423"), "码率模式(CBR/VBR/ICQ)", 3),
            (new Guid("f7222374-2144-4815-b550-a37f8e12ee52"), "目标码率(bit/s)", 8_000_000),
            (new Guid("2987123a-ba93-4704-b489-ec1e5f25292c"), "关键帧间隔(帧)", 60),
        };

        foreach (var (id, propName, value) in props)
        {
            int hrSet = SetUi4(api, id, value);
            uint got = 0;
            int hrGet = GetUi4(api, id, out got);
            Console.WriteLine($"      {(hrSet == 0 ? "✅" : "❌")} {propName,-22} " +
                              $"Set=0x{hrSet:X8} Get=0x{hrGet:X8} 读回={got}");
        }

        try { Marshal.FinalReleaseComObject(api); } catch { }
        Marshal.Release(pApi);
        Marshal.Release(pT);
    }

    private static (List<Guid> Types, int ActivateHr, int FirstTypeHr) ListOutputTypes(IMFActivate act)
    {
        var list = new List<Guid>();
        int h = act.ActivateObject(MF.IID_IMFTransform, out IntPtr pT);
        if (h != 0 || pT == IntPtr.Zero) return (list, h, 0);
        var t = (IMFTransform)Marshal.GetObjectForIUnknown(pT);

        int firstHr = 0;
        for (int i = 0; ; i++)
        {
            int hh = t.GetOutputAvailableType(0, i, out IntPtr pType);
            if (i == 0) firstHr = hh;
            if (hh != 0 || pType == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            if (mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) == 0 && !list.Contains(sub)) list.Add(sub);
        }

        Marshal.Release(pT);
        return (list, 0, firstHr);
    }

    /// <summary>把媒体类型 GUID 说成人话。</summary>
    private static string DescribeTypes(List<Guid> types)
    {
        if (types.Count == 0) return "（无）";
        return string.Join(", ", types.Select(t =>
        {
            if (t == MF.MFVideoFormat_H264) return "H.264";
            if (t == new Guid("35327949-0000-0010-8000-00aa00389b71")) return "HEVC/H.265";
            if (t == new Guid("34363240-0000-0010-8000-00aa00389b71")) return "MPEG-4";
            if (t == new Guid("56555949-0000-0010-8000-00aa00389b71")) return "VP8";
            if (t == new Guid("31315652-0000-0010-8000-00aa00389b71")) return "VP9";
            if (t == new Guid("30315641-0000-0010-8000-00aa00389b71")) return "AV1";
            if (t == new Guid("d092d302-57db-11d3-8a5b-00c04fd9e6d3")) return "DV";
            if (t == new Guid("32515649-0000-0010-8000-00aa00389b71")) return "IV32";
            return t.ToString("N").Substring(0, 8);
        }));
    }

    private static bool HasH264(IMFActivate act)
    {
        int h = act.ActivateObject(MF.IID_IMFTransform, out IntPtr pT);
        if (h != 0 || pT == IntPtr.Zero) return false;
        var t = (IMFTransform)Marshal.GetObjectForIUnknown(pT);

        bool found = false;
        for (int i = 0; !found; i++)
        {
            int hh = t.GetOutputAvailableType(0, i, out IntPtr pType);
            if (hh != 0 || pType == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            if (mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) == 0 && sub == MF.MFVideoFormat_H264)
                found = true;
        }

        Marshal.Release(pT);
        return found;
    }

    // ICodecAPI 的 vtable：SetValue 是第 3 个方法（IUnknown 的 3 个之后）
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);

    /// <summary>取编码器的友好名字（MFT_FRIENDLY_NAME_Attribute）。</summary>
    private static string? ReadName(IMFActivate act)
    {
        // ⚠️ GUID 以前写的是 5d34d0d0-9b39-4370-a0e7-6e6e69c14d59 —— Windows SDK 里
        //    **根本没有这个 GUID**（mftransform.h 里 MFT_FRIENDLY_NAME_Attribute 是
        //    314ffbae-5b41-4c95-9c19-4e7d586face3），所以探针把所有编码器都报成「(无名)」。
        var g = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3"); // MFT_FRIENDLY_NAME_Attribute
        try
        {
            if (act is not IMFAttributes attrs) return null;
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

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetNameFn(IntPtr self, out IntPtr name);

    // ---- ICodecAPI 的属性读写 ----
    //
    // ⚠️ 以前这里是手搓 vtable 下标（SetValue=slot 3 / GetValue=slot 4），**是错的**：
    //    那两个槽位实际是 IsSupported / IsModifiable。所以探针一直报"设成功了"，
    //    实际一个属性都没设进去。现在改用官方的 Interop.ICodecAPI 声明 + 真 VARIANT。
    //
    // ICodecAPI::SetValue / GetValue 的值参数是 **VARIANT\***：
    //   vt(2 字节) + 3 个保留 ushort(6 字节) + 8 字节联合体 = 16 字节。

    private const short VT_UI4 = 19;
    private const short VT_I4 = 3;
    private const short VT_UI8 = 21;
    private const short VT_I8 = 20;
    private const int VariantSize = 16;
    private const int ValueOffset = 8;

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr pv);

    private static IntPtr AllocUi4(uint value)
    {
        IntPtr p = Marshal.AllocHGlobal(VariantSize);
        for (int i = 0; i < VariantSize; i++) Marshal.WriteByte(p, i, 0);
        Marshal.WriteInt16(p, 0, VT_UI4);
        Marshal.WriteInt32(p, ValueOffset, unchecked((int)value));
        return p;
    }

    private static int SetUi4(ICodecAPI api, Guid id, uint value)
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            p = AllocUi4(value);
            return api.SetValue(id, p);
        }
        catch (Exception ex)
        {
            Console.WriteLine("      (SetValue 调用异常: " + ex.Message + ")");
            return -1;
        }
        finally
        {
            if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
        }
    }

    private static int GetUi4(ICodecAPI api, Guid id, out uint value)
    {
        value = 0;
        IntPtr p = IntPtr.Zero;
        try
        {
            p = Marshal.AllocHGlobal(VariantSize);
            for (int i = 0; i < VariantSize; i++) Marshal.WriteByte(p, i, 0);

            int hr = api.GetValue(id, p);
            if (hr != 0) return hr;

            short vt = Marshal.ReadInt16(p, 0);
            value = vt switch
            {
                VT_UI4 => unchecked((uint)Marshal.ReadInt32(p, ValueOffset)),
                VT_I4 => unchecked((uint)Marshal.ReadInt32(p, ValueOffset)),
                VT_UI8 => unchecked((uint)Marshal.ReadInt64(p, ValueOffset)),
                VT_I8 => unchecked((uint)Marshal.ReadInt64(p, ValueOffset)),
                _ => 0,
            };
            if (vt is not (VT_UI4 or VT_I4 or VT_UI8 or VT_I8)) VariantClear(p);
            return hr;
        }
        catch (Exception ex)
        {
            Console.WriteLine("      (GetValue 调用异常: " + ex.Message + ")");
            return -1;
        }
        finally
        {
            if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
        }
    }
}
