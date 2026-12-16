using PcMaintenance.Core.Common;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.Startup;

namespace PcMaintenance.Mac.Core.Journal;

/// <summary>「變更紀錄」的復原：背景項目改回原狀、登入項目加回、移到垃圾桶的 App 與殘留放回原處。</summary>
public sealed class MacRestore(ICommandRunner runner, ChangeJournal journal, FileLog log)
{
    public static bool CanRestore(ChangeRecord r) => !r.Restored && r.Kind switch
    {
        ChangeKind.MacLaunchItem => r.RestoreData.ContainsKey("label") && r.RestoreData.ContainsKey("enabled"),
        ChangeKind.MacLoginItem => r.RestoreData.ContainsKey("name"),
        ChangeKind.FolderRecycled => r.RestoreData.TryGetValue("trashed", out var t) && t.Length > 0,
        _ => false,
    };

    /// <summary>成功回傳 null，失敗回傳要給使用者看的原因。</summary>
    public async Task<string?> RestoreAsync(ChangeRecord record)
    {
        if (record.Restored) return "這筆已經復原過了";
        if (!CanRestore(record)) return record.Kind == ChangeKind.FolderRecycled
            ? "這筆沒有記下垃圾桶裡的位置，請打開垃圾桶，在項目上按右鍵選「放回原處」"
            : "這種變更無法自動復原";

        string? error = record.Kind switch
        {
            ChangeKind.MacLaunchItem => await RestoreLaunchItemAsync(record).ConfigureAwait(false),
            ChangeKind.MacLoginItem => await RestoreLoginItemAsync(record).ConfigureAwait(false),
            _ => MacTrash.PutBack(record.RestoreData["trashed"], record.RestoreData.GetValueOrDefault("path", record.Target)),
        };
        if (error is not null) return error;
        journal.MarkRestored(record.Id);
        log.Info($"已復原：{record.Description}");
        return null;
    }

    private Task<string?> RestoreLaunchItemAsync(ChangeRecord record)
    {
        var data = record.RestoreData;
        var scope = Enum.TryParse<LaunchScope>(data.GetValueOrDefault("scope"), out var s) ? s : LaunchScope.UserAgent;
        var item = new LaunchItem
        {
            Label = data["label"],
            Scope = scope,
            PlistPath = "",
            DisplayName = data["label"],
        };
        return new LaunchItemControl(runner, journal, log).SetEnabledAsync(item, bool.TryParse(data["enabled"], out var on) && on);
    }

    private Task<string?> RestoreLoginItemAsync(ChangeRecord record)
    {
        var data = record.RestoreData;
        var item = new LoginItem(data["name"], data.GetValueOrDefault("path", ""), data.GetValueOrDefault("hidden") == bool.TrueString);
        var items = new LoginItems(runner, journal, log);
        return data.GetValueOrDefault("added") == bool.TrueString ? items.RemoveAsync(item) : items.AddAsync(item);
    }
}
