using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ScreenLink.Windows.Core.Input;

/// <summary>
/// 驱动安装结果。文案是机器可读的**代码 + 细节**，
/// 由界面层决定怎么翻译（Core 没有多语言，见 docs 里的约定）。
/// </summary>
public enum DriverInstallError
{
    /// <summary>成功。</summary>
    None = 0,

    /// <summary>找不到驱动包（<c>vhf\screenlinkhidumdf.inf</c> 不在程序目录里）。</summary>
    InfMissing,

    /// <summary>INF 里读不出 Class GUID / 类名（INF 坏了）。</summary>
    InfUnreadable,

    /// <summary>创建设备信息元素失败（<c>SetupDiCreateDeviceInfo</c>）。</summary>
    DeviceCreateFailed,

    /// <summary>把元素变成真实 devnode 失败（<c>DIF_REGISTERDEVICE</c>）。</summary>
    DeviceRegisterFailed,

    /// <summary>装驱动失败（<c>UpdateDriverForPlugAndPlayDevices</c>）。</summary>
    DriverUpdateFailed,

    /// <summary>
    /// 卸载时设备节点删不掉（<c>DIF_REMOVE</c> 失败，通常是没有管理员权限，
    /// 或者设备正被别的进程占用）。
    ///
    /// ⚠️ 这个值必须存在：以前 <c>Remove()</c> 无条件返回成功，
    ///    删除失败时界面照样显示"已卸载"，而设备还好好地在跑 ——
    ///    用户以为卸掉了，实际什么都没做。
    /// </summary>
    DeviceRemoveFailed,

    /// <summary>权限不足（需要管理员）。</summary>
    AccessDenied,

    /// <summary>拉不起提权进程（找不到 exe 路径等）。</summary>
    WorkerLaunchFailed,

    /// <summary>用户在 UAC 里点了「否」。</summary>
    UacCancelled,

    /// <summary>其它异常。</summary>
    Unknown,
}

/// <summary>驱动安装 / 卸载的返回值。</summary>
public sealed record DriverInstallResult(
    bool Success,
    DriverInstallError Error,
    string Detail = "")
{
    public static readonly DriverInstallResult Ok = new(true, DriverInstallError.None);

    /// <summary>需要重启才生效（<c>UpdateDriverForPlugAndPlayDevices</c> 的 reboot 标志）。</summary>
    public bool RebootRequired { get; init; }
}

/// <summary>
/// 虚拟 HID 驱动的**安装 / 卸载 / 查询**。
///
/// # 为什么自己实现，不用 devcon
///
/// 以前安装器和界面都是"把 <c>vhf\*.inf</c> 拷到 <c>{app}\vhf</c>"就完事 ——
/// 文件在位、但**设备节点没建、驱动没进 DriverStore**，
/// 所以虚拟 HID 永远显示"未安装"，用户以为程序坏了。
///
/// 修的时候本能是"在安装器里调 <c>devcon install</c>"，但 devcon 有两个问题：
///
/// <list type="bullet">
/// <item><description>
///   <b>它不是系统自带工具。</b> 要打进安装包（约 1 MB），而且 WDK 授权对再分发有限制。
/// </description></item>
/// <item><description>
///   <b>界面（绿色版 / <c>UP\Windows</c>）里根本没有它。</b>
///   绿色版是"解压即用"，用户不会为了装驱动去装整个 WDK。
/// </description></item>
/// </list>
///
/// 所以这里把 devcon <c>cmdInstall</c> 的两步直接搬过来（源码见
/// <c>setup\devcon\cmds.cpp</c>，那是权威实现）：
///
/// <code>
/// 1. SetupDiGetINFClass        → 从 INF 里读 Class GUID + 类名
/// 2. SetupDiCreateDeviceInfoList + SetupDiCreateDeviceInfo
///    + SetupDiSetDeviceRegistryProperty(SPDRP_HARDWAREID)
///    + SetupDiCallClassInstaller(DIF_REGISTERDEVICE)   → 建出 Root\ScreenLinkHid 节点
/// 3. UpdateDriverForPlugAndPlayDevices(newdev.dll, ...)
///    → 把 INF 发布进 DriverStore 并绑定到该节点（= devcon 的 "update"）
/// </code>
///
/// 第 3 步是关键：<c>DIF_REGISTERDEVICE</c> 只建出一个"没有驱动"的空壳设备，
/// 不调 UpdateDriver 的话设备管理里会显示黄叹号（代码 28）。
///
/// # 权限
///
/// 整条链路都要**管理员**（设备安装是系统级操作）。
/// 未提权时 <see cref="InstallAsync"/> 会拉起自己的提权子进程
/// （<c>ScreenLink.exe --install-hid-worker --out &lt;文件&gt;</c>），
/// 和装服务用的是同一套模式（见 <c>ServiceInstaller</c>）。
/// 安装器（Inno Setup）本来就在管理员身份下跑，直接调
/// <c>--install-hid-worker</c> 即可，不用再弹一次 UAC。
/// </summary>
public static class VirtualHidDriverInstaller
{
    /// <summary>设备硬件 ID（INF 的 <c>[Standard.NTamd64]</c> 里写的就是这个）。</summary>
    public const string HardwareId = @"Root\ScreenLinkHid";

    /// <summary>驱动包里的 INF 文件名（**全小写**，DriverStore 里也存成小写）。</summary>
    public const string InfFileName = "screenlinkhidumdf.inf";

    /// <summary>提权子进程的参数。和 <c>--install-service-worker</c> 并列。</summary>
    public const string WorkerArg = "--install-hid-worker";

    /// <summary>卸载时 <c>pnputil</c> 用的 INF 名（= <see cref="InfFileName"/>）。</summary>
    private const uint DicdGenerateId = 0x00000001;
    private const uint DifRegisterDevice = 0x00000019;
    private const uint DifRemove = 0x00000005;
    private const uint InstallFlagForce = 0x00000001;
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfAllClasses = 0x00000004;
    private const uint SpdrpHardwareId = 0x00000001;

    /// <summary><c>SetupUninstallOEMInf</c> 的 <c>SUOI_FORCEDELETE</c>（设备还在用也删）。</summary>
    private const uint SuoiForceDelete = 0x00000001;

    /// <summary><c>SP_REMOVEDEVICE_PARAMS.Scope</c>：设备属于全局（不是某个硬件配置）。</summary>
    private const uint DicsFlagGlobal = 0x00000001;

    // ─────────────────────────────────────────────────────────────
    // 查询（普通用户权限就能做）
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 设备节点在不在（<b>不看</b>驱动有没有在跑）。
    ///
    /// ⚠️ 必须按 <b>硬件 ID</b> 匹配，不能按实例 ID：
    ///    root 枚举的设备实例 ID 是 <c>ROOT\HIDCLASS\0000</c> ——
    ///    里面既没有 <c>ScreenLink</c> 也没有 VID/PID，
    ///    想知道"是不是我们的"只能读 <c>SPDRP_HARDWAREID</c>
    ///    （值是 <c>Root\ScreenLinkHid</c>）。
    /// </summary>
    public static bool IsDevicePresent()
    {
        return FindDeviceInstanceId() is not null;
    }

