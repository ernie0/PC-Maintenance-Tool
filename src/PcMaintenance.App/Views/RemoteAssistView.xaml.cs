using System.Windows;
using System.Windows.Controls;
using PcMaintenance.App.ViewModels;

namespace PcMaintenance.App.Views;

/// <summary>
/// 遠端協助分頁：輸入代碼與密碼連線、顯示狀態。遠端畫面與滑鼠鍵盤操作在另一個視窗
/// （<see cref="RemoteScreenWindow"/>），由 <see cref="RemoteSessionWindows"/> 依連線狀態開關；
/// 這個分頁會隨切頁重建，所以不持有連線或視窗。
/// </summary>
public partial class RemoteAssistView : UserControl
{
    public RemoteAssistView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => { if (DataContext is RemoteAssistViewModel vm) RemoteSessionWindows.Track(vm); };
    }

    private void OnShowScreenClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is RemoteAssistViewModel vm) RemoteSessionWindows.Show(vm, fullScreen: false);
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is RemoteAssistViewModel vm) RemoteSessionWindows.Show(vm, fullScreen: true);
    }
}
