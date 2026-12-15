using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PcMaintenance.Remote.Agent.SecureDesktop;

/// <summary>
/// 目前接收鍵盤滑鼠的桌面（「輸入桌面」）。平常是 Default；出現 UAC 權限確認、鎖定畫面、登入畫面時，
/// Windows 會切到另一個安全桌面（Winlogon 等）。一般權限的程式打不開安全桌面，只有系統帳號可以。
/// </summary>
public static class InputDesktop
{
    /// <summary>目前輸入桌面的名稱；打不開（一般權限碰到安全桌面）時為 null。</summary>
    public static string? CurrentName()
    {
        IntPtr desk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (desk == IntPtr.Zero) return null;
        try { return NameOf(desk); }
        finally { CloseDesktop(desk); }
    }

    /// <summary>不是一般的 Default 桌面就算安全桌面。名稱讀不到（null）不算，交給呼叫端決定。</summary>
    public static bool IsSecure(string? name) => name is not null && !name.Equals("Default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 讓呼叫的執行緒切到目前的輸入桌面（之後在這條執行緒擷取畫面、送鍵盤滑鼠，都作用在那個桌面）。
    /// 執行緒上不能有視窗或掛勾，所以要用專門的執行緒。用完要 Dispose 關掉桌面控制代碼。
    /// </summary>
    public sealed class Attachment : IDisposable
    {
        private IntPtr _desk;

        private Attachment(IntPtr desk, string name) { _desk = desk; Name = name; }

        public string Name { get; }

        public static Attachment AttachCurrentThread()
        {
            IntPtr desk = OpenInputDesktop(0, false, GENERIC_ALL);
            if (desk == IntPtr.Zero) desk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP);
            if (desk == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "打不開目前的輸入桌面");
            if (!SetThreadDesktop(desk))
            {
                int error = Marshal.GetLastWin32Error();
                CloseDesktop(desk);
                throw new Win32Exception(error, "無法切到目前的輸入桌面");
            }
            return new Attachment(desk, NameOf(desk) ?? "");
        }

        public void Dispose()
        {
            // 執行緒仍在使用中的桌面關不掉（CloseDesktop 會失敗）；切換時先附加新的再放舊的，結束時隨執行緒一起放。
            if (_desk != IntPtr.Zero && CloseDesktop(_desk)) _desk = IntPtr.Zero;
        }
    }

    private static string? NameOf(IntPtr desk)
    {
        GetUserObjectInformation(desk, UOI_NAME, IntPtr.Zero, 0, out int needed);
        if (needed <= 0) return null;
        IntPtr buffer = Marshal.AllocHGlobal(needed);
        try
        {
            return GetUserObjectInformation(desk, UOI_NAME, buffer, needed, out _) ? Marshal.PtrToStringUni(buffer) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private const uint DESKTOP_READOBJECTS = 0x0001, DESKTOP_WRITEOBJECTS = 0x0080, DESKTOP_SWITCHDESKTOP = 0x0100;
    private const uint GENERIC_ALL = 0x10000000;
    private const int UOI_NAME = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, IntPtr pvInfo, int nLength, out int lpnLengthNeeded);
}
