// CredentialTyper —— 用 UI Automation 往 Windows 登录界面里填密码并回车。
//
// 为什么需要它：
//   Windows 的安全桌面（Winlogon）禁止任何程序注入键盘：
//       SendInput   → ACCESS_DENIED (5)
//       keybd_event → 同样被拒
//       PostMessage → 凭据界面是 XAML 控件，不处理窗口消息
//   但 UI Automation 是**直接写控件的值**，不走输入队列，因此不受此限制。
//   KVM over IP 类产品就是这么在远程机器的登录界面上填密码的。
//
// 用法：
//   CredentialTyper.exe <凭据窗口 HWND> <密码>
// 密码走 stdin（不进命令行，避免出现在进程列表里）。
//
// 必须运行在目标会话里；脚本会自己把线程切到安全桌面。

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

internal static class CredentialTyper
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder s, int max);

    /// <summary>
    /// 在当前桌面（安全桌面）上找凭据窗口。
    ///
    /// 优先按标题/类名匹配（"Windows 登录" / "Credential Dialog..."），
    /// 找不到再用前台窗口。
    /// </summary>
    private static IntPtr FindCredentialWindow()
    {
        IntPtr found = IntPtr.Zero;

        EnumWindows((h, _) =>
        {
            var title = new StringBuilder(256);
            GetWindowText(h, title, title.Capacity);
            var cls = new StringBuilder(256);
            GetClassName(h, cls, cls.Capacity);

            string t = title.ToString();
            string c = cls.ToString();

            // 凭据窗口的特征：类名带 "Credential Dialog"，
            // 或者标题是 "Windows 登录" / "Windows 安全" / "Sign in"
            if (c.Contains("Credential Dialog") || c.Contains("LogonUI") ||
                t.Contains("Windows 登录") || t.Contains("Windows 安全") ||
                t == "Sign in" || t == "Windows Security")
            {
                found = h;
                return false;   // 停止枚举
            }
            return true;
        }, IntPtr.Zero);

        return found;   // 找不到就返回 0（不要退回前台窗口 —— 可能是别的窗口）
    }

    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_WRITEOBJECTS = 0x0100;
    private const uint DESKTOP_CREATEWINDOW = 0x0200;
    private const uint MAXIMUM_ALLOWED = 0x02000000;

    // ---------- 远程登录：LogonUser + LOGONUI_INFO_4 ----------

    /// <summary>LOGON32_LOGON_INTERACTIVE。</summary>
    private const uint LOGON32_LOGON_INTERACTIVE = 2;

    /// <summary>LOGON32_LOGON_NETWORK（不需要 LOGONUI_INFO_4）。</summary>
    private const uint LOGON32_LOGON_NETWORK = 3;

    /// <summary>
    /// LOGONUI_INFO_4 —— LogonUser 交互式登录时**必须**传的结构。
    ///
    /// 不传的话 LogonUser 会解引用 NULL → 访问冲突（会把调用方进程带崩）。
    /// 这也是为什么这个操作要放在独立进程里做。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGONUI_INFO_4
    {
        public int cbSize;
        public int dwFlags;
        public IntPtr hwndParent;
        public IntPtr hwndLogonUI;
        public IntPtr hbandMaterial;
        public IntPtr hiconMain;
        public IntPtr hiconBanner;
        public IntPtr hwndSafe;
        public IntPtr hCtlContent;
        public int dwResult;
        public IntPtr lpwszPassword;
        public IntPtr lpwszUser;
        public IntPtr lpwszDomain;
        public IntPtr lpwszLogonServer;
        public IntPtr lpwszLogonServerToShow;
        public IntPtr lpwszDefaultDomain;
        public IntPtr lpwszErrorMessage;
        public IntPtr lpwszProfilePath;
        public IntPtr lpwszHomeDirectory;
        public IntPtr lpwszHomeDirectoryDrive;
        public int dwLogonFlags;
        public IntPtr pProviderInfo;
        public IntPtr pDomainLogonInfoProviderInfo;
    }

    /// <summary>
    /// LogonUser。
    ///
    /// ⚠️ 第 6 个参数是 **PLONG lpdwLogonType（输出参数）**，不是 pLogonInfo！
    /// 传 NULL 的话 LogonUser 会往空指针写 → **访问冲突**（进程直接崩）。
    /// 这就是之前"远程登录必崩"的原因。
    /// </summary>
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUser(string lpszUsername, string lpszDomain,
        string lpszPassword, uint dwLogonType, out IntPtr phToken, ref int lpdwLogonType);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess,
        IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string appName, string cmdLine,
        IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags, IntPtr env,
        string curDir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithLogonW(
        string lpDomain, string lpUsername, string lpPassword,
        uint dwLogonFlags, string lpApplicationName, string lpCommandLine,
        uint dwCreationFlags, IntPtr lpEnvironment, ref STARTUPINFO piStartupInfo,
        out PROCESS_INFORMATION piProcessInformation);

    private const uint LOGON_WITH_PROFILE = 0x00000001;
    private const uint LOGON_NETCREDENTIALS_ONLY = 0x00000002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenDesktop(string desktop, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SwitchDesktop(IntPtr hDesktop);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    /// <summary>
    /// 用 CreateProcessWithLogonW 把用户**直接拉进当前会话**并启动桌面。
    ///
    /// 这是目前最靠谱的"远程登录工位机器"的办法：
    /// 它不像 LogonUser 那样要求 logon session，
    /// 而是直接用凭据创建进程 —— 进程就跑在**当前会话**（控制台会话）里，
    /// 于是那个会话有了登录用户：桌面开始渲染、输入也能注入了。
    /// </summary>
    private static int CreateProcessLogon(string user, string domain, string password)
    {
        string explorer = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            lpDesktop = null,
            dwFlags = 0x00000001,
            wShowWindow = 1,
        };

        PROCESS_INFORMATION pi;
        bool ok = CreateProcessWithLogonW(
            string.IsNullOrEmpty(domain) ? null : domain,
            user, password,
            LOGON_WITH_PROFILE,
            explorer, "\"" + explorer + "\"",
            0, IntPtr.Zero, ref si, out pi);

        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            Console.Error.WriteLine("CreateProcessWithLogonW 失败 err=" + err +
                (err == 1326 ? "（密码错误）" : err == 1326 ? "" : ""));
            return err == 1326 ? 21 : 20;
        }

        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        Console.WriteLine("已在当前会话以用户 " + user + " 启动桌面");

        // 把输入桌面切回 Default（否则还停在 Winlogon 的安全桌面上）
        IntPtr desk = OpenDesktop("Default", 0, false, 0x0100);
        if (desk != IntPtr.Zero)
        {
            Console.WriteLine("切回 Default 桌面: " + SwitchDesktop(desk));
            CloseHandle(desk);
        }
        return 0;
    }

    /// <summary>
    /// 用密码直接登录当前会话，并在里面启动桌面。
    ///
    /// 这是**绕过安全桌面**的路：
    /// - 安全桌面不接收注入的键盘（SendInput → ACCESS_DENIED）；
    /// - 凭据界面是 XAML 的，UI Automation 看不到控件；
    /// - 但 `LogonUser(..., LOGON32_LOGON_INTERACTIVE, &LOGONUI_INFO_4)`
    ///   是**正当的登录 API** —— 它会创建交互式 logon session。
    ///
    /// stdin 格式： 用户名 &lt;TAB&gt; 域 &lt;TAB&gt; 密码
    /// </summary>
    private static int RemoteLogon(string user, string domain, string password)
    {
        IntPtr pUser = IntPtr.Zero, pDomain = IntPtr.Zero, pPwd = IntPtr.Zero;
        IntPtr info = Marshal.AllocHGlobal(Marshal.SizeOf<LOGONUI_INFO_4>());
        IntPtr token = IntPtr.Zero;
        try
        {
            pUser = Marshal.StringToHGlobalUni(user ?? "");
            pDomain = Marshal.StringToHGlobalUni(domain ?? "");
            pPwd = Marshal.StringToHGlobalUni(password ?? "");

            var li = new LOGONUI_INFO_4
            {
                cbSize = Marshal.SizeOf<LOGONUI_INFO_4>(),
                lpwszUser = pUser,
                lpwszDomain = pDomain,
                lpwszPassword = pPwd,
            };
            Marshal.StructureToPtr(li, info, false);

            // 先试**交互式登录**（LOGON32_LOGON_INTERACTIVE）：
            //   它创建的是交互式 logon session，令牌带交互登录权限，
            //   能在会话里真正启动桌面（网络登录的令牌没有这个权限）。
            //   注意第 6 个参数是 lpdwLogonType（输出），传 NULL 会访问冲突。
            token = IntPtr.Zero;
            int logonType = 0;
            if (!LogonUser(user ?? "", domain ?? "", password ?? "",
                    LOGON32_LOGON_INTERACTIVE, out token, ref logonType))
            {
                int err1 = Marshal.GetLastWin32Error();
                if (err1 == 1326)
                {
                    Console.Error.WriteLine("LogonUser 失败 err=1326（密码错误）");
                    return 21;
                }
                Console.WriteLine("交互式登录 err=" + err1 + "，改用网络登录");
                token = IntPtr.Zero;
                logonType = 0;
                if (!LogonUser(user ?? "", domain ?? "", password ?? "",
                        LOGON32_LOGON_NETWORK, out token, ref logonType))
                {
                    int err = Marshal.GetLastWin32Error();
                    Console.Error.WriteLine("LogonUser 失败 err=" + err +
                        (err == 1326 ? "（密码错误）" : ""));
                    return err == 1326 ? 21 : 20;
                }
            }

            Console.WriteLine("LogonUser 成功");

            // 复制成主令牌
            IntPtr primary;
            if (!DuplicateTokenEx(token, 0x02000000, IntPtr.Zero, 2, 1, out primary))
            {
                Console.Error.WriteLine("DuplicateTokenEx 失败 err=" + Marshal.GetLastWin32Error());
                return 22;
            }
            CloseHandle(token);
            token = primary;

            // 在本会话里以该用户启动桌面
            string explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = null,
                dwFlags = 0x00000001,
                wShowWindow = 1,
            };
            PROCESS_INFORMATION pi;
            bool ok = CreateProcessAsUser(token, explorer, explorer, IntPtr.Zero, IntPtr.Zero,
                false, 0x04000000, IntPtr.Zero, string.Empty, ref si, out pi);
            if (ok)
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                Console.WriteLine("已启动桌面");
            }
            else
            {
                Console.Error.WriteLine("CreateProcessAsUser 失败 err=" + Marshal.GetLastWin32Error());
            }

            // 把输入桌面切回 Default（否则还停在 Winlogon 的安全桌面上）
            IntPtr desk = OpenDesktop("Default", 0, false, 0x0100);
            if (desk != IntPtr.Zero)
            {
                Console.WriteLine("切回 Default 桌面: " + SwitchDesktop(desk));
                CloseHandle(desk);
            }

            return ok ? 0 : 23;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("远程登录异常: " + ex.Message);
            return 24;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            if (pUser != IntPtr.Zero) Marshal.FreeHGlobal(pUser);
            if (pDomain != IntPtr.Zero) Marshal.FreeHGlobal(pDomain);
            if (pPwd != IntPtr.Zero)
            {
                // 抹掉内存里的密码
                for (int i = 0; i < (password ?? "").Length; i++)
                    Marshal.WriteByte(pPwd, i * 2, 0);
                Marshal.FreeHGlobal(pPwd);
            }
            Marshal.FreeHGlobal(info);
        }
    }

    private static int Main(string[] args)
    {
        // 参数： [0] 凭据窗口 HWND（0 或省略 = 自己找）  [1] 可选 "nosubmit"  [2] 可选 "logon"
        IntPtr hwnd = IntPtr.Zero;
        bool submit = true;
        bool remoteLogon = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "logon") { remoteLogon = true; continue; }
            if (args[i] == "nosubmit") { submit = false; continue; }
            long v;
            if (long.TryParse(args[i], out v) && v != 0) hwnd = new IntPtr(v);
        }

        string line = Console.In.ReadLine() ?? "";

        if (remoteLogon)
        {
            // stdin: 用户名 <TAB> 域 <TAB> 密码
            string[] parts = line.Split('\t');
            string user = parts.Length > 0 ? parts[0] : "";
            string domain = parts.Length > 1 ? parts[1] : "";
            string pwd = parts.Length > 2 ? parts[2] : "";

            // 先用 CreateProcessWithLogonW（最直接：把用户拉进当前会话）
            int r = CreateProcessLogon(user, domain, pwd);
            if (r == 0) return 0;

            // 再退回 LogonUser + CreateProcessAsUser
            Console.WriteLine("CreateProcessWithLogonW 失败，改用 LogonUser");
            return RemoteLogon(user, domain, pwd);
        }

        string password = line;

        // 在**新线程**上做：SetThreadDesktop 要求线程还没用过 USER32，
        // 而进程主线程早就用过（控制台窗口），会返回 ERROR_BUSY(170)。
        int result = 99;
        var t = new Thread(() => result = Work(ref hwnd, password, submit));
        t.IsBackground = false;
        t.Start();
        t.Join();

        return result;
    }

    private static int Work(ref IntPtr hwnd, string password, bool submit)
    {
        if (!AttachToSecureDesktop())
        {
            Console.Error.WriteLine("attach 失败 err=" + Marshal.GetLastWin32Error());
            return 3;
        }

        // 没指定 HWND 就在安全桌面上找凭据窗口
        if (hwnd == IntPtr.Zero) hwnd = FindCredentialWindow();
        if (hwnd == IntPtr.Zero)
        {
            Console.Error.WriteLine("找不到凭据窗口");
            return 4;
        }
        Console.WriteLine("凭据窗口 hwnd=" + hwnd);

        try
        {
            AutomationElement root = AutomationElement.FromHandle(hwnd);
            if (root == null)
            {
                Console.Error.WriteLine("拿不到凭据窗口");
                return 4;
            }

            // 诊断模式：把窗口里能看到的所有控件列出来
            if (Environment.GetEnvironmentVariable("CRED_LIST") == "1")
            {
                Console.WriteLine("=== 凭据窗口里的控件 ===");
                var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                for (int i = 0; i < all.Count; i++)
                {
                    var e = all[i];
                    string name = e.Current.Name;
                    string type = e.Current.ControlType.ProgrammaticName;
                    bool isPw = false;
                    try { isPw = e.Current.IsPassword; } catch { }
                    string cls = "";
                    try { cls = e.Current.ClassName; } catch { }
                    Console.WriteLine("  [" + i + "] " + type + " name='" + name +
                                      "' isPassword=" + isPw + " class='" + cls + "'");
                }
                return 0;
            }

            // 密码框：ControlType 是 Edit，靠 **IsPassword = true** 区分
            // （用户名框也是 Edit；ControlType 里没有 Password 这一项）
            var pwCond = new PropertyCondition(AutomationElement.IsPasswordProperty, true);
            AutomationElement pw = root.FindFirst(TreeScope.Descendants, pwCond);
            if (pw == null)
            {
                // 退一步：找名字里带"密码"的编辑框
                var nameCond = new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.NameProperty, "密码"));
                pw = root.FindFirst(TreeScope.Descendants, nameCond);
            }
            if (pw == null)
            {
                // Windows 11 的登录界面先显示**用户磁贴**，密码框要选中磁贴后才出现。
                // 用 UIA 直接选中磁贴（Invoke / SelectionItem），不用鼠标点击。
                var tileCond = new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));

                AutomationElement tile = root.FindFirst(TreeScope.Descendants, tileCond);
                if (tile != null)
                {
                    // 打印它支持的模式，诊断用
                    try
                    {
                        var pats = tile.GetSupportedPatterns();
                        var names = new string[pats.Length];
                        for (int i = 0; i < pats.Length; i++) names[i] = pats[i].ProgrammaticName;
                        Console.WriteLine("磁贴支持的模式: " + string.Join(", ", names));
                    }
                    catch { }

                    var treeWalker = TreeWalker.ControlViewWalker;

                    bool acted = false;
                    try
                    {
                        var ip = (InvokePattern)tile.GetCurrentPattern(InvokePattern.Pattern);
                        ip.Invoke();
                        acted = true;
                    }
                    catch { }
                    if (!acted)
                    {
                        try
                        {
                            var sp = (SelectionItemPattern)tile.GetCurrentPattern(SelectionItemPattern.Pattern);
                            sp.Select();
                            acted = true;
                        }
                        catch { }
                    }
                    if (!acted)
                    {
                        // 磁贴本身不可点 → 点它里面的文字/图片
                        var child = treeWalker.GetFirstChild(tile);
                        int guard = 0;
                        while (child != null && guard++ < 8)
                        {
                            try
                            {
                                var ip2 = (InvokePattern)child.GetCurrentPattern(InvokePattern.Pattern);
                                ip2.Invoke();
                                acted = true;
                                break;
                            }
                            catch { }
                            try
                            {
                                var sp2 = (SelectionItemPattern)child.GetCurrentPattern(SelectionItemPattern.Pattern);
                                sp2.Select();
                                acted = true;
                                break;
                            }
                            catch { }
                            child = treeWalker.GetNextSibling(child);
                        }
                    }

                    Console.WriteLine("选中用户磁贴: " + acted + " name='" + tile.Current.Name + "'");

                    // 打印磁贴的坐标 —— 用来验证"鼠标注入"能不能点到它
                    try
                    {
                        var r = tile.Current.BoundingRectangle;
                        Console.WriteLine("磁贴坐标: x=" + (int)r.X + " y=" + (int)r.Y +
                                          " w=" + (int)r.Width + " h=" + (int)r.Height +
                                          " 中心=(" + (int)(r.X + r.Width / 2) + "," +
                                          (int)(r.Y + r.Height / 2) + ")");
                    }
                    catch { }
                    if (acted)
                    {
                        Thread.Sleep(1000);
                        pw = root.FindFirst(TreeScope.Descendants, pwCond);
                    }
                }
            }

            if (pw == null)
            {
                // 找不到就把控件树打出来，方便诊断（凭据界面是 XAML 的，结构不直观）
                Console.WriteLine("=== 凭据窗口里的控件（没找到密码框）===");
                try
                {
                    // 用 **Raw 视图**遍历 —— Control 视图会把 XAML 的内容裁掉
                    var raw = TreeWalker.RawViewWalker;
                    var child = raw.GetFirstChild(root);
                    int depth = 0;
                    while (child != null && depth < 120)
                    {
                        string nm = "", ty = "", cls = "";
                        bool isPw = false;
                        try { nm = child.Current.Name; } catch { }
                        try { ty = child.Current.ControlType.ProgrammaticName; } catch { }
                        try { isPw = child.Current.IsPassword; } catch { }
                        try { cls = child.Current.ClassName; } catch { }
                        Console.WriteLine("  " + ty + " name='" + nm +
                                          "' isPassword=" + isPw + " class='" + cls + "'");
                        if (isPw)
                        {
                            pw = child;
                            break;
                        }
                        child = raw.GetNextSibling(child);
                        if (child == null)
                        {
                            child = raw.GetFirstChild(root);
                            depth++;
                            if (child == null) break;
                        }
                    }
                }
                catch (Exception ex2)
                {
                    Console.WriteLine("  枚举失败: " + ex2.Message);
                }
                if (pw != null) Console.WriteLine("在 Raw 视图里找到密码框了");
            }

            if (pw == null)
            {
                Console.Error.WriteLine("找不到密码输入框");
                return 5;
            }

            var vp = (ValuePattern)pw.GetCurrentPattern(ValuePattern.Pattern);
            vp.SetValue(password);
            Console.WriteLine("密码已填入");

            if (submit)
            {
                var btnCond = new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Button);
                AutomationElement btn = root.FindFirst(TreeScope.Descendants, btnCond);
                if (btn != null)
                {
                    var ip = (InvokePattern)btn.GetCurrentPattern(InvokePattern.Pattern);
                    ip.Invoke();
                    Console.WriteLine("已提交");
                }
                else
                {
                    Console.Error.WriteLine("找不到登录按钮");
                    return 6;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("失败: " + ex.Message);
            return 7;
        }
    }

    /// <summary>把当前线程切到输入桌面（安全桌面）。</summary>
    private static bool AttachToSecureDesktop()
    {
        uint[] masks =
        {
            DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_CREATEWINDOW,
            DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS,
            DESKTOP_READOBJECTS,
            MAXIMUM_ALLOWED,
        };

        foreach (uint m in masks)
        {
            IntPtr h = OpenInputDesktop(0, false, m);
            if (h == IntPtr.Zero) continue;
            bool ok = SetThreadDesktop(h);
            CloseHandle(h);
            if (ok) return true;
        }
        return false;
    }
}
