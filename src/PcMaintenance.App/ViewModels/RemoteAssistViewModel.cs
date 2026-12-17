using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PcMaintenance.App.Services;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Discovery;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Viewer.Net;
using Vortice.MediaFoundation;

namespace PcMaintenance.App.ViewModels;

/// <summary>
/// 遠端協助分頁：連到員工或工地電腦，看畫面並協助操作。沿用已驗證的 <see cref="ViewerClient"/>
/// （解碼與收送），這裡只管連線狀態與畫面上的操作。實際畫面繪製與滑鼠鍵盤擷取在 View 的程式碼後置，
/// 因為那綁在畫面元件上。
/// 主要連法和其他遠端軟體一樣：輸入對方被控端視窗上的 9 碼代碼與 6 碼密碼，程式在區網找到那台再連；
/// 進階連法：直接填 IP（不同網段時），或經 NAS 伺服器挑一台線上電腦。
/// </summary>
public sealed partial class RemoteAssistViewModel : PageViewModel
{
    public RemoteAssistViewModel(AppServices services) => _services = services;

    private readonly AppServices _services;
    private readonly WakeBook _wakeBook = new();
    private string? _currentHost; // 目前直連的位址（經伺服器時為 null），記到網路喚醒通訊錄
    private static bool _mediaFoundationStarted;
    private static readonly TimeSpan FindByCodeTimeout = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WakeWatchInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WakeWatchDuration = TimeSpan.FromMinutes(3);
    private CancellationTokenSource? _wakeWatch; // 喚醒後等對方上線的背景查詢；開始連線或再按一次喚醒就停

    public override string Title => "遠端協助";
    public override string Subtitle => "連到員工或工地電腦，看畫面並協助操作";

    [ObservableProperty] private string _connectCode = "";
    [ObservableProperty] private string _connectPassword = "";
    [ObservableProperty] private bool _showAdvanced;

