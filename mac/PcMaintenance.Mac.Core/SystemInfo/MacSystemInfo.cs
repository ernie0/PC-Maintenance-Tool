using System.Globalization;
using System.Text.Json;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.SystemInfo;

public sealed record InfoRow(string Label, string Value);

public sealed record InfoSection(string Title, IReadOnlyList<InfoRow> Rows);

public sealed record SystemInfoReport(IReadOnlyList<InfoSection> Sections, string? Warning);

/// <summary>
/// 電腦資訊：讀 macOS 內建 system_profiler 的 JSON 輸出（不需要管理員權限），整理成中文欄位。
/// 找不到的欄位就不列；Apple 晶片與 Intel 機型的欄位不同，兩種都處理。
/// </summary>
public static class MacSystemInfo
{
    public static readonly string[] DataTypes =
        ["SPHardwareDataType", "SPSoftwareDataType", "SPStorageDataType", "SPDisplaysDataType", "SPMemoryDataType", "SPPowerDataType", "SPNetworkDataType"];

    public static async Task<SystemInfoReport> ReadAsync(ICommandRunner runner, CancellationToken ct = default)
    {
        var result = await runner.RunAsync("/usr/sbin/system_profiler", ["-json", "-detailLevel", "basic", .. DataTypes], TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (result.TimedOut) return new SystemInfoReport([], "讀取電腦資訊逾時（system_profiler 超過 60 秒沒有回應）");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
            return new SystemInfoReport([], "讀取電腦資訊失敗（system_profiler 沒有輸出）");
        try { return new SystemInfoReport(Parse(result.Output), null); }
        catch (JsonException) { return new SystemInfoReport([], "電腦資訊的格式和預期不同，無法解讀"); }
    }

    public static IReadOnlyList<InfoSection> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var sections = new List<InfoSection>();
        Add(sections, "這台 Mac", Hardware(root));
        Add(sections, "系統", Software(root));
        Add(sections, "記憶體", Memory(root));
        Add(sections, "磁碟", Storage(root));
        Add(sections, "顯示卡與螢幕", Displays(root));
        Add(sections, "電池", Battery(root));
        Add(sections, "網路", Network(root));
        return sections;
    }

    private static void Add(List<InfoSection> sections, string title, List<InfoRow> rows)
    {
        if (rows.Count > 0) sections.Add(new InfoSection(title, rows));
    }

    private static List<InfoRow> Hardware(JsonElement root)
    {
        var rows = new List<InfoRow>();
        foreach (var hw in Items(root, "SPHardwareDataType"))
        {
            Row(rows, "機型", Str(hw, "machine_name"));
            Row(rows, "機型代號", Str(hw, "machine_model"));
            Row(rows, "型號", Str(hw, "model_number"));
            Row(rows, "晶片", Str(hw, "chip_type"));
            Row(rows, "處理器", Join(Str(hw, "cpu_type"), Str(hw, "current_processor_speed")));
            Row(rows, "處理器核心", Cores(Str(hw, "number_processors")));
            Row(rows, "記憶體", Str(hw, "physical_memory"));
            Row(rows, "序號", Str(hw, "serial_number"));
            Row(rows, "開機韌體版本", Str(hw, "boot_rom_version") ?? Str(hw, "os_loader_version"));
            Row(rows, "啟用鎖", Str(hw, "activation_lock_status") switch
            {
                "activation_lock_enabled" => "已開啟",
                "activation_lock_disabled" => "未開啟",
                var other => other,
            });
        }
        return rows;
    }

    private static List<InfoRow> Software(JsonElement root)
    {
        var rows = new List<InfoRow>();
        foreach (var os in Items(root, "SPSoftwareDataType"))
        {
            Row(rows, "作業系統", Str(os, "os_version"));
            Row(rows, "核心版本", Str(os, "kernel_version"));
            Row(rows, "開機磁碟", Str(os, "boot_volume"));
            Row(rows, "電腦名稱", Str(os, "local_host_name"));
            Row(rows, "已開機", Uptime(Str(os, "uptime")));
            Row(rows, "系統完整性保護（SIP）", Str(os, "system_integrity") switch
            {
                "integrity_enabled" => "已開啟",
                "integrity_disabled" => "已關閉（建議開啟）",
                var other => other,
            });
            Row(rows, "安全虛擬記憶體", Str(os, "secure_vm") switch
            {
                "secure_vm_enabled" => "已開啟",
                "secure_vm_disabled" => "已關閉",
                var other => other,
            });
        }
        return rows;
    }

