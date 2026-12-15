using System.Security.Cryptography;

namespace PcMaintenance.Remote.Core.Crypto;

/// <summary>
/// 控制端（電腦維護工具）的長期身分：一對 P-256 金鑰，私鑰只存在這台管理者電腦上。
/// 無人值守連線時，被控端用「已配對控制端的指紋清單」認得這台，控制端再用私鑰簽通道綁定值證明真的是它本人
/// （光知道固定密碼、或側錄到公鑰都不夠，還要能簽出對應這條連線的簽章）。
/// 和 <see cref="AdminIdentity"/> 不同：這裡沒有公司根憑證，是自持的裝置身分，給區網直連的無人值守用。
/// </summary>
public sealed class ControllerIdentity : IDisposable
{
    private readonly ECDsa _key;

    private ControllerIdentity(ECDsa key)
    {
        _key = key;
        PublicKey = key.ExportSubjectPublicKeyInfo();
        Fingerprint = SessionBinding.Fingerprint(PublicKey);
    }

    /// <summary>身分公鑰（SubjectPublicKeyInfo）。隨連線送給被控端，用來比對配對清單並驗章。</summary>
    public byte[] PublicKey { get; }

    /// <summary>身分指紋（公鑰 SHA-256 十六進位）。被控端的配對清單以此為鍵。</summary>
    public string Fingerprint { get; }

    /// <summary>用身分私鑰簽這條連線的通道綁定值。</summary>
    public byte[] SignChannel(byte[] channelBinding) => SessionBinding.SignChannel(_key, channelBinding);

    /// <summary>用身分私鑰簽對方安全桌面程式出的一次性題目與實際連到的 IP（見 <see cref="SessionBinding.SignSecureDesktop"/>）。</summary>
    public byte[] SignSecureDesktop(byte[] nonce, string targetAddress) => SessionBinding.SignSecureDesktop(_key, nonce, targetAddress);

    /// <summary>新建一組身分金鑰（不落檔）。</summary>
    public static ControllerIdentity Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>
    /// 從私鑰檔載入；沒有就新建並寫入。檔案內容是 PKCS#8 私鑰的原始位元組，放在管理者電腦的使用者設定夾。
    /// 讀檔內容壞掉時，當作沒有身分、重新建一組並覆寫。
    /// </summary>
    public static ControllerIdentity LoadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                byte[] pkcs8 = File.ReadAllBytes(path);
                var key = ECDsa.Create();
                key.ImportPkcs8PrivateKey(pkcs8, out _);
                CryptographicOperations.ZeroMemory(pkcs8);
                return new ControllerIdentity(key);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            // 壞檔或讀不到：往下走，重建一組。
        }

        var created = Create();
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] pkcs8 = created._key.ExportPkcs8PrivateKey();
            File.WriteAllBytes(path, pkcs8);
            CryptographicOperations.ZeroMemory(pkcs8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 寫不進去也還能用（只是下次要重配對），不讓它擋住連線。
        }
        return created;
    }

    public void Dispose() => _key.Dispose();
}
