using System.Text;
using System.Text.Json;

namespace PcMaintenance.Remote.Core.Discovery;

/// <summary>被控端在區網上對搜尋的回應內容。</summary>
public sealed record LanAgentInfo
{
    /// <summary>9 碼電腦代碼（只有數字）。</summary>
    public required string Code { get; init; }
    public required string Name { get; init; }
    /// <summary>被控端等待連線的 TCP port。</summary>
    public required int Port { get; init; }
    public string Version { get; init; } = "";
}

/// <summary>
/// 區網搜尋被控端的 UDP 封包格式。控制端廣播查詢（可指定代碼），被控端以單點回覆自己的代碼、名稱與 port。
/// 兩種封包都是固定前綴＋JSON，前綴不符的封包一律略過；代碼不是祕密，連線仍要密碼與對方同意。
/// </summary>
public static class LanDiscoveryProtocol
{
    public const int DefaultPort = 18011;
    public const int CodeLength = 9;
    private const int MaxPacket = 1024;
    private const int MaxNameLength = 64;

    private static readonly byte[] QueryMagic = "PCMR?1"u8.ToArray();
    private static readonly byte[] ReplyMagic = "PCMR!1"u8.ToArray();
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record QueryBody(string? Code);

    /// <summary>查詢封包。code 為 null 表示請所有被控端回應（列出區網上的電腦）。</summary>
    public static byte[] EncodeQuery(string? code) =>
        WithMagic(QueryMagic, JsonSerializer.SerializeToUtf8Bytes(new QueryBody(code is null ? null : NormalizeCode(code)), Options));

    public static bool TryDecodeQuery(ReadOnlySpan<byte> packet, out string? code)
    {
        code = null;
        if (!TryStrip(packet, QueryMagic, out var json)) return false;
        try
        {
            var body = JsonSerializer.Deserialize<QueryBody>(json, Options);
            if (body is null) return false;
            if (body.Code is not null && !IsValidCode(body.Code)) return false;
            code = body.Code;
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static byte[] EncodeReply(LanAgentInfo info) =>
        WithMagic(ReplyMagic, JsonSerializer.SerializeToUtf8Bytes(info, Options));

    public static bool TryDecodeReply(ReadOnlySpan<byte> packet, out LanAgentInfo info)
    {
        info = null!;
        if (!TryStrip(packet, ReplyMagic, out var json)) return false;
        try
        {
            var decoded = JsonSerializer.Deserialize<LanAgentInfo>(json, Options);
            if (decoded is null || !IsValidCode(decoded.Code) || decoded.Port is < 1 or > 65535) return false;
            string name = decoded.Name.Trim();
            if (name.Length == 0) return false;
            info = decoded with { Name = name.Length > MaxNameLength ? name[..MaxNameLength] : name };
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>只留數字（使用者可能輸入空白或連字號，例如「123 456 789」）。</summary>
    public static string NormalizeCode(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
            if (c is >= '0' and <= '9') sb.Append(c);
        return sb.ToString();
    }

    public static bool IsValidCode(string? code) =>
        code is { Length: CodeLength } && code.All(c => c is >= '0' and <= '9');

    /// <summary>9 碼分成三組，方便念給對方聽：123 456 789。</summary>
    public static string FormatCode(string code) =>
        IsValidCode(code) ? $"{code[..3]} {code[3..6]} {code[6..]}" : code;

    private static byte[] WithMagic(byte[] magic, byte[] json)
    {
        byte[] packet = new byte[magic.Length + json.Length];
        magic.CopyTo(packet, 0);
        json.CopyTo(packet, magic.Length);
        return packet;
    }

    private static bool TryStrip(ReadOnlySpan<byte> packet, byte[] magic, out ReadOnlySpan<byte> json)
    {
        json = default;
        if (packet.Length <= magic.Length || packet.Length > MaxPacket || !packet.StartsWith(magic)) return false;
        json = packet[magic.Length..];
        return true;
    }
}
