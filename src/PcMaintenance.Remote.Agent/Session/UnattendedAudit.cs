using System.Security.AccessControl;
using System.Text.Json;
using System.Text.Json.Serialization;
using TextEncoding = System.Text.Encoding; // 這個專案有 PcMaintenance.Remote.Agent.Encoding 命名空間，避開同名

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

    /// <summary>這一筆之前，有多少筆嘗試（被拒的、太密集的配對要求）因為太密集或紀錄已滿而沒有寫進來。</summary>
    public int Suppressed { get; init; }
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
/// <para>
/// 只用「附加」權限開檔：設定被系統管理員鎖定後，一般帳號對紀錄檔只有附加權，記得進去但改不了、刪不掉。
/// 連得到這台的人都能製造被拒的嘗試，所以被拒的紀錄有流量限制與大小上限，不讓人把磁碟寫滿或把紀錄洗掉；
/// 配對要求另外算額度（不會被陌生人的嘗試擠掉）；被接受的連線不受流量限制。
/// </para>
/// </summary>
public sealed class UnattendedAudit : IUnattendedAudit
{
    /// <summary>紀錄裡「系統管理員沒有核准某筆配對要求」的結果名稱（不是連線判定，所以不在 <see cref="UnattendedResult"/> 裡）。</summary>
    public const string PairingDismissed = "PairingDismissed";

    /// <summary>被拒的嘗試：最多連續記這麼多筆，之後每 <see cref="RejectedRefill"/> 才再記一筆。</summary>
    public const int RejectedBurst = 20;
    public static readonly TimeSpan RejectedRefill = TimeSpan.FromSeconds(30);

    /// <summary>配對要求：最多連續記這麼多筆，之後每 <see cref="RequestRefill"/> 才再記一筆。</summary>
    public const int RequestBurst = 10;
    public static readonly TimeSpan RequestRefill = TimeSpan.FromSeconds(30);

    /// <summary>紀錄檔到這個大小就不再記被拒的嘗試與配對要求。</summary>
    public const long RejectedCapBytes = 2 * 1024 * 1024;

    /// <summary>紀錄檔到這個大小就完全不再寫（等有權限的人整理）。</summary>
    public const long HardCapBytes = 4 * 1024 * 1024;

    /// <summary>整理時保留的最後一段。</summary>
    internal const int TrimKeepBytes = 256 * 1024;

    /// <summary>讀「最近的紀錄」時只看檔尾這一段，檔案再大也不整個讀進來。</summary>
    private const int RecentTailBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Allowance _rejected;
    private readonly Allowance _requests;
    private int _suppressed;

    public UnattendedAudit(string path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        DateTimeOffset now = _time.GetUtcNow();
        _rejected = new Allowance(RejectedBurst, RejectedRefill, now);
        _requests = new Allowance(RequestBurst, RequestRefill, now);
    }

    public void Record(UnattendedAuditEntry entry)
    {
        try
        {
            lock (_lock)
            {
                // 被接受的連線、系統管理員對配對要求的處理：一律記（只受整體大小上限）。其餘各有額度。
                Allowance? limited = entry.Result switch
                {
                    nameof(UnattendedResult.Accepted) or PairingDismissed => null,
                    nameof(UnattendedResult.PairingRequested) => _requests,
                    _ => _rejected,
                };
                if (limited is not null && !limited.Take(_time.GetUtcNow())) { _suppressed++; return; }

                long size = File.Exists(_path) ? new FileInfo(_path).Length : 0;
                if (size >= HardCapBytes || (limited is not null && size >= RejectedCapBytes)) { _suppressed++; return; }

                if (_suppressed > 0) entry = entry with { Suppressed = _suppressed };
                byte[] line = TextEncoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Json) + "\n");

                string? dir = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // 只要求「附加」權限（不要求一般的寫入權），一次寫完一行：鎖定後的紀錄檔也寫得進去，
                // 多個程序同時寫也不會互相蓋掉。
                using (FileStream stream = new FileInfo(_path).Create(FileMode.Append, FileSystemRights.AppendData,
                           FileShare.ReadWrite, 1, FileOptions.None, null!))
                {
                    stream.Write(line, 0, line.Length);
                }
                _suppressed = 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    /// <summary>寫入額度：一開始有 burst 筆，用掉後每隔 refill 補一筆（持有 <c>_lock</c> 時使用）。</summary>
    private sealed class Allowance(int burst, TimeSpan refill, DateTimeOffset now)
    {
        private double _tokens = burst;
        private DateTimeOffset _asOf = now;

        /// <summary>用掉一個額度；沒有額度時回 false。</summary>
        public bool Take(DateTimeOffset at)
        {
            double refilled = (at - _asOf) / refill;
            if (refilled > 0)
            {
                _tokens = Math.Min(burst, _tokens + refilled);
                _asOf = at;
            }
            if (_tokens < 1) return false;
            _tokens -= 1;
            return true;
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
                lines = TextEncoding.UTF8.GetString(ReadTail(_path, RecentTailBytes)).Split('\n');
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

    /// <summary>
    /// 紀錄檔太大時只留最後一段（有寫入權的人才做得到；設定被鎖定後由系統管理員存檔時處理）。失敗就算了。
    /// </summary>
    public void TrimIfLarge(long threshold = WindowsUnattendedProtection.AuditTrimThreshold)
    {
        try
        {
            lock (_lock)
            {
                if (!File.Exists(_path) || new FileInfo(_path).Length <= threshold) return;
                byte[] keep = ReadTail(_path, TrimKeepBytes);
                string fresh = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(fresh, keep);
                    File.Move(fresh, _path, overwrite: true);
                }
                catch
                {
                    try { File.Delete(fresh); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 讀檔尾最多 <paramref name="maxBytes"/> 位元組；不是從檔頭開始讀時，丟掉第一個不完整的行。
    /// 別的程序正在附加時也讀得到。
    /// </summary>
    internal static byte[] ReadTail(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long start = Math.Max(0, stream.Length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);
        byte[] buffer = new byte[stream.Length - start];
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0) break;
            read += n;
        }
        if (read < buffer.Length) Array.Resize(ref buffer, read);
        if (start == 0) return buffer;

        int firstNewline = Array.IndexOf(buffer, (byte)'\n');
        return firstNewline < 0 ? [] : buffer[(firstNewline + 1)..];
    }
}
