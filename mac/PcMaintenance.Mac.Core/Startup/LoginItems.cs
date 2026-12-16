using PcMaintenance.Core.Common;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.Startup;

/// <summary>「系統設定 → 一般 → 登入項目」裡「登入時開啟」的 App。</summary>
public sealed record LoginItem(string Name, string Path, bool Hidden);

/// <summary>
/// 透過 System Events 讀取、移除、加回登入時開啟的 App。第一次使用時 macOS 會問要不要允許「電腦維護工具」控制「System Events」。
/// 名稱與路徑一律用參數傳給指令稿，不拼進指令稿內容。
/// </summary>
public sealed class LoginItems(ICommandRunner runner, ChangeJournal journal, FileLog log)
{
    private const string Osascript = "/usr/bin/osascript";

    private static readonly string[] ListScript =
    [
        "-e", "set out to \"\"",
        "-e", "tell application \"System Events\"",
        "-e", "repeat with li in login items",
        "-e", "set out to out & (name of li) & tab & (path of li) & tab & (hidden of li) & linefeed",
        "-e", "end repeat",
        "-e", "end tell",
        "-e", "return out",
    ];

    public static IReadOnlyList<LoginItem> Parse(string output) =>
        output.Split('\n')
            .Select(l => l.TrimEnd('\r').Split('\t'))
            .Where(c => c.Length >= 2 && c[0].Length > 0)
            .Select(c => new LoginItem(c[0], c[1] == "missing value" ? "" : c[1], c.Length > 2 && c[2] == "true"))
            .ToList();

    public async Task<(IReadOnlyList<LoginItem> Items, string? Error)> ReadAsync()
    {
        var r = await runner.RunAsync(Osascript, ListScript, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        return r.ExitCode == 0 && !r.TimedOut ? (Parse(r.Output), null) : ([], Explain(r));
    }

    public async Task<string?> RemoveAsync(LoginItem item)
    {
        var r = await runner.RunAsync(Osascript,
        [
            "-e", "on run argv",
            "-e", "tell application \"System Events\" to delete login item (item 1 of argv)",
            "-e", "end run",
            item.Name,
        ], TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        if (r.ExitCode != 0 || r.TimedOut) return Explain(r);
        journal.Add(new ChangeRecord
        {
            Kind = ChangeKind.MacLoginItem,
            Target = item.Name,
            Description = $"登入時不再開啟「{item.Name}」",
            RestoreData = new Dictionary<string, string> { ["name"] = item.Name, ["path"] = item.Path, ["hidden"] = item.Hidden.ToString() },
        });
        log.Info($"移除登入項目：{item.Name}（{item.Path}）");
        return null;
    }

    public async Task<string?> AddAsync(LoginItem item)
    {
        if (item.Path.Length == 0) return "不知道這個 App 的位置，請到「系統設定 → 一般 → 登入項目」加回";
        var r = await runner.RunAsync(Osascript,
        [
            "-e", "on run argv",
            "-e", "tell application \"System Events\" to make login item at end with properties {path:(item 1 of argv), hidden:((item 2 of argv) is \"true\")}",
            "-e", "end run",
            item.Path, item.Hidden ? "true" : "false",
        ], TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        if (r.ExitCode != 0 || r.TimedOut) return Explain(r);
        journal.Add(new ChangeRecord
        {
            Kind = ChangeKind.MacLoginItem,
            Target = item.Name,
            Description = $"登入時開啟「{item.Name}」（加回）",
            RestoreData = new Dictionary<string, string> { ["name"] = item.Name, ["path"] = item.Path, ["hidden"] = item.Hidden.ToString(), ["added"] = "True" },
        });
        log.Info($"加回登入項目：{item.Name}（{item.Path}）");
        return null;
    }

    internal static string Explain(CommandResult r)
    {
        if (r.TimedOut) return "等候系統回應逾時；如果畫面上有詢問權限的視窗，請按「好」後再試一次";
        if (r.Error.Contains("-1743", StringComparison.Ordinal) || r.Error.Contains("Not authorized", StringComparison.OrdinalIgnoreCase))
            return "還沒允許讀取登入項目：請到「系統設定 → 隱私權與安全性 → 自動化」，讓「電腦維護工具」可以控制「System Events」";
        if (r.Error.Contains("-128", StringComparison.Ordinal)) return "已取消";
        return "系統回報錯誤" + (r.Error.Trim() is { Length: > 0 } e ? $"：{e}" : "");
    }
}
