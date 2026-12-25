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
    /// 提权子进程参数：**启动 / 停止服务**。
    ///
    /// ⚠️ 为什么需要它：界面进程通常**不是管理员**，
    ///    直接 <c>sc stop ScreenLink</c> 会拿到「拒绝访问」（exit code 5）——
    ///    表现就是"托盘里点了停止服务，什么也没发生"。
    ///    （而且只在日志里留一行字，托盘那边一点反馈都没有。）
    /// </summary>
    public const string ServiceControlWorkerArg = "--service-control";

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
        // ⚠️⚠️ **不能只看 `sc query`**：
        //    SCM 里"已标记为删除"的服务，`sc query` 会返回 **1060**
        //    （"指定的服务不存在"）—— 看着像"没装"，其实**名字还被占着**，
        //    MSI 紧接着建同名服务就会报 **Error 1920**。
        //
        //    可靠的判据是**注册表键**：服务被标记删除后，
        //    `HKLM\SYSTEM\CurrentControlSet\Services\<名>` 还在，
        //    要等最后一个句柄关闭、进程退出，SCM 才会把它删掉。
        //    （2026-12-25 实测踩过：光看 sc query → 以为服务没了 →
        //      实际名字还占着 → 装服务报 1920 → 整个安装回滚。）
        if (IsServiceKeyPresent()) return true;

        // sc query 对不存在的服务返回 1060；Get-Service 之类在 .NET 里要引 ServiceController
        var (exit, _) = RunSc("query " + ServiceName);
        return exit == 0;
    }

    /// <summary>
    /// 服务在 SCM 里的注册项还在吗（"已标记为删除"时也还在）。
    /// </summary>
    public static bool IsServiceKeyPresent()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\" + ServiceName, writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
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

        // ---- 3.5 给当前用户"启停服务"的权限（托盘菜单要用）----
        GrantUserServiceControl();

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

    /// <summary>
    /// 给**当前登录用户**加上"启动 / 停止服务"的权限。
    ///
    /// ⚠️ 为什么需要：托盘里的「启动服务 / 停止服务」是**界面进程**发起的，
    ///    而界面进程是**服务用用户令牌拉起来的**（这样托盘图标才会出现在
    ///    用户的任务栏通知区里）—— 它没有管理员权限，
    ///    `sc stop` 会拿到「拒绝访问」(OpenService 失败 5)。
    ///    以前只能弹 UAC 提权（用户点了「否」就变成"点了没反应"）。
    ///
    ///    现在给**这一个用户**单独加一条 ACE（含 start / stop / change-config），
    ///    托盘里的启停就是**秒回**、不用 UAC。
    ///
    /// ⚠️ 只给**当前用户**，不给 "Authenticated Users" ——
    ///    后者包含网络登录的用户，他们不该能控制这台机器上的服务。
    /// </summary>
    public static bool GrantUserServiceControl()
    {
        try
        {
            // ⚠️ **必须用 SID，不能用账号名**：
            //    中文账号名经命令行传给 sc.exe 会被按 ANSI 码页转换，
            //    SDDL 解析直接报 1337「指定的账户不存在」。SID 是纯 ASCII，没这个问题。
            string account = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";
            if (account.Length == 0) return false;

            var (code, sd) = RunSc("sdshow " + ServiceName);
            if (code != 0 || string.IsNullOrWhiteSpace(sd)) return false;

            // 已经有这条就别重复加
            if (sd.Contains(account, StringComparison.OrdinalIgnoreCase)) return true;

            // ⚠️ 要插进 **DACL 段**（`D:(...)`）的末尾，**不是**整个字符串的末尾 ——
            //    后面还有一段 `S:(...)`（SACL），插到那儿会得到非法的 SD
            //    （sc sdset 报 1804「指定的数据类型无效」）。
            int daclStart = sd.IndexOf("D:(", StringComparison.Ordinal);
            if (daclStart < 0) return false;
            int daclEnd = sd.IndexOf(')', daclStart);
            if (daclEnd < 0) return false;

            string ace = "(A;;CCLCSWRPWPDTLOCRRC;;;" + account + ")";
            string newSd = sd.Substring(0, daclEnd + 1) + ace + sd.Substring(daclEnd + 1);

            var (setCode, setOut) = RunSc($"sdset {ServiceName} \"{newSd}\"");
            return setCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>启动已安装的服务（需要管理员）。</summary>
    public static InstallResult StartService()    {
        if (!IsInstalled())
            return new InstallResult(false, Loc.Get("Svc_Err_NotInstalled"));

        var (code, output) = RunSc("start " + ServiceName);
        if (code != 0)
            return new InstallResult(false, Loc.Get("Svc_Err_StartFailedShort", code, output.Trim()),
                NeedElevation: code == 5);
        return new InstallResult(true, Loc.Get("Svc_Ok_Started"));
    }

    /// <summary>
    /// **删除**服务（停掉 + sc delete）。
    ///
    /// ⚠️ 停之前必须先清掉「失败恢复」动作（sc failure ... actions= ""）。
    ///    否则服务被 SCM 强杀后算成"服务失败"，20 秒后又被自动拉回来 ——
    ///    服务还活着，文件（exe）就被占着，MSI 只能改成"重启后再装"。
    ///
    /// ⚠️ 这个动作还被 **MSI 安装器**用作自定义动作：
    ///    MSI 的 ServiceInstall 遇到**同名服务**会直接失败（1073），
    ///    而旧版（Inno Setup / 手工 sc create）装出来的服务是 MSI 接管不了的，
    ///    只能先删掉再让 MSI 建一个新的。
    /// </summary>
    public static InstallResult RemoveService()
    {
        // 没装过 → 什么都不用做。
        // ⚠️ 必须算**成功**：MSI 的自定义动作不能因为"本来就没有服务"而失败。
        if (!IsInstalled())
            return new InstallResult(true, Loc.Get("Svc_Ok_NotInstalled"));

        // 先清恢复动作（见上面的注释）
        RunSc($"failure {ServiceName} reset= 86400 actions= \"\"");

        if (IsRunning())
        {
            var (stopCode, stopOut) = RunSc("stop " + ServiceName);
            if (stopCode != 0 && IsRunning())
                return new InstallResult(false, Loc.Get("Svc_Err_StopFailedShort", stopCode, stopOut.Trim()));
            WaitServiceStop(TimeSpan.FromSeconds(20));
        }

        var (code, output) = RunSc("delete " + ServiceName);

        // ⚠️⚠️ `sc delete` 对**已经被标记删除**的服务会报错（1072 /
        //    "已标记为删除"）—— 那**不是失败**，而是"正在删，等进程退出"。
        //    而且这时候 `sc query` 还会报 1060（看着像"服务不存在"），
        //    但**注册表键还在**、名字还占着。
        //    以前这里一律当失败返回 → MSI 接着去建同名服务 →
        //    **Error 1920**（"服务已被标记为删除"）→ 整个安装回滚。
        //    （2026-12-25 实测踩过：装完什么都没了。）
        bool deletedOrPending =
            IsMarkedForDelete(output) || code == 1060 || code == 1072 || !IsServiceKeyPresent();
        if (code != 0 && !deletedOrPending)
            return new InstallResult(false, Loc.Get("Svc_Err_UninstallFailed", code, output.Trim()));

        // 等它**真正消失**（进程退出 + 最后一个句柄关闭 → SCM 才删注册表键）
        WaitServiceDeleted(TimeSpan.FromSeconds(20));

        if (IsInstalled())
        {
            // ⚠️ 还在 —— 通常是**服务进程赖着不走**（它有些常驻线程退不干净）。
            //    SCM 里"标记删除"的服务要等**进程退出**才真正消失，
            //    所以这里只能把进程杀掉（SCM 超时之后也是这么干的）。
            KillServiceProcess();
            WaitServiceDeleted(TimeSpan.FromSeconds(10));
        }

        return IsInstalled()
            ? new InstallResult(false, Loc.Get("Svc_Err_UninstallFailed", -1, Loc.Get("Svc_Err_ServiceStillThere")))
            : new InstallResult(true, Loc.Get("Svc_Ok_Uninstalled"));
    }

    /// <summary>
    /// `sc` 的输出是不是"服务已被标记为删除"（1072）。
    /// </summary>
    private static bool IsMarkedForDelete(string scOutput)
    {
        if (string.IsNullOrEmpty(scOutput)) return false;
        return scOutput.Contains("1072")
            || scOutput.Contains("标记为删除")
            || scOutput.Contains("标记为删除。")
            || scOutput.Contains("marked for deletion", StringComparison.OrdinalIgnoreCase)
            || scOutput.Contains("MARKED_FOR_DELETE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 强杀服务进程（<c>ScreenLink.Service.exe</c>）。
    ///
    /// <para>⚠️ 只在"服务已标记删除、但进程还不退出"时用 ——
    /// SCM 里"标记删除"的服务要等**进程退出**才真正消失，
    /// 而 MSI 紧接着就要建同名服务（Error 1920）。</para>
    /// </summary>
    private static void KillServiceProcess()
    {
        try
        {
            var procs = Process.GetProcessesByName("ScreenLink.Service");
            foreach (var p in procs)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(5000); } catch { }
            }
        }
        catch { }
    }

    // ─────────────────────────────────────────────────────────────
    // 提权子进程
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 提权**停止服务**（界面不是管理员时用这个）。
    ///
    /// ⚠️ 失败（用户点了 UAC 的「否」）时返回 Success=false，
    ///    消息里是"用户在 UAC 提权确认里拒绝了"。
    /// </summary>
    public static Task<InstallResult> StopServiceElevatedAsync(IProgress<string>? progress = null)
        => RunElevatedWorkerAsync(progress, ServiceControlWorkerArg, " --action stop");

    /// <summary>提权**启动服务**（界面不是管理员时用这个）。</summary>
    public static Task<InstallResult> StartServiceElevatedAsync(IProgress<string>? progress = null)
        => RunElevatedWorkerAsync(progress, ServiceControlWorkerArg, " --action start");

    private static async Task<InstallResult> RunElevatedWorkerAsync(
        IProgress<string>? progress, string workerArg = WorkerArg, string extraArgs = "")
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
            Arguments = $"{workerArg}{extraArgs} --out \"{outFile}\"",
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
        // 提权子进程有两种：装服务 / 启停服务
        if (args.Any(a => string.Equals(a, ServiceControlWorkerArg, StringComparison.OrdinalIgnoreCase)))
            return RunServiceControlWorker(args);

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

        return WriteWorkerResult(outFile, result, sb);
    }

    /// <summary>
    /// 提权子进程：**启动 / 停止 / 删除服务**。
    ///
    /// 用法：<c>ScreenLink.exe --service-control stop|start|remove --out &lt;结果文件&gt;</c>
    /// </summary>
    public static int RunServiceControlWorker(string[] args)
    {
        string outFile = "";
        string action = "";
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--out") outFile = args[i + 1];
            else if (args[i] == "--action") action = args[i + 1];
        }
        // 兼容两种写法：`--action stop` 和裸的 `stop`
        // （命令行手敲时用后者更顺手，忘了带 --action 也不该跑成"启动"）
        if (action.Length == 0)
        {
            foreach (string a in args)
            {
                if (a.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("start", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("remove", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("delete", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    action = a;
                    break;
                }
            }
        }
        if (action.Length == 0)
            action = "stop";   // 没指定动作时按"停止"处理（更安全：不会误启动）

        InstallResult result;
        try
        {
            result = action.ToLowerInvariant() switch
            {
                "start" => DoStartService(),
                "remove" or "delete" or "uninstall" => RemoveService(),
                _ => DoStopService(),
            };
        }
        catch (Exception ex)
        {
            result = new InstallResult(false, Loc.Get("Svc_Err_Unhandled", ex.Message));
        }

        return WriteWorkerResult(outFile, result, new StringBuilder());
    }

    /// <summary>停止服务（提权子进程里用）。</summary>
    private static InstallResult DoStopService()
    {
        if (!IsInstalled())
            return new InstallResult(false, Loc.Get("Svc_Err_NotInstalled"));

        // ⚠️ **先清掉「失败恢复」动作**（sc failure ... actions= ""）。
        //
        // 为什么：服务进程里有些常驻线程不会自己退出（会话管理器、UI 宿主……），
        // `sc stop` 之后 SCM 会等一会儿、然后**强杀**它 ——
        // 强杀在 SCM 看来是"服务失败"，于是失败恢复动作（restart/5000…）
        // 20 秒后又把它拉起来。表现就是"点了停止服务，过一会儿它又自己回来了"。
        //
        // 清掉之后服务就真的停住了；下次启动时服务会把这套恢复动作装回去
        // （见 ScreenLinkWorker 的 ArmFailureRecovery）。
        RunSc($"failure {ServiceName} reset= 86400 actions= \"\"");

        var (code, output) = RunSc("stop " + ServiceName);
        if (code != 0)
            return new InstallResult(false, Loc.Get("Svc_Err_StopFailedShort", code, output.Trim()));

        WaitServiceStop(TimeSpan.FromSeconds(20));
        return new InstallResult(true, Loc.Get("Svc_Ok_Stopped"));
    }

    /// <summary>启动服务（提权子进程里用）。</summary>
    private static InstallResult DoStartService()
    {
        if (!IsInstalled())
            return new InstallResult(false, Loc.Get("Svc_Err_NotInstalled"));

        var (code, output) = RunSc("start " + ServiceName);
        if (code != 0)
            return new InstallResult(false, Loc.Get("Svc_Err_StartFailedShort", code, output.Trim()));
        return new InstallResult(true, Loc.Get("Svc_Ok_Started"));
    }

    /// <summary>
    /// 把结果写进临时文件 —— 提权子进程 → 界面进程的回传通道。
    /// 第一行 OK/FAIL，后面是明细。
    /// </summary>
    private static int WriteWorkerResult(string outFile, InstallResult result, StringBuilder sb)
    {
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
