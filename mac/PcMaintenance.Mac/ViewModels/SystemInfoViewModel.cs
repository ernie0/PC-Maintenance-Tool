using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Mac.Core.SystemInfo;

namespace PcMaintenance.Mac.ViewModels;

public sealed partial class SystemInfoViewModel(AppServices services) : PageViewModel
{
    public override string Title => "電腦資訊";
    public override string Subtitle => "這台 Mac 的機型、系統版本、記憶體、磁碟、電池與網路";

    public ObservableCollection<InfoSection> Sections { get; } = [];
    [ObservableProperty] private string _status = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RefreshCommand))] private bool _isBusy;
    private bool _loaded;

    public override void OnNavigatedTo()
    {
        if (!_loaded) _ = RefreshAsync();
    }

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        Status = "正在讀取電腦資訊（約需 5～20 秒）…";
        try
        {
            var report = AppServices.IsPreview
                ? new SystemInfoReport(MacSystemInfo.Parse(DemoData.SystemProfilerJson()), null)
                : await MacSystemInfo.ReadAsync(services.Commands);
            Sections.Clear();
            foreach (var s in report.Sections) Sections.Add(s);
            _loaded = report.Sections.Count > 0;
            Status = report.Warning ?? $"讀取時間 {DateTime.Now:HH:mm}";
        }
        catch (Exception ex)
        {
            services.Log.Error("讀取電腦資訊失敗", ex);
            Status = "讀取電腦資訊失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    /// <summary>全部資訊的文字版，給「複製」用（例如貼給資訊人員）。</summary>
    public string AllText()
    {
        var sb = new StringBuilder();
        foreach (var section in Sections)
        {
            sb.AppendLine($"【{section.Title}】");
            foreach (var row in section.Rows) sb.AppendLine($"{row.Label}：{row.Value}");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }
}
