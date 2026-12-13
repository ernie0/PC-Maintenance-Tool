using System.Security.Cryptography;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>要請被控端使用者決定的連線要求。</summary>
public sealed record ConsentRequest(string AdminName, string VerificationCode, string RemoteAddress);

/// <summary>
/// 被控端的連線關卡（區網直連）：
/// 1. 核對一次性密碼（6 碼，顯示在被控端視窗）；連續輸錯 <see cref="MaxFailedAttempts"/> 次就換新密碼並暫停一分鐘。
/// 2. 密碼正確後請使用者按「允許」（提示上有控制端名稱與驗證碼），逾時或拒絕就不連。
/// 3. 通過後換一組新密碼（密碼只能用一次），並發一張重連票：連線中斷後 <see cref="ResumeWindow"/> 內
///    同一個控制端可以免密碼、免再按允許自動接回；使用者按「中斷連線」時作廢。
/// 只處理一次一條連線的情境（<see cref="AgentListener"/> 依序服務）。
/// </summary>
public sealed class ConnectionGate
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan ConsentTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);

    private readonly Func<ConsentRequest, CancellationToken, Task<bool>> _askConsent;
    private readonly IUnattendedAuthority? _unattended;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private int _failedAttempts;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;
    private string? _ticket;
    private DateTimeOffset _ticketValidUntil = DateTimeOffset.MinValue;

    public ConnectionGate(Func<ConsentRequest, CancellationToken, Task<bool>> askConsent,
        TimeProvider? time = null, IUnattendedAuthority? unattended = null)
    {
        _askConsent = askConsent;
        _unattended = unattended;
        _time = time ?? TimeProvider.System;
        Password = NewPassword();
    }

    /// <summary>目前的一次性密碼（6 位數字）。</summary>
    public string Password { get; private set; }

    /// <summary>密碼換新時觸發（被控端視窗要更新顯示）。</summary>
    public event Action? PasswordChanged;

    /// <summary>給被控端使用者看的提醒，例如密碼輸錯太多次。</summary>
    public event Action<string>? Notice;

    public void RegeneratePassword()
    {
        lock (_lock) Password = NewPassword();
        PasswordChanged?.Invoke();
    }

    /// <summary>被控端使用者主動中斷：作廢重連票，控制端要重新輸入密碼並經同意才能再連。</summary>
    public void RevokeResume()
    {
        lock (_lock)
        {
            _ticket = null;
            _ticketValidUntil = DateTimeOffset.MinValue;
        }
    }

    /// <summary>連線開始：連線進行中重連票一直有效。</summary>
    public void SessionStarted()
    {
        lock (_lock)
            if (_ticket is not null) _ticketValidUntil = DateTimeOffset.MaxValue;
    }

    /// <summary>連線結束：重連票只再保留 <see cref="ResumeWindow"/>，讓控制端自動重連。</summary>
    public void SessionEnded()
    {
        lock (_lock)
            if (_ticket is not null && _ticketValidUntil == DateTimeOffset.MaxValue)
                _ticketValidUntil = _time.GetUtcNow() + ResumeWindow;
    }

    public async Task<DirectAuthDecision> DecideAsync(DirectAuthRequest request, string verificationCode, string remoteAddress,
        Func<Task> notifyWaiting, CancellationToken ct, byte[]? channelBinding = null)
    {
        DateTimeOffset now = _time.GetUtcNow();
        string? notice = null;
        bool passwordChanged = false;
        DirectAuthDecision? early = null;

        lock (_lock)
        {
            if (!string.IsNullOrEmpty(request.ResumeTicket))
            {
                if (_ticket is not null && now <= _ticketValidUntil && SameText(request.ResumeTicket, _ticket))
                {
                    _ticket = NewTicket();
                    _ticketValidUntil = now + ResumeWindow;
                    early = DirectAuthDecision.Accepted(_ticket);
                }
                else
                {
                    early = DirectAuthDecision.Rejected("連線已被對方結束或中斷太久，請向對方索取新密碼後重新連線");
                }
            }
            else if (request.UnattendedPassword is not null)
            {
                early = DecideUnattendedLocked(request, channelBinding ?? [], now, ref notice);
            }
            else if (now < _lockedUntil)
            {
                early = DirectAuthDecision.Rejected("密碼輸入錯誤太多次，請等一分鐘並向對方索取新密碼");
            }
            else if (string.IsNullOrWhiteSpace(request.Password))
            {
                early = DirectAuthDecision.Rejected("請輸入對方被控端視窗上的密碼");
            }
            else if (!SameText(DigitsOnly(request.Password), Password))
            {
                if (++_failedAttempts >= MaxFailedAttempts)
                {
                    _failedAttempts = 0;
                    _lockedUntil = now + LockoutDuration;
                    Password = NewPassword();
                    passwordChanged = true;
                    notice = "有人連續輸錯密碼，已換一組新密碼，並暫停接受連線一分鐘。";
                }
                early = DirectAuthDecision.Rejected("密碼錯誤");
            }
            else
            {
                _failedAttempts = 0;
            }
        }

        if (passwordChanged) PasswordChanged?.Invoke();
        if (notice is not null) Notice?.Invoke(notice);
        if (early is not null) return early;

        await notifyWaiting().ConfigureAwait(false);

        bool allowed;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(ConsentTimeout);
            try
            {
                allowed = await _askConsent(
                    new ConsentRequest(string.IsNullOrWhiteSpace(request.AdminName) ? "（未填名稱）" : request.AdminName.Trim(),
                        verificationCode, remoteAddress),
                    timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return DirectAuthDecision.Rejected("對方沒有在一分鐘內回應");
            }
        }
        if (!allowed) return DirectAuthDecision.Rejected("對方拒絕了連線");

        string ticket;
        lock (_lock)
        {
            Password = NewPassword(); // 密碼只能用一次
            _ticket = NewTicket();
            _ticketValidUntil = _time.GetUtcNow() + ResumeWindow;
            ticket = _ticket;
        }
        PasswordChanged?.Invoke();
        return DirectAuthDecision.Accepted(ticket);
    }

    /// <summary>
    /// 判斷一條無人值守連線（持有 <see cref="ConnectionGate._lock"/> 時呼叫）。通過就直接發重連票、不用按允許；
    /// 密碼錯誤比照一次性密碼累計、達上限鎖一分鐘。只有已配對、或開放配對期間的電腦才會被驗密碼。
    /// </summary>
    private DirectAuthDecision DecideUnattendedLocked(DirectAuthRequest request, byte[] channelBinding,
        DateTimeOffset now, ref string? notice)
    {
        if (_unattended is null || !_unattended.Ready)
            return DirectAuthDecision.Rejected("這台電腦沒有開啟無人值守連線，請改用代碼和一次性密碼");
        if (now < _lockedUntil)
            return DirectAuthDecision.Rejected("密碼輸入錯誤太多次，請等一分鐘再試");

        UnattendedDecision decision = _unattended.Evaluate(request, channelBinding);
        switch (decision.Result)
        {
            case UnattendedResult.Accepted:
                _failedAttempts = 0;
                _ticket = NewTicket();
                _ticketValidUntil = now + ResumeWindow;
                return DirectAuthDecision.Accepted(_ticket) with
                {
                    Unattended = true,
                    ShowIndicator = decision.ShowIndicator,
                    ControllerLabel = decision.Label,
                };

            case UnattendedResult.WrongPassword:
                if (++_failedAttempts >= MaxFailedAttempts)
                {
                    _failedAttempts = 0;
                    _lockedUntil = now + LockoutDuration;
                    notice = "有人多次用錯誤的無人值守密碼嘗試連線，已暫停接受連線一分鐘。";
                }
                return DirectAuthDecision.Rejected("無人值守密碼錯誤");

            case UnattendedResult.NotPaired:
                // 沒配對、也沒開放配對時不驗密碼，所以不計入輸錯次數（陌生的電腦沒辦法靠它把別人鎖在外面）。
                return DirectAuthDecision.Rejected(
                    "這台電腦還沒有把你的電腦配對為可連線；請在被控電腦的「無人值守連線設定」按「開放配對」後再連一次");

            case UnattendedResult.PairingRequested:
                _failedAttempts = 0; // 密碼是對的
                return DirectAuthDecision.Rejected(
                    "已送出配對要求。這台電腦的無人值守設定已鎖定，請系統管理員在被控電腦的「無人值守連線設定」核准後再連一次");

            default: // SignatureInvalid / Disabled
                return DirectAuthDecision.Rejected("無法確認你的電腦身分，請重新配對這台電腦");
        }
    }

    private static string NewPassword() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string NewTicket() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static string DigitsOnly(string text) => new(text.Where(char.IsAsciiDigit).ToArray());

    private static bool SameText(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
}
