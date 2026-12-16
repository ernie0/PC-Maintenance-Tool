using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PcMaintenance.Mac.ViewModels;

public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }
    public abstract string Subtitle { get; }
    public virtual void OnNavigatedTo() { }
    public virtual void OnNavigatedFrom() { }
}

/// <summary>側邊欄的一頁：名稱、圖示（線條，24×24 座標）、代表色。代表色與 Windows 版相同。</summary>
public sealed record NavItem(string Title, string Icon, Color Tint, PageViewModel Page)
{
    public IBrush TintBrush { get; } = new SolidColorBrush(Tint);
}

public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(AppServices services)
    {
        Services = services;
        Pages =
        [
            new NavItem("垃圾檔清理", Icons.Broom, Color.FromRgb(0x05, 0x96, 0x69), new JunkViewModel(services)),
            new NavItem("開機與背景", Icons.Power, Color.FromRgb(0xB4, 0x53, 0x09), new StartupViewModel(services)),
            new NavItem("工作管理員", Icons.Pulse, Color.FromRgb(0x03, 0x69, 0xA1), new TaskManagerViewModel(services)),
            new NavItem("軟體解除安裝", Icons.Package, Color.FromRgb(0x7C, 0x3A, 0xED), new UninstallViewModel(services)),
            new NavItem("磁碟分析", Icons.Pie, Color.FromRgb(0x08, 0x91, 0xB2), new DiskViewModel(services)),
            new NavItem("記憶體", Icons.Chip, Color.FromRgb(0xDB, 0x27, 0x77), new MemoryViewModel(services)),
            new NavItem("電腦資訊", Icons.Laptop, Color.FromRgb(0x4F, 0x46, 0xE5), new SystemInfoViewModel(services)),
        ];
        _selectedPage = Pages[0];
        _selectedPage.Page.OnNavigatedTo();
    }

    public AppServices Services { get; }
    public IReadOnlyList<NavItem> Pages { get; }
    public string VersionText => "Mac 版 " + (typeof(MainViewModel).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "");
    public bool IsPreview => AppServices.IsPreview;
    public string? SettingsWarning => Services.SettingsWarning;

    [ObservableProperty] private NavItem _selectedPage;

    partial void OnSelectedPageChanged(NavItem? oldValue, NavItem newValue)
    {
        oldValue?.Page.OnNavigatedFrom();
        newValue.Page.OnNavigatedTo();
    }
}

/// <summary>側邊欄圖示：簡單的線條圖（24×24），不依賴 Windows 的圖示字型。</summary>
public static class Icons
{
    public const string Broom = "M14 3 L9.5 10.5 M6 11 h8 l1.5 3 c0 3 -1 6 -2.5 7 h-6 c-1.5 -1 -2.5 -4 -2.5 -7 z M8.5 15 v4 M11.5 15 v4";
    public const string Pie = "M11 4 a8 8 0 1 0 8 8 h-8 z M14 2 a8 8 0 0 1 7 7 h-7 z";
    public const string Power = "M12 3 v8 M7 6.5 a7.5 7.5 0 1 0 10 0";
    public const string Pulse = "M3 12 h4 l2.5 -6 l5 12 l2.5 -6 h4";
    public const string Package = "M12 3 l8 4 v10 l-8 4 l-8 -4 v-10 z M4 7 l8 4 l8 -4 M12 11 v10";
    public const string Chip = "M6 7 h12 v10 h-12 z M9 4 v3 M12 4 v3 M15 4 v3 M9 17 v3 M12 17 v3 M15 17 v3 M9.5 10 h5 v4 h-5 z";
    public const string Laptop = "M5 5 h14 a1 1 0 0 1 1 1 v9 h-16 v-9 a1 1 0 0 1 1 -1 z M2 18 h20 M10 18 v-1 h4 v1";
}