    /// <summary>無人值守連線：對方不在電腦前，用被控電腦設定的固定密碼連、不需要對方按允許。</summary>
    [ObservableProperty] private bool _unattendedMode;
    /// <summary>無人值守的固定密碼（被控電腦設定的那組，不是每次換的一次性密碼）。</summary>
    [ObservableProperty] private string _unattendedPassword = "";
    /// <summary>
    /// 這台控制端的識別碼（身分指紋的前幾碼）。對方的設定由系統管理員鎖定時，核准配對前會拿它和對方畫面上的核對。
    /// 勾選無人值守時才讀取（或建立）身分，所以平常是空的。
    /// </summary>
    [ObservableProperty] private string _controllerId = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectByCodeCommand), nameof(SearchLanCommand))]
    private bool _isSearching;
    [ObservableProperty] private LanAgent? _selectedLanAgent;
    [ObservableProperty] private bool _hasLanAgents;
    [ObservableProperty] private string _serverUrl = "";
    [ObservableProperty] private string _adminName = Environment.UserName;
    [ObservableProperty] private string _directHost = "";
    [ObservableProperty] private string _directPort = "18010";
    [ObservableProperty] private string _status = "尚未連線";
    [ObservableProperty] private string _verificationCode = "";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private AgentSummary? _selectedAgent;
    [ObservableProperty] private MonitorDescriptor? _selectedMonitor;

    public ObservableCollection<LanAgent> LanAgents { get; } = [];
    public ObservableCollection<AgentSummary> Agents { get; } = [];
    public ObservableCollection<MonitorDescriptor> Monitors { get; } = [];

    /// <summary>區網直連驗證通過後被控端發的重連票：斷線自動重連時用它，免再輸密碼、免對方再按允許。</summary>
    private string? _resumeTicket;

    /// <summary>這台控制端的長期身分（無人值守時用來向被控端證明是已配對的電腦）；第一次用時建立並存檔。</summary>
    private ControllerIdentity? _identity;
    private ControllerIdentity Identity => _identity ??= ControllerIdentity.LoadOrCreate(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcMaintenance", "remote-controller.key"));

    partial void OnUnattendedModeChanged(bool value)
    {
        if (value && ControllerId.Length == 0) ControllerId = SessionBinding.ShortId(Identity.Fingerprint);
    }

    /// <summary>目前連線（已連時非 null），View 用它掛畫面與輸入。</summary>
    public ViewerClient? Client { get; private set; }

    /// <summary>連線建立、Client 可用時觸發（View 掛畫面與輸入）。</summary>
    public event Action? ClientConnected;
    /// <summary>連線結束、Client 要收掉時觸發（View 卸載畫面與輸入）。</summary>
    public event Action? ClientDisconnected;

    private CancellationTokenSource? _cts;
    private bool _suppressMonitorSwitch; // 程式填入螢幕清單時，別讓自動選取觸發切換（否則被控端會無限重建擷取、畫面出不來）

    /// <summary>這次安裝有沒有附帶被控端（安裝時可以不勾）。</summary>
    public bool AgentBundled { get; } = RemoteAgentLauncher.Installed;

    [RelayCommand]
    private void OpenAgent()
    {
        if (!RemoteAgentLauncher.Installed)
        {
            Status = "這次安裝沒有包含遠端協助被控端。請重新執行電腦維護工具安裝檔並勾選「安裝遠端協助被控端」。";
            return;
        }
        try
        {
            RemoteAgentLauncher.Start(_services.IsElevated);
            Status = "已開啟被控端，把它視窗上的代碼和密碼告訴要協助你的人。";
        }
        catch (Exception ex) { Status = "被控端開不起來：" + ex.Message; }
    }

    [RelayCommand]
    private async Task RefreshAgentsAsync()
    {
        if (!TryServerUri(out var uri)) { Status = "伺服器網址格式錯誤（例：https://remote.example.com）"; return; }
        try
        {
            var list = await ViewerClient.ListAgentsAsync(uri);
            Agents.Clear();
            foreach (var a in list) Agents.Add(a);
            SelectedAgent = Agents.FirstOrDefault();
            Status = $"線上電腦 {Agents.Count} 台";
        }
        catch (Exception ex) { Status = "查詢失敗：" + ex.Message; }
    }

    [RelayCommand]
    private void ConnectServer()
    {
        if (!TryServerUri(out var uri)) { Status = "伺服器網址格式錯誤"; return; }
        if (SelectedAgent is null) { Status = "請先選一台線上電腦"; return; }
        var agent = SelectedAgent;
        _currentHost = null;
        Start(client => client.RunViaServerAsync(uri, agent.AgentId, AdminName.Trim(), ct: _cts!.Token));
    }

    private bool CanSearch() => !IsSearching;

    /// <summary>
    /// 主要連法：用代碼在區網找到對方，再用密碼連線。連過的電腦另外直接向上次的位址查詢，
    /// 所以經 VPN 或不同網段連過一次（用 IP）之後，下次輸入代碼也找得到；回覆的代碼要相符才會連。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task ConnectByCodeAsync()
    {
        string code = LanDiscoveryProtocol.NormalizeCode(ConnectCode);
        if (!LanDiscoveryProtocol.IsValidCode(code)) { Status = "請輸入對方被控端視窗上的 9 位數代碼"; return; }
        string password = DigitsOnly(ConnectPassword);
        if (UnattendedMode)
        {
            if (string.IsNullOrEmpty(UnattendedPassword)) { Status = "請輸入對方電腦設定的無人值守固定密碼"; return; }
        }
        else if (password.Length != 6) { Status = "請輸入對方被控端視窗上的 6 位數密碼"; return; }

        string shown = LanDiscoveryProtocol.FormatCode(code);
        IsSearching = true;
        Status = $"正在區網上尋找代碼 {shown}…";
        LanAgent? target;
        try { target = (await LanFinder.FindAsync(code, FindByCodeTimeout, extraTargets: LastKnownAddress(code))).FirstOrDefault(); }
        catch (Exception ex) { Status = "搜尋失敗：" + ex.Message; return; }
        finally { IsSearching = false; }

        if (target is null)
        {
            Status = $"區網上找不到代碼 {shown}。請確認對方已開啟被控端、和你在同一個網路；不同網段請改用「進階」直接填 IP。";
            return;
        }
        StartDirect(target.Address.ToString(), target.Port, password, target.Name);
    }

    /// <summary>連過這個代碼、而且上次用的是 IPv4 位址時，回傳那個位址的搜尋 port。</summary>
    private IEnumerable<IPEndPoint>? LastKnownAddress(string code) =>
        IPAddress.TryParse(_wakeBook.Find(code, null)?.LastHost, out var address) && address.AddressFamily == AddressFamily.InterNetwork
            ? [new IPEndPoint(address, LanDiscoveryProtocol.DefaultPort)]
            : null;

    /// <summary>列出區網上開著被控端的電腦，選一台就帶入代碼。</summary>
    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task SearchLanAsync()
    {
        IsSearching = true;
        Status = "正在搜尋區網上開著被控端的電腦…";
        try
        {
            var list = await LanFinder.FindAsync(null, ListTimeout);
            LanAgents.Clear();
            foreach (var agent in list) LanAgents.Add(agent);
            HasLanAgents = LanAgents.Count > 0;
            SelectedLanAgent = LanAgents.FirstOrDefault();
            Status = list.Count == 0
                ? "區網上沒有找到開著被控端的電腦（不同網段的電腦搜尋不到）"
                : $"找到 {list.Count} 台。選好電腦後，輸入對方視窗上的密碼再按「連線」。";
        }
        catch (Exception ex) { Status = "搜尋失敗：" + ex.Message; }
        finally { IsSearching = false; }
    }

    partial void OnSelectedLanAgentChanged(LanAgent? value)
    {
        if (value is not null) ConnectCode = LanDiscoveryProtocol.FormatCode(value.Code);
    }

    /// <summary>進階連法：直接填 IP（例如不同網段、區網搜尋不到時）。密碼一樣用上面那一欄。</summary>
    [RelayCommand]
    private void ConnectDirect()
    {
        if (string.IsNullOrWhiteSpace(DirectHost)) { Status = "請填對方電腦的 IP 位址"; return; }
        if (!int.TryParse(DirectPort, out int port) || port is < 1 or > 65535) { Status = "port 格式錯誤"; return; }
        var host = DirectHost.Trim();
        StartDirect(host, port, DigitsOnly(ConnectPassword), host);
    }

    private void StartDirect(string host, int port, string password, string targetName)
    {
        _resumeTicket = null;
        _currentHost = host;
        string admin = AdminName.Trim();
        bool unattended = UnattendedMode;
        string fixedPassword = UnattendedPassword;
        // 無人值守才帶身分（被控端靠它認得這台是已配對的電腦）；一般連線不需要。
        ControllerIdentity? identity = unattended ? Identity : null;
        Start(client =>
        {
            client.AwaitingConsent += () => Ui(() => Status = unattended
                ? $"正在連線到 {targetName}…請和對方核對驗證碼"
                : $"密碼正確，等 {targetName} 那邊按「允許」…請和對方核對驗證碼");
            client.Authorized += ticket =>
            {
                _resumeTicket = ticket;
                Ui(() => { Status = $"已連線：{targetName}"; if (!unattended) ConnectPassword = ""; }); // 一次性密碼只能用一次，清掉免得誤用
            };
            // 斷線重連時先用重連票（對方不用再允許）；票過期後：無人值守用固定密碼＋身分自動重連，一般連線則要重新輸入密碼。
            DirectAuthRequest auth = _resumeTicket is { } ticket
                ? new DirectAuthRequest { AdminName = admin, ResumeTicket = ticket }
                : unattended
                    ? new DirectAuthRequest { AdminName = admin, UnattendedPassword = fixedPassword }
                    : new DirectAuthRequest { AdminName = admin, Password = password };
            return client.RunAsync(host, port, _cts!.Token, auth, identity);
        });
    }

    /// <summary>
    /// 網路喚醒：用上方的代碼（或進階的 IP）找連過的電腦，對區網廣播喚醒封包。
    /// 要連過一次才有對方的網路卡位址；對方的 BIOS 與網路卡要開啟網路喚醒。同一個區網最可靠，別的網段要看路由器。
    /// </summary>
    [RelayCommand]
    private async Task WakeAsync()
    {
        var entry = _wakeBook.Find(ConnectCode, ShowAdvanced ? DirectHost : null);
        if (entry is null)
        {
            Status = "這台電腦還沒連過，沒有它的網路卡位址。請在它開機時先連線一次，之後就能從這裡喚醒。";
            return;
        }
        int sent;
        try { sent = await WakeOnLan.SendAsync(entry.MacAddresses, entry.LastHost); }
        catch (Exception ex) { Status = "喚醒封包送不出去：" + ex.Message; return; }
        string name = string.IsNullOrEmpty(entry.Name) ? "對方電腦" : entry.Name;
        if (sent == 0) { Status = "喚醒封包送不出去：這台電腦目前沒有可用的網路。"; return; }
        Status = $"已送出喚醒封包給 {name}，正在等它開機（最多 3 分鐘，看到對方的被控端就會通知你）。同一個區網最可靠；對方的 BIOS 與網路卡也要開啟網路喚醒。";
        // 不 await：等待期間「喚醒」「連線」按鈕都要能按
        if (LanDiscoveryProtocol.IsValidCode(entry.Code)) _ = WatchForWakeAsync(entry.Code, name, Status);
    }

    /// <summary>
    /// 喚醒後每 5 秒用代碼找一次對方，找到就提示可以連線；3 分鐘內沒找到就說明可能的原因。
    /// 開始連線或再按一次喚醒時停止。逾時的說明只在狀態列還是喚醒訊息時才顯示，不蓋掉使用者之後做的事。
    /// </summary>
    private async Task WatchForWakeAsync(string code, string name, string wakeStatus)
    {
        _wakeWatch?.Cancel();
        using var watch = new CancellationTokenSource(WakeWatchDuration);
        _wakeWatch = watch;
        try
        {
            while (true)
            {
                await Task.Delay(WakeWatchInterval, watch.Token);
                if (IsConnected) return;
                var found = await LanFinder.FindAsync(code, FindByCodeTimeout, extraTargets: LastKnownAddress(code), ct: watch.Token);
                if (found.Count > 0 && !IsConnected && ReferenceEquals(_wakeWatch, watch))
                {
                    ConnectCode = LanDiscoveryProtocol.FormatCode(code);
                    Status = $"{name} 已開機，被控端也開著了。輸入對方視窗上的密碼（或無人值守的固定密碼）後按「連線」。";
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException) { return; }
        finally { if (ReferenceEquals(_wakeWatch, watch)) _wakeWatch = null; }

        if (!watch.Token.IsCancellationRequested || IsConnected || Status != wakeStatus) return;
        if (_wakeWatch is null)
            Status = $"3 分鐘內沒有看到 {name} 的被控端。對方可能還沒開機（網路卡或 BIOS 沒開網路喚醒、或不在同一個區網），"
                   + "也可能已開機但沒開被控端（裝了被控端系統服務才會開機就待命）。";
    }

    private static string DigitsOnly(string? text) => new((text ?? "").Where(char.IsAsciiDigit).ToArray());

    [RelayCommand]
    private void Disconnect() => _cts?.Cancel();

    private void Start(Func<ViewerClient, Task> run)
    {
        _wakeWatch?.Cancel();
        Disconnect();
        EnsureMediaFoundation();
        var cts = new CancellationTokenSource();
        _cts = cts;
        IsConnected = true;
        _ = ReconnectLoopAsync(run, cts.Token);
    }

    /// <summary>
    /// 連上過之後斷線，持續重試多久。被控端在斷線後 2 分鐘內接受重連票（<c>ConnectionGate.ResumeWindow</c>），
    /// 留一點餘裕給最後一次連線的時間；換 Wi-Fi、VPN 重連、筆電闔上又打開都在這段時間內接得回來。
    /// </summary>
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(110);

    /// <summary>
    /// 連線並在非使用者主動中斷的斷線時自動重連（約每 2 秒一次）；被拒則不重連。
    /// 連上過的連線斷掉後一直試到 <see cref="ReconnectWindow"/>；從沒連上過（例如 IP 填錯）則試 20 次就停。
    /// </summary>
    private async Task ReconnectLoopAsync(Func<ViewerClient, Task> run, CancellationToken ct)
    {
        int attempt = 0;
        const int maxAttempts = 20;
        DateTime? lostAt = null; // 連上過、這次斷線開始的時間
        while (!ct.IsCancellationRequested)
        {
            var client = new ViewerClient
            {
                // 對方出現 UAC、鎖定畫面時，用這台的身分回覆對方安全桌面程式的題目（對方已鎖定的已配對清單有這台才有用）
                SecureDesktopIdentity = Identity,
            };
            string? host = _currentHost;
            client.AgentInfoReceived += info => _wakeBook.Remember(info, host);
            bool gotCode = false;
            client.VerificationCodeReady += code => { gotCode = true; Ui(() => VerificationCode = code); };
            client.MonitorListReceived += list => Ui(() =>
            {
                _suppressMonitorSwitch = true;
                try
                {
                    Monitors.Clear();
                    foreach (var m in list) Monitors.Add(m);
                    if (Monitors.Count > 0 && SelectedMonitor is null) SelectedMonitor = Monitors[0];
                }
                finally { _suppressMonitorSwitch = false; }
            });
            Client = client;
            Ui(() =>
            {
                VerificationCode = "";
                Status = lostAt is not null ? "重新連線中…" : attempt == 0 ? "連線中…" : $"重連中…（{attempt}）";
                ClientConnected?.Invoke();
            });

            try { await run(client).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (SessionRejectedException ex) { Ui(() => Status = ex.Message); break; } // 被拒不重連
            catch (Exception ex) { Ui(() => Status = "連線失敗：" + ex.Message); }
            finally
            {
                Ui(() => ClientDisconnected?.Invoke());
                client.Dispose();
                Client = null;
                Ui(() => { Monitors.Clear(); SelectedMonitor = null; });
            }

            if (ct.IsCancellationRequested) break;
            if (gotCode) { attempt = 0; lostAt = DateTime.UtcNow; } // 這次有連上（交握完成），從現在起算重連時間
            else attempt++;
            if (lostAt is { } since)
            {
                int waited = (int)(DateTime.UtcNow - since).TotalSeconds;
                if (DateTime.UtcNow - since > ReconnectWindow) { Ui(() => Status = "對方超過 2 分鐘沒有回應，請向對方索取新密碼後重新連線"); break; }
                Ui(() => Status = waited < 2 ? "連線中斷，馬上重新連線…" : $"連線中斷，正在重新連線…（已 {waited} 秒，最多等 2 分鐘）");
            }
            else
            {
                if (attempt >= maxAttempts) { Ui(() => Status = "多次重連失敗，請重新連線"); break; }
                Ui(() => Status = $"連線中斷，2 秒後重連…（{attempt}）");
            }
            try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { break; }
        }
        Ui(() => { IsConnected = false; if (ct.IsCancellationRequested) Status = "已中斷"; });
    }

    partial void OnSelectedMonitorChanged(MonitorDescriptor? value)
    {
        if (_suppressMonitorSwitch) return; // 程式填清單時的自動選取不送切換
        if (value is not null && Client is not null) _ = Client.SwitchMonitorAsync(value.Index);
    }

    public override void OnNavigatedFrom() { } // 切頁不中斷連線，維持在背景

    private bool TryServerUri(out Uri uri)
    {
        uri = null!;
        return Uri.TryCreate(ServerUrl?.Trim(), UriKind.Absolute, out uri!)
            && uri.Scheme is "http" or "https";
    }

    private static void EnsureMediaFoundation()
    {
        if (_mediaFoundationStarted) return;
        MediaFactory.MFStartup(false);
        _mediaFoundationStarted = true;
    }

    private static void Ui(Action action) => Application.Current?.Dispatcher.Invoke(action);
}
