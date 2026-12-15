using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PcMaintenance.Remote.AgentSvc;

/// <summary>
/// 以 LocalSystem 身分（session 0）把指定程式啟動進「使用中的互動桌面工作階段」。
/// session 0 本身看不到使用者桌面，所以服務必須用使用中工作階段的使用者權杖
/// （WTSQueryUserToken）呼叫 CreateProcessAsUser，讓被控端 agent 跑在使用者桌面、
/// 才抓得到畫面、送得了鍵鼠。登入畫面（尚無使用者登入）取不到使用者權杖，屬 OS 限制，
/// 需實機登入測試，見服務註解。
/// </summary>
internal static class SessionLauncher
{
    public static int ActiveConsoleSessionId() => (int)WTSGetActiveConsoleSessionId();

    /// <summary>取得使用中主控台工作階段的使用者權杖；尚無人登入（登入畫面）時回傳 false。</summary>
    public static bool TryGetActiveUserToken(out IntPtr primaryToken)
    {
        primaryToken = IntPtr.Zero;
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF) return false; // 無使用中主控台工作階段

        if (!WTSQueryUserToken(sessionId, out IntPtr userToken))
            return false; // 登入畫面等尚無互動使用者

        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>() };
            bool ok = DuplicateTokenEx(
                userToken, TOKEN_ALL_ACCESS, ref sa,
                SECURITY_IMPERSONATION_LEVEL.SecurityIdentification,
                TOKEN_TYPE.TokenPrimary, out primaryToken);
            return ok;
        }
        finally { CloseHandle(userToken); }
    }

    /// <summary>把 exePath 啟動進使用中使用者的桌面（winsta0\default），回傳子程序 PID；失敗回 -1。</summary>
    public static int LaunchInActiveSession(string exePath, string arguments)
    {
        if (!TryGetActiveUserToken(out IntPtr token))
            return -1;
        EnableServicePrivileges();

        IntPtr env = IntPtr.Zero;
        try
        {
            if (!CreateEnvironmentBlock(out env, token, inherit: false))
                env = IntPtr.Zero;

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
            };

            string cmd = arguments.Length == 0
                ? $"\"{exePath}\""
                : $"\"{exePath}\" {arguments}";

            bool ok = CreateProcessAsUser(
                token, null, cmd, IntPtr.Zero, IntPtr.Zero, bInheritHandles: false,
                CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW,
                env, Path.GetDirectoryName(exePath), ref si, out PROCESS_INFORMATION pi);

            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUser 失敗");

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return (int)pi.dwProcessId;
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            CloseHandle(token);
        }
    }

    /// <summary>
    /// 以系統帳號（服務自己的權杖、改到使用中的工作階段）啟動程式，用在只有系統帳號才做得到的安全桌面程式。
    /// 回傳子程序 PID；失敗回 -1。
    /// </summary>
    public static int LaunchAsSystemInSession(string exePath, string arguments, int sessionId)
    {
        EnableServicePrivileges();
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID, out IntPtr own))
            return -1;
        IntPtr token = IntPtr.Zero;
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>() };
            if (!DuplicateTokenEx(own, TOKEN_ALL_ACCESS, ref sa, SECURITY_IMPERSONATION_LEVEL.SecurityIdentification,
                    TOKEN_TYPE.TokenPrimary, out token))
                return -1;
            uint session = (uint)sessionId;
            if (!SetTokenInformation(token, TokenSessionId, ref session, sizeof(uint)))
                return -1;

            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            string cmd = $"\"{exePath}\" {arguments}";
            if (!CreateProcessAsUser(token, null, cmd, IntPtr.Zero, IntPtr.Zero, bInheritHandles: false,
                    CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(exePath), ref si, out PROCESS_INFORMATION pi))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "以系統帳號啟動安全桌面程式失敗");
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return (int)pi.dwProcessId;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            CloseHandle(own);
        }
    }

    /// <summary>
    /// 改權杖的工作階段要 SeTcbPrivilege、建立別的權杖的程序要 SeAssignPrimaryToken／SeIncreaseQuota；
    /// 系統帳號的服務都有，但不一定預設啟用，這裡先打開（沒有的特權打不開，也不影響）。
    /// </summary>
    private static void EnableServicePrivileges()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr own)) return;
        try
        {
            foreach (string name in new[] { "SeTcbPrivilege", "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege" })
            {
                if (!LookupPrivilegeValue(null, name, out long luid)) continue;
                var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                AdjustTokenPrivileges(own, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally { CloseHandle(own); }
    }

    public static void CloseTokenQuietly(IntPtr token)
    {
        if (token != IntPtr.Zero) CloseHandle(token);
    }

    public static void KillQuietly(int pid)
    {
        if (pid <= 0) return;
        try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); }
        catch { /* 已結束 */ }
    }

    // ---- Win32 ----
    const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    const uint CREATE_NO_WINDOW = 0x08000000;
    const uint TOKEN_ALL_ACCESS = 0xF01FF;
    const uint TOKEN_DUPLICATE = 0x0002, TOKEN_QUERY = 0x0008, TOKEN_ADJUST_DEFAULT = 0x0080, TOKEN_ADJUST_SESSIONID = 0x0100;
    const int TokenSessionId = 12;
    const uint TOKEN_ADJUST_PRIVILEGES = 0x0020, SE_PRIVILEGE_ENABLED = 0x0002;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public long Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool LookupPrivilegeValue(string? systemName, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAll, ref TOKEN_PRIVILEGES newState,
        int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, ref uint tokenInformation, int tokenInformationLength);

    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQueryUserToken(uint SessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(IntPtr hExistingToken, uint dwDesiredAccess,
        ref SECURITY_ATTRIBUTES lpTokenAttributes, SECURITY_IMPERSONATION_LEVEL ImpersonationLevel,
        TOKEN_TYPE TokenType, out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(IntPtr hToken, string? lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    enum SECURITY_IMPERSONATION_LEVEL { SecurityAnonymous, SecurityIdentification, SecurityImpersonation, SecurityDelegation }
    enum TOKEN_TYPE { TokenPrimary = 1, TokenImpersonation }

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }
}
