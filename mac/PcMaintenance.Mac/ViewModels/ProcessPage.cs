using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Core.Common;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.Processes;

namespace PcMaintenance.Mac.ViewModels;

/// <summary>一個 App（或背景程式）的程序合計；每次更新只改數字，不重建整列（捲動位置與選取才不會跳）。</summary>
public sealed partial class ProcRow(string key) : ObservableObject
{
    public string Key { get; } = key;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(KindText), nameof(CanEnd))] private ProcGroup? _group;

    public string Name => Group?.Name ?? "";
    public string KindText => Group is null ? "" : Group.IsSelf ? "這個工具" : Group.IsProtected || !Group.IsMine ? "系統" : Group.IsApp ? "App" : "背景程式";
    public string CountText => Group is { Processes.Count: > 1 } g ? $"{g.Processes.Count} 個程序" : "";
    public string CpuText => (Group?.Cpu ?? 0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    public string MemoryText => ByteSize.Format(Group?.MemoryBytes ?? 0);
    public bool CanEnd => Group?.CanEnd == true;

    public void Update(ProcGroup group)
    {
        Group = group;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CpuText));
        OnPropertyChanged(nameof(MemoryText));
    }
}

/// <summary>工作管理員與記憶體頁共用：定時更新程序清單，結束程式前先確認。</summary>
public abstract partial class ProcessPage : PageViewModel
{
    protected ProcessPage(AppServices services, TimeSpan interval)
    {
        Services = services;
        _timer = new DispatcherTimer { Interval = interval };
        _timer.Tick += async (_, _) => await TickAsync();
    }

    protected AppServices Services { get; }
    private readonly DispatcherTimer _timer;
    private bool _ticking;

    [ObservableProperty] private string _status = "";
    /// <summary>上一個動作的結果（不會被定時更新蓋掉）。</summary>
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private bool _isConfirmingEnd;
    [ObservableProperty] private string _endTitle = "";
    [ObservableProperty] private string _endText = "";
    private ProcRow? _pendingEnd;

    public override void OnNavigatedTo()
    {
        _ = TickAsync();
        _timer.Start();
    }

    public override void OnNavigatedFrom() => _timer.Stop();

    private async Task TickAsync()
    {
        if (_ticking) return;
        _ticking = true;
        try { await RefreshAsync(); }
        catch (Exception ex)
        {
            Services.Log.Error($"{Title}更新失敗", ex);
            Status = "讀取失敗：" + UserMessage.For(ex);
        }
        finally { _ticking = false; }
    }

    protected abstract Task RefreshAsync();

    protected async Task<IReadOnlyList<ProcGroup>> ReadGroupsAsync()
    {
        var procs = await MacProcesses.ReadAsync(Services.Commands);
        return MacProcesses.Group(procs, MacNative.CurrentUserId, Environment.ProcessId);
    }

    /// <summary>把清單改成 <paramref name="ordered"/> 的內容與順序：既有的列只更新數字、移動位置。</summary>
    protected static void Sync(ObservableCollection<ProcRow> rows, IReadOnlyList<ProcGroup> ordered)
    {
        var wanted = ordered.Select(g => g.Key).ToHashSet();
        for (int i = rows.Count - 1; i >= 0; i--)
            if (!wanted.Contains(rows[i].Key)) rows.RemoveAt(i);
        var byKey = rows.ToDictionary(r => r.Key);
        for (int i = 0; i < ordered.Count; i++)
        {
            var g = ordered[i];
            if (byKey.TryGetValue(g.Key, out var row))
            {
                row.Update(g);
                int at = rows.IndexOf(row);
                if (at != i) rows.Move(at, i);
            }
            else
            {
                var added = new ProcRow(g.Key);
                added.Update(g);
                rows.Insert(i, added);
            }
        }
    }

    [RelayCommand]
    private void AskEnd(ProcRow? row)
    {
        if (row?.Group is not { } g) return;
        if (!g.CanEnd) { Notice = $"「{g.Name}」：{MacProcesses.End(g, force: false)}"; return; }
        _pendingEnd = row;
        EndTitle = $"結束「{g.Name}」？";
        EndText = g.IsApp
            ? "會像按 ⌘Q 一樣請它結束，有沒存檔的文件時它會先問你。沒有反應的話再用「強制結束」（沒存的資料會不見）。"
            : "會請這個程式結束。沒有反應的話再用「強制結束」。";
        IsConfirmingEnd = true;
    }

    [RelayCommand]
    private void CancelEnd() => IsConfirmingEnd = false;

    [RelayCommand]
    private Task EndAsync() => DoEndAsync(force: false);

    [RelayCommand]
    private Task ForceEndAsync() => DoEndAsync(force: true);

    private async Task DoEndAsync(bool force)
    {
        IsConfirmingEnd = false;
        if (_pendingEnd?.Group is not { } g) return;
        var error = MacProcesses.End(g, force);
        Services.Log.Info($"{(force ? "強制結束" : "結束")}「{g.Name}」（PID {g.Main.Pid}）：{error ?? "已送出"}");
        Notice = error is null ? $"已{(force ? "強制結束" : "請它結束")}「{g.Name}」。" : $"「{g.Name}」：{error}";
        await Task.Delay(800);
        await TickAsync();
    }
}
