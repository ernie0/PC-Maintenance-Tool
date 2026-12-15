using System.Security.Cryptography;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.SecureDesktop;

/// <summary>安全桌面程式判斷授權時看的已配對清單。</summary>
public interface IPairedControllers
{
    /// <summary>無人值守設定是否由系統管理員鎖定（一般帳號改不動）。</summary>
    bool Locked { get; }

    bool IsPaired(string fingerprint);
}

/// <summary>從（以系統帳號讀取的）無人值守設定取已配對清單。</summary>
public sealed class StorePairedControllers(UnattendedStore store) : IPairedControllers
{
    public bool Locked => store.Locked;

    public bool IsPaired(string fingerprint) =>
        store.Current.Paired.Any(p => string.Equals(p.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 安全桌面的授權判斷（在對方電腦以系統帳號執行的安全桌面程式裡）。
/// 被控端本身以登入者權限執行，登入者帳號裡的任何程式都能假冒它；所以「能不能看、能不能操作安全桌面」
/// 不交給被控端決定，而是由這裡出一次性題目，要控制端用身分私鑰簽回來，再對照系統管理員鎖定的已配對清單。
/// 規則：設定必須已鎖定、控制端必須在已配對清單、簽章必須對應這次的題目（30 秒內、只能用一次），
/// 而且控制端簽進去的「實際連到的 IP」必須是這台電腦網卡上的位址（擋別台電腦把這裡的題目轉給控制端簽）。
/// 通過後授權 90 秒，期間會再出題續期；控制端被移出清單或設定被解除鎖定時立刻失效。
/// </summary>
public sealed class SecureDesktopGrant(IPairedControllers paired, Func<string, bool>? isLocalAddress = null, TimeProvider? time = null)
{
    private readonly Func<string, bool> _isLocalAddress = isLocalAddress ?? LocalAddresses.IsThisComputer;

    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LeaseLifetime = TimeSpan.FromSeconds(90);

    /// <summary>授權剩這麼多時間時就該出新題目續期。</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private byte[]? _nonce;
    private DateTimeOffset _nonceExpires;
    private DateTimeOffset _leaseUntil;
    private string? _leaseFingerprint;

    /// <summary>出一個新的一次性題目（之前沒用掉的題目作廢）。</summary>
    public byte[] NewChallenge()
    {
        lock (_lock)
        {
            _nonce = RandomNumberGenerator.GetBytes(SecureDesktopProtocol.NonceLength);
            _nonceExpires = _time.GetUtcNow() + ChallengeLifetime;
            return (byte[])_nonce.Clone();
        }
    }

    /// <summary>驗證控制端的回覆（<see cref="SecureDesktopProtocol.EncodeProof"/> 的內容）。不論結果，這次的題目都用掉了。</summary>
    public LeaseState Verify(ReadOnlySpan<byte> proof)
    {
        lock (_lock)
        {
            byte[]? expected = _nonce;
            _nonce = null;
            if (!SecureDesktopProtocol.TryDecodeProof(proof, out var nonce, out var publicKey, out string target, out var signature))
                return LeaseState.BadProof;
            if (expected is null || _time.GetUtcNow() > _nonceExpires || !CryptographicOperations.FixedTimeEquals(expected, nonce))
                return LeaseState.BadProof;
            if (!paired.Locked) return LeaseState.NotLocked;
            string fingerprint = SessionBinding.Fingerprint(publicKey);
            if (!paired.IsPaired(fingerprint)) return LeaseState.NotPaired;
            if (!SessionBinding.VerifySecureDesktop(publicKey, nonce, target, signature)) return LeaseState.BadProof;
            if (!_isLocalAddress(target)) return LeaseState.NotThisComputer;

            _leaseUntil = _time.GetUtcNow() + LeaseLifetime;
            _leaseFingerprint = fingerprint;
            return LeaseState.Granted;
        }
    }

    /// <summary>目前是否有有效授權（到期、設定解除鎖定、控制端被移出清單都算失效）。</summary>
    public bool Active
    {
        get
        {
            lock (_lock)
            {
                if (_leaseFingerprint is null || _time.GetUtcNow() >= _leaseUntil) return false;
                if (paired.Locked && paired.IsPaired(_leaseFingerprint)) return true;
                Revoke();
                return false;
            }
        }
    }

    /// <summary>授權快到期（或已失效）、該出新題目了。</summary>
    public bool NeedsRenewal
    {
        get { lock (_lock) return _leaseFingerprint is null || _leaseUntil - _time.GetUtcNow() <= RenewBefore; }
    }

    public void Revoke()
    {
        lock (_lock)
        {
            _leaseFingerprint = null;
            _leaseUntil = default;
        }
    }
}
