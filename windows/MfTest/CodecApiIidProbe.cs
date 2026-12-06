using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 诊断 ICodecAPI 的 IID 是否正确：直接用 QueryInterface 试探候选 IID。
/// </summary>
internal static class CodecApiIidProbe
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iidTransform = MF.IID_IMFTransform;

        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iidTransform, out IntPtr pTransform);
        Console.WriteLine($"CoCreateInstance -> 0x{hr:X8}");
        if (hr != 0) return;

        // 候选 IID
        var candidates = new (string Name, Guid Iid)[]
        {
            ("from win32metadata", new Guid("b4c70001-901d-31ce-a241-85dc8fa0bf41")),
        };
        var seen = new HashSet<Guid>();

        foreach (var (name, iid) in candidates)
        {
            if (seen.Add(iid))
            {
                IntPtr p = IntPtr.Zero;
                Guid iidCopy = iid;
                int q = Marshal.QueryInterface(pTransform, ref iidCopy, out p);
                Console.WriteLine($"  QueryInterface({name} {iid}) -> 0x{q:X8} ptr={(p == IntPtr.Zero ? "null" : "ok")}");
                if (p != IntPtr.Zero) Marshal.Release(p);
            }
        }

        // 直接列出该对象实现的接口（用 IID_ICodecAPI 试探若干已知 IID）
        Console.WriteLine("\n用 COM 的 IID 枚举不可行，改用 IMFTransform 的 GetAttributes 检查是否有 codec 相关属性。");

        // 检查 MFT 的 transform attributes（软件编码器会暴露 CODECAPI 属性名）
        var transform = Marshal.GetObjectForIUnknown(pTransform) as IMFTransform;
        if (transform is null) return;

        if (transform.GetAttributes(out IntPtr pAttrs) == 0 && pAttrs != IntPtr.Zero)
        {
            var attrs = Marshal.GetObjectForIUnknown(pAttrs) as IMFAttributes;
            if (attrs is not null && attrs.GetCount(out uint count) == 0)
            {
                Console.WriteLine($"MFT 属性数: {count}");
                for (uint i = 0; i < count && i < 40; i++)
                {
                    Guid key;
                    attrs.GetItemByIndex(i, out key, IntPtr.Zero);
                    uint len;
                    attrs.GetStringLength(key, out len);
                    string? val = null;
                    if (len > 0 && len < 256)
                    {
                        IntPtr buf = Marshal.AllocHGlobal((int)((len + 1) * 2));
                        try
                        {
                            if (attrs.GetString(key, buf, len + 1, out _) == 0)
                                val = Marshal.PtrToStringUni(buf);
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                    if (val is null)
                    {
                        ulong u;
                        val = attrs.GetUINT64(key, out u) == 0 ? $"UINT64={u}" : "(non-string)";
                    }
                    Console.WriteLine($"  [{i}] {key} = {val}");
                }
            }
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
