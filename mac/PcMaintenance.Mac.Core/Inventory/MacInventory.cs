using System.Globalization;
using System.Security;
using System.Text.Json;
using PcMaintenance.Core.Common;
using PcMaintenance.Core.Inventory;
using PcMaintenance.Core.Junk;
using PcMaintenance.Mac.Core.Health;
using PcMaintenance.Mac.Core.Junk;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.Uninstall;

namespace PcMaintenance.Mac.Core.Inventory;

/// <summary>
/// 匯出「電腦配備」與「軟體清單」CSV：檔名與欄位和 Windows 版相同，所以放在同一個共用資料夾時，
/// Windows 與 Mac 的「多台電腦」頁都會把這台 Mac 一起列進去。作業系統寫在「Windows」欄（例如「macOS 15.2」）。
/// </summary>
public static class MacExport
{
    public static readonly string[] SystemHeader =
    [
        "電腦名稱", "網域／工作群組", "製造商", "型號", "序號", "主機板", "BIOS", "Windows", "版本", "組建", "安裝日期",
        "處理器", "核心／邏輯處理器", "記憶體", "記憶體模組", "顯示卡", "磁碟", "磁碟空間", "網路卡", "MAC 位址", "IPv4 位址",
        "上次 Windows 更新", "更新安裝失敗", "有問題的裝置", "電池健康度", "印表機", "安全性建議", "最近 30 天的問題",
        "上次開機", "Windows 11 升級", "備份", "匯出時間",
    ];

    public static readonly string[] SoftwareHeader = ["電腦名稱", "名稱", "發行者", "版本", "安裝日期", "大小（MB）", "安裝範圍", "安裝位置"];

    /// <summary>檔名不能用的字元換成「_」。</summary>
    public static string SafeName(string name)
    {
        var cleaned = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or ':' or '\\' ? '_' : c)).Trim();
        return cleaned.Length > 0 ? cleaned : "Mac";
    }

    public static string[] SystemRow(MacFacts f, MacSecurity? security, DateTime? lastUpdate, MacBackup backup, DateTime now)
    {
        string Join(IEnumerable<string?> values) => string.Join("；", values.Where(v => !string.IsNullOrWhiteSpace(v)));
        var drives = f.Volumes
            .Where(v => v.Device.Length > 0)
            .GroupBy(v => v.Device)
            .Select(g => g.First())
            .Select(v => $"{v.Device} {MacSize.Format(v.Size)} {(v.Medium == "ssd" ? "SSD" : v.Medium == "rotational" ? "HDD" : v.Medium)}（{v.Smart switch { "Verified" => "正常", "Failing" => "不良", _ => "不明" }}）");
        DateTime? boot = f.Uptime is { } up ? now - up : null;
        return
        [
            f.ComputerName, "", "Apple", Join([f.Model, f.ModelId]), f.Serial, "", f.Firmware, f.Os, f.Build, "", "",
            f.Chip, f.Cores, f.Memory, "", Join(f.Gpus), Join(drives),
            Join(f.UserVolumes.Select(v => $"{v.Name}: 剩 {ByteSize.Format(v.Free)}／{ByteSize.Format(v.Size)}（{v.FreePercent:0}%）")),
            Join(f.Network.Select(n => n.Name)), Join(f.Network.Select(n => n.Mac)), Join(f.Network.SelectMany(n => n.IPv4)),
            lastUpdate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "沒有紀錄", "", "",
            f.BatteryMaxPercent is { } b ? $"{b}%" : "", "", Join(security?.Concerns(f.SipEnabled) ?? []), "",
            boot?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "", "", backup.Summary,
            now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        ];
    }

    public static IEnumerable<string[]> SoftwareRows(string computer, IEnumerable<(MacApp App, long Size)> apps, string home) =>
        apps.Select(a => new[]
        {
            computer, a.App.Name, a.App.IsApple ? "Apple" : a.App.IsAppStore ? "App Store" : "", a.App.Version, "",
            (a.Size / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture),
            a.App.Path.StartsWith(home, StringComparison.Ordinal) ? "目前使用者" : "所有使用者", a.App.Path,
        });

    /// <summary>讀這台 Mac 的資料並寫兩個檔案到資料夾；回傳寫出的檔案。</summary>
    public static async Task<IReadOnlyList<string>> WriteAsync(string folder, ICommandRunner runner, DateTime now, string? demoJson = null)
    {
        string json = demoJson ?? (await runner.RunAsync("/usr/sbin/system_profiler",
            ["-json", "-detailLevel", "basic", .. PcMaintenance.Mac.Core.SystemInfo.MacSystemInfo.DataTypes], TimeSpan.FromSeconds(90)).ConfigureAwait(false)).Output;
        var facts = MacFacts.Parse(json);
        var security = await MacSecurity.ReadAsync(runner).ConfigureAwait(false);
        var history = await runner.RunAsync("/usr/sbin/system_profiler", ["-json", "SPInstallHistoryDataType"], TimeSpan.FromSeconds(90)).ConfigureAwait(false);
        DateTime? lastUpdate = null;
        try { if (history.ExitCode == 0 && history.Output.Length > 0) lastUpdate = MacUpdates.LastOsUpdate(history.Output); }
        catch (JsonException) { }
        var backup = MacBackup.Read(MacPaths.LocalLibrary, MacPaths.Home);
        var name = SafeName(facts.ComputerName.Length > 0 ? facts.ComputerName : Environment.MachineName);
        var computer = facts.ComputerName.Length > 0 ? facts.ComputerName : name;

        Directory.CreateDirectory(folder);
        var systemFile = Path.Combine(folder, InventoryExport.DefaultFileName(InventoryExport.SystemKind, name, now));
        CsvFile.Write(systemFile, SystemHeader, [SystemRow(facts, security, lastUpdate, backup, now)]);
        var apps = MacAppScanner.Scan(MacPaths.ApplicationFolders).Select(a => (a, MacAppScanner.SizeOf(a.Path))).ToList();
        var softwareFile = Path.Combine(folder, InventoryExport.DefaultFileName(InventoryExport.SoftwareKind, name, now));
        CsvFile.Write(softwareFile, SoftwareHeader, SoftwareRows(computer, apps, MacPaths.Home));
        return [systemFile, softwareFile];
    }
}

