using System.Text.RegularExpressions;
using PcMaintenance.Core.Common;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Core.Startup;

public enum LaunchScope
{
    /// <summary>~/Library/LaunchAgents：只有這個使用者登入時執行。</summary>
    UserAgent,
    /// <summary>/Library/LaunchAgents：每個使用者登入時都會執行。</summary>
    AllUsersAgent,
    /// <summary>/Library/LaunchDaemons：開機就執行、不用登入（改它要管理員密碼）。</summary>
    SystemDaemon,
}

/// <summary>一個 launchd 背景項目（讀自 plist，加上 launchctl 的停用清單與執行狀態）。</summary>
public sealed record LaunchItem
{
    public required string Label { get; init; }
    public required LaunchScope Scope { get; init; }
    public required string PlistPath { get; init; }
    public string? Program { get; init; }
    public string Arguments { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string When { get; init; } = "";
    public bool DisabledInPlist { get; init; }
    /// <summary>launchctl 停用清單裡的值；沒有列就是 null（照 plist 的 Disabled）。</summary>
    public bool? DisabledOverride { get; init; }
    public int? Pid { get; init; }
    public string? Risk { get; init; }

    public bool Enabled => !(DisabledOverride ?? DisabledInPlist);
    public bool IsRunning => Pid is > 0;
    public bool NeedsAdmin => Scope == LaunchScope.SystemDaemon;

    public string ScopeName => Scope switch
    {
        LaunchScope.UserAgent => "只有你登入時",
        LaunchScope.AllUsersAgent => "所有使用者登入時",
        _ => "開機時（系統服務）",
    };
}

public static partial class LaunchItemScanner
{
    public static IReadOnlyList<(string Folder, LaunchScope Scope)> DefaultFolders() =>
    [
        (Path.Combine(MacPaths.Library, "LaunchAgents"), LaunchScope.UserAgent),
        (Path.Combine(MacPaths.LocalLibrary, "LaunchAgents"), LaunchScope.AllUsersAgent),
        (Path.Combine(MacPaths.LocalLibrary, "LaunchDaemons"), LaunchScope.SystemDaemon),
    ];

