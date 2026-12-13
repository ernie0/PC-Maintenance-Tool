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

    /// <summary>固定密碼的最短長度。</summary>
    public const int MinimumLength = 8;

    /// <summary>
    /// 固定密碼夠不夠強：夠強回 null，否則回給使用者看的原因。
    /// 固定密碼不會自動換、又沒有人按「允許」把關，所以設定時就擋掉太短或太單純的密碼。
    /// </summary>
    public static string? Weakness(string? password)
    {
        if (string.IsNullOrEmpty(password)) return "請輸入密碼。";
        if (password.Length < MinimumLength) return $"密碼太短，至少要 {MinimumLength} 個字。";

        int kinds = (password.Any(char.IsLetter) ? 1 : 0)
                  + (password.Any(char.IsDigit) ? 1 : 0)
                  + (password.Any(c => !char.IsLetterOrDigit(c)) ? 1 : 0);
        if (kinds < 2) return "密碼太單純，請混用文字、數字、符號其中至少兩種。";
        if (password.Distinct().Count() < 5) return "密碼裡重複的字太多，請換一組不好猜的。";
        return null;
    }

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
