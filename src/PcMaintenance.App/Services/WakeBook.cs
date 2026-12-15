using System.IO;
using System.Text.Json;
using PcMaintenance.Remote.Core.Discovery;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.App.Services;

/// <summary>連過的一台電腦：代碼、名稱、網路卡位址（網路喚醒用）、最後用來連線的位址。</summary>
public sealed record WakeEntry(string Code, string Name, IReadOnlyList<string> MacAddresses, string? LastHost, DateTimeOffset SeenAt);

/// <summary>
/// 網路喚醒用的通訊錄：連上一台電腦時，它會在加密連線裡告訴這邊自己的代碼與網路卡位址，記在這台的使用者設定資料夾，
/// 之後對方關機或睡眠時，輸入代碼（或 IP）就能送出喚醒封包。只留最近 200 台。
/// </summary>
public sealed class WakeBook(string? path = null)
{
    private const int MaxEntries = 200;
    private readonly string _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcMaintenance", "remote-wake.json");
    private readonly object _lock = new();

    public void Remember(AgentInfo info, string? host)
    {
        string code = LanDiscoveryProtocol.NormalizeCode(info.Code);
        if (info.MacAddresses.Count == 0 || (code.Length == 0 && string.IsNullOrWhiteSpace(host))) return;
        lock (_lock)
        {
            var entries = Load();
            entries.RemoveAll(e => (code.Length > 0 && e.Code == code) || (!string.IsNullOrWhiteSpace(host) && e.LastHost == host));
            entries.Insert(0, new WakeEntry(code, info.Name, info.MacAddresses, host, DateTimeOffset.UtcNow));
            Save(entries.Take(MaxEntries).ToList());
        }
    }

    /// <summary>用代碼（優先）或 IP 找連過的電腦。</summary>
    public WakeEntry? Find(string? code, string? host)
    {
        string normalized = LanDiscoveryProtocol.NormalizeCode(code ?? "");
        lock (_lock)
        {
            var entries = Load();
            return (normalized.Length > 0 ? entries.FirstOrDefault(e => e.Code == normalized) : null)
                ?? (!string.IsNullOrWhiteSpace(host) ? entries.FirstOrDefault(e => e.LastHost == host.Trim()) : null);
        }
    }

    private List<WakeEntry> Load()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<List<WakeEntry>>(File.ReadAllText(_path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void Save(List<WakeEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(entries));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 存不了只是下次不能喚醒 */ }
    }
}
