using System.Text.Json;
using System.Text.Json.Serialization;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>一次無人值守驗證的判定結果。</summary>
public enum UnattendedResult
{
    /// <summary>沒開無人值守、還沒設固定密碼，或設定檔不可信而沒有採用。</summary>
    Disabled,

    /// <summary>身分簽章驗不過（缺公鑰／簽章、或對不上這條連線）。</summary>
    SignatureInvalid,

    /// <summary>固定密碼錯誤。</summary>
    WrongPassword,

    /// <summary>這台控制端還沒配對、也沒開放配對（這種情況不驗密碼）。</summary>
    NotPaired,

    /// <summary>
    /// 開放配對期間、密碼正確，但設定已被系統管理員鎖定、這個程序寫不進配對清單：
    /// 已留下配對要求，等系統管理員在設定視窗核准。
    /// </summary>
    PairingRequested,

    /// <summary>通過，可以連線。</summary>
    Accepted,
}

/// <summary>Evaluate 的完整結果。</summary>
public sealed record UnattendedDecision(
    UnattendedResult Result,
    bool NewlyPaired = false,
    string? Label = null,
    bool ShowIndicator = false);

/// <summary>連線閘門用來判斷無人值守連線的介面（<see cref="ConnectionGate"/> 依賴它，方便測試替換）。</summary>
public interface IUnattendedAuthority
{
    /// <summary>目前是否開啟且已設固定密碼。</summary>
    bool Ready { get; }

    /// <summary>判斷一次無人值守連線要求；開放配對期間通過時可能順帶登錄配對。</summary>
    UnattendedDecision Evaluate(DirectAuthRequest request, byte[] channelBinding);
}

/// <summary>目前這個程序對無人值守設定能做什麼。</summary>
public enum UnattendedAccess
{
    /// <summary>可以直接更改。</summary>
    Editable,

    /// <summary>設定已鎖定，只有系統管理員能改；這個程序只能讀。</summary>
    ReadOnly,

    /// <summary>設定檔不是系統管理員或目前帳號建立的，沒有採用；要系統管理員接管。</summary>
    Untrusted,

    /// <summary>目前是系統管理員身分，但既有設定檔還不是系統管理員的：要先鎖定（接管）才能改。</summary>
    TakeoverRequired,
}

/// <summary>等系統管理員核准的配對要求。</summary>
public sealed record PendingPairing(string Fingerprint, string Label, DateTimeOffset RequestedAt);

/// <summary>
/// 無人值守設定的讀寫與判斷（整台電腦一份，存在 ProgramData）。執行緒安全。
/// <para>
/// 設定檔只在「系統管理員或目前這個帳號建立、而且別的一般帳號改不動」時才採用
/// （<see cref="IUnattendedProtection"/>）。系統管理員存檔時會把資料夾鎖成只有系統管理員能改；
/// 鎖定後被控端（以登入的使用者身分執行）只讀不寫——已配對的電腦照常連入，
/// 新的配對改成留下要求、由系統管理員在設定視窗核准。
/// </para>
/// 判斷連線時不寫設定檔（除了開放配對期間登錄新的控制端），別的程序改了設定檔會自動重新讀取。
/// </summary>
public sealed class UnattendedStore : IUnattendedAuthority
{
    /// <summary>「開放配對」一次開多久；時間到自動關閉。</summary>
    public static readonly TimeSpan PairingWindow = TimeSpan.FromMinutes(15);

    /// <summary>配對要求留多久等核准。</summary>
    public static readonly TimeSpan PairingRequestLifetime = TimeSpan.FromHours(24);

    /// <summary>找等待核准的配對要求時，最多往回看幾筆紀錄（實際上以紀錄檔尾那一段為限）。</summary>
    private const int PendingScan = 4000;

    /// <summary>紀錄上的時間比現在還晚超過這麼多就不採信（時鐘誤差的容許範圍）。</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly string _auditPath;
    private readonly TimeProvider _time;
    private readonly IUnattendedAudit _audit;
    private readonly IUnattendedProtection _protection;
    private readonly object _lock = new();

    private UnattendedConfig _config = new();
    private string? _json;      // 目前採用的設定檔內容（不可信或沒有檔案時為 null）
    private FileStamp _stamp;
    private ConfigTrust _trust;
    private bool _canReplace;
    private bool _retryLoad;    // 上次暫時讀不到，下次存取時再試

