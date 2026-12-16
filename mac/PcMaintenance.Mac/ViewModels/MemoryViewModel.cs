using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using PcMaintenance.Core.Common;
using PcMaintenance.Mac.Core.Performance;

namespace PcMaintenance.Mac.ViewModels;

public sealed record MemoryPart(string Name, string Value, string Note, IBrush Color);

public sealed partial class MemoryViewModel(AppServices services) : ProcessPage(services, TimeSpan.FromSeconds(4))
{
    public override string Title => "記憶體";
    public override string Subtitle => "記憶體夠不夠用、被誰用掉了；macOS 會自己管理快取，不需要「釋放記憶體」";

    public ObservableCollection<ProcRow> TopRows { get; } = [];
    public ObservableCollection<MemoryPart> Parts { get; } = [];

    [ObservableProperty] private string _usedText = "—";
    [ObservableProperty] private string _totalText = "";
    [ObservableProperty] private double _usedPercent;
    [ObservableProperty] private string _pressureText = "—";
    [ObservableProperty] private IBrush _pressureBrush = Brushes.Gray;
    [ObservableProperty] private string _advice = "";

    private static readonly IBrush Green = new SolidColorBrush(Color.FromRgb(0x1A, 0x7F, 0x37));
    private static readonly IBrush Amber = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
    private static readonly IBrush Red = new SolidColorBrush(Color.FromRgb(0xB4, 0x23, 0x18));
    private static readonly IBrush AppColor = new SolidColorBrush(Color.FromRgb(0xDB, 0x27, 0x77));
    private static readonly IBrush WiredColor = new SolidColorBrush(Color.FromRgb(0x7C, 0x3A, 0xED));
    private static readonly IBrush CompressedColor = new SolidColorBrush(Color.FromRgb(0x08, 0x91, 0xB2));
    private static readonly IBrush CachedColor = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly IBrush SwapColor = new SolidColorBrush(Color.FromRgb(0x78, 0x71, 0x6C));

    protected override async Task RefreshAsync()
    {
        var groups = await ReadGroupsAsync();
        var top = groups.Where(g => g.IsMine).OrderByDescending(g => g.MemoryBytes).Take(10).ToList();
        Sync(TopRows, top);

        if (await MacMemory.ReadAsync(Services.Commands) is not { } m)
        {
            Status = "讀不到記憶體資訊。";
            return;
        }
        UsedText = ByteSize.Format(m.Used);
        TotalText = $"已使用，共 {ByteSize.Format(m.Total)}（{m.UsedPercent:0}%）";
        UsedPercent = m.UsedPercent;
        PressureText = m.PressureText;
        PressureBrush = m.Pressure switch { MemoryPressure.Critical => Red, MemoryPressure.Warning => Amber, MemoryPressure.Normal => Green, _ => Brushes.Gray };
        Advice = MacMemory.Advice(m, top.FirstOrDefault(g => g.IsApp)?.Name);

        MemoryPart[] parts =
        [
            new("App 記憶體", ByteSize.Format(m.App), "各個 App 正在用的", AppColor),
            new("已鎖定", ByteSize.Format(m.Wired), "系統核心用、不能移出的", WiredColor),
            new("已壓縮", ByteSize.Format(m.Compressed), "為了騰出空間壓縮起來的", CompressedColor),
            new("快取檔案", ByteSize.Format(m.Cached), "最近用過的檔案，有需要時會自動讓出", CachedColor),
            new("置換", m.SwapTotal > 0 ? $"{ByteSize.Format(m.SwapUsed)} / {ByteSize.Format(m.SwapTotal)}" : "沒有使用", "記憶體不夠時暫放到磁碟的；長期很多會變慢", SwapColor),
        ];
        if (Parts.Count != parts.Length) { Parts.Clear(); foreach (var p in parts) Parts.Add(p); }
        else for (int i = 0; i < parts.Length; i++) if (Parts[i] != parts[i]) Parts[i] = parts[i];
        Status = "每 4 秒更新。";
    }
}
