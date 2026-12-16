using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Core.Junk;
using PcMaintenance.Mac.Core.Junk;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.ViewModels;

public sealed partial class JunkItem(JunkCategory category) : ObservableObject
{
    public JunkCategory Category { get; } = category;
    [ObservableProperty] private bool _isSelected = category.DefaultSelected;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SizeText), nameof(Note), nameof(HasNote), nameof(CanClean))] private JunkScanResult? _result;
    [ObservableProperty] private string _outcome = "";

    public string SizeText => Result is null ? "—" : MacSize.Format(Result.TotalBytes);
    public string? Note => Result?.Warning;
    public bool HasNote => !string.IsNullOrEmpty(Note);
    public bool CanClean => Result is { CanClean: true, TotalBytes: > 0 } || Result is { CanClean: true, Category.IsRecycleBin: true, ItemCount: > 0 };
}

public sealed partial class JunkViewModel(AppServices services) : PageViewModel
{
    public override string Title => "垃圾檔清理";
    public override string Subtitle => "清掉快取、記錄檔與暫存檔，空出磁碟空間；先掃描、確認後才清";

    public ObservableCollection<JunkItem> Items { get; } = [];
    [ObservableProperty] private string _status = "按「掃描」看看可以清出多少空間。";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(AskCleanCommand))] private bool _isBusy;
    [ObservableProperty] private bool _isConfirming;
    [ObservableProperty] private string _confirmText = "";

    private bool CanScan() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        IsBusy = true;
        Status = "正在掃描…";
        try
        {
            var previous = Items.ToDictionary(i => i.Category.Id, i => i.IsSelected);
            Items.Clear();
            var scanner = new JunkScanner(services.Settings);
            foreach (var category in MacJunkCatalog.Build().Where(c => !services.Settings.DisabledJunkCategories.Contains(c.Id)))
            {
                var item = new JunkItem(category);
                if (previous.TryGetValue(category.Id, out var selected)) item.IsSelected = selected;
                Items.Add(item);
                item.Result = await Task.Run(() => scanner.Scan(category, isElevated: false));
            }
            long total = Items.Where(i => i.CanClean).Sum(i => i.Result!.TotalBytes);
            Status = $"掃描完成，可以清出 {MacSize.Format(total)}。勾選要清的項目後按「清理」。";
        }
        catch (Exception ex)
        {
            services.Log.Error("垃圾檔掃描失敗", ex);
            Status = "掃描失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    private bool CanAskClean() => !IsBusy && Items.Count > 0;

    [RelayCommand(CanExecute = nameof(CanAskClean))]
    private void AskClean()
    {
        var chosen = Items.Where(i => i.IsSelected && i.CanClean).ToList();
        if (chosen.Count == 0) { Status = "沒有勾選可以清理的項目。"; return; }
        var lines = chosen.Select(i => $"・{i.Category.Name}：{i.SizeText}").ToList();
        lines.AddRange(chosen.Select(i => i.Category.ConfirmNote).OfType<string>());
        if (chosen.Any(i => i.Category.IsRecycleBin)) lines.Add("垃圾桶清空後無法復原。");
        lines.Add($"放了 {services.Settings.MinFileAgeHours} 小時以內的檔案不會清，以免影響正在用的程式。");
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
        long freed = 0;
        int deleted = 0, skipped = 0;
        try
        {
            var cleaner = new JunkCleaner(services.Settings, services.Log);
            foreach (var item in Items.Where(i => i.IsSelected && i.CanClean).ToList())
            {
                Status = $"正在清理「{item.Category.Name}」…";
                var result = await Task.Run(() => cleaner.Clean(item.Result!));
                freed += result.FreedBytes;
                deleted += result.Deleted;
                skipped += result.TotalSkipped;
                item.Outcome = result.Note is { } note
                    ? note.Replace("資源回收筒", "垃圾桶")
                    : $"已清出 {MacSize.Format(result.FreedBytes)}" + (result.TotalSkipped > 0 ? $"，{result.TotalSkipped} 個略過" : "");
            }
            Status = $"清理完成：清出 {MacSize.Format(freed)}（{deleted} 個檔案）" + (skipped > 0 ? $"，{skipped} 個正在使用或已變更而略過。" : "。");
        }
        catch (Exception ex)
        {
            services.Log.Error("垃圾檔清理失敗", ex);
            Status = "清理中斷：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }
}
