using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Core.Inventory;
using PcMaintenance.Mac.Core.Inventory;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.ViewModels;

public sealed record FleetRow(FleetComputer Computer)
{
    private static readonly IBrush Green = new SolidColorBrush(Color.FromRgb(0x1A, 0x7F, 0x37));
    private static readonly IBrush Amber = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));

    public string Name => Computer.Name;
    /// <summary>彙整時 Windows 版本會去掉「Windows」字樣（Windows 版的欄名就叫 Windows）；這頁 Mac 與 Windows 混在一起，補回來。</summary>
    public string System => Computer.Windows.Length == 0 || Computer.Windows.StartsWith("macOS", StringComparison.Ordinal) ? Computer.Windows : "Windows " + Computer.Windows;
    public string Exported => Computer.ExportedAt is { } t ? $"{t:yyyy/MM/dd HH:mm} 匯出" : "";
    public string Mark => Computer.NeedsAttention ? "！" : "✔";
    public IBrush MarkBrush => Computer.NeedsAttention ? Amber : Green;
    public string ConcernText => Computer.NeedsAttention ? string.Join("；", Computer.Concerns) : "沒有需要注意的地方";
}

/// <summary>
/// 多台電腦：把這台 Mac 的配備與軟體清單匯出到共用資料夾（和 Windows 版同一種檔案），
/// 也可以讀那個資料夾，看每台電腦（Windows 與 Mac）有哪些地方要注意。
/// </summary>
public sealed partial class FleetViewModel(AppServices services) : PageViewModel
{
    public override string Title => "多台電腦";
    public override string Subtitle => "把這台 Mac 的資料匯出到共用資料夾，和 Windows 電腦一起列表，看哪幾台需要處理";

    public ObservableCollection<FleetRow> Computers { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ExportCommand), nameof(LoadCommand))] private string _folder = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ExportCommand), nameof(LoadCommand))] private bool _isBusy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _autoExport;
    [ObservableProperty] private string _autoNotice = "";
    private bool _loading;

    /// <summary>公司設定指定了匯出資料夾時，這台會自動匯出到那裡，不能在這裡改。</summary>
    public bool IsCompanyFolder => services.Settings.InventoryFolder.Length > 0;
    public bool CanEditFolder => !IsCompanyFolder;
    public string AutoLabel => $"每 {Math.Max(1, services.Settings.InventoryIntervalDays)} 天自動匯出到這個資料夾（登入時與之後每 6 小時檢查一次）";

    public override void OnNavigatedTo()
    {
        _loading = true;
        var auto = MacAutoSettings.Load(MacPaths.AppData);
        if (IsCompanyFolder)
        {
            Folder = services.Settings.InventoryFolder;
            AutoExport = true;
            AutoNotice = "公司設定已指定匯出資料夾，這台會自動匯出。";
        }
        else if (Folder.Length == 0)
        {
            Folder = auto.ExportFolder;
            AutoExport = auto.ExportFolder.Length > 0;
        }
        _loading = false;
        if (Status.Length == 0)
            Status = "選一個共用資料夾（例如公司 NAS 上的資料夾）。每台電腦匯出到同一個資料夾，就能在這裡一起看。";
    }

    private bool HasFolder() => !IsBusy && Folder.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(HasFolder))]
    private async Task ExportAsync()
    {
        IsBusy = true;
        Status = "正在匯出（讀取電腦資訊約需 10～30 秒）…";
        try
        {
            var files = await MacExport.WriteAsync(Folder.Trim(), services.Commands, DateTime.Now);
            services.Log.Info($"匯出電腦資料：{string.Join("、", files)}");
            Status = "已匯出：" + string.Join("、", files.Select(Path.GetFileName));
            await LoadCoreAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        {
            services.Log.Error("匯出電腦資料失敗", ex);
            Status = "匯出失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(HasFolder))]
    private async Task LoadAsync()
    {
        IsBusy = true;
        try { await LoadCoreAsync(); }
        finally { IsBusy = false; }
    }

    private async Task LoadCoreAsync()
    {
        var load = await Task.Run(() => FleetSummary.Load(Folder.Trim(), DateTime.Now));
        Computers.Clear();
        foreach (var c in load.Computers.OrderByDescending(c => c.NeedsAttention).ThenBy(c => c.Name, StringComparer.CurrentCulture))
            Computers.Add(new FleetRow(c));
        Summary = load.Problem
                  ?? (load.Computers.Count == 0
                      ? "這個資料夾裡還沒有任何電腦的匯出檔。"
                      : $"{load.Computers.Count} 台電腦，{load.Computers.Count(c => c.NeedsAttention)} 台需要注意"
                        + (load.SoftwareComputers > 0 ? $"；{load.SoftwareComputers} 台有軟體清單，共 {load.SoftwareList.Count} 種軟體" : "") + "。");
    }

    partial void OnAutoExportChanged(bool value)
    {
        if (_loading || IsCompanyFolder) return;
        if (value && Folder.Trim().Length == 0)
        {
            AutoNotice = "請先選擇資料夾。";
            _loading = true;
            AutoExport = false;
            _loading = false;
            return;
        }
        _ = ApplyAutoAsync(value);
    }

    partial void OnFolderChanged(string value)
    {
        // 登入項目每次執行時才讀資料夾設定，所以這裡只要存檔，不用重建登入項目
        if (!_loading && AutoExport && !IsCompanyFolder && value.Trim().Length > 0)
            (MacAutoSettings.Load(MacPaths.AppData) with { ExportFolder = value.Trim() }).Save(MacPaths.AppData);
    }

    private async Task ApplyAutoAsync(bool on)
    {
        var settings = MacAutoSettings.Load(MacPaths.AppData) with { ExportFolder = on ? Folder.Trim() : "" };
        settings.Save(MacPaths.AppData);
        AutoNotice = await AutoAgent.SyncAsync(services, settings) ?? (on ? "已開啟自動匯出。" : "已關閉自動匯出。");
    }
}
