namespace PcMaintenance.Mac.Core.Platform;

/// <summary>Mac 上常用的位置。家目錄可由環境變數 PCMAINT_HOME 覆寫（測試與在 Windows 上看畫面時用）。</summary>
public static class MacPaths
{
    public static string Home =>
        Environment.GetEnvironmentVariable("PCMAINT_HOME") is { Length: > 0 } overridden
            ? overridden
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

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
}
