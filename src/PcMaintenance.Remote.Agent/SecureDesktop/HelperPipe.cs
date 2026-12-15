using System.Buffers.Binary;

namespace PcMaintenance.Remote.Agent.SecureDesktop;

/// <summary>被控端與安全桌面程式之間的訊息種類。</summary>
public enum HelperMessage : byte
{
    /// <summary>安全桌面程式 → 被控端：[1 byte 是否安全桌面][1 byte <see cref="LeaseState"/>]。</summary>
    Status = 1,

    /// <summary>安全桌面程式 → 被控端：32 byte 一次性題目，要轉給控制端簽。</summary>
    Challenge = 2,

    /// <summary>被控端 → 安全桌面程式：控制端的簽章回覆（<see cref="Core.Protocol.SecureDesktopProtocol.EncodeProof"/> 的完整內容）。</summary>
    Proof = 3,

    /// <summary>安全桌面程式 → 被控端：[4 byte 寬][4 byte 高][NV12 畫面]，小端。</summary>
    Frame = 4,

    /// <summary>被控端 → 安全桌面程式：一筆輸入事件（<see cref="Core.Protocol.InputEvent.Encode"/>）。</summary>
    Input = 5,

    /// <summary>被控端 → 安全桌面程式：送出 Ctrl+Alt+Del。</summary>
    SendSas = 6,

    /// <summary>被控端 → 安全桌面程式：[4 byte 螢幕序號]，安全桌面擷取哪一個螢幕。</summary>
    Monitor = 7,
}

/// <summary>安全桌面的授權狀態。</summary>
public enum LeaseState : byte
{
    /// <summary>還沒驗證（剛連上、或授權到期正在重新驗證）。</summary>
    None = 0,
    Granted = 1,
    /// <summary>無人值守設定沒有由系統管理員鎖定。</summary>
    NotLocked = 2,
    /// <summary>控制端不在已鎖定的已配對清單。</summary>
    NotPaired = 3,
    /// <summary>簽章不對、題目過期或重複使用。</summary>
    BadProof = 4,
    /// <summary>控制端簽的 IP 不是這台電腦的（經伺服器轉送、經路由器轉接埠，或題目被轉送到別台）。</summary>
    NotThisComputer = 5,
}

/// <summary>本機通道的分框：[1 byte 種類][4 byte 小端長度][內容]。單一訊息上限 64 MB（4K 畫面約 12 MB）。</summary>
public static class HelperPipe
{
    public const int MaxPayload = 64 * 1024 * 1024;

    /// <summary>每個工作階段一個通道名稱，避免多使用者同時登入時互相干擾。</summary>
    public static string PipeName(int sessionId) => $"PcMaintRemoteAssist.SecureDesktop.{sessionId}";

    public static async Task WriteAsync(Stream stream, HelperMessage kind, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        byte[] header = new byte[5];
        header[0] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (payload.Length > 0) await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        // 不呼叫 FlushAsync：管道寫入直接進核心緩衝，而管道的 Flush 會等對方讀完，兩端同時寫時會互相卡住。
    }

    /// <summary>讀一則訊息；對方關閉時回傳 null。格式不對丟 <see cref="InvalidDataException"/>。</summary>
    public static async Task<(HelperMessage Kind, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[5];
        if (!await ReadExactlyAsync(stream, header, ct).ConfigureAwait(false)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 0 || length > MaxPayload) throw new InvalidDataException("訊息長度不對");
        byte[] payload = new byte[length];
        if (length > 0 && !await ReadExactlyAsync(stream, payload, ct).ConfigureAwait(false)) return null;
        return ((HelperMessage)header[0], payload);
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    public static byte[] EncodeStatus(bool secure, LeaseState lease) => [(byte)(secure ? 1 : 0), (byte)lease];

    public static bool TryDecodeStatus(ReadOnlySpan<byte> payload, out bool secure, out LeaseState lease)
    {
        secure = payload.Length == 2 && payload[0] == 1;
        lease = payload.Length == 2 && Enum.IsDefined((LeaseState)payload[1]) ? (LeaseState)payload[1] : LeaseState.None;
        return payload.Length == 2;
    }

    public static byte[] EncodeFrame(int width, int height, ReadOnlySpan<byte> nv12)
    {
        byte[] buffer = new byte[8 + nv12.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, width);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), height);
        nv12.CopyTo(buffer.AsSpan(8));
        return buffer;
    }

    public static bool TryDecodeFrame(byte[] payload, out int width, out int height, out ReadOnlyMemory<byte> nv12)
    {
        width = height = 0;
        nv12 = default;
        if (payload.Length < 8) return false;
        width = BinaryPrimitives.ReadInt32LittleEndian(payload);
        height = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4));
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0) return false;
        if (payload.Length - 8 != Capture.Nv12Converter.RequiredSize(width, height)) return false;
        nv12 = payload.AsMemory(8);
        return true;
    }

    public static byte[] EncodeInt(int value)
    {
        byte[] buffer = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        return buffer;
    }

    public static bool TryDecodeInt(ReadOnlySpan<byte> payload, out int value)
    {
        value = payload.Length == 4 ? BinaryPrimitives.ReadInt32LittleEndian(payload) : 0;
        return payload.Length == 4;
    }
}
