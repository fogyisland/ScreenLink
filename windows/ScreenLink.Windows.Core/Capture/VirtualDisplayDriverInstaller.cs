using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenLink.Windows.Core.Capture;

/// <summary>虚拟显示器驱动安装结果。</summary>
public sealed record VirtualDisplayInstallResult(
    bool Success,
    string Message,
    bool RebootRequired = false);

/// <summary>
/// 虚拟显示器驱动（IddCx）的探测、内置包自动安装与卸载入口。
///
/// 与 <c>VirtualHidDriverInstaller</c> 采用同一套架构：
/// <list type="bullet">
/// <item>自动查找程序目录 <c>&lt;app&gt;\vdd\*.inf</c>（如随附的开源 MIT Virtual Display Driver / MttVDD），
///   点击按钮或安装器勾选后全程自动安装，无需用户手动挑选文件；</item>
/// <item>支持自动导入驱动发布者证书到 <c>LocalMachine\TrustedPublisher</c>（避免静默安装被系统信任弹窗阻塞），
///   并自动部署 <c>vdd_settings.xml</c> 到 <c>C:\VirtualDisplayDriver\</c>；</item>
/// <item>安装前自动查重已存在的设备节点（不重复建出多个虚拟显示器），失败时自动回滚；</item>
/// <item>未提权时自动经 UAC 拉起自身子进程（<c>--install-vdd-worker</c>）执行安装或卸载（<c>--remove</c>）。</item>
/// </list>
/// </summary>
public static class VirtualDisplayDriverInstaller
{
    /// <summary>提权子进程参数（由 ScreenLink.exe App.OnStartup 分发）。</summary>
    public const string WorkerArg = "--install-vdd-worker";

    private const uint DicdGenerateId = 0x00000001;
    private const uint DifRegisterDevice = 0x00000019;
    private const uint DifRemove = 0x00000005;
    private const uint InstallFlagForce = 0x00000001;
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfAllClasses = 0x00000004;
    private const uint SpdrpHardwareId = 0x00000001;
    private const uint DicsFlagGlobal = 0x00000001;
    private const uint SuoiForceDelete = 0x00000001;

    /// <summary>
    /// 在程序目录的 <c>vdd\</c> 下查找随附的虚拟显示器 INF（开发态也支持向上查找
    /// <c>windows\ScreenLink.VirtualDisplay\out\</c>）；找不到返回 null。
    /// </summary>
    public static string? FindBundledInf()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string bundledDir = Path.Combine(baseDir, "vdd");
            if (Directory.Exists(bundledDir))
            {
                string? inf = Directory.EnumerateFiles(bundledDir, "*.inf", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (inf is not null) return inf;
            }

            // 开发态兜底：从 bin\Release\... 往上找仓库里的 ScreenLink.VirtualDisplay\out\
            var dir = new DirectoryInfo(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            {
                string devOut = Path.Combine(dir.FullName, "windows", "ScreenLink.VirtualDisplay", "out");
                if (Directory.Exists(devOut))
                {
                    string? inf = Directory.EnumerateFiles(devOut, "*.inf", SearchOption.TopDirectoryOnly).FirstOrDefault();
                    if (inf is not null) return inf;
                }
            }
        }
        catch { }

        return null;
    }

    /// <summary>是否已随程序包内置了虚拟显示器驱动。</summary>
    public static bool IsBundledPackagePresent() => FindBundledInf() is not null;

    /// <summary>
    /// 安装虚拟显示器驱动（<c>.inf</c> / <c>.msi</c> / <c>.exe</c>）。
    /// 传入 null/空串时自动使用随程序包内置的 <c>vdd\*.inf</c>。
    /// 未提权时自动弹 UAC 拉起提权子进程。
    /// </summary>
    public static async Task<VirtualDisplayInstallResult> InstallAsync(
        string? packagePath = null,
        IProgress<string>? progress = null)
    {
        string? resolved = string.IsNullOrWhiteSpace(packagePath) ? FindBundledInf() : packagePath;
        if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            return new VirtualDisplayInstallResult(false, $"找不到虚拟显示器驱动文件：{resolved ?? "(未内置 vdd 目录)"}");

        if (IsElevated())
            return await Task.Run(() => InstallElevated(resolved, progress));

        return await RunElevatedWorkerAsync(resolved, remove: false, progress);
    }

