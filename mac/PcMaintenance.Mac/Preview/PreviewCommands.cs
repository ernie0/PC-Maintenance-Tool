using System.Globalization;
using System.Text;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Preview;

/// <summary>
/// 預覽模式（不是在 Mac 上執行）用的假 macOS 指令：回覆固定的示範資料，讓畫面在 Windows 上也能檢查。
/// 不會執行任何真的指令；停用、移除登入項目只改這裡的記憶體狀態。
/// </summary>
public sealed class PreviewCommands : ICommandRunner
{
    private readonly Random _random = new(42);
    private readonly long _boot = DateTimeOffset.UtcNow.AddDays(-3).AddHours(-5).ToUnixTimeSeconds();
    private readonly HashSet<string> _userDisabled = ["com.example.oldsync"];
    private readonly HashSet<string> _systemDisabled = [];
    private readonly List<(string Name, string Path, bool Hidden)> _loginItems =
    [
        ("Dropbox", "/Applications/Dropbox.app", false),
        ("Spotify", "/Applications/Spotify.app", true),
        ("LINE", "/Applications/LINE.app", false),
    ];

    private static readonly (int Pid, uint Uid, double Cpu, long RssKb, string Path)[] Processes =
    [
        (1, 0, 0.1, 22000, "/sbin/launchd"),
        (88, 0, 0.4, 310000, "/System/Library/Frameworks/CoreServices.framework/Frameworks/Metadata.framework/Versions/A/Support/mds_stores"),
        (120, 88, 2.1, 160000, "/System/Library/PrivateFrameworks/SkyLight.framework/Resources/WindowServer"),
        (301, 501, 0.2, 90000, "/System/Library/CoreServices/loginwindow.app/Contents/MacOS/loginwindow"),
        (330, 501, 0.3, 120000, "/System/Library/CoreServices/Finder.app/Contents/MacOS/Finder"),
        (331, 501, 0.1, 70000, "/System/Library/CoreServices/Dock.app/Contents/MacOS/Dock"),
        (410, 501, 8.5, 620000, "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"),
        (411, 501, 14.0, 980000, "/Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Framework.framework/Versions/1/Helpers/Google Chrome Helper (Renderer).app/Contents/MacOS/Google Chrome Helper (Renderer)"),
        (412, 501, 3.0, 410000, "/Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Framework.framework/Versions/1/Helpers/Google Chrome Helper (GPU).app/Contents/MacOS/Google Chrome Helper (GPU)"),
        (520, 501, 6.0, 1450000, "/Applications/Microsoft Teams.app/Contents/MacOS/MSTeams"),
        (530, 501, 1.2, 540000, "/Applications/LINE.app/Contents/MacOS/LINE"),
        (540, 501, 0.8, 380000, "/Applications/Spotify.app/Contents/MacOS/Spotify"),
        (550, 501, 0.5, 260000, "/Applications/Dropbox.app/Contents/MacOS/Dropbox"),
        (560, 501, 2.5, 720000, "/Applications/Microsoft Excel.app/Contents/MacOS/Microsoft Excel"),
        (570, 501, 0.1, 45000, "/Library/Application Support/Example/Updater/example-updater"),
        (580, 501, 0.0, 30000, "/usr/local/bin/node"),
        (600, 0, 0.6, 52000, "/usr/libexec/logd"),
    ];

    private readonly List<string> _snapshots = ["2026-12-16-093012", "2026-12-16-083005", "2026-12-15-213044"];

    public async Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        string name = Path.GetFileName(file);
        // 比較久的指令：模擬等候，讓畫面上的「進行中」看得到
        if (name is "softwareupdate" or "diskutil") await Task.Delay(1500, ct).ConfigureAwait(false);
        string output = name switch
        {
            "system_profiler" => args.Contains("SPInstallHistoryDataType")
                ? "{\"SPInstallHistoryDataType\":[{\"_name\":\"macOS Sequoia 15.5\",\"install_date\":\"" + DateTime.UtcNow.AddDays(-48).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                  + "\",\"package_source\":\"package_source_apple\"},{\"_name\":\"LINE\",\"install_date\":\"" + DateTime.UtcNow.AddDays(-5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                  + "\",\"package_source\":\"package_source_other\"}]}"
                : PcMaintenance.Mac.Core.SystemInfo.DemoData.SystemProfilerJson(),
            "fdesetup" => "FileVault is Off.\n",
            "socketfilterfw" => "Firewall is enabled. (State = 1)\n",
            "spctl" => "assessments enabled\n",
            "softwareupdate" => "Software Update Tool\n\nFinding available software\nSoftware Update found the following new or updated software:\n* Label: macOS Sequoia 15.6-24G84\n\tTitle: macOS Sequoia 15.6, Version: 15.6, Size: 1820000KiB, Recommended: YES, Action: restart,\n",
            "diskutil" => "Started file system verification on disk3s1 (Macintosh HD)\nVerifying file system.\nThe volume /dev/rdisk3s1 appears to be OK.\nFinished file system verification on disk3s1 (Macintosh HD)\n",
            "tmutil" => "Snapshots for disk /:\n" + string.Concat(_snapshots.Select(d => $"com.apple.TimeMachine.{d}.local\n")),
            "open" => "",
            "launchctl" => Launchctl(args),
            "osascript" => Osascript(args),
            "ps" => Ps(),
            "vm_stat" => VmStat(),
            "sysctl" => "hw.memsize: 17179869184\nkern.memorystatus_vm_pressure_level: 1\n"
                        + "vm.swapusage: total = 2048.00M  used = 412.25M  free = 1635.75M  (encrypted)\n"
                        + "kern.boottime: { sec = " + _boot.ToString(CultureInfo.InvariantCulture) + ", usec = 0 }\n",
            "mdls" => string.Join('\0', args.Skip(3).Select((_, i) => i % 4 == 3 ? "(null)" : DateTime.UtcNow.AddDays(-(i * 37 % 400)).ToString("yyyy-MM-dd HH:mm:ss +0000", CultureInfo.InvariantCulture))),
            _ => "",
        };
        return new CommandResult(0, output, "", false);
    }

