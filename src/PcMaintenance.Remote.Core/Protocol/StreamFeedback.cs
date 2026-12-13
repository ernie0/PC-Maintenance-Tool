using System.Buffers.Binary;

namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>被控端回報給控制端的連線品質。</summary>
/// <param name="RttMs">畫面送出到控制端回報解完的來回時間（毫秒），還沒量到時為 0。</param>
/// <param name="BitrateKbps">編碼器目前的位元率。</param>
/// <param name="FramesPerSecond">最近一秒送出的畫面張數；畫面沒變化時為 0。</param>
/// <param name="Reduced">是否因網路跟不上而自動降低了畫質。</param>
/// <param name="ScreenBlocked">
/// 被控端暫時擷取不到畫面：多半是對方出現了 UAC 權限確認視窗、鎖定畫面或登入畫面（一般權限的程式看不到這些安全桌面），
/// 被控端會一直重試，對方處理完就自動恢復。
/// </param>
public readonly record struct StreamStats(int RttMs, int BitrateKbps, int FramesPerSecond, bool Reduced, bool ScreenBlocked = false);

/// <summary>
/// <see cref="FrameType.VideoAck"/> 與 <see cref="FrameType.StreamStats"/> 的編碼。
/// 回報框：[8 byte 大端時間戳]，就是那張 <see cref="VideoPayload"/> 的時間戳。
/// 品質框：[1 byte 版本=1][2 byte 延遲][2 byte 位元率 kbps][1 byte 張數][1 byte 旗標：bit0 已降畫質、bit1 畫面暫時看不到]，數值都是大端、超出範圍就截到上限。
/// 舊版程式收到這兩種框會直接略過，所以新舊版可以互連，只是少了流量控制與品質顯示。
/// </summary>
public static class StreamFeedback
{
    private const byte StatsVersion = 1;

    /// <summary>
    /// 控制端一連上就送一個這個時間戳的回報，表示「我會回報」；被控端從第一張畫面起就照回報控制送出量，
    /// 不必等到第一張畫面送達（網路慢時第一張關鍵影格要好幾秒）才知道。畫面的時間戳都從 0 起算，不會撞到。
    /// </summary>
    public const long HelloTimestamp = -1;

    public static byte[] EncodeAck(long timestampTicks)
    {
        byte[] buffer = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buffer, timestampTicks);
        return buffer;
    }

    public static bool TryDecodeAck(ReadOnlySpan<byte> payload, out long timestampTicks)
    {
        timestampTicks = payload.Length >= 8 ? BinaryPrimitives.ReadInt64BigEndian(payload) : 0;
        return payload.Length >= 8;
    }

    public static byte[] EncodeStats(StreamStats stats)
    {
        byte[] buffer = new byte[7];
        buffer[0] = StatsVersion;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(1), (ushort)Math.Clamp(stats.RttMs, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(3), (ushort)Math.Clamp(stats.BitrateKbps, 0, ushort.MaxValue));
        buffer[5] = (byte)Math.Clamp(stats.FramesPerSecond, 0, byte.MaxValue);
        buffer[6] = (byte)((stats.Reduced ? 1 : 0) | (stats.ScreenBlocked ? 2 : 0));
        return buffer;
    }

    public static bool TryDecodeStats(ReadOnlySpan<byte> payload, out StreamStats stats)
    {
        stats = default;
        if (payload.Length < 7 || payload[0] != StatsVersion) return false;
        stats = new StreamStats(
            BinaryPrimitives.ReadUInt16BigEndian(payload[1..]),
            BinaryPrimitives.ReadUInt16BigEndian(payload[3..]),
            payload[5],
            (payload[6] & 1) != 0,
            (payload[6] & 2) != 0);
        return true;
    }
}
