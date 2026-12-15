using System.Buffers.Binary;

namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>被控端目前的安全桌面狀態，控制端依此顯示說明。</summary>
public enum SecureDesktopState : byte
{
    /// <summary>一般桌面，照常看與操作。</summary>
    Normal = 0,

    /// <summary>對方正在顯示安全桌面（UAC、鎖定畫面），而且這邊可以看到並操作。</summary>
    Controllable = 1,

    /// <summary>對方沒有安裝「被控端服務」，安全桌面看不到。</summary>
    NoService = 2,

    /// <summary>對方的無人值守設定沒有由系統管理員鎖定，不開放安全桌面。</summary>
    NotLocked = 3,

    /// <summary>這台控制端不在對方（已鎖定）的已配對清單裡。</summary>
    NotPaired = 4,

    /// <summary>安全桌面程式暫時無法使用（啟動中、出錯等）。</summary>
    Unavailable = 5,

    /// <summary>不是直接連到這台電腦（經伺服器轉送、或經路由器轉接埠），不開放安全桌面。</summary>
    NotDirect = 6,
}

/// <summary>
/// <see cref="FrameType.SecureDesktop"/> 的編碼：[1 byte 種類][內容]。
/// 題目（被控端 → 控制端）：32 byte 一次性題目，由對方電腦以系統帳號執行的安全桌面程式產生。
/// 回覆（控制端 → 被控端）：[32 byte 題目][2 byte 大端公鑰長度][公鑰][2 byte 大端位址長度][控制端連到的 IP，UTF-8][簽章]。
/// 狀態（被控端 → 控制端）：[1 byte <see cref="SecureDesktopState"/>]。
/// Ctrl+Alt+Del（控制端 → 被控端）：沒有內容。
/// </summary>
public static class SecureDesktopProtocol
{
    public const int NonceLength = 32;

    public enum Kind : byte { Challenge = 1, Proof = 2, State = 3, SendSas = 4 }

    public static Kind? PeekKind(ReadOnlySpan<byte> payload) =>
        payload.Length >= 1 && Enum.IsDefined((Kind)payload[0]) ? (Kind)payload[0] : null;

    public static byte[] EncodeChallenge(ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length != NonceLength) throw new ArgumentException("題目長度不對", nameof(nonce));
        byte[] buffer = new byte[1 + NonceLength];
        buffer[0] = (byte)Kind.Challenge;
        nonce.CopyTo(buffer.AsSpan(1));
        return buffer;
    }

    public static bool TryDecodeChallenge(ReadOnlySpan<byte> payload, out byte[] nonce)
    {
        nonce = [];
        if (payload.Length != 1 + NonceLength || payload[0] != (byte)Kind.Challenge) return false;
        nonce = payload[1..].ToArray();
        return true;
    }

    public static byte[] EncodeProof(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> publicKey, string targetAddress, ReadOnlySpan<byte> signature)
    {
        if (nonce.Length != NonceLength) throw new ArgumentException("題目長度不對", nameof(nonce));
        byte[] target = System.Text.Encoding.UTF8.GetBytes(targetAddress);
        byte[] buffer = new byte[1 + NonceLength + 2 + publicKey.Length + 2 + target.Length + signature.Length];
        buffer[0] = (byte)Kind.Proof;
        nonce.CopyTo(buffer.AsSpan(1));
        int at = 1 + NonceLength;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(at), checked((ushort)publicKey.Length));
        publicKey.CopyTo(buffer.AsSpan(at += 2));
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(at += publicKey.Length), checked((ushort)target.Length));
        target.CopyTo(buffer.AsSpan(at += 2));
        signature.CopyTo(buffer.AsSpan(at + target.Length));
        return buffer;
    }

    public static bool TryDecodeProof(ReadOnlySpan<byte> payload, out byte[] nonce, out byte[] publicKey,
        out string targetAddress, out byte[] signature)
    {
        nonce = publicKey = signature = [];
        targetAddress = "";
        if (payload.Length < 3 + NonceLength || payload[0] != (byte)Kind.Proof) return false;
        int at = 1 + NonceLength;
        int keyLength = BinaryPrimitives.ReadUInt16BigEndian(payload[at..]);
        at += 2;
        if (keyLength == 0 || payload.Length < at + keyLength + 2) return false;
        var key = payload.Slice(at, keyLength);
        at += keyLength;
        int targetLength = BinaryPrimitives.ReadUInt16BigEndian(payload[at..]);
        at += 2;
        if (targetLength == 0 || payload.Length <= at + targetLength) return false; // 要有位址也要有簽章
        try { targetAddress = new System.Text.UTF8Encoding(false, true).GetString(payload.Slice(at, targetLength)); }
        catch (ArgumentException) { return false; }
        nonce = payload.Slice(1, NonceLength).ToArray();
        publicKey = key.ToArray();
        signature = payload[(at + targetLength)..].ToArray();
        return true;
    }

    public static byte[] EncodeState(SecureDesktopState state) => [(byte)Kind.State, (byte)state];

    public static bool TryDecodeState(ReadOnlySpan<byte> payload, out SecureDesktopState state)
    {
        state = SecureDesktopState.Normal;
        if (payload.Length != 2 || payload[0] != (byte)Kind.State || !Enum.IsDefined((SecureDesktopState)payload[1])) return false;
        state = (SecureDesktopState)payload[1];
        return true;
    }

    public static byte[] EncodeSendSas() => [(byte)Kind.SendSas];
}
