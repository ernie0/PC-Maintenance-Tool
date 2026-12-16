using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Core.DiskAnalysis;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.ViewModels;

public sealed record FolderRow(string Name, string Path, long Size, double Percent, string Detail)
{
    public string SizeText => MacSize.Format(Size);
}

public sealed record FileRow(string Name, string Folder, long Size)
{
    public string SizeText => MacSize.Format(Size);
}

public sealed partial class DuplicateFileRow(DuplicateFile file, string root) : ObservableObject
{
    public DuplicateFile File { get; } = file;
    public string Name => System.IO.Path.GetFileName(File.Path);
    public string Folder => System.IO.Path.GetRelativePath(root, System.IO.Path.GetDirectoryName(File.Path) ?? root) is "." ? "（搜尋的資料夾）" : System.IO.Path.GetRelativePath(root, System.IO.Path.GetDirectoryName(File.Path)!);
    public string Modified => File.LastWriteUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
    [ObservableProperty] private bool _isSelected;
}

public sealed record DuplicateGroupRow(DuplicateGroup Group, IReadOnlyList<DuplicateFileRow> Files)
{
    public string Header => $"{Files.Count} 個相同的檔案，每個 {MacSize.Format(Group.Size)}（多佔 {MacSize.Format(Group.WastedBytes)}）";
}

public sealed partial class DiskViewModel(AppServices services) : PageViewModel
{
    public override string Title => "磁碟分析";
    public override string Subtitle => "找出哪些資料夾、檔案最佔空間，以及內容完全相同的重複檔";

    // ---- 資料夾大小 ----
    [ObservableProperty] private string _sizeRoot = MacPaths.Home;
    [ObservableProperty] private string _sizeStatus = "選一個資料夾，按「分析」。";
    public ObservableCollection<FolderRow> Folders { get; } = [];
    public ObservableCollection<FileRow> LargestFiles { get; } = [];
    public ObservableCollection<string> Kinds { get; } = [];

