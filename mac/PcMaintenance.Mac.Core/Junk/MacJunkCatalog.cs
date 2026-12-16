using PcMaintenance.Core.Junk;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.Junk;

/// <summary>
/// Mac 版的垃圾檔清理項目。掃描與清理沿用 Windows 版同一套程式（超過設定時數的檔案才清、不跟進符號連結、
/// 相關程式開著時先不清），這裡只決定清哪些位置。各項目互不重疊，同一個檔案不會算兩次。
/// </summary>
public static class MacJunkCatalog
{
    /// <summary>瀏覽器在 ~/Library/Caches 底下的資料夾，另外列成「瀏覽器快取」，瀏覽器開著時先不清。</summary>
    private static readonly string[] BrowserCacheFolders =
        ["Google", "com.google.Chrome", "Microsoft Edge", "com.microsoft.edgemac", "Firefox", "org.mozilla.firefox", "com.apple.Safari", "BraveSoftware"];

    public static IReadOnlyList<JunkCategory> Build(string? home = null)
    {
        string library = Path.Combine(home ?? MacPaths.Home, "Library");
        string caches = Path.Combine(library, "Caches");
        string logs = Path.Combine(library, "Logs");
        string developer = Path.Combine(library, "Developer");
        string downloads = Path.Combine(home ?? MacPaths.Home, "Downloads");

        return
        [
            new()
            {
                Id = "mac-app-caches",
                Name = "應用程式快取",
                Description = "各應用程式自己存的快取（~/資源庫/Caches），刪掉後需要時會重新產生",
                Locations = [new JunkLocation(caches, FileName: "*"), .. Children(caches, except: BrowserCacheFolders)],
            },
            new()
            {
                Id = "mac-browser-caches",
                Name = "瀏覽器快取",
                Description = "Safari、Chrome、Edge、Firefox 的網頁快取；瀏覽器開著時會等關閉後再清",
                Locations = [.. BrowserCacheFolders.Select(name => new JunkLocation(Path.Combine(caches, name)))],
                BlockingProcesses = ["Safari", "Google Chrome", "Microsoft Edge", "firefox", "Brave Browser"],
                BlockingAppName = "瀏覽器",
            },
            new()
            {
                Id = "mac-logs",
                Name = "應用程式記錄檔",
                Description = "應用程式留下的記錄檔（~/資源庫/Logs），不含當機報告",
                Locations = [new JunkLocation(logs, FileName: "*"), .. Children(logs, except: ["DiagnosticReports"])],
            },
            new()
            {
                Id = "mac-crash-reports",
                Name = "當機報告",
                Description = "程式當掉時留下的報告；排查問題時可能用得到，預設不清",
                DefaultSelected = false,
                Locations = [new JunkLocation(Path.Combine(logs, "DiagnosticReports"))],
            },
            new()
            {
                Id = "mac-xcode",
                Name = "Xcode 開發暫存",
                Description = "Xcode 的編譯暫存（DerivedData）與模擬器快取；不含封存的 App（Archives）",
                Locations =
                [
                    new JunkLocation(Path.Combine(developer, "Xcode", "DerivedData")),
                    new JunkLocation(Path.Combine(developer, "CoreSimulator", "Caches")),
                ],
                BlockingProcesses = ["Xcode"],
                BlockingAppName = "Xcode",
            },
            new()
            {
                Id = "mac-download-installers",
                Name = "下載資料夾裡的安裝檔",
                Description = "「下載」資料夾裡的 .dmg、.pkg 安裝檔；裝好之後通常用不到，預設不清",
                DefaultSelected = false,
                Locations = [new JunkLocation(downloads, FileName: "*.dmg"), new JunkLocation(downloads, FileName: "*.pkg")],
                ConfirmNote = "「下載」資料夾裡的 .dmg、.pkg 會永久刪除，不會進垃圾桶。",
            },
            new()
            {
                Id = "mac-trash",
                Name = "垃圾桶",
                Description = "清空垃圾桶，清空後無法復原",
                DefaultSelected = false,
                IsRecycleBin = true,
            },
        ];
    }

    /// <summary>資料夾底下每個子資料夾各算一個位置（跳過指定名稱與符號連結）。</summary>
    private static IEnumerable<JunkLocation> Children(string folder, string[] except)
    {
        IEnumerable<DirectoryInfo> dirs;
        try { dirs = new DirectoryInfo(folder).Exists ? new DirectoryInfo(folder).EnumerateDirectories().ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var dir in dirs)
        {
            if (except.Contains(dir.Name, StringComparer.OrdinalIgnoreCase) || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            yield return new JunkLocation(dir.FullName);
        }
    }
}