    /// <summary>卸载虚拟显示器驱动（删除虚拟显示设备节点 + 清理 DriverStore 包）。</summary>
    public static async Task<VirtualDisplayInstallResult> RemoveAsync(
        string? packagePath = null,
        IProgress<string>? progress = null)
    {
        string? resolved = string.IsNullOrWhiteSpace(packagePath) ? FindBundledInf() : packagePath;
        if (IsElevated())
            return await Task.Run(() => RemoveElevated(resolved, progress));

        return await RunElevatedWorkerAsync(resolved ?? "", remove: true, progress);
    }

    /// <summary>在管理员权限下直接安装驱动包。</summary>
    public static VirtualDisplayInstallResult InstallElevated(
        string? packagePath,
        IProgress<string>? progress = null)
    {
        void Say(string m) => progress?.Report(m);

        string? resolved = string.IsNullOrWhiteSpace(packagePath) ? FindBundledInf() : packagePath;
        if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            return new VirtualDisplayInstallResult(false, $"找不到虚拟显示器驱动文件：{resolved ?? "(未内置 vdd 目录)"}");

        string ext = Path.GetExtension(resolved).ToLowerInvariant();
        if (ext == ".inf")
            return InstallInfDriver(resolved, Say);
        if (ext == ".msi")
            return InstallMsiPackage(resolved, Say);
        if (ext == ".exe")
            return InstallExePackage(resolved, Say);

        return new VirtualDisplayInstallResult(false, $"不支持的驱动包格式：{ext}（请提供 .inf / .msi / .exe）");
    }

    /// <summary>在管理员权限下卸载虚拟显示器设备与驱动包。</summary>
    public static VirtualDisplayInstallResult RemoveElevated(
        string? packagePath,
        IProgress<string>? progress = null)
    {
        void Say(string m) => progress?.Report(m);

        string hardwareId = @"Root\MttVDD";
        if (!string.IsNullOrWhiteSpace(packagePath) && File.Exists(packagePath) &&
            string.Equals(Path.GetExtension(packagePath), ".inf", StringComparison.OrdinalIgnoreCase))
        {
            hardwareId = ParseHardwareIdFromInf(packagePath) ?? hardwareId;
        }

        string? instanceId = FindDeviceInstanceId(hardwareId);
        if (instanceId is not null)
        {
            if (RemoveDevNode(instanceId))
                Say($"已删除虚拟显示器设备节点：{instanceId}");
            else
                Say($"删除设备节点失败：{instanceId}");
        }
        else
        {
            Say($"未找到设备节点（{hardwareId}）");
        }

        // 清理 DriverStore 里对应的 oemNN.inf
        string infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Inf");
        try
        {
            foreach (string path in Directory.EnumerateFiles(infDir, "oem*.inf"))
            {
                string text;
                try { text = File.ReadAllText(path); } catch { continue; }
                if (text.Contains(hardwareId, StringComparison.OrdinalIgnoreCase))
                {
                    string oemName = Path.GetFileName(path);
                    if (SetupUninstallOEMInfW(oemName, SuoiForceDelete, IntPtr.Zero))
                        Say($"已从 DriverStore 删除 {oemName}");
                }
            }
        }
        catch { }

        return new VirtualDisplayInstallResult(true, "虚拟显示器驱动卸载完成");
    }

