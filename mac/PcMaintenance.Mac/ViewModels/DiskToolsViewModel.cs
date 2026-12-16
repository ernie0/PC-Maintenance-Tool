using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Mac.Core.DiskTools;
using PcMaintenance.Mac.Core.Health;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.ViewModels;

public sealed partial class VolumeRow(MacVolume volume) : ObservableObject
{
    public MacVolume Volume { get; } = volume;
    public string Name => Volume.Name;
    public string Where => Volume.MountPoint == "/" ? "開機磁碟" : Volume.Internal ? "內建磁碟" : "外接磁碟";
    public string SpaceText => $"可用 {MacSize.Format(Volume.Free)}，共 {MacSize.Format(Volume.Size)}";
    public double UsedPercent => 100 - Volume.FreePercent;
    public string HealthText => Volume.Smart switch
    {
        "Verified" => "磁碟自我檢測：正常",
        "Failing" => "磁碟自我檢測：異常，請立刻備份並送修",
        _ => "磁碟自我檢測：不支援或讀不到",
    };
    public bool IsFailing => Volume.Smart == "Failing";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowOk), nameof(ShowBad))] private string _result = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowOk), nameof(ShowBad))] private bool _resultOk = true;
    public bool ShowOk => Result.Length > 0 && ResultOk;
    public bool ShowBad => Result.Length > 0 && !ResultOk;
    [ObservableProperty] private bool _isChecking;
}

/// <summary>磁碟工具：各磁碟的空間與健康、檢查檔案系統、Time Machine 本機快照。</summary>
public sealed partial class DiskToolsViewModel(AppServices services) : PageViewModel
{
    public override string Title => "磁碟工具";
    public override string Subtitle => "檢查磁碟有沒有錯誤、清掉 Time Machine 留在本機的快照；修復請用「磁碟工具程式」";

    public ObservableCollection<VolumeRow> Volumes { get; } = [];
    public ObservableCollection<LocalSnapshot> Snapshots { get; } = [];

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _snapshotStatus = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(VerifyCommand), nameof(AskDeleteSnapshotsCommand), nameof(RefreshCommand))] private bool _isBusy;
    [ObservableProperty] private bool _isConfirming;
    [ObservableProperty] private string _confirmText = "";
    private bool _loaded;

    public override void OnNavigatedTo()
    {
        if (!_loaded) _ = RefreshAsync();
    }

    private bool CanRun() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        Status = "正在讀取磁碟…";
        try
        {
            var profile = await services.Commands.RunAsync("/usr/sbin/system_profiler", ["-json", "-detailLevel", "basic", "SPStorageDataType"], TimeSpan.FromSeconds(60));
            Volumes.Clear();
            if (profile.ExitCode == 0)
                foreach (var v in MacFacts.Parse(profile.Output).UserVolumes) Volumes.Add(new VolumeRow(v));
            Status = Volumes.Count > 0 ? "按「檢查」只會讀取、不會修改磁碟；開機磁碟也可以在使用中檢查，大約需要幾分鐘。" : "讀不到磁碟資訊。";
            await LoadSnapshotsAsync();
            _loaded = true;
        }
        catch (Exception ex)
        {
            services.Log.Error("讀取磁碟失敗", ex);
            Status = "讀取磁碟失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    private async Task LoadSnapshotsAsync()
    {
        var (snapshots, error) = await MacDisks.ListSnapshotsAsync(services.Commands);
        Snapshots.Clear();
        foreach (var s in snapshots) Snapshots.Add(s);
        SnapshotStatus = error ?? (snapshots.Count == 0
            ? "沒有本機快照。"
            : $"有 {snapshots.Count} 個本機快照。macOS 會在空間不夠時自動刪掉它們；要馬上空出空間（例如安裝大型更新前）可以手動刪除。");
        AskDeleteSnapshotsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task VerifyAsync(VolumeRow? row)
    {
        if (row is null) return;
        IsBusy = true;
        row.IsChecking = true;
        row.Result = "檢查中，請稍候…";
        try
        {
            var result = await MacDisks.VerifyAsync(services.Commands, row.Volume.MountPoint);
            row.ResultOk = result.Ok;
            row.Result = result.Message;
            services.Log.Info($"檢查磁碟 {row.Volume.MountPoint}：{result.Message}");
        }
        finally
        {
            row.IsChecking = false;
            IsBusy = false;
        }
    }

    private bool CanAskDelete() => !IsBusy && Snapshots.Count > 0;

    [RelayCommand(CanExecute = nameof(CanAskDelete))]
    private void AskDeleteSnapshots()
    {
        ConfirmText = $"要刪除 {Snapshots.Count} 個 Time Machine 本機快照。" + Environment.NewLine
                      + "外接硬碟或網路上的 Time Machine 備份不受影響；只是在下次備份前，無法用這些快照還原最近幾小時的檔案。" + Environment.NewLine
                      + "macOS 會要求輸入管理員密碼。";
        IsConfirming = true;
    }

    [RelayCommand]
    private void CancelDelete() => IsConfirming = false;

    [RelayCommand]
    private async Task DeleteSnapshotsAsync()
    {
        IsConfirming = false;
        IsBusy = true;
        try
        {
            var error = await MacDisks.DeleteSnapshotsAsync(services.Commands, Snapshots.ToList(), services.Log);
            await LoadSnapshotsAsync();
            if (error is not null) SnapshotStatus = error;
            else if (AppServices.IsPreview) SnapshotStatus += "（預覽模式：示範資料）";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private Task OpenDiskUtilityAsync() =>
        AppServices.IsPreview ? Task.CompletedTask : services.Commands.RunAsync("/usr/bin/open", ["-b", "com.apple.DiskUtility"], TimeSpan.FromSeconds(15));
}
