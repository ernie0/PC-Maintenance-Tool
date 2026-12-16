using System.Globalization;
using System.Text.RegularExpressions;
using PcMaintenance.Core.Common;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.Startup;

namespace PcMaintenance.Mac.Core.Uninstall;

public sealed record MacApp
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public string BundleId { get; init; } = "";
    public string Version { get; init; } = "";
    public bool IsAppStore { get; init; }
    public bool IsApple { get; init; }
}

public sealed record MacLeftover(string Path, string Reason, bool DefaultSelected, long SizeBytes);

public static partial class MacAppScanner
{
    /// <summary>列出資料夾裡的 App（含下一層的子資料夾，例如「Adobe Photoshop 2025/Adobe Photoshop 2025.app」）。</summary>
    public static IReadOnlyList<MacApp> Scan(IEnumerable<string> folders)
    {
        var apps = new List<MacApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            foreach (var path in Candidates(folder))
                if (Read(path) is { } app && seen.Add(app.Path)) apps.Add(app);
        }
        return apps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static IEnumerable<string> Candidates(string folder)
    {
        List<string> entries;
        try { entries = Directory.EnumerateDirectories(folder).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var entry in entries)
        {
            if (IsLink(entry)) continue;
            if (entry.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) { yield return entry; continue; }
            List<string> inner;
            try { inner = Directory.EnumerateDirectories(entry, "*.app").ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var app in inner) if (!IsLink(app)) yield return app;
        }
    }

