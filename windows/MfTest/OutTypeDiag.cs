using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>检查软件 H.264 编码器输出媒体类型上的全部属性。</summary>
internal static class OutTypeDiag
{
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        Guid clsid = new Guid("6ca50344-051a-4ded-9779-a43305165e35");
        Guid iid = MF.IID_IMFTransform;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pTransform);
        Console.WriteLine($"CoCreateInstance -> 0x{hr:X8}");
        if (hr != 0) return;

        var transform = (IMFTransform)Marshal.GetObjectForIUnknown(pTransform);

        for (int i = 0; ; i++)
        {
            int h = transform.GetOutputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            Console.WriteLine($"\n=== 输出类型 #{i}: subtype={sub} ===");
            DumpAttrs(mt);
        }

        // 枚举输入类型
        for (int i = 0; ; i++)
        {
            int h = transform.GetInputAvailableType(0, i, out IntPtr pType);
            if (h != 0 || pType == IntPtr.Zero) break;
            var mt = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
            if (mt is null) continue;
            mt.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub);
            Console.WriteLine($"\n=== 输入类型 #{i}: subtype={sub} ===");
            DumpAttrs(mt);
        }
    }

    private static void DumpAttrs(IMFMediaType mt)
    {
        if (mt.GetCount(out uint count) != 0) return;
        for (uint i = 0; i < count; i++)
        {
            Guid key;
            mt.GetItemByIndex(i, out key, IntPtr.Zero);

            string val = "(?)";
            if (mt.GetUINT32(key, out uint u32) == 0) val = $"UINT32={u32}";
            else if (mt.GetUINT64(key, out ulong u64) == 0) val = $"UINT64={u64}";
            else if (mt.GetGUID(key, out Guid g) == 0) val = $"GUID={g}";
            else if (mt.GetStringLength(key, out uint len) == 0 && len > 0 && len < 256)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)((len + 1) * 2));
                try
                {
                    if (mt.GetString(key, buf, len + 1, out _) == 0)
                        val = $"\"{Marshal.PtrToStringUni(buf)}\"";
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            else if (mt.GetBlobSize(key, out uint blobSize) == 0)
                val = $"BLOB({blobSize} 字节)";

            Console.WriteLine($"   {key} = {val}");
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
}
