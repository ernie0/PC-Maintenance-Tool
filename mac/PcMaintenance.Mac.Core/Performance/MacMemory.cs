using System.Globalization;
using System.Text.RegularExpressions;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.Performance;

public enum MemoryPressure
{
    Unknown,
    Normal,
    Warning,
    Critical,
}

/// <summary>記憶體使用情形，分類與「活動監視器」相同。</summary>
public sealed record MemorySnapshot
{
    public long Total { get; init; }
    /// <summary>App 記憶體：程式自己用的（不含可隨時丟掉的部分）。</summary>
    public long App { get; init; }
    /// <summary>已鎖定：系統核心用、不能被移出的記憶體。</summary>
    public long Wired { get; init; }
    /// <summary>已壓縮：為了騰出空間而壓縮起來的資料。</summary>
    public long Compressed { get; init; }
    /// <summary>快取檔案：最近讀過的檔案，有需要時系統會直接拿來用。</summary>
    public long Cached { get; init; }
    public long SwapUsed { get; init; }
    public long SwapTotal { get; init; }
    public MemoryPressure Pressure { get; init; }
    public DateTimeOffset? BootTime { get; init; }

    public long Used => App + Wired + Compressed;
    public double UsedPercent => Total > 0 ? Math.Clamp(Used * 100.0 / Total, 0, 100) : 0;

    public string PressureText => Pressure switch
    {
        MemoryPressure.Normal => "正常",
        MemoryPressure.Warning => "偏高",
        MemoryPressure.Critical => "緊繃",
        _ => "不明",
    };
}

public static partial class MacMemory
{
    public static readonly IReadOnlyList<string> SysctlArguments =
        ["hw.memsize", "kern.memorystatus_vm_pressure_level", "vm.swapusage", "kern.boottime"];

    [GeneratedRegex(@"page size of (\d+) bytes")]
    private static partial Regex PageSize();

    [GeneratedRegex("^\"?(?<name>[^:\"]+)\"?:\\s+(?<value>\\d+)\\.?\\s*$")]
    private static partial Regex VmLine();

    [GeneratedRegex(@"(?<name>total|used)\s*=\s*(?<value>[\d.]+)(?<unit>[KMGT])", RegexOptions.IgnoreCase)]
    private static partial Regex SwapPart();

    [GeneratedRegex(@"sec\s*=\s*(\d+)")]
    private static partial Regex BootSeconds();

    /// <summary>解析 vm_stat：回傳每一列的頁數與頁面大小（位元組）。</summary>
    public static (Dictionary<string, long> Pages, long PageSize) ParseVmStat(string text)
    {
        long pageSize = PageSize().Match(text) is { Success: true } m ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 4096;
        var pages = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = VmLine().Match(raw.TrimEnd('\r'));
            if (line.Success) pages[line.Groups["name"].Value.Trim()] = long.Parse(line.Groups["value"].Value, CultureInfo.InvariantCulture);
        }
        return (pages, pageSize);
    }

    /// <summary>解析 <c>sysctl hw.memsize kern.memorystatus_vm_pressure_level vm.swapusage kern.boottime</c>。</summary>
    public static Dictionary<string, string> ParseSysctl(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var colon = line.IndexOf(':');
            if (colon > 0) result[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return result;
    }

    public static MemorySnapshot Build(string vmStat, string sysctl)
    {
        var (pages, size) = ParseVmStat(vmStat);
        long P(string name) => pages.TryGetValue(name, out var v) ? v * size : 0;
        var values = ParseSysctl(sysctl);

        long swapTotal = 0, swapUsed = 0;
        if (values.TryGetValue("vm.swapusage", out var swap))
            foreach (Match part in SwapPart().Matches(swap))
            {
                var bytes = (long)(double.Parse(part.Groups["value"].Value, CultureInfo.InvariantCulture) * Unit(part.Groups["unit"].Value));
                if (part.Groups["name"].Value.Equals("total", StringComparison.OrdinalIgnoreCase)) swapTotal = bytes; else swapUsed = bytes;
            }

        DateTimeOffset? boot = values.TryGetValue("kern.boottime", out var bt) && BootSeconds().Match(bt) is { Success: true } b
            ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(b.Groups[1].Value, CultureInfo.InvariantCulture))
            : null;

        long anonymous = P("Anonymous pages"), purgeable = P("Pages purgeable");
        return new MemorySnapshot
        {
            Total = values.TryGetValue("hw.memsize", out var mem) && long.TryParse(mem, out var total) ? total : 0,
            App = Math.Max(0, anonymous - purgeable),
            Wired = P("Pages wired down"),
            Compressed = P("Pages occupied by compressor"),
            Cached = P("File-backed pages") + purgeable,
            SwapTotal = swapTotal,
            SwapUsed = swapUsed,
            Pressure = values.GetValueOrDefault("kern.memorystatus_vm_pressure_level") switch
            {
                "1" => MemoryPressure.Normal,
                "2" => MemoryPressure.Warning,
                "4" => MemoryPressure.Critical,
                _ => MemoryPressure.Unknown,
            },
            BootTime = boot,
        };
    }

    private static double Unit(string u) => u.ToUpperInvariant() switch
    {
        "K" => 1024d,
        "M" => 1024d * 1024,
        "G" => 1024d * 1024 * 1024,
        _ => 1024d * 1024 * 1024 * 1024,
    };

    public static async Task<MemorySnapshot?> ReadAsync(ICommandRunner runner)
    {
        var vm = await runner.RunAsync("/usr/bin/vm_stat", [], TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var ctl = await runner.RunAsync("/usr/sbin/sysctl", SysctlArguments, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        return vm.ExitCode == 0 && ctl.ExitCode == 0 ? Build(vm.Output, ctl.Output) : null;
    }

    /// <summary>給使用者的建議：只有真的吃緊才建議動作；macOS 會自己管理快取，不需要「釋放記憶體」。</summary>
    public static string Advice(MemorySnapshot m, string? biggestApp)
    {
        if (m.Pressure == MemoryPressure.Critical || (m.Pressure == MemoryPressure.Warning && m.SwapUsed > 2L * 1024 * 1024 * 1024))
            return "記憶體吃緊，電腦可能會變慢。" + (biggestApp is null ? "可以關掉用不到的 App。" : $"可以先關掉用不到的 App，目前用最多的是「{biggestApp}」。")
                   + "如果常常這樣，表示這台 Mac 的記憶體不夠目前的工作量。";
        if (m.Pressure == MemoryPressure.Warning)
            return "記憶體用得比較多，但還在系統能應付的範圍。覺得慢的時候，關掉用不到的 App 就好。";
        return "記憶體夠用。「快取檔案」是系統暫放最近用過的檔案，需要時會自動讓出，不必手動釋放。";
    }
}

/// <summary>整台電腦的 CPU 使用率：每次取樣跟上一次相比。</summary>
public sealed class CpuSampler(Func<CpuTicks?> read)
{
    private CpuTicks? _last;

    /// <summary>距上次取樣這段時間的 CPU 使用率；第一次呼叫或讀不到時回傳 null。</summary>
    public double? Sample()
    {
        var now = read();
        if (now is null) return null;
        var before = _last;
        _last = now;
        return before is { } b ? CpuTicks.UsagePercent(b, now.Value) : null;
    }
}
