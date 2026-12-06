using System.Runtime.InteropServices;
using System.Text;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 令牌权限探针（诊断用）。
///
/// 用途：搞清楚"服务能不能用 SYSTEM 令牌进别的会话"这件事。
/// 要看三件事：
///   1. 当前令牌里到底有哪些权限（SeDebugPrivilege 在不在）；
///   2. AdjustTokenPrivileges 能不能把 SeDebugPrivilege 打开；
///   3. SetTokenInformation(TokenSessionId) 能不能把令牌改成别的会话。
///
/// 用法：MfTest.exe token &lt;输出文件&gt; [目标会话ID]
/// </summary>
internal static class TokenProbe
{
    public static void Run(string[] args)
    {
        string outPath = args.Length > 1 ? args[1] : @"C:\ProgramData\ScreenLink\logs\token-probe.txt";
        int targetSession = args.Length > 2 && int.TryParse(args[2], out int s) ? s : 1;

        var sb = new StringBuilder();
        try
        {
            RunCore(outPath, targetSession, sb);
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("!! 异常: " + ex);
        }
        finally
        {
            Write(outPath, sb.ToString());
        }
    }

    private static void RunCore(string outPath, int targetSession, StringBuilder sb)
    {
        sb.AppendLine($"=== 令牌探针 {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
        sb.AppendLine($"进程 PID={Environment.ProcessId}, SessionId={GetCurrentSessionId()}");
        sb.AppendLine($"用户名={GetCurrentUserName()}");
        sb.AppendLine();

        IntPtr token = IntPtr.Zero;
        if (!OpenProcessToken(GetCurrentProcess(),
                TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY |
                TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID | TOKEN_ADJUST_PRIVILEGES,
                out token))
        {
            sb.AppendLine($"OpenProcessToken 失败 err={Marshal.GetLastWin32Error()}");
            return;
        }

        sb.AppendLine("--- 令牌里的权限 ---");
        DumpPrivileges(token, sb);

        sb.AppendLine();
        sb.AppendLine("--- 逐个尝试打开候选权限 ---");
        // 改令牌的 SessionId 需要 SE_TCB_NAME 或 SeDebugPrivilege。
        string[] candidates =
        {
            "SeDebugPrivilege", "SeTcbPrivilege", "SeAssignPrimaryTokenPrivilege",
            "SeIncreaseQuotaPrivilege", "SeImpersonatePrivilege", "SeCreateTokenPrivilege",
        };

        foreach (string priv in candidates)
        {
            // 每次都用**干净的副本**，避免前一次的影响
            IntPtr fresh = IntPtr.Zero;
            if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out fresh))
            {
                sb.AppendLine($"  {priv}: DuplicateTokenEx 失败 err={Marshal.GetLastWin32Error()}");
                continue;
            }

            bool ok = EnableDebug(fresh, priv, sb);

            // 打开成功 → 试着改 SessionId
            // （不管 AdjustTokenPrivileges 报什么错，都试一次 ——
            //   last error 不可靠，真正的判据是 SetTokenInformation 有没有成功）
            int sid = targetSession;
            bool setOk = SetTokenInformation(fresh, 12 /*TokenSessionId*/, ref sid, sizeof(int));
            sb.AppendLine($"  {priv}: AdjustPrivilege={ok}, SetTokenInformation(TokenSessionId={targetSession}) = {setOk}" +
                          (setOk ? "" : $" err={Marshal.GetLastWin32Error()}"));

            if (setOk)
            {
                sb.AppendLine("    ✔ 改 SessionId 成功（可用这个令牌启动进程）");
            }

            CloseHandle(fresh);
        }

