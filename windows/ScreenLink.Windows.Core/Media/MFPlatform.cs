using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;

namespace ScreenLink.Windows.Core.Media;

/// <summary>
/// Media Foundation 静态入口函数（P/Invoke 到 mfplat.dll）。
/// </summary>
public static class MFPlatform
{
    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMemoryBuffer(int cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, int cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFStartup(int Version, int dwFlags);

    /// <summary>
    /// MFTEnumEx：枚举指定类别的 MFT。
    /// 注意返回的 IMFActivate*** 是"指向 IMFActivate 指针数组的指针"，需手动逐项取值。
    /// </summary>
    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFTEnumEx(
        Guid guidCategory,
        int Flags,
        IntPtr pInputType,
        IntPtr pOutputType,
        out IntPtr pppMFTActivate,
        out int pnumMFTActivate);
}
