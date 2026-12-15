using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Discovery;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.AgentApp;

/// <summary>
/// 被控端主視窗：顯示這台的代碼與一次性密碼，在背景等區網連線（TCP）並回應區網搜尋（UDP）。
/// 有人連入且密碼正確時跳出「允許／拒絕」；連線中顯示是誰在操作，並可隨時「中斷連線」。關閉視窗即停止。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly string Version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";

    private readonly AgentStartup _startup;
    private readonly string _code = AgentCode.ForThisComputer();
    private readonly UnattendedStore _unattended = new();
    private readonly ConnectionGate _gate;
    private readonly AgentListener _listener;
    private readonly LanResponder _responder;
    private readonly CancellationTokenSource _cts = new();
    private IReadOnlyList<LocalAddress> _addresses = [];

    public MainWindow(AgentStartup startup)
    {
        InitializeComponent();
        _startup = startup;

        _gate = new ConnectionGate(AskConsentAsync, unattended: _unattended);
        _gate.PasswordChanged += () => Dispatcher.BeginInvoke(ShowPassword);
        _gate.Notice += message => Dispatcher.BeginInvoke(() => ShowNotice(message));
        _unattended.Changed += () => Dispatcher.BeginInvoke(ShowUnattendedStatus);

        // 連上後告訴控制端代碼與網路卡位址（控制端記下來，之後可以網路喚醒這台）；
        // 有安裝被控端服務時，已授權的控制端也看得到、操作得了 UAC 與鎖定畫面。
        var sessionOptions = new AgentSessionOptions
        {
            Info = new AgentInfo(_code, Environment.MachineName, LocalAddresses.PhysicalMacAddresses()),
            SecureDesktop = true,
        };
        _listener = new AgentListener(new IPEndPoint(startup.Bind, startup.Port), sessionOptions, _gate);
        _listener.SessionStarted += info => Dispatcher.BeginInvoke(() => ShowConnected(info));
        _listener.SessionEnded += () => Dispatcher.BeginInvoke(ShowWaiting);

        _responder = new LanResponder(Describe, startup.Bind, startup.DiscoveryPort);

        CodeText.Text = LanDiscoveryProtocol.FormatCode(_code);
        FooterText.Text = $"版本 {Version}　關閉這個視窗就會停止遠端協助。";
        ShowPassword();
        ShowAddresses();
        ShowUnattendedStatus();
        ShowWaiting();

        if (startup.Minimized) WindowState = WindowState.Minimized;

        // 無人值守狀態會自己變（開放配對時間到、系統管理員在另一個視窗改了設定、有新的配對要求），定時更新那一行字。
        var unattendedRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        unattendedRefresh.Tick += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) ShowUnattendedStatus();
        };
        Activated += (_, _) => ShowUnattendedStatus();

        // 網路有變化（例如 VPN 連上、換 Wi-Fi）就重新列出位址。
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        Loaded += (_, _) =>
        {
            StartServices();
            unattendedRefresh.Start();
        };
        Closing += (_, _) =>
        {
            unattendedRefresh.Stop();
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            StopServices();
        };
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(ShowAddresses);

    private void ShowAddresses()
    {
        if (_startup.SampleAddresses)
            _addresses = [new(IPAddress.Parse("192.168.1.20"), "乙太網路"), new(IPAddress.Parse("100.101.102.103"), "Tailscale")];
        else if (!_startup.Bind.Equals(IPAddress.Any))
            _addresses = [new(_startup.Bind, IPAddress.IsLoopback(_startup.Bind) ? "只接受這台電腦自己連線" : "指定的位址")];
        else
            _addresses = LocalAddresses.Current();

        AddressText.Text = _addresses.Count == 0
            ? "（目前沒有網路連線）"
            : string.Join(Environment.NewLine, _addresses.Select(a => $"{a.Address}　{a.InterfaceName}"));
    }

    private LanAgentInfo Describe() => new()
    {
        Code = _code,
        Name = Environment.MachineName,
        Port = _listener.BoundEndpoint?.Port ?? _startup.Port,
        Version = Version,
    };

    private void StartServices()
    {
        _ = RunListenerAsync();
        try
        {
            _responder.Start();
            _ = _responder.RunAsync(_cts.Token);
        }
        catch (SocketException)
        {
            ShowNotice($"區網搜尋無法使用（UDP {_startup.DiscoveryPort} 已被占用），資訊人員可以改用 IP 連線。");
        }
    }

    private async Task RunListenerAsync()
    {
        try
        {
            await _listener.ListenAsync(_cts.Token);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            ShowError($"連接埠 {_startup.Port} 已被占用，可能已經開著另一個被控端程式。");
        }
        catch (Exception ex) when (!_cts.IsCancellationRequested)
        {
            ShowError(ex.Message);
        }
    }

    private void StopServices()
    {
        _cts.Cancel();
        _listener.EndCurrentSession();
        _responder.Dispose();
    }

    /// <summary>密碼正確時由 <see cref="ConnectionGate"/> 呼叫：跳出允許／拒絕視窗，等使用者決定。</summary>
    private Task<bool> AskConsentAsync(ConsentRequest request, CancellationToken ct)
    {
        var decided = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.BeginInvoke(() =>
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            var dialog = new ConsentWindow(request, ConnectionGate.ConsentTimeout) { Owner = this };
            dialog.Decided += allowed => decided.TrySetResult(allowed);
            ct.Register(() => Dispatcher.BeginInvoke(() =>
            {
                decided.TrySetCanceled(ct);
                if (dialog.IsVisible) dialog.Close();
            }));
            dialog.Show();
            dialog.Activate();
        });
        return decided.Task;
    }

    private void ShowPassword()
    {
        string p = _gate.Password;
        PasswordText.Text = p.Length == 6 ? $"{p[..3]} {p[3..]}" : p;
    }

    private void ShowWaiting()
    {
        SetStatus("SurfaceBrush", "LineBrush", "", "AccentBrush",
            "等待連線",
            "把代碼和密碼告訴資訊人員，對方連線前會先請你按允許。");
        EndButton.Visibility = Visibility.Collapsed;
    }

    private void ShowConnected(AgentSessionStart info)
    {
        string who = string.IsNullOrWhiteSpace(info.Who) ? "資訊人員" : $"「{info.Who}」";
        string code = info.VerificationCode.Length == 6 ? $"{info.VerificationCode[..3]} {info.VerificationCode[3..]}" : info.VerificationCode;
        string title = info.Unattended ? $"{who}正在遠端操作這台電腦（無人值守）" : $"{who}正在操作這台電腦";
        SetStatus("WarningSoftBrush", "WarningLineBrush", "", "WarningTextBrush", title, $"驗證碼 {code}");
        EndButton.Visibility = Visibility.Visible;

        // 員工電腦：被連時把視窗叫到前面，讓現場的人看得到正在被遠端；無人工地電腦不打擾。
        if (info.ShowIndicator)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
    }

    private void ShowUnattendedStatus()
    {
        UnattendedConfig config = _unattended.Current;
        if (_unattended.Access == UnattendedAccess.Untrusted)
        {
            UnattendedStatus.Text = "未採用：設定檔不是系統管理員或你的帳號建立的。請按「設定」查看。";
            return;
        }

        string locked = _unattended.Locked ? "・設定已鎖定" : "";
        if (!config.Ready)
        {
            UnattendedStatus.Text = "未開啟。開啟後，已配對的電腦不用你按允許也能連入。" + (locked.Length > 0 ? "（設定已鎖定）" : "");
            return;
        }

        string kind = config.ComputerKind == ComputerKind.Unmanned ? "無人工地電腦（不顯示提示）" : "員工電腦（被連時顯示提示）";
        string pairing = config.IsPairingOpen(DateTimeOffset.UtcNow)
            ? $"・開放配對到 {config.PairingOpenUntil!.Value.ToLocalTime():HH:mm}"
            : "";
        int waiting = _unattended.PendingPairings().Count;
        string pending = waiting > 0 ? $"・{waiting} 台等待核准" : "";
        UnattendedStatus.Text = $"已開啟・{kind}・已配對 {config.Paired.Count} 台{locked}{pairing}{pending}";
    }

    private void OnUnattendedSettingsClick(object sender, RoutedEventArgs e)
    {
        var window = new UnattendedWindow(_unattended) { Owner = this };
        window.ShowDialog();
        ShowUnattendedStatus();
    }

    private void ShowError(string detail)
    {
        SetStatus("DangerSoftBrush", "DangerBrush", "", "DangerBrush", "無法開始等待連線", detail);
        EndButton.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string message)
    {
        NoticeText.Text = message;
        NoticeText.Visibility = Visibility.Visible;
    }

    private void SetStatus(string background, string border, string glyph, string glyphBrush, string title, string detail)
    {
        StatusBox.Background = (Brush)FindResource(background);
        StatusBox.BorderBrush = (Brush)FindResource(border);
        StatusIcon.Text = glyph;
        StatusIcon.Foreground = (Brush)FindResource(glyphBrush);
        StatusTitle.Text = title;
        StatusDetail.Text = detail;
    }

    private void OnNewPasswordClick(object sender, RoutedEventArgs e)
    {
        _gate.RegeneratePassword();
        NoticeText.Visibility = Visibility.Collapsed;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        string ips = _addresses.Count == 0 ? "" : "　IP：" + string.Join("、", _addresses.Select(a => a.Address));
        try { Clipboard.SetText($"遠端協助代碼：{CodeText.Text}　密碼：{PasswordText.Text}{ips}"); }
        catch (System.Runtime.InteropServices.ExternalException) { /* 剪貼簿被其他程式占用，略過 */ }
    }

    private void OnEndClick(object sender, RoutedEventArgs e) => _listener.EndCurrentSession();
}
