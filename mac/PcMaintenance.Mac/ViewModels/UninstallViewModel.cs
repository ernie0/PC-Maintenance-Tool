using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.Processes;
using PcMaintenance.Mac.Core.Uninstall;

namespace PcMaintenance.Mac.ViewModels;

public sealed partial class AppRow(MacApp app) : ObservableObject
{
    public MacApp App { get; } = app;
    public string Name => App.Name;
    public string Detail => string.Join("・", new[]
    {
        App.Version.Length > 0 ? $"版本 {App.Version}" : null,
        App.IsAppStore ? "App Store" : null,
        App.IsApple ? "macOS 內建" : null,
    }.OfType<string>());

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SizeText))] private long? _size;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LastUsedText))] private DateTime? _lastUsed;
    [ObservableProperty] private bool _lastUsedKnown;

    public string SizeText => Size is { } s ? MacSize.Format(s) : "計算中…";
    public string LastUsedText => LastUsed is { } t
        ? (DateTime.Now - t).TotalDays switch
        {
            < 1 => "今天",
            < 30 => $"{(int)(DateTime.Now - t).TotalDays} 天前",
            < 365 => $"{(int)((DateTime.Now - t).TotalDays / 30)} 個月前",
            _ => "一年以上沒用",
        }
        : LastUsedKnown ? "沒有紀錄" : "";
}

public sealed partial class LeftoverRow(MacLeftover leftover, string home) : ObservableObject
{
    public MacLeftover Leftover { get; } = leftover;
    public string ShownPath => Leftover.Path.StartsWith(home, StringComparison.Ordinal) ? "~" + Leftover.Path[home.TrimEnd('/', '\\').Length..].Replace('\\', '/') : Leftover.Path;
    public string Reason => Leftover.Reason;
    public string SizeText => MacSize.Format(Leftover.SizeBytes);
    [ObservableProperty] private bool _isSelected = leftover.DefaultSelected;
}

public sealed partial class UninstallViewModel(AppServices services) : PageViewModel
{
    public override string Title => "軟體解除安裝";
    public override string Subtitle => "把用不到的 App 連同它留下的快取、設定一起移到垃圾桶；需要時可以從垃圾桶放回";

