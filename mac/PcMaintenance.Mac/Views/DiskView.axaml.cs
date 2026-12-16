using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PcMaintenance.Mac.ViewModels;

namespace PcMaintenance.Mac.Views;

public partial class DiskView : UserControl
{
    public DiskView() => InitializeComponent();

    private async Task<string?> PickFolderAsync(string title)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage) return null;
        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    private async void OnPickSizeRoot(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DiskViewModel vm && await PickFolderAsync("選擇要分析的資料夾") is { } path) vm.SizeRoot = path;
    }

    private async void OnPickDuplicateRoot(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DiskViewModel vm && await PickFolderAsync("選擇要找重複檔的資料夾") is { } path) vm.DuplicateRoot = path;
    }
}
