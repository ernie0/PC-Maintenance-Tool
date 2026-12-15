using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Crypto;

namespace PcMaintenance.Remote.AgentApp;

/// <summary>
/// 無人值守連線設定：開關、固定密碼、電腦類型、限時開放配對、等待核准的配對要求、已配對清單與連線紀錄。
/// <para>
/// 設定有兩種管理方式：登入的帳號自己管（不必提權，可以直接改），或由系統管理員鎖定
/// （要以系統管理員身分開啟這個視窗才改得動，一般權限只能查看）。視窗依 <see cref="UnattendedStore.Access"/>
/// 決定哪些欄位可用，並提供「以系統管理員身分開啟設定」另開一個提權的設定視窗。
/// </para>
/// </summary>
public partial class UnattendedWindow : Window
{
    /// <summary>只開設定視窗、不啟動連線服務時帶的啟動參數（以系統管理員身分另開時用）。</summary>
    public const string StandaloneArgument = "--unattended-settings";

    private const int RecentShown = 20;
    private const int RecentScan = 4000;      // 找「上次連線」時往回看的筆數（實際以紀錄檔尾那一段為限）
    private const int ErrorCancelled = 1223;  // 在提權確認視窗按了「否」

    private readonly UnattendedStore _store;
    private readonly DispatcherTimer _refresh;
    private bool _loading;
    private string _shown = "";
    private Rect _workArea = SystemParameters.WorkArea;

    /// <param name="standalone">不是從被控端主視窗開的對話框，而是單獨開的設定視窗。</param>
    public UnattendedWindow(UnattendedStore store, bool standalone = false)
    {
        InitializeComponent();
        _store = store;
        if (standalone) WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (store.IsElevated) Title += "（系統管理員）";

        // 以系統管理員身分開啟時順手維護已鎖定的資料夾（整理過大的紀錄檔）。
        _store.MaintainIfAdministrator();
        Reload();

        // 別的視窗（例如系統管理員那一個）改了設定、有新的配對要求、開放配對時間到，都靠定時重讀來更新畫面。
        _refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refresh.Tick += (_, _) => Reload(onlyIfChanged: true);
        Loaded += (_, _) =>
        {
            _refresh.Start();
            KeepOnScreen();
        };
        SizeChanged += (_, _) => KeepOnScreen();
        Closed += (_, _) => _refresh.Stop();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 內容比螢幕高時（例如縮放 150% 的筆電）改成捲動，視窗不超出螢幕。
        _workArea = ScreenArea.WorkAreaOf(Owner ?? this);
        MaxHeight = _workArea.Height;
        MaxWidth = _workArea.Width;
    }