/// <summary>自動維護的使用者選擇（公司設定的 InventoryFolder 優先於這裡的匯出資料夾）。</summary>
public sealed record MacAutoSettings
{
    public bool AutoClean { get; init; }
    public string ExportFolder { get; init; } = "";

    public static string FileIn(string appData) => Path.Combine(appData, "auto.json");

    public static MacAutoSettings Load(string appData)
    {
        try { return File.Exists(FileIn(appData)) ? JsonSerializer.Deserialize<MacAutoSettings>(File.ReadAllText(FileIn(appData))) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(string appData)
    {
        Directory.CreateDirectory(appData);
        File.WriteAllText(FileIn(appData), JsonSerializer.Serialize(this));
    }
}

public sealed record AutoExportState(DateTimeOffset LastRun, string Folder);

/// <summary>
/// 背景執行（PcMaintenance --auto，由登入項目每 6 小時叫一次）：到期才清理、到期才匯出，不開視窗、不關任何程式，
/// 瀏覽器開著就略過它的快取；垃圾桶永遠不清。
/// </summary>
public static class MacAutoRun
{
    public static async Task<int> RunAsync(AppSettings settings, FileLog log, ICommandRunner runner, string appData, DateTimeOffset now)
    {
        var auto = MacAutoSettings.Load(appData);
        if (auto.AutoClean)
        {
            var stateFile = Path.Combine(appData, "auto-clean.json");
            if (AutoCleanSchedule.IsDue(AutoCleanSchedule.Load(stateFile), now, settings.AutoCleanIntervalDays))
            {
                var catalog = MacJunkCatalog.Build().Where(c => !settings.DisabledJunkCategories.Contains(c.Id)).ToList();
                var report = new AutoCleaner(settings, log).Run(catalog, isElevated: false, dryRun: false);
                AutoCleanSchedule.Save(stateFile, new AutoCleanState(now, report.Bytes, report.Files));
            }
        }

        var folder = settings.InventoryFolder.Length > 0 ? settings.InventoryFolder : auto.ExportFolder;
        if (folder.Length > 0)
        {
            var stateFile = Path.Combine(appData, "auto-export.json");
            AutoExportState? last = null;
            try { if (File.Exists(stateFile)) last = JsonSerializer.Deserialize<AutoExportState>(File.ReadAllText(stateFile)); }
            catch (Exception ex) when (ex is IOException or JsonException) { }
            bool due = last is null || last.Folder != folder || last.LastRun > now || settings.InventoryIntervalDays <= 0
                       || now - last.LastRun >= TimeSpan.FromDays(settings.InventoryIntervalDays);
            if (due)
            {
                if (!Directory.Exists(folder))
                {
                    log.Warn($"自動匯出略過：找不到資料夾 {folder}（網路磁碟可能還沒連上）");
                    return 0;
                }
                try
                {
                    var files = await MacExport.WriteAsync(folder, runner, now.LocalDateTime).ConfigureAwait(false);
                    File.WriteAllText(stateFile, JsonSerializer.Serialize(new AutoExportState(now, folder)));
                    log.Info($"自動匯出完成：{string.Join("、", files.Select(Path.GetFileName))}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    log.Error("自動匯出失敗", ex);
                    return 1;
                }
            }
        }
        return 0;
    }
}

/// <summary>自動維護的登入項目：~/Library/LaunchAgents/com.ernie0.pcmaintenance.auto.plist（只有這個使用者）。</summary>
public static class MacAutoAgent
{
    public const string Label = "com.ernie0.pcmaintenance.auto";
    public const int IntervalSeconds = 6 * 3600;

    public static string PlistPath => Path.Combine(MacPaths.Library, "LaunchAgents", Label + ".plist");
    public static bool IsInstalled => File.Exists(PlistPath);

    public static string BuildPlist(string executable) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{Label}</string>
          <key>ProgramArguments</key>
          <array><string>{SecurityElement.Escape(executable)}</string><string>--auto</string></array>
          <key>RunAtLoad</key><true/>
          <key>StartInterval</key><integer>{IntervalSeconds}</integer>
          <key>ProcessType</key><string>Background</string>
        </dict>
        </plist>
        """;

    /// <summary>App 還在「下載項目」或磁碟映像檔裡時（macOS 會把它放到隨機的暫存位置執行），登入項目之後會找不到它。</summary>
    public static string? CheckExecutable(string? executable)
    {
        if (string.IsNullOrEmpty(executable)) return "找不到電腦維護工具的位置";
        if (executable.Contains("/AppTranslocation/", StringComparison.Ordinal) || executable.StartsWith("/Volumes/", StringComparison.Ordinal))
            return "請先把「電腦維護工具」拖到「應用程式」資料夾，從那裡打開後再開啟自動維護";
        return null;
    }

    public static async Task<string?> InstallAsync(ICommandRunner runner, string? executable)
    {
        if (CheckExecutable(executable) is { } problem) return problem;
        Directory.CreateDirectory(Path.GetDirectoryName(PlistPath)!);
        await File.WriteAllTextAsync(PlistPath, BuildPlist(executable!)).ConfigureAwait(false);
        var domain = $"gui/{MacNative.CurrentUserId}";
        await runner.RunAsync("/bin/launchctl", ["bootout", $"{domain}/{Label}"], TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        var r = await runner.RunAsync("/bin/launchctl", ["bootstrap", domain, PlistPath], TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        return r.ExitCode == 0 ? null : "已設定，下次登入時開始（現在無法立刻啟動：" + r.Error.Trim() + "）";
    }

    public static async Task<string?> RemoveAsync(ICommandRunner runner)
    {
        await runner.RunAsync("/bin/launchctl", ["bootout", $"gui/{MacNative.CurrentUserId}/{Label}"], TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        try { if (File.Exists(PlistPath)) File.Delete(PlistPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "無法移除登入項目：" + UserMessage.For(ex); }
        return null;
    }
}
