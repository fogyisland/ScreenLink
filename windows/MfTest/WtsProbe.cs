using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 会话枚举 API 的独立验证（与 ScreenLink.Service 中的调用方式一致）。
/// </summary>
internal static class WtsProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SESS
    {
        public uint SessionId;
        public IntPtr WinStationName;
        public uint State;
        public uint Pad;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", ExactSpelling = true, SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr server,
        uint reserved,
        uint version,      // 必须为 1
        out IntPtr sessionInfo,
        out uint count);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        uint count = 0;
        IntPtr info = IntPtr.Zero;
        bool ok = WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out info, out count);
        Console.WriteLine($"WTSEnumerateSessionsW -> ok={ok} count={count} err={Marshal.GetLastWin32Error()}");
        Console.WriteLine($"sizeof(SESS) = {Marshal.SizeOf(typeof(SESS))}");
        Console.WriteLine($"WTSGetActiveConsoleSessionId = {WTSGetActiveConsoleSessionId()}");

        int size = Marshal.SizeOf(typeof(SESS));
        for (uint k = 0; k < count; k++)
        {
            var si = (SESS)Marshal.PtrToStructure(
                new IntPtr(info.ToInt64() + (long)k * size), typeof(SESS));

            IntPtr tok = IntPtr.Zero;
            bool hasTok = WTSQueryUserToken(si.SessionId, out tok);
            Console.WriteLine($"  sid={si.SessionId} state={si.State} token={hasTok} tokErr={Marshal.GetLastWin32Error()}");
            if (tok != IntPtr.Zero) CloseHandle(tok);
        }
    }
}
