using System.IO;
using System.Windows;
using System.Windows.Controls;
using PcMaintenance.Remote.Agent.Session;

namespace PcMaintenance.Remote.AgentApp;

/// <summary>
/// 無人值守連線設定：開關、固定密碼、電腦類型、開放配對與已配對清單。
/// 變更會立即寫入整台電腦共用的設定檔（ProgramData），通常需要系統管理員；寫不進去會顯示提示。
/// </summary>
public partial class UnattendedWindow : Window
{
    private readonly UnattendedStore _store;
    private bool _loading;

    public UnattendedWindow(UnattendedStore store)
    {
        InitializeComponent();
        _store = store;
        Reload();
    }

    private void Reload()
    {
        _loading = true;
        try
        {
            UnattendedConfig config = _store.Current;
            EnableCheck.IsChecked = config.Enabled;
            PasswordState.Text = string.IsNullOrEmpty(config.PasswordHash) ? "尚未設定密碼" : "已設定密碼";
            KindUnmanned.IsChecked = config.ComputerKind == ComputerKind.Unmanned;
            KindEmployee.IsChecked = config.ComputerKind == ComputerKind.Employee;
            AllowPairingCheck.IsChecked = config.AllowNewPairing;

            PairedList.Items.Clear();
            foreach (var p in config.Paired)
            {
                string last = p.LastSeen == default ? "還沒連過" : $"最後連線 {p.LastSeen.ToLocalTime():yyyy/MM/dd HH:mm}";
                PairedList.Items.Add(new ListBoxItem
                {
                    Content = $"{p.Label}　（{last}）",
                    Tag = p.Fingerprint,
                });
            }

            RecentList.Items.Clear();
            foreach (var entry in _store.RecentConnections(20))
            {
                string who = string.IsNullOrWhiteSpace(entry.Label) ? "（未知的電腦）" : entry.Label;
                RecentList.Items.Add($"{entry.Utc.ToLocalTime():yyyy/MM/dd HH:mm}　{who}　{ResultText(entry)}");
            }
            if (RecentList.Items.Count == 0)
                RecentList.Items.Add("（還沒有無人值守連線紀錄）");
        }
        finally { _loading = false; }
    }

    /// <summary>把判定結果轉成給人看的中文（和 <see cref="UnattendedResult"/> 名稱對應）。</summary>
    private static string ResultText(UnattendedAuditEntry entry) => entry.Result switch
    {
        nameof(UnattendedResult.Accepted) => entry.NewlyPaired ? "已連入（首次配對）" : "已連入",
        nameof(UnattendedResult.WrongPassword) => "密碼錯誤，已拒絕",
        nameof(UnattendedResult.NotPaired) => "未配對，已拒絕",
        nameof(UnattendedResult.SignatureInvalid) => "身分驗證失敗，已拒絕",
        _ => entry.Result,
    };

    /// <summary>執行一個會寫檔的設定變更；寫不進去（多半是沒有系統管理員）時顯示提示並復原畫面。</summary>
    private void Apply(Action change)
    {
        if (_loading) return;
        try
        {
            ErrorText.Visibility = Visibility.Collapsed;
            change();
            Reload();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            ShowError("無法儲存設定。變更無人值守設定需要系統管理員，請用系統管理員身分開啟被控端後再試一次。");
            Reload();
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnEnableChanged(object sender, RoutedEventArgs e) => Apply(() => _store.SetEnabled(EnableCheck.IsChecked == true));

    private void OnKindChanged(object sender, RoutedEventArgs e) =>
        Apply(() => _store.SetComputerKind(KindUnmanned.IsChecked == true ? ComputerKind.Unmanned : ComputerKind.Employee));

    private void OnAllowPairingChanged(object sender, RoutedEventArgs e) =>
        Apply(() => _store.SetAllowNewPairing(AllowPairingCheck.IsChecked == true));

    private void OnSetPasswordClick(object sender, RoutedEventArgs e)
    {
        string password = PasswordBox.Password;
        if (string.IsNullOrWhiteSpace(password)) { ShowError("請先輸入要設定的密碼。"); return; }
        if (password.Length < 6) { ShowError("密碼太短，請至少 6 個字。"); return; }
        Apply(() => _store.SetPassword(password));
        PasswordBox.Clear();
    }

    private void OnClearPasswordClick(object sender, RoutedEventArgs e)
    {
        Apply(() => _store.SetPassword(null));
        PasswordBox.Clear();
    }

    private void OnRemovePairedClick(object sender, RoutedEventArgs e)
    {
        if (PairedList.SelectedItem is ListBoxItem { Tag: string fingerprint })
            Apply(() => _store.RemovePaired(fingerprint));
        else
            ShowError("請先在清單中點選一台要移除的電腦。");
    }

    private void OnClearPairedClick(object sender, RoutedEventArgs e) => Apply(_store.ClearPaired);

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
