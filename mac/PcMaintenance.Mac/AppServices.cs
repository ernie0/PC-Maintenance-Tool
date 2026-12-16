using PcMaintenance.Core.Common;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Preview;

namespace PcMaintenance.Mac;

/// <summary>各頁共用的設定、紀錄、變更紀錄與指令執行。</summary>
public sealed class AppServices
{
    public required AppSettings Settings { get; init; }
    public string? SettingsWarning { get; init; }
    public required FileLog Log { get; init; }
    public required ChangeJournal Journal { get; init; }
    public required ICommandRunner Commands { get; init; }
    /// <summary>整台電腦的 CPU 時間計數（預覽模式是示範值）。</summary>
    public required Func<CpuTicks?> CpuTicks { get; init; }

    /// <summary>不是在 Mac 上執行（開發時在 Windows 看畫面）：系統資訊與指令改用示範資料。</summary>
    public static bool IsPreview => !OperatingSystem.IsMacOS();

    public static AppServices Create()
    {
        var loaded = SettingsLoader.Load(MacPaths.CompanySettings, Path.Combine(MacPaths.AppData, "settings.json"));
        var preview = IsPreview ? new PreviewCommands() : null;
        return new AppServices
        {
            Settings = loaded.Settings,
            SettingsWarning = loaded.Warning,
            Log = new FileLog(Path.Combine(MacPaths.AppData, "logs")),
            Journal = new ChangeJournal(Path.Combine(MacPaths.AppData, "journal.json")),
            Commands = preview ?? (ICommandRunner)new CommandRunner(),
            CpuTicks = preview is null ? MacNative.ReadCpuTicks : preview.CpuTicks,
        };
    }

    /// <summary>在 Finder 中顯示並選取這個項目。</summary>
    public Task RevealInFinderAsync(string path) =>
        IsPreview ? Task.CompletedTask : Commands.RunAsync("/usr/bin/open", ["-R", path], TimeSpan.FromSeconds(15));

    /// <summary>打開「系統設定」的某一頁，例如登入項目：com.apple.LoginItems-Settings.extension。</summary>
    public Task OpenSettingsAsync(string pane) =>
        IsPreview ? Task.CompletedTask : Commands.RunAsync("/usr/bin/open", [$"x-apple.systempreferences:{pane}"], TimeSpan.FromSeconds(15));
}
