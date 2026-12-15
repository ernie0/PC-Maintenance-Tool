namespace PcMaintenance.Remote.Agent.Session;

/// <summary>被控電腦類型，決定無人值守連線時要不要顯示提示。</summary>
public enum ComputerKind
{
    /// <summary>無人工地電腦：沒有人在電腦前，連線時不顯示提示。</summary>
    Unmanned,

    /// <summary>員工電腦：被連時顯示「正在被遠端」提示，讓現場的人知道。</summary>
    Employee,
}

/// <summary>一台已配對、可無人值守連入的控制端。</summary>
public sealed record PairedController
{
    /// <summary>控制端身分指紋（公鑰 SHA-256 十六進位）。配對清單以此為鍵。</summary>
    public required string Fingerprint { get; init; }

    /// <summary>顯示用名稱（配對當下控制端填的名稱）。</summary>
    public string Label { get; init; } = "";

    public DateTimeOffset PairedAt { get; init; }
}

/// <summary>
/// 無人值守連線設定（整台電腦共用，服務與使用者工作階段都讀同一份）。
/// 只存固定密碼的 PBKDF2 雜湊，不存明文。
/// </summary>
public sealed record UnattendedConfig
{
    /// <summary>有沒有開啟無人值守連線。關閉時一律回到「代碼＋一次性密碼＋允許」。</summary>
    public bool Enabled { get; init; }

    /// <summary>固定密碼的 PBKDF2 雜湊（<see cref="Core.Crypto.UnattendedCredential"/>）；沒設時為 null。</summary>
    public string? PasswordHash { get; init; }

    /// <summary>電腦類型，決定連線時要不要顯示提示。</summary>
    public ComputerKind ComputerKind { get; init; } = ComputerKind.Employee;

    /// <summary>
    /// 開放配對新的控制端到這個時間為止（null＝沒開放）。開放期間，帶對固定密碼、身分簽章正確、
    /// 但還沒配對過的控制端可以配對；時間到自動關閉，不會有人忘了關而一直開著。
    /// </summary>
    public DateTimeOffset? PairingOpenUntil { get; init; }

    /// <summary>已配對、可無人值守連入的控制端。</summary>
    public IReadOnlyList<PairedController> Paired { get; init; } = [];

    /// <summary>已設定固定密碼且已開啟。</summary>
    public bool Ready => Enabled && !string.IsNullOrEmpty(PasswordHash);

    /// <summary>此刻是否還在開放配對。</summary>
    public bool IsPairingOpen(DateTimeOffset now) => PairingOpenUntil is { } until && now < until;
}
