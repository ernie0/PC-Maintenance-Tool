using System.Runtime.InteropServices;

namespace PcMaintenance.Mac.Core.Platform;

/// <summary>macOS 系統呼叫。只在 Mac 上呼叫；其他平台由呼叫端改用示範資料。</summary>
public static partial class MacNative
{
    private const string LibSystem = "/usr/lib/libSystem.dylib";

    public const int SigTerm = 15;
    public const int SigKill = 9;

    [LibraryImport(LibSystem, EntryPoint = "getuid")]
    private static partial uint GetUidNative();

    [LibraryImport(LibSystem, EntryPoint = "kill", SetLastError = true)]
    private static partial int KillNative(int pid, int signal);

    [LibraryImport(LibSystem, EntryPoint = "mach_host_self")]
    private static partial uint MachHostSelf();

    [LibraryImport(LibSystem, EntryPoint = "host_statistics")]
    private static unsafe partial int HostStatistics(uint host, int flavor, uint* info, ref uint count);

    /// <summary>目前使用者的編號（決定 launchctl 的 gui/&lt;uid&gt; 範圍、哪些程序可以結束）。</summary>
    public static uint CurrentUserId => OperatingSystem.IsMacOS() ? GetUidNative() : 501;

    /// <summary>送訊號給程序。成功回傳 null，失敗回傳 errno。</summary>
    public static int? Signal(int pid, int signal) =>
        KillNative(pid, signal) == 0 ? null : Marshal.GetLastSystemError();

    private static uint _host;

    /// <summary>整台電腦開機以來累計的 CPU 時間刻度（使用者、系統、閒置、低優先）。兩次相減就是這段時間的使用率。</summary>
    public static unsafe CpuTicks? ReadCpuTicks()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        if (_host == 0) _host = MachHostSelf();
        const int HostCpuLoadInfo = 3;
        uint* ticks = stackalloc uint[4];
        uint count = 4;
        if (HostStatistics(_host, HostCpuLoadInfo, ticks, ref count) != 0 || count < 4) return null;
        return new CpuTicks(ticks[0], ticks[1], ticks[2], ticks[3]);
    }
}

public readonly record struct CpuTicks(ulong User, ulong System, ulong Idle, ulong Nice)
{
    public ulong Busy => User + System + Nice;
    public ulong Total => Busy + Idle;

    /// <summary>兩次讀數之間 CPU 忙碌的比例（0～100）。</summary>
    public static double UsagePercent(CpuTicks before, CpuTicks after)
    {
        // 計數是 32 位元，會繞回；用無號相減處理
        ulong busy = unchecked((uint)(after.Busy - before.Busy));
        ulong total = unchecked((uint)(after.Total - before.Total));
        return total == 0 ? 0 : Math.Clamp(busy * 100.0 / total, 0, 100);
    }
}