    private static bool IsLink(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    public static MacApp? Read(string appPath)
    {
        var info = Plist.LoadDictionary(System.IO.Path.Combine(appPath, "Contents", "Info.plist"));
        var fileName = System.IO.Path.GetFileNameWithoutExtension(System.IO.Path.TrimEndingDirectorySeparator(appPath));
        if (fileName.Length == 0) return null;
        var id = info?.Text("CFBundleIdentifier") ?? "";
        return new MacApp
        {
            // Finder 顯示的是檔名（可能已被使用者改過），所以名稱用檔名
            Name = fileName,
            Path = System.IO.Path.TrimEndingDirectorySeparator(appPath),
            BundleId = id,
            Version = info?.Text("CFBundleShortVersionString") ?? info?.Text("CFBundleVersion") ?? "",
            IsAppStore = File.Exists(System.IO.Path.Combine(appPath, "Contents", "_MASReceipt", "receipt")),
            IsApple = id.StartsWith("com.apple.", StringComparison.Ordinal),
        };
    }

    /// <summary>資料夾（或檔案）大小；不跟進符號連結。</summary>
    public static long SizeOf(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return new DirectoryInfo(path).EnumerateFiles("*", options).Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>解析 <c>mdls -raw -name kMDItemLastUsedDate 檔案…</c>：每個值以 NUL 分隔，沒有紀錄是「(null)」。</summary>
    public static IReadOnlyList<DateTime?> ParseLastUsed(string output) =>
        output.Split('\0')
            .Select(v => MdlsDate().Match(v.Trim()) is { Success: true } m
                         && DateTimeOffset.TryParseExact($"{m.Groups["t"].Value} {m.Groups["h"].Value}:{m.Groups["m"].Value}",
                             "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                ? t.LocalDateTime : (DateTime?)null)
            .ToList();

    // 例：2026-11-30 08:15:02 +0000
    [GeneratedRegex(@"^(?<t>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) (?<h>[+-]\d{2})(?<m>\d{2})$")]
    private static partial Regex MdlsDate();

    /// <summary>最後使用時間（Spotlight 的紀錄）。數量對不上或讀不到時回傳空的。</summary>
    public static async Task<Dictionary<string, DateTime>> ReadLastUsedAsync(ICommandRunner runner, IReadOnlyList<MacApp> apps)
    {
        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in apps.Chunk(100))
        {
            var args = new List<string> { "-raw", "-name", "kMDItemLastUsedDate" };
            args.AddRange(batch.Select(a => a.Path));
            var r = await runner.RunAsync("/usr/bin/mdls", args, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            if (r.ExitCode != 0) continue;
            var values = ParseLastUsed(r.Output);
            if (values.Count < batch.Length) continue;
            for (int i = 0; i < batch.Length; i++)
                if (values[i] is { } t) result[batch[i].Path] = t;
        }
        return result;
    }
}

/// <summary>
/// 找 App 移除後留下的東西：只認「完全等於」套件識別名稱或 App 名稱的項目，不猜、不模糊比對。
/// 快取、記錄檔、視窗狀態預設勾選；可能有使用者資料的（App 資料、偏好設定）預設不勾。
/// </summary>
public static partial class MacLeftoverScanner
{
    /// <summary>公司名稱的資料夾常被同一家的多個 App 共用，不當成殘留。</summary>
    private static readonly HashSet<string> SharedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Apple", "Google", "Microsoft", "Adobe", "Mozilla", "JetBrains", "Oracle", "Autodesk", "Logitech", "Steam", "Unity",
    };

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.-]*\\.[A-Za-z0-9.-]+$")]
    private static partial Regex BundleIdShape();

    public static IReadOnlyList<MacLeftover> Scan(MacApp app, IReadOnlyCollection<MacApp> installed, string home, string? root = null)
    {
        var results = new List<MacLeftover>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lib = System.IO.Path.Combine(home, "Library");

        void Add(string path, string reason, bool selected)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return;
            if (IsLink(path) || !seen.Add(path)) return;
            results.Add(new MacLeftover(path, reason, selected, MacAppScanner.SizeOf(path)));
        }

        if (!app.IsApple && BundleIdShape().IsMatch(app.BundleId)
            && !installed.Any(o => o.Path != app.Path && o.BundleId.Equals(app.BundleId, StringComparison.OrdinalIgnoreCase)))
        {
            var id = app.BundleId;
            Add(System.IO.Path.Combine(lib, "Caches", id), "快取", true);
            Add(System.IO.Path.Combine(lib, "HTTPStorages", id), "網路快取", true);
            Add(System.IO.Path.Combine(lib, "HTTPStorages", id + ".binarycookies"), "網路快取", true);
            Add(System.IO.Path.Combine(lib, "WebKit", id), "網頁快取", true);
            Add(System.IO.Path.Combine(lib, "Cookies", id + ".binarycookies"), "Cookie", true);
            Add(System.IO.Path.Combine(lib, "Logs", id), "記錄檔", true);
            Add(System.IO.Path.Combine(lib, "Saved Application State", id + ".savedState"), "視窗狀態", true);
            Add(System.IO.Path.Combine(lib, "Application Scripts", id), "App 的指令稿", true);
            Add(System.IO.Path.Combine(lib, "Preferences", id + ".plist"), "偏好設定（重新安裝時會用到）", false);
            Add(System.IO.Path.Combine(lib, "Application Support", id), "App 資料（可能有你的檔案）", false);
            Add(System.IO.Path.Combine(lib, "Containers", id), "App 資料（可能有你的檔案）", false);
        }

        var name = app.Name;
        if (name.Length >= 3 && !SharedNames.Contains(name)
            && !installed.Any(o => o.Path != app.Path && o.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            Add(System.IO.Path.Combine(lib, "Caches", name), "快取", true);
            Add(System.IO.Path.Combine(lib, "Logs", name), "記錄檔", true);
            Add(System.IO.Path.Combine(lib, "Application Support", name), "App 資料（可能有你的檔案）", false);
        }

        // 只屬於這個 App 的背景項目：程式就在這個 App 裡面
        var agents = System.IO.Path.Combine(lib, "LaunchAgents");
        if (Directory.Exists(agents))
        {
            foreach (var plist in SafeFiles(agents, "*.plist"))
            {
                if (LaunchItemScanner.Read(plist, LaunchScope.UserAgent) is { Program: { } program }
                    && IsInside(program, app.Path, root))
                    Add(plist, "這個 App 的背景項目", true);
            }
        }
        return results;
    }

    private static bool IsInside(string macProgram, string appPath, string? root)
    {
        var resolved = MacPaths.Resolve(macProgram, root).Replace('\\', '/');
        var app = appPath.Replace('\\', '/').TrimEnd('/') + "/";
        return resolved.StartsWith(app, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> SafeFiles(string folder, string pattern)
    {
        try { return Directory.EnumerateFiles(folder, pattern).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsLink(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }
}

public sealed record UninstallOutcome(bool AppRemoved, string Message, int LeftoversRemoved, int LeftoversFailed, long FreedBytes);

/// <summary>把 App 與勾選的殘留移到垃圾桶（可從 Finder「放回原處」），每一項都寫進變更紀錄。</summary>
public sealed class MacAppRemover(ChangeJournal journal, FileLog log)
{
    public UninstallOutcome Remove(MacApp app, long appSize, IReadOnlyList<MacLeftover> leftovers, bool isRunning)
    {
        if (app.IsApple) return new UninstallOutcome(false, "這是 macOS 內建的 App，不能移除", 0, 0, 0);
        if (isRunning) return new UninstallOutcome(false, $"「{app.Name}」還開著，請先結束它再移除", 0, 0, 0);
        if (!Directory.Exists(app.Path)) return new UninstallOutcome(false, "找不到這個 App，可能已經被移除了", 0, 0, 0);

        if (!MacTrash.MoveToTrash(app.Path, out var appTrashed))
        {
            log.Warn($"App 無法移到垃圾桶：{app.Path}");
            return new UninstallOutcome(false,
                "macOS 不讓這個 App 被移走（可能需要管理員，或要在「系統設定 → 隱私權與安全性 → App 管理」允許電腦維護工具）。可以按「在 Finder 中顯示」，把它拖到垃圾桶。",
                0, 0, 0);
        }
        Record(app, app.Path, appTrashed, $"解除安裝「{app.Name}」（已移到垃圾桶）");
        long freed = appSize;
        int removed = 0, failed = 0;
        foreach (var item in leftovers)
        {
            if (MacTrash.MoveToTrash(item.Path, out var trashed))
            {
                removed++;
                freed += item.SizeBytes;
                Record(app, item.Path, trashed, $"移除「{app.Name}」的殘留：{item.Reason}（已移到垃圾桶）");
            }
            else if (File.Exists(item.Path) || Directory.Exists(item.Path))
            {
                failed++;
                log.Warn($"殘留無法移到垃圾桶：{item.Path}");
            }
        }
        var message = $"已把「{app.Name}」移到垃圾桶" + (removed > 0 ? $"，連同 {removed} 項殘留" : "")
                      + (failed > 0 ? $"；{failed} 項殘留移不走（macOS 保護或正在使用）" : "") + "。需要時可以從垃圾桶放回原處。";
        return new UninstallOutcome(true, message, removed, failed, freed);
    }

    private void Record(MacApp app, string path, string? trashed, string description)
    {
        journal.Add(new ChangeRecord
        {
            Kind = ChangeKind.FolderRecycled,
            Target = path,
            Description = description,
            RestoreData = new Dictionary<string, string> { ["path"] = path, ["trashed"] = trashed ?? "", ["bundleId"] = app.BundleId },
        });
        log.Info($"{description}：{path}");
    }
}
