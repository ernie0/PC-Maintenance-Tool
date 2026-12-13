using System.Runtime.InteropServices;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>
/// 連線期間不讓這台電腦進入睡眠、不關螢幕（Windows 電源要求，和播放影片時一樣）。
/// 用 <c>powercfg /requests</c> 看得到原因文字；連線結束就撤除，電源設定本身不會被改動。
/// 不會擋螢幕保護程式或公司原則的閒置鎖定，那類鎖定仍要對方在電腦前解鎖。
/// </summary>
internal sealed class KeepAwake : IDisposable
{
    private nint _handle;

    private KeepAwake(nint handle) => _handle = handle;

    /// <summary>送出電源要求；系統不支援或失敗時回傳 null（只是少了這項保護，不影響連線）。</summary>
    public static KeepAwake? TryStart(string reason)
    {
        try
        {
            var context = new ReasonContext { Version = 0, Flags = 1 /* POWER_REQUEST_CONTEXT_SIMPLE_STRING */, Reason = reason };
            nint handle = PowerCreateRequest(ref context);
            if (handle == 0 || handle == -1) return null;
            bool display = PowerSetRequest(handle, RequestType.DisplayRequired);
            bool system = PowerSetRequest(handle, RequestType.SystemRequired);
            if (!display && !system) { CloseHandle(handle); return null; }
            return new KeepAwake(handle);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle == 0) return;
        PowerClearRequest(handle, RequestType.DisplayRequired);
        PowerClearRequest(handle, RequestType.SystemRequired);
        CloseHandle(handle);
    }

    private enum RequestType { DisplayRequired = 0, SystemRequired = 1 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(nint handle, RequestType type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(nint handle, RequestType type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
