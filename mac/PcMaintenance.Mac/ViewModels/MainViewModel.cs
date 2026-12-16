using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PcMaintenance.Mac.ViewModels;

public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }
    public abstract string Subtitle { get; }
    public virtual void OnNavigatedTo() { }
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
            new NavItem("磁碟分析", Icons.Pie, Color.FromRgb(0x08, 0x91, 0xB2), new DiskViewModel(services)),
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

    partial void OnSelectedPageChanged(NavItem value) => value.Page.OnNavigatedTo();
}

/// <summary>側邊欄圖示：簡單的線條圖（24×24），不依賴 Windows 的圖示字型。</summary>
public static class Icons
{
    public const string Broom = "M14 3 L9.5 10.5 M6 11 h8 l1.5 3 c0 3 -1 6 -2.5 7 h-6 c-1.5 -1 -2.5 -4 -2.5 -7 z M8.5 15 v4 M11.5 15 v4";
    public const string Pie = "M11 4 a8 8 0 1 0 8 8 h-8 z M14 2 a8 8 0 0 1 7 7 h-7 z";
    public const string Laptop = "M5 5 h14 a1 1 0 0 1 1 1 v9 h-16 v-9 a1 1 0 0 1 1 -1 z M2 18 h20 M10 18 v-1 h4 v1";
}
