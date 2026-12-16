using System.Globalization;
using System.Runtime.InteropServices;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.Processes;

public sealed record ProcInfo(int Pid, int ParentPid, uint Uid, double Cpu, long MemoryBytes, string Path)
{
    public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } n ? n : Path;
}

/// <summary>同一個 App 的所有程序合成一列（例如瀏覽器的各個輔助程序），跟「活動監視器」一樣。</summary>
public sealed record ProcGroup
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    /// <summary>App 的位置（…/名稱.app）；不是 App 的背景程式為 null。</summary>
    public string? AppPath { get; init; }
    public required IReadOnlyList<ProcInfo> Processes { get; init; }
    public bool IsMine { get; init; }
    public bool IsProtected { get; init; }
    /// <summary>電腦維護工具自己。</summary>
    public bool IsSelf { get; init; }

    public double Cpu => Processes.Sum(p => p.Cpu);
    public long MemoryBytes => Processes.Sum(p => p.MemoryBytes);
    public bool IsApp => AppPath is not null;
    public bool CanEnd => IsMine && !IsProtected;

    /// <summary>App 的主程式（Contents/MacOS 底下那一個）；找不到時取 PID 最小的。</summary>
    public ProcInfo Main => Processes.FirstOrDefault(p => AppPath is not null && MacProcesses.IsMainExecutable(AppPath, p.Path))
                            ?? Processes.MinBy(p => p.Pid)!;
}

public static class MacProcesses
{
    /// <summary>結束後會登出或讓畫面停擺的系統程序，不提供結束。</summary>
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.Ordinal)
    {
        "launchd", "kernel_task", "loginwindow", "WindowServer", "Dock", "Finder", "SystemUIServer", "ControlCenter",
        "NotificationCenter", "coreaudiod", "cfprefsd", "distnoted", "UserEventAgent", "universalaccessd", "TextInputMenuAgent",
    };

    public static readonly IReadOnlyList<string> PsArguments = ["-axww", "-o", "pid=,ppid=,uid=,%cpu=,rss=,comm="];

    /// <summary>解析 <c>ps -axww -o pid=,ppid=,uid=,%cpu=,rss=,comm=</c>（rss 單位是 KB，comm 是程式完整路徑、可能有空白）。</summary>
    public static IReadOnlyList<ProcInfo> ParsePs(string text)
    {
        var list = new List<ProcInfo>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').TrimStart();
            var cols = line.Split((char[]?)null, 6, StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 6) continue;
            if (!int.TryParse(cols[0], out var pid) || !int.TryParse(cols[1], out var ppid) || !uint.TryParse(cols[2], out var uid)) continue;
            double.TryParse(cols[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu);
            long.TryParse(cols[4], out var rssKb);
            list.Add(new ProcInfo(pid, ppid, uid, cpu, rssKb * 1024, cols[5].Trim()));
        }
        return list;
    }

    /// <summary>程序所屬最外層的 .app（例如 Chrome 的輔助程序屬於 Google Chrome.app）。</summary>
    public static string? AppBundleOf(string path)
    {
        var at = path.IndexOf(".app/", StringComparison.OrdinalIgnoreCase);
        return at > 0 ? path[..(at + 4)] : null;
    }

    internal static bool IsMainExecutable(string appPath, string exePath)
    {
        var prefix = appPath + "/Contents/MacOS/";
        return exePath.StartsWith(prefix, StringComparison.Ordinal) && exePath.IndexOf('/', prefix.Length) < 0;
    }

    public static IReadOnlyList<ProcGroup> Group(IReadOnlyList<ProcInfo> processes, uint currentUid, int selfPid)
    {
        return processes
            .Where(p => p.Pid > 0)
            .GroupBy(p => (Key: AppBundleOf(p.Path) ?? p.Path, p.Uid))
            .Select(g =>
            {
                var app = AppBundleOf(g.First().Path);
                var name = app is not null ? System.IO.Path.GetFileNameWithoutExtension(app) : g.First().Name;
                return new ProcGroup
                {
                    Key = $"{g.Key.Key}|{g.Key.Uid}",
                    Name = name,
                    AppPath = app,
                    Processes = g.ToList(),
                    IsMine = g.Key.Uid == currentUid,
                    IsProtected = g.Any(p => p.Pid == 1 || p.Pid == selfPid || ProtectedNames.Contains(p.Name)),
                    IsSelf = g.Any(p => p.Pid == selfPid),
                };
            })
            .ToList();
    }

    public static async Task<IReadOnlyList<ProcInfo>> ReadAsync(ICommandRunner runner)
    {
        var r = await runner.RunAsync("/bin/ps", PsArguments, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        return r.ExitCode == 0 ? ParsePs(r.Output) : [];
    }

    /// <summary>
    /// 結束。App 用 macOS 的正常結束（跟按 ⌘Q 一樣，有未存檔的文件會先問）；不是 App 的程式送 SIGTERM；強制結束送 SIGKILL。
    /// 成功送出回傳 null，否則回傳原因。
    /// </summary>
    public static string? End(ProcGroup group, bool force)
    {
        if (group.IsSelf) return "這是電腦維護工具自己，要關閉請直接關掉視窗";
        if (!group.CanEnd) return group.IsProtected ? "這是系統必要的程式，結束後可能會登出或畫面停住，所以不提供結束" : "這是其他使用者或系統的程式，沒有權限結束";
        if (!OperatingSystem.IsMacOS()) return "預覽模式不會真的結束程式";
        if (!force && group.IsApp && RunningApp.Terminate(group.Main.Pid)) return null;
        int failed = 0;
        foreach (var p in force ? group.Processes : [group.Main])
            if (MacNative.Signal(p.Pid, force ? MacNative.SigKill : MacNative.SigTerm) is { } errno && errno != 3 /* 已經結束 */) failed++;
        return failed == 0 ? null : "系統拒絕結束這個程式";
    }

    /// <summary>-[NSRunningApplication terminate]：請 App 自己正常結束。</summary>
    private static class RunningApp
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";

        [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr SendPid(IntPtr receiver, IntPtr selector, int pid);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool SendBool(IntPtr receiver, IntPtr selector);

        public static bool Terminate(int pid)
        {
            try
            {
                NativeLibrary.TryLoad(AppKit, out _);
                var cls = objc_getClass("NSRunningApplication");
                if (cls == IntPtr.Zero) return false;
                var app = SendPid(cls, sel_registerName("runningApplicationWithProcessIdentifier:"), pid);
                return app != IntPtr.Zero && SendBool(app, sel_registerName("terminate"));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { return false; }
        }
    }
}
