using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ScreenLink.Windows.Test;

/// <summary>
/// HID 设备查找 + root 设备节点创建的诊断工具。
///
/// 用法：
///   MfTest.exe hidlist    列出 HID 设备（两种枚举方式）
///   MfTest.exe devnode    试着创建 root\ScreenLinkVirtualHid 设备节点
/// </summary>
public static class HidListTest
{
    private const string HidInterfaceGuid = "4d1e55b2-f16f-11cf-88cb-001111000030";
    private const string HidClassGuid = "745a17a0-74d3-11d0-b6fe-00a0c90f57da";
    private const string SystemClassGuid = "4d36e97d-e325-11ce-bfc1-08002be10318";

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetClassDevsW")]
    private static extern IntPtr GetClassDevsByGuid(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);

    /// <summary>
    /// devcon 用的就是这个：**新建**一个可以加新设备的设备信息集。
    /// （<c>SetupDiGetClassDevs</c> 返回的是"已有设备"的集合，往里加新设备会失败。）
    /// </summary>
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiCreateDeviceInfoList", ExactSpelling = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA devInfoData, ref Guid classGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiEnumDeviceInfo", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDeviceInstanceIdW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        System.Text.StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiCreateDeviceInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfo, string className,
        string deviceName, IntPtr deviceDescription, uint creationFlags, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(
        uint installFunction, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDevice, ref HIDD_ATTRIBUTES attributes);

    // ------------------------------------------------------------------
    // hidlist
    // ------------------------------------------------------------------
    public static int Run()
    {
        Console.WriteLine("=== 方式 A：SetupDiGetClassDevs(接口 GUID, DIGCF_DEVICEINTERFACE) ===");
        ListInterfaces();

        Console.WriteLine();
        Console.WriteLine("=== 方式 B：SetupDiGetClassDevs(HIDClass, DIGCF_PRESENT) + 实例 ID 拼路径 ===");
        ListByInstanceId();

        return 0;
    }

    private static void ListInterfaces()
    {
        // ⭐ 关键：按**设备**逐个枚举接口。
        //    一次性枚举（devInfoData 传 NULL）时，SetupDiGetDeviceInterfaceDetail
        //    找不到对应的设备，会返回 ERROR_INVALID_USER_BUFFER(1784)。
        Guid cls = new(HidClassGuid);
        IntPtr devSet = GetClassDevsByGuid(ref cls, IntPtr.Zero, IntPtr.Zero, 0x2);
        if (devSet == IntPtr.Zero || devSet == new IntPtr(-1))
        {
            Console.WriteLine($"  SetupDiGetClassDevsW 失败，错误 {Marshal.GetLastWin32Error()}");
            return;
        }

        Guid hid = new(HidInterfaceGuid);
        int count = 0;
        try
        {
            for (uint d = 0; ; d++)
            {
                var devInfo = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devSet, d, ref devInfo)) break;

                var idb = new System.Text.StringBuilder(300);
                uint need;
                string instanceId = SetupDiGetDeviceInstanceIdW(devSet, ref devInfo, idb, (uint)idb.Capacity, out need)
                    ? idb.ToString() : "(?)";

                for (uint i = 0; ; i++)
                {
                    var ifData = new SP_DEVICE_INTERFACE_DATA
                    {
                        cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                    };

                    if (!SetupDiEnumDeviceInterfaces(devSet, ref devInfo, ref hid, i, ref ifData)) break;

                    uint required = 0;
                    SetupDiGetDeviceInterfaceDetailW(devSet, ref ifData, IntPtr.Zero, 0, out required, ref devInfo);
                    if (required == 0)
                    {
                        Console.WriteLine($"  [{instanceId}] 拿不到详情（required=0，错误 {Marshal.GetLastWin32Error()}）");
                        continue;
                    }

                    IntPtr buf = Marshal.AllocHGlobal((int)required);
                    try
                    {
                        uint req2;
                        if (!SetupDiGetDeviceInterfaceDetailW(devSet, ref ifData, buf, required, out req2, ref devInfo))
                        {
                            Console.WriteLine($"  [{instanceId}] 取详情失败，错误 {Marshal.GetLastWin32Error()}");
                            continue;
                        }

                        int cbPath = Marshal.ReadInt32(buf);
                        string path = Marshal.PtrToStringUni(buf + 4, (cbPath - 1) / 2) ?? "";
                        bool ours = path.Contains("vid_534c", StringComparison.OrdinalIgnoreCase)
                                 && path.Contains("pid_0001", StringComparison.OrdinalIgnoreCase);
                        Console.WriteLine($"  [{instanceId}] {(ours ? "★ 我们的设备 " : "")}{path}");
                        count++;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devSet);
        }

        Console.WriteLine($"  共找到 {count} 个 HID 设备接口");
    }

