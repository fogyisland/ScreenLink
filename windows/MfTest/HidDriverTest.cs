using ScreenLink.Windows.Core.Input;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 虚拟 HID 驱动的**安装 / 卸载 / 查询**自检 —— 走产品代码路径
/// （<see cref="VirtualHidDriverInstaller"/>），不经过界面。
///
/// 用法：
/// <code>
///   MfTest.exe hiddrv status    只查状态（设备在不在 / 驱动有没有跑）
///   MfTest.exe hiddrv install   真装（需要管理员；没提权会弹 UAC 拉起子进程）
///   MfTest.exe hiddrv remove    真卸（同上）
///   MfTest.exe hiddrv cycle     卸 → 装 → 查，一条命令跑完
/// </code>
///
/// # 为什么要单独有这个
///
/// 驱动装了却"不生效"是这条路上最容易反复踩的坑（历史上踩过三次）：
/// 文件拷了但没建设备节点、节点建了但没 UpdateDriver、DriverVer 没递增
/// 导致 DriverStore 里留着旧 DLL。以上每一种都表现为"界面说未安装"，
/// 但根因完全不同。这个工具把每一步的结果都打出来，一眼能定位。
/// </summary>
internal static class HidDriverTest
{
    public static int Run(string[] args)
    {
        string command = args.Length > 1 ? args[1].ToLowerInvariant() : "status";

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("=== 虚拟 HID 驱动自检 ===");
        Console.WriteLine();

        switch (command)
        {
            case "status":
                return ShowStatus();
            case "install":
                return DoInstall();
            case "remove":
                return DoRemove();
            case "cycle":
                return DoCycle();
            case "signtest":
                return DoSignTest(args);
            default:
                Console.WriteLine($"  未知子命令: {command}");
                Console.WriteLine("  可用: status / install / remove / cycle / signtest [dllPath] [infPath]");
                return 2;
        }
    }

    private static int DoSignTest(string[] args)
    {
        string dllPath = args.Length > 2
            ? args[2]
            : Path.Combine(AppContext.BaseDirectory, "ScreenLink.Windows.Core.dll");
        string infPath = args.Length > 3
            ? args[3]
            : Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "ScreenLink.VirtualHidUmdf", "screenlinkhidumdf.inf"));
        if (!File.Exists(infPath))
        {
            infPath = VirtualHidDriverInstaller.FindInfPath() ?? infPath;
        }

        Console.WriteLine($"  测试 DLL: {dllPath}");
        Console.WriteLine($"  测试 INF: {infPath}");
        bool ok = VirtualHidDriverInstaller.SelfTestLocalSign(
            dllPath, infPath, line => Console.WriteLine("    " + line));
        Console.WriteLine($"  结果: {(ok ? "通过" : "失败")}");
        return ok ? 0 : 1;
    }

    private static void DumpProbe()
    {
        // ---- 驱动包（不碰系统，任何权限都能看）----
        string? inf = VirtualHidDriverInstaller.FindInfPath();
        Console.WriteLine("  驱动包:");
        if (inf is null)
        {
            Console.WriteLine($"    未找到（期望 {Path.Combine(AppContext.BaseDirectory, "vhf", VirtualHidDriverInstaller.InfFileName)}）");
            Console.WriteLine("    → 界面上的「安装驱动」按钮会是灰的（Main_Hid_Btn_NoPackage）");
        }
        else
        {
            string dir = Path.GetDirectoryName(inf)!;
            Console.WriteLine($"    inf: {inf}");
            Console.WriteLine($"    dll: {File.Exists(Path.Combine(dir, "ScreenLinkHidUmdf.dll"))}  "
                            + $"cat: {File.Exists(Path.Combine(dir, "ScreenLinkHidUmdf.cat"))}  "
                            + $"完整: {VirtualHidDriverInstaller.IsPackagePresent()}");
        }

        // ---- 设备 / 驱动状态（SetupAPI + cfgmgr32，普通权限就行）----
        bool present = VirtualHidDriverInstaller.IsDevicePresent();
        bool running = VirtualHidDriverInstaller.IsDriverRunning();

        Console.WriteLine();
        Console.WriteLine("  设备:");
        Console.WriteLine($"    节点存在 (ROOT\\ScreenLinkHid): {(present ? "是" : "否")}");
        Console.WriteLine($"    驱动已加载            : {(running ? "是" : "否")}");

        if (present && !running)
            Console.WriteLine("    ⚠️ 节点在但驱动没加载 = 设备管理器里黄叹号（界面会显示 Main_Hid_HintBroken）");

        // ---- 注入通道能不能用（会真的打开设备接口）----
        Console.WriteLine();
        Console.WriteLine("  注入通道:");
        try
        {
            using var injector = new VirtualHidInjector();
            bool available = injector.IsAvailable;
            Console.WriteLine($"    IsAvailable: {available}");
            if (available)
                Console.WriteLine($"    设备路径: {VirtualHidInjector.DevicePathForDiagnostics}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    探测抛异常: {ex.Message}");
        }
    }

    private static int ShowStatus()
    {
        Console.WriteLine($"  当前进程管理员: {VirtualHidDriverInstaller.IsElevated()}");
        Console.WriteLine();
        DumpProbe();
        return 0;
    }

    private static int DoInstall()
    {
        var progress = new Progress<string>(line => Console.WriteLine("    " + line));
        DriverInstallResult result;
        try
        {
            result = VirtualHidDriverInstaller.InstallAsync(progress).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  异常: {ex}");
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"  结果: {(result.Success ? "成功" : "失败")}  Error={result.Error}"
                        + (result.RebootRequired ? "  需要重启" : ""));
        if (result.Detail.Length > 0) Console.WriteLine($"  详情: {result.Detail}");
        Console.WriteLine();
        DumpProbe();
        return result.Success ? 0 : 1;
    }

    private static int DoRemove()
    {
        var progress = new Progress<string>(line => Console.WriteLine("    " + line));
        DriverInstallResult result;
        try
        {
            result = VirtualHidDriverInstaller.RemoveAsync(progress).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  异常: {ex}");
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"  结果: {(result.Success ? "成功" : "失败")}  Error={result.Error}");
        if (result.Detail.Length > 0) Console.WriteLine($"  详情: {result.Detail}");
        Console.WriteLine();
        DumpProbe();
        return result.Success ? 0 : 1;
    }

    private static int DoCycle()
    {
        Console.WriteLine("  ── 1/3 卸载 ──");
        DoRemove();
        Console.WriteLine();
        Console.WriteLine("  ── 2/3 安装 ──");
        int rc = DoInstall();
        Console.WriteLine();
        Console.WriteLine("  ── 3/3 端到端（按键进系统了吗）──");
        // 复用 hidkey：它按 NumLock 看驱动日志里的 LED 回传
        return HidKeyTest.Run(new[] { "hidkey", "2" }) == 0 && rc == 0 ? 0 : 1;
    }
}
