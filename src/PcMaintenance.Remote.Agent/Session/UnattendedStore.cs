using System.Text.Json;
using System.Text.Json.Serialization;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>一次無人值守驗證的判定結果。</summary>
public enum UnattendedResult
{
    /// <summary>沒開無人值守，或還沒設固定密碼。</summary>
    Disabled,

    /// <summary>身分簽章驗不過（缺公鑰／簽章、或對不上這條連線）。</summary>
    SignatureInvalid,

    /// <summary>固定密碼錯誤。</summary>
    WrongPassword,

    /// <summary>身分與密碼都對，但這台控制端還沒配對、且沒開放配對。</summary>
    NotPaired,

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

    /// <summary>判斷一次無人值守連線要求；通過時可能順帶登錄配對、更新最後連線時間。</summary>
    UnattendedDecision Evaluate(DirectAuthRequest request, byte[] channelBinding);
}

/// <summary>
/// 無人值守設定的讀寫與判斷（整台電腦一份，存在 ProgramData）。執行緒安全。
/// 變更固定密碼、電腦類型、配對清單都經這裡，存檔用「先寫暫存再置換」避免寫到一半壞檔。
/// 變更固定密碼等設定需要寫入 ProgramData，通常要系統管理員；寫不進去會丟例外交給 UI 顯示。
/// </summary>
public sealed class UnattendedStore : IUnattendedAuthority
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly IUnattendedAudit _audit;
    private readonly object _lock = new();
    private UnattendedConfig _config;

    public UnattendedStore(string? path = null, TimeProvider? time = null, IUnattendedAudit? audit = null)
    {
        _path = path ?? DefaultPath;
        _time = time ?? TimeProvider.System;
        _audit = audit ?? new UnattendedAudit(DefaultAuditPath(_path));
        _config = Load(_path);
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

    /// <summary>設定有變動（本程序內的變更）時觸發，供 UI 更新顯示。</summary>
    public event Action? Changed;

    public UnattendedConfig Current { get { lock (_lock) return _config; } }

    public bool Ready => Current.Ready;

    public UnattendedDecision Evaluate(DirectAuthRequest request, byte[] channelBinding)
    {
        lock (_lock)
        {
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

        // 密碼先驗：沒有密碼的人連配對狀態都不該問出來。
        if (!UnattendedCredential.Verify(request.UnattendedPassword, config.PasswordHash))
            return new UnattendedDecision(UnattendedResult.WrongPassword);

        bool showIndicator = config.ComputerKind == ComputerKind.Employee;
        PairedController? existing = config.Paired.FirstOrDefault(p => SameFingerprint(p.Fingerprint, fp));

        if (existing is not null)
        {
            var updated = config.Paired
                .Select(p => SameFingerprint(p.Fingerprint, fp) ? p with { LastSeen = now } : p)
                .ToList();
            SaveLocked(config with { Paired = updated });
            label = existing.Label;
            return new UnattendedDecision(UnattendedResult.Accepted, NewlyPaired: false, existing.Label, showIndicator);
        }

        if (!config.AllowNewPairing)
            return new UnattendedDecision(UnattendedResult.NotPaired);

        label = string.IsNullOrWhiteSpace(request.AdminName) ? "（未命名的控制端）" : request.AdminName.Trim();
        var paired = new List<PairedController>(config.Paired)
        {
            new() { Fingerprint = fingerprint, Label = label, PairedAt = now, LastSeen = now },
        };
        SaveLocked(config with { Paired = paired });
        return new UnattendedDecision(UnattendedResult.Accepted, NewlyPaired: true, label, showIndicator);
    }

    /// <summary>讀回最近的無人值守連線紀錄（最新在前），供被控端設定視窗顯示當責資訊。</summary>
    public IReadOnlyList<UnattendedAuditEntry> RecentConnections(int max) => _audit.Recent(max);

    /// <summary>當責紀錄預設和設定檔放同一層、以設定檔名衍生（unattended.json → unattended-access.log）。</summary>
    private static string DefaultAuditPath(string configPath)
    {
        string full = Path.GetFullPath(configPath);
        string dir = Path.GetDirectoryName(full) ?? ".";
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + "-access.log");
    }

    /// <summary>設定固定密碼（存雜湊）。空字串代表清除密碼。需要能寫入設定檔。</summary>
    public void SetPassword(string? password)
    {
        lock (_lock)
            SaveLocked(_config with { PasswordHash = string.IsNullOrEmpty(password) ? null : UnattendedCredential.Hash(password) });
    }

    public void SetEnabled(bool enabled) { lock (_lock) SaveLocked(_config with { Enabled = enabled }); }

    public void SetComputerKind(ComputerKind kind) { lock (_lock) SaveLocked(_config with { ComputerKind = kind }); }

    public void SetAllowNewPairing(bool allow) { lock (_lock) SaveLocked(_config with { AllowNewPairing = allow }); }

    /// <summary>移除一台已配對的控制端（之後它要再連就得重新配對）。</summary>
    public void RemovePaired(string fingerprint)
    {
        lock (_lock)
        {
            var kept = _config.Paired.Where(p => !SameFingerprint(p.Fingerprint, fingerprint)).ToList();
            if (kept.Count != _config.Paired.Count) SaveLocked(_config with { Paired = kept });
        }
    }

    public void ClearPaired() { lock (_lock) SaveLocked(_config with { Paired = [] }); }

    private void SaveLocked(UnattendedConfig config)
    {
        _config = config;
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, Json));
        File.Move(tmp, _path, overwrite: true);
        Changed?.Invoke();
    }

    private static UnattendedConfig Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<UnattendedConfig>(File.ReadAllText(path), Json) ?? new UnattendedConfig();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 讀不到或壞檔：當作還沒設定（不開放無人值守連線，安全的預設）。
        }
        return new UnattendedConfig();
    }

    private static bool SameFingerprint(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