    private readonly List<AppRow> _all = [];
    public ObservableCollection<AppRow> Apps { get; } = [];
    public ObservableCollection<LeftoverRow> Leftovers { get; } = [];
    public IReadOnlyList<string> SortOptions { get; } = ["依名稱", "依大小", "依最後使用"];

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(AskUninstallCommand), nameof(RevealCommand))] private AppRow? _selected;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(AskUninstallCommand), nameof(RemoveCommand))] private bool _isBusy;

    [ObservableProperty] private bool _isConfirming;
    [ObservableProperty] private string _confirmTitle = "";
    [ObservableProperty] private string _confirmText = "";
    [ObservableProperty] private string? _confirmWarning;
    [ObservableProperty] private bool _canConfirm;

    private bool _loaded;
    private CancellationTokenSource? _sizing;

    public override void OnNavigatedTo()
    {
        if (_loaded) return;
        _loaded = true;
        _ = RefreshAsync();
    }

    partial void OnSearchChanged(string value) => ApplyView();
    partial void OnSortIndexChanged(int value) => ApplyView();

    private void ApplyView()
    {
        var keep = Selected;
        IEnumerable<AppRow> rows = _all.Where(r => Search.Length == 0 || r.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase) || r.App.BundleId.Contains(Search, StringComparison.OrdinalIgnoreCase));
        rows = SortIndex switch
        {
            1 => rows.OrderByDescending(r => r.Size ?? -1),
            2 => rows.OrderBy(r => r.LastUsed ?? DateTime.MinValue),
            _ => rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        Apps.Clear();
        foreach (var r in rows) Apps.Add(r);
        Selected = keep is not null && Apps.Contains(keep) ? keep : null;
    }

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        _sizing?.Cancel();
        Status = "正在讀取 App…";
        try
        {
            var apps = await Task.Run(() => MacAppScanner.Scan(MacPaths.ApplicationFolders));
            _all.Clear();
            _all.AddRange(apps.Select(a => new AppRow(a)));
            ApplyView();
            Status = $"共 {apps.Count} 個 App（macOS 內建的 App 不能移除，所以不列出系統資料夾裡的）。";
            _sizing = new CancellationTokenSource();
            _ = MeasureAsync(_all.ToList(), _sizing.Token);
        }
        catch (Exception ex)
        {
            services.Log.Error("讀取 App 清單失敗", ex);
            Status = "讀取失敗：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    /// <summary>大小與最後使用時間在背景慢慢補上，不擋住畫面。</summary>
    private async Task MeasureAsync(IReadOnlyList<AppRow> rows, CancellationToken ct)
    {
        try
        {
            var used = await MacAppScanner.ReadLastUsedAsync(services.Commands, rows.Select(r => r.App).ToList());
            foreach (var r in rows)
            {
                r.LastUsedKnown = used.Count > 0;
                if (used.TryGetValue(r.App.Path, out var t)) r.LastUsed = t;
            }
            foreach (var r in rows)
            {
                ct.ThrowIfCancellationRequested();
                r.Size = await Task.Run(() => MacAppScanner.SizeOf(r.App.Path), ct);
            }
            if (SortIndex != 0) ApplyView();
            long total = rows.Sum(r => r.Size ?? 0);
            Status = $"共 {rows.Count} 個 App，佔 {MacSize.Format(total)}。選一個 App 後按「解除安裝…」。";
        }
        catch (OperationCanceledException) { }
    }

    private bool HasSelection() => Selected is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task RevealAsync() => Selected is { } row ? services.RevealInFinderAsync(row.App.Path) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task AskUninstallAsync()
    {
        if (Selected is not { } row) return;
        var app = row.App;
        Leftovers.Clear();
        ConfirmTitle = $"解除安裝「{app.Name}」";
        ConfirmWarning = null;
        CanConfirm = false;
        IsConfirming = true;
        ConfirmText = "正在找它留下的檔案…";

        if (app.IsApple)
        {
            ConfirmText = "這是 macOS 內建的 App，系統不允許移除。";
            return;
        }
        var running = await IsRunningAsync(app);
        var home = MacPaths.Home;
        var found = await Task.Run(() => MacLeftoverScanner.Scan(app, _all.Select(r => r.App).ToList(), home));
        foreach (var l in found) Leftovers.Add(new LeftoverRow(l, home));
        row.Size ??= await Task.Run(() => MacAppScanner.SizeOf(app.Path));

        ConfirmText = $"App 本身 {row.SizeText} 會移到垃圾桶。"
                      + (found.Count > 0 ? "下面是它留下的檔案，勾選的會一起移到垃圾桶。沒勾的可能有你的資料，確定用不到再勾。" : "沒有找到它留下的其他檔案。");
        if (running) ConfirmWarning = $"「{app.Name}」還開著，請先結束它（⌘Q）再按「重新檢查」。";
        else if (app.IsAppStore) ConfirmWarning = "這是從 App Store 安裝的，之後可以從 App Store 免費重新下載。";
        CanConfirm = !running;
    }

    [RelayCommand]
    private async Task RecheckAsync() => await AskUninstallAsync();

    [RelayCommand]
    private void CancelUninstall() => IsConfirming = false;

    private bool CanRemove() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        if (Selected is not { } row || !CanConfirm) return;
        IsBusy = true;
        try
        {
            if (await IsRunningAsync(row.App))
            {
                ConfirmWarning = $"「{row.App.Name}」還開著，請先結束它再移除。";
                CanConfirm = false;
                return;
            }
            var chosen = Leftovers.Where(l => l.IsSelected).Select(l => l.Leftover).ToList();
            var remover = new MacAppRemover(services.Journal, services.Log);
            var outcome = await Task.Run(() => remover.Remove(row.App, row.Size ?? 0, chosen, isRunning: false));
            IsConfirming = false;
            Status = outcome.Message + (outcome.AppRemoved ? $"（空出 {MacSize.Format(outcome.FreedBytes)}，清空垃圾桶後才會真的釋放）" : "");
            if (outcome.AppRemoved)
            {
                _all.Remove(row);
                Apps.Remove(row);
                Selected = null;
            }
        }
        catch (Exception ex)
        {
            services.Log.Error($"解除安裝失敗：{row.App.Path}", ex);
            IsConfirming = false;
            Status = "解除安裝中斷：" + PcMaintenance.Core.Common.UserMessage.For(ex);
        }
        finally { IsBusy = false; }
    }

    private async Task<bool> IsRunningAsync(MacApp app)
    {
        var procs = await MacProcesses.ReadAsync(services.Commands);
        var prefix = app.Path.Replace('\\', '/') + "/";
        return procs.Any(p => p.Path.StartsWith(prefix, StringComparison.Ordinal));
    }
}
