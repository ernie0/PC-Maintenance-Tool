using System.Text.Json;

namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>被控端的基本資訊（<see cref="FrameType.AgentInfo"/>）。</summary>
/// <param name="Code">被控端視窗上的 9 碼代碼（沒有時為空字串）。</param>
/// <param name="Name">電腦名稱。</param>
/// <param name="MacAddresses">實體網路卡位址（12 碼十六進位、大寫、不含分隔符號），網路喚醒用。</param>
public sealed record AgentInfo(string Code, string Name, IReadOnlyList<string> MacAddresses);

/// <summary>
/// <see cref="FrameType.AgentInfo"/> 的編碼（UTF-8 JSON）。只在驗證通過後、加密連線內送出，
/// 區網搜尋的公開回應不帶網路卡位址。
/// </summary>
public static class AgentInfoProtocol
{
    private const int MaxMacs = 8;

    public static byte[] Encode(AgentInfo info) => JsonSerializer.SerializeToUtf8Bytes(info with
    {
        MacAddresses = info.MacAddresses.Where(WakeOnLan.IsValidMac).Take(MaxMacs).ToArray(),
    });

    public static bool TryDecode(ReadOnlySpan<byte> payload, out AgentInfo info)
    {
        info = new AgentInfo("", "", []);
        try
        {
            var decoded = JsonSerializer.Deserialize<AgentInfo>(payload);
            if (decoded is null) return false;
            info = decoded with
            {
                Code = decoded.Code ?? "",
                Name = decoded.Name ?? "",
                MacAddresses = (decoded.MacAddresses ?? []).Where(WakeOnLan.IsValidMac).Take(MaxMacs).ToArray(),
            };
            return true;
        }
        catch (JsonException) { return false; }
    }
}
