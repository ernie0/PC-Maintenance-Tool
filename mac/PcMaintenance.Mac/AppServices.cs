using PcMaintenance.Core.Common;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac;

/// <summary>各頁共用的設定、紀錄與指令執行。</summary>
public sealed class AppServices
{
    public required AppSettings Settings { get; init; }
    public string? SettingsWarning { get; init; }
    public required FileLog Log { get; init; }
    public required ICommandRunner Commands { get; init; }

    /// <summary>不是在 Mac 上執行（開發時在 Windows 看畫面）：電腦資訊改用示範資料。</summary>
    public static bool IsPreview => !OperatingSystem.IsMacOS();

    public static AppServices Create()
    {
        var loaded = SettingsLoader.Load(MacPaths.CompanySettings, Path.Combine(MacPaths.AppData, "settings.json"));
        return new AppServices
        {
            Settings = loaded.Settings,
            SettingsWarning = loaded.Warning,
            Log = new FileLog(Path.Combine(MacPaths.AppData, "logs")),
            Commands = new CommandRunner(),
        };
    }
}
