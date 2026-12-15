using System.Security.Cryptography;
using System.Text;

namespace PcMaintenance.Remote.Core.Crypto;

/// <summary>
/// 把一次連線的臨時公鑰綁到管理者長期身分上的簽章：控制端用身分私鑰簽
/// (requestId‖臨時公鑰)，被控端用憑證裡的身分公鑰驗。這樣光有一張被側錄的憑證不能冒用——
/// 還要能簽出對應這次連線的簽章，才證明真的握有身分私鑰。配對與隱藏模式都靠它確認是同一位管理者。
/// </summary>
public static class SessionBinding
{
    public static byte[] Sign(ECDsa identityPrivate, string requestId, byte[] controllerPublicKey) =>
        identityPrivate.SignData(Compose(requestId, controllerPublicKey), HashAlgorithmName.SHA256);

    public static bool Verify(byte[] adminPublicKey, string requestId, byte[] controllerPublicKey, byte[] signature)
    {
        using var ec = ECDsa.Create();
        try
        {
            ec.ImportSubjectPublicKeyInfo(adminPublicKey, out _);
            return ec.VerifyData(Compose(requestId, controllerPublicKey), signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException) { return false; }
    }

    /// <summary>管理者身分的穩定指紋（身分公鑰的 SHA-256 十六進位）。配對清單以此為鍵。</summary>
    public static string Fingerprint(byte[] adminPublicKey) =>
        Convert.ToHexString(SHA256.HashData(adminPublicKey));

    /// <summary>
    /// 給人核對用的短識別碼（指紋前 12 碼，XXXX-XXXX-XXXX）。兩邊畫面各顯示一次，方便確認是不是同一台；
    /// 只供人辨認，程式比對身分一律用完整指紋。
    /// </summary>
    public static string ShortId(string fingerprint)
    {
        string hex = fingerprint.ToUpperInvariant();
        return hex.Length >= 12 ? $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}" : hex;
    }

    /// <summary>
    /// 無人值守用：控制端用身分私鑰簽這條連線的通道綁定值（見 <see cref="SessionKeys.ChannelBinding"/>）。
    /// 加一段固定前綴做網域分隔，和 <see cref="Sign"/> 的用途區分開，簽章不會互相挪用。
    /// </summary>
    public static byte[] SignChannel(ECDsa identityPrivate, byte[] channelBinding) =>
        identityPrivate.SignData(ComposeChannel(channelBinding), HashAlgorithmName.SHA256);

    /// <summary>被控端用送來的身分公鑰驗證通道綁定簽章；公鑰格式錯或驗不過都回 false。</summary>
    public static bool VerifyChannel(byte[] identityPublicKey, byte[] channelBinding, byte[] signature)
    {
        using var ec = ECDsa.Create();
        try
        {
            ec.ImportSubjectPublicKeyInfo(identityPublicKey, out _);
            return ec.VerifyData(ComposeChannel(channelBinding), signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException) { return false; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// 安全桌面用：控制端用身分私鑰簽「對方電腦安全桌面程式出的一次性題目＋控制端實際連到的 IP」。
    /// 前綴和 <see cref="SignChannel"/> 不同，連線用的簽章拿不來開安全桌面，反之亦然。
    /// 簽進 IP 是為了擋轉送：別台電腦把這台的題目轉給控制端簽，簽到的會是那台的 IP，這台的安全桌面程式不會接受。
    /// </summary>
    public static byte[] SignSecureDesktop(ECDsa identityPrivate, byte[] nonce, string targetAddress) =>
        identityPrivate.SignData(ComposeSecureDesktop(nonce, targetAddress), HashAlgorithmName.SHA256);

    /// <summary>安全桌面程式驗證題目簽章；公鑰格式錯或驗不過都回 false。</summary>
    public static bool VerifySecureDesktop(byte[] identityPublicKey, byte[] nonce, string targetAddress, byte[] signature)
    {
        using var ec = ECDsa.Create();
        try
        {
            ec.ImportSubjectPublicKeyInfo(identityPublicKey, out _);
            return ec.VerifyData(ComposeSecureDesktop(nonce, targetAddress), signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static readonly byte[] ChannelPrefix = Encoding.UTF8.GetBytes("pcm-remote-unattended-v1\n");
    private static readonly byte[] SecureDesktopPrefix = Encoding.UTF8.GetBytes("pcm-remote-secure-desktop-v1\n");

    private static byte[] ComposeChannel(byte[] channelBinding) => Prefixed(ChannelPrefix, channelBinding);

    private static byte[] ComposeSecureDesktop(byte[] nonce, string targetAddress) =>
        Prefixed(SecureDesktopPrefix, [.. nonce, .. Encoding.UTF8.GetBytes("\n" + targetAddress)]);

    private static byte[] Prefixed(byte[] prefix, byte[] data)
    {
        byte[] buffer = new byte[prefix.Length + data.Length];
        prefix.CopyTo(buffer, 0);
        data.CopyTo(buffer, prefix.Length);
        return buffer;
    }

    private static byte[] Compose(string requestId, byte[] controllerPublicKey)
    {
        byte[] id = Encoding.UTF8.GetBytes(requestId);
        byte[] buffer = new byte[id.Length + controllerPublicKey.Length];
        id.CopyTo(buffer, 0);
        controllerPublicKey.CopyTo(buffer, id.Length);
        return buffer;
    }
}

/// <summary>
/// 控制端的管理者身分：長期身分私鑰加上公司根金鑰簽發的憑證。連線時附上憑證並簽這次連線的綁定值。
/// 私鑰只在這台管理者電腦上，不進 repo、不上伺服器。
/// </summary>
public sealed class AdminIdentity : IDisposable
{
    private readonly ECDsa _key;

    private AdminIdentity(ECDsa key, SignedAdminCertificate certificate)
    {
        _key = key;
        Certificate = certificate;
    }

    public SignedAdminCertificate Certificate { get; }

    public string Fingerprint => SessionBinding.Fingerprint(Certificate.Certificate.AdminPublicKey);

    /// <summary>用身分私鑰與其憑證組出一個身分（私鑰公鑰要和憑證內的身分公鑰相符）。</summary>
    public static AdminIdentity FromPrivateKey(byte[] pkcs8Private, SignedAdminCertificate certificate)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8Private, out _);
        return new AdminIdentity(key, certificate);
    }

    /// <summary>新建一對身分金鑰，並用公司根金鑰簽發憑證（簽發流程用；平時私鑰在管理者端）。</summary>
    public static (byte[] Pkcs8Private, byte[] PublicKey) CreateKeyPair()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ec.ExportPkcs8PrivateKey(), ec.ExportSubjectPublicKeyInfo());
    }

    public byte[] SignBinding(string requestId, byte[] controllerPublicKey) =>
        SessionBinding.Sign(_key, requestId, controllerPublicKey);

    public void Dispose() => _key.Dispose();
}