    private static void ListByInstanceId()
    {
        Guid cls = new(HidClassGuid);
        IntPtr devInfo = GetClassDevsByGuid(ref cls, IntPtr.Zero, IntPtr.Zero, 0x2);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
        {
            Console.WriteLine($"  SetupDiGetClassDevsW 失败，错误 {Marshal.GetLastWin32Error()}");
            return;
        }

        int total = 0, opened = 0;
        try
        {
            for (uint i = 0; ; i++)
            {
                var info = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfo, i, ref info)) break;
                total++;

                var idb = new System.Text.StringBuilder(300);
                uint need;
                if (!SetupDiGetDeviceInstanceIdW(devInfo, ref info, idb, (uint)idb.Capacity, out need)) continue;
                string instanceId = idb.ToString();

                string path = BuildHidPath(instanceId);
                if (path is null) continue;

                var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h.IsInvalid)
                {
                    h.Dispose();
                    continue;
                }

                var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                bool ok = HidD_GetAttributes(h, ref attr);
                h.Dispose();
                opened++;
                Console.WriteLine($"  ✓ {instanceId}   VID={attr.VendorID:X4} PID={attr.ProductID:X4} attrs={(ok ? "ok" : "失败")}");
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        Console.WriteLine($"  HIDClass 设备 {total} 个，其中 {opened} 个能打开");
    }

    /// <summary>
    /// 由设备实例 ID 拼出 HID 设备路径。
    ///
    /// 例：<c>USB\VID_0573&amp;PID_1573&amp;MI_03\6&amp;23293061&amp;0&amp;0003</c>
    ///   → <c>\\?\HID#VID_0573&amp;PID_1573&amp;MI_03#6&amp;23293061&amp;0&amp;0003#{4D1E55B2-...}</c>
    /// </summary>
    public static string? BuildHidPath(string instanceId)
    {
        int slash = instanceId.IndexOf('\\');
        if (slash < 0) return null;
        string rest = instanceId[(slash + 1)..].Replace('\\', '#');
        if (rest.Length == 0) return null;
        return $@"\\?\HID#{rest}#{{{HidInterfaceGuid}}}";
    }

    // ------------------------------------------------------------------
    // devnode
    // ------------------------------------------------------------------
    public static int CreateDevNode()
    {
        string[] names =
        {
            "Root\\ScreenLinkVirtualHid",
            "Root\\VID_SCREENLINK&PID_0001",
            "root\\ScreenLinkVirtualHid",
            "ScreenLinkVirtualHid",
        };
        string[] classes = { "System", "HIDClass" };
        string[] classGuids =
        {
            "4d36e97d-e325-11ce-bfc1-08002be10318",
            "745a17a0-74d3-11d0-b6fe-00a0c90f57da",
        };

        foreach (string name in names)
        {
            for (int c = 0; c < classes.Length; c++)
            {
                string r = TryCreate(name, classes[c], classGuids[c]);
                Console.WriteLine($"  {name}  class={classes[c]}  ->  {r.Trim()}");
            }
        }
        return 0;
    }

    private static string TryCreate(string devId, string className, string classGuidStr)
    {
        Guid cls = new(classGuidStr);
        IntPtr cp = Marshal.AllocHGlobal(16);
        Marshal.Copy(cls.ToByteArray(), 0, cp, 16);
        IntPtr devInfo = SetupDiCreateDeviceInfoList(cp, IntPtr.Zero);
        Marshal.FreeHGlobal(cp);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return $"SetupDiCreateDeviceInfoList failed {Marshal.GetLastWin32Error()}";

        try
        {
            var info = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfoW(devInfo, ref info, className, devId,
                                         IntPtr.Zero, 0x00000001, IntPtr.Zero))
                return $"create failed 0x{Marshal.GetLastWin32Error():X8}";

            info.cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>();
            if (!SetupDiCallClassInstaller(0x19, devInfo, ref info))
                return $"REGISTER failed 0x{Marshal.GetLastWin32Error():X8}";
            if (!SetupDiCallClassInstaller(0x20, devInfo, ref info))
                return $"INSTALL failed 0x{Marshal.GetLastWin32Error():X8}";

            var idb = new System.Text.StringBuilder(300);
            uint need;
            if (SetupDiGetDeviceInstanceIdW(devInfo, ref info, idb, (uint)idb.Capacity, out need))
                return $"OK, instance = {idb}";
            return "OK (no instance id)";
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
    }
}
