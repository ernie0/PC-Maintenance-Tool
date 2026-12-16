namespace PcMaintenance.Mac.Core.Platform;

/// <summary>Mac 上常用的位置。家目錄可由環境變數 PCMAINT_HOME 覆寫（測試與在 Windows 上看畫面時用）。</summary>
public static class MacPaths
{
    public static string Home =>
        Environment.GetEnvironmentVariable("PCMAINT_HOME") is { Length: > 0 } overridden
            ? overridden
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>磁碟根目錄「/」。可由環境變數 PCMAINT_ROOT 覆寫（在 Windows 上看畫面時指到假的資料夾）。</summary>
    public static string Root =>
        Environment.GetEnvironmentVariable("PCMAINT_ROOT") is { Length: > 0 } overridden ? overridden : "/";

    /// <summary>把 Mac 上的絕對路徑（例如設定檔裡寫的程式位置）對應到目前的根目錄；在 Mac 上原樣回傳。</summary>
    public static string Resolve(string macPath, string? root = null)
    {
        root ??= Root;
        return root == "/" || !macPath.StartsWith('/') ? macPath : Path.Combine(root, macPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>所有使用者共用的資源庫（/Library）。</summary>
    public static string LocalLibrary => Path.Combine(Root, "Library");

    /// <summary>放 App 的資料夾：/Applications 與家目錄的 Applications（系統內建的 /System/Applications 不列）。</summary>
    public static IReadOnlyList<string> ApplicationFolders => [Path.Combine(Root, "Applications"), Path.Combine(Home, "Applications")];

    public static string Library => Path.Combine(Home, "Library");
    public static string Caches => Path.Combine(Library, "Caches");
    public static string Logs => Path.Combine(Library, "Logs");
    public static string Downloads => Path.Combine(Home, "Downloads");

    /// <summary>電腦維護工具自己的資料（紀錄、設定）。</summary>
    public static string AppData => Path.Combine(Library, "Application Support", "PcMaintenance");

    /// <summary>公司統一派送的設定檔位置（所有使用者共用）。</summary>
    public static string CompanySettings => OperatingSystem.IsMacOS()
        ? "/Library/Application Support/PcMaintenance/settings.json"
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PcMaintenance", "settings.json");

    private static readonly Dictionary<string, string> FinderNames = new(StringComparer.Ordinal)
    {
        ["Desktop"] = "桌面", ["Documents"] = "文件", ["Downloads"] = "下載項目", ["Pictures"] = "圖片",
        ["Music"] = "音樂", ["Movies"] = "影片", ["Library"] = "資源庫", ["Applications"] = "應用程式", ["Public"] = "公共",
    };

    /// <summary>家目錄底下的標準資料夾用 Finder 顯示的中文名稱（例如 Documents 顯示「文件」），其他照原名。</summary>
    public static string DisplayName(string path)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        bool underHome = string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), Path.TrimEndingDirectorySeparator(Home), StringComparison.Ordinal);
        return underHome && FinderNames.TryGetValue(name, out var shown) ? shown : name;
    }
}