    public UnattendedStore(string? path = null, TimeProvider? time = null, IUnattendedAudit? audit = null,
        IUnattendedProtection? protection = null)
    {
        _path = Path.GetFullPath(path ?? DefaultPath);
        _auditPath = DefaultAuditPath(_path);
        _time = time ?? TimeProvider.System;
        _protection = protection ?? new WindowsUnattendedProtection();

        UnattendedAudit? own = audit is null ? new UnattendedAudit(_auditPath, _time) : null;
        _audit = audit ?? own!;
        LoadLocked();

        // 自己寫得動紀錄檔時順手整理過大的紀錄；鎖定後改由系統管理員存檔時整理（要保留「只能附加」的權限設定）。
        if (!_protection.CanLock(_path)) own?.TrimIfLarge();
    }

    /// <summary>
    /// 整台電腦共用的設定檔位置（ProgramData）。服務與使用者工作階段讀同一份。
    /// 可用環境變數 PCM_UNATTENDED_CONFIG 覆寫（測試或特殊部署用）。
    /// </summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("PCM_UNATTENDED_CONFIG") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "PcMaintenance", "RemoteAgent", "unattended.json");

    /// <summary>設定有變動（這個程序或別的程序改的）時觸發，供 UI 更新顯示。</summary>
    public event Action? Changed;

    /// <summary>目前採用的設定；設定檔不可信時是空白預設（未開啟）。</summary>
    public UnattendedConfig Current { get { lock (_lock) { RefreshLocked(); return _config; } } }

    public bool Ready => Current.Ready;

    /// <summary>目前程序是否以系統管理員權限執行。</summary>
    public bool IsElevated => _protection.IsElevated;

    /// <summary>目前這個程序對設定能做什麼。</summary>
    public UnattendedAccess Access { get { lock (_lock) { RefreshLocked(); return AccessLocked(); } } }

    /// <summary>設定是否已鎖定（由系統管理員管理，一般帳號改不動）。</summary>
    public bool Locked
    {
        get { lock (_lock) { RefreshLocked(); return _stamp.Exists && _trust == ConfigTrust.Administrators; } }
    }

    /// <summary>這份設定放的位置能不能由系統管理員鎖定（固定的設定資料夾才行；和目前有沒有提權無關）。</summary>
    public bool LockSupported => _protection.Manages(_path);

    /// <summary>有設定檔，但因為不可信而沒有採用。</summary>
    public bool ExistingConfigRejected
    {
        get { lock (_lock) { RefreshLocked(); return _stamp.Exists && _trust == ConfigTrust.Untrusted; } }
    }

    /// <summary>此刻是否還在開放配對。</summary>
    public bool IsPairingOpen => Current.IsPairingOpen(_time.GetUtcNow());

    public UnattendedDecision Evaluate(DirectAuthRequest request, byte[] channelBinding)
    {
        lock (_lock)
        {
            RefreshLocked();
            UnattendedConfig config = _config;
            // 沒開無人值守就沒什麼好記的，直接回。
            if (!config.Ready) return new UnattendedDecision(UnattendedResult.Disabled);

            DateTimeOffset now = _time.GetUtcNow();
            UnattendedDecision decision = EvaluateLocked(config, request, channelBinding, now,
                out string fingerprint, out string label);

            // 開了無人值守之後，每一次連線嘗試（含被拒）都留本機當責紀錄。
            _audit.Record(new UnattendedAuditEntry
            {
                Utc = now,
                Result = decision.Result.ToString(),
                Label = label,
                Fingerprint = fingerprint,
                NewlyPaired = decision.NewlyPaired,
            });
            return decision;
        }
    }

