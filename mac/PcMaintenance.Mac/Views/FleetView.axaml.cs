using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PcMaintenance.Mac.ViewModels;

namespace PcMaintenance.Mac.Views;

public partial class FleetView : UserControl
{
    public FleetView() => InitializeComponent();

    private async void OnPickFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FleetViewModel vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "選擇共用資料夾", AllowMultiple = false });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) vm.Folder = path;
    }
}