    public static IReadOnlyList<LaunchItem> Scan(
        IEnumerable<(string Folder, LaunchScope Scope)> folders,
        IReadOnlyDictionary<string, bool> userDisabled,
        IReadOnlyDictionary<string, bool> systemDisabled,
        IReadOnlyDictionary<string, int?> running)
    {
        var items = new List<LaunchItem>();
        foreach (var (folder, scope) in folders)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.plist").ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (Read(file, scope) is not { } item) continue;
                var disabled = scope == LaunchScope.SystemDaemon ? systemDisabled : userDisabled;
                items.Add(item with
                {
                    DisabledOverride = disabled.TryGetValue(item.Label, out var d) ? d : null,
                    Pid = scope == LaunchScope.SystemDaemon ? null : running.GetValueOrDefault(item.Label),
                });
            }
        }
        return items;
    }

    public static LaunchItem? Read(string plistPath, LaunchScope scope)
    {
        if (Plist.LoadDictionary(plistPath) is not { } d || d.Text("Label") is not { Length: > 0 } label) return null;
        var args = d.TryGetValue("ProgramArguments", out var a) && a is List<object?> list ? list.OfType<string>().ToList() : [];
        var program = d.Text("Program") ?? args.FirstOrDefault();
        // ProgramArguments 的第一個是程式本身，後面才是參數
        var shownArgs = string.Join(' ', args.Skip(1).Select(Quote));
        return new LaunchItem
        {
            Label = label,
            Scope = scope,
            PlistPath = plistPath,
            Program = program,
            Arguments = shownArgs,
            DisplayName = FriendlyName(label, program),
            When = DescribeWhen(d, scope),
            DisabledInPlist = d.Flag("Disabled"),
            Risk = DescribeRisk(program, args),
        };
    }

    private static string Quote(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    /// <summary>程式在某個 .app 裡就顯示 App 名稱，否則顯示識別名稱。</summary>
    internal static string FriendlyName(string label, string? program)
    {
        if (program is { Length: > 0 })
        {
            var at = program.IndexOf(".app/", StringComparison.OrdinalIgnoreCase);
            if (at < 0 && program.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) at = program.Length - 4;
            if (at > 0)
            {
                var start = program.LastIndexOf('/', at) + 1;
                return program[start..at];
            }
        }
        return label;
    }

    internal static string DescribeWhen(Dictionary<string, object?> d, LaunchScope scope)
    {
        var parts = new List<string>();
        if (d.Flag("RunAtLoad")) parts.Add(scope == LaunchScope.SystemDaemon ? "開機時執行" : "登入時執行");
        if (d.TryGetValue("KeepAlive", out var keep) && (keep is true || keep is Dictionary<string, object?>)) parts.Add("常駐（結束後會自動再啟動）");
        if (d.TryGetValue("StartInterval", out var iv) && iv is long seconds and > 0)
            parts.Add(seconds % 3600 == 0 ? $"每 {seconds / 3600} 小時執行"
                : seconds % 60 == 0 ? $"每 {seconds / 60} 分鐘執行"
                : seconds >= 120 ? $"約每 {Math.Round(seconds / 60.0)} 分鐘執行"
                : $"每 {seconds} 秒執行");
        if (d.ContainsKey("StartCalendarInterval")) parts.Add("定時執行");
        if (d.ContainsKey("WatchPaths") || d.ContainsKey("QueueDirectories")) parts.Add("檔案變動時執行");
        if (d.ContainsKey("MachServices") && parts.Count == 0) parts.Add("有程式需要時才執行");
        return parts.Count > 0 ? string.Join("、", parts) : "有需要時才執行";
    }

    private static readonly string[] Interpreters = ["sh", "bash", "zsh", "python", "python3", "perl", "ruby", "osascript", "node", "curl"];

    /// <summary>值得再看一眼的跡象。不代表有害，所以只標示、不會自動停用。</summary>
    internal static string? DescribeRisk(string? program, IReadOnlyList<string> args)
    {
        if (program is not { Length: > 0 }) return "沒有指定要執行的程式";
        var notes = new List<string>();
        var resolved = MacPaths.Resolve(program);
        if (program.StartsWith('/') && !File.Exists(resolved) && !Directory.Exists(resolved))
            notes.Add("程式檔已不存在（可能是移除軟體後留下的）");
        var home = MacPaths.Home.Replace('\\', '/').TrimEnd('/');
        string? folder =
            Under(program, "/tmp/") || Under(program, "/private/tmp/") || Under(program, "/var/tmp/") || Under(program, "/private/var/folders/") ? "暫存資料夾"
            : Under(program, "/Users/Shared/") ? "公共資料夾"
            : Under(program.Replace('\\', '/'), home + "/Downloads/") ? "下載項目"
            : null;
        if (folder is not null) notes.Add($"從{folder}執行");
        else if (program.Split('/').Any(part => part.Length > 1 && part[0] == '.')) notes.Add("從隱藏資料夾執行");
        var exe = Path.GetFileName(program);
        if (Interpreters.Contains(exe, StringComparer.Ordinal))
        {
            var text = string.Join(' ', args.Skip(1));
            notes.Add("透過指令稿執行" + (text.Length > 0 ? $"：{(text.Length > 80 ? text[..80] + "…" : text)}" : ""));
        }
        return notes.Count > 0 ? string.Join("；", notes) : null;
    }

    private static bool Under(string path, string folder) => path.StartsWith(folder, StringComparison.Ordinal);

    [GeneratedRegex("^\\s*\"(?<label>[^\"]+)\"\\s*=>\\s*(?<state>disabled|enabled|true|false)\\s*$")]
    private static partial Regex DisabledLine();

    /// <summary>解析 <c>launchctl print-disabled &lt;範圍&gt;</c>：只讀「disabled services」那一段。</summary>
    public static Dictionary<string, bool> ParseDisabled(string text)
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool inside = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!inside)
            {
                if (line.TrimStart().StartsWith("disabled services", StringComparison.Ordinal)) inside = true;
                continue;
            }
            if (line.Trim() == "}") break;
            var m = DisabledLine().Match(line);
            if (m.Success) result[m.Groups["label"].Value] = m.Groups["state"].Value is "disabled" or "true";
        }
        return result;
    }

    /// <summary>解析 <c>launchctl list</c>：PID（沒在跑是「-」）、上次結束代碼、識別名稱。</summary>
    public static Dictionary<string, int?> ParseList(string text)
    {
        var result = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n').Skip(1))
        {
            var cols = raw.TrimEnd('\r').Split('\t');
            if (cols.Length < 3 || cols[2].Length == 0) continue;
            result[cols[2]] = int.TryParse(cols[0], out var pid) ? pid : null;
        }
        return result;
    }
}