    /// <summary>
    /// 通过 SetupAPI 安装 IddCx 虚拟显示器 INF（部署配置文件 + 导入发布者证书 + 建 Root 节点 + 绑定驱动）。
    /// </summary>
    private static VirtualDisplayInstallResult InstallInfDriver(string infPath, Action<string> say)
    {
        string fullInf = Path.GetFullPath(infPath);
        string pkgDir = Path.GetDirectoryName(fullInf)!;
        say($"虚拟显示器驱动包：{fullInf}");

        // 1) 部署 MttVDD 配置文件（C:\VirtualDisplayDriver\vdd_settings.xml），让驱动启动后默认带出 1 块匹配平板比例的副屏
        DeployDefaultSettingsIfPresent(pkgDir, say);

        // 2) 自动信任随附证书与 .cat 发布者证书，避免隐藏提权窗口下被"是否信任该发布者"拦截
        EnsureDriverCertTrusted(pkgDir, say);

        // 3) 读取 INF 类信息与硬件 ID
        var classGuid = Guid.Empty;
        var className = new StringBuilder(64);
        if (!SetupDiGetINFClassW(fullInf, ref classGuid, className, (uint)className.Capacity, out _))
        {
            int err = Marshal.GetLastWin32Error();
            return new VirtualDisplayInstallResult(false, $"读取 INF 类信息失败（err=0x{(uint)err:X8}）");
        }

        string? hardwareId = ParseHardwareIdFromInf(fullInf);
        if (string.IsNullOrWhiteSpace(hardwareId))
        {
            return new VirtualDisplayInstallResult(false,
                "未能从 INF 中解析出设备硬件 ID（例如 Root\\MttVDD / Root\\IddSampleDriver）");
        }

        say($"INF 类={className}，硬件 ID={hardwareId}");

        // 4) 查重：若虚拟显示器节点已存在则直接复用更新，避免重复装出多个虚拟屏幕
        bool created = false;
        string? existingId = FindDeviceInstanceId(hardwareId);
        if (existingId is null)
        {
            if (!TryCreateRootDevice(classGuid, className.ToString(), hardwareId, out string createErr))
                return new VirtualDisplayInstallResult(false, createErr);
            created = true;
            say($"已创建虚拟显示设备节点：{hardwareId}");
        }
        else
        {
            say($"虚拟显示设备节点已存在（{existingId}），直接更新驱动");
        }

        // 5) 发布到 DriverStore 并绑定驱动
        say("正在将虚拟显示器驱动安装到 DriverStore 并绑定设备…");
        if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, fullInf, InstallFlagForce, out bool reboot))
        {
            int err = Marshal.GetLastWin32Error();
            if (created)
            {
                string? createdId = FindDeviceInstanceId(hardwareId);
                if (createdId is not null) RemoveDevNode(createdId);
            }
            return new VirtualDisplayInstallResult(false,
                $"安装虚拟显示器驱动失败（err=0x{(uint)err:X8} ({err})）", reboot);
        }

        say("虚拟显示器驱动安装完成，等待系统识别虚拟屏幕…");
        return new VirtualDisplayInstallResult(true, "虚拟显示器驱动已安装成功", reboot);
    }

    private static void DeployDefaultSettingsIfPresent(string pkgDir, Action<string> say)
    {
        try
        {
            string srcXml = Path.Combine(pkgDir, "vdd_settings.xml");
            if (!File.Exists(srcXml)) return;

            string dstDir = @"C:\VirtualDisplayDriver";
            string dstXml = Path.Combine(dstDir, "vdd_settings.xml");
            Directory.CreateDirectory(dstDir);
            if (!File.Exists(dstXml))
            {
                File.Copy(srcXml, dstXml, overwrite: false);
                say($"已部署默认配置文件：{dstXml}");
            }
        }
        catch (Exception ex)
        {
            say($"部署 vdd_settings.xml 失败（可忽略）：{ex.Message}");
        }
    }

    /// <summary>
    /// 导入驱动目录中的 .cer 或 .cat 签名发布者证书到本机 TrustedPublisher（及自签名根到 Root），
    /// 保证经 SignPath / GlobalSign 等正式签名的 MttVDD 驱动能 100% 静默无弹窗安装。
    /// </summary>
    private static void EnsureDriverCertTrusted(string pkgDir, Action<string> say)
    {
        try
        {
            // 若包里随附了 .cer，先导入 TrustedPublisher（若为 CA 则同时导入 Root）
            foreach (string cer in Directory.EnumerateFiles(pkgDir, "*.cer", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var cert = new X509Certificate2(cer);
                    EnsureCertInStore(cert, StoreName.TrustedPublisher);
                    if (IsCertificateAuthority(cert))
                        EnsureCertInStore(cert, StoreName.Root);
                    say($"已信任驱动证书：{cert.Subject}");
                }
                catch { }
            }

            // 把 .cat 的发布者证书加进 LocalMachine\TrustedPublisher，避免 SetupAPI 静默模式下被发布者确认拦下
            foreach (string cat in Directory.EnumerateFiles(pkgDir, "*.cat", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using var basic = X509Certificate.CreateFromSignedFile(cat);
                    using var signer = new X509Certificate2(basic);
                    EnsureCertInStore(signer, StoreName.TrustedPublisher);
                    say($"已将发布者加入受信任发布者：{signer.Subject}");
                }
                catch { }
            }
        }
        catch { }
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

    private static void EnsureCertInStore(X509Certificate2 cert, StoreName storeName)
    {
        using var store = new X509Store(storeName, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        if (store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count == 0)
            store.Add(cert);
    }

    private static bool TryCreateRootDevice(Guid classGuid, string className, string hardwareId, out string error)
    {
        error = "";
        IntPtr devInfoSet = SetupDiCreateDeviceInfoListW(ref classGuid, IntPtr.Zero);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            error = $"SetupDiCreateDeviceInfoList 失败（err=0x{(uint)err:X8}）";
            return false;
        }

        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfoW(devInfoSet, className, ref classGuid,
                    null, IntPtr.Zero, DicdGenerateId, ref data))
            {
                int err = Marshal.GetLastWin32Error();
                error = $"SetupDiCreateDeviceInfo 失败（err=0x{(uint)err:X8}）";
                return false;
            }

            byte[] hwidBytes = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(devInfoSet, ref data, SpdrpHardwareId,
                    hwidBytes, (uint)hwidBytes.Length))
            {
                int err = Marshal.GetLastWin32Error();
                error = $"设置硬件 ID 失败（err=0x{(uint)err:X8}）";
                return false;
            }

            if (!SetupDiCallClassInstallerW(DifRegisterDevice, devInfoSet, ref data))
            {
                int err = Marshal.GetLastWin32Error();
                error = $"注册虚拟显示设备节点失败（err=0x{(uint)err:X8}）";
                return false;
            }

            return true;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static string? FindDeviceInstanceId(string hardwareId)
    {
        IntPtr devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                                 DigcfAllClasses | DigcfPresent);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return null;

        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, i, ref data)) break;

                var idb = new StringBuilder(300);
                if (!SetupDiGetDeviceInstanceIdW(devInfoSet, ref data, idb, (uint)idb.Capacity, out _))
                    continue;
                string instanceId = idb.ToString();
                if (!instanceId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase))
                    continue;

                byte[] buf = new byte[1024];
                if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref data, SpdrpHardwareId,
                                                       out _, buf, (uint)buf.Length, out uint required))
                    continue;

                string hwids = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(required, (uint)buf.Length))
                                         .Replace('\0', '\n');
                foreach (string line in hwids.Split('\n'))
                {
                    if (line.Trim().Equals(hardwareId, StringComparison.OrdinalIgnoreCase))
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
                    Scope = DicsFlagGlobal,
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

    private static VirtualDisplayInstallResult InstallMsiPackage(string msiPath, Action<string> say)
    {
        say($"运行 MSI 安装包：{msiPath}");
        var psi = new ProcessStartInfo
        {
            FileName = "msiexec.exe",
            Arguments = $"/i \"{msiPath}\" /passive /norestart",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi);
        if (proc is null)
            return new VirtualDisplayInstallResult(false, "无法启动 msiexec.exe");
        proc.WaitForExit();
        bool reboot = proc.ExitCode == 3010;
        if (proc.ExitCode == 0 || reboot)
            return new VirtualDisplayInstallResult(true, "虚拟显示器安装包执行完成", reboot);
        return new VirtualDisplayInstallResult(false, $"MSI 安装失败（退出码 {proc.ExitCode}）");
    }

    private static VirtualDisplayInstallResult InstallExePackage(string exePath, Action<string> say)
    {
        say($"运行虚拟显示器安装程序：{exePath}");
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
        };
        using var proc = Process.Start(psi);
        if (proc is null)
            return new VirtualDisplayInstallResult(false, "无法启动安装程序");
        proc.WaitForExit();
        bool reboot = proc.ExitCode == 3010;
        if (proc.ExitCode == 0 || reboot)
            return new VirtualDisplayInstallResult(true, "虚拟显示器安装程序已完成", reboot);
        return new VirtualDisplayInstallResult(false, $"安装程序返回退出码 {proc.ExitCode}");
    }

    /// <summary>
    /// 从 INF 文件中解析出第一条 Root/SWD 虚拟显示器的硬件 ID。
    /// 支持常见 IddCx 驱动（Virtual Display Driver / MttVDD / IddSampleDriver / SudoMaker 等）。
    /// </summary>
    public static string? ParseHardwareIdFromInf(string infPath)
    {
        try
        {
            string text = File.ReadAllText(infPath);
            var m = Regex.Match(text, @",\s*((?:Root|SWD)\\[A-Za-z0-9_.\-]+)", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value.Trim();

            var m2 = Regex.Match(text, @"=\s*[A-Za-z0-9_.\-]+\s*,\s*([A-Za-z0-9_.\-\\&]+)", RegexOptions.IgnoreCase);
            if (m2.Success)
            {
                string id = m2.Groups[1].Value.Trim();
                if (!id.StartsWith("%") && id.Length >= 4) return id;
            }
        }
        catch { }
        return null;
    }

    /// <summary>提权子进程入口（由 ScreenLink.exe --install-vdd-worker [--remove] [--pkg &lt;path&gt;] --out &lt;file&gt; 调用）。</summary>
    public static int RunWorker(string[] args)
    {
        string outFile = "";
        string pkgPath = "";
        bool remove = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) outFile = args[++i];
            else if (args[i] == "--pkg" && i + 1 < args.Length) pkgPath = args[++i];
            else if (string.Equals(args[i], "--remove", StringComparison.OrdinalIgnoreCase)) remove = true;
        }

        var lines = new List<string>();
        VirtualDisplayInstallResult result;
        try
        {
            var prog = new SyncProgress(lines.Add);
            result = remove ? RemoveElevated(pkgPath, prog) : InstallElevated(pkgPath, prog);
        }
        catch (Exception ex)
        {
            result = new VirtualDisplayInstallResult(false, ex.Message);
        }

        var sb = new StringBuilder();
        sb.AppendLine(result.Success ? "OK" : "FAIL");
        sb.AppendLine(result.RebootRequired ? "1" : "0");
        sb.AppendLine(result.Message);
        foreach (string line in lines) sb.AppendLine(line);

        try
        {
            if (outFile.Length > 0)
                File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }

        return result.Success ? 0 : 1;
    }

    private static async Task<VirtualDisplayInstallResult> RunElevatedWorkerAsync(
        string packagePath, bool remove, IProgress<string>? progress)
    {
        string exe = Environment.ProcessPath ?? "";
        if (exe.Length == 0)
            return new VirtualDisplayInstallResult(false, "无法获取当前可执行文件路径");

        string outFile = Path.Combine(Path.GetTempPath(),
            "screenlink-vdd-" + Environment.ProcessId + ".txt");
        try { File.Delete(outFile); } catch { }

        var argBuilder = new StringBuilder();
        argBuilder.Append(WorkerArg);
        if (remove) argBuilder.Append(" --remove");
        if (!string.IsNullOrWhiteSpace(packagePath))
            argBuilder.Append($" --pkg \"{packagePath}\"");
        argBuilder.Append($" --out \"{outFile}\"");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = argBuilder.ToString(),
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
            return new VirtualDisplayInstallResult(false, "已取消 UAC 管理员授权");
        }
        catch (Exception ex)
        {
            return new VirtualDisplayInstallResult(false, $"启动提权进程失败：{ex.Message}");
        }

        if (p is null)
            return new VirtualDisplayInstallResult(false, "启动提权进程失败");

        progress?.Report("已弹出管理员授权窗口，请点击「是」继续…");
        await p.WaitForExitAsync();

        string text = "";
        try
        {
            if (File.Exists(outFile)) text = await File.ReadAllTextAsync(outFile, Encoding.UTF8);
        }
        catch { }
        finally { try { File.Delete(outFile); } catch { } }

        string[] lines = text.Split('\n');
        bool ok = lines.Length > 0 && lines[0].Trim() == "OK";
        bool reboot = lines.Length > 1 && lines[1].Trim() == "1";
        string msg = lines.Length > 2 ? lines[2].Trim() : (ok ? "操作完成" : $"操作失败（退出码 {p.ExitCode}）");

        for (int i = 3; i < lines.Length; i++)
        {
            string l = lines[i].Trim();
            if (l.Length > 0) progress?.Report(l);
        }

        return new VirtualDisplayInstallResult(ok, msg, reboot);
    }

    private static bool IsElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private sealed class SyncProgress : IProgress<string>
    {
        private readonly Action<string> _cb;
        public SyncProgress(Action<string> cb) => _cb = cb;
        public void Report(string value) => _cb(value);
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
    private struct SP_CLASSINSTALL_HEADER
    {
        public int cbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_REMOVEDEVICE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER ClassInstallHeader;
        public uint Scope;
        public uint HwProfile;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetINFClassW(
        string infName, ref Guid classGuid, StringBuilder className, uint classNameSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiCreateDeviceInfoList", ExactSpelling = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoListW(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr deviceInfoSet, string deviceName, ref Guid classGuid, string? deviceDescription,
        IntPtr hwndParent, uint creationFlags, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        byte[] propertyBuffer, uint propertyBufferSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiCallClassInstaller", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstallerW(
        uint installFunction, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        IntPtr classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetClassInstallParamsW(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        IntPtr classInstallParams, uint classInstallParamsSize);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr hwndParent, string hardwareId, string fullInfPath, uint installFlags,
        [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupUninstallOEMInfW(string infName, uint flags, IntPtr reserved);
}