    /// <summary>視窗高度會隨內容改變（例如出現等待核准的要求）：變高後把它留在螢幕內。</summary>
    private void KeepOnScreen()
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        if (Top + ActualHeight > _workArea.Bottom) Top = Math.Max(_workArea.Top, _workArea.Bottom - ActualHeight);
        if (Top < _workArea.Top) Top = _workArea.Top;
        if (Left + ActualWidth > _workArea.Right) Left = Math.Max(_workArea.Left, _workArea.Right - ActualWidth);
        if (Left < _workArea.Left) Left = _workArea.Left;
    }

    /// <summary>清單裡的一列：主要文字（太長會省略）、識別碼、右側補充；<see cref="Full"/> 是完整內容（提示與輔助工具用）。</summary>
    private sealed record Row(string Key, string Main, string Id, string Trailing, string Extra = "")
    {
        public string Full => string.Join("　",
            new[] { Main, Id.Length > 0 ? "識別碼 " + Id : "", Trailing, Extra }.Where(part => part.Length > 0));
    }

    private void Reload(bool onlyIfChanged = false)
    {
        UnattendedConfig config = _store.Current;
        UnattendedAccess access = _store.Access;
        bool locked = _store.Locked;
        bool rejected = _store.ExistingConfigRejected;
        bool elevated = _store.IsElevated;
        bool lockSupported = _store.LockSupported;
        bool recordFull = _store.RecordFull;
        bool editable = access == UnattendedAccess.Editable;
        bool hasPassword = !string.IsNullOrEmpty(config.PasswordHash);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool pairingOpen = config.IsPairingOpen(now);

        IReadOnlyList<UnattendedAuditEntry> recent = _store.RecentConnections(RecentScan);
        List<Row> paired = [.. config.Paired.Select(p => PairedRow(p, recent))];
        List<Row> pending = [.. _store.PendingPairings().Select(PendingRow)];
        List<Row> history = [.. recent.Take(RecentShown).Select(RecentRow)];

        string pairingState;
        if (pairingOpen)
        {
            DateTimeOffset until = config.PairingOpenUntil!.Value;
            int minutes = Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes));
            pairingState = $"開放配對中（到 {until.ToLocalTime():HH:mm}，剩 {minutes} 分鐘）";
        }
        else if (!config.Ready)
        {
            pairingState = "要先開啟無人值守並設定固定密碼，才能開放配對。";
        }
        else
        {
            pairingState = "目前不接受新的電腦配對。";
        }

        // 畫面上的內容沒變就不重畫（重畫會清掉清單的選取）。
        string signature = string.Join('\u001f',
            new object[] { access, locked, rejected, elevated, lockSupported, recordFull, config.Enabled, hasPassword, config.ComputerKind, pairingState }
                .Select(value => value.ToString())
                .Concat(paired.Select(r => "p" + r.Key + r.Full))
                .Concat(pending.Select(r => "q" + r.Key + r.Full))
                .Concat(history.Select(r => "h" + r.Full)));
        if (onlyIfChanged && signature == _shown) return;
        _shown = signature;

        _loading = true;
        try
        {
            ShowAccess(access, locked, rejected, elevated, lockSupported);

            EnableCheck.IsChecked = config.Enabled;
            EnableCheck.IsEnabled = editable;
            EnableState.Text = !config.Enabled ? "未開啟：只有現場的人按「允許」才能連入。"
                : !hasPassword ? "已勾選，但還沒設定固定密碼，所以尚未生效。"
                : "已開啟：已配對的電腦可以用固定密碼直接連入。";

            PasswordState.Text = hasPassword ? "已設定密碼" : "尚未設定密碼";
            PasswordBox.IsEnabled = editable;
            SetPasswordButton.IsEnabled = editable;
            ClearPasswordButton.IsEnabled = editable && hasPassword;

            KindUnmanned.IsChecked = config.ComputerKind == ComputerKind.Unmanned;
            KindEmployee.IsChecked = config.ComputerKind == ComputerKind.Employee;
            KindUnmanned.IsEnabled = editable;
            KindEmployee.IsEnabled = editable;

            PairingState.Text = pairingState;
            PairingButton.Content = pairingOpen ? "立即關閉配對" : $"開放配對 {(int)UnattendedStore.PairingWindow.TotalMinutes} 分鐘";
            PairingButton.IsEnabled = editable && (config.Ready || pairingOpen);
            PairingHelp.Text = locked
                ? "開放期間，用正確固定密碼連過來的新電腦會出現在「等待核准的配對要求」，由系統管理員核准後才能連入。時間到會自動關閉。"
                : "開放期間，第一次用正確固定密碼連過來的電腦會直接加入已配對清單。時間到會自動關閉；沒開放時，沒配對過的電腦連不進來。";

            Fill(PendingList, pending, emptyText: null);
            PendingPanel.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            PendingActions.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
            PendingHint.Visibility = editable ? Visibility.Collapsed : Visibility.Visible;
            PendingHint.Text = access == UnattendedAccess.TakeoverRequired ? "先按上面的「鎖定設定」，才能核准或忽略。"
                : lockSupported && !elevated ? "要核准或忽略，請以系統管理員身分開啟設定。"
                : "要核准或忽略，請由系統管理員處理。";

            Fill(PairedList, paired, "（還沒有配對過的電腦）");
            RemovePairedButton.IsEnabled = editable && paired.Count > 0;
            ClearPairedButton.IsEnabled = editable && paired.Count > 0;

            Fill(RecentList, history, "（還沒有無人值守連線紀錄）");
            RecordFullText.Visibility = recordFull ? Visibility.Visible : Visibility.Collapsed;

            // 自己就能改、但還沒鎖定：說明可以交給系統管理員鎖定。
            LockHintCard.Visibility = editable && !elevated && lockSupported ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _loading = false; }
    }

    private enum Tone { Warning, Good, Neutral }

    /// <summary>上方的說明：這份設定目前由誰管、這個視窗能不能改、要怎麼才能改。</summary>
    private void ShowAccess(UnattendedAccess access, bool locked, bool rejected, bool elevated, bool lockSupported)
    {
        bool canElevate = lockSupported && !elevated;
        switch (access)
        {
            case UnattendedAccess.ReadOnly:
                ShowBanner(Tone.Warning, "設定已鎖定，只有系統管理員能更改",
                    "已配對的電腦照常可以連入。要更改設定，或核准新的電腦配對，"
                    + (canElevate ? "請按下面的按鈕，以系統管理員身分開啟設定。" : "請由系統管理員處理。"),
                    elevate: canElevate);
                break;

            case UnattendedAccess.Untrusted:
                ShowBanner(Tone.Warning, "這份設定沒有被採用，無人值守連線目前是關閉的",
                    "設定檔不是由系統管理員或目前登入的帳號建立的（或是別的帳號也改得動），為了安全沒有採用。"
                    + (canElevate ? "請按下面的按鈕，由系統管理員重新設定並鎖定。" : "請由系統管理員刪除這個設定檔後重新設定。"),
                    elevate: canElevate);
                break;

            case UnattendedAccess.TakeoverRequired:
                ShowBanner(Tone.Warning, "先鎖定設定，才能在這裡更改",
                    rejected
                        ? "既有的設定檔不是系統管理員或這個帳號建立的，沒有被採用。按「鎖定設定」會整份重新開始（已配對清單不沿用），之後只有系統管理員能更改。"
                        : "目前的設定是用一般權限建立的。按「鎖定設定」後只有系統管理員能更改；開關、電腦類型與已配對清單會沿用，固定密碼要重新設定一次。",
                    takeover: true);
                break;

            default:
                if (elevated && lockSupported && locked)
                    ShowBanner(Tone.Good, "設定已鎖定，由系統管理員管理",
                        "你現在是以系統管理員身分開啟，可以直接更改。一般權限只能查看；新的電腦要配對時，在右邊核准。");
                else if (elevated && lockSupported)
                    ShowBanner(Tone.Neutral, "以系統管理員身分設定",
                        "在這裡儲存後，設定會自動鎖定：之後只有系統管理員能更改，一般權限只能查看。");
                else
                    AccessBanner.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void ShowBanner(Tone tone, string title, string text, bool elevate = false, bool takeover = false)
    {
        (string background, string border, string titleBrush, string textBrush) = tone switch
        {
            Tone.Good => ("SuccessSoftBrush", "SuccessSoftBrush", "SuccessBrush", "TextBrush"),
            Tone.Neutral => ("SurfaceBrush", "LineBrush", "TextBrush", "SubtleTextBrush"),
            _ => ("WarningSoftBrush", "WarningLineBrush", "WarningTextBrush", "WarningTextBrush"),
        };
        AccessBanner.Background = (Brush)FindResource(background);
        AccessBanner.BorderBrush = (Brush)FindResource(border);
        AccessTitle.Foreground = (Brush)FindResource(titleBrush);
        AccessText.Foreground = (Brush)FindResource(textBrush);
        AccessTitle.Text = title;
        AccessText.Text = text;
        ElevateButton.Visibility = elevate ? Visibility.Visible : Visibility.Collapsed;
        TakeoverPanel.Visibility = takeover ? Visibility.Visible : Visibility.Collapsed;
        AccessBanner.Visibility = Visibility.Visible;
    }

    private static Row PairedRow(PairedController paired, IReadOnlyList<UnattendedAuditEntry> recent)
    {
        UnattendedAuditEntry? last = recent.FirstOrDefault(entry =>
            entry.Result == nameof(UnattendedResult.Accepted) &&
            string.Equals(entry.Fingerprint, paired.Fingerprint, StringComparison.OrdinalIgnoreCase));
        string lastText = last is null ? "近期沒有連線紀錄" : $"上次連線 {last.Utc.ToLocalTime():MM/dd HH:mm}";
        return new Row(paired.Fingerprint, paired.Label, SessionBinding.ShortId(paired.Fingerprint), lastText,
            $"配對於 {paired.PairedAt.ToLocalTime():yyyy/MM/dd HH:mm}");
    }

    private static Row PendingRow(PendingPairing pending) =>
        new(pending.Fingerprint, string.IsNullOrWhiteSpace(pending.Label) ? "（未命名的控制端）" : pending.Label,
            SessionBinding.ShortId(pending.Fingerprint), $"{pending.RequestedAt.ToLocalTime():MM/dd HH:mm} 要求");

    private static Row RecentRow(UnattendedAuditEntry entry)
    {
        string who = string.IsNullOrWhiteSpace(entry.Label) ? "（未知的電腦）" : entry.Label;
        string result = ResultText(entry);
        if (entry.Suppressed > 0) result += $"（另有 {entry.Suppressed} 筆未逐筆記錄）";
        string id = entry.Fingerprint.Length > 0 ? "識別碼 " + SessionBinding.ShortId(entry.Fingerprint) : "";
        return new Row("", $"{entry.Utc.ToLocalTime():yyyy/MM/dd HH:mm}　{who}", "", result, id);
    }

    /// <summary>把紀錄上的結果轉成給人看的中文（和 <see cref="UnattendedResult"/> 名稱對應）。</summary>
    private static string ResultText(UnattendedAuditEntry entry) => entry.Result switch
    {
        nameof(UnattendedResult.Accepted) => entry.NewlyPaired ? "已連入（首次配對）" : "已連入",
        nameof(UnattendedResult.WrongPassword) => "密碼錯誤，已拒絕",
        nameof(UnattendedResult.NotPaired) => "未配對，已拒絕",
        nameof(UnattendedResult.SignatureInvalid) => "身分驗證失敗，已拒絕",
        nameof(UnattendedResult.PairingRequested) => "要求配對，等待核准",
        UnattendedAudit.PairingDismissed => "配對要求未核准（已忽略）",
        _ => "其他紀錄",
    };

    /// <summary>重填清單並保留原本選取的那一列。</summary>
    private void Fill(ListBox list, IReadOnlyList<Row> rows, string? emptyText)
    {
        string? selected = (list.SelectedItem as ListBoxItem)?.Tag is Row { Key.Length: > 0 } current ? current.Key : null;
        list.Items.Clear();
        foreach (Row row in rows)
        {
            ListBoxItem item = CreateItem(row);
            list.Items.Add(item);
            if (selected is not null && row.Key == selected) list.SelectedItem = item;
        }
        if (rows.Count == 0 && emptyText is not null)
            list.Items.Add(new ListBoxItem { Content = emptyText, IsEnabled = false });
    }

    private ListBoxItem CreateItem(Row row)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock { Text = row.Main, TextTrimming = TextTrimming.CharacterEllipsis });
        if (row.Id.Length > 0)
        {
            var id = new TextBlock
            {
                Text = row.Id,
                FontFamily = (FontFamily)FindResource("DigitFont"),
                Margin = new Thickness(12, 0, 0, 0),
            };
            Grid.SetColumn(id, 1);
            grid.Children.Add(id);
        }
        if (row.Trailing.Length > 0)
        {
            var trailing = new TextBlock
            {
                Text = row.Trailing,
                Foreground = (Brush)FindResource("SubtleTextBrush"),
                Margin = new Thickness(12, 0, 0, 0),
            };
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }

        var item = new ListBoxItem { Content = grid, Tag = row, ToolTip = row.Full };
        AutomationProperties.SetName(item, row.Full);
        return item;
    }

    /// <summary>執行一個會存檔的變更；存不進去時顯示原因。不論成敗都重讀畫面。</summary>
    private bool Apply(Action change)
    {
        if (_loading) return false;
        bool done = false;
        MessageText.Visibility = Visibility.Collapsed;
        try
        {
            change();
            done = true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // 密碼太弱、配對要求已過期等：訊息本身就是給人看的。
            ShowError(ex.Message);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            ShowError(_store.Access switch
            {
                UnattendedAccess.ReadOnly => "設定已鎖定，只有系統管理員能更改。",
                UnattendedAccess.Untrusted => "這份設定沒有被採用，要由系統管理員重新設定後才能更改。",
                UnattendedAccess.TakeoverRequired => "請先按上面的「鎖定設定」，才能在這裡更改。",
                _ => "無法儲存設定，請再試一次。",
            });
        }
        Reload();
        return done;
    }

    private void ShowError(string message) => ShowMessage(message, "DangerBrush");

    private void ShowInfo(string message) => ShowMessage(message, "SuccessBrush");

    private void ShowMessage(string message, string brush)
    {
        MessageText.Text = message;
        MessageText.Foreground = (Brush)FindResource(brush);
        MessageText.Visibility = Visibility.Visible;
        // 有輔助工具在聽的時候（才會有 peer），通知它訊息變了。
        UIElementAutomationPeer.FromElement(MessageText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnEnableChanged(object sender, RoutedEventArgs e) => Apply(() => _store.SetEnabled(EnableCheck.IsChecked == true));

    private void OnKindChanged(object sender, RoutedEventArgs e) =>
        Apply(() => _store.SetComputerKind(ReferenceEquals(sender, KindUnmanned) ? ComputerKind.Unmanned : ComputerKind.Employee));

    private void OnPairingClick(object sender, RoutedEventArgs e)
    {
        if (_store.IsPairingOpen)
        {
            if (Apply(_store.ClosePairing)) ShowInfo("已關閉配對。");
        }
        else if (Apply(() => _store.OpenPairing()))
        {
            ShowInfo("已開放配對。請對方現在用固定密碼連一次。");
        }
    }

    private void OnSetPasswordClick(object sender, RoutedEventArgs e)
    {
        string password = PasswordBox.Password;
        if (UnattendedCredential.Weakness(password) is { } weakness) { ShowError(weakness); return; }
        if (!Apply(() => _store.SetPassword(password))) return;
        PasswordBox.Clear();
        ShowInfo("固定密碼已設定。");
    }

    private void OnClearPasswordClick(object sender, RoutedEventArgs e)
    {
        if (!Apply(() => _store.SetPassword(null))) return;
        PasswordBox.Clear();
        ShowInfo("已清除固定密碼；重新設定之前，無人值守連線不會生效。");
    }

    private void OnApproveClick(object sender, RoutedEventArgs e)
    {
        if (PendingList.SelectedItem is not ListBoxItem { Tag: Row row })
        {
            ShowError("請先在清單中點選一筆要核准的配對要求。");
            return;
        }

        MessageBoxResult answer = MessageBox.Show(this,
            $"要核准這台電腦配對嗎？\n\n名稱：{row.Main}\n識別碼：{row.Id}\n\n" +
            "請確認識別碼和對方「遠端協助」頁顯示的完全相同。核准後，它可以用固定密碼直接連入這台電腦。",
            "核准配對", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;

        if (Apply(() => _store.ApprovePairing(row.Key))) ShowInfo("已核准。對方再連一次就能連入。");
    }

    private void OnDismissClick(object sender, RoutedEventArgs e)
    {
        if (PendingList.SelectedItem is not ListBoxItem { Tag: Row row })
        {
            ShowError("請先在清單中點選一筆要忽略的配對要求。");
            return;
        }
        if (Apply(() => _store.DismissPairing(row.Key)))
            ShowInfo("已忽略這筆配對要求。如果不認得這台電腦，建議更換固定密碼。");
    }

    private void OnRemovePairedClick(object sender, RoutedEventArgs e)
    {
        if (PairedList.SelectedItem is ListBoxItem { Tag: Row row })
            Apply(() => _store.RemovePaired(row.Key));
        else
            ShowError("請先在清單中點選一台要移除的電腦。");
    }

    private void OnClearPairedClick(object sender, RoutedEventArgs e) => Apply(_store.ClearPaired);

    /// <summary>系統管理員接管：把設定鎖成只有系統管理員能改（固定密碼重新設定）。</summary>
    private void OnLockClick(object sender, RoutedEventArgs e)
    {
        string password = TakeoverPasswordBox.Password;
        if (UnattendedCredential.Weakness(password) is { } weakness) { ShowError(weakness); return; }
        if (!Apply(() => _store.LockForAdministrators(password))) return;
        TakeoverPasswordBox.Clear();
        ShowInfo("設定已鎖定。之後只有系統管理員能更改。");
    }

    /// <summary>
    /// 另開一個以系統管理員身分執行的設定視窗（Windows 會先跳出確認）。開啟後關掉這個一般權限的視窗，
    /// 免得兩個長得一樣的視窗並排。
    /// </summary>
    private void OnElevateClick(object sender, RoutedEventArgs e)
    {
        MessageText.Visibility = Visibility.Collapsed;
        try
        {
            using Process? started = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, StandaloneArgument)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            Close();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            ShowInfo("已取消，沒有以系統管理員身分開啟。");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowError("無法以系統管理員身分開啟設定，請改用系統管理員帳號登入後再試。");
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