    /// <summary>设备节点存在、并且驱动**已经加载**(不是黄色叹号)。</summary>
    public static bool IsDriverRunning()
    {
        string? instanceId = FindDeviceInstanceId();
        if (instanceId is null) return false;

        // ⚠️ CONFIGRET 是 ULONG，**0 = CR_SUCCESS**（不是 bool！）。
        //    以前把这两个声明成 bool，Marshal 把 0 翻成 false，
        //    于是"驱动好好的"也被判成"没加载" → 界面永远显示未安装。
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, 0 /* CM_LOCATE_DEVNODE_NORMAL */) != 0)
            return false;

        if (CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) != 0)
            return false;

        // status 位（cfg.h 里的定义，别凭印象写）：
        //   DN_DRIVER_LOADED = 0x00000002   ← 驱动已加载
        //   DN_STARTED       = 0x00000008   ← 设备已启动
        //   DN_MOVED         = 0x00000800   ← 不是 0x800！以前就是在这里写错，
        //                                     拿 DN_MOVED 当"已加载"→ 永远判 false
        //   problem  = CM_PROB_NONE (0) = 没有黄叹号
        const uint DnDriverLoaded = 0x00000002;
        const uint DnStarted = 0x00000008;
        return (status & DnDriverLoaded) != 0
            && (status & DnStarted) != 0
            && problem == 0;
    }

    /// <summary>
    /// 找程序目录里的驱动包位置；没有就返回 null。
    ///
    /// 打包布局：绿色版 / 安装版的驱动包都放在 <c>&lt;程序目录&gt;\vhf\</c>
    /// （目录名是历史包袱 —— 改名前叫 VHF，现在内容是 mshidumdf 路线。
    /// 见 <c>tools\build-up.ps1</c> 和 <c>installer\ScreenLink.iss</c> 里的注释）。
    /// </summary>
    public static string? FindInfPath()
    {
        string baseDir = AppContext.BaseDirectory;

        foreach (string candidate in new[]
                 {
                     Path.Combine(baseDir, "vhf", InfFileName),
                     Path.Combine(baseDir, InfFileName),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }

        // 开发态兜底：从 bin\Release\net8.0-windows\win-x64\ 往上找仓库里的 ScreenLink.VirtualHidUmdf\out\
        try
        {
            var dir = new DirectoryInfo(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            {
                string devOut = Path.Combine(dir.FullName, "windows", "ScreenLink.VirtualHidUmdf", "out", InfFileName);
                if (File.Exists(devOut)) return devOut;
            }
        }
        catch { }

        return null;
    }

    /// <summary>驱动包是否就位（inf + dll + cat 三件齐）。</summary>
    public static bool IsPackagePresent()
    {
        string? inf = FindInfPath();
        if (inf is null) return false;

        string dir = Path.GetDirectoryName(inf)!;
        return File.Exists(Path.Combine(dir, "ScreenLinkHidUmdf.dll"))
            && File.Exists(Path.Combine(dir, "ScreenLinkHidUmdf.cat"));
    }

    // ─────────────────────────────────────────────────────────────
    // 安装（需要管理员）
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 安装/升级驱动。**直接干**（调用方必须已经是管理员）。
    ///
    /// 提权逻辑在 <see cref="InstallAsync"/>；这个给提权子进程和安装器用。
    /// </summary>
    public static DriverInstallResult Install(IProgress<string>? progress = null)
    {
        void Say(string m) => progress?.Report(m);

        string? infPath = FindInfPath();
        if (infPath is null)
        {
            return new DriverInstallResult(false, DriverInstallError.InfMissing,
                $"在 {Path.Combine(AppContext.BaseDirectory, "vhf", InfFileName)} 找不到驱动包");
        }

        string pkgDir = Path.GetDirectoryName(infPath)!;
        if (!File.Exists(Path.Combine(pkgDir, "ScreenLinkHidUmdf.dll")))
        {
            return new DriverInstallResult(false, DriverInstallError.InfMissing,
                $"驱动包不完整：缺少 {Path.Combine(pkgDir, "ScreenLinkHidUmdf.dll")}");
        }

        Say($"驱动包: {infPath}");

        // ---- 0. 确保驱动包签名被本机受信任的根证书链认可 ----
        //
        // 实测（setupapi.dev.log）：在非原始构建机上安装测试签名的 UMDF 驱动时，
        // 若根 CA 证书未安装到 LocalMachine\Root（或原驱动包只带了叶子签名、根 CA
        // .cer 未随包分发），DriverStore 校验会直接报：
        //   0x800B0109 (CERT_E_UNTRUSTEDROOT) / 0x800B010A (CERT_E_CHAINING)
        // 并拒绝导入（UpdateDriverForPlugAndPlayDevices 失败）。
        //
        // 处理顺序：
        //   1) 当前 .cat 已链到 LocalMachine\Root → 确保发布者在 TrustedPublisher，直接安装
        //   2) 同目录有配套 .cer 或 .cat 内嵌了根 CA → 自动导入 LocalMachine\Root + TrustedPublisher
        //   3) 两者都没有（历史构建包丢了根 CA）→ 生成本机两级自签证书（根 CA + 代码签名叶子），
        //      在临时目录重签 DLL、重建 Catalog v2 并签名，安装根 CA 与发布者证书后再装驱动
        string effectiveInfPath = infPath;
        string? tempStageDir = null;
        try
        {
            var trustErr = EnsurePackageTrustedAndPrepared(
                infPath, Say, out effectiveInfPath, out tempStageDir);
            if (trustErr is not null)
                return trustErr;

            // ---- 1. 从 INF 读 Class GUID / 类名 ----
            var classGuid = Guid.Empty;
            var className = new StringBuilder(64);
            if (!SetupDiGetINFClassW(effectiveInfPath, ref classGuid, className, (uint)className.Capacity, out _))
            {
                int err = Marshal.GetLastWin32Error();
                return new DriverInstallResult(false, DriverInstallError.InfUnreadable,
                    $"SetupDiGetINFClass 失败, err=0x{(uint)err:X8} ({err})");
            }

            Say($"INF 类={className} GUID={classGuid}");

            // ---- 2. 设备节点：已有就复用，没有才建 ----
            //
            // ⚠️ devcon 是先盲目 CreateDeviceInfo 再 Update。那会导致
            //    同一台机器上出现**多个** Root\ScreenLinkHid 节点（每装一次多一个），
            //    平板那边就会看到好几块"虚拟键盘"。这里先查重。
            bool created = false;
            if (FindDeviceInstanceId() is null)
            {
                if (!TryCreateRootDevice(classGuid, className.ToString(), out DriverInstallResult? fail))
                    return fail!;

                created = true;
                Say("已创建 Root\\ScreenLinkHid 设备节点");
            }
            else
            {
                Say("设备节点已存在，直接更新驱动");
            }

            // ---- 3. 把 INF 发布进 DriverStore 并绑定到设备 ----
            //
            // 这一步 = devcon 的 "update"。没有它，第 2 步建出来的只是个空壳。
            progress?.Report("把驱动发布到 DriverStore…");
            if (!UpdateDriverForPlugAndPlayDevicesW(
                    IntPtr.Zero, HardwareId, effectiveInfPath, InstallFlagForce, out bool reboot))
            {
                int err = Marshal.GetLastWin32Error();

                // 更新失败时，如果我们刚建了节点，把它删掉 ——
                // 否则留一个永远黄叹号的设备在设备管理器里，用户会当成"装坏了"。
                if (created) TryRemoveDevice();

                return new DriverInstallResult(false,
                    err == 5 ? DriverInstallError.AccessDenied : DriverInstallError.DriverUpdateFailed,
                    FormatUpdateDriverError(err)) { RebootRequired = reboot };
            }

            Say("驱动已安装并绑定到设备");

            // ---- 4. 等设备真的起来（驱动加载是异步的）----
            //
            // 装完立刻读 IsDriverRunning 会有几百毫秒的窗口读不到，
            // 界面那边就会显示"未安装"，用户又要再点一次。
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (IsDriverRunning()) break;
                Thread.Sleep(200);
            }

            bool running = IsDriverRunning();
            Say(running ? "设备已启动" : "设备已安装，但驱动尚未加载完成（可能稍后生效）");

            return new DriverInstallResult(true, DriverInstallError.None) { RebootRequired = reboot };
        }
        finally
        {
            if (tempStageDir is not null)
            {
                try { Directory.Delete(tempStageDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>
    /// 建 root 枚举设备节点（devcon <c>cmdInstall</c> 的 1~3 步）。
    /// </summary>
    private static bool TryCreateRootDevice(Guid classGuid, string className, out DriverInstallResult? fail)
    {
        fail = null;

        IntPtr devInfoSet = SetupDiCreateDeviceInfoListW(ref classGuid, IntPtr.Zero);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            fail = new DriverInstallResult(false,
                err == 5 ? DriverInstallError.AccessDenied : DriverInstallError.DeviceCreateFailed,
                $"SetupDiCreateDeviceInfoList 失败, err={err}");
            return false;
        }

        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };

            // ⚠️ 参数顺序是 SetupDiCreateDeviceInfo(HDEVINFO, DeviceName, ClassGuid*,
            //    DeviceDescription, hwndParent, flags, SP_DEVINFO_DATA*)
            //    —— DeviceName 是 **INF 里的 ClassName**，不是硬件 ID；
            //    硬件 ID 是下一步 SetDeviceRegistryProperty(SPDRP_HARDWAREID) 才设的。
            //    （以前把这几个参数写错位，靠"设备已存在→走 update 分支"掩盖了；
            //     干净的机器上第一次安装就会 err=0xE0000201 直接失败。）
            if (!SetupDiCreateDeviceInfoW(devInfoSet, className, ref classGuid,
                                          null, IntPtr.Zero, DicdGenerateId, ref data))
            {
                int err = Marshal.GetLastWin32Error();
                fail = new DriverInstallResult(false, DriverInstallError.DeviceCreateFailed,
                    $"SetupDiCreateDeviceInfo 失败, err=0x{err:X8}");
                return false;
            }

            // 硬件 ID 必须是 REG_MULTI_SZ（**双** 0 结尾的宽字符串）
            byte[] hwid = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(devInfoSet, ref data, SpdrpHardwareId,
                                                  hwid, (uint)hwid.Length))
            {
                int err = Marshal.GetLastWin32Error();
                fail = new DriverInstallResult(false, DriverInstallError.DeviceCreateFailed,
                    $"SetupDiSetDeviceRegistryProperty 失败, err={err}");
                return false;
            }

            if (!SetupDiCallClassInstallerW(DifRegisterDevice, devInfoSet, ref data))
            {
                int err = Marshal.GetLastWin32Error();
                fail = new DriverInstallResult(false, DriverInstallError.DeviceRegisterFailed,
                    $"DIF_REGISTERDEVICE 失败, err={err}");
                return false;
            }

            return true;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // 卸载（需要管理员）
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 删设备节点，再从 DriverStore 里删驱动包。
    ///
    /// ⚠️ 顺序不能反：设备还在用的时候 DriverStore 里的包删不掉
    /// （<c>pnputil /delete-driver</c> 会报"正在使用"）。
    ///
    /// ⚠️ 结束前**必须重新探测**确认真的删掉了。以前这里无条件
    /// <c>return Ok</c>，于是 DIF_REMOVE 失败、pnputil 报错时
    /// 界面照样显示"已卸载"，而设备还好好地在跑。
    /// </summary>
    public static DriverInstallResult Remove(IProgress<string>? progress = null)
    {
        void Say(string m) => progress?.Report(m);

        bool hadDevice = IsDevicePresent();

        if (!TryRemoveDevice())
        {
            if (hadDevice) Say("删除设备节点失败（DIF_REMOVE 返回失败）");
            else Say("没有可删除的设备节点（可能本来就没装）");
        }
        else
        {
            Say("已删除 Root\\ScreenLinkHid 设备节点");
        }

        // 节点删除是异步的（PnP 管理器排队处理），给它一点时间再删驱动包 ——
        // 否则 pnputil 会看到"设备还在用这个驱动"，一律拒绝。
        var wait = Stopwatch.StartNew();
        while (hadDevice && IsDevicePresent() && wait.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(200);

        RemoveDriverPackages(Say);

        // ---- 真的删掉了吗 ----
        bool stillPresent = IsDevicePresent();
        bool stillRunning = IsDriverRunning();

        if (stillPresent)
        {
            return new DriverInstallResult(false, DriverInstallError.DeviceRemoveFailed,
                stillRunning
                    ? "设备节点仍在，且驱动还在加载（需要管理员权限，或重启后再试）"
                    : "设备节点仍在（驱动已卸载，但节点没删掉）");
        }

        Say("已确认设备节点不复存在");
        return DriverInstallResult.Ok;
    }

    /// <summary>
    /// 从 DriverStore 里删掉**所有**这份 INF 的副本。
    ///
    /// ⚠️ 三条踩过的坑，所以最终没走 <c>pnputil</c>：
    /// <list type="number">
    /// <item><c>pnputil /delete-driver &lt;原始 INF 名&gt;</c> **不行** ——
    ///   它要的是发布名（<c>oem38.inf</c> 这种）。传 <c>screenlinkhidumdf.inf</c>
    ///   会报"指定的文件不是安装的 OEM INF"。</item>
    /// <item>每构建一次 <c>DriverVer</c> 递增，旧副本会以不同 <c>oemXX.inf</c>
    ///   留在 DriverStore 里（本机实测攒了 6 份）→ 必须逐个删。</item>
    /// <item>中文系统上 <c>pnputil</c> 的输出是 GBK，解析"Published Name"字段
    ///   要么乱码要么漏项。<b>改用 API 就没有文本可解析</b>。</item>
    /// </list>
    ///
    /// 现在的做法：直接在 <c>%WINDIR%\Inf</c> 里找内容是我们的 INF 的
    /// <c>oemXX.inf</c>（每份都是原 INF 的拷贝，里面必然有硬件 ID），
    /// 然后调 <see cref="SetupUninstallOEMInfW"/> 强制删除。
    /// </summary>
    private static void RemoveDriverPackages(Action<string> say)
    {
        List<string> published = FindOurOemInfs();
        if (published.Count == 0)
        {
            say("DriverStore 里没有这份驱动包");
            return;
        }

        say($"DriverStore 里有 {published.Count} 份驱动包：{string.Join(", ", published)}");

        foreach (string name in published)
        {
            // SUOI_FORCEDELETE = 0x00000001：设备还在用也强制删（调用前已摘掉设备）
            if (SetupUninstallOEMInfW(name, SuoiForceDelete, IntPtr.Zero))
                say($"已删除 {name}");
            else
                say($"删除 {name} 失败, err={Marshal.GetLastWin32Error()}");
        }
    }

    /// <summary>
    /// 找出 DriverStore 里属于我们这份 INF 的发布名（<c>oemNN.inf</c>）。
    ///
    /// 判据：文件内容里出现我们的硬件 ID（每份 oemXX.inf 就是原 INF 的拷贝，
    /// <c>[Standard.NTamd64]</c> 段里必然写着 <c>Root\ScreenLinkHid</c>）。
    /// 按**内容**匹配而不是按文件名，才能同时抓到所有历史版本。
    /// </summary>
    private static List<string> FindOurOemInfs()
    {
        var result = new List<string>();
        string infDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Inf");

        try
        {
            foreach (string path in Directory.EnumerateFiles(infDir, "oem*.inf"))
            {
                string text;
                try { text = File.ReadAllText(path); }
                catch { continue; }

                if (text.Contains(HardwareId, StringComparison.OrdinalIgnoreCase)
                    || text.Contains("ScreenLinkHidUmdf", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(Path.GetFileName(path));
                }
            }
        }
        catch
        {
            // 目录读不到就当没有（不要因为查不到就报错中断卸载流程）
        }

        return result;
    }

    /// <summary>删设备节点（DIF_REMOVE）。</summary>
    private static bool TryRemoveDevice()
    {
        // ⚠️ 必须**先删 HID 子设备（键盘）再删 root 父设备**。
        //
        //    MsHidUmdf 路线的设备栈是：
        //      ROOT\HIDCLASS\0000        ← 我们建的（硬件 ID = Root\ScreenLinkHid）
        //        └ HID\HIDCLASS\1&xx&0   ← hidclass 派生的键盘子设备
        //
        //    子设备还挂着的时候对父设备调 DIF_REMOVE → 返回
        //    0xE0000231 (ERROR_NOT_DISABLEABLE / 设备不可移除)，
        //    表现就是"卸载失败、节点还在"。
        //    实测：先删子设备（成功）再删父设备（成功）。
        bool removedChild = false;
        foreach (string childId in FindHidChildInstanceIds())
        {
            if (RemoveDevNode(childId)) removedChild = true;
        }

        string? instanceId = FindDeviceInstanceId();
        if (instanceId is null) return removedChild;

        return RemoveDevNode(instanceId);
    }

    /// <summary>
    /// 找出我们那台 root 设备派生出来的 HID 子设备实例 ID（键盘）。
    ///
    /// 实例 ID 形如 <c>HID\HIDCLASS\1&amp;2D595CA7&amp;5&amp;0000</c> ——
    /// 里面**没有** VID/PID（mshidumdf 路线就是这样），所以按前缀 + 父设备关系找：
    /// 直接枚举 <c>HID\HIDCLASS\*</c> 下所有设备，比对它们的父设备是不是我们。
    /// </summary>
    private static List<string> FindHidChildInstanceIds()
    {
        var result = new List<string>();
        string? rootId = FindDeviceInstanceId();
        if (rootId is null) return result;
        if (CM_Locate_DevNodeW(out uint rootDevInst, rootId, 0) != 0) return result;

        IntPtr devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                                 DigcfAllClasses | DigcfPresent);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return result;

        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, i, ref data)) break;

                var idb = new StringBuilder(300);
                if (!SetupDiGetDeviceInstanceIdW(devInfoSet, ref data, idb, (uint)idb.Capacity, out _))
                    continue;

                string id = idb.ToString();
                // 必须比对父设备 devInst，只删属于我们 Root\ScreenLinkHid 的子设备，绝不误删其它 HID 设备
                if (id.StartsWith(@"HID\HIDCLASS\", StringComparison.OrdinalIgnoreCase) &&
                    CM_Get_Parent(out uint parentDevInst, data.DevInst, 0) == 0 &&
                    parentDevInst == rootDevInst)
                {
                    result.Add(id);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return result;
    }

    /// <summary>
    /// 对某个实例 ID 调 <c>DIF_REMOVE</c>。
    ///
    /// ⚠️ 必须先 <c>SetupDiSetClassInstallParams</c> 带上
    /// <c>SP_REMOVEDEVICE_PARAMS</c> 再 <c>CallClassInstaller</c> ——
    /// 不设参数的 DIF_REMOVE 会被 setupapi 判为非法调用直接失败
    /// （实测返回 0xE0000231，看起来像"设备不可移除"，其实是参数没给）。
    /// </summary>
    private static bool RemoveDevNode(string instanceId)
    {
        IntPtr devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                                 DigcfAllClasses | DigcfPresent);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return false;

        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, i, ref data)) break;

                var idb = new StringBuilder(300);
                if (!SetupDiGetDeviceInstanceIdW(devInfoSet, ref data, idb, (uint)idb.Capacity, out _))
                    continue;
                if (!string.Equals(idb.ToString(), instanceId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var removeParams = new SP_REMOVEDEVICE_PARAMS
                {
                    ClassInstallHeader = new SP_CLASSINSTALL_HEADER
                    {
                        cbSize = Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(),
                        InstallFunction = DifRemove,
                    },
                    Scope = DicsFlagGlobal,   // root 枚举的设备是全局的
                    HwProfile = 0,
                };

                int size = Marshal.SizeOf<SP_REMOVEDEVICE_PARAMS>();
                IntPtr mem = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(removeParams, mem, false);

                    if (!SetupDiSetClassInstallParamsW(devInfoSet, ref data, mem, (uint)size))
                        return false;

                    return SetupDiCallClassInstallerW(DifRemove, devInfoSet, ref data);
                }
                finally
                {
                    Marshal.FreeHGlobal(mem);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
        return false;
    }

    // ─────────────────────────────────────────────────────────────
    // 提权包装（界面调这个）
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 装驱动；没提权就弹 UAC 拉起自己的子进程。
    ///
    /// 和 <c>ServiceInstaller.InstallAsync</c> 是同一套模式：
    /// 提权后是新进程，拿不到它的内存，所以子进程把结果写临时文件、父进程读回来。
    /// </summary>
    public static async Task<DriverInstallResult> InstallAsync(IProgress<string>? progress = null)
    {
        if (IsElevated())
            return await Task.Run(() => Install(progress));

        return await RunElevatedWorkerAsync(progress, remove: false);
    }

    /// <summary>
    /// 卸载驱动；没提权就弹 UAC 拉起自己的子进程。
    /// （和 <see cref="InstallAsync"/> 完全对称，只是子进程带 <c>--remove</c>。）
    /// </summary>
    public static async Task<DriverInstallResult> RemoveAsync(IProgress<string>? progress = null)
    {
        if (IsElevated())
            return await Task.Run(() => Remove(progress));

        return await RunElevatedWorkerAsync(progress, remove: true);
    }

    /// <summary>提权子进程入口。返回进程退出码（0 = 成功）。</summary>
    public static int RunWorker(string[] args)
    {
        string outFile = "";
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--out") { outFile = args[i + 1]; break; }
        }

        var lines = new List<string>();
        // 同步收集进度（Progress<T> 在没 SynchronizationContext 时会丢到线程池，顺序会乱）
        var progress = new ListProgress(lines);
        DriverInstallResult result;
        try
        {
            bool remove = args.Any(a => string.Equals(a, "--remove", StringComparison.OrdinalIgnoreCase));
            result = remove ? Remove(progress) : Install(progress);
        }
        catch (Exception ex)
        {
            result = new DriverInstallResult(false, DriverInstallError.Unknown, ex.Message);
        }

        var text = new StringBuilder();
        text.AppendLine(result.Success ? "OK" : "FAIL");
        text.AppendLine(((int)result.Error).ToString());
        text.AppendLine(result.RebootRequired ? "1" : "0");
        foreach (string line in lines) text.AppendLine(line);
        if (!result.Success && result.Detail.Length > 0) text.AppendLine(result.Detail);

        try
        {
            if (outFile.Length > 0)
                File.WriteAllText(outFile, text.ToString(), new UTF8Encoding(false));
        }
        catch { }

        return result.Success ? 0 : 1;
    }

    /// <summary>当前进程是否管理员。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static async Task<DriverInstallResult> RunElevatedWorkerAsync(
        IProgress<string>? progress, bool remove)
    {
        string exe = Environment.ProcessPath ?? "";
        if (exe.Length == 0)
            return new DriverInstallResult(false, DriverInstallError.WorkerLaunchFailed,
                "拿不到当前 exe 路径（Environment.ProcessPath 为空）");

        string outFile = Path.Combine(Path.GetTempPath(),
            "screenlink-hid-" + Environment.ProcessId + ".txt");
        try { File.Delete(outFile); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"{WorkerArg} --out \"{outFile}\"" + (remove ? " --remove" : ""),
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new DriverInstallResult(false, DriverInstallError.UacCancelled, "用户在 UAC 里点了『否』");
        }
        catch (Exception ex)
        {
            return new DriverInstallResult(false, DriverInstallError.WorkerLaunchFailed, ex.Message);
        }

        if (p is null)
            return new DriverInstallResult(false, DriverInstallError.WorkerLaunchFailed, "进程没起来");

        progress?.Report("已弹出 UAC 提权确认框，请在系统弹窗里点「是」…");

        await p.WaitForExitAsync();

        string text = "";
        try
        {
            if (File.Exists(outFile)) text = await File.ReadAllTextAsync(outFile, Encoding.UTF8);
        }
        catch { }
        finally { try { File.Delete(outFile); } catch { } }

        string[] lines = text.Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "OK")
        {
            var error = DriverInstallError.Unknown;
            if (lines.Length > 1 && int.TryParse(lines[1].Trim(), out int code)
                && Enum.IsDefined(typeof(DriverInstallError), code))
                error = (DriverInstallError)code;

            string detail = string.Join("\n", lines.Skip(3)).Trim();
            return new DriverInstallResult(false, error,
                detail.Length > 0 ? detail : $"提权子进程退出码 {p.ExitCode}");
        }

        bool reboot = lines.Length > 2 && lines[2].Trim() == "1";
        string job = string.Join("\n", lines.Skip(3)).Trim();
        return new DriverInstallResult(true, DriverInstallError.None, job) { RebootRequired = reboot };
    }

    // ─────────────────────────────────────────────────────────────
    // 证书信任与本机重签（解决跨机安装 0x800B0109 / 0x800B010A）
    // ─────────────────────────────────────────────────────────────

    private static string FormatUpdateDriverError(int err)
    {
        uint u = (uint)err;
        string hint = u switch
        {
            0x800B0109 => "根证书不受本机信任（CERT_E_UNTRUSTEDROOT）",
            0x800B010A => "无法构建到受信任根的证书链（CERT_E_CHAINING）",
            0xE0000247 => "驱动签名被系统策略拒绝（ERROR_DRIVER_NONNATIVE）",
            0xE0000242 => "驱动 Authenticode 信任未建立（ERROR_AUTHENTICODE_TRUST_NOT_ESTABLISHED）",
            0xE000022F => "缺少有效 catalog 签名（ERROR_NO_CATALOG_FOR_OEM_INF）",
            0x0000010A => "驱动包导入 DriverStore 失败（通常为签名校验未通过，详见 C:\\Windows\\INF\\setupapi.dev.log）",
            0x00000005 => "权限不足（需要管理员）",
            _ => "",
        };
        return string.IsNullOrEmpty(hint)
            ? $"UpdateDriverForPlugAndPlayDevices 失败, err=0x{u:X8} ({err})"
            : $"UpdateDriverForPlugAndPlayDevices 失败, err=0x{u:X8} ({err}): {hint}";
    }

    /// <summary>
    /// 确保驱动包（<c>.cat</c> + <c>.dll</c>）的签名链被 <c>LocalMachine\Root</c> 与
    /// <c>LocalMachine\TrustedPublisher</c> 信任；若原包丢失了根 CA 证书则自动在临时目录
    /// 用本机两级自签证书重签。
    /// </summary>
    private static DriverInstallResult? EnsurePackageTrustedAndPrepared(
        string infPath,
        Action<string> say,
        out string effectiveInfPath,
        out string? tempStageDir)
    {
        effectiveInfPath = infPath;
        tempStageDir = null;

        string dir = Path.GetDirectoryName(infPath)!;
        string dllPath = Path.Combine(dir, "ScreenLinkHidUmdf.dll");
        string catPath = Path.Combine(dir, "ScreenLinkHidUmdf.cat");

        using X509Certificate2? signerCert = File.Exists(catPath) ? TryGetSignerCert(catPath) : null;
        if (signerCert is not null)
        {
            // 1) 已经链到 LocalMachine\Root：只需确保发布者在 TrustedPublisher
            if (IsTrustedInLocalMachineRoot(signerCert))
            {
                EnsureCertInLocalMachineStore(signerCert, StoreName.TrustedPublisher);
                say($"驱动签名已受本机信任（{signerCert.Subject}）");
                return null;
            }

            // 2) 查找同目录 .cer 或 .cat PKCS#7 内嵌的根 CA 证书
            using X509Certificate2? matchingCa = FindMatchingRootCa(dir, catPath, signerCert);
            if (matchingCa is not null)
            {
                say($"导入驱动根证书到受信任的根证书颁发机构（{matchingCa.Subject}）…");
                EnsureCertInLocalMachineStore(matchingCa, StoreName.Root);
                EnsureCertInLocalMachineStore(signerCert, StoreName.TrustedPublisher);
                return null;
            }
        }

        // 3) 历史驱动包没有随包分发根 CA（或 .cat 缺失）→ 生成本机两级证书并重签临时副本
        say("驱动包缺少本机受信任的根证书，正在生成本机签名证书并重新封装驱动包…");
        try
        {
            (string stageDir, string stageInf) = CreateAndSignLocalStagingPackage(
                dllPath, infPath, installToLocalMachineStores: true, say);
            tempStageDir = stageDir;
            effectiveInfPath = stageInf;
            return null;
        }
        catch (Exception ex)
        {
            return new DriverInstallResult(false, DriverInstallError.DriverUpdateFailed,
                $"准备驱动签名失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 供诊断工具（<c>MfTest.exe hiddrv signtest</c>）验证本机两级证书生成 +
    /// <c>CryptUIWizDigitalSign</c> + <c>New-FileCatalog</c> 整条重签链路，不修改系统证书存储。
    /// </summary>
    public static bool SelfTestLocalSign(string dllPath, string infPath, Action<string> say)
    {
        string? stageDir = null;
        try
        {
            (stageDir, _) = CreateAndSignLocalStagingPackage(
                dllPath, infPath, installToLocalMachineStores: false, say);
            string stageDll = Path.Combine(stageDir, "ScreenLinkHidUmdf.dll");
            string stageCat = Path.Combine(stageDir, "ScreenLinkHidUmdf.cat");
            using var dllSigner = TryGetSignerCert(stageDll);
            using var catSigner = TryGetSignerCert(stageCat);
            if (dllSigner is null || catSigner is null)
            {
                say("自检失败：重签后的 DLL 或 CAT 读取不到签名证书");
                return false;
            }

            var embedded = new X509Certificate2Collection();
            embedded.Import(File.ReadAllBytes(stageCat));
            say($"自检通过：DLL/CAT 签名者 = {catSigner.Subject}，CAT 内嵌证书数 = {embedded.Count}");
            return embedded.Count >= 2;
        }
        finally
        {
            if (stageDir is not null)
            {
                try { Directory.Delete(stageDir, recursive: true); } catch { }
            }
        }
    }

    private static (string StageDir, string StageInf) CreateAndSignLocalStagingPackage(
        string dllPath,
        string infPath,
        bool installToLocalMachineStores,
        Action<string> say)
    {
        // ---- 生成两级证书（与 MfTest\CertTool.cs 保持完全一致的约束）----
        using var caRsa = RSA.Create(2048);
        var caReq = new CertificateRequest(
            "CN=ScreenLink Local Driver Root", caRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));

        DateTimeOffset notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        DateTimeOffset notAfter = DateTimeOffset.UtcNow.AddYears(10);
        using var caCert = caReq.CreateSelfSigned(notBefore, notAfter);

        using var leafRsa = RSA.Create(2048);
        var leafReq = new CertificateRequest(
            "CN=ScreenLink Local Driver Signer", leafRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        leafReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.3") }, false));

        using var leafNoKey = leafReq.Create(caCert, notBefore, notAfter, Guid.NewGuid().ToByteArray());
        using var leafWithKey = leafNoKey.CopyWithPrivateKey(leafRsa);

        // 仅导出公钥部分装进 LocalMachine 存储（不把私钥留在机器里）
        using var caPublic = new X509Certificate2(caCert.Export(X509ContentType.Cert));
        using var leafPublic = new X509Certificate2(leafWithKey.Export(X509ContentType.Cert));

        if (installToLocalMachineStores)
        {
            EnsureCertInLocalMachineStore(caPublic, StoreName.Root);
            EnsureCertInLocalMachineStore(leafPublic, StoreName.TrustedPublisher);
            say($"已安装本机驱动根证书（thumb={caPublic.Thumbprint[..8]}…）");
        }

        // 准备干净的临时打包目录（只放 DLL + INF，避免 New-FileCatalog 把无关文件打进 .cat）
        string stageDir = Path.Combine(
            Path.GetTempPath(), $"screenlink-hid-stage-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            string stageDll = Path.Combine(stageDir, "ScreenLinkHidUmdf.dll");
            string stageInf = Path.Combine(stageDir, InfFileName);
            string stageCat = Path.Combine(stageDir, "ScreenLinkHidUmdf.cat");
            File.Copy(dllPath, stageDll, overwrite: true);
            File.Copy(infPath, stageInf, overwrite: true);

            // 经 PFX 往返确保 CryptUIWizDigitalSign 可获取私钥句柄
            string pfxPwd = Guid.NewGuid().ToString("N");
            byte[] pfxBytes = new X509Certificate2Collection { leafWithKey, caPublic }
                .Export(X509ContentType.Pfx, pfxPwd)!;

            using var signingCert = LoadSigningCert(pfxBytes, pfxPwd);

            // 1) 重签 DLL
            SignFileWithCert(stageDll, signingCert, caPublic);
            say("已使用本机证书重签 ScreenLinkHidUmdf.dll");

            // 2) 生成 Catalog v2（与 build-umdf.ps1 保持一致）
            string psScript =
                $"New-FileCatalog -Path '{EscapePsSingleQuote(stageDir)}' " +
                $"-CatalogFilePath '{EscapePsSingleQuote(stageCat)}' -CatalogVersion 2 | Out-Null";
            var (rc, output) = RunTool("powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{psScript}\"");
            if (rc != 0 || !File.Exists(stageCat))
                throw new InvalidOperationException($"New-FileCatalog 失败 (exit={rc}): {output}");

            // 3) 签名 CAT
            SignFileWithCert(stageCat, signingCert, caPublic);
            say("已重新生成并签名 ScreenLinkHidUmdf.cat");

            return (stageDir, stageInf);
        }
        catch
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
            throw;
        }
    }

    private static X509Certificate2 LoadSigningCert(byte[] pfxBytes, string password)
    {
        // EphemeralKeySet 不落盘；若系统 CryptoAPI 拒绝内存密钥则退回 UserKeySet（Dispose 自动清理）
        try
        {
            return new X509Certificate2(pfxBytes, password,
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        }
        catch
        {
            return new X509Certificate2(pfxBytes, password,
                X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        }
    }

    private static void SignFileWithCert(string filePath, X509Certificate2 signingCert, X509Certificate2 caCert)
    {
        IntPtr memStore = CertOpenStore(
            new IntPtr(CertStoreProvMemory), 0, IntPtr.Zero, 0, IntPtr.Zero);
        if (memStore == IntPtr.Zero)
            throw new InvalidOperationException($"CertOpenStore 失败, err=0x{(uint)Marshal.GetLastWin32Error():X8}");

        IntPtr hashOidPtr = IntPtr.Zero;
        IntPtr extInfoPtr = IntPtr.Zero;
        try
        {
            CertAddCertificateContextToStore(
                memStore, caCert.Handle, CertStoreAddReplaceExisting, IntPtr.Zero);

            hashOidPtr = Marshal.StringToHGlobalAnsi("2.16.840.1.101.3.4.2.1"); // SHA-256
            var extInfo = new CRYPTUI_WIZ_DIGITAL_SIGN_EXTENDED_INFO
            {
                dwSize = (uint)Marshal.SizeOf<CRYPTUI_WIZ_DIGITAL_SIGN_EXTENDED_INFO>(),
                dwAttrFlags = 0,
                pwszDescription = IntPtr.Zero,
                pwszMoreInfoLocation = IntPtr.Zero,
                pszHashAlg = hashOidPtr,
                pwszSigningCertDisplayString = IntPtr.Zero,
                hAdditionalCertStore = memStore,
                psAuthenticated = IntPtr.Zero,
                psUnauthenticated = IntPtr.Zero,
            };
            extInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<CRYPTUI_WIZ_DIGITAL_SIGN_EXTENDED_INFO>());
            Marshal.StructureToPtr(extInfo, extInfoPtr, false);

            var signInfo = new CRYPTUI_WIZ_DIGITAL_SIGN_INFO
            {
                dwSize = (uint)Marshal.SizeOf<CRYPTUI_WIZ_DIGITAL_SIGN_INFO>(),
                dwSubjectChoice = CryptUiWizDigitalSignSubjectFile,
                pwszFileName = filePath,
                dwSigningCertChoice = CryptUiWizDigitalSignCert,
                pSigningCertContext = signingCert.Handle,
                pwszTimestampURL = null,
                dwAdditionalCertChoice = CryptUiWizDigitalSignAddChain,
                pSignExtInfo = extInfoPtr,
            };

            if (!CryptUIWizDigitalSign(CryptUiWizNoUi, IntPtr.Zero, null, ref signInfo, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(
                    $"CryptUIWizDigitalSign({Path.GetFileName(filePath)}) 失败, err=0x{(uint)err:X8} ({err})");
            }
        }
        finally
        {
            if (extInfoPtr != IntPtr.Zero) Marshal.FreeHGlobal(extInfoPtr);
            if (hashOidPtr != IntPtr.Zero) Marshal.FreeHGlobal(hashOidPtr);
            CertCloseStore(memStore, 0);
        }
    }

    private static string EscapePsSingleQuote(string value) => value.Replace("'", "''");

    private static X509Certificate2? TryGetSignerCert(string signedFilePath)
    {
        try
        {
            using var basic = X509Certificate.CreateFromSignedFile(signedFilePath);
            return new X509Certificate2(basic);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsTrustedInLocalMachineRoot(X509Certificate2 signerCert)
    {
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            if (!chain.Build(signerCert) || chain.ChainElements.Count == 0)
                return false;

            // SetupAPI/PlugPlay 服务以 LocalSystem 运行，只认 LocalMachine\Root（不认 CurrentUser\Root）
            X509Certificate2 root = chain.ChainElements[^1].Certificate;
            return IsCertInLocalMachineStore(root, StoreName.Root);
        }
        catch
        {
            return false;
        }
    }

    private static X509Certificate2? FindMatchingRootCa(
        string dir, string catPath, X509Certificate2 signerCert)
    {
        var candidates = new List<X509Certificate2>();
        try
        {
            // 1) 同目录 .cer 文件（优先 ScreenLinkHidUmdf.cer）
            var cerFiles = Directory.EnumerateFiles(dir, "*.cer")
                .OrderByDescending(f => string.Equals(
                    Path.GetFileName(f), "ScreenLinkHidUmdf.cer", StringComparison.OrdinalIgnoreCase));
            foreach (string cer in cerFiles)
            {
                try { candidates.Add(new X509Certificate2(cer)); } catch { }
            }

            // 2) .cat 内嵌证书链（如果构建时把根 CA 打进了签名里）
            if (File.Exists(catPath))
            {
                try
                {
                    var embedded = new X509Certificate2Collection();
                    embedded.Import(File.ReadAllBytes(catPath));
                    foreach (var c in embedded)
                        candidates.Add(new X509Certificate2(c));
                }
                catch { }
            }

            foreach (var cand in candidates)
            {
                if (!IsCertificateAuthority(cand)) continue;
                if (!string.Equals(cand.Subject, signerCert.Issuer, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (VerifyChainWithExtraRoot(signerCert, cand))
                {
                    var match = new X509Certificate2(cand);
                    return match;
                }
            }
        }
        finally
        {
            foreach (var c in candidates) c.Dispose();
        }
        return null;
    }

    private static bool IsCertificateAuthority(X509Certificate2 cert)
    {
        foreach (X509Extension ext in cert.Extensions)
        {
            if (ext is X509BasicConstraintsExtension bc)
                return bc.CertificateAuthority;
        }
        return false;
    }

    private static bool VerifyChainWithExtraRoot(X509Certificate2 signerCert, X509Certificate2 caCert)
    {
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
            chain.ChainPolicy.ExtraStore.Add(caCert);
            if (!chain.Build(signerCert) || chain.ChainElements.Count == 0)
                return false;

            X509Certificate2 root = chain.ChainElements[^1].Certificate;
            return string.Equals(root.Thumbprint, caCert.Thumbprint, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCertInLocalMachineStore(X509Certificate2 cert, StoreName storeName)
    {
        try
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false);
            return found.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureCertInLocalMachineStore(X509Certificate2 cert, StoreName storeName)
    {
        if (IsCertInLocalMachineStore(cert, storeName)) return;
        using var store = new X509Store(storeName, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        store.Add(cert);
    }

    // ─────────────────────────────────────────────────────────────
    // 内部工具
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 找到我们的设备实例 ID（按硬件 ID 匹配），没有返回 null。
    /// </summary>
    private static string? FindDeviceInstanceId()
    {
        // DIGCF_ALLCLASSES | DIGCF_PRESENT：**必须**用 ALLCLASSES。
        // 用 HIDClass 类枚举会漏掉设备 —— 我们建的是 Class=HIDClass 的 root 设备，
        // 但它的**子**设备（键盘）Class=Keyboard，按类过滤两头都可能摸空。
        IntPtr devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                                 DigcfAllClasses | DigcfPresent);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return null;

        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, i, ref data)) break;

                // 先按实例 ID 前缀快速过滤（root 枚举的设备都是 ROOT\xxx\yyy）
                var idb = new StringBuilder(300);
                if (!SetupDiGetDeviceInstanceIdW(devInfoSet, ref data, idb, (uint)idb.Capacity, out _))
                    continue;
                string instanceId = idb.ToString();
                if (!instanceId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase))
                    continue;

                // 再按硬件 ID 精确确认
                byte[] buf = new byte[1024];
                if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref data, SpdrpHardwareId,
                                                       out _, buf, (uint)buf.Length, out uint required))
                    continue;

                string hwids = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(required, (uint)buf.Length))
                                         .Replace('\0', '\n');
                foreach (string line in hwids.Split('\n'))
                {
                    if (line.Trim().Equals(HardwareId, StringComparison.OrdinalIgnoreCase))
                        return instanceId;
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return null;
    }

    /// <summary>
    /// 同步的 IProgress：直接把一行行进度塞进列表。
    ///
    /// 用 <c>Progress&lt;T&gt;</c> 的话，没装 <c>SynchronizationContext</c> 时会
    /// 丢到线程池异步回调 → 顺序乱、而且子进程写文件时可能还没回放完。
    /// </summary>
    private sealed class ListProgress : IProgress<string>
    {
        private readonly List<string> _lines;
        public ListProgress(List<string> lines) => _lines = lines;
        public void Report(string value) => _lines.Add(value);
    }

    private static (int Code, string Output) RunTool(string exe, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return (-1, "启动失败");

            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(20000);
            return (p.ExitCode, (stdout + "\n" + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // P/Invoke
    // ─────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    /// <summary><c>SP_CLASSINSTALL_HEADER</c>（所有 class-install 参数的公共头）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SP_CLASSINSTALL_HEADER
    {
        public int cbSize;
        public uint InstallFunction;
    }

    /// <summary><c>SP_REMOVEDEVICE_PARAMS</c>（DIF_REMOVE 的参数）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SP_REMOVEDEVICE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER ClassInstallHeader;
        public uint Scope;
        public uint HwProfile;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiSetClassInstallParamsW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetClassInstallParamsW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        IntPtr classInstallParams, uint classInstallParamsSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiGetINFClassW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetINFClassW(
        string infName, ref Guid classGuid, StringBuilder className,
        uint classNameSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiCreateDeviceInfoList", ExactSpelling = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoListW(
        ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiCreateDeviceInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr deviceInfoSet,
        string deviceName,              // = INF 里的 ClassName（不是硬件 ID！）
        ref Guid classGuid,             // 指向 Class GUID
        string? deviceDescription,      // NULL = 用 deviceName
        IntPtr hwndParent,
        uint creationFlags,             // DICD_GENERATE_ID
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiSetDeviceRegistryPropertyW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        uint property, byte[] propertyBuffer, uint propertyBufferSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiGetDeviceRegistryPropertyW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        uint property, out uint propertyRegDataType,
        byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiCallClassInstaller", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstallerW(
        uint installFunction, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiGetClassDevsW")]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiGetClassDevsW")]
    private static extern IntPtr SetupDiGetClassDevsW(
        IntPtr classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiEnumDeviceInfo", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiGetDeviceInstanceIdW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    /// <summary>
    /// <c>devcon update</c> 调的就是它：把 INF 发布进 DriverStore 并绑到设备。
    /// 来自 <c>newdev.dll</c>（系统自带）。
    /// </summary>
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "UpdateDriverForPlugAndPlayDevicesW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr hwndParent, string hardwareId, string fullInfPath,
        uint installFlags, out bool rebootRequired);

    /// <summary>
    /// 从 DriverStore 删掉一份 <c>oemNN.inf</c>（<c>pnputil /delete-driver</c> 的底层）。
    ///
    /// <paramref name="infName"/> 是**发布名**（<c>oem38.inf</c>），不是原始 INF 名。
    /// <c>SUOI_FORCEDELETE</c> 让它在设备还引用着的时候也能删
    /// （调用前已用 <c>DIF_REMOVE</c> 摘掉设备，正常不会用到 force）。
    /// </summary>
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupUninstallOEMInfW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupUninstallOEMInfW(string infName, uint flags, IntPtr reserved);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "CM_Locate_DevNodeW")]
    private static extern uint CM_Locate_DevNodeW(
        out uint devInst, string deviceInstanceId, uint flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern uint CM_Get_DevNode_Status(
        out uint status, out uint problemNumber, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern uint CM_Get_Parent(
        out uint parentDevInst, uint devInst, uint flags);

    // ---- CryptoAPI / CryptUI（本机重签 UMDF 驱动包）----

    private const uint CryptUiWizNoUi = 0x0001;
    private const uint CryptUiWizDigitalSignSubjectFile = 0x01;
    private const uint CryptUiWizDigitalSignCert = 0x01;
    private const uint CryptUiWizDigitalSignAddChain = 0x01;
    private const int CertStoreProvMemory = 2;
    private const uint CertStoreAddReplaceExisting = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CRYPTUI_WIZ_DIGITAL_SIGN_INFO
    {
        public uint dwSize;
        public uint dwSubjectChoice;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pwszFileName;
        public uint dwSigningCertChoice;
        public IntPtr pSigningCertContext;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pwszTimestampURL;
        public uint dwAdditionalCertChoice;
        public IntPtr pSignExtInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPTUI_WIZ_DIGITAL_SIGN_EXTENDED_INFO
    {
        public uint dwSize;
        public uint dwAttrFlags;
        public IntPtr pwszDescription;
        public IntPtr pwszMoreInfoLocation;
        public IntPtr pszHashAlg;
        public IntPtr pwszSigningCertDisplayString;
        public IntPtr hAdditionalCertStore;
        public IntPtr psAuthenticated;
        public IntPtr psUnauthenticated;
    }

    [DllImport("cryptui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUIWizDigitalSign(
        uint dwFlags,
        IntPtr hwndParent,
        [MarshalAs(UnmanagedType.LPWStr)] string? pwszWizardTitle,
        ref CRYPTUI_WIZ_DIGITAL_SIGN_INFO pDigitalSignInfo,
        IntPtr ppSignContext);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern IntPtr CertOpenStore(
        IntPtr lpszStoreProvider,
        uint dwEncodingType,
        IntPtr hCryptProv,
        uint dwFlags,
        IntPtr pvPara);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CertAddCertificateContextToStore(
        IntPtr hCertStore,
        IntPtr pCertContext,
        uint dwAddDisposition,
        IntPtr ppStoreContext);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CertCloseStore(IntPtr hCertStore, uint dwFlags);
}
