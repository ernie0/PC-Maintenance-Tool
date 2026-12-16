using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Core.Junk;
using PcMaintenance.Mac.Core.Health;
using PcMaintenance.Mac.Core.Inventory;
using PcMaintenance.Mac.Core.Junk;
using PcMaintenance.Mac.Core.Performance;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.Startup;

namespace PcMaintenance.Mac.ViewModels;

public sealed record CheckRow(CheckResult Result)
{
    private static readonly IBrush Green = new SolidColorBrush(Color.FromRgb(0x1A, 0x7F, 0x37));
    private static readonly IBrush Amber = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
    private static readonly IBrush Red = new SolidColorBrush(Color.FromRgb(0xB4, 0x23, 0x18));

    public string Mark => Result.State switch { CheckState.Ok => "✔", CheckState.Advice => "！", _ => "✘" };
    public IBrush MarkBrush => Result.State switch { CheckState.Ok => Green, CheckState.Advice => Amber, _ => Red };
    public string Title => Result.Title;
    public string Detail => Result.Detail;
    public string NextStep => Result.NextStep is { } n ? "下一步：" + n : "";
    public bool HasNextStep => Result.NextStep is not null;
}

/// <summary>一鍵維護：一次檢查垃圾檔與電腦健康，確認後才清理；也在這裡開關自動維護。</summary>
public sealed partial class MaintenanceViewModel(AppServices services) : PageViewModel
{
    public override string Title => "一鍵維護";
    public override string Subtitle => "一次檢查垃圾檔、磁碟、更新、安全性與備份；看完結果再決定要不要清理";

    public ObservableCollection<CheckRow> Checks { get; } = [];
    private readonly List<JunkScanResult> _junk = [];