    /// <summary>實際判定（持有 <c>_lock</c> 時呼叫）；同時回報記錄用的指紋與名稱。</summary>
    private UnattendedDecision EvaluateLocked(UnattendedConfig config, DirectAuthRequest request, byte[] channelBinding,
        DateTimeOffset now, out string fingerprint, out string label)
    {
        fingerprint = "";
        label = "";

        byte[]? pub = request.ControllerPublicKey;
        byte[]? sig = request.ControllerSignature;
        if (pub is null || pub.Length == 0 || sig is null || sig.Length == 0)
            return new UnattendedDecision(UnattendedResult.SignatureInvalid);
        if (!SessionBinding.VerifyChannel(pub, channelBinding, sig))
            return new UnattendedDecision(UnattendedResult.SignatureInvalid);

        // 簽章驗過後公鑰可信，先算出指紋與送來的名稱供記錄（連被拒也看得出是誰試的）。
        // out 參數不能在下面的 lambda 內捕捉，用區域變數 fp。
        string fp = SessionBinding.Fingerprint(pub);
        fingerprint = fp;
        label = string.IsNullOrWhiteSpace(request.AdminName) ? "" : request.AdminName.Trim();

        // 先看配對：沒配對過、也沒開放配對的電腦，連密碼都不驗。
        // 這樣陌生的電腦不能拿這裡試密碼，也不能靠一直輸錯把正常使用的人鎖在外面。
        PairedController? existing = config.Paired.FirstOrDefault(p => SameFingerprint(p.Fingerprint, fp));
        if (existing is null && !config.IsPairingOpen(now))
            return new UnattendedDecision(UnattendedResult.NotPaired);

        if (!UnattendedCredential.Verify(request.UnattendedPassword, config.PasswordHash))
            return new UnattendedDecision(UnattendedResult.WrongPassword);

        bool showIndicator = config.ComputerKind == ComputerKind.Employee;
        if (existing is not null)
        {
            // 已配對：只讀不寫。設定檔被系統管理員鎖定時，這個程序本來就寫不進去。
            label = existing.Label;
            return new UnattendedDecision(UnattendedResult.Accepted, NewlyPaired: false, existing.Label, showIndicator);
        }

        // 開放配對期間、密碼正確的新控制端。
        label = string.IsNullOrWhiteSpace(request.AdminName) ? "（未命名的控制端）" : request.AdminName.Trim();
        if (TryRegisterPairingLocked(config, fp, label, now))
            return new UnattendedDecision(UnattendedResult.Accepted, NewlyPaired: true, label, showIndicator);

        // 寫不進配對清單（設定已鎖定）：留下要求（由上面的當責紀錄寫入），等系統管理員核准。
        return new UnattendedDecision(UnattendedResult.PairingRequested, NewlyPaired: false, label);
    }