    private string Launchctl(IReadOnlyList<string> args)
    {
        switch (args[0])
        {
            case "print-disabled":
                var set = args[1] == "system" ? _systemDisabled : _userDisabled;
                var sb = new StringBuilder("disabled services = {\n");
                foreach (var label in set) sb.Append('\t').Append('"').Append(label).Append("\" => disabled\n");
                return sb.Append("}\n").ToString();
            case "list":
                return "PID\tStatus\tLabel\n550\t0\tcom.dropbox.DropboxMacUpdate.agent\n570\t0\tcom.example.updater\n-\t0\tcom.google.keystone.agent\n-\t0\tcom.example.oldsync\n";
            case "enable" or "disable":
                var label2 = args[1][(args[1].LastIndexOf('/') + 1)..];
                var target = args[1].StartsWith("system/", StringComparison.Ordinal) ? _systemDisabled : _userDisabled;
                if (args[0] == "disable") target.Add(label2); else target.Remove(label2);
                return "";
            default:
                return "";
        }
    }

    private string Osascript(IReadOnlyList<string> args)
    {
        var script = string.Join('\n', args.Where((_, i) => i % 2 == 1 && args[i - 1] == "-e"));
        if (script.Contains("tmutil deletelocalsnapshots", StringComparison.Ordinal))
        {
            _snapshots.RemoveAll(d => script.Contains(d, StringComparison.Ordinal));
            return "";
        }
        if (script.Contains("do shell script", StringComparison.Ordinal))
        {
            // 系統服務：模擬輸入管理員密碼後執行
            var cmd = script[(script.IndexOf("/bin/launchctl ", StringComparison.Ordinal) + 15)..].Split(' ', '"');
            Launchctl([cmd[0], cmd[1]]);
            return "";
        }
        if (script.Contains("delete login item", StringComparison.Ordinal)) { _loginItems.RemoveAll(i => i.Name == args[^1]); return ""; }
        if (script.Contains("make login item", StringComparison.Ordinal))
        {
            _loginItems.Add((Path.GetFileNameWithoutExtension(args[^2]), args[^2], args[^1] == "true"));
            return "";
        }
        return string.Concat(_loginItems.Select(i => $"{i.Name}\t{i.Path}\t{(i.Hidden ? "true" : "false")}\n"));
    }

    private string Ps()
    {
        var sb = new StringBuilder();
        foreach (var p in Processes)
        {
            double cpu = Math.Max(0, p.Cpu * (0.6 + _random.NextDouble() * 0.8));
            long rss = (long)(p.RssKb * (0.97 + _random.NextDouble() * 0.06));
            sb.Append(CultureInfo.InvariantCulture, $"{p.Pid,5} {1,5} {p.Uid,5} {cpu,5:0.0} {rss,8} {p.Path}\n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"{Environment.ProcessId,5} {1,5} {501,5} {1.5,5:0.0} {180000,8} /Applications/電腦維護工具.app/Contents/MacOS/PcMaintenance\n");
        return sb.ToString();
    }

    private string VmStat()
    {
        long Jitter(long v) => (long)(v * (0.98 + _random.NextDouble() * 0.04));
        return $"""
            Mach Virtual Memory Statistics: (page size of 16384 bytes)
            Pages free:                               {Jitter(40000)}.
            Pages wired down:                         {Jitter(150000)}.
            Pages purgeable:                           {Jitter(12000)}.
            File-backed pages:                       {Jitter(230000)}.
            Anonymous pages:                         {Jitter(430000)}.
            Pages occupied by compressor:             {Jitter(60000)}.
            """;
    }

    private ulong _busy, _idle;

    /// <summary>示範的 CPU 計數：使用率在 10%～40% 之間變動。</summary>
    public CpuTicks? CpuTicks()
    {
        var busy = (ulong)_random.Next(10, 40);
        _busy += busy;
        _idle += 100 - busy;
        return new CpuTicks(_busy, 0, _idle, 0);
    }
}
