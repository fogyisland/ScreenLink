using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 探测微软软件 H.264 编码器支持哪些 codec 属性（ICodecAPI）。
///
/// 用法：MfTest.exe codecapi
///
/// 目的：确认能不能用 <c>CODECAPI_AVEncCommonRateControlMode</c> 把编码器
/// 强制成 CBR —— 之前发现 <c>MF_MT_AVG_BITRATE</c> 只是"设定值"，
/// 实际输出码率远低于它（8 Mbps 设定 → 实测 3.6；24 Mbps 设定 → 实测 4.0）。
/// 如果能设 CBR，码率就能真的拉上去，画面就干净了。
/// </summary>
internal static class CodecApiProbe
{
    // 微软软件 H.264 编码器
    private static readonly Guid ClsidMsh264Encoder = new("6ca50344-051a-4ded-9779-a43305165e35");

    // 来自官方 codecapi.h
    private static readonly Guid AvEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid AvEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    private static readonly Guid AvEncCommonMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    private static readonly Guid AvEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid AvEncVideoContentType = new("66117aca-eb77-459d-930c-a48d9d0683fc");

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Guid iid = MF.IID_ICodecAPI;
        Guid clsid = ClsidMsh264Encoder;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1 /*CLSCTX_INPROC_SERVER*/, ref iid, out IntPtr pApi);
        Console.WriteLine($"CoCreateInstance(ICodecAPI) = 0x{hr:X8}");
        if (hr != 0 || pApi == IntPtr.Zero)
        {
            Console.WriteLine("  → 编码器不支持 ICodecAPI（只能靠媒体类型属性设码率）");
            return 1;
        }

        var api = (ICodecAPI)Marshal.GetObjectForIUnknown(pApi);
        try
        {
            Report(api, "AVEncCommonRateControlMode", AvEncCommonRateControlMode);
            Report(api, "AVEncCommonQuality", AvEncCommonQuality);
            Report(api, "AVEncCommonMaxBitRate", AvEncCommonMaxBitRate);
            Report(api, "AVEncCommonMeanBitRate", AvEncCommonMeanBitRate);
            Report(api, "AVEncVideoContentType", AvEncVideoContentType);

            Console.WriteLine();
            Console.WriteLine("=== 试着设成 CBR（RateControlMode = 0）===");
            var pv = PROPVARIANT.FromUInt(0);
            int hrSet = api.SetValue(AvEncCommonRateControlMode, IntPtr.Zero);   // 先试空指针，看返回码
            Console.WriteLine($"  SetValue(空) = 0x{hrSet:X8}");

            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT>());
            try
            {
                Marshal.StructureToPtr(pv, p, false);
                int hr2 = api.SetValue(AvEncCommonRateControlMode, p);
                Console.WriteLine($"  SetValue(RateControlMode=CBR) = 0x{hr2:X8}");
            }
            finally
            {
                Marshal.FreeHGlobal(p);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(api);
        }

        return 0;
    }

    private static void Report(ICodecAPI api, string name, Guid guid)
    {
        int supported = api.IsSupported(guid);
        int modifiable = api.IsModifiable(guid);
        Console.WriteLine($"  {name,-28} supported={supported == 0} modifiable={modifiable == 0}");
    }
}