    private bool TryRegisterPairingLocked(UnattendedConfig config, string fingerprint, string label, DateTimeOffset now)
    {
        if (AccessLocked() != UnattendedAccess.Editable) return false;
        try
        {
            SaveLocked(config with
            {
                Paired = [.. config.Paired, new PairedController { Fingerprint = fingerprint, Label = label, PairedAt = now }],
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>讀回最近的無人值守連線紀錄（最新在前），供被控端設定視窗顯示當責資訊。</summary>
    public IReadOnlyList<UnattendedAuditEntry> RecentConnections(int max) => _audit.Recent(max);

    /// <summary>
    /// 等核准的配對要求（最新在前，同一台只列一次）：開放配對期間帶著正確密碼連來、但因設定已鎖定而沒能直接配對的控制端。
    /// <para>
    /// 這份清單取自連線紀錄，而鎖定後登入的帳號仍可以在紀錄檔後面附加內容，所以清單本身不能當作憑據：
    /// 核准前要由系統管理員核對識別碼（和對方畫面上顯示的相同才核准）。核准只是配對，連線仍要固定密碼。
    /// </para>
    /// </summary>
    public IReadOnlyList<PendingPairing> PendingPairings()
    {
        lock (_lock)
        {
            RefreshLocked();
            return PendingLocked();
        }
    }

    private List<PendingPairing> PendingLocked()
    {
        // 設定檔沒有被採用時，同一個資料夾裡的紀錄也不拿來列配對要求。
        if (_stamp.Exists && _trust == ConfigTrust.Untrusted) return [];

        DateTimeOffset now = _time.GetUtcNow();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<PendingPairing>();
        foreach (UnattendedAuditEntry entry in _audit.Recent(PendingScan))
        {
            bool dismissal = entry.Result == UnattendedAudit.PairingDismissed;
            if (!dismissal && entry.Result != nameof(UnattendedResult.PairingRequested)) continue;
            if (now - entry.Utc > PairingRequestLifetime || entry.Utc - now > ClockTolerance) continue;
            // 由新到舊：同一台只看最新的一筆；最新的一筆是「不核准」時，那台之前的要求都不再列出。
            if (!IsFingerprint(entry.Fingerprint) || !seen.Add(entry.Fingerprint)) continue;
            if (dismissal) continue;
            if (_config.Paired.Any(p => SameFingerprint(p.Fingerprint, entry.Fingerprint))) continue;
            result.Add(new PendingPairing(entry.Fingerprint, entry.Label, entry.Utc));
        }
        return result;
    }

    /// <summary>核准一筆配對要求，把那台控制端加進已配對清單。</summary>
    public void ApprovePairing(string fingerprint)
    {
        lock (_lock)
        {
            RefreshLocked();
            PendingPairing pending = PendingLocked().FirstOrDefault(p => SameFingerprint(p.Fingerprint, fingerprint))
                ?? throw new InvalidOperationException("找不到這筆配對要求，可能已經過期或已經配對。");
            DateTimeOffset now = _time.GetUtcNow();
            MutateLocked(config => config with
            {
                Paired =
                [
                    .. config.Paired.Where(p => !SameFingerprint(p.Fingerprint, pending.Fingerprint)),
                    new PairedController { Fingerprint = pending.Fingerprint, Label = pending.Label, PairedAt = now },
                ],
            });
        }
    }

    /// <summary>
    /// 不核准一筆配對要求：從等待清單拿掉並留下紀錄。那台電腦之後在開放配對期間再連，會再出現一筆新的要求。
    /// </summary>
    public void DismissPairing(string fingerprint)
    {
        lock (_lock)
        {
            RefreshLocked();
            if (AccessLocked() != UnattendedAccess.Editable)
                throw new UnauthorizedAccessException("設定已鎖定，配對要求要由系統管理員處理。");
            PendingPairing? pending = PendingLocked().FirstOrDefault(p => SameFingerprint(p.Fingerprint, fingerprint));
            if (pending is null) return;
            _audit.Record(new UnattendedAuditEntry
            {
                Utc = _time.GetUtcNow(),
                Result = UnattendedAudit.PairingDismissed,
                Label = pending.Label,
                Fingerprint = pending.Fingerprint,
            });
        }
    }

    /// <summary>
    /// 連線紀錄是否已經滿了（到上限後不再寫，等系統管理員整理）。滿了之後的連線沒有留下紀錄，畫面要提醒。
    /// </summary>
    public bool RecordFull
    {
        get
        {
            try
            {
                var file = new FileInfo(_auditPath);
                return file.Exists && file.Length >= UnattendedAudit.HardCapBytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 系統管理員開啟設定時順手維護已鎖定的設定資料夾：重新套用鎖定的權限，紀錄檔太大時只留最後一段
    /// （鎖定後被控端只能附加，整理要靠系統管理員）。沒有提權、或設定還沒鎖定時不做事。
    /// </summary>
    public void MaintainIfAdministrator()
    {
        lock (_lock)
        {
            RefreshLocked();
            if (!_protection.CanLock(_path) || !_stamp.Exists || _trust != ConfigTrust.Administrators) return;
            try
            {
                _protection.Lock(_path, _auditPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 維護失敗不影響開啟設定；下次存檔時還會再做一次。
            }
        }
    }

    /// <summary>當責紀錄預設和設定檔放同一層、以設定檔名衍生（unattended.json → unattended-access.log）。</summary>
    private static string DefaultAuditPath(string configPath)
    {
        string full = Path.GetFullPath(configPath);
        string dir = Path.GetDirectoryName(full) ?? ".";
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + "-access.log");
    }

    /// <summary>設定固定密碼（存雜湊）。空字串代表清除密碼。太弱的密碼會丟 <see cref="ArgumentException"/>（訊息可直接給人看）。</summary>
    public void SetPassword(string? password)
    {
        if (!string.IsNullOrEmpty(password) && UnattendedCredential.Weakness(password) is { } weakness)
            throw new ArgumentException(weakness);
        lock (_lock)
            MutateLocked(config => config with
            {
                PasswordHash = string.IsNullOrEmpty(password) ? null : UnattendedCredential.Hash(password),
            });
    }

    public void SetEnabled(bool enabled) { lock (_lock) MutateLocked(config => config with { Enabled = enabled }); }

    public void SetComputerKind(ComputerKind kind) { lock (_lock) MutateLocked(config => config with { ComputerKind = kind }); }

    /// <summary>開放配對一段時間（預設 <see cref="PairingWindow"/>），時間到自動關閉。</summary>
    public void OpenPairing(TimeSpan? duration = null)
    {
        lock (_lock)
        {
            DateTimeOffset until = _time.GetUtcNow() + (duration ?? PairingWindow);
            MutateLocked(config => config with { PairingOpenUntil = until });
        }
    }

    public void ClosePairing() { lock (_lock) MutateLocked(config => config with { PairingOpenUntil = null }); }

    /// <summary>移除一台已配對的控制端（之後它要再連就得重新配對）。</summary>
    public void RemovePaired(string fingerprint)
    {
        lock (_lock)
        {
            RefreshLocked();
            if (_config.Paired.Any(p => SameFingerprint(p.Fingerprint, fingerprint)))
                MutateLocked(config => config with
                {
                    Paired = config.Paired.Where(p => !SameFingerprint(p.Fingerprint, fingerprint)).ToList(),
                });
        }
    }

    public void ClearPaired() { lock (_lock) MutateLocked(config => config with { Paired = [] }); }

    /// <summary>
    /// 系統管理員接管並鎖定設定：之後只有系統管理員能更改設定與核准配對。
    /// 既有設定如果是目前帳號建立的，開關、電腦類型與已配對清單會沿用；固定密碼一律重新設定
    /// （接管前的密碼雜湊可能被一般帳號換過，不沿用）。既有設定不可信時整份重來。
    /// </summary>
    public void LockForAdministrators(string password)
    {
        if (UnattendedCredential.Weakness(password) is { } weakness) throw new ArgumentException(weakness);
        lock (_lock)
        {
            if (!_protection.CanLock(_path))
                throw new UnauthorizedAccessException("鎖定設定需要系統管理員權限。");
            RefreshLocked();
            SaveLocked(_config with { PasswordHash = UnattendedCredential.Hash(password), PairingOpenUntil = null });
        }
    }

    private UnattendedAccess AccessLocked()
    {
        bool exists = _stamp.Exists;
        if (_protection.CanLock(_path))
            return exists && _trust != ConfigTrust.Administrators ? UnattendedAccess.TakeoverRequired : UnattendedAccess.Editable;
        if (exists && _trust == ConfigTrust.Untrusted) return UnattendedAccess.Untrusted;
        return _canReplace ? UnattendedAccess.Editable : UnattendedAccess.ReadOnly;
    }

    /// <summary>以最新的設定檔內容為底套用一個變更並存檔（持有 <c>_lock</c> 時呼叫）。</summary>
    private void MutateLocked(Func<UnattendedConfig, UnattendedConfig> change)
    {
        RefreshLocked();
        switch (AccessLocked())
        {
            case UnattendedAccess.Untrusted:
                throw new UnauthorizedAccessException("這份設定不是由系統管理員或目前的帳號建立的，要由系統管理員接管後才能更改。");
            case UnattendedAccess.TakeoverRequired:
                throw new UnauthorizedAccessException("要先把設定鎖定為由系統管理員管理，才能在這裡更改。");
        }
        SaveLocked(change(_config));
    }

    /// <summary>存檔：先寫暫存檔再取代，避免寫到一半壞檔；寫不進去（沒有權限）會丟例外。</summary>
    private void SaveLocked(UnattendedConfig config)
    {
        string dir = Path.GetDirectoryName(_path) ?? ".";
        Directory.CreateDirectory(dir);

        // 系統管理員存檔時一律把設定資料夾鎖起來，之後一般帳號只能讀。
        bool locking = _protection.CanLock(_path);
        if (locking) _protection.Lock(_path, _auditPath);

        // 每次用新的暫存檔名、寫好再取代：既有設定檔不管是誰建的、誰還開著，都不會被沿用。
        string tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(config, Json));
            if (locking) _protection.Seal(tmp);
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }

        LoadLocked();
        Changed?.Invoke();
    }

    /// <summary>設定檔被別的程序改過（例如系統管理員在另一個視窗存檔）就重新讀取。</summary>
    private void RefreshLocked()
    {
        if (!_retryLoad && FileStamp.Read(_path) == _stamp) return;

        var before = (_json, _stamp.Exists, _trust, _canReplace);
        LoadLocked();
        if (before != (_json, _stamp.Exists, _trust, _canReplace)) Changed?.Invoke();
    }

    private void LoadLocked()
    {
        _stamp = FileStamp.Read(_path);
        _retryLoad = false;
        _json = null;
        _trust = ConfigTrust.Untrusted;
        if (_stamp.Exists)
        {
            try
            {
                // 不可信的設定檔連內容都不讀：當作還沒設定（不開放無人值守連線，安全的預設）。
                _trust = _protection.Read(_path, out _json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 暫時開不了（例如別的程序正好在存檔）：這次先當作沒有設定，下次存取時再試，不要一直卡在關閉。
                _retryLoad = true;
            }
        }
        _config = _json is null ? new UnattendedConfig() : Parse(_json);
        _canReplace = _protection.CanLock(_path) || _protection.CanReplace(_path);
    }

    private static UnattendedConfig Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<UnattendedConfig>(json, Json) ?? new UnattendedConfig();
        }
        catch (JsonException)
        {
            // 壞檔：當作還沒設定。
            return new UnattendedConfig();
        }
    }

    private static bool SameFingerprint(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsFingerprint(string text) => text.Length == 64 && text.All(Uri.IsHexDigit);

    /// <summary>用來察覺設定檔被換過：存在與否、最後寫入時間、大小。</summary>
    private readonly record struct FileStamp(bool Exists, DateTime LastWriteUtc, long Length)
    {
        public static FileStamp Read(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new FileStamp(true, info.LastWriteTimeUtc, info.Length) : default;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return default;
            }
        }
    }
}
