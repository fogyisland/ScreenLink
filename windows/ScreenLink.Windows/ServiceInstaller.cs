using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using ScreenLink.Windows.Core.Configuration;
using ScreenLink.Windows.Localization;

namespace ScreenLink.Windows;

/// <summary>
/// 服务安装 / 查询 / 卸载。
///
/// 设计要点：
///   * **不做重新发布**。程序已经在 <see cref="AppContext.BaseDirectory"/> 里了，
///     装服务只需要 sc create + 建目录。这样「UP\Windows 解压即用」也能一键装。
///   * **需要管理员**。sc create 必须提权，所以整个操作走一个提权子进程
///     （<c>--install-service-worker</c>），主界面只负责收集结果。
///     直接在 UI 进程里 ShellExecute "runas" 是不行的 —— 提权后是新进程，
///     拿不到它的输出，也没法在同一个进程里继续。
///   * 提权子进程用 **同一份 exe**（ScreenLink.exe --install-service-worker），
///     参数通过命令行传，输出走临时文件。不额外带一个 .bat。
///
/// ⚠️ 多语言：进度 / 结果文案走 <c>Loc.Get("Svc_*")</c>（Localization/Strings.Svc.*.json）。
///    提权子进程也会读同一份语言偏好 —— App.OnStartup 里 <c>Loc.Initialize()</c> 在
///    <c>--install-service-worker</c> 分支**之前**，所以子进程拿到的语言跟界面一致。
///    唯一**故意不翻**的是 <see cref="DisplayName"/>（服务显示名），理由见下面的注释。
/// </summary>
public static class ServiceInstaller
{
    public const string ServiceName = "ScreenLink";

    /// <summary>
    /// 服务显示名 —— **故意保持中文不变**。
    /// 已经装过服务的机器上，服务的识别（以及用户按名字在「服务」管理器里找它、
    /// 第三方工具按 DisplayName 匹配）都依赖这个字符串；翻译它会让老安装
    /// 「看起来像另一个服务」。它是标识而不是界面文案，所以不进多语言。
    /// </summary>
    public const string DisplayName = "ScreenLink 副屏投屏服务";

    private const string WorkerArg = "--install-service-worker";