    private static List<InfoRow> Memory(JsonElement root)
    {
        var rows = new List<InfoRow>();
        foreach (var mem in Items(root, "SPMemoryDataType"))
        {
            // Apple 晶片：整合在晶片上，只有總量、廠牌與類型
            if (Str(mem, "SPMemoryDataType") is { } total)
                Row(rows, "容量", Join(total, Str(mem, "dimm_type"), Str(mem, "dimm_manufacturer")));
            // Intel：每個插槽一筆
            foreach (var slot in Children(mem))
            {
                string? size = Str(slot, "dimm_size");
                Row(rows, Str(slot, "_name") ?? "插槽",
                    size is null or "empty" ? "空" : Join(size, Str(slot, "dimm_type"), Str(slot, "dimm_speed"), Str(slot, "dimm_manufacturer")));
            }
            Row(rows, "可以升級", Str(mem, "is_memory_upgradeable") switch { "Yes" => "可以", "No" => "不行（焊在主機板上）", var other => other });
        }
        return rows;
    }

    private static List<InfoRow> Storage(JsonElement root)
    {
        var rows = new List<InfoRow>();
        foreach (var vol in Items(root, "SPStorageDataType"))
        {
            long size = Long(vol, "size_in_bytes"), free = Long(vol, "free_space_in_bytes");
            if (size <= 0) continue;
            string name = Str(vol, "_name") ?? Str(vol, "mount_point") ?? "磁碟";
            string disk = vol.TryGetProperty("physical_drive", out var drive)
                ? Join(Str(drive, "device_name"), Str(drive, "medium_type") switch { "ssd" => "SSD", "rotational" => "傳統硬碟", var other => other },
                       Str(drive, "is_internal_disk") == "yes" ? "內建" : "外接",
                       Str(drive, "smart_status") switch { "Verified" => "健康狀態正常", "Failing" => "健康狀態異常，請盡快備份", var other => other is null ? null : "健康狀態：" + other })
                : "";
            Row(rows, name, Join($"共 {MacSize.Format(size)}，可用 {MacSize.Format(free)}（{free * 100.0 / size:0}%）", Str(vol, "file_system"), disk));
        }
        return rows;
    }

    private static List<InfoRow> Displays(JsonElement root)
    {
        var rows = new List<InfoRow>();
        foreach (var gpu in Items(root, "SPDisplaysDataType"))
        {
            string? cores = Str(gpu, "sppci_cores");
            Row(rows, "顯示卡", Join(Str(gpu, "sppci_model") ?? Str(gpu, "_name"), cores is null ? null : $"{cores} 核心", Str(gpu, "spdisplays_vram") ?? Str(gpu, "spdisplays_vram_shared")));
            if (gpu.TryGetProperty("spdisplays_ndrvs", out var screens) && screens.ValueKind == JsonValueKind.Array)
                foreach (var screen in screens.EnumerateArray())
                    Row(rows, Str(screen, "_name") is { } n ? $"螢幕：{n}" : "螢幕",
                        Join(Resolution(Str(screen, "_spdisplays_resolution") ?? Str(screen, "spdisplays_resolution")),
                             Str(screen, "spdisplays_main") == "spdisplays_yes" ? "主螢幕" : null));
        }
        return rows;
    }

