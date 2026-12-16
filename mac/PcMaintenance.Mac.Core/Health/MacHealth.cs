using System.Globalization;
using System.Text.Json;
using PcMaintenance.Core.Common;
using PcMaintenance.Core.Inventory;
using PcMaintenance.Mac.Core.Performance;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.Health;

public sealed record MacVolume(string Name, string MountPoint, long Size, long Free, string FileSystem, string Device, string Medium, bool Internal, string? Smart)
{
    public double FreePercent => Size > 0 ? Free * 100.0 / Size : 0;
}

public sealed record MacNic(string Name, string? Mac, IReadOnlyList<string> IPv4);

/// <summary>從 system_profiler 取出的結構化資料（一鍵維護與匯出共用）。</summary>
public sealed record MacFacts
{
    public string ComputerName { get; init; } = "";
    public string Model { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string Serial { get; init; } = "";
    public string Chip { get; init; } = "";
    public string Cores { get; init; } = "";
    public string Memory { get; init; } = "";
    public string Firmware { get; init; } = "";
    /// <summary>例如「macOS 15.2」。</summary>
    public string Os { get; init; } = "";
    public string Build { get; init; } = "";
    public bool? SipEnabled { get; init; }
    public TimeSpan? Uptime { get; init; }
    public IReadOnlyList<MacVolume> Volumes { get; init; } = [];
    public IReadOnlyList<string> Gpus { get; init; } = [];
    public IReadOnlyList<MacNic> Network { get; init; } = [];
    public int? BatteryMaxPercent { get; init; }
    public string? BatteryCondition { get; init; }
    public int? BatteryCycles { get; init; }

    /// <summary>使用者看得到的磁碟：開機磁碟與外接磁碟（不含系統內部的 /System/Volumes/…）。</summary>
    public IEnumerable<MacVolume> UserVolumes => Volumes.Where(v => !v.MountPoint.StartsWith("/System/Volumes/", StringComparison.Ordinal));

    public static MacFacts Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var hw = Items(root, "SPHardwareDataType").FirstOrDefault();
        var sw = Items(root, "SPSoftwareDataType").FirstOrDefault();
        var osText = Str(sw, "os_version") ?? "";
        var paren = osText.IndexOf(" (", StringComparison.Ordinal);

        var volumes = Items(root, "SPStorageDataType").Select(v =>
        {
            v.TryGetProperty("physical_drive", out var drive);
            return new MacVolume(
                Str(v, "_name") ?? "磁碟", Str(v, "mount_point") ?? "", Long(v, "size_in_bytes"), Long(v, "free_space_in_bytes"),
                Str(v, "file_system") ?? "", Str(drive, "device_name") ?? "", Str(drive, "medium_type") ?? "",
                Str(drive, "is_internal_disk") == "yes", Str(drive, "smart_status"));
        }).Where(v => v.Size > 0).ToList();

        var battery = Items(root, "SPPowerDataType").FirstOrDefault(i => Str(i, "_name") == "spbattery_information");
        JsonElement health = default;
        if (battery.ValueKind == JsonValueKind.Object) battery.TryGetProperty("sppower_battery_health_info", out health);

        return new MacFacts
        {
            ComputerName = Str(sw, "local_host_name") ?? Str(sw, "computer_name") ?? "",
            Model = Str(hw, "machine_name") ?? "",
            ModelId = Str(hw, "machine_model") ?? "",
            Serial = Str(hw, "serial_number") ?? "",
            Chip = Str(hw, "chip_type") ?? Str(hw, "cpu_type") ?? "",
            Cores = (Str(hw, "number_processors") ?? "").Replace("proc ", ""),
            Memory = Str(hw, "physical_memory") ?? "",
            Firmware = Str(hw, "boot_rom_version") ?? Str(hw, "os_loader_version") ?? "",
            Os = paren > 0 ? osText[..paren] : osText,
            Build = paren > 0 ? osText[(paren + 2)..].TrimEnd(')') : "",
            SipEnabled = Str(sw, "system_integrity") switch { "integrity_enabled" => true, "integrity_disabled" => false, _ => null },
            Uptime = ParseUptime(Str(sw, "uptime")),
            Volumes = volumes,
            Gpus = Items(root, "SPDisplaysDataType").Select(g => Str(g, "sppci_model") ?? Str(g, "_name")).OfType<string>().ToList(),
            Network = Items(root, "SPNetworkDataType").Select(n => new MacNic(
                Str(n, "_name") ?? "網路",
                n.TryGetProperty("Ethernet", out var eth) ? Str(eth, "MAC Address") : null,
                n.TryGetProperty("IPv4", out var v4) && v4.TryGetProperty("Addresses", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(a => a.GetString()).OfType<string>().ToList() : [])).ToList(),
            BatteryMaxPercent = int.TryParse((Str(health, "sppower_battery_health_maximum_capacity") ?? "").TrimEnd('%'), out var max) ? max : null,
            BatteryCondition = Str(health, "sppower_battery_health"),
            BatteryCycles = int.TryParse(Str(health, "sppower_battery_cycle_count"), out var cycles) ? cycles : null,
        };
    }

    internal static TimeSpan? ParseUptime(string? value)
    {
        var parts = value?.Replace("up ", "").Split(':');
        return parts is { Length: >= 3 } && int.TryParse(parts[0], out var d) && int.TryParse(parts[1], out var h) && int.TryParse(parts[2], out var m)
            ? new TimeSpan(d, h, m, 0) : null;
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, string type) =>
        root.TryGetProperty(type, out var arr) && arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray().ToList() : [];

    private static string? Str(JsonElement el, string key)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static long Long(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}

/// <summary>安全性設定：null 表示讀不到。</summary>
public sealed record MacSecurity(bool? FileVault, bool? Firewall, bool? Gatekeeper)
{
    public static bool? ParseFileVault(string text) =>
        text.Contains("FileVault is On", StringComparison.Ordinal) ? true : text.Contains("FileVault is Off", StringComparison.Ordinal) ? false : null;

    public static bool? ParseFirewall(string text) =>
        text.Contains("enabled", StringComparison.OrdinalIgnoreCase) || text.Contains("State = 1", StringComparison.Ordinal) || text.Contains("State = 2", StringComparison.Ordinal) ? true
        : text.Contains("disabled", StringComparison.OrdinalIgnoreCase) || text.Contains("State = 0", StringComparison.Ordinal) ? false : null;

    public static bool? ParseGatekeeper(string text) =>
        text.Contains("assessments enabled", StringComparison.Ordinal) ? true : text.Contains("assessments disabled", StringComparison.Ordinal) ? false : null;

    public static async Task<MacSecurity> ReadAsync(ICommandRunner runner)
    {
        var fv = await runner.RunAsync("/usr/bin/fdesetup", ["status"], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var fw = await runner.RunAsync("/usr/libexec/ApplicationFirewall/socketfilterfw", ["--getglobalstate"], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var gk = await runner.RunAsync("/usr/sbin/spctl", ["--status"], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        return new MacSecurity(ParseFileVault(fv.Output), ParseFirewall(fw.Output), ParseGatekeeper(gk.Output + gk.Error));
    }

    /// <summary>匯出與多台電腦頁用的「安全性建議」：每個沒開的項目一筆。</summary>
    public IReadOnlyList<string> Concerns(bool? sip)
    {
        var list = new List<string>();
        if (FileVault == false) list.Add("FileVault 磁碟加密未開啟");
        if (Firewall == false) list.Add("防火牆未開啟");
        if (Gatekeeper == false) list.Add("允許任何來源的 App（Gatekeeper 已關閉）");
        if (sip == false) list.Add("系統完整性保護已關閉");
        return list;
    }
}

public static class MacUpdates
{
    /// <summary>system_profiler SPInstallHistoryDataType：最近一次由 Apple 安裝的 macOS 更新或安全性回應的日期。</summary>
    public static DateTime? LastOsUpdate(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("SPInstallHistoryDataType", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        DateTime? latest = null;
        foreach (var item in items.EnumerateArray())
        {
            var name = item.TryGetProperty("_name", out var n) ? n.GetString() ?? "" : "";
            var source = item.TryGetProperty("package_source", out var s) ? s.GetString() ?? "" : "";
            if (source != "package_source_apple") continue;
            if (!name.StartsWith("macOS", StringComparison.Ordinal) && !name.Contains("Security Response", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("Security Update", StringComparison.OrdinalIgnoreCase)) continue;
            if (item.TryGetProperty("install_date", out var d) && DateTime.TryParse(d.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when))
                if (latest is null || when > latest) latest = when;
        }
        return latest?.ToLocalTime();
    }

    /// <summary>softwareupdate -l：可以安裝的更新名稱（「Title: macOS Sequoia 15.2, Version: …」）。</summary>
    public static IReadOnlyList<string> ParsePending(string text) =>
        text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("Title:", StringComparison.Ordinal))
            .Select(l => l[6..].Split(", Version:")[0].Trim())
            .Where(t => t.Length > 0)
            .ToList();

    /// <summary>問 Apple 有沒有可以安裝的更新（要連網路，可能要幾十秒）。讀不到回傳 null。</summary>
    public static async Task<IReadOnlyList<string>?> ReadPendingAsync(ICommandRunner runner)
    {
        var r = await runner.RunAsync("/usr/sbin/softwareupdate", ["-l"], TimeSpan.FromSeconds(120)).ConfigureAwait(false);
        if (r.TimedOut) return null;
        var text = r.Output + "\n" + r.Error;
        if (text.Contains("No new software available", StringComparison.Ordinal)) return [];
        var pending = ParsePending(text);
        return pending.Count > 0 || r.ExitCode == 0 ? pending : null;
    }
}

public sealed record MacBackup(string Summary, DateTime? LastBackup)
{
    /// <summary>
    /// 從 /Library/Preferences/com.apple.TimeMachine.plist 判斷有沒有設定 Time Machine 與最後一次備份；
    /// 也看 iCloud 雲碟有沒有開。都沒有就是「沒有偵測到」（多台電腦頁會提醒）。
    /// </summary>
    public static MacBackup Read(string localLibrary, string home)
    {
        var parts = new List<string>();
        DateTime? last = null;
        if (Plist.LoadDictionary(Path.Combine(localLibrary, "Preferences", "com.apple.TimeMachine.plist")) is { } tm
            && tm.TryGetValue("Destinations", out var d) && d is List<object?> { Count: > 0 } destinations)
        {
            foreach (var dest in destinations.OfType<Dictionary<string, object?>>())
            {
                if (dest.TryGetValue("SnapshotDates", out var s) && s is List<object?> dates)
                    foreach (var date in dates.OfType<DateTime>())
                        if (last is null || date > last) last = date;
                if (dest.TryGetValue("ReferenceLocalSnapshotDate", out var r) && r is DateTime refDate && (last is null || refDate > last)) last = refDate;
            }
            last = last?.ToLocalTime();
            parts.Add(last is { } t ? $"Time Machine：上次備份 {t:yyyy-MM-dd}" : "Time Machine：已設定");
        }
        if (Directory.Exists(Path.Combine(home, "Library", "Mobile Documents", "com~apple~CloudDocs"))) parts.Add("iCloud 雲碟");
        return new MacBackup(parts.Count > 0 ? string.Join("；", parts) : PcMaintenance.Core.SystemInfo.BackupStatus.NothingFound, last);
    }
}

public enum CheckState
{
    Ok,
    Advice,
    Problem,
}

/// <summary>一項檢查的結果：狀態、看到什麼、下一步怎麼做。</summary>
public sealed record CheckResult(string Title, CheckState State, string Detail, string? NextStep = null);

public sealed record MacHealthInput
{
    public MacFacts? Facts { get; init; }
    public MacSecurity? Security { get; init; }
    public MemorySnapshot? Memory { get; init; }
    public DateTime? LastOsUpdate { get; init; }
    /// <summary>可以安裝的更新；null＝沒查或查不到。</summary>
    public IReadOnlyList<string>? PendingUpdates { get; init; }
    public MacBackup? Backup { get; init; }
    public int RiskyStartupItems { get; init; }
    public DateTime Now { get; init; } = DateTime.Now;
}

/// <summary>一鍵維護的健康檢查：只看、不改；需要動手的寫清楚下一步。</summary>
public static class MacChecks
{
    /// <summary>和 Windows 版、多台電腦頁用同一個天數（Apple 大約每一到兩個月發一次 macOS 更新或安全性回應）。</summary>
    public const int StaleMacUpdateDays = HealthLimits.StaleUpdateDays;
    /// <summary>Apple 認定電池最大容量低於 80% 就建議送修。</summary>
    public const int WornBatteryPercent = 80;
    public const int StaleBackupDays = 14;

    public static IReadOnlyList<CheckResult> Evaluate(MacHealthInput input)
    {
        var results = new List<CheckResult>();
        var f = input.Facts;

        foreach (var v in f?.UserVolumes ?? [])
        {
            var text = $"可用 {MacSize.Format(v.Free)}，共 {MacSize.Format(v.Size)}（{v.FreePercent:0}%）";
            results.Add(v.FreePercent < HealthLimits.LowFreePercent
                ? new CheckResult($"磁碟空間：{v.Name}", CheckState.Problem, "空間快滿了，" + text, "到「垃圾檔清理」與「磁碟分析」找出可以清掉的檔案")
                : v.FreePercent < 20
                    ? new CheckResult($"磁碟空間：{v.Name}", CheckState.Advice, "空間偏少，" + text, "有空時到「磁碟分析」看看哪些資料夾最大")
                    : new CheckResult($"磁碟空間：{v.Name}", CheckState.Ok, text));
            if (v.Smart == "Failing")
                results.Add(new CheckResult($"磁碟健康：{v.Name}", CheckState.Problem, "磁碟自我檢測回報異常，隨時可能壞掉", "請立刻備份重要資料，並送修更換磁碟"));
        }
        if (f?.UserVolumes.Any(v => v.Smart == "Verified") == true && f.UserVolumes.All(v => v.Smart != "Failing"))
            results.Add(new CheckResult("磁碟健康", CheckState.Ok, "磁碟自我檢測正常"));

        if (input.PendingUpdates is { Count: > 0 } pending)
            results.Add(new CheckResult("macOS 更新", CheckState.Advice, "有可以安裝的更新：" + string.Join("、", pending), "到「系統設定 → 一般 → 軟體更新」安裝"));
        else if (input.LastOsUpdate is { } last && (input.Now.Date - last.Date).TotalDays >= StaleMacUpdateDays)
            results.Add(new CheckResult("macOS 更新", CheckState.Advice, $"已經 {(int)(input.Now.Date - last.Date).TotalDays} 天沒有安裝 macOS 更新", "到「系統設定 → 一般 → 軟體更新」檢查"));
        else if (input.PendingUpdates is not null)
            results.Add(new CheckResult("macOS 更新", CheckState.Ok, "已經是最新的" + (input.LastOsUpdate is { } l ? $"（上次更新 {l:yyyy/MM/dd}）" : "")));
        else if (input.LastOsUpdate is { } l2)
            results.Add(new CheckResult("macOS 更新", CheckState.Ok, $"上次更新 {l2:yyyy/MM/dd}（這次沒有連線檢查新的更新）"));

        if (f?.Uptime is { } up)
            results.Add(up.TotalDays >= HealthLimits.LongUptimeDays
                ? new CheckResult("重新開機", CheckState.Advice, $"已經 {(int)up.TotalDays} 天沒有重新開機", "存好檔案後重新開機一次，讓更新生效、清掉累積的暫存")
                : new CheckResult("重新開機", CheckState.Ok, up.TotalDays >= 1 ? $"開機 {(int)up.TotalDays} 天" : "今天有重新開機過"));

        if (input.Memory is { } m)
            results.Add(m.Pressure switch
            {
                MemoryPressure.Critical => new CheckResult("記憶體", CheckState.Problem, "記憶體吃緊，電腦會明顯變慢", "關掉用不到的 App；常常這樣表示記憶體不夠目前的工作量"),
                MemoryPressure.Warning => new CheckResult("記憶體", CheckState.Advice, "記憶體用得比較多", "覺得慢的時候，關掉用不到的 App"),
                _ => new CheckResult("記憶體", CheckState.Ok, $"記憶體壓力正常（已使用 {ByteSize.Format(m.Used)}，共 {ByteSize.Format(m.Total)}）"),
            });

        if (f?.BatteryCondition is { } condition)
        {
            var cap = f.BatteryMaxPercent is { } c ? $"最大容量 {c}%" : "";
            var cycles = f.BatteryCycles is { } n ? $"，充電 {n} 次" : "";
            results.Add(condition == "Service Recommended"
                ? new CheckResult("電池", CheckState.Problem, $"系統建議送修電池（{cap}{cycles}）", "到 Apple 或授權維修中心更換電池")
                : f.BatteryMaxPercent is { } max && max < WornBatteryPercent
                    ? new CheckResult("電池", CheckState.Advice, $"電池老化，用電時間會比較短（{cap}{cycles}）", "常需要用電池的話，考慮更換電池")
                    : new CheckResult("電池", CheckState.Ok, $"電池良好（{cap}{cycles}）"));
        }

        if (input.Security is { } s)
        {
            if (s.FileVault is { } fv)
                results.Add(fv ? new CheckResult("磁碟加密（FileVault）", CheckState.Ok, "已開啟")
                    : new CheckResult("磁碟加密（FileVault）", CheckState.Advice, "沒有開啟：電腦遺失時，別人拆下磁碟就能讀到資料", "到「系統設定 → 隱私權與安全性 → FileVault」開啟（請先記好復原密鑰）"));
            if (s.Firewall is { } fw)
                results.Add(fw ? new CheckResult("防火牆", CheckState.Ok, "已開啟")
                    : new CheckResult("防火牆", CheckState.Advice, "沒有開啟", "到「系統設定 → 網路 → 防火牆」開啟"));
            if (s.Gatekeeper is { } gk)
                results.Add(gk ? new CheckResult("只允許安全的 App", CheckState.Ok, "已開啟（Gatekeeper）")
                    : new CheckResult("只允許安全的 App", CheckState.Problem, "Gatekeeper 已關閉，任何來源的程式都能直接執行", "請 IT 人員重新開啟 Gatekeeper"));
        }
        if (f?.SipEnabled == false)
            results.Add(new CheckResult("系統完整性保護", CheckState.Problem, "已關閉，系統檔案可以被修改", "請 IT 人員在復原模式重新開啟"));

        if (input.Backup is { } b)
            results.Add(b.Summary == PcMaintenance.Core.SystemInfo.BackupStatus.NothingFound
                ? new CheckResult("備份", CheckState.Advice, "沒有偵測到 Time Machine 或 iCloud 雲碟", "接一顆外接硬碟，到「系統設定 → 一般 → Time Machine」設定自動備份")
                : b.LastBackup is { } lb && (input.Now - lb).TotalDays >= StaleBackupDays
                    ? new CheckResult("備份", CheckState.Advice, $"Time Machine 已經 {(int)(input.Now - lb).TotalDays} 天沒有備份", "把備份硬碟接上，讓它備份一次")
                    : new CheckResult("備份", CheckState.Ok, b.Summary));

        if (input.RiskyStartupItems > 0)
            results.Add(new CheckResult("開機與背景", CheckState.Advice, $"{input.RiskyStartupItems} 個背景項目值得留意", "到「開機與背景」看黃字說明，用不到的停用"));

        return results.OrderByDescending(r => r.State).ToList();
    }
}