    /// <summary>
    /// 「以后不再询问」的持久化标记（存在 HKCU，不需要管理员）。
    /// 放注册表而不是配置文件：配置文件在 ProgramData，普通用户写不了。
    /// </summary>
    public static bool SkipPrompt
    {
        get
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\ScreenLink");
                return key?.GetValue("SkipServicePrompt") is int v && v == 1;
            }
            catch { return false; }
        }
        set
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                    @"Software\ScreenLink");
                key?.SetValue("SkipServicePrompt", value ? 1 : 0);
            }
            catch { }
        }
    }

    public sealed record InstallResult(bool Success, string Message, bool NeedElevation = false);

    /// <summary>服务是否**已安装**（不是是否在运行）。</summary>
    public static bool IsInstalled()
    {
        // sc query 对不存在的服务返回 1060；Get-Service 之类在 .NET 里要引 ServiceController
        var (exit, _) = RunSc("query " + ServiceName);
        return exit == 0;
    }
    /// <summary>服务是否**正在运行**。</summary>
    public static bool IsRunning()
    {
        var (exit, output) = RunSc("query " + ServiceName);
        return exit == 0 && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>服务状态原文（供日志/诊断用）；未安装返回空串。</summary>
    public static string QueryState()
    {
        var (exit, output) = RunSc("query " + ServiceName);
        if (exit != 0) return "";
        foreach (string line in output.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("STATE", StringComparison.OrdinalIgnoreCase)) return t;
        }
        return "";
    }

    /// <summary>当前进程是否管理员。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // ─────────────────────────────────────────────────────────────
    // 安装：主界面调这里
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 安装并启动服务。已提权就地在当前进程做，否则拉起提权子进程。
    /// </summary>
    public static async Task<InstallResult> InstallAsync(IProgress<string>? progress)
    {
        if (IsElevated())
            return await Task.Run(() => DoInstall(progress));

        // 未提权：拉起自己（--install-service-worker），等它结束
        return await RunElevatedWorkerAsync(progress);
    }

    /// <summary>实际干活（必须有管理员权限）。也被提权子进程直接调用。</summary>
    public static InstallResult DoInstall(IProgress<string>? progress = null)
    {
        void Say(string m) => progress?.Report(m);

        string installDir = AppContext.BaseDirectory.TrimEnd('\\');
        string serviceExe = Path.Combine(installDir, "ScreenLink.Service.exe");
        string configDir = OptionsStore.ConfigDirectory;

        if (!File.Exists(serviceExe))
            return new InstallResult(false, Loc.Get("Svc_Err_ServiceExeMissing", serviceExe));

        Say(Loc.Get("Svc_Say_ServiceExe", serviceExe));

        // ---- 1. 停掉已在运行的旧服务（升级场景）----
        if (IsInstalled())
        {
            Say(Loc.Get("Svc_Say_RemoveOld"));
            RunSc("stop " + ServiceName);
            WaitServiceStop(TimeSpan.FromSeconds(20));
            RunSc("delete " + ServiceName);
            WaitServiceDeleted(TimeSpan.FromSeconds(10));
        }

        // ---- 2. 建目录 ----
        Say(Loc.Get("Svc_Say_ConfigDir", configDir));
        try
        {
            Directory.CreateDirectory(configDir);
            Directory.CreateDirectory(Path.Combine(configDir, "logs"));
        }
        catch (Exception ex)
        {
            return new InstallResult(false, Loc.Get("Svc_Err_ConfigDirFailed", ex.Message));
        }

        // ---- 3. 注册服务 ----
        Say(Loc.Get("Svc_Say_Register"));
        var (code, output) = RunSc(
            $"create {ServiceName} binPath= \"\\\"{serviceExe}\\\"\" start= auto DisplayName= \"{DisplayName}\"");

        if (code != 0)
        {
            string hint = code switch
            {
                5 => Loc.Get("Svc_Err_AccessDenied"),
                1073 => Loc.Get("Svc_Err_AlreadyExists"),
                _ => output.Trim(),
            };
            return new InstallResult(false, Loc.Get("Svc_Err_CreateFailed", code, hint),
                NeedElevation: code == 5);
        }

        // 服务描述是写进 Windows「服务」管理器里的，用户看得见 → 跟着语言走
        // （⚠️ 英文里别出现双引号：这里是拼进 sc.exe 命令行的）
        RunSc($"description {ServiceName} \"{Loc.Get("Svc_Description")}\"");
        RunSc($"failure {ServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000");
        RunSc($"config {ServiceName} start= auto");

        // ---- 4. 启动 ----
        Say(Loc.Get("Svc_Say_Start"));
        var (startCode, startOut) = RunSc("start " + ServiceName);
        if (startCode != 0)
        {
            return new InstallResult(false,
                Loc.Get("Svc_Err_StartFailed", startCode, startOut.Trim()) + "\n"
                + Loc.Get("Svc_Err_StartFailedHint"));
        }

        Say(Loc.Get("Svc_Say_ServiceState", QueryState()));
        return new InstallResult(true, Loc.Get("Svc_Ok_Installed"));
    }

    /// <summary>启动已安装的服务（需要管理员）。</summary>
    public static InstallResult StartService()
    {
        if (!IsInstalled())
            return new InstallResult(false, Loc.Get("Svc_Err_NotInstalled"));

        var (code, output) = RunSc("start " + ServiceName);
        if (code != 0)
            return new InstallResult(false, Loc.Get("Svc_Err_StartFailedShort", code, output.Trim()),
                NeedElevation: code == 5);
        return new InstallResult(true, Loc.Get("Svc_Ok_Started"));
    }

    /// <summary>卸载服务（托盘菜单/命令行用）。</summary>
    public static InstallResult Uninstall()    {
        if (!IsInstalled())
            return new InstallResult(true, Loc.Get("Svc_Ok_NotInstalled"));

        RunSc("stop " + ServiceName);
        WaitServiceStop(TimeSpan.FromSeconds(20));
        var (code, output) = RunSc("delete " + ServiceName);
        return code == 0
            ? new InstallResult(true, Loc.Get("Svc_Ok_Uninstalled"))
            : new InstallResult(false, Loc.Get("Svc_Err_UninstallFailed", code, output.Trim()));
    }

    // ─────────────────────────────────────────────────────────────
    // 提权子进程
    // ─────────────────────────────────────────────────────────────

    private static async Task<InstallResult> RunElevatedWorkerAsync(IProgress<string>? progress)
    {
        string exe = Environment.ProcessPath ?? "";
        if (exe.Length == 0)
            return new InstallResult(false, Loc.Get("Svc_Err_NoProcessPath"));

        string outFile = Path.Combine(Path.GetTempPath(),
            "screenlink-install-" + Environment.ProcessId + ".txt");
        try { File.Delete(outFile); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"{WorkerArg} --out \"{outFile}\"",
            UseShellExecute = true,
            Verb = "runas",          // ← 触发 UAC
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED，用户在 UAC 里点了「否」
            return new InstallResult(false, Loc.Get("Svc_Err_UacCancelled"));
        }
        catch (Exception ex)
        {
            return new InstallResult(false, Loc.Get("Svc_Err_LaunchWorkerFailed", ex.Message));
        }

        if (p is null)
            return new InstallResult(false, Loc.Get("Svc_Err_LaunchWorkerFailedPlain"));

        progress?.Report(Loc.Get("Svc_Say_UacPrompt"));

        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            return new InstallResult(false,
                Loc.Get("Svc_Err_WorkerExit", p.ExitCode));
        }

        // 子进程把每一行进度写进临时文件，这里回放到 UI
        string text = "";
        try
        {
            if (File.Exists(outFile))
                text = await File.ReadAllTextAsync(outFile, Encoding.UTF8);
        }
        catch { }
        finally
        {
            try { File.Delete(outFile); } catch { }
        }

        // 第一行是结果标记：OK / FAIL
        string[] lines = text.Split('\n');
        bool ok = lines.Length > 0 && lines[0].Trim() == "OK";
        string message = string.Join("\n", lines.Skip(1)).Trim();

        return new InstallResult(ok,
            message.Length > 0 ? message : (ok ? Loc.Get("Svc_Ok_Done") : Loc.Get("Svc_Err_Failed")));
    }

    /// <summary>
    /// 提权子进程的入口。返回进程退出码（0 = 成功）。
    /// </summary>
    public static int RunWorker(string[] args)
    {
        string outFile = "";
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--out") { outFile = args[i + 1]; break; }
        }

        var sb = new StringBuilder();

        InstallResult result;
        try
        {
            // Progress<T> 在没装 SynchronizationContext 时会在线程池上异步回调，
            // 顺序会乱 —— 这里用同步版本，先收集再按顺序拼。
            var lines = new List<string>();
            result = DoInstall(new SyncProgress(lines.Add));
            foreach (string line in lines) sb.AppendLine(line);
        }
        catch (Exception ex)
        {
            result = new InstallResult(false, Loc.Get("Svc_Err_Unhandled", ex.Message));
        }

        // 写结果：第一行 OK/FAIL，后面是明细
        var outText = new StringBuilder();
        outText.AppendLine(result.Success ? "OK" : "FAIL");
        outText.Append(sb.ToString());
        if (!result.Success && result.Message.Length > 0)
            outText.AppendLine(result.Message);

        try
        {
            if (outFile.Length > 0)
                File.WriteAllText(outFile, outText.ToString(), new UTF8Encoding(false));
        }
        catch { }

        return result.Success ? 0 : 1;
    }

    /// <summary>同步的 IProgress（避免 Progress&lt;T&gt; 把回调丢到线程池导致顺序乱）。</summary>
    private sealed class SyncProgress : IProgress<string>
    {
        private readonly Action<string> _cb;
        public SyncProgress(Action<string> cb) => _cb = cb;
        public void Report(string value) => _cb(value);
    }

    // ─────────────────────────────────────────────────────────────
    // sc.exe 封装
    // ─────────────────────────────────────────────────────────────

    private static (int ExitCode, string Output) RunSc(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return (-1, Loc.Get("Svc_Err_ScLaunchFailed"));

            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.ExitCode, (stdout + "\n" + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static void WaitServiceStop(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsRunning()) return;
            Thread.Sleep(300);
        }
    }

    private static void WaitServiceDeleted(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsInstalled()) return;
            Thread.Sleep(300);
        }
    }
}