    private static List<InfoRow> Battery(JsonElement root)
    {
        var rows = new List<InfoRow>();
        foreach (var item in Items(root, "SPPowerDataType"))
        {
            if (Str(item, "_name") != "spbattery_information") continue;
            if (item.TryGetProperty("sppower_battery_charge_info", out var charge))
            {
                Row(rows, "目前電量", Str(charge, "sppower_battery_state_of_charge") is { } pct ? pct + "%" : null);
                Row(rows, "充電中", Str(charge, "sppower_battery_is_charging") switch { "TRUE" => "是", "FALSE" => "否", var other => other });
            }
            if (item.TryGetProperty("sppower_battery_health_info", out var health))
            {
                Row(rows, "電池健康", Str(health, "sppower_battery_health") switch
                {
                    "Good" => "良好",
                    "Fair" => "尚可",
                    "Poor" => "不佳",
                    "Service Recommended" => "建議送修更換",
                    var other => other,
                });
                Row(rows, "最大容量", Str(health, "sppower_battery_health_maximum_capacity"));
                Row(rows, "充電次數", Str(health, "sppower_battery_cycle_count") is { } cycles ? cycles + " 次" : null);
            }
        }
        return rows;
    }

    private static List<InfoRow> Network(JsonElement root)
    {
        var rows = new List<InfoRow>();
        foreach (var nic in Items(root, "SPNetworkDataType"))
        {
            string name = Str(nic, "_name") ?? "網路";
            string? addresses = nic.TryGetProperty("IPv4", out var v4) && v4.TryGetProperty("Addresses", out var list) && list.ValueKind == JsonValueKind.Array
                ? string.Join("、", list.EnumerateArray().Select(a => a.GetString()).Where(a => !string.IsNullOrEmpty(a)))
                : null;
            string? mac = nic.TryGetProperty("Ethernet", out var eth) ? Str(eth, "MAC Address") : null;
            Row(rows, name, Join(Str(nic, "interface"), string.IsNullOrEmpty(addresses) ? "未連線" : addresses, mac is null ? null : "網路卡位址 " + mac));
        }
        return rows;
    }

    // ---- 小工具 ----

    private static IEnumerable<JsonElement> Items(JsonElement root, string type) =>
        root.TryGetProperty(type, out var arr) && arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray() : [];

    private static IEnumerable<JsonElement> Children(JsonElement el) =>
        el.TryGetProperty("_items", out var arr) && arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray() : [];

    private static string? Str(JsonElement el, string key)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "TRUE",
            JsonValueKind.False => "FALSE",
            _ => null,
        };
    }

    private static long Long(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static void Row(List<InfoRow> rows, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) rows.Add(new InfoRow(label, value));
    }

    private static string Join(params string?[] parts) => string.Join("，", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <summary>Apple 晶片寫成「proc 12:6:6」＝共 12 核、6 效能核心、6 節能核心；Intel 直接是數字。</summary>
    private static string? Cores(string? value)
    {
        if (value is null) return null;
        var parts = value.Replace("proc ", "").Split(':');
        if (parts.Length == 3) return $"共 {parts[0]} 核（效能核心 {parts[1]}、節能核心 {parts[2]}）";
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? $"{n} 核" : value;
    }

    /// <summary>「up 3:04:05:06」＝3 天 4 小時 5 分。</summary>
    private static string? Uptime(string? value)
    {
        if (value is null) return null;
        var parts = value.Replace("up ", "").Split(':');
        if (parts.Length >= 3 && int.TryParse(parts[0], out var d) && int.TryParse(parts[1], out var h) && int.TryParse(parts[2], out var m))
            return d > 0 ? $"{d} 天 {h} 小時 {m} 分" : $"{h} 小時 {m} 分";
        return value;
    }

    private static string? Resolution(string? value) =>
        value?.Replace(" x ", " × ").Replace(" @ ", "，更新率 ").Replace("Hz", " Hz").Replace(".00 Hz", " Hz");
}

/// <summary>在 Windows 上開發、看畫面時用的示範資料。</summary>
public static class DemoData
{
    public static string SystemProfilerJson()
    {
        using var stream = typeof(DemoData).Assembly.GetManifestResourceStream("PcMaintenance.Mac.Core.Demo.system_profiler.json")
            ?? throw new InvalidOperationException("找不到示範資料");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