    // ---- 重複檔 ----
    [ObservableProperty] private string _duplicateRoot = MacPaths.Home;
    [ObservableProperty] private string _duplicateStatus = "選一個資料夾，按「尋找重複檔」。只比對 1 MB 以上的檔案，內容完全相同才算。";
    public ObservableCollection<DuplicateGroupRow> Groups { get; } = [];
    [ObservableProperty] private bool _isConfirming;
    [ObservableProperty] private string _confirmText = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand), nameof(FindDuplicatesCommand), nameof(AskRemoveCommand), nameof(SelectAllButNewestCommand))]
    private bool _isBusy;

    private CancellationTokenSource? _cts;
    private bool CanRun() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task AnalyzeAsync()
    {
        if (!Directory.Exists(SizeRoot)) { SizeStatus = "找不到這個資料夾"; return; }
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var progress = new Progress<ScanProgress>(p => SizeStatus = $"已看過 {p.Files:N0} 個檔案，共 {MacSize.Format(p.Bytes)}…");
        try
        {
            string root = SizeRoot;
            var result = await Task.Run(() => new FolderSizeScanner(30).Scan(root, progress, _cts.Token));
            Folders.Clear();
            LargestFiles.Clear();
            Kinds.Clear();
            long total = Math.Max(result.Root.Size, 1);
            foreach (var child in result.Root.Children.Take(40))
                Folders.Add(new FolderRow(MacPaths.DisplayName(child.Path), child.Path, child.Size, child.Size * 100.0 / total,
                    $"{child.FileCount:N0} 個檔案" + (child.AccessDenied ? "，部分無法讀取" : "")));
            foreach (var f in result.LargestFiles.Take(30))
                LargestFiles.Add(new FileRow(Path.GetFileName(f.Path), Path.GetDirectoryName(f.Path) ?? "", f.Size));
            foreach (var k in result.Kinds.Where(k => k.Bytes > 0).OrderByDescending(k => k.Bytes))
                Kinds.Add($"{k.Name} {MacSize.Format(k.Bytes)}");
            SizeStatus = $"共 {MacSize.Format(result.Root.Size)}、{result.TotalFiles:N0} 個檔案（{result.Elapsed.TotalSeconds:0.0} 秒）"
                + (result.AccessDeniedFolders > 0 ? $"；{result.AccessDeniedFolders} 個資料夾沒有權限讀取（可在「系統設定 → 隱私權與安全性 → 完整磁碟取用權限」允許本程式）" : "");
        }
        catch (OperationCanceledException) { SizeStatus = "已停止分析"; }
        catch (Exception ex)
        {
            services.Log.Error("資料夾分析失敗", ex);
            SizeStatus = "分析失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task FindDuplicatesAsync()
    {
        if (!Directory.Exists(DuplicateRoot)) { DuplicateStatus = "找不到這個資料夾"; return; }
        IsBusy = true;
        _cts = new CancellationTokenSource();
        var progress = new Progress<DuplicateProgress>(p => DuplicateStatus = p.Total > 0 ? $"{p.Stage}：{p.Done:N0} / {p.Total:N0}" : $"{p.Stage}：{p.Done:N0}");
        try
        {
            string root = DuplicateRoot;
            long minSize = (long)services.Settings.DuplicateMinSizeMB * 1024 * 1024;
            var groups = await Task.Run(() => new DuplicateFinder(services.Settings).Find([root], minSize, progress, _cts.Token));
            Groups.Clear();
            foreach (var g in groups.OrderByDescending(g => g.WastedBytes))
                Groups.Add(new DuplicateGroupRow(g, g.Files.OrderByDescending(f => f.LastWriteUtc).Select(f => new DuplicateFileRow(f, root)).ToList()));
            DuplicateStatus = Groups.Count == 0
                ? "沒有找到重複檔。"
                : $"找到 {Groups.Count} 組，多佔 {MacSize.Format(groups.Sum(g => g.WastedBytes))}。勾選要移到垃圾桶的檔案（每組至少要留一個）。";
        }
        catch (OperationCanceledException) { DuplicateStatus = "已停止搜尋"; }
        catch (Exception ex)
        {
            services.Log.Error("重複檔搜尋失敗", ex);
            DuplicateStatus = "搜尋失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    /// <summary>每組保留最新修改的一個，其他都勾選。</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private void SelectAllButNewest()
    {
        foreach (var group in Groups)
            for (int i = 0; i < group.Files.Count; i++) group.Files[i].IsSelected = i > 0;
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void AskRemove()
    {
        var chosen = Groups.SelectMany(g => g.Files).Where(f => f.IsSelected).ToList();
        if (chosen.Count == 0) { DuplicateStatus = "還沒有勾選檔案。"; return; }
        try { DuplicateRemoval.EnsureOneKept(Groups.Select(g => g.Group), chosen.Select(f => f.File.Path).ToHashSet()); }
        catch (InvalidOperationException) { DuplicateStatus = "每組至少要保留一個沒勾選的檔案。"; return; }
        ConfirmText = $"把勾選的 {chosen.Count} 個檔案（{MacSize.Format(chosen.Sum(f => f.File.Size))}）移到垃圾桶？在垃圾桶清空前都可以放回原處。";
        IsConfirming = true;
    }

    [RelayCommand]
    private void CancelRemove() => IsConfirming = false;

    [RelayCommand]
    private async Task RemoveAsync()
    {
        IsConfirming = false;
        IsBusy = true;
        try
        {
            var selected = Groups.SelectMany(g => g.Files).Where(f => f.IsSelected).Select(f => f.File.Path).ToHashSet();
            var groups = Groups.Select(g => g.Group).ToList();
            var result = await Task.Run(() => DuplicateRemoval.Recycle(groups, selected, services.Settings, services.Log));
            foreach (var group in Groups.ToList())
            {
                var left = group.Files.Where(f => File.Exists(f.File.Path)).ToList();
                Groups.Remove(group);
                if (left.Count > 1) Groups.Add(group with { Files = left });
            }
            DuplicateStatus = $"已移到垃圾桶 {result.Recycled} 個，空出 {MacSize.Format(result.FreedBytes)}"
                + (result.Failed.Count > 0 ? $"；{result.Failed.Count} 個沒有移動（已變更、在排除清單或沒有權限）。" : "。清空垃圾桶後才會真正釋放空間。");
        }
        catch (Exception ex)
        {
            services.Log.Error("移除重複檔失敗", ex);
            DuplicateStatus = "移除失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }
}