        sb.AppendLine();
        sb.AppendLine("--- 另一种 TOKEN_PRIVILEGES 布局（数组偏移 4，没有 Control 字段）---");
        // GetTokenInformation 返回的权限数组是从偏移 4 开始的（没有 Control），
        // 那 AdjustTokenPrivileges 的**输入**是不是也是这个布局？试一下。
        foreach (string priv in new[] { "SeDebugPrivilege", "SeTcbPrivilege" })
        {
            IntPtr fresh = IntPtr.Zero;
            if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out fresh))
                continue;

            bool ok = EnableDebugNoControl(fresh, priv, sb);
            int sid = targetSession;
            bool setOk = SetTokenInformation(fresh, 12, ref sid, sizeof(int));
            sb.AppendLine($"  {priv}: Adjust(无Control)={ok}, SetTokenInformation = {setOk}" +
                          (setOk ? "" : $" err={Marshal.GetLastWin32Error()}"));

            if (setOk)
            {
                sb.AppendLine("    ✔ 改 SessionId 成功");
            }
            CloseHandle(fresh);
        }

        sb.AppendLine();
        sb.AppendLine("--- 直接改原令牌副本 ---");
        IntPtr dup = IntPtr.Zero;
        if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out dup))
        {
            sb.AppendLine($"DuplicateTokenEx 失败 err={Marshal.GetLastWin32Error()}");
            Write(outPath, sb.ToString());
            return;
        }

        int sid2 = targetSession;
        bool setOk2 = SetTokenInformation(dup, 12 /*TokenSessionId*/, ref sid2, sizeof(int));
        sb.AppendLine($"SetTokenInformation(TokenSessionId={targetSession}) = {setOk2}" +
                      (setOk2 ? "" : $" err={Marshal.GetLastWin32Error()}"));

        if (setOk2)
        {
            sb.AppendLine("令牌 SessionId 已改");
        }

        // ---- 终极验证：能不能用改过的令牌在目标会话里起进程 ----
        sb.AppendLine();
        sb.AppendLine("--- 用改过 SessionId 的令牌启动进程（验证）---");
        IntPtr procTok = IntPtr.Zero;
        if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out procTok))
        {
            sb.AppendLine($"DuplicateTokenEx 失败 err={Marshal.GetLastWin32Error()}");
            Write(outPath, sb.ToString());
            return;
        }

        int sid3 = targetSession;
        if (SetTokenInformation(procTok, 12, ref sid3, sizeof(int)))
        {
            sb.AppendLine("令牌 SessionId 已改为 {targetSession}");

            string cmd = "/c ping -n 30 127.0.0.1 > nul";

            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
            if (CreateProcessAsUser(procTok, @"C:\Windows\System32\cmd.exe", cmd, IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, null, ref si, out PROCESS_INFORMATION pi))
            {
                System.Threading.Thread.Sleep(1500);
                ProcessIdToSessionId((uint)pi.dwProcessId, out uint realSid);
                sb.AppendLine($"  该进程实际所在会话 = {realSid}（目标 {targetSession}）");
                TerminateProcess(pi.hProcess, 0);
                WaitForSingleObject(pi.hProcess, 5000);
            }
            else
            {
                sb.AppendLine($"CreateProcessAsUser 失败 err={Marshal.GetLastWin32Error()}");
            }
        }
        else
        {
            sb.AppendLine($"SetTokenInformation 失败 err={Marshal.GetLastWin32Error()}，无法做进程级验证");
        }

        // (结果由外层 finally 统一写盘)
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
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

    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? appName, string? cmdLine,
        IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags,
        IntPtr env, string? curDir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint ms);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr handle, out int exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr handle, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static void DumpPrivileges(IntPtr token, StringBuilder sb)
    {
        try
        {
            if (!GetTokenInformation(token, TokenPrivileges, IntPtr.Zero, 0, out int len))
            {
                if (len <= 0 || len > 64 * 1024)
                {
                    sb.AppendLine($"  (获取长度失败 len={len})");
                    return;
                }
            }
            if (len <= 0 || len > 64 * 1024)
            {
                sb.AppendLine($"  (长度异常 len={len})");
                return;
            }

            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                if (!GetTokenInformation(token, TokenPrivileges, buf, len, out _))
                {
                    sb.AppendLine("  (读取失败)");
                    return;
                }

                byte[] raw = new byte[len];
                Marshal.Copy(buf, raw, 0, len);

                sb.AppendLine($"  len={len}  原始字节(前 64): {Convert.ToHexString(raw, 0, Math.Min(64, raw.Length))}");

                int count = BitConverter.ToInt32(raw, 0);
                sb.AppendLine($"  PrivilegeCount = {count}");

                // 两种可能的布局：
                //   A) count(4) + control(4) + 数组[12]  → 数组起点 8
                //   B) count(4) + 数组[12]              → 数组起点 4（GetTokenInformation 会省掉 Control）
                // 把两种都解一遍，看哪种能解出合理的 LUID。
                for (int baseOffset = 4; baseOffset <= 8; baseOffset += 4)
                {
                    sb.AppendLine($"  --- 按数组偏移 {baseOffset} 解析 ---");
                    for (int i = 0; i < count && baseOffset + i * 12 + 12 <= raw.Length; i++)
                    {
                        int off = baseOffset + i * 12;
                        uint low = BitConverter.ToUInt32(raw, off);
                        int high = BitConverter.ToInt32(raw, off + 4);
                        uint attr = BitConverter.ToUInt32(raw, off + 8);

                        var luid = new LUID { LowPart = low, HighPart = high };
                        var name = new StringBuilder(256);
                        int nlen = name.Capacity;
                        if (LookupPrivilegeName(null, ref luid, name, ref nlen))
                            sb.AppendLine($"    [{i}] {name} (luid={low},{high}) attrs=0x{attr:X}");
                        else
                            sb.AppendLine($"    [{i}] <未知> (luid={low},{high}) attrs=0x{attr:X}");
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  异常: {ex}");
        }
    }

    private static bool EnableDebug(IntPtr token, string privilege, StringBuilder sb)
    {
        LUID luid;
        if (!LookupPrivilegeValue(null, privilege, out luid))
        {
            sb.AppendLine($"  LookupPrivilegeValue 失败 err={Marshal.GetLastWin32Error()}");
            return false;
        }
        sb.AppendLine($"  LookupPrivilegeValue({privilege}) -> Luid={{{luid.LowPart},{luid.HighPart}}}");

        var tp = new TOKEN_PRIVILEGES
        {
            PrivilegeCount = 1,
            Control = 0,
            Privilege = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = 2 },
        };

        int size = Marshal.SizeOf<TOKEN_PRIVILEGES>();
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(tp, buf, false);

            // 顺便把要传的字节打出来核对结构布局
            byte[] rawTp = new byte[size];
            Marshal.Copy(buf, rawTp, 0, size);
            sb.AppendLine($"    TOKEN_PRIVILEGES({size} 字节) = {Convert.ToHexString(rawTp)}");

            // 关键：先把 last error 清零。
            // AdjustTokenPrivileges 成功时**不一定**把 last error 置 0，
            // 残留的旧值会被误读成 ERROR_NOT_ALL_ASSIGNED(1300)。
            Marshal.SetLastSystemError(0);

            bool ok = AdjustTokenPrivileges(token, false, buf, size, IntPtr.Zero, IntPtr.Zero);
            int err = Marshal.GetLastWin32Error();
            sb.AppendLine($"  {privilege}: AdjustTokenPrivileges = {ok}, GetLastError = {err}" +
                          (err == 1300 ? " (1300 = NOT_ALL_ASSIGNED)" : ""));
            return ok;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>
    /// 用「数组偏移 4、没有 Control 字段」的布局打开权限。
    /// （GetTokenInformation 返回的正是这个布局，所以内核的输入结构可能也一样。）
    /// </summary>
    private static bool EnableDebugNoControl(IntPtr token, string privilege, StringBuilder sb)
    {
        LUID luid;
        if (!LookupPrivilegeValue(null, privilege, out luid)) return false;

        // { DWORD count; LUID_AND_ATTRIBUTES priv[1]; } = 4 + 12 = 16 字节
        IntPtr buf = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.WriteInt32(buf, 0, 1);
            Marshal.WriteInt32(buf, 4, unchecked((int)luid.LowPart));
            Marshal.WriteInt32(buf, 8, luid.HighPart);
            Marshal.WriteInt32(buf, 12, 2 /*SE_PRIVILEGE_ENABLED*/);

            Marshal.SetLastSystemError(0);
            bool ok = AdjustTokenPrivileges(token, false, buf, 16, IntPtr.Zero, IntPtr.Zero);
            int err = Marshal.GetLastWin32Error();
            sb.AppendLine($"    [无Control布局] {privilege}: Adjust={ok}, err={err}");
            return ok && err != 1300;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void Write(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"写文件失败: {ex.Message}");
        }
        Console.WriteLine(text);
    }

    private static int GetCurrentSessionId()
    {
        uint sid;
        return ProcessIdToSessionId(GetCurrentProcessId(), out sid) == 0 ? -1 : (int)sid;
    }

    private static string GetCurrentUserName()
    {
        try
        {
            return System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        }
        catch { return "?"; }
    }

    // ---------- Win32 ----------

    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0008;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_SESSIONID = 0x0010;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenPrivileges = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public uint Control;
        public LUID_AND_ATTRIBUTES Privilege;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess,
        IntPtr tokenAttributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref int tokenInformation, int tokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
        IntPtr newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeName(string? systemName, ref LUID luid,
        StringBuilder name, ref int returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenSessionId(IntPtr token, out int sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ProcessIdToSessionId(uint pid, out uint sid);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();
}
