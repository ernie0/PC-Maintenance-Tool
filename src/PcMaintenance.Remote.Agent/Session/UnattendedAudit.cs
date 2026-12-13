using System.Text.Json;
using System.Text.Json.Serialization;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>一筆無人值守連線嘗試的紀錄（本機當責用）。</summary>
public sealed record UnattendedAuditEntry
{
    /// <summary>嘗試發生的時間（UTC）。</summary>
    public DateTimeOffset Utc { get; init; }

    /// <summary>判定結果（<see cref="UnattendedResult"/> 名稱，例如 Accepted、WrongPassword）。</summary>
    public string Result { get; init; } = "";

    /// <summary>控制端顯示名稱（配對當下填的名稱；密碼或簽章就錯時可能為空）。</summary>
    public string Label { get; init; } = "";

    /// <summary>控制端身分指紋（公鑰 SHA-256 十六進位；簽章驗不過時為空）。公鑰雜湊不是祕密。</summary>
    public string Fingerprint { get; init; } = "";

    /// <summary>這次是否首次把這台控制端登錄為已配對。</summary>
    public bool NewlyPaired { get; init; }
}

/// <summary>無人值守連線的本機當責紀錄。</summary>
public interface IUnattendedAudit
{
    /// <summary>記一筆連線嘗試。寫檔失敗不得影響連線（吞 IO 例外）。</summary>
    void Record(UnattendedAuditEntry entry);

    /// <summary>讀回最近的紀錄（最新在前，最多 <paramref name="max"/> 筆）。讀不到回空清單。</summary>
    IReadOnlyList<UnattendedAuditEntry> Recent(int max);
}

/// <summary>
/// 把無人值守連線嘗試寫成附加式 JSON Lines（每行一筆），和伺服器端 <c>AuditLog</c> 同一套作法。
/// 區網直連不經伺服器、沒有人工按「允許」，所以在被控端本機留一份「誰、何時、結果」的當責紀錄；
/// 連線被接受或被拒（密碼錯、未配對、簽章不符）都會記，方便事後查無人電腦被連線的情形。
/// 寫檔失敗一律吞掉——紀錄壞了也不能讓連線掛掉。
/// </summary>
public sealed class UnattendedAudit : IUnattendedAudit
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _path;
    private readonly object _lock = new();

    public UnattendedAudit(string path) => _path = path;

    public void Record(UnattendedAuditEntry entry)
    {
        try
        {
            string line = JsonSerializer.Serialize(entry, Json);
            lock (_lock)
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(_path, line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    public IReadOnlyList<UnattendedAuditEntry> Recent(int max)
    {
        if (max <= 0) return [];
        try
        {
            string[] lines;
            lock (_lock)
            {
                if (!File.Exists(_path)) return [];
                lines = File.ReadAllLines(_path);
            }

            var result = new List<UnattendedAuditEntry>(Math.Min(max, lines.Length));
            // 由新到舊，最多 max 筆。
            for (int i = lines.Length - 1; i >= 0 && result.Count < max; i--)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                try
                {
                    if (JsonSerializer.Deserialize<UnattendedAuditEntry>(lines[i], Json) is { } entry)
                        result.Add(entry);
                }
                catch (JsonException)
                {
                    // 壞掉的一行跳過，不影響其餘紀錄。
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
