using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScreenLink.Service;

/// <summary>
/// Agent 启动失败的诊断矩阵。
///
/// 已知现象：CreateProcessAsUser 成功（拿到了 PID），但进程立刻以
/// 0xC0000142 (STATUS_DLL_INIT_FAILED) 退出，且 Agent 自己的日志文件都没建起来
/// —— 说明死在 Main 之前（.NET 宿主初始化阶段）。
///
/// 这个类用最小化的探针进程（cmd /c exit）遍历各种启动组合，
/// 找出到底哪一环出了问题：桌面名？创建标志？还是程序本身？
/// </summary>
internal static class LaunchDiagnostics
{
    public static void Run(uint sessionId, string agentPath, Action<string> log)
    {
        log("=== 启动诊断 ===");

        IntPtr token = IntPtr.Zero;
        try
        {
            if (!WTSQueryUserToken(sessionId, out token) || token == IntPtr.Zero)
            {
                log($"  WTSQueryUserToken 失败: {Marshal.GetLastWin32Error()}");
                return;
            }

            if (!CreateEnvironmentBlock(out IntPtr env, token, false))
            {
                log($"  CreateEnvironmentBlock 失败: {Marshal.GetLastWin32Error()}");
                env = IntPtr.Zero;
            }

            // 会话自己的窗口站名（RDP 会话是 "RDP-Tcp#0"，控制台是 "WinSta0"）
            string stationName = GetWinStationName(sessionId);
            log($"  会话 {sessionId} 的窗口站名 = {stationName}");
            string realDesktop = $"{stationName}\\Default";

            // 探针：cmd /c exit —— 最小依赖，用来区分「会话/桌面问题」与「程序问题」
            TryCreate(log, "A: cmd, 桌面=null", token, env, null, 0x0400);

            // 关键组合：{窗口站名}\Default
            TryCreate(log, $"B: cmd, 桌面={realDesktop}", token, env, realDesktop, 0x0400);

            // 对照组：几种猜测的写法
            TryCreate(log, "C: cmd, 桌面=WinSta0\\Default", token, env, "WinSta0\\Default", 0x0400);
            TryCreate(log, "D: cmd, 桌面=Default", token, env, "Default", 0x0400);

            // 再试真正的 Agent
            string agentCmd = $"\"{agentPath}\" --config \"C:\\ProgramData\\ScreenLink\\screenlink.json\" --session {sessionId}";
            TryCreate(log, "F: Agent, 桌面=null", token, env, null, 0x0400, agentCmd);
            TryCreate(log, $"G: Agent, 桌面={realDesktop}", token, env, realDesktop, 0x0400, agentCmd);

            // 变体：CreateProcessWithTokenW（需要 SeImpersonate，LocalSystem 拥有）
            IntPtr dup = IntPtr.Zero;
            if (DuplicateTokenEx(token, 0xF01FF, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out dup))
            {
                TryCreateWithToken(log, "H: Agent, CreateProcessWithTokenW, 桌面=null", dup, null,
                    $"\"{agentPath}\" --config \"C:\\ProgramData\\ScreenLink\\screenlink.json\" --session {sessionId}");
                TryCreateWithToken(log, "I: Agent, CreateProcessWithTokenW, 桌面=RDP-Tcp#0\\WinSta0\\Default", dup,
                    "RDP-Tcp#0\\WinSta0\\Default",
                    $"\"{agentPath}\" --config \"C:\\ProgramData\\ScreenLink\\screenlink.json\" --session {sessionId}");
                CloseHandle(dup);
            }
            else
            {
                log($"  DuplicateTokenEx 失败: {Marshal.GetLastWin32Error()}");
            }

            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }

        log("=== 诊断结束 ===");
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId, int infoClass,
        out IntPtr buffer, ref int bytesReturned);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    /// <summary>会话的窗口站名（WTSWinStationName）。</summary>
    private static string GetWinStationName(uint sessionId)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            int bytes = 0;
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, 6 /*WTSWinStationName*/,
                    out buffer, ref bytes) && buffer != IntPtr.Zero)
            {
                return Marshal.PtrToStringUni(buffer) ?? "";
            }
        }
        catch { }
        finally { if (buffer != IntPtr.Zero) LocalFree(buffer); }
        return "";
    }

    private static void TryCreate(Action<string> log, string label, IntPtr token, IntPtr env,                                  string? desktop, uint flags, string? commandLine = null)
    {
        commandLine ??= "cmd.exe /c exit 0";

        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            lpDesktop = desktop,
            dwFlags = STARTF_USESHOWWINDOW,
            wShowWindow = 0,
        };

        if (!CreateProcessAsUser(token, null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                flags, env, null, ref si, out PROCESS_INFORMATION pi))
        {
            log($"  {label}: CreateProcessAsUser 失败 err={Marshal.GetLastWin32Error()}");
            return;
        }

        log($"  {label}: 已创建 PID={pi.dwProcessId}，等待退出…");
        WaitForSingleObject(pi.hProcess, 15000);
        int code = -1;
        GetExitCodeProcess(pi.hProcess, out code);
        log($"  {label}: 退出码 = 0x{code:X8} ({code}){(code == 0 ? "  ✓ 成功" : "")}");
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }

    private static void TryCreateWithToken(Action<string> log, string label, IntPtr token, string? desktop,
                                           string commandLine)
    {
        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            lpDesktop = desktop,
            dwFlags = STARTF_USESHOWWINDOW,
            wShowWindow = 0,
        };

        if (!CreateProcessWithTokenW(token, 0, null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, null, ref si, out PROCESS_INFORMATION pi))
        {
            log($"  {label}: 失败 err={Marshal.GetLastWin32Error()}");
            return;
        }

        log($"  {label}: 已创建 PID={pi.dwProcessId}，等待退出…");
        WaitForSingleObject(pi.hProcess, 15000);
        int code = -1;
        GetExitCodeProcess(pi.hProcess, out code);
        log($"  {label}: 退出码 = 0x{code:X8} ({code}){(code == 0 ? "  ✓ 成功" : "")}");
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }

    // ---------- Win32 ----------

    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;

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

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? applicationName, string? commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
        IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    // 注意：CreateProcessWithTokenW 在 advapi32.dll，不在 kernel32.dll
    [DllImport("advapi32.dll", EntryPoint = "CreateProcessWithTokenW", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string? applicationName,
        string? commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr handle, out int exitCode);
}
