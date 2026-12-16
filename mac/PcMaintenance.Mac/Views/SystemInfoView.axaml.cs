using Avalonia.Controls;
using Avalonia.Interactivity;
using PcMaintenance.Mac.ViewModels;

namespace PcMaintenance.Mac.Views;

public partial class SystemInfoView : UserControl
{
    public SystemInfoView() => InitializeComponent();

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SystemInfoViewModel vm || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(vm.AllText());
        vm.Status = "已複製全部電腦資訊";
    }
}
