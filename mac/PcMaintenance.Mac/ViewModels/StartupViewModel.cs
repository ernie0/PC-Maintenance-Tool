using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Mac.Core.Startup;

namespace PcMaintenance.Mac.ViewModels;

/// <summary>開機與背景頁的一列：背景項目或登入時開啟的 App。</summary>
public sealed partial class StartupRow : ObservableObject
{
    public LaunchItem? Launch { get; init; }
    public LoginItem? Login { get; init; }
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public string When { get; init; } = "";
    public string? Risk { get; init; }
    public bool HasRisk => !string.IsNullOrEmpty(Risk);
    public bool IsRunning { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(ActionText))]
    private bool _enabled;

    [ObservableProperty] private bool _isBusy;

    public string StateText => Enabled ? (IsRunning ? "啟用中・執行中" : "啟用中") : "已停用";
    public string ActionText => Launch?.NeedsAdmin == true ? (Enabled ? "停用…" : "啟用…") : Enabled ? "停用" : "啟用";
}

public sealed partial class StartupViewModel(AppServices services) : PageViewModel
{
    public override string Title => "開機與背景";
    public override string Subtitle => "看看登入、開機時會自動執行哪些程式，用不到的可以停用（不刪任何檔案，隨時可以再啟用）";

    public ObservableCollection<StartupRow> LoginRows { get; } = [];
    public ObservableCollection<StartupRow> AgentRows { get; } = [];
    public ObservableCollection<StartupRow> DaemonRows { get; } = [];

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _loginStatus = "按「讀取」列出登入時會開啟的 App。第一次讀取時，macOS 會問要不要允許電腦維護工具控制「System Events」，請按「好」。";
    [ObservableProperty] private bool _loginLoaded;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RefreshCommand))] private bool _isBusy;

    private readonly LaunchItemControl _control = new(services.Commands, services.Journal, services.Log);
    private readonly LoginItems _login = new(services.Commands, services.Journal, services.Log);
    private bool _loaded;

    public override void OnNavigatedTo()
    {
        if (_loaded) return;
        _loaded = true;
        _ = RefreshAsync();
    }

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        Status = "正在讀取…";
        try
        {
            var state = await _control.ReadStateAsync();
            var items = await Task.Run(() => LaunchItemScanner.Scan(LaunchItemScanner.DefaultFolders(), state.UserDisabled, state.SystemDisabled, state.Running));
            AgentRows.Clear();
            DaemonRows.Clear();
            foreach (var item in items.OrderBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                var row = new StartupRow
                {
                    Launch = item,
                    Name = item.DisplayName,
                    Detail = item.DisplayName == item.Label ? item.ScopeName : $"{item.Label}・{item.ScopeName}",
                    When = item.When,
                    Risk = item.Risk,
                    IsRunning = item.IsRunning,
                    Enabled = item.Enabled,
                };
                (item.Scope == LaunchScope.SystemDaemon ? DaemonRows : AgentRows).Add(row);
            }
            if (LoginLoaded) await LoadLoginAsync();
            int risky = items.Count(i => i.Risk is not null);
            Status = $"背景項目 {AgentRows.Count} 個、系統服務 {DaemonRows.Count} 個，其中 {items.Count(i => i.Enabled)} 個啟用中"
                     + (risky > 0 ? $"；{risky} 個值得留意（黃色說明）。" : "。")
                     + (state.Warning is { } w ? $"（{w}）" : "");
        }
        catch (Exception ex)
        {
            services.Log.Error("讀取開機與背景項目失敗", ex);
            Status = "讀取失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task LoadLoginAsync()
    {
        LoginStatus = "正在讀取登入項目…（如果跳出詢問視窗，請按「好」）";
        var (items, error) = await _login.ReadAsync();
        if (error is not null) { LoginStatus = error; return; }
        var removed = LoginRows.Where(r => !r.Enabled && r.Login is { } l && items.All(i => i.Name != l.Name)).ToList();
        LoginRows.Clear();
        foreach (var item in items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
            LoginRows.Add(new StartupRow { Login = item, Name = item.Name, Detail = item.Path.Length > 0 ? item.Path : "（不知道位置）", When = item.Hidden ? "登入時開啟（隱藏視窗）" : "登入時開啟", Enabled = true });
        foreach (var row in removed) LoginRows.Add(row); // 這次移除的留著，方便加回
        LoginLoaded = true;
        LoginStatus = LoginRows.Count == 0 ? "沒有登入時會開啟的 App。" : $"登入時會開啟 {LoginRows.Count(r => r.Enabled)} 個 App。";
    }

    [RelayCommand]
    private Task OpenLoginSettingsAsync() => services.OpenSettingsAsync("com.apple.LoginItems-Settings.extension");

    [RelayCommand]
    private async Task ToggleAsync(StartupRow row)
    {
        if (row.IsBusy) return;
        row.IsBusy = true;
        bool enable = !row.Enabled;
        try
        {
            string? error;
            if (row.Login is { } login)
                error = enable ? await _login.AddAsync(login) : await _login.RemoveAsync(login);
            else
                error = await _control.SetEnabledAsync(row.Launch!, enable);

            if (error is not null) { Status = $"「{row.Name}」沒有改成功：{error}"; return; }
            row.Enabled = enable;
            Status = row.Login is not null
                ? $"「{row.Name}」{(enable ? "已加回，下次登入時會開啟" : "下次登入時不會再自動開啟")}（App 本身沒有動）。"
                : $"已{(enable ? "啟用" : "停用")}「{row.Name}」，{(row.Launch!.Scope == LaunchScope.SystemDaemon ? "下次開機" : "下次登入")}後生效。沒有刪除任何檔案，隨時可以改回來。";
        }
        catch (Exception ex)
        {
            services.Log.Error($"變更開機項目失敗：{row.Name}", ex);
            Status = $"「{row.Name}」沒有改成功：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { row.IsBusy = false; }
    }
}
