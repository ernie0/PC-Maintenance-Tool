using System.Globalization;
using System.Text.RegularExpressions;
using PcMaintenance.Core.Common;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.DiskTools;

public sealed record VerifyResult(bool Ok, string Message, string Output);

/// <summary>Time Machine 留在本機磁碟上的快照（com.apple.TimeMachine.2026-12-16-093000.local）。</summary>
public sealed record LocalSnapshot(string Name, string Date, DateTime? Time);

/// <summary>磁碟工具：檢查磁碟（diskutil verifyVolume，只檢查、不修改）與 Time Machine 本機快照。</summary>
public static partial class MacDisks
{
    [GeneratedRegex(@"com\.apple\.TimeMachine\.(\d{4}-\d{2}-\d{2}-\d{6})\.local")]
    private static partial Regex SnapshotName();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}-\d{6}$")]
    private static partial Regex SafeDate();

    /// <summary>檢查磁碟的檔案系統。開機磁碟也可以在使用中檢查（系統會先做快照），可能要幾分鐘。</summary>
    public static async Task<VerifyResult> VerifyAsync(ICommandRunner runner, string mountPoint, CancellationToken ct = default)
    {
        var r = await runner.RunAsync("/usr/sbin/diskutil", ["verifyVolume", mountPoint], TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
        return Interpret(r);
    }

    public static VerifyResult Interpret(CommandResult r)
    {
        var text = (r.Output + "\n" + r.Error).Trim();
        if (r.TimedOut) return new VerifyResult(false, "檢查太久沒有結束，已停止；請改用「磁碟工具程式」的「急救」", text);
        if (r.ExitCode == 0) return new VerifyResult(true, "檢查完成，沒有發現問題", text);
        if (text.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) || text.Contains("must be run as root", StringComparison.OrdinalIgnoreCase))
            return new VerifyResult(false, "這顆磁碟需要管理員權限才能檢查，請改用「磁碟工具程式」的「急救」", text);
        if (text.Contains("Unable to unmount", StringComparison.OrdinalIgnoreCase) || text.Contains("couldn't unmount", StringComparison.OrdinalIgnoreCase))
            return new VerifyResult(false, "磁碟正在使用中，無法檢查；請關掉使用它的 App 後再試", text);
        return new VerifyResult(false, "發現問題：請先備份資料，再到「磁碟工具程式」對這顆磁碟執行「急救」", text);
    }

    public static IReadOnlyList<LocalSnapshot> ParseSnapshots(string output) =>
        SnapshotName().Matches(output)
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .Select(d => new LocalSnapshot($"com.apple.TimeMachine.{d}.local", d,
                DateTime.TryParseExact(d, "yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null))
            .OrderByDescending(s => s.Date, StringComparer.Ordinal)
            .ToList();

    public static async Task<(IReadOnlyList<LocalSnapshot> Snapshots, string? Error)> ListSnapshotsAsync(ICommandRunner runner)
    {
        var r = await runner.RunAsync("/usr/bin/tmutil", ["listlocalsnapshots", "/"], TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return r.ExitCode == 0 && !r.TimedOut ? (ParseSnapshots(r.Output), null) : ([], "讀不到本機快照" + (r.Error.Trim() is { Length: > 0 } e ? $"：{e}" : ""));
    }

    /// <summary>
    /// 刪除 Time Machine 本機快照（備份硬碟上的備份不受影響）。要管理員密碼，由 macOS 跳出密碼視窗。
    /// 日期都檢查過只含數字與「-」才放進指令。
    /// </summary>
    public static async Task<string?> DeleteSnapshotsAsync(ICommandRunner runner, IReadOnlyList<LocalSnapshot> snapshots, FileLog log)
    {
        var dates = snapshots.Select(s => s.Date).Where(d => SafeDate().IsMatch(d)).ToList();
        if (dates.Count == 0) return "沒有可以刪除的快照";
        var commands = string.Join("; ", dates.Select(d => $"/usr/bin/tmutil deletelocalsnapshots {d}"));
        var r = await runner.RunAsync("/usr/bin/osascript",
            ["-e", $"do shell script \"{commands}\" with prompt \"電腦維護工具要刪除 {dates.Count} 個 Time Machine 本機快照\" with administrator privileges"],
            TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        if (r.Error.Contains("-128", StringComparison.Ordinal)) return "已取消（沒有輸入管理員密碼）";
        if (r.TimedOut) return "系統沒有回應，請再試一次";
        if (r.ExitCode != 0)
        {
            log.Warn($"刪除本機快照失敗（{r.ExitCode}）：{r.Error.Trim()}");
            return "系統拒絕刪除" + (r.Error.Trim() is { Length: > 0 } e ? $"：{e}" : "");
        }
        log.Info($"刪除 Time Machine 本機快照 {dates.Count} 個：{string.Join("、", dates)}");
        return null;
    }
}
