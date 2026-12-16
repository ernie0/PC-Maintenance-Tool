using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.Core.Common;
using PcMaintenance.Mac.Core.Performance;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.ViewModels;

public sealed partial class TaskManagerViewModel : ProcessPage
{
    public const double GraphWidth = 380, GraphHeight = 80;
    private const int HistoryLength = 60;

    public TaskManagerViewModel(AppServices services) : base(services, TimeSpan.FromSeconds(2))
    {
        _cpu = new CpuSampler(services.CpuTicks);
    }

    public override string Title => "工作管理員";
    public override string Subtitle => "看哪些 App 正在用 CPU 與記憶體，卡住的程式可以在這裡結束";

    public ObservableCollection<ProcRow> Rows { get; } = [];
    public IReadOnlyList<string> SortOptions { get; } = ["依 CPU", "依記憶體", "依名稱"];
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _onlyMine = true;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(AskEndSelectedCommand))] private ProcRow? _selected;

    // ---- 效能 ----
    private readonly CpuSampler _cpu;
    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _memHistory = new();
    [ObservableProperty] private string _cpuText = "—";
    [ObservableProperty] private string _cpuDetail = $"{Environment.ProcessorCount} 核心";
    [ObservableProperty] private IList<Point> _cpuPoints = [];
    [ObservableProperty] private string _memoryText = "—";
    [ObservableProperty] private string _memoryDetail = "";
    [ObservableProperty] private IList<Point> _memoryPoints = [];
    [ObservableProperty] private string _diskText = "—";
    [ObservableProperty] private string _diskDetail = "";
    [ObservableProperty] private double _diskPercent;
    [ObservableProperty] private string _uptimeText = "—";
    [ObservableProperty] private string _uptimeDetail = "";

    private IReadOnlyList<Core.Processes.ProcGroup> _groups = [];

    partial void OnSortIndexChanged(int value) => Apply();
    partial void OnSearchChanged(string value) => Apply();
    partial void OnOnlyMineChanged(bool value) => Apply();

    protected override async Task RefreshAsync()
    {
        _groups = await ReadGroupsAsync();
        Apply();

        if (_cpu.Sample() is { } cpu)
        {
            CpuText = cpu.ToString("0", CultureInfo.InvariantCulture) + "%";
            CpuPoints = Push(_cpuHistory, cpu);
        }
        if (await MacMemory.ReadAsync(Services.Commands) is { } m)
        {
            MemoryText = $"{ByteSize.Format(m.Used)} / {ByteSize.Format(m.Total)}";
            MemoryDetail = $"記憶體壓力：{m.PressureText}" + (m.SwapUsed > 0 ? $"・置換 {ByteSize.Format(m.SwapUsed)}" : "");
            MemoryPoints = Push(_memHistory, m.UsedPercent);
            if (m.BootTime is { } boot)
            {
                var up = DateTimeOffset.Now - boot;
                UptimeText = up.TotalDays >= 1 ? $"{(int)up.TotalDays} 天 {up.Hours} 小時" : $"{up.Hours} 小時 {up.Minutes} 分";
                UptimeDetail = $"上次開機：{boot.ToLocalTime():yyyy/MM/dd HH:mm}" + (up.TotalDays >= 14 ? "。很久沒重新開機了，偶爾重開可以讓系統更新生效。" : "");
            }
        }
        try
        {
            var drive = new DriveInfo(OperatingSystem.IsMacOS() ? "/" : Path.GetPathRoot(MacPaths.Home)!);
            DiskText = $"可用 {MacSize.Format(drive.AvailableFreeSpace)}";
            DiskDetail = $"共 {MacSize.Format(drive.TotalSize)}";
            DiskPercent = drive.TotalSize > 0 ? (drive.TotalSize - drive.AvailableFreeSpace) * 100.0 / drive.TotalSize : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private void Apply()
    {
        IEnumerable<Core.Processes.ProcGroup> list = _groups.Where(g => (!OnlyMine || g.IsMine)
            && (Search.Length == 0 || g.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase)));
        list = SortIndex switch
        {
            1 => list.OrderByDescending(g => g.MemoryBytes),
            2 => list.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => list.OrderByDescending(g => g.Cpu).ThenByDescending(g => g.MemoryBytes),
        };
        var ordered = list.ToList();
        Sync(Rows, ordered);
        Status = $"{ordered.Count} 個 App 與程式（每 2 秒更新）" + (OnlyMine ? "，只顯示你自己的；系統程式勾掉「只看我的」才會列出。" : "。");
    }

    private static List<Point> Push(Queue<double> history, double value)
    {
        history.Enqueue(value);
        while (history.Count > HistoryLength) history.Dequeue();
        double step = GraphWidth / (HistoryLength - 1);
        int offset = HistoryLength - history.Count;
        return history.Select((v, i) => new Point((offset + i) * step, GraphHeight - Math.Clamp(v, 0, 100) / 100 * GraphHeight)).ToList();
    }

    private bool CanEndSelected() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanEndSelected))]
    private void AskEndSelected() => AskEndCommand.Execute(Selected);
}
