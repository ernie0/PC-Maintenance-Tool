using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.Journal;

namespace PcMaintenance.Mac.ViewModels;

public sealed record JournalRow(ChangeRecord Record)
{
    public string Time => Record.Time.LocalDateTime.ToString("yyyy/MM/dd HH:mm");
    public string Description => Record.Description;
    public string Target => Record.Target;
    public bool CanRestore => MacRestore.CanRestore(Record);
    public string StateText => Record.Restored
        ? $"已復原（{Record.RestoredTime?.LocalDateTime:MM/dd HH:mm}）"
        : CanRestore ? "" : Record.Kind == ChangeKind.FolderRecycled ? "請從垃圾桶「放回原處」" : "";
}

/// <summary>變更紀錄：這個工具改過的每一項（停用背景項目、移除登入項目、解除安裝），可以一筆一筆復原。</summary>
public sealed partial class JournalViewModel(AppServices services) : PageViewModel
{
    public override string Title => "變更紀錄";
    public override string Subtitle => "這個工具改過的設定與移走的項目；改錯了可以在這裡復原（清掉的垃圾檔不會記錄）";

    public ObservableCollection<JournalRow> Rows { get; } = [];
    [ObservableProperty] private string _status = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RestoreCommand))] private bool _isBusy;

    public override void OnNavigatedTo() => Reload();

    private void Reload()
    {
        Rows.Clear();
        foreach (var r in services.Journal.Records.OrderByDescending(r => r.Time)) Rows.Add(new JournalRow(r));
        Status =Rows.Count == 0 ? "還沒有任何變更。" : $"共 {Rows.Count} 筆，{Rows.Count(r => r.CanRestore)} 筆可以復原。";
    }

    private bool CanRun() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RestoreAsync(JournalRow? row)
    {
        if (row is null) return;
        IsBusy = true;
        try
        {
            var error = await new MacRestore(services.Commands, services.Journal, services.Log).RestoreAsync(row.Record);
            IsBusy = false;
            Reload();
            Status = error is null ? $"已復原：{row.Description}" : $"無法復原：{error}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            services.Log.Error("復原失敗", ex);
            Status = "無法復原：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }
}