    [ObservableProperty] private string _status = "按「開始檢查」，大約需要半分鐘到一分鐘（會連線問 Apple 有沒有新的更新）。";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(AskCleanCommand))] private bool _isBusy;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(AskCleanCommand))] private long _junkBytes;
    [ObservableProperty] private string _junkText = "還沒檢查";
    [ObservableProperty] private string _junkDetail = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _hasChecks;
    [ObservableProperty] private bool _isConfirming;
    [ObservableProperty] private string _confirmText = "";

    // 自動維護
    [ObservableProperty] private bool _autoClean;
    [ObservableProperty] private string _autoStatus = "";
    [ObservableProperty] private string _autoNotice = "";
    private bool _loadingAuto;

    public string AutoCleanLabel => $"每 {services.Settings.AutoCleanIntervalDays} 天自動清理垃圾檔（只清預設勾選的項目，不清垃圾桶）";

    public override void OnNavigatedTo() => LoadAuto();

    private bool CanCheck() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        IsBusy = true;
        Checks.Clear();
        HasChecks = false;
        _junk.Clear();
        JunkBytes = 0;
        Summary = "";
        try
        {
            Status = "正在掃描垃圾檔…";
            var scanner = new JunkScanner(services.Settings);
            var categories = MacJunkCatalog.Build()
                .Where(c => c.DefaultSelected && !c.IsRecycleBin && !services.Settings.DisabledJunkCategories.Contains(c.Id)).ToList();
            foreach (var category in categories)
            {
                var result = await Task.Run(() => scanner.Scan(category, isElevated: false));
                if (result is { CanClean: true, TotalBytes: > 0 }) _junk.Add(result);
            }
            JunkBytes = _junk.Sum(r => r.TotalBytes);
            JunkText = JunkBytes > 0 ? $"可以清出 {MacSize.Format(JunkBytes)}" : "沒有需要清的垃圾檔";
            JunkDetail = string.Join("、", _junk.OrderByDescending(r => r.TotalBytes).Select(r => $"{r.Category.Name} {MacSize.Format(r.TotalBytes)}"));

            Status = "正在讀取電腦狀態…";
            var input = await ReadHealthAsync();
            Status = "正在連線檢查 macOS 更新…";
            input = input with { PendingUpdates = await MacUpdates.ReadPendingAsync(services.Commands) };
            foreach (var r in MacChecks.Evaluate(input)) Checks.Add(new CheckRow(r));
            HasChecks = Checks.Count > 0;

            int problems = Checks.Count(c => c.Result.State == CheckState.Problem), advice = Checks.Count(c => c.Result.State == CheckState.Advice);
            Summary = problems + advice == 0 ? "✔ 檢查的項目都正常" : $"{(problems > 0 ? $"✘ {problems} 項要處理" : "")}{(problems > 0 && advice > 0 ? "，" : "")}{(advice > 0 ? $"！{advice} 項建議" : "")}";
            Status = $"檢查完成（{DateTime.Now:HH:mm}）。" + (JunkBytes > 0 ? "垃圾檔要按「清理」才會清。" : "");
        }
        catch (Exception ex)
        {
            services.Log.Error("一鍵維護檢查失敗", ex);
            Status = "檢查中斷：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    private async Task<MacHealthInput> ReadHealthAsync()
    {
        var profile = await services.Commands.RunAsync("/usr/sbin/system_profiler",
            ["-json", "-detailLevel", "basic", .. PcMaintenance.Mac.Core.SystemInfo.MacSystemInfo.DataTypes], TimeSpan.FromSeconds(90));
        MacFacts? facts = null;
        try { if (profile.ExitCode == 0) facts = MacFacts.Parse(profile.Output); }
        catch (System.Text.Json.JsonException ex) { services.Log.Warn("system_profiler 輸出無法解析：" + ex.Message); }

        DateTime? lastUpdate = null;
        var history = await services.Commands.RunAsync("/usr/sbin/system_profiler", ["-json", "SPInstallHistoryDataType"], TimeSpan.FromSeconds(90));
        try { if (history.ExitCode == 0 && history.Output.Length > 0) lastUpdate = MacUpdates.LastOsUpdate(history.Output); }
        catch (System.Text.Json.JsonException) { }

        var state = await new LaunchItemControl(services.Commands, services.Journal, services.Log).ReadStateAsync();
        var risky = LaunchItemScanner.Scan(LaunchItemScanner.DefaultFolders(), state.UserDisabled, state.SystemDisabled, state.Running)
            .Count(i => i.Enabled && i.Risk is not null);

        return new MacHealthInput
        {
            Facts = facts,
            Security = await MacSecurity.ReadAsync(services.Commands),
            Memory = await MacMemory.ReadAsync(services.Commands),
            LastOsUpdate = lastUpdate,
            Backup = MacBackup.Read(MacPaths.LocalLibrary, MacPaths.Home),
            RiskyStartupItems = risky,
            Now = DateTime.Now,
        };
    }

    private bool CanAskClean() => !IsBusy && JunkBytes > 0;

    [RelayCommand(CanExecute = nameof(CanAskClean))]
    private void AskClean()
    {
        var lines = _junk.Select(r => $"・{r.Category.Name}：{MacSize.Format(r.TotalBytes)}").ToList();
        lines.AddRange(_junk.Select(r => r.Category.ConfirmNote).OfType<string>());
        lines.Add($"放了 {services.Settings.MinFileAgeHours} 小時以內的檔案不會清；垃圾桶不會動。");
        ConfirmText = string.Join(Environment.NewLine, lines);
        IsConfirming = true;
    }

    [RelayCommand]
    private void CancelClean() => IsConfirming = false;

    [RelayCommand]
    private async Task CleanAsync()
    {
        IsConfirming = false;
        IsBusy = true;
        try
        {
            var cleaner = new JunkCleaner(services.Settings, services.Log);
            long freed = 0;
            int skipped = 0;
            foreach (var result in _junk.ToList())
            {
                Status = $"正在清理「{result.Category.Name}」…";
                var r = await Task.Run(() => cleaner.Clean(result));
                freed += r.FreedBytes;
                skipped += r.TotalSkipped;
            }
            _junk.Clear();
            JunkBytes = 0;
            JunkText = $"已清出 {MacSize.Format(freed)}";
            JunkDetail = skipped > 0 ? $"{skipped} 個檔案正在使用或已變更而略過" : "";
            Status = "清理完成。";
        }
        catch (Exception ex)
        {
            services.Log.Error("一鍵維護清理失敗", ex);
            Status = "清理中斷：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    private void LoadAuto()
    {
        _loadingAuto = true;
        AutoClean = MacAutoSettings.Load(MacPaths.AppData).AutoClean;
        _loadingAuto = false;
        var last = AutoCleanSchedule.Load(Path.Combine(MacPaths.AppData, "auto-clean.json"));
        AutoStatus = last is null
            ? (AutoClean ? "還沒有自動清理過（登入後幾分鐘內會執行第一次）。" : "")
            : $"上次自動清理：{last.LastRun.LocalDateTime:yyyy/MM/dd HH:mm}，清出 {MacSize.Format(last.FreedBytes)}。";
    }

    partial void OnAutoCleanChanged(bool value)
    {
        if (_loadingAuto) return;
        _ = ApplyAutoAsync(value);
    }

    private async Task ApplyAutoAsync(bool clean)
    {
        var settings = MacAutoSettings.Load(MacPaths.AppData) with { AutoClean = clean };
        settings.Save(MacPaths.AppData);
        AutoNotice = await AutoAgent.SyncAsync(services, settings) ?? (clean ? "已開啟：登入時與之後每 6 小時檢查一次，到期才清理。" : "已關閉自動清理。");
        LoadAuto();
    }
}

/// <summary>依照自動清理與自動匯出的設定，建立或移除自動維護的登入項目（兩頁共用）。</summary>
public static class AutoAgent
{
    public static bool Needed(AppServices services, MacAutoSettings auto) =>
        auto.AutoClean || auto.ExportFolder.Length > 0 || services.Settings.InventoryFolder.Length > 0;

    /// <summary>成功回傳 null，失敗回傳原因。預覽模式不建立真的登入項目。</summary>
    public static async Task<string?> SyncAsync(AppServices services, MacAutoSettings auto)
    {
        if (AppServices.IsPreview) return "預覽模式：設定已存檔，但不會建立真的登入項目。";
        return Needed(services, auto)
            ? await MacAutoAgent.InstallAsync(services.Commands, Environment.ProcessPath)
            : await MacAutoAgent.RemoveAsync(services.Commands);
    }
}
