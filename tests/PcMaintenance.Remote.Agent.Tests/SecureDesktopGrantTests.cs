using PcMaintenance.Remote.Agent.Encoding;
using PcMaintenance.Remote.Agent.SecureDesktop;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>安全桌面的授權規則：鎖定、配對、題目一次性、簽進的 IP 要是這台的。</summary>
public class SecureDesktopGrantTests
{
    private const string ThisComputer = "192.0.2.10";

    private sealed class FakePaired : IPairedControllers
    {
        public bool Locked { get; set; } = true;
        public HashSet<string> Fingerprints { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsPaired(string fingerprint) => Fingerprints.Contains(fingerprint);
    }

    private static (SecureDesktopGrant Grant, FakePaired Paired, TestClock Time) NewGrant(ControllerIdentity paired)
    {
        var list = new FakePaired();
        list.Fingerprints.Add(paired.Fingerprint);
        var time = new TestClock();
        return (new SecureDesktopGrant(list, address => address == ThisComputer, time), list, time);
    }

    private static byte[] Answer(ControllerIdentity id, byte[] nonce, string target = ThisComputer) =>
        SecureDesktopProtocol.EncodeProof(nonce, id.PublicKey, target, id.SignSecureDesktop(nonce, target));

    [Fact]
    public void A_paired_controller_answering_the_current_challenge_gets_a_lease_that_expires()
    {
        using var id = ControllerIdentity.Create();
        var (grant, _, time) = NewGrant(id);

        Assert.Equal(LeaseState.Granted, grant.Verify(Answer(id, grant.NewChallenge())));
        Assert.True(grant.Active);
        Assert.False(grant.NeedsRenewal);

        time.Now += SecureDesktopGrant.LeaseLifetime - SecureDesktopGrant.RenewBefore;
        Assert.True(grant.NeedsRenewal);   // 到期前就該續期
        time.Now += SecureDesktopGrant.RenewBefore;
        Assert.False(grant.Active);
    }

    [Fact]
    public void Settings_not_locked_by_an_administrator_or_an_unpaired_controller_are_refused()
    {
        using var id = ControllerIdentity.Create();
        using var stranger = ControllerIdentity.Create();
        var (grant, paired, _) = NewGrant(id);

        Assert.Equal(LeaseState.NotPaired, grant.Verify(Answer(stranger, grant.NewChallenge())));
        paired.Locked = false;
        Assert.Equal(LeaseState.NotLocked, grant.Verify(Answer(id, grant.NewChallenge())));
        Assert.False(grant.Active);
    }

    [Fact]
    public void A_challenge_works_once_within_thirty_seconds_and_only_for_this_computers_address()
    {
        using var id = ControllerIdentity.Create();
        var (grant, _, time) = NewGrant(id);

        byte[] nonce = grant.NewChallenge();
        byte[] answer = Answer(id, nonce);
        Assert.Equal(LeaseState.Granted, grant.Verify(answer));
        grant.Revoke();
        Assert.Equal(LeaseState.BadProof, grant.Verify(answer));                 // 同一題不能再用

        byte[] late = grant.NewChallenge();
        time.Now += SecureDesktopGrant.ChallengeLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal(LeaseState.BadProof, grant.Verify(Answer(id, late)));        // 過期

        // 題目被轉送到別台電腦：控制端簽的是那台的 IP
        Assert.Equal(LeaseState.NotThisComputer, grant.Verify(Answer(id, grant.NewChallenge(), "192.0.2.99")));
        Assert.False(grant.Active);
    }

    [Fact]
    public void Removing_the_controller_from_the_paired_list_ends_the_lease_at_once()
    {
        using var id = ControllerIdentity.Create();
        var (grant, paired, _) = NewGrant(id);
        Assert.Equal(LeaseState.Granted, grant.Verify(Answer(id, grant.NewChallenge())));

        paired.Fingerprints.Clear();
        Assert.False(grant.Active);
        paired.Fingerprints.Add(id.Fingerprint);
        Assert.False(grant.Active); // 已撤銷，要重新出題驗證
    }

    [Fact]
    public void An_encoder_is_judged_too_slow_only_after_several_busy_seconds_over_budget()
    {
        var watch = new EncoderWatch(frameBudgetMs: 33);
        Assert.False(watch.Report(50, 30));
        Assert.False(watch.Report(50, 2));   // 畫面幾乎沒動：不算
        Assert.False(watch.Report(50, 30));
        Assert.True(watch.Report(50, 30));   // 第三個忙碌又超時的秒

        watch.Reset();
        Assert.False(watch.Report(50, 30));
        Assert.False(watch.Report(20, 30));  // 中間有一秒跟得上就重新計算
        Assert.False(watch.Report(50, 30));
        Assert.False(watch.Report(50, 30));
    }
}
