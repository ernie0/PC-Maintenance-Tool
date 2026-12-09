using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Discovery;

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
    private readonly ConnectionGate _gate;
    private readonly AgentListener _listener;
    private readonly LanResponder _responder;
    private readonly CancellationTokenSource _cts = new();
    private IReadOnlyList<LocalAddress> _addresses = [];

    public MainWindow(AgentStartup startup)
    {
        InitializeComponent();
        _startup = startup;

        _gate = new ConnectionGate(AskConsentAsync);
        _gate.PasswordChanged += () => Dispatcher.BeginInvoke(ShowPassword);
        _gate.Notice += message => Dispatcher.BeginInvoke(() => ShowNotice(message));

        _listener = new AgentListener(new IPEndPoint(startup.Bind, startup.Port), new AgentSessionOptions(), _gate);
        _listener.SessionStarted += (admin, code) => Dispatcher.BeginInvoke(() => ShowConnected(admin, code));
        _listener.SessionEnded += () => Dispatcher.BeginInvoke(ShowWaiting);

        _responder = new LanResponder(Describe, startup.Bind, startup.DiscoveryPort);

        CodeText.Text = LanDiscoveryProtocol.FormatCode(_code);
        FooterText.Text = $"版本 {Version}　關閉這個視窗就會停止遠端協助。";
        ShowPassword();
        ShowAddresses();
        ShowWaiting();

        // 網路有變化（例如 VPN 連上、換 Wi-Fi）就重新列出位址。
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        Loaded += (_, _) => StartServices();
        Closing += (_, _) =>
        {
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

    private void ShowConnected(string admin, string verificationCode)
    {
        string who = string.IsNullOrWhiteSpace(admin) ? "資訊人員" : $"「{admin}」";
        string code = verificationCode.Length == 6 ? $"{verificationCode[..3]} {verificationCode[3..]}" : verificationCode;
        SetStatus("WarningSoftBrush", "WarningLineBrush", "", "WarningTextBrush",
            $"{who}正在操作這台電腦",
            $"驗證碼 {code}");
        EndButton.Visibility = Visibility.Visible;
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