/// <summary>停用或啟用背景項目：只寫進 launchctl 的停用清單，不改、不刪 plist 檔，隨時可以改回來。</summary>
public sealed partial class LaunchItemControl(ICommandRunner runner, ChangeJournal journal, FileLog log)
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$")]
    private static partial Regex SafeLabel();

    /// <summary>讀 launchctl 的停用清單（你的與系統的）與目前在執行的背景項目。</summary>
    public async Task<LaunchState> ReadStateAsync()
    {
        var uid = MacNative.CurrentUserId;
        var user = await runner.RunAsync("/bin/launchctl", ["print-disabled", $"gui/{uid}"], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var system = await runner.RunAsync("/bin/launchctl", ["print-disabled", "system"], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var list = await runner.RunAsync("/bin/launchctl", ["list"], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        return new LaunchState(
            user.ExitCode == 0 ? LaunchItemScanner.ParseDisabled(user.Output) : [],
            system.ExitCode == 0 ? LaunchItemScanner.ParseDisabled(system.Output) : [],
            list.ExitCode == 0 ? LaunchItemScanner.ParseList(list.Output) : [],
            user.ExitCode == 0 ? null : "讀不到停用清單，顯示的狀態可能不準");
    }

    /// <summary>成功回傳 null，失敗回傳要給使用者看的原因。</summary>
    public async Task<string?> SetEnabledAsync(LaunchItem item, bool enabled)
    {
        if (!SafeLabel().IsMatch(item.Label)) return "這個項目的識別名稱含有特殊字元，請到「系統設定」處理";
        string verb = enabled ? "enable" : "disable";
        CommandResult result;
        if (item.NeedsAdmin)
        {
            // 系統服務要管理員：由 macOS 跳出密碼視窗（識別名稱已檢查過只含英數與 . _ -）
            var prompt = $"電腦維護工具要{(enabled ? "啟用" : "停用")}系統服務「{item.DisplayName.Replace("\"", "")}」";
            result = await runner.RunAsync("/usr/bin/osascript",
                ["-e", $"do shell script \"/bin/launchctl {verb} system/{item.Label}\" with prompt \"{prompt}\" with administrator privileges"],
                TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            if (result.Error.Contains("-128", StringComparison.Ordinal)) return "已取消（沒有輸入管理員密碼）";
        }
        else
        {
            result = await runner.RunAsync("/bin/launchctl", [verb, $"gui/{MacNative.CurrentUserId}/{item.Label}"], TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        }
        if (result.TimedOut) return "系統沒有回應，請再試一次";
        if (result.ExitCode != 0)
        {
            log.Warn($"launchctl {verb} {item.Label} 失敗（{result.ExitCode}）：{result.Error.Trim()}");
            return "系統拒絕這個變更" + (result.Error.Trim() is { Length: > 0 } e ? $"：{e}" : "");
        }
        journal.Add(new ChangeRecord
        {
            Kind = ChangeKind.MacLaunchItem,
            Target = item.Label,
            Description = $"{(enabled ? "啟用" : "停用")}背景項目「{item.DisplayName}」（{item.ScopeName}）",
            RestoreData = new Dictionary<string, string>
            {
                ["label"] = item.Label,
                ["scope"] = item.Scope.ToString(),
                ["enabled"] = (!enabled).ToString(),
            },
        });
        log.Info($"launchctl {verb} {item.Label}（{item.Scope}）");
        return null;
    }
}

public sealed record LaunchState(
    IReadOnlyDictionary<string, bool> UserDisabled,
    IReadOnlyDictionary<string, bool> SystemDisabled,
    IReadOnlyDictionary<string, int?> Running,
    string? Warning);
