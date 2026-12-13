using System.Security.Cryptography;
using System.Text;

namespace PcMaintenance.Remote.Core.Crypto;

/// <summary>
/// 無人值守的固定密碼雜湊（PBKDF2-SHA256）。被控端只存這個字串、不存明文：
/// 設定檔外洩也還原不出密碼。驗證時以固定時間比較，避免時間側通道。
/// 格式：<c>pbkdf2$sha256$&lt;iterations&gt;$&lt;base64 salt&gt;$&lt;base64 hash&gt;</c>。
/// </summary>
public static class UnattendedCredential
{
    public const int DefaultIterations = 210_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const string Scheme = "pbkdf2$sha256$";

    /// <summary>把密碼雜湊成可存檔的字串。空字串視為無效。</summary>
    public static string Hash(string password, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashSize);
        return $"{Scheme}{iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>核對密碼與存檔的雜湊；格式錯、密碼空、對不上都回 false。</summary>
    public static bool Verify(string? password, string? stored)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(stored)) return false;
        if (!stored.StartsWith(Scheme, StringComparison.Ordinal)) return false;

        string[] parts = stored.Split('$');
        // ["pbkdf2", "sha256", iterations, salt, hash]
        if (parts.Length != 5) return false;
        if (!int.TryParse(parts[2], out int iterations) || iterations < 1000 || iterations > 10_000_000) return false;

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[3]);
            expected = Convert.FromBase64String(parts[4]);
        }
        catch (FormatException) { return false; }
        if (expected.Length == 0) return false;

        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
