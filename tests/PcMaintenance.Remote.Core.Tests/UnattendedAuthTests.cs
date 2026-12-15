using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Core.Tests;

public class ChannelBindingTests
{
    private static (SessionKeys initiator, SessionKeys responder) Handshake()
    {
        using var a = new KeyExchange();
        using var b = new KeyExchange();
        return (a.DeriveKeys(b.PublicKey, isInitiator: true), b.DeriveKeys(a.PublicKey, isInitiator: false));
    }

    [Fact]
    public void Both_sides_derive_the_same_binding()
    {
        var (a, b) = Handshake();
        Assert.Equal(32, a.ChannelBinding.Length);
        Assert.Equal(a.ChannelBinding, b.ChannelBinding);
    }

    [Fact]
    public void Different_handshakes_give_different_bindings()
    {
        var (a, _) = Handshake();
        var (b, _) = Handshake();
        Assert.NotEqual(a.ChannelBinding, b.ChannelBinding);
    }

    [Fact]
    public void Binding_differs_from_the_send_and_receive_keys_and_a_man_in_the_middle()
    {
        // 中間人對兩端各有不同 shared，兩端的綁定值不同；控制端簽的綁定值在被控端那側驗不過。
        using var a = new KeyExchange();
        using var b = new KeyExchange();
        using var m = new KeyExchange();
        var aWithM = a.DeriveKeys(m.PublicKey, isInitiator: true);
        var bWithM = b.DeriveKeys(m.PublicKey, isInitiator: false);
        Assert.NotEqual(aWithM.ChannelBinding, bWithM.ChannelBinding);
    }
}

public class SignChannelTests
{
    [Fact]
    public void A_signature_over_the_binding_verifies_with_the_public_key()
    {
        var (pkcs8, pub) = AdminIdentity.CreateKeyPair();
        using var key = System.Security.Cryptography.ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        byte[] binding = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        byte[] sig = SessionBinding.SignChannel(key, binding);

        Assert.True(SessionBinding.VerifyChannel(pub, binding, sig));
    }

    [Fact]
    public void A_signature_over_a_different_binding_fails()
    {
        var (pkcs8, pub) = AdminIdentity.CreateKeyPair();
        using var key = System.Security.Cryptography.ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        byte[] sig = SessionBinding.SignChannel(key, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        Assert.False(SessionBinding.VerifyChannel(pub, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), sig));
    }

    [Fact]
    public void Another_keys_signature_does_not_verify()
    {
        var (pkcs8, _) = AdminIdentity.CreateKeyPair();
        var (_, otherPub) = AdminIdentity.CreateKeyPair();
        using var key = System.Security.Cryptography.ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        byte[] binding = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        byte[] sig = SessionBinding.SignChannel(key, binding);

        Assert.False(SessionBinding.VerifyChannel(otherPub, binding, sig));
    }

    [Fact]
    public void Garbage_public_key_or_signature_is_rejected_without_throwing()
    {
        byte[] binding = new byte[32];
        Assert.False(SessionBinding.VerifyChannel([1, 2, 3], binding, [4, 5, 6]));
    }

    [Fact]
    public void The_short_id_people_compare_is_the_start_of_the_fingerprint()
    {
        using var identity = ControllerIdentity.Create();

        string id = SessionBinding.ShortId(identity.Fingerprint);

        Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$", id);
        Assert.StartsWith(id.Replace("-", ""), identity.Fingerprint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(id, SessionBinding.ShortId(identity.Fingerprint.ToLowerInvariant())); // 大小寫寫法不影響
    }

    [Fact]
    public void ControllerIdentity_persists_the_same_fingerprint_across_loads()
    {
        string path = Path.Combine(Path.GetTempPath(), "pcm-ut-" + Guid.NewGuid().ToString("N") + ".key");
        try
        {
            using var first = ControllerIdentity.LoadOrCreate(path);
            using var second = ControllerIdentity.LoadOrCreate(path);
            Assert.Equal(first.Fingerprint, second.Fingerprint);
            Assert.Equal(first.PublicKey, second.PublicKey);

            byte[] binding = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            Assert.True(SessionBinding.VerifyChannel(second.PublicKey, binding, first.SignChannel(binding)));
        }
        finally { File.Delete(path); }
    }
}

public class UnattendedCredentialTests
{
    [Fact]
    public void A_password_verifies_against_its_own_hash()
    {
        string hash = UnattendedCredential.Hash("工地密碼 A1!");
        Assert.True(UnattendedCredential.Verify("工地密碼 A1!", hash));
    }

    [Fact]
    public void A_wrong_password_does_not_verify()
    {
        string hash = UnattendedCredential.Hash("correct horse");
        Assert.False(UnattendedCredential.Verify("correct house", hash));
    }

    [Fact]
    public void The_hash_does_not_contain_the_password_and_salts_each_time()
    {
        string a = UnattendedCredential.Hash("same");
        string b = UnattendedCredential.Hash("same");
        Assert.DoesNotContain("same", a);
        Assert.NotEqual(a, b); // 不同 salt
        Assert.True(UnattendedCredential.Verify("same", a));
        Assert.True(UnattendedCredential.Verify("same", b));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("pbkdf2$sha256$abc$def$ghi")]
    [InlineData("pbkdf2$sha256$210000$!!!$###")]
    public void Bad_or_empty_input_is_rejected(string? stored)
    {
        Assert.False(UnattendedCredential.Verify("anything", stored));
    }

    [Fact]
    public void An_empty_password_is_never_valid()
    {
        string hash = UnattendedCredential.Hash("x");
        Assert.False(UnattendedCredential.Verify("", hash));
        Assert.Throws<ArgumentException>(() => UnattendedCredential.Hash(""));
    }
}

public class UnattendedRequestRoundTripTests
{
    [Fact]
    public void Unattended_fields_survive_encode_decode()
    {
        var request = new DirectAuthRequest
        {
            AdminName = "資訊人員",
            UnattendedPassword = "fixed-pw",
            ControllerPublicKey = [1, 2, 3, 4],
            ControllerSignature = [9, 8, 7],
        };

        Assert.True(DirectAuth.TryDecodeRequest(DirectAuth.EncodeRequest(request), out var back));
        Assert.Equal("資訊人員", back.AdminName);
        Assert.Equal("fixed-pw", back.UnattendedPassword);
        Assert.Equal(request.ControllerPublicKey, back.ControllerPublicKey);
        Assert.Equal(request.ControllerSignature, back.ControllerSignature);
        Assert.Null(back.Password);
        Assert.Null(back.ResumeTicket);
    }
}
