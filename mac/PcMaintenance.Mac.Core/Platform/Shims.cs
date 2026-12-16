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
