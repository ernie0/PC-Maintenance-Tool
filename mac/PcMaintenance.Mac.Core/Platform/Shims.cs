using PcMaintenance.Mac.Core.Platform;

// 共用的 Windows 版核心檔案（垃圾檔掃描／清理、重複檔）會呼叫這兩個類別；Mac 版在這裡換成 Mac 的做法。

namespace PcMaintenance.Core.Common
{
    /// <summary>Mac 版的「資源回收筒」＝垃圾桶。</summary>
    public static class RecycleBin
    {
        public static (long Bytes, long Items) Query() => MacTrash.Measure();
        public static bool Empty() => MacTrash.Empty();
        public static bool Send(string path) => MacTrash.MoveToTrash(path);
    }
}

namespace PcMaintenance.Core.Junk
{
    /// <summary>Mac 沒有 Windows 磁碟清理；Mac 版的清理項目不會用到它。</summary>
    public static class WindowsDiskCleanup
    {
        public static string? Run(string handler, PcMaintenance.Core.Common.FileLog? log = null) => "這個項目只在 Windows 版提供";
    }
}

namespace PcMaintenance.Core.Inventory
{
    /// <summary>
    /// 與 Windows 版 InventoryExport、HealthLimits 相同的名稱與門檻（Windows 版那兩個檔案連著 Windows 專屬功能，不能直接共用）。
    /// 改了 Windows 版要一起改，否則 Windows 的「多台電腦」頁會讀不到 Mac 的匯出。
    /// </summary>
    public static class InventoryExport
    {
        public const string SoftwareKind = "軟體清單";
        public const string SystemKind = "電腦配備";
        public const string ExtensionsKind = "瀏覽器擴充功能";

        public static string DefaultFileName(string kind, string computerName, DateTime now, string extension = ".csv") =>
            $"{kind}-{computerName}-{now:yyyyMMdd}{extension}";
    }

    public static class HealthLimits
    {
        public const int StaleUpdateDays = 40;
        public const int WornBatteryPercent = 60;
        public const int LongUptimeDays = 14;
        public const double LowFreePercent = 10;
    }
}

namespace PcMaintenance.Core.SystemInfo
{
    /// <summary>與 Windows 版 BackupStatus.NothingFound 相同：多台電腦頁看到這個字才會提醒「沒有備份」。</summary>
    public static class BackupStatus
    {
        public const string NothingFound = "沒有偵測到";
    }
}
