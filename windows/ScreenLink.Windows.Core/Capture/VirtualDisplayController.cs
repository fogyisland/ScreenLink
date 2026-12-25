using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>
/// 虚拟显示器（IddCx 间接显示驱动，如随附的 MttVDD）的**分辨率**控制。
///
/// 为什么需要它
/// ------------
/// 平板是 3048×2032，而虚拟屏默认只给 1920×1080 → 画面被放大 1.59 倍，看着发糊。
/// 想在平板上得到 1:1 像素，虚拟屏本身就得是平板的原生分辨率。
///
/// 怎么改（2026-12-24 实测有效）
/// ---------------------------
/// 1. 驱动宣告的模式**来自** <c>C:\VirtualDisplayDriver\vdd_settings.xml</c> 的
///    <c>&lt;resolutions&gt;</c> 列表（实测：列表里有什么，<c>EnumDisplaySettings</c> 就报什么）；
/// 2. 目标模式**已经在列表里** → 直接 <c>ChangeDisplaySettingsEx</c> 切，
///    **不用重启设备**（最快，实测 2560×1600 一秒就切过去了）；
/// 3. 目标模式**不在列表里** → 往 xml 里加一条 → **重启虚拟屏设备节点**（驱动重新读文件）
///    → 再切模式。
///
/// ⚠️ 第 3 步有两个坑（都实测撞过）：
///
/// * **设备名会变**：重启设备节点后 <c>\\.\DISPLAY10</c> 变成 <c>\\.\DISPLAY11</c>。
///   所以"哪块是副屏"必须认 <b>DeviceId</b>（<c>Root\MttVDD</c>），**不能认设备名**；
/// * **采集会失败几秒**：设备被重启 → DXGI 采集必然失败 → 代理会以为"采集停滞"而自杀重启
///   （实测连着重启 3 次）。所以调用方要同时给
///   <see cref="LinkSessionRunner.CaptureStallGraceUntil"/> 一个宽限期。
///
/// ⚠️ 重启设备节点需要管理员权限 —— 只有代理（SYSTEM 身份）做得到，界面进程不行。
/// </summary>
public static class VirtualDisplayController
{
    /// <summary>虚拟屏驱动的设置文件（决定它宣告哪些分辨率）。</summary>
    public const string SettingsFilePath = @"C:\VirtualDisplayDriver\vdd_settings.xml";

    /// <summary>虚拟屏驱动的硬件 ID 片段（认它是哪块屏用）。</summary>
    public const string VirtualDeviceIdHint = "MttVDD";

    /// <summary>显示类设备的 GUID（用来找"虚拟显示器"这个设备节点）。</summary>
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    private const uint CM_DISABLE_PERSISTENT = 0x00000001;
    private const uint CM_ENABLE_PERSISTENT = 0x00000002;
    private const uint CM_PROBES_PERSISTENT = 0x00000008;

    // ------------------------------------------------------------------
    // 找屏
    // ------------------------------------------------------------------

    /// <summary>
    /// 找到那块虚拟显示器。
    ///
    /// 优先按 <paramref name="deviceIdHint"/>（比如 <c>Root\MttVDD</c>）匹配 ——
    /// 设备名会变，**只有 DeviceId 稳定**。
    /// </summary>
    public static DisplayInfo? FindVirtualDisplay(string? deviceIdHint = null)
        => DisplayTopologyManager.PickVirtualDisplay(ScreenCapture.ListDisplays(), deviceIdHint);

    // ------------------------------------------------------------------
    // 应用分辨率
    // ------------------------------------------------------------------

    /// <summary>
    /// 把虚拟屏切到指定分辨率（必要时先改驱动设置并重启设备节点）。
    ///
    /// 返回 false 时 <paramref name="detail"/> 里带原因（人话）。
    /// </summary>
    public static bool TryApplyResolution(int width, int height, int hz,
                                          string? deviceIdHint, out string detail)
    {
        detail = "";

        if (width <= 0 || height <= 0)
        {
            detail = $"分辨率参数不对（{width}×{height}）";
            return false;
        }

        DisplayInfo? dev = FindVirtualDisplay(deviceIdHint);
        if (dev is null)
        {
            detail = "没找到虚拟显示器（驱动没装？）";
            return false;
        }

        // ① 模式已经在驱动宣告的列表里 → 直接切（不用重启设备，最快）
        (bool ok, string msg) = DisplayModes.SetForDevice(dev.DeviceName, width, height, hz);
        if (ok)
        {
            detail = msg;
            return true;
        }

        // ② 不在列表里 → 改设置文件 + 重启设备节点 + 再切
        if (!TryPatchSettings(width, height, hz, out string patchDetail))
        {
            detail = patchDetail;
            return false;
        }

        if (!TryRestartDisplayDevice(dev, out string restartDetail))
        {
            detail = restartDetail;
            return false;
        }

        // 设备重启要等它重新枚举出来（实测 ~5 秒）。
        // ⚠️ **每次重启设备名都会变**（DISPLAY25 → DISPLAY26 → …），
        //    所以必须**每轮都重新找一次**那块屏 —— 用旧名字查模式必然查不到。
        DisplayInfo? dev2 = null;
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(500);
            DisplayInfo? cur = FindVirtualDisplay(deviceIdHint);
            if (cur is null) continue;
            dev2 = cur;

            // 驱动重新读设置文件 + 重新枚举模式要几秒（实测 2~5 秒）
            if (DisplayModes.HasMode(cur.DeviceName, width, height, hz)) break;
        }

        if (dev2 is null)
        {
            detail = "重启虚拟屏设备后没找到它（驱动可能没起来）";
            return false;
        }

        // ⚠️ 关键：**重启后驱动自己就以设置文件的第一项起来了**（实测 2880×1800）。
        //    这时它已经是目标分辨率 —— 不用再"切"（切会失败：驱动刚起来还没宣告完）。
        (int curW, int curH, _) = DisplayModes.CurrentModeOf(dev2.DeviceName);
        if (curW == width && curH == height)
        {
            detail = $"虚拟屏已是 {width}×{height}（已重启虚拟屏设备）";
            return true;
        }

        (bool ok2, string msg2) = DisplayModes.SetForDevice(dev2.DeviceName, width, height, hz);
        detail = ok2
            ? $"{msg2}（已重启虚拟屏设备）"
            : $"{msg2}（已重启虚拟屏设备）";
        return ok2;
    }

    // ------------------------------------------------------------------
    // 改驱动设置文件
    // ------------------------------------------------------------------

    /// <summary>
    /// 往 <c>vdd_settings.xml</c> 的 <c>&lt;resolutions&gt;</c> 里加一条分辨率。
    ///
    /// 插在**最前面**：驱动重启后仍会以列表第一项作为默认模式，
    /// 插前面等于"顺带把它设成默认"。
    /// </summary>
    public static bool TryPatchSettings(int width, int height, int hz, out string detail)
    {
        detail = "";

        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                detail = $"找不到虚拟屏驱动的设置文件（{SettingsFilePath}）";
                return false;
            }

            string text = File.ReadAllText(SettingsFilePath, Encoding.UTF8);

            // 已经有同尺寸的就不重复加
            if (text.Contains($"<width>{width}</width>") &&
                text.Contains($"<height>{height}</height>"))
            {
                detail = $"{width}×{height} 已在驱动支持列表里";
                return true;
            }

            int idx = text.IndexOf("<resolutions>", StringComparison.Ordinal);
            if (idx < 0)
            {
                detail = "设置文件里没有 <resolutions> 段，格式不对";
                return false;
            }

            int insertAt = idx + "<resolutions>".Length;
            // 兼容 \r\n / \n 两种换行
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            string block = nl
                + "        <resolution>" + nl
                + $"            <width>{width}</width>" + nl
                + $"            <height>{height}</height>" + nl
                + $"            <refresh_rate>{hz}</refresh_rate>" + nl
                + "        </resolution>" + nl;

            string updated = text.Insert(insertAt, block);

            // 原子写（先 .tmp 再改名）—— 驱动随时可能在读这个文件
            string tmp = SettingsFilePath + ".tmp";
            File.WriteAllText(tmp, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, SettingsFilePath, overwrite: true);

            detail = $"已在驱动设置里加入 {width}×{height}@{hz}";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"改虚拟屏驱动设置失败：{ex.Message}";
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 重启设备节点
    // ------------------------------------------------------------------

    /// <summary>
    /// 重启虚拟显示器的设备节点（禁用 → 启用），让驱动重新读设置文件。
    ///
    /// ⚠️ 需要管理员权限（代理是 SYSTEM，够）。
    /// ⚠️ 重启后**设备名会变**（\\.\DISPLAY10 → \\.\DISPLAY11）—— 认屏要认 DeviceId。
    ///
    /// ⚠️ 为什么用 <c>pnputil /restart-device</c> 而不是 CM_Disable_DevNode：
    ///    这块屏是**软件设备节点**（ROOT\DISPLAY\0000），CM_Disable_DevNode 对它无效
    ///    （返回 CR_NO_SUCH_DEVNODE = 5，提权也没用）；devcfg.dll 的 DiDisableDevice
    ///    在这台机器上又没有。实测 pnputil 一条命令就能重启成功。
    /// </summary>
    public static bool TryRestartDisplayDevice(DisplayInfo virtualDisplay, out string detail)
    {
        detail = "";

        string? instanceId = FindDisplayDeviceInstanceId(virtualDisplay);
        if (instanceId is null)
        {
            detail = "找不到虚拟显示器的设备节点（没法重启它）";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = "/restart-device \"" + instanceId + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                detail = "启动 pnputil 失败";
                return false;
            }

            string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit(30000);

            if (proc.ExitCode != 0)
            {
                detail = $"pnputil 重启虚拟屏设备失败（exit={proc.ExitCode}）：{output.Trim()}";
                return false;
            }

            detail = $"已重启虚拟屏设备（{instanceId}）";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"重启虚拟屏设备失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 找到显示类里那块虚拟显示器的设备节点实例 id（形如 <c>ROOT\DISPLAY\0000</c>）。
    ///
    /// ⚠️ 显示类的设备节点和适配器（<c>Root\MttVDD</c>）**不是同一个** ——
    /// 实测能禁用/启用的是前者（<c>ROOT\DISPLAY\0000</c>）。
    ///
    /// ⚠️ 匹配方式：**按设备名（friendly name）匹配**，不能用
    ///    <c>EnumDisplayDevices</c> 的下标 —— 那个下标是**适配器**的下标，
    ///    跟显示类设备的枚举顺序对不上（踩过：下标匹配永远找不到设备）。
    /// </summary>
    private static string? FindDisplayDeviceInstanceId(DisplayInfo virtualDisplay)
    {
        Guid classGuid = Guid.Parse(DisplayClassGuid);
        IntPtr devInfoSet = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero,
                                                  IntPtr.Zero, DigcfPresent);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return null;

        try
        {
            string? adapterMatch = null;

            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, i, ref data)) break;

                string friendly = GetDeviceRegistryString(devInfoSet, ref data, SpdrpFriendlyName);
                string hardware = GetDeviceRegistryString(devInfoSet, ref data, SpdrpHardwareId);

                bool isVirtual =
                    friendly.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase) ||
                    hardware.Contains(VirtualDeviceIdHint, StringComparison.OrdinalIgnoreCase);

                if (!isVirtual) continue;

                var idBuf = new StringBuilder(300);
                if (!SetupDiGetDeviceInstanceIdW(devInfoSet, ref data, idBuf, (uint)idBuf.Capacity, out _))
                    continue;

                string instanceId = idBuf.ToString();

                // ⚠️ 显示类里有**两个**节点跟虚拟屏有关：
                //    适配器（ROOT\MTTVDD…）和它下面的显示器（ROOT\DISPLAY\0000）。
                //    实测能禁用/启用的是**后者**（前者报 CR_NO_SUCH_DEVNODE = 5）。
                if (instanceId.StartsWith(@"ROOT\DISPLAY\", StringComparison.OrdinalIgnoreCase))
                    return instanceId;

                adapterMatch ??= instanceId;
            }

            return adapterMatch;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return null;
    }

    /// <summary>读设备的某个注册表字符串属性（SPDRP_FRIENDLYNAME / SPDRP_HARDWAREID）。</summary>
    private static string GetDeviceRegistryString(
        IntPtr devInfoSet, ref SP_DEVINFO_DATA data, uint property)
    {
        try
        {
            uint required = 0;
            SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref data, property, IntPtr.Zero,
                                              null, 0, out required);
            if (required == 0) return "";

            var buf = new byte[required];
            if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref data, property, IntPtr.Zero,
                                                   buf, required, out _))
                return "";

            // REG_SZ / REG_MULTI_SZ：以 '\0' 结尾的 UTF-16
            return Encoding.Unicode.GetString(buf).TrimEnd('\0').Replace('\0', ' ');
        }
        catch
        {
            return "";
        }
    }

    // ------------------------------------------------------------------
    // interop
    // ------------------------------------------------------------------

    private const uint DigcfPresent = 0x00000002;

    /// <summary>SPDRP_HARDWAREID（读设备的硬件 ID 列表）。</summary>
    private const uint SpdrpHardwareId = 0x00000001;

    /// <summary>SPDRP_FRIENDLYNAME（读设备名，如 "Virtual Display Driver"）。</summary>
    private const uint SpdrpFriendlyName = 0x0000000C;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW",
        ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator,
                                                    IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiEnumDeviceInfo",
        ExactSpelling = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex,
                                                     ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInstanceIdW",
        ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr deviceInfoSet,
                                                           ref SP_DEVINFO_DATA deviceInfoData,
                                                           StringBuilder deviceInstanceId,
                                                           uint deviceInstanceIdSize,
                                                           out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceRegistryPropertyW",
        ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr deviceInfoSet,
                                                                ref SP_DEVINFO_DATA deviceInfoData,
                                                                uint property,
                                                                IntPtr propertyBuffer,
                                                                byte[] propertyBufferData,
                                                                uint propertyBufferSize,
                                                                out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiDestroyDeviceInfoList",
        ExactSpelling = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum,
                                                  ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Disable_DevNode(string pDeviceInstance, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Enable_DevNode(string pDeviceInstance, uint ulFlags);
}
